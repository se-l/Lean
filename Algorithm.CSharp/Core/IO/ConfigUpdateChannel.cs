using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using QuantConnect.Configuration;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace QuantConnect.Algorithm.CSharp.Core.IO
{
    /// <summary>
    /// Live configuration deltas over RabbitMQ.
    ///
    /// Publish a JSON object of key/value pairs to the exchange <c>calc_engine</c> with routing
    /// key <c>config.all</c> (every algo) or <c>config.&lt;instanceId&gt;</c> (one algo):
    ///
    ///     {"MaxDesiredOrders": 8, "SomeFlag": true, "Nested.Thing": 12.5}
    ///
    /// Routing:
    ///  - Each algo declares its own durable queue <c>lean.config.update.&lt;instanceId&gt;</c>,
    ///    bound to <c>config.all</c> and <c>config.&lt;instanceId&gt;</c>. The instance id comes
    ///    from the ALGO_INSTANCE_ID environment variable (set per container in deploy/stacks);
    ///    per-algo queues copy a message to every matching algo instead of competing on one
    ///    shared queue.
    ///
    /// Semantics:
    ///  - DELTAS, never a full config: only the keys present are touched, everything else stays.
    ///  - One message may carry many pairs, and the batch is applied ATOMICALLY: if any key fails
    ///    to resolve or convert, nothing in that message is applied and the reason is logged.
    ///  - Primitives only (number, string, bool, arrays of those, enums by name or number). JSON
    ///    null is rejected: the config has no nullable values, and "unset" has no meaning here —
    ///    send the value you want.
    ///  - Keys resolve case-insensitively against the algorithm's config object; a dotted path
    ///    (<c>Nested.Key</c>) reaches into a nested config object.
    ///  - Application happens on the ALGORITHM thread, at the next <c>OnData</c>, never from the
    ///    AMQP consumer thread: a settings object read mid-cycle never changes under the cycle.
    ///  - If the message carries an AMQP <c>reply_to</c>, the outcome is published there as
    ///    <c>{"ok":bool,"applied":[...],"rejected":[...]}</c>.
    ///
    /// This is a separate connection from <see cref="RabbitMQClient"/> on purpose: that one owns an
    /// exclusive reply queue bound to every response, and a second consumer on it would steal or
    /// duplicate its traffic.
    /// </summary>
    public sealed class ConfigUpdateChannel
    {
        private const string ExchangeIn = "calc_engine";
        private const string ExchangeOut = "calc_engine.responses";
        private const string QueuePrefix = "lean.config.update.";
        private const string BindingPrefix = "config.";
        private const string BroadcastBindingKey = "config.all";
        private const string StateRequestPrefix = "config.state.request.";
        private const string StateSnapshotPrefix = "config.state.snapshot.";
        private const int MaxQueuedMessages = 256;

        private static readonly JsonSerializerOptions ChannelJsonOptions = new()
        {
            IncludeFields = true,                       // schedule config classes carry fields, not properties
            PropertyNameCaseInsensitive = true,
            NumberHandling = JsonNumberHandling.AllowReadingFromString,   // "1" as well as 1 for byte/decimal
            ReadCommentHandling = JsonCommentHandling.Skip,               // the config files carry comments
            AllowTrailingCommas = true,
        };

        private readonly Foundations _algo;
        private readonly ConcurrentQueue<PendingUpdate> _pending = new();
        private readonly ConcurrentDictionary<string, byte> _liveKeys =
            new(StringComparer.OrdinalIgnoreCase);
        private readonly object _cfgLock = new();
        private readonly object _channelGate = new();
        private readonly string _instanceId;
        private readonly string _instanceIdRaw;
        private readonly string _queueName;
        private readonly AlgoConfig _algoCfg;
        private readonly string _foundationsJson;
        private readonly string _algoJson;
        private readonly string _runId;
        private IConnection _connection;
        private IChannel _channel;

        private readonly struct PendingUpdate
        {
            public PendingUpdate(JsonDocument document, string replyTo, string routingKey, string correlationId)
            {
                Document = document;
                ReplyTo = replyTo;
                RoutingKey = routingKey;
                CorrelationId = correlationId;
            }

            public JsonDocument Document { get; }
            public string ReplyTo { get; }
            public string RoutingKey { get; }
            public string CorrelationId { get; }
        }

        public ConfigUpdateChannel(
            Foundations algo,
            string instanceId,
            AlgoConfig algoCfg = null,
            string foundationsJson = null,
            string algoJson = null,
            string runId = null)
        {
            _algo = algo ?? throw new ArgumentNullException(nameof(algo));
            _instanceId = NormalizeInstanceId(instanceId);
            _instanceIdRaw = string.IsNullOrWhiteSpace(instanceId) ? _instanceId : instanceId.Trim();
            _queueName = QueuePrefix + _instanceId;
            _algoCfg = algoCfg;
            _foundationsJson = foundationsJson;
            _algoJson = algoJson;
            _runId = runId;
        }

        /// <summary>
        /// Sanitizes ALGO_INSTANCE_ID into a queue/routing-key fragment. Keeps [A-Za-z0-9._-],
        /// collapses runs of anything else (commas in a multi-ticker Ticker, spaces, #/*) to one
        /// '-', and falls back to "default" when nothing usable remains.
        /// </summary>
        private static string NormalizeInstanceId(string instanceId)
        {
            if (string.IsNullOrWhiteSpace(instanceId))
            {
                return "default";
            }

            var normalized = new StringBuilder(instanceId.Length);
            var separator = false;
            foreach (var c in instanceId.Trim())
            {
                var keep = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') ||
                           (c >= '0' && c <= '9') || c == '.' || c == '_' || c == '-';
                if (keep)
                {
                    normalized.Append(c);
                    separator = false;
                }
                else if (!separator)
                {
                    // A comma in Ticker (e.g. "NET,CSCO") becomes one '-'. Neither # nor *
                    // may survive: they are topic wildcards in the binding key.
                    normalized.Append('-');
                    separator = true;
                }
            }

            var id = normalized.ToString().Trim('.', '-', '_');
            if (id.Length == 0)
            {
                return "default";
            }

            // RabbitMQ queue names are capped at 255 bytes; leave room for QueuePrefix.
            return id.Length <= 200 ? id : id.Substring(0, 200);
        }

        /// <summary>
        /// Resolves the per-algo id: ALGO_INSTANCE_ID wins. Otherwise derive it from the compose
        /// args already set per service (Ticker + ib-client-id), then from either one alone, then
        /// "default". The chosen id is visible in the startup log as the queue name.
        /// </summary>
        public static string ResolveInstanceId()
        {
            var instanceId = Config.Get("ALGO_INSTANCE_ID");
            if (!string.IsNullOrWhiteSpace(instanceId))
            {
                return instanceId;
            }

            var ticker = Config.Get("Ticker");
            var ibClientId = Config.Get("ib-client-id");
            if (!string.IsNullOrWhiteSpace(ticker) && !string.IsNullOrWhiteSpace(ibClientId))
            {
                return $"{ticker.Trim()}-{ibClientId.Trim()}";
            }
            if (!string.IsNullOrWhiteSpace(ticker))
            {
                return ticker.Trim();
            }
            if (!string.IsNullOrWhiteSpace(ibClientId))
            {
                return $"ib-{ibClientId.Trim()}";
            }

            return "default";
        }

        /// <summary>Connects in the background; a broker that is down never blocks Initialize.</summary>
        public void Start(string host, int port, string user, string pass, string virtualHost = "/")
        {
            _ = Task.Run(() => ConnectAsync(host, port, user, pass, virtualHost));
        }

        private async Task ConnectAsync(string host, int port, string user, string pass, string virtualHost)
        {
            try
            {
                var factory = new ConnectionFactory
                {
                    HostName = host,
                    Port = port,
                    UserName = user,
                    Password = pass,
                    VirtualHost = virtualHost,
                    AutomaticRecoveryEnabled = true,
                    NetworkRecoveryInterval = TimeSpan.FromSeconds(10),
                    RequestedHeartbeat = TimeSpan.FromSeconds(60),
                    ClientProvidedName = "lean-config-update"
                };

                _connection = await factory.CreateConnectionAsync("lean-config-update");
                _channel = await _connection.CreateChannelAsync();

                await _channel.ExchangeDeclareAsync(ExchangeIn, ExchangeType.Topic, durable: true);
                await _channel.ExchangeDeclareAsync(ExchangeOut, ExchangeType.Topic, durable: true);

                if (_instanceId == "default")
                {
                    _algo.Error($"{_algo.Time} ConfigUpdateChannel: ALGO_INSTANCE_ID is not set — " +
                                $"using shared queue {_queueName}; targeted config updates need a per-container id.");
                }

                await _channel.QueueDeclareAsync(_queueName, durable: true, exclusive: false, autoDelete: false);
                await _channel.QueueBindAsync(_queueName, ExchangeIn, BroadcastBindingKey);
                await _channel.QueueBindAsync(_queueName, ExchangeIn, BindingPrefix + _instanceId);
                await _channel.QueueBindAsync(_queueName, ExchangeIn, StateRequestPrefix + _instanceId);

                var consumer = new AsyncEventingBasicConsumer(_channel);
                consumer.ReceivedAsync += OnReceivedAsync;
                await _channel.BasicConsumeAsync(_queueName, autoAck: false, consumer);

                _algo.Log($"{_algo.Time} ConfigUpdateChannel: listening on {ExchangeIn}/" +
                          $"[{BroadcastBindingKey}, {BindingPrefix}{_instanceId}, {StateRequestPrefix}{_instanceId}] " +
                          $"(queue {_queueName}, vhost {virtualHost}).");

                // Initial state for a dashboard that is already listening. A dashboard that
                // starts later asks for a snapshot with config.state.request.<id>.
                PublishState(null);
            }
            catch (Exception error)
            {
                _algo.Error($"{_algo.Time} ConfigUpdateChannel: connect failed — live config updates are " +
                            $"disabled this run: {error.Message}");
            }
        }

        private Task OnReceivedAsync(object sender, BasicDeliverEventArgs args)
        {
            var body = Encoding.UTF8.GetString(args.Body.Span);

            // State requests are control messages, not config deltas: handle them on the AMQP
            // thread, publish a snapshot, and never enqueue them for ApplyPending.
            if (args.RoutingKey.StartsWith(StateRequestPrefix, StringComparison.Ordinal))
            {
                string requestId = null;
                try
                {
                    using var request = JsonDocument.Parse(body);
                    if (request.RootElement.ValueKind == JsonValueKind.Object &&
                        request.RootElement.TryGetProperty("request_id", out var id) &&
                        id.ValueKind == JsonValueKind.String)
                    {
                        requestId = id.GetString();
                    }
                }
                catch (Exception error)
                {
                    _algo.Error($"{_algo.Time} ConfigUpdateChannel: bad state request on " +
                                $"{args.RoutingKey}: {error.Message}");
                }

                lock (_channelGate)
                {
                    _ = _channel.BasicAckAsync(args.DeliveryTag, multiple: false);
                }
                PublishState(requestId);
                return Task.CompletedTask;
            }

            JsonDocument document = null;
            try
            {
                document = JsonDocument.Parse(body);
                if (document.RootElement.ValueKind != JsonValueKind.Object)
                {
                    throw new FormatException("payload must be a JSON object of key/value pairs");
                }

                if (_pending.Count >= MaxQueuedMessages)
                {
                    _algo.Error($"{_algo.Time} ConfigUpdateChannel: queue full ({MaxQueuedMessages}), " +
                                $"dropping message on {args.RoutingKey}: {Truncate(body)}");
                    document.Dispose();
                }
                else
                {
                    _pending.Enqueue(new PendingUpdate(
                        document,
                        args.BasicProperties?.ReplyTo,
                        args.RoutingKey,
                        args.BasicProperties?.CorrelationId));
                    document = null; // ownership passed to the algorithm thread
                }
            }
            catch (Exception error)
            {
                _algo.Error($"{_algo.Time} ConfigUpdateChannel: rejected message on {args.RoutingKey}: " +
                            $"{error.Message}; body={Truncate(body)}");
                document?.Dispose();
                // A malformed message will never parse: dead-letter it rather than redelivering.
                lock (_channelGate)
                {
                    _ = _channel.BasicNackAsync(args.DeliveryTag, multiple: false, requeue: false);
                }
                return Task.CompletedTask;
            }

            lock (_channelGate)
            {
                _ = _channel.BasicAckAsync(args.DeliveryTag, multiple: false);
            }
            return Task.CompletedTask;
        }

        /// <summary>
        /// Applies queued deltas. Call from the algorithm thread (OnData); returns how many messages
        /// were applied so the caller can log a count if it wants.
        /// </summary>
        public int ApplyPending()
        {
            var applied = 0;
            while (_pending.TryDequeue(out var update))
            {
                using (update.Document)
                {
                    try
                    {
                        // Cfg is written on the algorithm thread; the same lock is taken by
                        // PublishState so a state request cannot observe a half-applied batch.
                        lock (_cfgLock)
                        {
                            applied += Apply(update);
                        }
                    }
                    catch (Exception error)
                    {
                        // Called from OnData, so an escaping exception would end the algorithm. A
                        // malformed or unsupported delta must be logged and dropped, never fatal.
                        _algo.Error($"{_algo.Time} ConfigUpdateChannel: failed to apply {update.RoutingKey}: {error}");
                        try
                        {
                            PublishOutcome(update.ReplyTo, update.CorrelationId, false,
                                Array.Empty<string>(), new[] { error.Message });
                        }
                        catch
                        {
                            // reply path is best-effort as well
                        }
                    }
                }
            }

            if (applied > 0)
            {
                PublishState(null);
            }

            return applied;
        }

        private int Apply(PendingUpdate update)
        {
            var config = _algo.Cfg;
            var changes = new List<(PropertyInfo Property, object Owner, object Value, string Key, object Old)>();
            var errors = new List<string>();

            foreach (var entry in update.Document.RootElement.EnumerateObject())
            {
                // Cfg is the merged FoundationsConfig (file + env + CfgAlgo). Fall back to
                // CfgAlgo for its own properties (EarningsEntryStartTime is read per cycle;
                // the rest are startup-only but still settable for symmetry).
                var resolved = Resolve(config, entry.Name);
                if (resolved == null && _algoCfg != null)
                {
                    resolved = Resolve(_algoCfg, entry.Name);
                }
                if (resolved == null)
                {
                    errors.Add($"{entry.Name}: no such setting");
                    continue;
                }

                var (owner, property) = resolved.Value;
                if (!property.CanWrite)
                {
                    errors.Add($"{entry.Name}: read-only");
                    continue;
                }
                if (entry.Value.ValueKind == JsonValueKind.Null)
                {
                    errors.Add($"{entry.Name}: null is not supported — send the value you want");
                    continue;
                }
                object value;
                string conversionError;
                if (IsStringKeyedDictionary(property.PropertyType) &&
                    entry.Value.ValueKind == JsonValueKind.Object)
                {
                    // Dictionaries are MERGED, not replaced: this channel carries deltas, never a
                    // full config, and a full replacement would silently drop per-ticker overrides
                    // that the sender did not mention (e.g. only "\"_\": 5" in the payload).
                    if (!TryMergeDictionary(property.PropertyType, property.GetValue(owner), entry.Value,
                                             out value, out conversionError))
                    {
                        errors.Add($"{entry.Name}: {conversionError}");
                        continue;
                    }
                }
                else if (!TryConvert(entry.Value, property.PropertyType, out value, out conversionError))
                {
                    errors.Add($"{entry.Name}: {conversionError}");
                    continue;
                }

                changes.Add((property, owner, value, entry.Name, property.GetValue(owner)));
            }

            if (errors.Count > 0)
            {
                _algo.Error($"{_algo.Time} ConfigUpdateChannel: rejected batch, nothing applied — " +
                            $"{string.Join("; ", errors)}");
                PublishOutcome(update.ReplyTo, update.CorrelationId, false, Array.Empty<string>(), errors);
                return 0;
            }

            var failed = new List<string>();
            foreach (var change in changes)
            {
                try
                {
                    change.Property.SetValue(change.Owner, change.Value);
                }
                catch (Exception error)
                {
                    failed.Add($"{change.Key}: {error.Message}");
                }
            }

            var appliedKeys = changes.Where(c => failed.All(f => !f.StartsWith(c.Key + ":", StringComparison.Ordinal)))
                                     .Select(c => c.Key)
                                     .ToList();

            foreach (var key in appliedKeys)
            {
                _liveKeys[key] = 0;
            }

            var summary = string.Join(", ", changes.Select(c => $"{c.Key}={Format(c.Value)} (was {Format(c.Old)})"));

            if (failed.Count == 0)
            {
                _algo.Log($"{_algo.Time} ConfigUpdateChannel: applied {changes.Count} key(s) from {update.RoutingKey}: {summary}");
            }
            else
            {
                _algo.Error($"{_algo.Time} ConfigUpdateChannel: applied with errors from {update.RoutingKey}: " +
                            $"{summary}; errors: {string.Join("; ", failed)}");
            }

            PublishOutcome(update.ReplyTo, update.CorrelationId, failed.Count == 0, appliedKeys, failed);
            return appliedKeys.Count;
        }

        private void PublishOutcome(string replyTo, string correlationId, bool ok,
                                    IReadOnlyCollection<string> applied, IReadOnlyCollection<string> rejected)
        {
            if (string.IsNullOrEmpty(replyTo) || _channel == null)
            {
                return;
            }

            try
            {
                var payload = JsonSerializer.Serialize(new
                {
                    kind = "update",
                    instance_id = _instanceId,
                    correlation_id = correlationId,
                    ok,
                    applied,
                    rejected
                });
                lock (_channelGate)
                {
                    _ = _channel.BasicPublishAsync(ExchangeOut, replyTo, Encoding.UTF8.GetBytes(payload));
                }
            }
            catch (Exception error)
            {
                _algo.Error($"{_algo.Time} ConfigUpdateChannel: could not publish outcome to {replyTo}: {error.Message}");
            }
        }

        /// <summary>
        /// Publishes the effective config snapshot. Called on connect, after an applied batch,
        /// and on a <c>config.state.request.&lt;id&gt;</c> message. The build is taken under the
        /// same lock as <see cref="Apply"/> so the snapshot cannot see a half-applied batch.
        /// </summary>
        private void PublishState(string requestId)
        {
            if (_channel == null)
            {
                return;
            }

            string payload;
            try
            {
                lock (_cfgLock)
                {
                    payload = SteerState.Build(
                        _algo.Cfg,
                        _algoCfg,
                        _algo.LiveMode,
                        _foundationsJson,
                        _algoJson,
                        _instanceId,
                        _instanceIdRaw,
                        _runId,
                        requestId,
                        _liveKeys.Keys);
                }
            }
            catch (Exception error)
            {
                _algo.Error($"{_algo.Time} ConfigUpdateChannel: could not build state: {error}");
                return;
            }

            try
            {
                var body = Encoding.UTF8.GetBytes(payload);
                lock (_channelGate)
                {
                    _ = _channel.BasicPublishAsync(ExchangeIn, StateSnapshotPrefix + _instanceId, body);
                }
            }
            catch (Exception error)
            {
                _algo.Error($"{_algo.Time} ConfigUpdateChannel: could not publish state: {error.Message}");
            }
        }

        // ── Resolution and conversion ────────────────────────────────────────────

        private static (object Owner, PropertyInfo Property)? Resolve(object root, string path)
        {
            var parts = path.Split('.');
            object current = root;
            for (var i = 0; i < parts.Length - 1; i++)
            {
                var step = FindProperty(current.GetType(), parts[i]);
                if (step == null)
                {
                    return null;
                }
                current = step.GetValue(current);
                if (current == null)
                {
                    return null;
                }
            }

            var property = FindProperty(current.GetType(), parts[^1]);
            return property == null ? null : (current, property);
        }

        private static bool IsStringKeyedDictionary(Type type) =>
            type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Dictionary<,>) &&
            type.GetGenericArguments()[0] == typeof(string);

        /// Merge the JSON object's entries into a copy of `current`, converting each value to the
        /// dictionary's value type. Keys absent from the payload are preserved.
        private static bool TryMergeDictionary(Type type, object current, JsonElement payload,
                                               out object value, out string error)
        {
            value = null;
            error = null;
            var valueType = type.GetGenericArguments()[1];
            var merged = (IDictionary)Activator.CreateInstance(type);
            if (current is IDictionary existing)
            {
                foreach (DictionaryEntry entry in existing)
                {
                    merged[entry.Key] = entry.Value;
                }
            }
            foreach (var item in payload.EnumerateObject())
            {
                if (!TryConvert(item.Value, valueType, out var converted, out var conversionError))
                {
                    error = $"{item.Name}: {conversionError}";
                    return false;
                }
                merged[item.Name] = converted;
            }
            value = merged;
            return true;
        }

        private static PropertyInfo FindProperty(Type type, string name) =>
            type.GetProperty(name, BindingFlags.Public | BindingFlags.Instance)
            ?? type.GetProperty(name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);

        private static bool TryConvert(JsonElement element, Type target, out object value, out string error)
        {
            value = null;
            error = null;

            try
            {
                var underlying = Nullable.GetUnderlyingType(target);
                if (underlying != null)
                {
                    target = underlying;
                }

                if (target == typeof(string))
                {
                    if (element.ValueKind != JsonValueKind.String)
                    {
                        error = "expected a string";
                        return false;
                    }
                    value = element.GetString();
                    return true;
                }

                if (target == typeof(bool))
                {
                    if (element.ValueKind == JsonValueKind.True || element.ValueKind == JsonValueKind.False)
                    {
                        value = element.GetBoolean();
                        return true;
                    }
                    if (element.ValueKind == JsonValueKind.String && bool.TryParse(element.GetString(), out var parsedBool))
                    {
                        value = parsedBool;
                        return true;
                    }
                    error = "expected a bool";
                    return false;
                }

                if (target.IsEnum)
                {
                    if (element.ValueKind == JsonValueKind.String &&
                        Enum.TryParse(target, element.GetString(), ignoreCase: true, out var parsedEnum))
                    {
                        value = parsedEnum;
                        return true;
                    }
                    if (element.ValueKind == JsonValueKind.Number && element.TryGetInt64(out var enumNumber))
                    {
                        value = Enum.ToObject(target, enumNumber);
                        return true;
                    }
                    error = $"expected one of {string.Join("/", Enum.GetNames(target))}";
                    return false;
                }

                if (target == typeof(DateTime))
                {
                    if (element.ValueKind == JsonValueKind.String &&
                        DateTime.TryParse(element.GetString(), CultureInfo.InvariantCulture,
                            DateTimeStyles.RoundtripKind, out var parsedDate))
                    {
                        value = parsedDate;
                        return true;
                    }
                    error = "expected an ISO-8601 date";
                    return false;
                }

                if (target == typeof(TimeSpan))
                {
                    if (element.ValueKind == JsonValueKind.String &&
                        TimeSpan.TryParse(element.GetString(), CultureInfo.InvariantCulture, out var parsedSpan))
                    {
                        value = parsedSpan;
                        return true;
                    }
                    error = "expected a time span (hh:mm:ss)";
                    return false;
                }

                if (element.ValueKind == JsonValueKind.Object)
                {
                    // Config classes such as HedgeScheduleCfg / SweepScheduleCfg expose public FIELDS
                    // (the file is read by Newtonsoft, which binds fields by default) — System.Text.Json
                    // needs IncludeFields to do the same. This is also what lets a whole dictionary of
                    // schedules be published over the channel, e.g.
                    // {"HedgeSchedules": {"_": [{MarketRegime, Start, End, Direction, EquityHedgeMode}]}}.
                    try
                    {
                        value = JsonSerializer.Deserialize(element.GetRawText(), target, ChannelJsonOptions);
                        if (value == null)
                        {
                            error = "object payload deserialized to null";
                            return false;
                        }
                        return true;
                    }
                    catch (JsonException exception)
                    {
                        error = exception.Message;
                        return false;
                    }
                }

                var isList = target.IsGenericType && target.GetGenericTypeDefinition() == typeof(List<>);
                var isSet = target.IsGenericType && target.GetGenericTypeDefinition() == typeof(HashSet<>);
                if (target.IsArray || isList || isSet)
                {
                    if (element.ValueKind != JsonValueKind.Array)
                    {
                        error = "expected an array";
                        return false;
                    }
                    var elementType = target.IsArray ? target.GetElementType() : target.GetGenericArguments()[0];
                    var list = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(elementType));
                    foreach (var item in element.EnumerateArray())
                    {
                        if (!TryConvert(item, elementType, out var converted, out error))
                        {
                            return false;
                        }
                        list.Add(converted);
                    }
                    if (target.IsArray)
                    {
                        var array = Array.CreateInstance(elementType, list.Count);
                        list.CopyTo(array, 0);
                        value = array;
                    }
                    else if (isSet)
                    {
                        var set = Activator.CreateInstance(target);
                        var add = target.GetMethod("Add");
                        foreach (var item in list)
                        {
                            add.Invoke(set, new[] { item });
                        }
                        value = set;
                    }
                    else
                    {
                        value = list;
                    }
                    return true;
                }

                if (element.ValueKind == JsonValueKind.Number || element.ValueKind == JsonValueKind.String)
                {
                    var raw = element.ValueKind == JsonValueKind.Number ? element.GetRawText() : element.GetString();
                    value = Convert.ChangeType(raw, target, CultureInfo.InvariantCulture);
                    return true;
                }

                error = $"unsupported JSON {element.ValueKind} for {target.Name}";
                return false;
            }
            catch (Exception exception)
            {
                value = null;
                error = exception.Message;
                return false;
            }
        }

        private static string Format(object value) => value switch
        {
            null => "null",
            string text => text,
            // Dictionaries default to their type name; show the entries so the applied/old pair in
            // the log is actually readable for settings like MaxOptionOrderQuantity.
            // Dictionaries default to their type name; show the entries so the applied/old pair
            // in the log is readable for settings like MaxOptionOrderQuantity.
            // NB: iterate the non-generic IDictionaryEnumerator — Dictionary<K,V> enumerates
            // KeyValuePair<K,V> through IEnumerable, so Cast<DictionaryEntry>() throws.
            IDictionary dictionary => FormatDictionary(dictionary),
            // Lists of config objects (HedgeSchedules values) have no useful ToString; the count is
            // what a log line needs, the dictionary formatter shows the keys.
            IList list => $"[{list.Count} item(s)]",
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString()
        };

        private static string FormatDictionary(IDictionary dictionary)
        {
            var parts = new List<string>(dictionary.Count);
            IDictionaryEnumerator enumerator = dictionary.GetEnumerator();
            while (enumerator.MoveNext())
            {
                parts.Add($"{enumerator.Key}={Format(enumerator.Value)}");
            }
            return "{" + string.Join(", ", parts) + "}";
        }

        private static string Truncate(string text) =>
            text.Length <= 200 ? text : text.Substring(0, 200) + "…";
    }
}
