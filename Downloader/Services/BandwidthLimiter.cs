using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace UniversalDownloader.Services
{
    /// <summary>
    /// Token-bucket bandwidth rate limiter for capping download speeds.
    /// Supports dynamic speed adjustment (e.g. 1 MB/s, 5 MB/s, Unlimited).
    /// </summary>
    public class BandwidthLimiter
    {
        private static readonly Lazy<BandwidthLimiter> _instance = new(() => new BandwidthLimiter());
        public static BandwidthLimiter Instance => _instance.Value;

        private long _maxBytesPerSecond = 0; // 0 = Unlimited
        private double _availableTokens = 0;
        private readonly Stopwatch _stopwatch = Stopwatch.StartNew();
        private double _lastRefillMs = 0;
        private readonly object _syncLock = new();

        /// <summary>
        /// Max bytes per second. Set to 0 for unlimited.
        /// </summary>
        public long MaxBytesPerSecond
        {
            get => Interlocked.Read(ref _maxBytesPerSecond);
            set
            {
                Interlocked.Exchange(ref _maxBytesPerSecond, Math.Max(0, value));
                lock (_syncLock)
                {
                    _availableTokens = Math.Min(_availableTokens, Math.Max(65536, value));
                }
            }
        }

        public async Task ConsumeAsync(int byteCount, CancellationToken ct)
        {
            long limit = MaxBytesPerSecond;
            if (limit <= 0 || byteCount <= 0) return;

            while (true)
            {
                ct.ThrowIfCancellationRequested();
                double waitMs = 0;

                lock (_syncLock)
                {
                    double currentMs = _stopwatch.Elapsed.TotalMilliseconds;
                    double elapsedMs = Math.Max(0, currentMs - _lastRefillMs);
                    _lastRefillMs = currentMs;

                    // Refill tokens
                    double tokensToAdd = elapsedMs * (limit / 1000.0);
                    _availableTokens = Math.Min(limit * 2.0, _availableTokens + tokensToAdd);

                    if (_availableTokens >= byteCount)
                    {
                        _availableTokens -= byteCount;
                        return;
                    }

                    double needed = byteCount - _availableTokens;
                    waitMs = (needed / (limit / 1000.0));
                }

                if (waitMs > 1)
                {
                    await Task.Delay((int)Math.Ceiling(waitMs), ct);
                }
            }
        }
    }
}
