using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace UniversalDownloader.Services
{
    public class VideoChapter
    {
        public string Title { get; set; } = "";
        public double StartSeconds { get; set; }
        public double EndSeconds { get; set; }
    }

    /// <summary>
    /// Video post-processing service ported from Prism's prism-video architecture.
    /// Handles lossless chapter splitting, multi-language subtitle embedding, and metadata muxing.
    /// </summary>
    public class VideoPostProcessingService
    {
        private readonly DependencyManager _dependencyManager;

        public VideoPostProcessingService(DependencyManager dependencyManager)
        {
            _dependencyManager = dependencyManager;
        }

        /// <summary>
        /// Losslessly splits a video file into separate files per chapter using ffmpeg.
        /// </summary>
        public async Task<List<string>> SplitVideoByChaptersAsync(
            string videoFilePath,
            string outputDirectory,
            IReadOnlyList<VideoChapter> chapters,
            CancellationToken ct = default)
        {
            var outputFiles = new List<string>();
            if (!File.Exists(videoFilePath) || chapters.Count == 0) return outputFiles;

            string ffmpegPath = _dependencyManager.FfmpegExecutablePath;
            if (!File.Exists(ffmpegPath)) return outputFiles;

            Directory.CreateDirectory(outputDirectory);
            string ext = Path.GetExtension(videoFilePath);
            string baseName = Path.GetFileNameWithoutExtension(videoFilePath);

            for (int i = 0; i < chapters.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var chapter = chapters[i];

                string safeTitle = Regex.Replace(chapter.Title, @"[\\/:*?""<>|]", "_").Trim();
                if (string.IsNullOrWhiteSpace(safeTitle)) safeTitle = $"Chapter_{i + 1:D2}";
                string outPath = Path.Combine(outputDirectory, $"{i + 1:D2} - {safeTitle}{ext}");

                var psi = new ProcessStartInfo
                {
                    FileName = ffmpegPath,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardError = true,
                    RedirectStandardOutput = true
                };

                psi.ArgumentList.Add("-y");
                psi.ArgumentList.Add("-ss");
                psi.ArgumentList.Add(chapter.StartSeconds.ToString("F3", System.Globalization.CultureInfo.InvariantCulture));
                psi.ArgumentList.Add("-to");
                psi.ArgumentList.Add(chapter.EndSeconds.ToString("F3", System.Globalization.CultureInfo.InvariantCulture));
                psi.ArgumentList.Add("-i");
                psi.ArgumentList.Add(videoFilePath);
                psi.ArgumentList.Add("-c");
                psi.ArgumentList.Add("copy");
                psi.ArgumentList.Add(outPath);

                using var proc = Process.Start(psi);
                if (proc != null)
                {
                    await proc.WaitForExitAsync(ct);
                    if (proc.ExitCode == 0 && File.Exists(outPath))
                    {
                        outputFiles.Add(outPath);
                    }
                }
            }

            return outputFiles;
        }

        /// <summary>
        /// Embeds a subtitle file (.srt, .vtt, .ass) directly into an MP4 or MKV container as a selectable soft track.
        /// </summary>
        public async Task<bool> EmbedSubtitlesAsync(
            string videoFilePath,
            string subtitleFilePath,
            string languageCode,
            string outputFilePath,
            CancellationToken ct = default)
        {
            if (!File.Exists(videoFilePath) || !File.Exists(subtitleFilePath)) return false;

            string ffmpegPath = _dependencyManager.FfmpegExecutablePath;
            if (!File.Exists(ffmpegPath)) return false;

            var psi = new ProcessStartInfo
            {
                FileName = ffmpegPath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true
            };

            psi.ArgumentList.Add("-y");
            psi.ArgumentList.Add("-i");
            psi.ArgumentList.Add(videoFilePath);
            psi.ArgumentList.Add("-i");
            psi.ArgumentList.Add(subtitleFilePath);
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add("copy");

            string ext = Path.GetExtension(outputFilePath).ToLowerInvariant();
            if (ext == ".mp4" || ext == ".m4v")
            {
                psi.ArgumentList.Add("-c:s");
                psi.ArgumentList.Add("mov_text");
            }

            psi.ArgumentList.Add("-metadata:s:s:0");
            psi.ArgumentList.Add($"language={languageCode}");
            psi.ArgumentList.Add(outputFilePath);

            using var proc = Process.Start(psi);
            if (proc == null) return false;

            await proc.WaitForExitAsync(ct);
            return proc.ExitCode == 0 && File.Exists(outputFilePath);
        }

        /// <summary>
        /// Losslessly muxes separate video and audio streams (or audio-only with optional transcode)
        /// using ffmpeg (-c copy) in seconds without quality loss, matching Prism's ffmpeg.rs post-processing.
        /// </summary>
        public async Task<bool> MuxVideoAndAudioAsync(
            string? videoFilePath,
            string audioFilePath,
            string outputFilePath,
            string? subtitleFilePath = null,
            string? subtitleLang = null,
            IReadOnlyList<VideoChapter>? chapters = null,
            string? title = null,
            string? artist = null,
            string? audioTranscodeFormat = null,
            CancellationToken ct = default)
        {
            string ffmpegPath = _dependencyManager.FfmpegExecutablePath;
            if (!File.Exists(ffmpegPath)) return false;

            string? outDir = Path.GetDirectoryName(outputFilePath);
            if (!string.IsNullOrEmpty(outDir) && !Directory.Exists(outDir))
            {
                Directory.CreateDirectory(outDir);
            }

            string? metaTempFile = null;
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = ffmpegPath,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardError = true,
                    RedirectStandardOutput = true
                };

                psi.ArgumentList.Add("-hide_banner");
                psi.ArgumentList.Add("-loglevel");
                psi.ArgumentList.Add("error");
                psi.ArgumentList.Add("-nostdin");
                psi.ArgumentList.Add("-y");

                int inputIndex = 0;
                int videoInputIdx = -1;
                int audioInputIdx = -1;
                int subInputIdx = -1;
                int metaInputIdx = -1;

                if (!string.IsNullOrEmpty(videoFilePath) && File.Exists(videoFilePath))
                {
                    psi.ArgumentList.Add("-i");
                    psi.ArgumentList.Add(videoFilePath);
                    videoInputIdx = inputIndex++;
                }

                if (!string.IsNullOrEmpty(audioFilePath) && File.Exists(audioFilePath))
                {
                    psi.ArgumentList.Add("-i");
                    psi.ArgumentList.Add(audioFilePath);
                    audioInputIdx = inputIndex++;
                }

                if (!string.IsNullOrEmpty(subtitleFilePath) && File.Exists(subtitleFilePath))
                {
                    psi.ArgumentList.Add("-i");
                    psi.ArgumentList.Add(subtitleFilePath);
                    subInputIdx = inputIndex++;
                }

                // If chapters or metadata are provided, write an ffmetadata file
                if ((chapters != null && chapters.Count > 0) || !string.IsNullOrWhiteSpace(title) || !string.IsNullOrWhiteSpace(artist))
                {
                    metaTempFile = Path.Combine(Path.GetTempPath(), $"ffmeta_{Guid.NewGuid():N}.txt");
                    var metaLines = new List<string> { ";FFMETADATA1" };
                    if (!string.IsNullOrWhiteSpace(title)) metaLines.Add($"title={title.Replace("\n", " ").Replace("\r", "")}");
                    if (!string.IsNullOrWhiteSpace(artist)) metaLines.Add($"artist={artist.Replace("\n", " ").Replace("\r", "")}");

                    if (chapters != null)
                    {
                        foreach (var ch in chapters)
                        {
                            metaLines.Add("[CHAPTER]");
                            metaLines.Add("TIMEBASE=1/1000");
                            metaLines.Add($"START={(long)(ch.StartSeconds * 1000)}");
                            metaLines.Add($"END={(long)(ch.EndSeconds * 1000)}");
                            metaLines.Add($"title={ch.Title.Replace("\n", " ").Replace("\r", "")}");
                        }
                    }

                    await File.WriteAllLinesAsync(metaTempFile, metaLines, ct);
                    psi.ArgumentList.Add("-i");
                    psi.ArgumentList.Add(metaTempFile);
                    metaInputIdx = inputIndex++;
                }

                // Stream mappings
                if (videoInputIdx >= 0 && audioInputIdx >= 0)
                {
                    psi.ArgumentList.Add("-map");
                    psi.ArgumentList.Add($"{videoInputIdx}:v:0");
                    psi.ArgumentList.Add("-map");
                    psi.ArgumentList.Add($"{audioInputIdx}:a:0?");
                }
                else if (videoInputIdx >= 0)
                {
                    psi.ArgumentList.Add("-map");
                    psi.ArgumentList.Add($"{videoInputIdx}:v:0");
                    psi.ArgumentList.Add("-map");
                    psi.ArgumentList.Add($"{videoInputIdx}:a:0?");
                }
                else if (audioInputIdx >= 0)
                {
                    psi.ArgumentList.Add("-map");
                    psi.ArgumentList.Add($"{audioInputIdx}:a:0?");
                }

                if (subInputIdx >= 0)
                {
                    psi.ArgumentList.Add("-map");
                    psi.ArgumentList.Add($"{subInputIdx}:s:0");
                }

                if (metaInputIdx >= 0)
                {
                    psi.ArgumentList.Add("-map_metadata");
                    psi.ArgumentList.Add($"{metaInputIdx}");
                }

                // Codecs & Containers
                string ext = Path.GetExtension(outputFilePath).ToLowerInvariant();
                if (videoInputIdx >= 0)
                {
                    // Video stream copy
                    psi.ArgumentList.Add("-c:v");
                    psi.ArgumentList.Add("copy");

                    // Audio stream copy
                    psi.ArgumentList.Add("-c:a");
                    psi.ArgumentList.Add("copy");

                    if (subInputIdx >= 0)
                    {
                        if (ext == ".mp4" || ext == ".m4v")
                        {
                            psi.ArgumentList.Add("-c:s");
                            psi.ArgumentList.Add("mov_text");
                        }
                        else
                        {
                            psi.ArgumentList.Add("-c:s");
                            psi.ArgumentList.Add("copy");
                        }
                        if (!string.IsNullOrWhiteSpace(subtitleLang))
                        {
                            psi.ArgumentList.Add("-metadata:s:s:0");
                            psi.ArgumentList.Add($"language={subtitleLang}");
                        }
                    }

                    if (ext == ".mp4" || ext == ".m4v" || ext == ".mov")
                    {
                        psi.ArgumentList.Add("-movflags");
                        psi.ArgumentList.Add("+faststart");
                    }
                }
                else
                {
                    // Audio-only conversion
                    string requestedFormat = (audioTranscodeFormat ?? ext.TrimStart('.')).ToLowerInvariant();
                    if (requestedFormat == "mp3")
                    {
                        psi.ArgumentList.Add("-c:a");
                        psi.ArgumentList.Add("libmp3lame");
                        psi.ArgumentList.Add("-q:a");
                        psi.ArgumentList.Add("2");
                    }
                    else if (requestedFormat == "m4a" || requestedFormat == "aac")
                    {
                        psi.ArgumentList.Add("-c:a");
                        psi.ArgumentList.Add("aac");
                        psi.ArgumentList.Add("-b:a");
                        psi.ArgumentList.Add("256k");
                    }
                    else if (requestedFormat == "flac")
                    {
                        psi.ArgumentList.Add("-c:a");
                        psi.ArgumentList.Add("flac");
                    }
                    else
                    {
                        psi.ArgumentList.Add("-c:a");
                        psi.ArgumentList.Add("copy");
                    }
                }

                psi.ArgumentList.Add(outputFilePath);

                using var proc = Process.Start(psi);
                if (proc == null) return false;

                await proc.WaitForExitAsync(ct);
                return proc.ExitCode == 0 && File.Exists(outputFilePath);
            }
            finally
            {
                if (metaTempFile != null && File.Exists(metaTempFile))
                {
                    try { File.Delete(metaTempFile); } catch { }
                }
            }
        }
    }
}
