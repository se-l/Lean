using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace QuantConnect.Algorithm.CSharp.Core.Pricing
{
    /// <summary>
    /// Warm in-process pricing pool: dedicated worker threads around the stateless
    /// Rust scalar C ABI.  Replaces the ZMQ pricing service.
    ///
    /// The pool is created once (no process/context per request).  Calls made on the
    /// algorithm/owner thread run directly on that thread; calls from background
    /// tasks (the utility loop, risk sweeps, cache misses) are queued to the warm
    /// workers.  Concurrency is bounded by <see cref="PricerBudget.Capacity"/>, the
    /// same setting that sized the old Julia `-t auto` worker pool.
    /// </summary>
    public sealed class RustPricingPool : IDisposable
    {
        private readonly RustPricingClient _client;
        private readonly PricerBudget _budget;
        private readonly bool _ownsBudget;
        private readonly BlockingCollection<Action> _queue;
        private readonly Thread[] _workers;
        private readonly int _ownerThreadId;
        private int _disposed;

        public RustPricingPool(int maxInFlight = 0, PricerBudget budget = null)
        {
            _budget = budget ?? new PricerBudget(maxInFlight > 0 ? maxInFlight : PricerBudget.DefaultCapacity);
            _ownsBudget = budget == null;
            _client = new RustPricingClient(null, _budget.Capacity, _budget);
            _ownerThreadId = Environment.CurrentManagedThreadId;

            int workers = Math.Max(1, _budget.Capacity);
            _queue = new BlockingCollection<Action>(new ConcurrentQueue<Action>(), Math.Max(4, workers * 4));
            _workers = new Thread[workers];
            for (int i = 0; i < workers; i++)
            {
                _workers[i] = new Thread(WorkerLoop)
                {
                    IsBackground = true,
                    Name = $"RustPricing-{i}"
                };
                _workers[i].Start();
            }
        }

        public PricerBudget Budget => _budget;

        public static Action<string> Logger
        {
            get => RustPricingClient.Logger;
            set => RustPricingClient.Logger = value;
        }

        public static double SlowCallThresholdMs
        {
            get => RustPricingClient.SlowCallThresholdMs;
            set => RustPricingClient.SlowCallThresholdMs = value;
        }

        private void WorkerLoop()
        {
            foreach (var action in _queue.GetConsumingEnumerable())
            {
                action();
            }
        }

        /// <summary>Owner-thread calls are direct; background-task calls use the warm workers.</summary>
        private T Run<T>(Func<T> f)
        {
            if (Environment.CurrentManagedThreadId == _ownerThreadId)
            {
                return f();
            }
            return Submit(f);
        }

        private T Submit<T>(Func<T> f)
        {
            using var lease = _budget.AcquireAsync(PricerPriority.Normal, TimeSpan.FromSeconds(30))
                .GetAwaiter().GetResult();
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            _queue.Add(() =>
            {
                try { tcs.SetResult(f()); }
                catch (Exception e) { tcs.SetException(e); }
            });
            return tcs.Task.GetAwaiter().GetResult();
        }

        private Task<T> SubmitAsync<T>(Func<T> f)
        {
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            var lease = _budget.AcquireAsync(PricerPriority.Normal, TimeSpan.FromSeconds(30))
                .GetAwaiter().GetResult();
            _queue.Add(() =>
            {
                try { tcs.SetResult(f()); }
                catch (Exception e) { tcs.SetException(e); }
                finally { lease.Dispose(); }
            });
            return tcs.Task;
        }

        // ── Public API, signature-compatible with the old pricing client ─────────

        public double Price(bool isCall, double s, double k, double t, double sigma,
            double price, long calcTimeUtc, string ticker, string yieldCurve = "YC",
            double dSpot = 0.0, double dSigma = 0.0, double dTime = 0.0,
            int timeSteps = 0, int spaceSteps = 0)
            => Run(() => _client.Price(isCall, s, k, t, sigma, price, calcTimeUtc, ticker,
                yieldCurve, dSpot, dSigma, dTime, timeSteps, spaceSteps));

        public double IV(bool isCall, double s, double k, double t, double price,
            long calcTimeUtc, string ticker, string yieldCurve = "YC",
            double dSpot = 0.0, double dSigma = 0.0, double dTime = 0.0,
            int timeSteps = 0, int spaceSteps = 0,
            float volMin = 0f, float volMax = 0f, float tol = 0f)
            => Run(() => _client.IV(isCall, s, k, t, price, calcTimeUtc, ticker,
                yieldCurve, dSpot, dSigma, dTime, timeSteps, spaceSteps, volMin, volMax, tol));

        public double[] Greeks(bool isCall, double s, double k, double t, double sigma, double price,
            long calcTimeUtc, string ticker, string yieldCurve = "YC",
            double dSpot = 0.0, double dSigma = 0.0, double dTime = 0.0,
            int timeSteps = 0, int spaceSteps = 0, ushort greekMask = GreekMask.All)
            => Run(() => _client.Greeks(isCall, s, k, t, sigma, price, calcTimeUtc, ticker,
                yieldCurve, dSpot, dSigma, dTime, timeSteps, spaceSteps, greekMask));

        public double Delta(bool isCall, double s, double k, double t, double sigma,
            double price, long calcTimeUtc, string ticker, string yieldCurve = "YC",
            double dSpot = 0.0, double dSigma = 0.0, double dTime = 0.0,
            int timeSteps = 0, int spaceSteps = 0)
            => Run(() => _client.Delta(isCall, s, k, t, sigma, price, calcTimeUtc, ticker,
                yieldCurve, dSpot, dSigma, dTime, timeSteps, spaceSteps));

        public double Gamma(bool isCall, double s, double k, double t, double sigma,
            double price, long calcTimeUtc, string ticker, string yieldCurve = "YC",
            double dSpot = 0.0, double dSigma = 0.0, double dTime = 0.0,
            int timeSteps = 0, int spaceSteps = 0)
            => Run(() => _client.Gamma(isCall, s, k, t, sigma, price, calcTimeUtc, ticker,
                yieldCurve, dSpot, dSigma, dTime, timeSteps, spaceSteps));

        public double Theta(bool isCall, double s, double k, double t, double sigma,
            double price, long calcTimeUtc, string ticker, string yieldCurve = "YC",
            double dSpot = 0.0, double dSigma = 0.0, double dTime = 0.0,
            int timeSteps = 0, int spaceSteps = 0)
            => Run(() => _client.Theta(isCall, s, k, t, sigma, price, calcTimeUtc, ticker,
                yieldCurve, dSpot, dSigma, dTime, timeSteps, spaceSteps));

        public double Vega(bool isCall, double s, double k, double t, double sigma,
            double price, long calcTimeUtc, string ticker, string yieldCurve = "YC",
            double dSpot = 0.0, double dSigma = 0.0, double dTime = 0.0,
            int timeSteps = 0, int spaceSteps = 0)
            => Run(() => _client.Vega(isCall, s, k, t, sigma, price, calcTimeUtc, ticker,
                yieldCurve, dSpot, dSigma, dTime, timeSteps, spaceSteps));

        public double Speed(bool isCall, double s, double k, double t, double sigma,
            double price, long calcTimeUtc, string ticker, string yieldCurve = "YC",
            double dSpot = 0.0, double dSigma = 0.0, double dTime = 0.0,
            int timeSteps = 0, int spaceSteps = 0)
            => Run(() => _client.Speed(isCall, s, k, t, sigma, price, calcTimeUtc, ticker,
                yieldCurve, dSpot, dSigma, dTime, timeSteps, spaceSteps));

        public double GammaDecay(bool isCall, double s, double k, double t, double sigma,
            double price, long calcTimeUtc, string ticker, string yieldCurve = "YC",
            double dSpot = 0.0, double dSigma = 0.0, double dTime = 0.0,
            int timeSteps = 0, int spaceSteps = 0)
            => Run(() => _client.GammaDecay(isCall, s, k, t, sigma, price, calcTimeUtc, ticker,
                yieldCurve, dSpot, dSigma, dTime, timeSteps, spaceSteps));

        public double GammaVol(bool isCall, double s, double k, double t, double sigma,
            double price, long calcTimeUtc, string ticker, string yieldCurve = "YC",
            double dSpot = 0.0, double dSigma = 0.0, double dTime = 0.0,
            int timeSteps = 0, int spaceSteps = 0)
            => Run(() => _client.GammaVol(isCall, s, k, t, sigma, price, calcTimeUtc, ticker,
                yieldCurve, dSpot, dSigma, dTime, timeSteps, spaceSteps));

        public double ThetaDecay(bool isCall, double s, double k, double t, double sigma,
            double price, long calcTimeUtc, string ticker, string yieldCurve = "YC",
            double dSpot = 0.0, double dSigma = 0.0, double dTime = 0.0,
            int timeSteps = 0, int spaceSteps = 0)
            => Run(() => _client.ThetaDecay(isCall, s, k, t, sigma, price, calcTimeUtc, ticker,
                yieldCurve, dSpot, dSigma, dTime, timeSteps, spaceSteps));

        public double VegaDecay(bool isCall, double s, double k, double t, double sigma,
            double price, long calcTimeUtc, string ticker, string yieldCurve = "YC",
            double dSpot = 0.0, double dSigma = 0.0, double dTime = 0.0,
            int timeSteps = 0, int spaceSteps = 0)
            => Run(() => _client.VegaDecay(isCall, s, k, t, sigma, price, calcTimeUtc, ticker,
                yieldCurve, dSpot, dSigma, dTime, timeSteps, spaceSteps));

        public double Vanna(bool isCall, double s, double k, double t, double sigma,
            double price, long calcTimeUtc, string ticker, string yieldCurve = "YC",
            double dSpot = 0.0, double dSigma = 0.0, double dTime = 0.0,
            int timeSteps = 0, int spaceSteps = 0)
            => Run(() => _client.Vanna(isCall, s, k, t, sigma, price, calcTimeUtc, ticker,
                yieldCurve, dSpot, dSigma, dTime, timeSteps, spaceSteps));

        public double Volga(bool isCall, double s, double k, double t, double sigma,
            double price, long calcTimeUtc, string ticker, string yieldCurve = "YC",
            double dSpot = 0.0, double dSigma = 0.0, double dTime = 0.0,
            int timeSteps = 0, int spaceSteps = 0)
            => Run(() => _client.Volga(isCall, s, k, t, sigma, price, calcTimeUtc, ticker,
                yieldCurve, dSpot, dSigma, dTime, timeSteps, spaceSteps));

        public double MnyFwd(double s, double k, double t, long calcTimeUtc, string ticker,
            string yieldCurve = "YC")
            => Run(() => _client.MnyFwd(s, k, t, calcTimeUtc, ticker, yieldCurve));

        /// <summary>Compatibility async entry point; the batch Greeks method is <see cref="Greeks"/>.</summary>
        public Task<double> SendAsync(
            PricingCommand command,
            bool isCall,
            double s,
            double k,
            double t,
            double sigma,
            double price,
            long calcTimeUtc,
            string ticker,
            string yieldCurve = "YC",
            double dSpot = 0.0,
            double dSigma = 0.0,
            double dTime = 0.0,
            int timeSteps = 0,
            int spaceSteps = 0,
            PricerPriority priority = PricerPriority.Normal,
            float volMin = 0f,
            float volMax = 0f,
            float ivTol = 0f)
        {
            _ = priority;
            return SubmitAsync(() => Execute(command, isCall, s, k, t, sigma, price, calcTimeUtc,
                ticker, yieldCurve, dSpot, dSigma, dTime, timeSteps, spaceSteps, volMin, volMax, ivTol));
        }

        private double Execute(PricingCommand command, bool isCall, double s, double k,
            double t, double sigma, double price, long calcTimeUtc, string ticker, string yieldCurve,
            double dSpot, double dSigma, double dTime, int timeSteps, int spaceSteps,
            float volMin, float volMax, float ivTol)
        {
            switch (command)
            {
                case PricingCommand.Price:
                    return _client.Price(isCall, s, k, t, sigma, price, calcTimeUtc, ticker,
                        yieldCurve, dSpot, dSigma, dTime, timeSteps, spaceSteps);
                case PricingCommand.IV:
                    return _client.IV(isCall, s, k, t, price, calcTimeUtc, ticker, yieldCurve,
                        dSpot, dSigma, dTime, timeSteps, spaceSteps, volMin, volMax, ivTol);
                case PricingCommand.Delta:
                    return _client.Delta(isCall, s, k, t, sigma, price, calcTimeUtc, ticker,
                        yieldCurve, dSpot, dSigma, dTime, timeSteps, spaceSteps);
                case PricingCommand.Gamma:
                    return _client.Gamma(isCall, s, k, t, sigma, price, calcTimeUtc, ticker,
                        yieldCurve, dSpot, dSigma, dTime, timeSteps, spaceSteps);
                case PricingCommand.Theta:
                    return _client.Theta(isCall, s, k, t, sigma, price, calcTimeUtc, ticker,
                        yieldCurve, dSpot, dSigma, dTime, timeSteps, spaceSteps);
                case PricingCommand.Vega:
                    return _client.Vega(isCall, s, k, t, sigma, price, calcTimeUtc, ticker,
                        yieldCurve, dSpot, dSigma, dTime, timeSteps, spaceSteps);
                case PricingCommand.Speed:
                    return _client.Speed(isCall, s, k, t, sigma, price, calcTimeUtc, ticker,
                        yieldCurve, dSpot, dSigma, dTime, timeSteps, spaceSteps);
                case PricingCommand.GammaDecay:
                    return _client.GammaDecay(isCall, s, k, t, sigma, price, calcTimeUtc, ticker,
                        yieldCurve, dSpot, dSigma, dTime, timeSteps, spaceSteps);
                case PricingCommand.GammaVol:
                    return _client.GammaVol(isCall, s, k, t, sigma, price, calcTimeUtc, ticker,
                        yieldCurve, dSpot, dSigma, dTime, timeSteps, spaceSteps);
                case PricingCommand.ThetaDecay:
                    return _client.ThetaDecay(isCall, s, k, t, sigma, price, calcTimeUtc, ticker,
                        yieldCurve, dSpot, dSigma, dTime, timeSteps, spaceSteps);
                case PricingCommand.VegaDecay:
                    return _client.VegaDecay(isCall, s, k, t, sigma, price, calcTimeUtc, ticker,
                        yieldCurve, dSpot, dSigma, dTime, timeSteps, spaceSteps);
                case PricingCommand.Vanna:
                    return _client.Vanna(isCall, s, k, t, sigma, price, calcTimeUtc, ticker,
                        yieldCurve, dSpot, dSigma, dTime, timeSteps, spaceSteps);
                case PricingCommand.Volga:
                    return _client.Volga(isCall, s, k, t, sigma, price, calcTimeUtc, ticker,
                        yieldCurve, dSpot, dSigma, dTime, timeSteps, spaceSteps);
                case PricingCommand.MnyFwd:
                    return _client.MnyFwd(s, k, t, calcTimeUtc, ticker, yieldCurve);
                default:
                    throw new NotSupportedException($"Use Greeks() for {command}");
            }
        }

        public (long lateReplies, long timeouts, long malformed) TransportSnapshot() => (0, 0, 0);

        public static (long calls, double totalMs) Snapshot() => RustPricingClient.Snapshot();

        public static (long calls, double totalMs) Delta(long callsBefore, double totalMsBefore)
            => RustPricingClient.Delta(callsBefore, totalMsBefore);

        public static void ResetStats() => RustPricingClient.ResetStats();

        public static string StatsSnapshot() => RustPricingClient.StatsSnapshot();

        public static string StatsSinceLast() => RustPricingClient.StatsSinceLast();

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

            _queue.CompleteAdding();
            foreach (var worker in _workers)
            {
                try { worker.Join(500); } catch { /* shutting down */ }
            }
            _queue.Dispose();
            _client.Dispose();
            if (_ownsBudget) _budget.Dispose();
        }
    }
}
