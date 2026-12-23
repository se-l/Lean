using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using RabbitMQ.Client;

namespace QuantConnect.Algorithm.CSharp.Core.IO
{
    /// <summary>
    /// Best-effort, latest-wins publisher of the option contracts the algorithm currently wants
    /// to fill, one full snapshot per underlying. The payload deliberately carries only
    /// <c>(symbol, side)</c> where side is 1 for Buy and -1 for Sell; consumers (broker-ibkr)
    /// derive combo permutations themselves.
    ///
    /// This class is intentionally isolated from the order path: <see cref="Publish"/> never
    /// connects, waits or throws. A single background worker owns the RabbitMQ connection and
    /// publishes the newest queued snapshot for each underlying. Any connection/publish failure
    /// is logged and retried; the algorithm's likely-to-fill orders are never blocked by MQ.
    /// </summary>
    public sealed class TargetOptionLegPublisher : IDisposable
    {
        private const string DefaultRoutingPrefix = "target.options.";

        private readonly string _host;
        private readonly int _port;
        private readonly string _user;
        private readonly string _password;
        private readonly string _virtualHost;
        private readonly string _exchange;
        private readonly string _source;
        private readonly Action<string> _log;

        private readonly ConcurrentDictionary<string, PendingSnapshot> _pending =
            new(StringComparer.OrdinalIgnoreCase);
        private readonly SemaphoreSlim _wake = new(0, 1);
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _worker;
        private long _sequence;
        private int _disposed;
        private DateTime _lastErrorLogUtc = DateTime.MinValue;

        private readonly struct TargetLeg
        {
            public TargetLeg(string symbol, int side)
            {
                Symbol = symbol;
                Side = side;
            }

            public string Symbol { get; }
            public int Side { get; }
        }

        private readonly struct PendingSnapshot
        {
            public PendingSnapshot(List<TargetLeg> legs)
            {
                Legs = legs;
            }

            public List<TargetLeg> Legs { get; }
        }

        public TargetOptionLegPublisher(
            string host,
            int port,
            string user,
            string password,
            string virtualHost,
            string exchange = "ibkr.target.options",
            string source = null,
            Action<string> log = null)
        {
            _host = string.IsNullOrWhiteSpace(host) ? "127.0.0.1" : host.Trim();
            _port = port > 0 ? port : 5672;
            _user = user ?? string.Empty;
            _password = password ?? string.Empty;
            _virtualHost = string.IsNullOrWhiteSpace(virtualHost) ? "/" : virtualHost.Trim();
            _exchange = string.IsNullOrWhiteSpace(exchange) ? "ibkr.target.options" : exchange.Trim();
            _source = string.IsNullOrWhiteSpace(source) ? "lean" : source.Trim();
            _log = log ?? (_ => { });
            _worker = Task.Run(() => WorkerLoopAsync(_cts.Token));
        }

