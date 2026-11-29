using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace UniversalDownloader.Services
{
    /// <summary>
    /// Adaptive per-host concurrency controller and backoff tracker.
    /// Inspired by Prism Download Manager's HostLimits architecture.
    /// Protects against server bans, 429 Too Many Requests, and adapts to server limits.
    /// </summary>
    public class HostLimits
    {
        private static readonly Lazy<HostLimits> _instance = new(() => new HostLimits());
        public static HostLimits Instance => _instance.Value;

        public const int DefaultGlobalLimitPerHost = 16;
        public const int MinLimitPerHost = 1;

        private class HostState
        {
            public int CurrentMaxConnections = DefaultGlobalLimitPerHost;
            public int ActiveConnections = 0;
            public DateTime LastRateLimited = DateTime.MinValue;
            public TimeSpan BackoffDuration = TimeSpan.Zero;
            public int ConsecutiveSuccesses = 0;
            public readonly SemaphoreSlim Semaphore = new(DefaultGlobalLimitPerHost, 64);
        }

        private readonly ConcurrentDictionary<string, HostState> _hosts = new(StringComparer.OrdinalIgnoreCase);

        private HostState GetState(string host)
        {
            return _hosts.GetOrAdd(host, _ => new HostState());
        }

        public int GetMaxConnectionsForHost(string host, int userConfiguredMax = DefaultGlobalLimitPerHost)
        {
            if (string.IsNullOrWhiteSpace(host)) return userConfiguredMax;
            var state = GetState(host);
            return Math.Min(state.CurrentMaxConnections, userConfiguredMax);
        }

        public async Task<IDisposable> AcquireSlotAsync(string host, int userConfiguredMax, CancellationToken ct)
        {
            var state = GetState(host);

            // Check if host is currently under backoff
            if (state.BackoffDuration > TimeSpan.Zero)
            {
                var elapsed = DateTime.UtcNow - state.LastRateLimited;
                if (elapsed < state.BackoffDuration)
                {
                    var waitTime = state.BackoffDuration - elapsed;
                    await Task.Delay(waitTime, ct);
                }
            }

            await state.Semaphore.WaitAsync(ct);
            Interlocked.Increment(ref state.ActiveConnections);

            return new SlotReleaser(() =>
            {
                Interlocked.Decrement(ref state.ActiveConnections);
                try
                {
                    state.Semaphore.Release();
                }
                catch (SemaphoreFullException) { }
            });
        }

        public void ReportRateLimit(string host)
        {
            if (string.IsNullOrWhiteSpace(host)) return;
            var state = GetState(host);

            lock (state)
            {
                state.ConsecutiveSuccesses = 0;
                // Halve the allowed connections down to minimum 1
                state.CurrentMaxConnections = Math.Max(MinLimitPerHost, state.CurrentMaxConnections / 2);
                
                // Exponential backoff up to 30 seconds
                if (state.BackoffDuration == TimeSpan.Zero)
                    state.BackoffDuration = TimeSpan.FromSeconds(2);
                else
                    state.BackoffDuration = TimeSpan.FromSeconds(Math.Min(30, state.BackoffDuration.TotalSeconds * 2));

                state.LastRateLimited = DateTime.UtcNow;
            }
        }

        public void ReportSuccess(string host, int userConfiguredMax = DefaultGlobalLimitPerHost)
        {
            if (string.IsNullOrWhiteSpace(host)) return;
            var state = GetState(host);

            lock (state)
            {
                state.ConsecutiveSuccesses++;
                // Gradually recover connection limit after 10 consecutive clean requests
                if (state.ConsecutiveSuccesses > 10 && state.CurrentMaxConnections < userConfiguredMax)
                {
                    state.CurrentMaxConnections = Math.Min(userConfiguredMax, state.CurrentMaxConnections + 1);
                    state.ConsecutiveSuccesses = 0;
                    state.BackoffDuration = TimeSpan.Zero;
                }
            }
        }

        private sealed class SlotReleaser : IDisposable
        {
            private Action? _release;
            public SlotReleaser(Action release) => _release = release;
            public void Dispose()
            {
                Interlocked.Exchange(ref _release, null)?.Invoke();
            }
        }
    }
}
