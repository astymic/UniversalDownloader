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
    }
}