        /// <summary>
        /// Queues a full snapshot for one underlying. Returns immediately; never throws and never
        /// blocks on the broker. <paramref name="legs"/> is (option symbol, side) with side +/-1.
        /// </summary>
        public void Publish(string underlying, IEnumerable<(string Symbol, int Side)> legs)
        {
            if (Volatile.Read(ref _disposed) != 0 || string.IsNullOrWhiteSpace(underlying))
            {
                return;
            }

            try
            {
                string key = underlying.Trim().ToUpperInvariant();
                var clean = new List<TargetLeg>();
                if (legs != null)
                {
                    foreach (var (symbol, side) in legs)
                    {
                        if (side == 0 || string.IsNullOrWhiteSpace(symbol))
                        {
                            continue;
                        }
                        // Keep one row per contract, latest side wins (duplicate symbols are not
                        // expected from the signal set, but dedupe so the snapshot stays canonical).
                        clean.RemoveAll(l => string.Equals(l.Symbol, symbol.Trim(), StringComparison.OrdinalIgnoreCase));
                        clean.Add(new TargetLeg(symbol.Trim(), side > 0 ? 1 : -1));
                    }
                }
                clean.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Symbol, b.Symbol));
                _pending[key] = new PendingSnapshot(clean);
                try
                {
                    _wake.Release();
                }
                catch (SemaphoreFullException)
                {
                    // Already a wake-up pending; the worker reads the newest snapshot anyway.
                }
            }
            catch (Exception ex)
            {
                LogThrottled($"enqueue failed: {ex.Message}");
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }
            try
            {
                _cts.Cancel();
            }
            catch
            {
                // best effort shutdown
            }
        }

        private async Task WorkerLoopAsync(CancellationToken ct)
        {
            IConnection connection = null;
            IChannel channel = null;
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    try
                    {
                        if (!_pending.IsEmpty)
                        {
                            if (connection == null || !connection.IsOpen || channel == null || !channel.IsOpen)
                            {
                                await CloseAsync(connection, channel).ConfigureAwait(false);
                                connection = null;
                                channel = null;

                                var factory = new ConnectionFactory
                                {
                                    HostName = _host,
                                    Port = _port,
                                    UserName = _user,
                                    Password = _password,
                                    VirtualHost = _virtualHost,
                                    AutomaticRecoveryEnabled = false,
                                    RequestedHeartbeat = TimeSpan.FromSeconds(30),
                                };
                                connection = await factory.CreateConnectionAsync("lean-target-option-legs", ct).ConfigureAwait(false);
                                channel = await connection.CreateChannelAsync(cancellationToken: ct).ConfigureAwait(false);
                                await channel.ExchangeDeclareAsync(
                                    exchange: _exchange,
                                    type: ExchangeType.Topic,
                                    durable: true,
                                    cancellationToken: ct).ConfigureAwait(false);
                                _log($"connected exchange={_exchange} vhost={_virtualHost}");
                            }

                            foreach (string underlying in _pending.Keys.ToList())
                            {
                                if (ct.IsCancellationRequested)
                                {
                                    break;
                                }
                                if (!_pending.TryRemove(underlying, out PendingSnapshot snapshot))
                                {
                                    continue;
                                }
                                try
                                {
                                    string json = BuildMessageJson(underlying, snapshot);
                                    byte[] body = Encoding.UTF8.GetBytes(json);
                                    var props = new BasicProperties
                                    {
                                        ContentType = "application/json",
                                        DeliveryMode = DeliveryModes.Persistent,
                                    };
                                    await channel.BasicPublishAsync(
                                        exchange: _exchange,
                                        routingKey: DefaultRoutingPrefix + underlying,
                                        mandatory: false,
                                        basicProperties: props,
                                        body: body,
                                        cancellationToken: ct).ConfigureAwait(false);
                                }
                                catch
                                {
                                    // Put the newest snapshot back: a newer Publish may have
                                    // replaced it meanwhile, in which case keep that newer one.
                                    _pending.TryAdd(underlying, snapshot);
                                    throw;
                                }
                            }
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        LogThrottled($"publish failed: {ex.Message}");
                        await CloseAsync(connection, channel).ConfigureAwait(false);
                        connection = null;
                        channel = null;
                        try
                        {
                            await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            break;
                        }
                        continue;
                    }

                    try
                    {
                        if (_pending.IsEmpty)
                        {
                            await _wake.WaitAsync(ct).ConfigureAwait(false);
                        }
                        else
                        {
                            // Something failed or new snapshots arrived; retry promptly.
                            await Task.Delay(TimeSpan.FromMilliseconds(250), ct).ConfigureAwait(false);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // normal shutdown
            }
            catch (Exception ex)
            {
                LogThrottled($"worker stopped: {ex.Message}");
            }
            finally
            {
                await CloseAsync(connection, channel).ConfigureAwait(false);
            }
        }

        private string BuildMessageJson(string underlying, PendingSnapshot snapshot)
        {
            var message = new
            {
                type = "target_options",
                underlying,
                source = _source,
                seq = Interlocked.Increment(ref _sequence),
                ts = DateTime.UtcNow.ToString("O"),
                legs = snapshot.Legs.Select(l => new
                {
                    symbol = l.Symbol,
                    side = l.Side,
                }).ToArray(),
            };
            return JsonSerializer.Serialize(message);
        }

        private void LogThrottled(string message)
        {
            DateTime now = DateTime.UtcNow;
            if (now - _lastErrorLogUtc < TimeSpan.FromSeconds(15))
            {
                return;
            }
            _lastErrorLogUtc = now;
            try
            {
                _log(message);
            }
            catch
            {
                // Logging must never take the publisher down.
            }
        }

        private static async Task CloseAsync(IConnection connection, IChannel channel)
        {
            try
            {
                if (channel != null)
                {
                    await channel.CloseAsync().ConfigureAwait(false);
                    channel.Dispose();
                }
            }
            catch
            {
                // ignore close failures
            }
            try
            {
                if (connection != null)
                {
                    await connection.CloseAsync().ConfigureAwait(false);
                    connection.Dispose();
                }
            }
            catch
            {
                // ignore close failures
            }
        }
    }
}
