using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace UniversalDownloader.Services
{
    public class MediaFormat
    {
        public string FormatId { get; set; } = "";
        public string Url { get; set; } = "";
        public string Ext { get; set; } = "";
        public string? VCodec { get; set; }
        public string? ACodec { get; set; }
        public int? Width { get; set; }
        public int? Height { get; set; }
        public double? Fps { get; set; }
        public double? Tbr { get; set; }
        public double? Abr { get; set; }
        public double? Vbr { get; set; }
        public long? Filesize { get; set; }
        public string? Protocol { get; set; }
        public Dictionary<string, string> HttpHeaders { get; set; } = new(StringComparer.OrdinalIgnoreCase);

        public bool IsVideoOnly => !string.IsNullOrEmpty(VCodec) && VCodec != "none" && (string.IsNullOrEmpty(ACodec) || ACodec == "none");
        public bool IsAudioOnly => !string.IsNullOrEmpty(ACodec) && ACodec != "none" && (string.IsNullOrEmpty(VCodec) || VCodec == "none");
        public bool IsMuxed => !string.IsNullOrEmpty(VCodec) && VCodec != "none" && !string.IsNullOrEmpty(ACodec) && ACodec != "none";

        public bool IsDirectHttp =>
            !string.IsNullOrWhiteSpace(Url) &&
            (Url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || Url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) &&
            (string.IsNullOrEmpty(Protocol) || Protocol.StartsWith("http", StringComparison.OrdinalIgnoreCase)) &&
            !Url.Contains(".m3u8") && !Url.Contains(".mpd");
    }

    public class MediaProbeResult
    {
        public string Id { get; set; } = "";
        public string Title { get; set; } = "";
        public string? Uploader { get; set; }
        public double? Duration { get; set; }
        public string? WebpageUrl { get; set; }
        public bool IsLive { get; set; }
        public bool HasDrm { get; set; }
        public List<MediaFormat> Formats { get; set; } = new();
        public List<VideoChapter> Chapters { get; set; } = new();
    }

    /// <summary>
    /// Implements Prism-style Accelerated Media Downloading:
    /// 1. Probes formats via yt-dlp -J.
    /// 2. Bypasses bandwidth throttling by executing bounded 10 MiB parallel range requests on direct HTTP streams.
    /// 3. Concurrently downloads video and audio streams using SegmentedDownloadEngine.
    /// 4. Injects privacy-preserving SponsorBlock chapters.
    /// 5. Performs lossless FFmpeg stream-copy muxing (-c copy) in seconds.
    /// 6. Falls back to standard yt-dlp if stream is live, DRM-protected, or unaccelerable.
    /// </summary>
    public class AcceleratedMediaDownloadService
    {
        private readonly DependencyManager _dependencyManager;
        private readonly HttpClient _httpClient;
        private readonly VideoPostProcessingService _postProcessingService;
        public const long ChunkSize = 10 * 1024 * 1024; // 10 MiB bounded range requests to bypass throttling

        public AcceleratedMediaDownloadService(DependencyManager dependencyManager, HttpClient httpClient)
        {
            _dependencyManager = dependencyManager;
            _httpClient = httpClient;
            _postProcessingService = new VideoPostProcessingService(dependencyManager);
        }

        public async Task<MediaProbeResult?> ProbeMediaAsync(string url, CancellationToken ct)
        {
            string ytdlpPath = _dependencyManager.YtDlpExecutablePath;
            if (!File.Exists(ytdlpPath)) return null;

            var psi = new ProcessStartInfo
            {
                FileName = ytdlpPath,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
                StandardErrorEncoding = System.Text.Encoding.UTF8
            };

            psi.ArgumentList.Add("-J");
            psi.ArgumentList.Add("--no-warnings");
            psi.ArgumentList.Add("--flat-playlist=false");
            psi.ArgumentList.Add(url);

            using var proc = Process.Start(psi);
            if (proc == null) return null;

            var stdoutTask = proc.StandardOutput.ReadToEndAsync();
            var stderrTask = proc.StandardError.ReadToEndAsync();

            await Task.WhenAll(stdoutTask, stderrTask);
            await proc.WaitForExitAsync(ct);

            if (proc.ExitCode != 0 || string.IsNullOrWhiteSpace(stdoutTask.Result))
            {
                return null;
            }

            try
            {
                var json = JObject.Parse(stdoutTask.Result);
                var result = new MediaProbeResult
                {
                    Id = json["id"]?.ToString() ?? "",
                    Title = json["title"]?.ToString() ?? "media",
                    Uploader = json["uploader"]?.ToString() ?? json["channel"]?.ToString(),
                    Duration = json["duration"]?.Value<double>(),
                    WebpageUrl = json["webpage_url"]?.ToString() ?? url,
                    IsLive = json["is_live"]?.Value<bool>() ?? false,
                    HasDrm = json["_has_drm"]?.Value<bool>() ?? false
                };

                if (json["formats"] is JArray formatsArray)
                {
                    foreach (var fToken in formatsArray)
                    {
                        var f = new MediaFormat
                        {
                            FormatId = fToken["format_id"]?.ToString() ?? "",
                            Url = fToken["url"]?.ToString() ?? "",
                            Ext = fToken["ext"]?.ToString() ?? "mp4",
                            VCodec = fToken["vcodec"]?.ToString(),
                            ACodec = fToken["acodec"]?.ToString(),
                            Width = fToken["width"]?.Value<int>(),
                            Height = fToken["height"]?.Value<int>(),
                            Fps = fToken["fps"]?.Value<double>(),
                            Tbr = fToken["tbr"]?.Value<double>(),
                            Abr = fToken["abr"]?.Value<double>(),
                            Vbr = fToken["vbr"]?.Value<double>(),
                            Filesize = fToken["filesize"]?.Value<long>() ?? fToken["filesize_approx"]?.Value<long>(),
                            Protocol = fToken["protocol"]?.ToString()
                        };

                        if (fToken["http_headers"] is JObject headersObj)
                        {
                            foreach (var prop in headersObj.Properties())
                            {
                                f.HttpHeaders[prop.Name] = prop.Value.ToString();
                            }
                        }

                        result.Formats.Add(f);
                    }
                }

                if (json["chapters"] is JArray chaptersArray)
                {
                    foreach (var c in chaptersArray)
                    {
                        result.Chapters.Add(new VideoChapter
                        {
                            Title = c["title"]?.ToString() ?? "",
                            StartSeconds = c["start_time"]?.Value<double>() ?? 0,
                            EndSeconds = c["end_time"]?.Value<double>() ?? 0
                        });
                    }
                }

                return result;
            }
            catch
            {
                return null;
            }
        }

        public (MediaFormat? Video, MediaFormat? Audio, bool NeedsAudioTranscode) SelectBestFormats(
            MediaProbeResult probe,
            string? formatSelection,
            bool extractAudio,
            string audioFormat)
        {
            if (extractAudio)
            {
                // Best audio format
                var bestAudio = probe.Formats
                    .Where(f => f.IsAudioOnly && f.IsDirectHttp)
                    .OrderByDescending(f => f.Abr ?? f.Tbr ?? 0)
                    .FirstOrDefault();

                if (bestAudio == null)
                {
                    // Fallback to muxed stream
                    bestAudio = probe.Formats
                        .Where(f => (f.IsMuxed || f.IsAudioOnly) && f.IsDirectHttp)
                        .OrderByDescending(f => f.Abr ?? f.Tbr ?? 0)
                        .FirstOrDefault();
                }

                bool needsTranscode = false;
                if (bestAudio != null)
                {
                    string req = (audioFormat ?? "mp3").ToLowerInvariant();
                    string actual = bestAudio.Ext.ToLowerInvariant();
                    if (req != actual) needsTranscode = true;
                }

                return (null, bestAudio, needsTranscode);
            }

            // Video + Audio selection
            int targetHeight = ParseTargetHeight(formatSelection);

            var videoCandidates = probe.Formats
                .Where(f => (f.IsVideoOnly || f.IsMuxed) && f.IsDirectHttp && f.Height.HasValue)
                .ToList();

            MediaFormat? selectedVideo = null;
            if (targetHeight > 0)
            {
                selectedVideo = videoCandidates
                    .Where(f => f.Height <= targetHeight)
                    .OrderByDescending(f => f.Height)
                    .ThenByDescending(f => f.Tbr ?? f.Vbr ?? 0)
                    .FirstOrDefault();
            }

            selectedVideo ??= videoCandidates
                .OrderByDescending(f => f.Height ?? 0)
                .ThenByDescending(f => f.Tbr ?? f.Vbr ?? 0)
                .FirstOrDefault();

            if (selectedVideo == null)
            {
                // Fallback to any direct video
                selectedVideo = probe.Formats.FirstOrDefault(f => !f.IsAudioOnly && f.IsDirectHttp);
            }

            MediaFormat? selectedAudio = null;
            if (selectedVideo != null && selectedVideo.IsVideoOnly)
            {
                // Pair with the best matching audio stream
                selectedAudio = probe.Formats
                    .Where(f => f.IsAudioOnly && f.IsDirectHttp)
                    .OrderByDescending(f => f.Abr ?? f.Tbr ?? 0)
                    .FirstOrDefault();
            }

            return (selectedVideo, selectedAudio, false);
        }

        private static int ParseTargetHeight(string? formatSelection)
        {
            if (string.IsNullOrWhiteSpace(formatSelection)) return 0;
            var match = Regex.Match(formatSelection, @"(\d{3,4})p?", RegexOptions.IgnoreCase);
            if (match.Success && int.TryParse(match.Groups[1].Value, out int h))
            {
                return h;
            }
            return 0;
        }

        public async Task<bool> TryDownloadAcceleratedAsync(
            string url,
            string? formatSelection,
            string tempDownloadFolder,
            string finalDestinationFolder,
            bool extractAudio,
            string audioFormat,
            CancellationToken ct,
            string? overrideFileName = null,
            IProgress<DownloadProgressArgs>? progressCallback = null)
        {
            progressCallback?.Report(new DownloadProgressArgs(0, isIndeterminate: true, statusMessage: "Probing accelerated media streams..."));

            var probe = await ProbeMediaAsync(url, ct);
            if (probe == null || probe.IsLive || probe.HasDrm || probe.Formats.Count == 0)
            {
                return false;
            }

            var (videoFormat, audioFormatEntry, needsAudioTranscode) = SelectBestFormats(probe, formatSelection, extractAudio, audioFormat);
            if (extractAudio && audioFormatEntry == null) return false;
            if (!extractAudio && videoFormat == null) return false;

            string jobDir = Path.Combine(tempDownloadFolder, $"accel_{Guid.NewGuid():N}");
            Directory.CreateDirectory(jobDir);

            try
            {
                string safeTitle = Utilities.SanitizeFileName(!string.IsNullOrWhiteSpace(overrideFileName) ? overrideFileName : probe.Title);
                string finalExt = extractAudio ? (audioFormat ?? "mp3") : "mp4";
                if (!safeTitle.EndsWith("." + finalExt, StringComparison.OrdinalIgnoreCase))
                {
                    safeTitle += "." + finalExt;
                }
                string finalOutputPath = Path.Combine(finalDestinationFolder, safeTitle);

                string? videoPartFile = null;
                string? audioPartFile = null;

                var engine = new SegmentedDownloadEngine(_httpClient);

                long videoBytesRead = 0;
                long? videoTotal = videoFormat?.Filesize;
                long audioBytesRead = 0;
                long? audioTotal = audioFormatEntry?.Filesize;

                void ReportOverallProgress()
                {
                    long totalRead = videoBytesRead + audioBytesRead;
                    long? totalExpected = (videoTotal ?? 0) + (audioTotal ?? 0);
                    if (totalExpected <= 0) totalExpected = null;

                    double pct = totalExpected.HasValue && totalExpected.Value > 0
                        ? Math.Clamp((double)totalRead / totalExpected.Value * 100, 0, 100)
                        : 0;

                    progressCallback?.Report(new DownloadProgressArgs(
                        percentage: pct,
                        isIndeterminate: false,
                        statusMessage: totalExpected.HasValue
                            ? $"Accelerated (10 MiB slices): {pct:F1}% of {Utilities.FormatBytesOutput(totalExpected.Value)}"
                            : $"Accelerated (10 MiB slices): {Utilities.FormatBytesOutput(totalRead)} downloaded",
                        filename: safeTitle));
                }

                var downloadTasks = new List<Task>();

                // 1. Video download task
                if (videoFormat != null)
                {
                    videoPartFile = Path.Combine(jobDir, $"video_f{videoFormat.FormatId}.{videoFormat.Ext}");
                    var videoProgress = new Progress<EngineProgressReport>(r =>
                    {
                        videoBytesRead = r.TotalBytesRead;
                        if (r.TotalBytes.HasValue) videoTotal = r.TotalBytes.Value;
                        ReportOverallProgress();
                    });

                    downloadTasks.Add(engine.DownloadFileAsync(
                        url: videoFormat.Url,
                        destinationPath: videoPartFile,
                        maxConnections: 8,
                        ct: ct,
                        progress: videoProgress,
                        customHeaders: videoFormat.HttpHeaders,
                        maxChunkSize: ChunkSize));
                }

                // 2. Audio download task
                if (audioFormatEntry != null)
                {
                    audioPartFile = Path.Combine(jobDir, $"audio_f{audioFormatEntry.FormatId}.{audioFormatEntry.Ext}");
                    var audioProgress = new Progress<EngineProgressReport>(r =>
                    {
                        audioBytesRead = r.TotalBytesRead;
                        if (r.TotalBytes.HasValue) audioTotal = r.TotalBytes.Value;
                        ReportOverallProgress();
                    });

                    downloadTasks.Add(engine.DownloadFileAsync(
                        url: audioFormatEntry.Url,
                        destinationPath: audioPartFile,
                        maxConnections: 6,
                        ct: ct,
                        progress: audioProgress,
                        customHeaders: audioFormatEntry.HttpHeaders,
                        maxChunkSize: ChunkSize));
                }

                // Download all streams concurrently at maximum line speed
                await Task.WhenAll(downloadTasks);

                // Fetch SponsorBlock chapters if YouTube video
                var chapters = new List<VideoChapter>(probe.Chapters);
                if (Regex.IsMatch(url, @"(youtube\.com|youtu\.be)", RegexOptions.IgnoreCase) && !string.IsNullOrWhiteSpace(probe.Id))
                {
                    try
                    {
                        var sponsorService = new SponsorBlockService(_httpClient);
                        var sponsorSegments = await sponsorService.FetchSegmentsAsync(probe.Id, null, ct);
                        foreach (var seg in sponsorSegments)
                        {
                            chapters.Add(new VideoChapter
                            {
                                Title = $"[SponsorBlock] {seg.Category}",
                                StartSeconds = seg.Start,
                                EndSeconds = seg.End
                            });
                        }
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"SponsorBlock query skipped: {ex.Message}");
                    }
                }

                // Losslessly mux streams via FFmpeg (-c copy)
                progressCallback?.Report(new DownloadProgressArgs(99, isIndeterminate: true, statusMessage: "Losslessly muxing streams with FFmpeg..."));

                bool muxSuccess;
                if (extractAudio && audioPartFile != null)
                {
                    muxSuccess = await _postProcessingService.MuxVideoAndAudioAsync(
                        videoFilePath: null,
                        audioFilePath: audioPartFile,
                        outputFilePath: finalOutputPath,
                        chapters: chapters,
                        title: probe.Title,
                        artist: probe.Uploader,
                        audioTranscodeFormat: needsAudioTranscode ? audioFormat : null,
                        ct: ct);
                }
                else if (videoPartFile != null && audioPartFile != null)
                {
                    muxSuccess = await _postProcessingService.MuxVideoAndAudioAsync(
                        videoFilePath: videoPartFile,
                        audioFilePath: audioPartFile,
                        outputFilePath: finalOutputPath,
                        chapters: chapters,
                        title: probe.Title,
                        artist: probe.Uploader,
                        ct: ct);
                }
                else if (videoPartFile != null)
                {
                    // Single muxed stream
                    File.Move(videoPartFile, finalOutputPath, true);
                    muxSuccess = File.Exists(finalOutputPath);
                }
                else
                {
                    muxSuccess = false;
                }

                if (muxSuccess)
                {
                    progressCallback?.Report(new DownloadProgressArgs(100, isIndeterminate: false, statusMessage: "Download Complete (Accelerated)", filename: safeTitle));
                    return true;
                }

                return false;
            }
            finally
            {
                try
                {
                    if (Directory.Exists(jobDir))
                    {
                        Directory.Delete(jobDir, true);
                    }
                }
                catch { }
            }
        }
    }
}
