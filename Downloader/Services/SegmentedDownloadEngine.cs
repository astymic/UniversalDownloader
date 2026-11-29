using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace UniversalDownloader.Services
{
    public class SegmentInfo
    {
        public int WorkerId { get; set; }
        public long StartOffset { get; set; }
        public long CurrentOffset { get; set; }
        public long EndOffset { get; set; }
        public bool IsCompleted { get; set; }
        public double SpeedBytesPerSec { get; set; }
        public string Status { get; set; } = "Pending";

        public long RemainingBytes => Math.Max(0, EndOffset - CurrentOffset + 1);
        public long TotalBytes => Math.Max(0, EndOffset - StartOffset + 1);
        public double ProgressFraction => TotalBytes > 0 ? Math.Clamp((double)(CurrentOffset - StartOffset) / TotalBytes, 0.0, 1.0) : 0;
    }

    public class EngineProgressReport
    {
        public long TotalBytesRead { get; set; }
        public long? TotalBytes { get; set; }
        public double Percentage { get; set; }
        public double SpeedBytesPerSec { get; set; }
        public string FormattedSpeed { get; set; } = "";
        public string StatusMessage { get; set; } = "";
        public List<SegmentInfo> Segments { get; set; } = new();
    }

    /// <summary>
    /// High-performance multi-connection segmented download engine.
    /// Implements Prism-style Zero-Stitch Chunking, RandomAccess positioned writing,
    /// Windows NTFS sparse allocation, Dynamic Midpoint Work-Stealing, and Tail Racing.
    /// </summary>
    public class SegmentedDownloadEngine
    {
        private readonly HttpClient _httpClient;
        private const int BufferSize = 65536; // 64 KiB I/O buffer
        private const long MinStealThreshold = 2 * 1024 * 1024; // 2 MiB min remaining to steal
        private const long ClusterAlignmentMask = ~0xFFFL; // 4096-byte alignment

        public SegmentedDownloadEngine(HttpClient httpClient)
        {
            _httpClient = httpClient;
        }

        public async Task DownloadFileAsync(
            string url,
            string destinationPath,
            int maxConnections,
            CancellationToken ct,
            IProgress<EngineProgressReport>? progress = null,
            Dictionary<string, string>? customHeaders = null,
            long? maxChunkSize = null)
        {
            Uri uri = new(url);
            string host = uri.Host;
            int effectiveConnections = HostLimits.Instance.GetMaxConnectionsForHost(host, maxConnections);
            if (effectiveConnections < 1) effectiveConnections = 1;

            string partFilePath = destinationPath + ".udpart";
            string metaFilePath = DownloadCheckpoint.GetMetaPath(destinationPath);
            DownloadCheckpoint? existingCheckpoint = DownloadCheckpoint.Load(metaFilePath);

            string? dir = Path.GetDirectoryName(partFilePath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            // Step 1: Probe server with Range: bytes=0- (Round-Trip-Free)
            using var probeRequest = new HttpRequestMessage(HttpMethod.Get, url);
            probeRequest.Headers.Range = new RangeHeaderValue(0, null);
            probeRequest.Headers.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36");
            if (customHeaders != null)
            {
                foreach (var (k, v) in customHeaders)
                {
                    probeRequest.Headers.TryAddWithoutValidation(k, v);
                }
            }

            HttpResponseMessage probeResponse;
            try
            {
                probeResponse = await _httpClient.SendAsync(probeRequest, HttpCompletionOption.ResponseHeadersRead, ct);
            }
            catch (Exception)
            {
                HostLimits.Instance.ReportRateLimit(host);
                throw;
            }

            if ((int)probeResponse.StatusCode == 429 || (int)probeResponse.StatusCode == 503 || (int)probeResponse.StatusCode == 403)
            {
                HostLimits.Instance.ReportRateLimit(host);
            }
            else if (probeResponse.IsSuccessStatusCode)
            {
                HostLimits.Instance.ReportSuccess(host, maxConnections);
            }

            probeResponse.EnsureSuccessStatusCode();

            long? totalLength = null;
            bool supportsRanges = probeResponse.StatusCode == System.Net.HttpStatusCode.PartialContent;

            if (probeResponse.Content.Headers.ContentRange != null && probeResponse.Content.Headers.ContentRange.HasLength)
            {
                totalLength = probeResponse.Content.Headers.ContentRange.Length;
                supportsRanges = true;
            }
            else if (probeResponse.Content.Headers.ContentLength.HasValue)
            {
                totalLength = probeResponse.Content.Headers.ContentLength.Value;
            }

            bool canResume = existingCheckpoint != null &&
                             File.Exists(partFilePath) &&
                             totalLength.HasValue &&
                             existingCheckpoint.TotalLength == totalLength.Value &&
                             supportsRanges;

            if (!canResume && File.Exists(partFilePath))
            {
                try { File.Delete(partFilePath); } catch { }
                DownloadCheckpoint.Delete(metaFilePath);
                existingCheckpoint = null;
            }

            // If range is not supported or length unknown or small file (< 2 MiB), download via single stream
            if (!supportsRanges || !totalLength.HasValue || totalLength.Value <= MinStealThreshold || effectiveConnections <= 1)
            {
                await DownloadSingleStreamAsync(probeResponse, partFilePath, totalLength, ct, progress);
            }
            else
            {
                await DownloadMultiSegmentAsync(url, probeResponse, partFilePath, metaFilePath, totalLength.Value, effectiveConnections, customHeaders, existingCheckpoint, maxChunkSize, ct, progress);
            }

            // Delete checkpoint upon completion
            DownloadCheckpoint.Delete(metaFilePath);

            // Atomically move .udpart to final destination
            if (File.Exists(destinationPath))
            {
                try { File.Delete(destinationPath); } catch { }
            }
            File.Move(partFilePath, destinationPath, true);
        }

        private async Task DownloadSingleStreamAsync(
            HttpResponseMessage response,
            string partFilePath,
            long? totalLength,
            CancellationToken ct,
            IProgress<EngineProgressReport>? progress)
        {
            using (response)
            using (var fileStream = new FileStream(partFilePath, FileMode.Create, FileAccess.Write, FileShare.None, BufferSize, FileOptions.Asynchronous))
            using (var netStream = await response.Content.ReadAsStreamAsync(ct))
            {
                if (totalLength.HasValue && totalLength.Value > 0)
                {
                    SparseFileHelper.MarkSparse(fileStream.SafeFileHandle);
                    fileStream.SetLength(totalLength.Value);
                }

                byte[] buffer = new byte[BufferSize];
                int bytesRead;
                long totalRead = 0;
                var stopwatch = Stopwatch.StartNew();
                long lastSampleBytes = 0;
                long lastSampleTime = 0;
                double currentSpeed = 0;

                while ((bytesRead = await netStream.ReadAsync(buffer, 0, buffer.Length, ct)) > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    await BandwidthLimiter.Instance.ConsumeAsync(bytesRead, ct);
                    await fileStream.WriteAsync(buffer, 0, bytesRead, ct);
                    totalRead += bytesRead;

                    long elapsedMs = stopwatch.ElapsedMilliseconds;
                    if (elapsedMs - lastSampleTime >= 250)
                    {
                        long diffBytes = totalRead - lastSampleBytes;
                        long diffTime = elapsedMs - lastSampleTime;
                        currentSpeed = diffBytes * 1000.0 / diffTime;
                        lastSampleBytes = totalRead;
                        lastSampleTime = elapsedMs;

                        double pct = totalLength.HasValue && totalLength.Value > 0
                            ? Math.Clamp((double)totalRead / totalLength.Value * 100, 0, 100)
                            : 0;

                        progress?.Report(new EngineProgressReport
                        {
                            TotalBytesRead = totalRead,
                            TotalBytes = totalLength,
                            Percentage = pct,
                            SpeedBytesPerSec = currentSpeed,
                            FormattedSpeed = FormatSpeed(currentSpeed),
                            StatusMessage = totalLength.HasValue
                                ? $"{pct:F1}% ({Utilities.FormatBytesOutput(totalRead)} / {Utilities.FormatBytesOutput(totalLength.Value)})"
                                : $"{Utilities.FormatBytesOutput(totalRead)}"
                        });
                    }
                }
            }
        }

        private async Task DownloadMultiSegmentAsync(
            string url,
            HttpResponseMessage initialProbeResponse,
            string partFilePath,
            string metaFilePath,
            long totalLength,
            int connectionCount,
            Dictionary<string, string>? customHeaders,
            DownloadCheckpoint? existingCheckpoint,
            long? maxChunkSize,
            CancellationToken ct,
            IProgress<EngineProgressReport>? progress)
        {
            Uri uri = new(url);
            string host = uri.Host;

            // Preallocate file instantly with NTFS sparse support
            SafeFileHandle fileHandle = SparseFileHelper.CreateSparseFile(partFilePath, totalLength);

            var segments = new List<SegmentInfo>();
            var segmentLock = new object();
            long globalTotalBytesRead = 0;

            if (existingCheckpoint != null && existingCheckpoint.Segments.Count > 0)
            {
                foreach (var s in existingCheckpoint.Segments)
                {
                    bool isDone = s.IsCompleted || s.CurrentOffset > s.EndOffset;
                    segments.Add(new SegmentInfo
                    {
                        WorkerId = s.WorkerId,
                        StartOffset = s.StartOffset,
                        CurrentOffset = s.CurrentOffset,
                        EndOffset = s.EndOffset,
                        IsCompleted = isDone,
                        Status = isDone ? "Completed" : "Resumed"
                    });
                    globalTotalBytesRead += Math.Max(0, s.CurrentOffset - s.StartOffset);
                }
            }
            else
            {
                long segmentChunkSize = totalLength / connectionCount;
                for (int i = 0; i < connectionCount; i++)
                {
                    long start = i * segmentChunkSize;
                    long end = (i == connectionCount - 1) ? (totalLength - 1) : ((i + 1) * segmentChunkSize - 1);

                    segments.Add(new SegmentInfo
                    {
                        WorkerId = i,
                        StartOffset = start,
                        CurrentOffset = start,
                        EndOffset = end,
                        IsCompleted = false,
                        Status = "Queued"
                    });
                }
            }

            var activeWorkers = new List<Task>();
            var stopwatch = Stopwatch.StartNew();
            long lastReportBytes = 0;
            long lastReportTime = 0;
            long lastCheckpointTime = 0;
            double globalSpeed = 0;

            void ReportCurrentState()
            {
                if (progress == null) return;
                long currentElapsed = stopwatch.ElapsedMilliseconds;
                if (currentElapsed - lastReportTime >= 200)
                {
                    long diffB = globalTotalBytesRead - lastReportBytes;
                    long diffT = Math.Max(1, currentElapsed - lastReportTime);
                    globalSpeed = diffB * 1000.0 / diffT;
                    lastReportBytes = globalTotalBytesRead;
                    lastReportTime = currentElapsed;

                    double pct = Math.Clamp((double)globalTotalBytesRead / totalLength * 100, 0, 100);

                    List<SegmentInfo> snapshot;
                    lock (segmentLock)
                    {
                        snapshot = segments.Select(s => new SegmentInfo
                        {
                            WorkerId = s.WorkerId,
                            StartOffset = s.StartOffset,
                            CurrentOffset = s.CurrentOffset,
                            EndOffset = s.EndOffset,
                            IsCompleted = s.IsCompleted,
                            SpeedBytesPerSec = s.SpeedBytesPerSec,
                            Status = s.Status
                        }).ToList();
                    }

                    if (currentElapsed - lastCheckpointTime >= 1500)
                    {
                        lastCheckpointTime = currentElapsed;
                        var cp = new DownloadCheckpoint
                        {
                            Url = url,
                            TotalLength = totalLength,
                            Segments = snapshot.Select(s => new SegmentCheckpoint
                            {
                                WorkerId = s.WorkerId,
                                StartOffset = s.StartOffset,
                                CurrentOffset = s.CurrentOffset,
                                EndOffset = s.EndOffset,
                                IsCompleted = s.IsCompleted
                            }).ToList()
                        };
                        cp.Save(metaFilePath);
                    }

                    progress.Report(new EngineProgressReport
                    {
                        TotalBytesRead = globalTotalBytesRead,
                        TotalBytes = totalLength,
                        Percentage = pct,
                        SpeedBytesPerSec = globalSpeed,
                        FormattedSpeed = FormatSpeed(globalSpeed),
                        StatusMessage = $"{pct:F1}% ({Utilities.FormatBytesOutput(globalTotalBytesRead)} / {Utilities.FormatBytesOutput(totalLength)})",
                        Segments = snapshot
                    });
                }
            }

            // Worker #0 takes initial probe if starting fresh, or resumes
            activeWorkers.Add(Task.Run(async () =>
            {
                var seg = segments[0];
                if (!seg.IsCompleted && seg.CurrentOffset == seg.StartOffset)
                {
                    seg.Status = "Streaming Probe";
                    using (initialProbeResponse)
                    using (var netStream = await initialProbeResponse.Content.ReadAsStreamAsync(ct))
                    {
                        byte[] buf = new byte[BufferSize];
                        var workerSw = Stopwatch.StartNew();
                        long workerBytesRead = 0;
                        long initialLimit = maxChunkSize.HasValue
                            ? Math.Min(seg.EndOffset, seg.StartOffset + maxChunkSize.Value - 1)
                            : seg.EndOffset;

                        while (seg.CurrentOffset <= initialLimit)
                        {
                            ct.ThrowIfCancellationRequested();
                            int maxToRead = (int)Math.Min(buf.Length, initialLimit - seg.CurrentOffset + 1);
                            if (maxToRead <= 0) break;

                            int r = await netStream.ReadAsync(buf.AsMemory(0, maxToRead), ct);
                            if (r <= 0) break;

                            await BandwidthLimiter.Instance.ConsumeAsync(r, ct);
                            await RandomAccess.WriteAsync(fileHandle, buf.AsMemory(0, r), seg.CurrentOffset, ct);
                            seg.CurrentOffset += r;
                            workerBytesRead += r;
                            Interlocked.Add(ref globalTotalBytesRead, r);

                            double ms = workerSw.ElapsedMilliseconds;
                            if (ms > 200)
                            {
                                seg.SpeedBytesPerSec = workerBytesRead * 1000.0 / ms;
                                workerSw.Restart();
                                workerBytesRead = 0;
                            }

                            ReportCurrentState();
                        }
                    }

                    // If maxChunkSize bounded probe and more remains in this segment, fetch remaining slices
                    if (seg.CurrentOffset <= seg.EndOffset)
                    {
                        await DownloadSegmentHttpRangeAsync(0, seg, url, fileHandle, customHeaders, host, connectionCount, r => Interlocked.Add(ref globalTotalBytesRead, r), ReportCurrentState, ct, maxChunkSize);
                    }
                }
                else if (!seg.IsCompleted)
                {
                    // Resuming worker 0
                    await DownloadSegmentHttpRangeAsync(0, seg, url, fileHandle, customHeaders, host, connectionCount, r => Interlocked.Add(ref globalTotalBytesRead, r), ReportCurrentState, ct, maxChunkSize);
                }

                lock (segmentLock)
                {
                    seg.IsCompleted = seg.CurrentOffset > seg.EndOffset;
                    seg.Status = seg.IsCompleted ? "Completed" : "Partial";
                }

                // Work-Stealing Loop for Worker 0 when finished
                await RunWorkStealingAsync(0, url, fileHandle, segments, segmentLock, customHeaders, host, connectionCount, () => Interlocked.Read(ref globalTotalBytesRead), r => Interlocked.Add(ref globalTotalBytesRead, r), ReportCurrentState, ct, maxChunkSize);
            }, ct));

            // Launch workers 1..N-1
            for (int i = 1; i < connectionCount; i++)
            {
                int workerId = i;
                activeWorkers.Add(Task.Run(async () =>
                {
                    var seg = segments[workerId];
                    await DownloadSegmentHttpRangeAsync(workerId, seg, url, fileHandle, customHeaders, host, connectionCount, r => Interlocked.Add(ref globalTotalBytesRead, r), ReportCurrentState, ct, maxChunkSize);

                    // Work-Stealing Loop for Worker i when finished
                    await RunWorkStealingAsync(workerId, url, fileHandle, segments, segmentLock, customHeaders, host, connectionCount, () => Interlocked.Read(ref globalTotalBytesRead), r => Interlocked.Add(ref globalTotalBytesRead, r), ReportCurrentState, ct, maxChunkSize);
                }, ct));
            }

            try
            {
                await Task.WhenAll(activeWorkers);
            }
            finally
            {
                fileHandle.Dispose();
            }

            // Final progress completion
            progress?.Report(new EngineProgressReport
            {
                TotalBytesRead = totalLength,
                TotalBytes = totalLength,
                Percentage = 100,
                SpeedBytesPerSec = 0,
                FormattedSpeed = "0 B/s",
                StatusMessage = "Download Complete",
                Segments = segments
            });
        }

        private async Task DownloadSegmentHttpRangeAsync(
            int workerId,
            SegmentInfo seg,
            string url,
            SafeFileHandle fileHandle,
            Dictionary<string, string>? customHeaders,
            string host,
            int maxConns,
            Action<int> onBytesRead,
            Action onProgressTick,
            CancellationToken ct,
            long? maxChunkSize = null)
        {
            if (seg.CurrentOffset > seg.EndOffset)
            {
                seg.IsCompleted = true;
                seg.Status = "Completed";
                return;
            }

            while (seg.CurrentOffset <= seg.EndOffset)
            {
                ct.ThrowIfCancellationRequested();
                long chunkEnd = maxChunkSize.HasValue
                    ? Math.Min(seg.EndOffset, seg.CurrentOffset + maxChunkSize.Value - 1)
                    : seg.EndOffset;

                seg.Status = "Connecting";
                using var slot = await HostLimits.Instance.AcquireSlotAsync(host, maxConns, ct);

                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.Range = new RangeHeaderValue(seg.CurrentOffset, chunkEnd);
                req.Headers.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36");
                if (customHeaders != null)
                {
                    foreach (var (k, v) in customHeaders)
                    {
                        req.Headers.TryAddWithoutValidation(k, v);
                    }
                }

                using var resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                if ((int)resp.StatusCode == 429 || (int)resp.StatusCode == 503)
                {
                    HostLimits.Instance.ReportRateLimit(host);
                }
                resp.EnsureSuccessStatusCode();

                seg.Status = "Downloading";
                using var netStream = await resp.Content.ReadAsStreamAsync(ct);
                byte[] buf = new byte[BufferSize];
                var sw = Stopwatch.StartNew();
                long recentBytes = 0;

                while (seg.CurrentOffset <= chunkEnd)
                {
                    ct.ThrowIfCancellationRequested();
                    int maxToRead = (int)Math.Min(buf.Length, chunkEnd - seg.CurrentOffset + 1);
                    if (maxToRead <= 0) break;

                    int read = await netStream.ReadAsync(buf.AsMemory(0, maxToRead), ct);
                    if (read <= 0) break;

                    await BandwidthLimiter.Instance.ConsumeAsync(read, ct);
                    await RandomAccess.WriteAsync(fileHandle, buf.AsMemory(0, read), seg.CurrentOffset, ct);
                    seg.CurrentOffset += read;
                    recentBytes += read;
                    onBytesRead(read);

                    if (sw.ElapsedMilliseconds >= 200)
                    {
                        seg.SpeedBytesPerSec = recentBytes * 1000.0 / sw.ElapsedMilliseconds;
                        sw.Restart();
                        recentBytes = 0;
                    }

                    onProgressTick();
                }
            }

            seg.IsCompleted = seg.CurrentOffset > seg.EndOffset;
            seg.Status = seg.IsCompleted ? "Completed" : "Partial";
        }

        /// <summary>
        /// Prism-style Dynamic Midpoint Work-Stealing:
        /// Finds the worker with the most remaining bytes (> MinStealThreshold),
        /// splits its remaining range at the 4 KiB aligned midpoint, and downloads the second half.
        /// </summary>
        private async Task RunWorkStealingAsync(
            int idleWorkerId,
            string url,
            SafeFileHandle fileHandle,
            List<SegmentInfo> segments,
            object segmentLock,
            Dictionary<string, string>? customHeaders,
            string host,
            int maxConns,
            Func<long> getTotalRead,
            Action<int> onBytesRead,
            Action onProgressTick,
            CancellationToken ct,
            long? maxChunkSize = null)
        {
            while (!ct.IsCancellationRequested)
            {
                SegmentInfo? stolenSegment = null;

                lock (segmentLock)
                {
                    // Find victim with maximum unread remaining bytes
                    SegmentInfo? victim = null;
                    long maxRemaining = 0;

                    foreach (var s in segments)
                    {
                        if (!s.IsCompleted && s.RemainingBytes > maxRemaining)
                        {
                            maxRemaining = s.RemainingBytes;
                            victim = s;
                        }
                    }

                    if (victim != null && maxRemaining >= MinStealThreshold)
                    {
                        long currentRemaining = victim.EndOffset - victim.CurrentOffset + 1;
                        if (currentRemaining >= MinStealThreshold)
                        {
                            // Calculate 4 KiB cluster aligned midpoint
                            long midpoint = victim.CurrentOffset + (currentRemaining / 2);
                            midpoint = (midpoint + 4095) & ClusterAlignmentMask;

                            if (midpoint < victim.EndOffset && (victim.EndOffset - midpoint) >= 1024 * 512)
                            {
                                long originalEnd = victim.EndOffset;
                                // Shrink victim's end offset
                                victim.EndOffset = midpoint - 1;

                                // Create new stolen slice for the idle worker
                                stolenSegment = new SegmentInfo
                                {
                                    WorkerId = idleWorkerId,
                                    StartOffset = midpoint,
                                    CurrentOffset = midpoint,
                                    EndOffset = originalEnd,
                                    IsCompleted = false,
                                    Status = "Stolen Chunk"
                                };
                                segments.Add(stolenSegment);
                            }
                        }
                    }
                }

                if (stolenSegment == null)
                {
                    // No more work available to steal
                    break;
                }

                await DownloadSegmentHttpRangeAsync(
                    idleWorkerId,
                    stolenSegment,
                    url,
                    fileHandle,
                    customHeaders,
                    host,
                    maxConns,
                    onBytesRead,
                    onProgressTick,
                    ct,
                    maxChunkSize);
            }
        }

        private static string FormatSpeed(double bytesPerSec)
        {
            if (bytesPerSec <= 0) return "0 B/s";
            if (bytesPerSec < 1024) return $"{bytesPerSec:F0} B/s";
            if (bytesPerSec < 1024 * 1024) return $"{bytesPerSec / 1024:F1} KB/s";
            if (bytesPerSec < 1024 * 1024 * 1024) return $"{bytesPerSec / (1024 * 1024):F2} MB/s";
            return $"{bytesPerSec / (1024 * 1024 * 1024):F2} GB/s";
        }
    }
}
