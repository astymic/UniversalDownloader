using System;
using System.Net;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Globalization;
using System.Collections.Generic;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace UniversalDownloader.Services
{
    public class DownloadProgressArgs : EventArgs
    {
        public string? StatusMessage { get; set; }
        public string? Filename { get; set; }
        public double Percentage { get; set; }
        public bool IsIndeterminate { get; set; }
        public IReadOnlyList<SegmentInfo>? Segments { get; set; }
        public string? FormattedSpeed { get; set; }

        public DownloadProgressArgs() { }

        public DownloadProgressArgs(double percentage, bool isIndeterminate = false, string? statusMessage = null, string? filename = null)
        {
            Percentage = percentage;
            IsIndeterminate = isIndeterminate;
            StatusMessage = statusMessage;
            Filename = filename;
        }
    }

    public partial class DownloadService
    {
        private readonly HttpClient _httpClient;
        private readonly DependencyManager _dependencyManager;
        private readonly TikTokExtractor _tikTokExtractor;

        public event EventHandler<DownloadProgressArgs>? ProgressChanged;
        public event Action<string, string>? FileDownloaded;

        public DownloadService(DependencyManager dependencyManager)
        {
            _dependencyManager = dependencyManager;
            _tikTokExtractor = new TikTokExtractor();
            _httpClient = new HttpClient();
            _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/91.0.4472.124 Safari/537.36");
            _httpClient.Timeout = TimeSpan.FromMinutes(10);
        }

        public string? ProgressPrefix { get; set; }
        public bool EnableMultiConnectionAcceleration { get; set; } = true;
        public int MaxConcurrentConnections { get; set; } = 8;
        public bool EnableSponsorBlock { get; set; } = false;
        public string SponsorBlockCategories { get; set; } = "sponsor,intro,outro,selfpromo";
        public bool SponsorBlockRemove { get; set; } = true;
        public string CustomFilenameTemplate { get; set; } = "{title}";

        public string ConvertTemplateToYtDlp(string template)
        {
            if (string.IsNullOrWhiteSpace(template)) return "%(title)s.%(ext)s";
            string res = template
                .Replace("{title}", "%(title)s")
                .Replace("{artist}", "%(artist,uploader)s")
                .Replace("{platform}", "%(extractor)s")
                .Replace("{quality}", "%(resolution,format_note)s")
                .Replace("{upload_date}", "%(upload_date)s");

            if (!res.EndsWith(".%(ext)s", StringComparison.OrdinalIgnoreCase))
            {
                res += ".%(ext)s";
            }
            return res;
        }

        private void ReportProgress(string status, string? filename = null, double percentage = 0, bool isIndeterminate = false)
        {
            string finalStatus = string.IsNullOrEmpty(ProgressPrefix) ? status : $"{ProgressPrefix} {status}";
            ProgressChanged?.Invoke(this, new DownloadProgressArgs
            {
                StatusMessage = finalStatus,
                Filename = filename,
                Percentage = percentage,
                IsIndeterminate = isIndeterminate
            });
        }

        public bool IsYouTubeLink(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return false;
            return Regex.IsMatch(url, @"(youtube\.com\/(watch\?v=|embed\/|shorts\/)|youtu\.be\/)", RegexOptions.IgnoreCase);
        }

        public bool IsInstagramLink(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return false;
            return Regex.IsMatch(url, @"(instagram\.com|instagr\.am)\/", RegexOptions.IgnoreCase);
        }

        public bool IsTikTokLink(string url) => TikTokExtractor.IsTikTokUrl(url);

        public bool IsTwitterLink(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return false;
            return Regex.IsMatch(url, @"(twitter\.com|x\.com)\/", RegexOptions.IgnoreCase);
        }

        public bool IsRedditLink(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return false;
            return Regex.IsMatch(url, @"(reddit\.com|redd\.it)\/", RegexOptions.IgnoreCase);
        }

        public bool IsSocialVideoLink(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return false;
            return Regex.IsMatch(url, @"(tiktok\.com|douyin\.com|twitter\.com|x\.com|facebook\.com|fb\.watch|vimeo\.com|reddit\.com|redd\.it|twitch\.tv|pinterest\.com)\/", RegexOptions.IgnoreCase);
        }

        public bool IsYouTubePlaylistLink(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return false;
            // Only match pure playlist pages, NOT single videos that happen to have ?list= context
            return Regex.IsMatch(url, @"youtube\.com\/playlist\?list=", RegexOptions.IgnoreCase);
        }

        public bool IsGoogleDriveLink(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return false;
            return Regex.IsMatch(url, @"drive\.google\.com/(file/d/|open\?id=|uc\?id=)", RegexOptions.IgnoreCase);
        }

        public bool IsSpotifyLink(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return false;
            return Regex.IsMatch(url, @"open\.spotify\.com/(track|album|playlist)/", RegexOptions.IgnoreCase);
        }

        public bool IsSoundCloudLink(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return false;
            return Regex.IsMatch(url, @"soundcloud\.com/", RegexOptions.IgnoreCase);
        }

        public bool IsKnownAudioPlatformLink(string url)
        {
            return IsSpotifyLink(url) || IsSoundCloudLink(url);
        }

        public string CleanUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return url;
            string clean = url.Trim();
            if (clean.Contains(" or ", StringComparison.OrdinalIgnoreCase))
            {
                var parts = clean.Split(new[] { " or ", " OR " }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length > 0)
                {
                    clean = parts[0].Trim();
                }
            }
            if (IsInstagramLink(clean))
            {
                int qIdx = clean.IndexOf('?');
                if (qIdx > 0)
                {
                    clean = clean.Substring(0, qIdx);
                }
                clean = Regex.Replace(clean, @"/reels/", "/reel/", RegexOptions.IgnoreCase);
            }
            if (IsSoundCloudLink(clean))
            {
                clean = Regex.Replace(clean, @"https?://m\.soundcloud\.com", "https://soundcloud.com", RegexOptions.IgnoreCase);
                int qIdx = clean.IndexOf('?');
                if (qIdx > 0)
                {
                    clean = clean.Substring(0, qIdx);
                }
            }
            return clean;
        }

        public async Task<string?> GetTitleWithYtDlpAsync(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return null;
            url = CleanUrl(url);

            // 1. Fast, high-accuracy YouTube title resolution via oEmbed
            if (IsYouTubeLink(url))
            {
                try
                {
                    string oembedUrl = $"https://www.youtube.com/oembed?url={Uri.EscapeDataString(url)}&format=json";
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    using var client = new HttpClient();
                    var response = await client.GetAsync(oembedUrl, cts.Token);
                    if (response.IsSuccessStatusCode)
                    {
                        string json = await response.Content.ReadAsStringAsync(cts.Token);
                        if (!string.IsNullOrWhiteSpace(json))
                        {
                            var jo = JObject.Parse(json);
                            string? oembedTitle = jo["title"]?.ToString();
                            if (!string.IsNullOrWhiteSpace(oembedTitle))
                            {
                                return System.Net.WebUtility.HtmlDecode(oembedTitle.Trim());
                            }
                        }
                    }
                }
                catch { }
            }

            // 2. Spotify metadata resolution
            if (IsSpotifyLink(url))
            {
                try
                {
                    var meta = await GetSpotifyMetadataAsync(url);
                    if (meta != null && !string.IsNullOrWhiteSpace(meta.Title))
                    {
                        return $"{meta.Artist} - {meta.Title}".Trim();
                    }
                }
                catch { }
            }

            // 3. SoundCloud metadata resolution
            if (IsSoundCloudLink(url))
            {
                try
                {
                    string? scTitle = await GetSoundCloudTitleAsync(url);
                    if (!string.IsNullOrWhiteSpace(scTitle))
                    {
                        return scTitle;
                    }
                }
                catch { }
            }

            if (!_dependencyManager.IsYtDlpReady)
            {
                await _dependencyManager.WaitForInitializationAsync();
                if (!_dependencyManager.IsYtDlpReady) return null;
            }

            // 3. Robust yt-dlp print title fallback
            try
            {
                string? title = await FetchTitleInternalAsync(url, useFallbackClients: false);
                if (!string.IsNullOrWhiteSpace(title)) return title;

                if (IsYouTubeLink(url))
                {
                    return await FetchTitleInternalAsync(url, useFallbackClients: true);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Error fetching title: {ex.Message}");
                if (IsYouTubeLink(url))
                {
                    try
                    {
                        return await FetchTitleInternalAsync(url, useFallbackClients: true);
                    }
                    catch { }
                }
            }
            return null;
        }

        private async Task<string?> FetchTitleInternalAsync(string url, bool useFallbackClients)
        {
            ProcessStartInfo psi = new ProcessStartInfo
            {
                FileName = _dependencyManager.YtDlpExecutablePath,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8
            };
            psi.ArgumentList.Add("--print");
            psi.ArgumentList.Add("%(title)s");
            psi.ArgumentList.Add("--no-playlist");
            psi.ArgumentList.Add("--no-warnings");
            psi.ArgumentList.Add("--ignore-config");
            psi.ArgumentList.Add("--skip-download");
            AppendYouTubeExtractorArgs(psi, useFallbackClients);
            AppendStreamHeadersIfRequired(psi, url);
            psi.ArgumentList.Add(url);
            psi.EnvironmentVariables["PYTHONIOENCODING"] = "utf-8";

            using (Process process = Process.Start(psi)!)
            {
                string titleOutput = await process.StandardOutput.ReadToEndAsync();
                await process.WaitForExitAsync();
                if (process.ExitCode == 0 && !string.IsNullOrWhiteSpace(titleOutput))
                {
                    var lines = titleOutput.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                    foreach (var line in lines)
                    {
                        string cleaned = line.Trim();
                        if (!string.IsNullOrWhiteSpace(cleaned) && 
                            !cleaned.StartsWith("WARNING", StringComparison.OrdinalIgnoreCase) && 
                            !cleaned.StartsWith("ERROR", StringComparison.OrdinalIgnoreCase))
                        {
                            return System.Net.WebUtility.HtmlDecode(cleaned);
                        }
                    }
                }
            }
            return null;
        }

        public static string? FindAvailableCookiesFile()
        {
            try
            {
                string settingsDir = DependencyManager.GetSettingsDirectory();
                string appDataCookie = Path.Combine(settingsDir, "cookies.txt");
                if (File.Exists(appDataCookie) && new FileInfo(appDataCookie).Length > 0)
                    return appDataCookie;

                string baseDirCookie = Path.Combine(AppContext.BaseDirectory, "cookies.txt");
                if (File.Exists(baseDirCookie) && new FileInfo(baseDirCookie).Length > 0)
                    return baseDirCookie;

                string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (!string.IsNullOrWhiteSpace(userProfile))
                {
                    string downloadsCookie = Path.Combine(userProfile, "Downloads", "cookies.txt");
                    if (File.Exists(downloadsCookie) && new FileInfo(downloadsCookie).Length > 0)
                        return downloadsCookie;

                    string desktopCookie = Path.Combine(userProfile, "Desktop", "cookies.txt");
                    if (File.Exists(desktopCookie) && new FileInfo(desktopCookie).Length > 0)
                        return desktopCookie;

                    string userCookie = Path.Combine(userProfile, "cookies.txt");
                    if (File.Exists(userCookie) && new FileInfo(userCookie).Length > 0)
                        return userCookie;
                }
            }
            catch { }
            return null;
        }

        public async Task<string?> GetYouTubeOEmbedTitleAsync(string url)
        {
            try
            {
                string clean = CleanUrl(url);
                string oembedUrl = $"https://www.youtube.com/oembed?url={Uri.EscapeDataString(clean)}&format=json";
                using var req = new HttpRequestMessage(HttpMethod.Get, oembedUrl);
                req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36");
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(6));
                var resp = await _httpClient.SendAsync(req, cts.Token);
                if (resp.IsSuccessStatusCode)
                {
                    string json = await resp.Content.ReadAsStringAsync();
                    using var doc = System.Text.Json.JsonDocument.Parse(json);
                    if (doc.RootElement.TryGetProperty("title", out var titleProp))
                    {
                        string? t = titleProp.GetString();
                        if (!string.IsNullOrWhiteSpace(t)) return t;
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[DownloadService] oEmbed title lookup failed: {ex.Message}");
            }
            return null;
        }

        public async Task<(string? Title, double? DurationSeconds)> GetSoundCloudMetadataAsync(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return (null, null);
            url = CleanUrl(url);

            string? title = null;
            double? durationSeconds = null;

            // 1. Fast HTML scraping of desktop page
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36");
                request.Headers.AcceptLanguage.ParseAdd("en-US,en;q=0.9");
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(6));
                using var response = await _httpClient.SendAsync(request, cts.Token);
                if (response.IsSuccessStatusCode)
                {
                    string html = await response.Content.ReadAsStringAsync();

                    // Duration extraction: "duration":213886 (ms)
                    var durMatch = Regex.Match(html, @"""duration"":\s*(\d{3,10})");
                    if (durMatch.Success && double.TryParse(durMatch.Groups[1].Value, out double ms) && ms > 0)
                    {
                        durationSeconds = ms / 1000.0;
                    }

                    var match = Regex.Match(html, @"<title[^>]*>(.*?)</title>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
                    if (match.Success)
                    {
                        string rawTitle = System.Net.WebUtility.HtmlDecode(match.Groups[1].Value.Trim());
                        // Format A: "Stream {Track} by {Artist} | Listen online for free on SoundCloud"
                        var mStream = Regex.Match(rawTitle, @"^Stream\s+(?<track>.+?)\s+by\s+(?<artist>.+?)\s*\|\s*Listen online", RegexOptions.IgnoreCase);
                        if (mStream.Success)
                        {
                            string artist = mStream.Groups["artist"].Value.Trim();
                            string track = mStream.Groups["track"].Value.Trim();
                            if (!string.IsNullOrWhiteSpace(artist) && !string.IsNullOrWhiteSpace(track))
                            {
                                title = $"{artist} - {track}";
                            }
                        }

                        // Format B: "Stream {Artist} | Listen to {Playlist/Track} playlist online for free on SoundCloud"
                        if (title == null)
                        {
                            var mPlaylist = Regex.Match(rawTitle, @"^Stream\s+(?<artist>.+?)\s*\|\s*Listen to\s+(?<track>.+?)\s+playlist online", RegexOptions.IgnoreCase);
                            if (mPlaylist.Success)
                            {
                                string artist = mPlaylist.Groups["artist"].Value.Trim();
                                string track = mPlaylist.Groups["track"].Value.Trim();
                                if (!string.IsNullOrWhiteSpace(artist) && !string.IsNullOrWhiteSpace(track))
                                {
                                    title = $"{artist} - {track}";
                                }
                            }
                        }

                        // Format C: Generic "| Listen online..." or "| Free Listening on SoundCloud"
                        if (title == null)
                        {
                            string cleaned = Regex.Replace(rawTitle, @"\s*\|\s*(Listen online|Free Listening).*$", "", RegexOptions.IgnoreCase).Trim();
                            cleaned = Regex.Replace(cleaned, @"^Stream\s+", "", RegexOptions.IgnoreCase).Trim();
                            if (!string.IsNullOrWhiteSpace(cleaned))
                            {
                                title = cleaned;
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[DownloadService] SoundCloud HTML scrape failed: {ex.Message}");
            }

            if (!string.IsNullOrWhiteSpace(title))
            {
                return (title, durationSeconds);
            }

            // 2. oEmbed API lookup fallback
            try
            {
                string oembedUrl = $"https://soundcloud.com/oembed?url={Uri.EscapeDataString(url)}&format=json";
                using var request = new HttpRequestMessage(HttpMethod.Get, oembedUrl);
                request.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36");
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                using var response = await _httpClient.SendAsync(request, cts.Token);
                if (response.IsSuccessStatusCode)
                {
                    string json = await response.Content.ReadAsStringAsync();
                    var jObj = JObject.Parse(json);
                    string? trackTitle = jObj["title"]?.ToString();
                    string? authorName = jObj["author_name"]?.ToString();
                    if (!string.IsNullOrWhiteSpace(trackTitle))
                    {
                        trackTitle = System.Net.WebUtility.HtmlDecode(trackTitle.Trim());
                        if (!string.IsNullOrWhiteSpace(authorName))
                        {
                            authorName = System.Net.WebUtility.HtmlDecode(authorName.Trim());
                            if (!trackTitle.Contains(authorName, StringComparison.OrdinalIgnoreCase))
                            {
                                title = $"{authorName} - {trackTitle}";
                            }
                            else
                            {
                                title = trackTitle;
                            }
                        }
                        else
                        {
                            title = trackTitle;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[DownloadService] SoundCloud oEmbed lookup failed: {ex.Message}");
            }

            if (!string.IsNullOrWhiteSpace(title))
            {
                return (title, durationSeconds);
            }

            // 3. yt-dlp metadata fallback
            if (_dependencyManager.IsYtDlpReady)
            {
                try
                {
                    ProcessStartInfo psi = new ProcessStartInfo
                    {
                        FileName = _dependencyManager.YtDlpExecutablePath,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        StandardOutputEncoding = System.Text.Encoding.UTF8
                    };
                    psi.ArgumentList.Add("--print");
                    psi.ArgumentList.Add("%(uploader)s - %(title)s");
                    psi.ArgumentList.Add("--no-warnings");
                    psi.ArgumentList.Add("--ignore-config");
                    psi.ArgumentList.Add("--skip-download");
                    psi.ArgumentList.Add(url);
                    psi.EnvironmentVariables["PYTHONIOENCODING"] = "utf-8";

                    using (Process process = Process.Start(psi)!)
                    {
                        string outText = await process.StandardOutput.ReadToEndAsync();
                        await process.WaitForExitAsync();
                        if (process.ExitCode == 0 && !string.IsNullOrWhiteSpace(outText))
                        {
                            var line = outText.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                            if (!string.IsNullOrWhiteSpace(line) && !line.StartsWith("WARNING") && !line.StartsWith("ERROR"))
                            {
                                title = line.Trim();
                            }
                        }
                    }
                }
                catch { }
            }

            return (title, durationSeconds);
        }

        public async Task<string?> GetSoundCloudTitleAsync(string url)
        {
            var meta = await GetSoundCloudMetadataAsync(url);
            return meta.Title;
        }

        public static string CleanTitleForSoundCloudSearch(string title)
        {
            if (string.IsNullOrWhiteSpace(title)) return string.Empty;

            string clean = title;

            // Strip video-specific suffixes and tags
            string[] noisePatterns = new[]
            {
                @"\[\s*(official\s*(music\s*)?video|official\s*audio|audio|music\s*video|mv|visualizer|lyrics?\s*(video)?|clip\s*officiel|hd|4k|hq)\s*\]",
                @"\(\s*(official\s*(music\s*)?video|official\s*audio|audio|music\s*video|mv|visualizer|lyrics?\s*(video)?|clip\s*officiel|hd|4k|hq)\s*\)",
                @"\b(official\s*(music\s*)?video|official\s*audio|lyrics?\s*video)\b"
            };

            foreach (var pat in noisePatterns)
            {
                clean = Regex.Replace(clean, pat, " ", RegexOptions.IgnoreCase);
            }

            if (clean.Contains("|"))
            {
                var parts = clean.Split('|');
                if (parts.Length > 0 && !string.IsNullOrWhiteSpace(parts[0]))
                {
                    clean = parts[0];
                }
            }

            clean = Regex.Replace(clean, @"\s+", " ").Trim();
            clean = clean.Trim('-', '_', ':', '|', ' ');

            return clean;
        }

        public async Task<(string? Title, string? FormatsJson)> GetYouTubeInfoAsync(string url)
        {
            if (!_dependencyManager.IsYtDlpReady)
            {
                await _dependencyManager.WaitForInitializationAsync();
                if (!_dependencyManager.IsYtDlpReady) return (null, null);
            }
            url = CleanUrl(url);

            try
            {
                var result = await RunYtDlpJsonAsync(url, null, useFallbackClients: false);
                if (result.Success && !string.IsNullOrWhiteSpace(result.FormatsJson))
                {
                    return ("Success", result.FormatsJson);
                }

                if (IsYouTubeLink(url))
                {
                    // Fallback for restricted/kids/age-gated YouTube videos
                    var fallbackResult = await RunYtDlpJsonAsync(url, null, useFallbackClients: true);
                    if (fallbackResult.Success && !string.IsNullOrWhiteSpace(fallbackResult.FormatsJson))
                    {
                        return ("Success", fallbackResult.FormatsJson);
                    }

                    // Check if error is due to age restriction or login requirement
                    string allErrors = (result.ErrorMessage ?? "") + " " + (fallbackResult.ErrorMessage ?? "");
                    bool isAgeRestricted = allErrors.Contains("Sign in to confirm your age", StringComparison.OrdinalIgnoreCase) ||
                                          allErrors.Contains("inappropriate for some users", StringComparison.OrdinalIgnoreCase) ||
                                          allErrors.Contains("age-restricted", StringComparison.OrdinalIgnoreCase) ||
                                          allErrors.Contains("requires authentication", StringComparison.OrdinalIgnoreCase);

                    // Attempt browser cookies fallback if cookies file was not present
                    string[] browsers = new[] { "chrome", "edge", "firefox", "brave", "opera", "vivaldi" };
                    foreach (var browser in browsers)
                    {
                        try
                        {
                            var bResult = await RunYtDlpJsonAsync(url, browser, useFallbackClients: false);
                            if (bResult.Success && !string.IsNullOrWhiteSpace(bResult.FormatsJson))
                            {
                                return ("Success", bResult.FormatsJson);
                            }
                        }
                        catch { }
                    }

                    // Try fetching title via oEmbed as fallback so UI can offer fallback qualities
                    string? oembedTitle = await GetYouTubeOEmbedTitleAsync(url);
                    if (!string.IsNullOrWhiteSpace(oembedTitle))
                    {
                        string prefix = isAgeRestricted ? "AgeRestricted:" : "";
                        return (prefix + oembedTitle, null);
                    }
                }

                if (IsInstagramLink(url))
                {
                    // Return fast so UI populates fallback qualities immediately without 30s delays
                    return ("Success", null);
                }

                throw new Exception(result.ErrorMessage ?? "yt-dlp returned empty info. Video might be unavailable.");
            }
            catch (Exception ex)
            {
                if (IsYouTubeLink(url))
                {
                    try
                    {
                        string? oembedTitle = await GetYouTubeOEmbedTitleAsync(url);
                        if (!string.IsNullOrWhiteSpace(oembedTitle))
                        {
                            bool isAgeRestricted = ex.Message.Contains("Sign in to confirm your age", StringComparison.OrdinalIgnoreCase) ||
                                                  ex.Message.Contains("inappropriate for some users", StringComparison.OrdinalIgnoreCase) ||
                                                  ex.Message.Contains("age-restricted", StringComparison.OrdinalIgnoreCase);
                            string prefix = isAgeRestricted ? "AgeRestricted:" : "";
                            return (prefix + oembedTitle, null);
                        }
                    }
                    catch { }
                }

                if (IsInstagramLink(url))
                {
                    return ("Success", null);
                }
                throw new Exception($"Error getting video info: {ex.Message}");
            }
        }

        private async Task<(bool Success, string? FormatsJson, string? ErrorMessage)> RunYtDlpJsonAsync(string url, string? cookiesFromBrowser, bool useFallbackClients = false)
        {
            ProcessStartInfo psi = new ProcessStartInfo
            {
                FileName = _dependencyManager.YtDlpExecutablePath,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
                StandardErrorEncoding = System.Text.Encoding.UTF8
            };

            psi.ArgumentList.Add("-J");
            psi.ArgumentList.Add("--no-warnings");
            psi.ArgumentList.Add("--ignore-config");
            psi.ArgumentList.Add("--no-playlist");
            psi.ArgumentList.Add("--retries");
            psi.ArgumentList.Add("5");
            AppendYouTubeExtractorArgs(psi, useFallbackClients);

            string? cookiesFile = FindAvailableCookiesFile();
            if (!string.IsNullOrWhiteSpace(cookiesFile))
            {
                psi.ArgumentList.Add("--cookies");
                psi.ArgumentList.Add(cookiesFile);
            }
            else if (!string.IsNullOrWhiteSpace(cookiesFromBrowser))
            {
                psi.ArgumentList.Add("--cookies-from-browser");
                psi.ArgumentList.Add(cookiesFromBrowser);
            }

            AppendStreamHeadersIfRequired(psi, url);
            psi.ArgumentList.Add(url);
            psi.EnvironmentVariables["PYTHONIOENCODING"] = "utf-8";

            using (Process process = Process.Start(psi)!)
            {
                var stdoutTask = process.StandardOutput.ReadToEndAsync();
                var stderrTask = process.StandardError.ReadToEndAsync();
                await Task.WhenAll(stdoutTask, stderrTask);
                await process.WaitForExitAsync();

                string jsonOutput = await stdoutTask;
                string errorOutput = await stderrTask;

                if (process.ExitCode == 0 && !string.IsNullOrWhiteSpace(jsonOutput))
                {
                    return (true, jsonOutput, null);
                }

                string firstErrorLine = (errorOutput.Split('\n')[0])?.Trim();
                return (false, null, string.IsNullOrWhiteSpace(firstErrorLine) ? "yt-dlp process failed." : firstErrorLine);
            }
        }

        /// <summary>
        /// Fetches playlist metadata using yt-dlp --flat-playlist -J.
        /// Returns the raw JSON string containing playlist title and entries.
        /// </summary>
        public async Task<string?> GetPlaylistInfoAsync(string url)
        {
            if (!_dependencyManager.IsYtDlpReady)
            {
                await _dependencyManager.WaitForInitializationAsync();
                if (!_dependencyManager.IsYtDlpReady) return null;
            }

            try
            {
                var json = await RunPlaylistInfoInternalAsync(url, useFallbackClients: false);
                if (!string.IsNullOrWhiteSpace(json)) return json;

                if (IsYouTubeLink(url))
                {
                    return await RunPlaylistInfoInternalAsync(url, useFallbackClients: true);
                }
                return null;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Error fetching playlist info: {ex.Message}");
                if (IsYouTubeLink(url))
                {
                    try
                    {
                        return await RunPlaylistInfoInternalAsync(url, useFallbackClients: true);
                    }
                    catch { }
                }
                return null;
            }
        }

        private async Task<string?> RunPlaylistInfoInternalAsync(string url, bool useFallbackClients)
        {
            ProcessStartInfo psi = new ProcessStartInfo
            {
                FileName = _dependencyManager.YtDlpExecutablePath,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
                StandardErrorEncoding = System.Text.Encoding.UTF8
            };
            psi.ArgumentList.Add("--flat-playlist");
            psi.ArgumentList.Add("-J");
            psi.ArgumentList.Add("--no-warnings");
            psi.ArgumentList.Add("--ignore-config");
            AppendYouTubeExtractorArgs(psi, useFallbackClients);

            string? cookiesFile = FindAvailableCookiesFile();
            if (!string.IsNullOrWhiteSpace(cookiesFile))
            {
                psi.ArgumentList.Add("--cookies");
                psi.ArgumentList.Add(cookiesFile);
            }

            psi.ArgumentList.Add(url);
            psi.EnvironmentVariables["PYTHONIOENCODING"] = "utf-8";

            using (Process process = Process.Start(psi)!)
            {
                var stdoutTask = process.StandardOutput.ReadToEndAsync();
                var stderrTask = process.StandardError.ReadToEndAsync();
                await Task.WhenAll(stdoutTask, stderrTask);
                await process.WaitForExitAsync();

                string jsonOutput = await stdoutTask;
                if (process.ExitCode != 0 || string.IsNullOrWhiteSpace(jsonOutput))
                {
                    return null;
                }
                return jsonOutput;
            }
        }

        public async Task DownloadDirectFileAsync(string url, string tempDownloadFolder, string finalDestinationFolder, CancellationToken cancellationToken, Dictionary<string, string>? customHeaders = null, string? overrideFileName = null)
        {
            string jobTempFolder = Path.Combine(tempDownloadFolder, $"direct_{Guid.NewGuid():N}");
            Directory.CreateDirectory(jobTempFolder);

            string tempFileName = "unknown_file.dat";
            string? tempFilePath = null;

            try
            {
                if (!string.IsNullOrWhiteSpace(overrideFileName))
                {
                    tempFileName = overrideFileName;
                }
                else
                {
                    try
                    {
                        using var headReq = new HttpRequestMessage(HttpMethod.Head, url);
                        headReq.Headers.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36");
                        if (customHeaders != null)
                        {
                            foreach (var kvp in customHeaders)
                                headReq.Headers.TryAddWithoutValidation(kvp.Key, kvp.Value);
                        }
                        using var headResp = await _httpClient.SendAsync(headReq, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                        tempFileName = GetFileNameFromHeaders(headResp, url);
                    }
                    catch
                    {
                        try
                        {
                            var uri = new Uri(url);
                            tempFileName = Path.GetFileName(uri.LocalPath);
                            if (string.IsNullOrWhiteSpace(tempFileName))
                                tempFileName = "download.dat";
                        }
                        catch
                        {
                            tempFileName = "download.dat";
                        }
                    }
                }

                tempFilePath = Path.Combine(jobTempFolder, tempFileName);
                ReportProgress("Initializing download...", tempFileName, 0, true);

                if (EnableMultiConnectionAcceleration)
                {
                    var engine = new SegmentedDownloadEngine(_httpClient);
                    var progress = new Progress<EngineProgressReport>(report =>
                    {
                        string msg = (report.TotalBytes.HasValue && report.TotalBytes.Value > 0)
                            ? $"Downloading: {report.Percentage:F1}% of {Utilities.FormatBytesOutput(report.TotalBytes.Value)} ({report.FormattedSpeed})"
                            : $"Downloading ({Utilities.FormatBytesOutput(report.TotalBytesRead)}) {report.FormattedSpeed}...";

                        var args = new DownloadProgressArgs(report.Percentage, false, msg, tempFileName)
                        {
                            Segments = report.Segments,
                            FormattedSpeed = report.FormattedSpeed
                        };
                        ProgressChanged?.Invoke(this, args);
                    });

                    await engine.DownloadFileAsync(url, tempFilePath, MaxConcurrentConnections, cancellationToken, progress, customHeaders);
                }
                else
                {
                    using (var request = new HttpRequestMessage(HttpMethod.Get, url))
                    {
                        request.Headers.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36");
                        if (customHeaders != null)
                        {
                            foreach (var kvp in customHeaders)
                            {
                                request.Headers.TryAddWithoutValidation(kvp.Key, kvp.Value);
                            }
                        }

                        using (var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken))
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            response.EnsureSuccessStatusCode();

                            if (string.IsNullOrWhiteSpace(overrideFileName))
                            {
                                tempFileName = GetFileNameFromHeaders(response, url);
                                tempFilePath = Path.Combine(jobTempFolder, tempFileName);
                            }

                            long? totalBytes = response.Content.Headers.ContentLength;
                            int lastPercentage = -1;

                            using (var fileStream = new FileStream(tempFilePath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
                            using (var stream = await response.Content.ReadAsStreamAsync(cancellationToken))
                            {
                                byte[] buffer = new byte[81920]; int bytesRead; long totalBytesRead = 0;

                                while ((bytesRead = await stream.ReadAsync(buffer, 0, buffer.Length, cancellationToken)) > 0)
                                {
                                    cancellationToken.ThrowIfCancellationRequested();
                                    await fileStream.WriteAsync(buffer, 0, bytesRead, cancellationToken);
                                    totalBytesRead += bytesRead;

                                    if (totalBytes.HasValue && totalBytes.Value > 0)
                                    {
                                        double percentage = (double)totalBytesRead / totalBytes.Value * 100;
                                        if ((int)percentage != lastPercentage)
                                        {
                                            ReportProgress($"Downloading: {percentage:F1}% of {Utilities.FormatBytesOutput(totalBytes.Value)}", tempFileName, percentage, false);
                                            lastPercentage = (int)percentage;
                                        }
                                    }
                                    else
                                    {
                                        ReportProgress($"Downloading ({Utilities.FormatBytesOutput(totalBytesRead)})...", tempFileName, 0, true);
                                    }
                                }
                            }
                        }
                    }
                }

                CopyToFinalDestinationAndClean(jobTempFolder, finalDestinationFolder, url);
                ReportProgress($"Download complete — saved as '{tempFileName}'", tempFileName, 100, false);
            }
            catch (OperationCanceledException)
            {
                if (tempFilePath != null && File.Exists(tempFilePath))
                {
                    try { File.Delete(tempFilePath); } catch { }
                }
                throw;
            }
            catch (Exception ex)
            {
                if (tempFilePath != null && File.Exists(tempFilePath))
                {
                    try { File.Delete(tempFilePath); } catch { }
                }
                throw new Exception($"Download Error: {ex.Message}");
            }
            finally
            {
                try
                {
                    if (Directory.Exists(jobTempFolder))
                    {
                        Directory.Delete(jobTempFolder, true);
                    }
                }
                catch { }
            }
        }

        public async Task DownloadGoogleDriveFileWithStructureAsync(string fileId, string destinationFilePath, CancellationToken cancellationToken, IProgress<DownloadProgressArgs>? progress = null)
        {
            string? dir = Path.GetDirectoryName(destinationFilePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string tempFilePath = destinationFilePath + ".tmp_" + Guid.NewGuid().ToString("N");
            string fileName = Path.GetFileName(destinationFilePath);

            var cookieContainer = new CookieContainer();
            using var handler = new HttpClientHandler
            {
                CookieContainer = cookieContainer,
                AllowAutoRedirect = true,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
            };
            using var client = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromMinutes(30)
            };
            client.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36");

            try
            {
                string directUrl = $"https://drive.google.com/uc?export=download&confirm=t&id={fileId}";
                string? confirmUrl = null;
                var response = await client.GetAsync(directUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                response.EnsureSuccessStatusCode();

                // Check if Google showed virus scan warning / confirmation HTML page
                string mediaType = response.Content.Headers.ContentType?.MediaType ?? "";
                if (mediaType.Equals("text/html", StringComparison.OrdinalIgnoreCase))
                {
                    string html = await response.Content.ReadAsStringAsync(cancellationToken);
                    response.Dispose();

                    // Parse download-form: action and inputs
                    var formMatch = Regex.Match(html, @"<form[^>]+id=""download-form""[^>]+action=""([^""]+)""", RegexOptions.IgnoreCase);
                    string actionUrl = formMatch.Success ? formMatch.Groups[1].Value : "https://drive.usercontent.google.com/download";
                    if (!actionUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                    {
                        actionUrl = "https://drive.usercontent.google.com" + (actionUrl.StartsWith("/") ? "" : "/") + actionUrl;
                    }

                    var inputMatches = Regex.Matches(html, @"<input[^>]+name=""([^""]+)""[^>]+value=""([^""]*)""", RegexOptions.IgnoreCase);
                    var queryParams = new List<string>();
                    foreach (Match im in inputMatches)
                    {
                        string k = im.Groups[1].Value;
                        string v = im.Groups[2].Value;
                        queryParams.Add($"{Uri.EscapeDataString(k)}={Uri.EscapeDataString(v)}");
                    }

                    confirmUrl = queryParams.Count > 0 ? $"{actionUrl}?{string.Join("&", queryParams)}" : actionUrl;

                    response = await client.GetAsync(confirmUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                    response.EnsureSuccessStatusCode();
                }

                string finalDownloadUrl = confirmUrl ?? directUrl;

                if (EnableMultiConnectionAcceleration)
                {
                    response.Dispose();
                    var cookieHeaders = new Dictionary<string, string>();
                    try
                    {
                        string cookieHeaderStr = cookieContainer.GetCookieHeader(new Uri(finalDownloadUrl));
                        if (!string.IsNullOrEmpty(cookieHeaderStr))
                        {
                            cookieHeaders["Cookie"] = cookieHeaderStr;
                        }
                    }
                    catch { }

                    var engine = new SegmentedDownloadEngine(client);
                    var engineProg = new Progress<EngineProgressReport>(report =>
                    {
                        string msg = (report.TotalBytes.HasValue && report.TotalBytes.Value > 0)
                            ? $"{report.Percentage:F1}% of {Utilities.FormatBytesOutput(report.TotalBytes.Value)} ({report.FormattedSpeed})"
                            : $"{Utilities.FormatBytesOutput(report.TotalBytesRead)} ({report.FormattedSpeed})";

                        var args = new DownloadProgressArgs(report.Percentage, false, msg, fileName)
                        {
                            Segments = report.Segments,
                            FormattedSpeed = report.FormattedSpeed
                        };
                        progress?.Report(args);
                        ProgressChanged?.Invoke(this, args);
                    });

                    await engine.DownloadFileAsync(finalDownloadUrl, destinationFilePath, MaxConcurrentConnections, cancellationToken, engineProg, cookieHeaders);
                }
                else
                {
                    long? totalBytes = response.Content.Headers.ContentLength;
                    int lastPercentage = -1;

                    using (var fileStream = new FileStream(tempFilePath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
                    using (var stream = await response.Content.ReadAsStreamAsync(cancellationToken))
                    {
                        byte[] buffer = new byte[81920];
                        int bytesRead;
                        long totalBytesRead = 0;

                        while ((bytesRead = await stream.ReadAsync(buffer, 0, buffer.Length, cancellationToken)) > 0)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            await fileStream.WriteAsync(buffer, 0, bytesRead, cancellationToken);
                            totalBytesRead += bytesRead;

                            if (totalBytes.HasValue && totalBytes.Value > 0)
                            {
                                double percentage = (double)totalBytesRead / totalBytes.Value * 100;
                                if ((int)percentage != lastPercentage)
                                {
                                    string msg = $"{percentage:F1}% of {Utilities.FormatBytesOutput(totalBytes.Value)}";
                                    var args = new DownloadProgressArgs(percentage, false, msg, fileName);
                                    progress?.Report(args);
                                    ProgressChanged?.Invoke(this, args);
                                    lastPercentage = (int)percentage;
                                }
                            }
                            else
                            {
                                string msg = $"{Utilities.FormatBytesOutput(totalBytesRead)} downloaded";
                                var args = new DownloadProgressArgs(0, true, msg, fileName);
                                progress?.Report(args);
                                ProgressChanged?.Invoke(this, args);
                            }
                        }
                    }

                    response.Dispose();

                    if (File.Exists(destinationFilePath))
                    {
                        File.Delete(destinationFilePath);
                    }
                    File.Move(tempFilePath, destinationFilePath);
                }

                FileDownloaded?.Invoke(destinationFilePath, directUrl);

                var doneArgs = new DownloadProgressArgs(100, false, "Download complete", fileName);
                progress?.Report(doneArgs);
                ProgressChanged?.Invoke(this, doneArgs);
            }
            catch (OperationCanceledException)
            {
                if (File.Exists(tempFilePath))
                {
                    try { File.Delete(tempFilePath); } catch { }
                }
                throw;
            }
            catch (Exception ex)
            {
                if (File.Exists(tempFilePath))
                {
                    try { File.Delete(tempFilePath); } catch { }
                }
                throw new Exception($"Google Drive Download Error: {ex.Message}");
            }
        }

        public string GetFileNameFromHeaders(HttpResponseMessage response, string url)
        {
            string? fileName = null;
            if (response.Content.Headers.ContentDisposition != null)
            {
                fileName = response.Content.Headers.ContentDisposition.FileNameStar;
                if (string.IsNullOrWhiteSpace(fileName)) { fileName = response.Content.Headers.ContentDisposition.FileName; }
            }
            if (string.IsNullOrWhiteSpace(fileName))
            {
                if (Uri.TryCreate(url, UriKind.Absolute, out Uri uri))
                {
                    string pathFileName = Path.GetFileName(uri.LocalPath);
                    if (!string.IsNullOrWhiteSpace(pathFileName) && (pathFileName.Contains(".") || !string.IsNullOrEmpty(Path.GetExtension(pathFileName))))
                    {
                        fileName = pathFileName;
                    }
                }
            }
            fileName = Utilities.SanitizeFileName(Uri.UnescapeDataString(fileName ?? ""));
            if (string.IsNullOrWhiteSpace(fileName) || string.IsNullOrWhiteSpace(Path.GetExtension(fileName)))
            {
                string extension = Utilities.GetExtensionFromMimeType(response.Content.Headers.ContentType?.MediaType);
                string baseName = (string.IsNullOrWhiteSpace(fileName) || fileName == "downloaded_file")
                                  ? (IsGoogleDriveLink(url) ? "gdrive_download" : "downloaded_file")
                                  : Path.GetFileNameWithoutExtension(fileName);
                fileName = baseName + extension;
            }
            return string.IsNullOrWhiteSpace(fileName) ? "unknown_file.dat" : Utilities.SanitizeFileName(fileName);
        }

        public async Task<bool> DownloadWithYtDlpAsync(string url, string? formatSelection, string tempDownloadFolder, string finalDestinationFolder, bool extractAudio, string audioFormat, bool useTrimming, double trimStartSeconds, double trimEndSeconds, CancellationToken cancellationToken, string? overrideFileName = null, IProgress<DownloadProgressArgs>? progressCallback = null)
        {
            if (!_dependencyManager.IsYtDlpReady)
            {
                progressCallback?.Report(new DownloadProgressArgs(0, isIndeterminate: true, statusMessage: "Waiting for tools update to complete..."));
                ProgressChanged?.Invoke(this, new DownloadProgressArgs(0, isIndeterminate: true, statusMessage: "Waiting for tools update to complete..."));
                await _dependencyManager.WaitForInitializationAsync(cancellationToken);
                if (!_dependencyManager.IsYtDlpReady)
                {
                    throw new Exception("yt-dlp is not available.");
                }
            }

            url = CleanUrl(url);

            // Alloha/vkvideo.cloud HLS: use yt-dlp with native HLS downloader and CDN headers;
            // fall back to ffmpeg if yt-dlp encounters an error.
            if (!extractAudio && !useTrimming &&
                (url.Contains("vkvideo.cloud", StringComparison.OrdinalIgnoreCase) ||
                 url.Contains("cdnlbox", StringComparison.OrdinalIgnoreCase)))
            {
                try
                {
                    return await ExecuteYtDlpDownloadAsync(
                        url, formatSelection ?? "best", tempDownloadFolder, finalDestinationFolder,
                        extractAudio, audioFormat, useTrimming, trimStartSeconds, trimEndSeconds,
                        cancellationToken, overrideFileName, null, progressCallback);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ytEx)
                {
                    Debug.WriteLine($"[DownloadService] yt-dlp failed for Alloha HLS: {ytEx.Message}. Falling back to ffmpeg...");
                    return await DownloadAllohaHlsWithFfmpegAsync(
                        url, tempDownloadFolder, finalDestinationFolder,
                        overrideFileName, cancellationToken, progressCallback);
                }
            }

            // If it's a Spotify / search query, prepare multi-attempt search queries
            if (url.StartsWith("ytsearch", StringComparison.OrdinalIgnoreCase))
            {
                var searchQueries = new List<string> { url };
                foreach (var fallback in GenerateFallbackSearchQueries(url))
                {
                    if (!searchQueries.Contains(fallback))
                    {
                        searchQueries.Add(fallback);
                    }
                }

                Exception? lastSearchEx = null;
                foreach (var query in searchQueries)
                {
                    try
                    {
                        return await ExecuteYtDlpDownloadAsync(query, formatSelection, tempDownloadFolder, finalDestinationFolder, extractAudio, audioFormat, useTrimming, trimStartSeconds, trimEndSeconds, cancellationToken, overrideFileName, null, progressCallback);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        lastSearchEx = ex;
                        Debug.WriteLine($"Search attempt '{query}' failed: {ex.Message}");
                    }
                }

                throw lastSearchEx ?? new Exception("No search results found on YouTube.");
            }

            // Direct TikTok no-watermark extraction
            if (IsTikTokLink(url) && !useTrimming)
            {
                try
                {
                    var mediaInfo = await _tikTokExtractor.ExtractTikTokMediaAsync(url);
                    if (mediaInfo != null)
                    {
                        string? targetUrl = extractAudio && !string.IsNullOrWhiteSpace(mediaInfo.DirectAudioUrl)
                            ? mediaInfo.DirectAudioUrl
                            : mediaInfo.DirectVideoUrl;

                        if (!string.IsNullOrWhiteSpace(targetUrl))
                        {
                            string title = !string.IsNullOrWhiteSpace(overrideFileName) ? overrideFileName : (mediaInfo.Title ?? "TikTok Video");
                            string ext = extractAudio ? (audioFormat ?? "mp3") : "mp4";
                            string cleanName = Utilities.SanitizeFileName(title);
                            if (!cleanName.EndsWith("." + ext, StringComparison.OrdinalIgnoreCase)) cleanName += "." + ext;

                            await DownloadDirectFileAsync(targetUrl, tempDownloadFolder, finalDestinationFolder, cancellationToken, null, cleanName);
                            return true;
                        }
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"Direct TikTok download fallback failed: {ex.Message}");
                }
            }

            // Attempt Prism-style Accelerated Segmented Media Download if enabled and not trimming
            if (EnableMultiConnectionAcceleration && !useTrimming && !url.StartsWith("ytsearch", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    var acceleratedService = new AcceleratedMediaDownloadService(_dependencyManager, _httpClient);
                    bool acceleratedSuccess = await acceleratedService.TryDownloadAcceleratedAsync(
                        url, formatSelection, tempDownloadFolder, finalDestinationFolder,
                        extractAudio, audioFormat, cancellationToken, overrideFileName, progressCallback);

                    if (acceleratedSuccess)
                    {
                        return true;
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"Accelerated media download failed, falling back to standard yt-dlp: {ex.Message}");
                }
            }

            try
            {
                return await ExecuteYtDlpDownloadAsync(url, formatSelection, tempDownloadFolder, finalDestinationFolder, extractAudio, audioFormat, useTrimming, trimStartSeconds, trimEndSeconds, cancellationToken, overrideFileName, null, progressCallback);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (IsInstagramLink(url))
                {
                    // Attempt 1: Fast direct HTTP extraction fallback (SnapSave / SaveIG API)
                    var (directMediaUrl, referer) = await TryExtractInstagramDirectUrlAsync(url);
                    if (!string.IsNullOrWhiteSpace(directMediaUrl))
                    {
                        try
                        {
                            var headers = new Dictionary<string, string>();
                            if (!string.IsNullOrWhiteSpace(referer))
                            {
                                headers["Referer"] = referer;
                            }
                            await DownloadDirectFileAsync(directMediaUrl, tempDownloadFolder, finalDestinationFolder, cancellationToken, headers);
                            return true;
                        }
                        catch (Exception directEx)
                        {
                            Debug.WriteLine($"Direct Instagram download fallback failed: {directEx.Message}");
                        }
                    }

                    // Attempt 2: Browser cookies fallback
                    string[] browsers = new[] { "chrome", "edge", "firefox", "brave", "opera", "vivaldi" };
                    foreach (var browser in browsers)
                    {
                        try
                        {
                            return await ExecuteYtDlpDownloadAsync(url, formatSelection, tempDownloadFolder, finalDestinationFolder, extractAudio, audioFormat, useTrimming, trimStartSeconds, trimEndSeconds, cancellationToken, overrideFileName, browser);
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch { /* best effort */ }
                    }

                    throw new Exception("Instagram requires login for this video. Log in to Instagram in your browser (Chrome/Edge/Firefox) or verify the link.");
                }

                if (IsYouTubeLink(url))
                {
                    string errText = ex.Message ?? "";
                    bool isAgeRestricted = errText.Contains("Sign in to confirm your age", StringComparison.OrdinalIgnoreCase) ||
                                          errText.Contains("inappropriate for some users", StringComparison.OrdinalIgnoreCase) ||
                                          errText.Contains("age-restricted", StringComparison.OrdinalIgnoreCase) ||
                                          errText.Contains("requires authentication", StringComparison.OrdinalIgnoreCase);

                    // If YouTube failed due to age restriction, immediately search and download track from SoundCloud
                    if (isAgeRestricted)
                    {
                        string rawTitle = !string.IsNullOrWhiteSpace(overrideFileName)
                            ? overrideFileName
                            : (await GetYouTubeOEmbedTitleAsync(url) ?? "");

                        string searchTitle = CleanTitleForSoundCloudSearch(rawTitle);
                        if (!string.IsNullOrWhiteSpace(searchTitle))
                        {
                            try
                            {
                                Debug.WriteLine($"[DownloadService] YouTube age-restricted. Falling back to SoundCloud search: '{searchTitle}'");
                                string statusMsg = $"YouTube age-restricted. Searching SoundCloud for '{searchTitle}'...";
                                progressCallback?.Report(new DownloadProgressArgs(0, isIndeterminate: true, statusMessage: statusMsg));
                                ProgressChanged?.Invoke(this, new DownloadProgressArgs(0, isIndeterminate: true, statusMessage: statusMsg));

                                string scQuery = $"scsearch1:{searchTitle}";
                                string targetAudioFormat = !string.IsNullOrWhiteSpace(audioFormat) && audioFormat != "best" ? audioFormat : "mp3";

                                return await ExecuteYtDlpDownloadAsync(
                                    scQuery,
                                    "bestaudio/best",
                                    tempDownloadFolder,
                                    finalDestinationFolder,
                                    extractAudio: true,
                                    audioFormat: targetAudioFormat,
                                    useTrimming: useTrimming,
                                    trimStartSeconds: trimStartSeconds,
                                    trimEndSeconds: trimEndSeconds,
                                    cancellationToken: cancellationToken,
                                    overrideFileName: !string.IsNullOrWhiteSpace(overrideFileName) ? overrideFileName : rawTitle,
                                    cookiesFromBrowser: null,
                                    progressCallback: progressCallback);
                            }
                            catch (OperationCanceledException)
                            {
                                throw;
                            }
                            catch (Exception scEx)
                            {
                                Debug.WriteLine($"[DownloadService] SoundCloud search fallback failed: {scEx.Message}");
                            }
                        }
                    }

                    // Otherwise (or if SoundCloud search had no results), attempt browser cookies fallback
                    string[] browserList = new[] { "chrome", "edge" };
                    foreach (var browser in browserList)
                    {
                        try
                        {
                            return await ExecuteYtDlpDownloadAsync(url, formatSelection, tempDownloadFolder, finalDestinationFolder, extractAudio, audioFormat, useTrimming, trimStartSeconds, trimEndSeconds, cancellationToken, overrideFileName, browser, progressCallback);
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch { /* best effort */ }
                    }
                }

                // For other platform links: Attempt browser cookies fallback
                string[] otherBrowsers = new[] { "chrome", "edge", "firefox", "brave", "opera", "vivaldi" };
                foreach (var browser in otherBrowsers)
                {
                    try
                    {
                        return await ExecuteYtDlpDownloadAsync(url, formatSelection, tempDownloadFolder, finalDestinationFolder, extractAudio, audioFormat, useTrimming, trimStartSeconds, trimEndSeconds, cancellationToken, overrideFileName, browser);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch { /* best effort */ }
                }

                // If specific format failed, retry with robust unified format "best" / "bestaudio"
                try
                {
                    string fallbackFormat = extractAudio ? "bestaudio/best" : "best";
                    return await ExecuteYtDlpDownloadAsync(url, fallbackFormat, tempDownloadFolder, finalDestinationFolder, extractAudio, audioFormat, useTrimming, trimStartSeconds, trimEndSeconds, cancellationToken, overrideFileName, null, progressCallback);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch { /* best effort */ }

                throw;
            }
        }

        private static IEnumerable<string> GenerateFallbackSearchQueries(string originalQuery)
        {
            if (!originalQuery.StartsWith("ytsearch", StringComparison.OrdinalIgnoreCase))
            {
                yield break;
            }

            int colonIdx = originalQuery.IndexOf(':');
            if (colonIdx < 0 || colonIdx >= originalQuery.Length - 1)
            {
                yield break;
            }

            string prefix = originalQuery.Substring(0, colonIdx + 1);
            string text = originalQuery.Substring(colonIdx + 1).Trim();

            // Clean 1: Strip special punctuation, emojis, quotes, symbols
            string clean = Regex.Replace(text, @"[^\w\s\-\.\,\(\)\[\]]", " ", RegexOptions.Compiled);
            clean = Regex.Replace(clean, @"\s+", " ").Trim();

            if (!string.Equals(clean, text, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(clean))
            {
                yield return $"{prefix}{clean}";
            }

            // Clean 2: If contains " - ", split primary artist and clean title
            if (text.Contains(" - "))
            {
                var parts = text.Split(new[] { " - " }, 2, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 2)
                {
                    string rawArtist = parts[0].Trim();
                    string rawTitle = parts[1].Trim();

                    // Extract primary artist before comma, &, feat, ft.
                    string primaryArtist = Regex.Split(rawArtist, @",|&|\bfeat\.?|\bft\.?", RegexOptions.IgnoreCase)[0].Trim();

                    // Clean title removing (feat. ...), [Official ...], etc.
                    string cleanTitle = Regex.Replace(rawTitle, @"\((?:feat\.?|ft\.?|official|video|audio|lyrics|extended|prod\.?).*?\)", "", RegexOptions.IgnoreCase);
                    cleanTitle = Regex.Replace(cleanTitle, @"\[(?:feat\.?|ft\.?|official|video|audio|lyrics|extended|prod\.?).*?\]", "", RegexOptions.IgnoreCase);
                    cleanTitle = Regex.Replace(cleanTitle, @"[^\w\s\-]", " ", RegexOptions.Compiled);
                    cleanTitle = Regex.Replace(cleanTitle, @"\s+", " ").Trim();

                    if (!string.IsNullOrWhiteSpace(primaryArtist) && !string.IsNullOrWhiteSpace(cleanTitle))
                    {
                        yield return $"{prefix}{primaryArtist} {cleanTitle}";
                    }

                    if (!string.IsNullOrWhiteSpace(cleanTitle) && cleanTitle.Length > 2)
                    {
                        yield return $"{prefix}{cleanTitle}";
                    }
                }
            }
        }

        public async Task<(string? DirectUrl, string? Referer)> TryExtractInstagramDirectUrlAsync(string instagramUrl)
        {
            string cleanUrl = CleanUrl(instagramUrl).Replace("/reels/", "/reel/");

            // Provider 1: SnapSave (snapsave.app) with JS Unpacker
            try
            {
                var request = new HttpRequestMessage(HttpMethod.Post, "https://snapsave.app/action.php");
                request.Headers.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36");
                request.Headers.Add("Origin", "https://snapsave.app");
                request.Headers.Add("Referer", "https://snapsave.app/");
                request.Content = new FormUrlEncodedContent(new[]
                {
                    new KeyValuePair<string, string>("url", cleanUrl)
                });

                using (var response = await _httpClient.SendAsync(request))
                {
                    if (response.IsSuccessStatusCode)
                    {
                        string jsText = await response.Content.ReadAsStringAsync();
                        string? html = DecodeSnapSaveJs(jsText);
                        if (string.IsNullOrWhiteSpace(html)) html = jsText;

                        var match = Regex.Match(html, @"href=\\?""(https://[^""\\]*rapidcdn\.app[^""\\]*)\\?""", RegexOptions.IgnoreCase);
                        if (!match.Success) match = Regex.Match(html, @"href=\\?""(https://[^""\\]+\.mp4[^""\\]*)\\?""", RegexOptions.IgnoreCase);
                        if (!match.Success) match = Regex.Match(html, @"href=\\?""(https://[^""\\]*cdninstagram[^""\\]*)\\?""", RegexOptions.IgnoreCase);
                        if (!match.Success) match = Regex.Match(html, @"href=\\?""(https://[^""\\]+)\\?""", RegexOptions.IgnoreCase);

                        if (match.Success)
                        {
                            string link = System.Net.WebUtility.HtmlDecode(match.Groups[1].Value);
                            return (link, "https://snapsave.app/");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"SnapSave extraction error: {ex.Message}");
            }

            // Provider 2: SaveIG (saveig.app)
            try
            {
                var request = new HttpRequestMessage(HttpMethod.Post, "https://saveig.app/api/ajaxSearch");
                request.Headers.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36");
                request.Headers.Add("X-Requested-With", "XMLHttpRequest");
                request.Headers.Add("Origin", "https://saveig.app");
                request.Headers.Add("Referer", "https://saveig.app/");
                request.Content = new FormUrlEncodedContent(new[]
                {
                    new KeyValuePair<string, string>("q", cleanUrl),
                    new KeyValuePair<string, string>("t", "media"),
                    new KeyValuePair<string, string>("lang", "en")
                });

                using (var response = await _httpClient.SendAsync(request))
                {
                    if (response.IsSuccessStatusCode)
                    {
                        string json = await response.Content.ReadAsStringAsync();
                        var obj = Newtonsoft.Json.Linq.JObject.Parse(json);
                        string? htmlData = obj["data"]?.ToString();
                        if (!string.IsNullOrWhiteSpace(htmlData))
                        {
                            var match = Regex.Match(htmlData, @"href=""([^""]*download\.php[^""]*)""", RegexOptions.IgnoreCase);
                            if (!match.Success) match = Regex.Match(htmlData, @"href=""([^""]+\.mp4[^""]*)""", RegexOptions.IgnoreCase);
                            if (!match.Success) match = Regex.Match(htmlData, @"href=""([^""]*cdninstagram[^""]*)""", RegexOptions.IgnoreCase);

                            if (match.Success)
                            {
                                string link = match.Groups[1].Value;
                                if (link.StartsWith("/")) link = "https://saveig.app" + link;
                                return (link, "https://saveig.app/");
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"SaveIG extraction error: {ex.Message}");
            }

            return (null, null);
        }

        private static string? DecodeSnapSaveJs(string jsText)
        {
            try
            {
                var m = Regex.Match(jsText, @"\}\s*\(\s*""([^""]*)""\s*,\s*(\d+)\s*,\s*""([^""]*)""\s*,\s*(\d+)\s*,\s*(\d+)\s*,\s*(\d+)\s*\)");
                if (!m.Success) return null;

                string h = m.Groups[1].Value;
                int u = int.Parse(m.Groups[2].Value);
                string n = m.Groups[3].Value;
                int t = int.Parse(m.Groups[4].Value);
                int e = int.Parse(m.Groups[5].Value);

                char delim = n[e];
                var sb = new System.Text.StringBuilder();

                string[] tokens = h.Split(delim);
                foreach (string rawS in tokens)
                {
                    if (string.IsNullOrEmpty(rawS)) continue;

                    long val = 0;
                    long multiplier = 1;

                    for (int idx = rawS.Length - 1; idx >= 0; idx--)
                    {
                        int pos = n.IndexOf(rawS[idx]);
                        if (pos >= 0)
                        {
                            val += pos * multiplier;
                        }
                        multiplier *= e;
                    }

                    long decodedVal = val - t;
                    sb.Append((char)decodedVal);
                }

                return sb.ToString();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"SnapSave JS decode error: {ex.Message}");
                return null;
            }
        }

        private async Task<bool> ExecuteYtDlpDownloadAsync(string url, string? formatSelection, string tempDownloadFolder, string finalDestinationFolder, bool extractAudio, string audioFormat, bool useTrimming, double trimStartSeconds, double trimEndSeconds, CancellationToken cancellationToken, string? overrideFileName, string? cookiesFromBrowser, IProgress<DownloadProgressArgs>? progressCallback = null, bool useFallbackClients = false)
        {
            // Create an isolated subfolder for this specific download job (short name to avoid Windows MAX_PATH limits)
            string jobTempFolder = Path.Combine(tempDownloadFolder, $"d_{Guid.NewGuid().ToString("N").Substring(0, 8)}");
            Directory.CreateDirectory(jobTempFolder);

            // Apply filename template (defaults to {title} -> %(title)s.%(ext)s)
            string baseFileNameTemplate = ConvertTemplateToYtDlp(CustomFilenameTemplate);
            if ((IsKnownAudioPlatformLink(url) || url.StartsWith("scsearch", StringComparison.OrdinalIgnoreCase)) && extractAudio && (string.IsNullOrWhiteSpace(CustomFilenameTemplate) || CustomFilenameTemplate == "{title}"))
            {
                baseFileNameTemplate = "%(uploader)s - %(title)s.%(ext)s";
            }

            ProcessStartInfo psi = new ProcessStartInfo
            {
                FileName = _dependencyManager.YtDlpExecutablePath,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
                StandardErrorEncoding = System.Text.Encoding.UTF8
            };

            // Use -P for working directory and -o for filename template with --trim-filenames and --windows-filenames
            // to strictly avoid MAX_PATH (260 char) truncation or illegal characters on Windows
            psi.ArgumentList.Add("-P");
            psi.ArgumentList.Add(jobTempFolder);
            psi.ArgumentList.Add("-o");
            psi.ArgumentList.Add(baseFileNameTemplate);
            psi.ArgumentList.Add("--trim-filenames");
            psi.ArgumentList.Add("60");
            psi.ArgumentList.Add("--windows-filenames");

            if (extractAudio)
            {
                psi.ArgumentList.Add("--extract-audio");
                psi.ArgumentList.Add("--audio-format");
                psi.ArgumentList.Add(string.IsNullOrWhiteSpace(audioFormat) ? "mp3" : audioFormat);
                psi.ArgumentList.Add("--audio-quality");
                psi.ArgumentList.Add("0");
                psi.ArgumentList.Add("--no-keep-video");
                psi.ArgumentList.Add("-f");
                psi.ArgumentList.Add(string.IsNullOrWhiteSpace(formatSelection) ? "bestaudio/best" : formatSelection);
            }
            else
            {
                psi.ArgumentList.Add("-f");
                psi.ArgumentList.Add(formatSelection ?? "bestvideo+bestaudio/best");
                psi.ArgumentList.Add("--merge-output-format");
                psi.ArgumentList.Add("mp4");
            }

            psi.ArgumentList.Add("--no-playlist");
            psi.ArgumentList.Add("--progress");
            psi.ArgumentList.Add("--newline");
            psi.ArgumentList.Add("--no-warnings");
            psi.ArgumentList.Add("--ignore-config");
            psi.ArgumentList.Add("--retries");
            psi.ArgumentList.Add("10");
            psi.ArgumentList.Add("--fragment-retries");
            psi.ArgumentList.Add("10");
            psi.ArgumentList.Add("--file-access-retries");
            psi.ArgumentList.Add("5");
            AppendYouTubeExtractorArgs(psi, useFallbackClients);

            if (EnableMultiConnectionAcceleration)
            {
                psi.ArgumentList.Add("--concurrent-fragments");
                psi.ArgumentList.Add(MaxConcurrentConnections.ToString());
            }

            if (EnableSponsorBlock)
            {
                if (SponsorBlockRemove)
                {
                    psi.ArgumentList.Add("--sponsorblock-remove");
                    psi.ArgumentList.Add(SponsorBlockCategories);
                }
                else
                {
                    psi.ArgumentList.Add("--sponsorblock-mark");
                    psi.ArgumentList.Add(SponsorBlockCategories);
                }
            }

            string? cookiesFile = FindAvailableCookiesFile();
            if (!string.IsNullOrWhiteSpace(cookiesFile))
            {
                psi.ArgumentList.Add("--cookies");
                psi.ArgumentList.Add(cookiesFile);
            }
            else if (!string.IsNullOrWhiteSpace(cookiesFromBrowser))
            {
                psi.ArgumentList.Add("--cookies-from-browser");
                psi.ArgumentList.Add(cookiesFromBrowser);
            }

            bool usedDownloadSections = false;
            if (useTrimming && trimEndSeconds > trimStartSeconds)
            {
                string sectionArg = $"*{trimStartSeconds.ToString("F3", CultureInfo.InvariantCulture)}-{trimEndSeconds.ToString("F3", CultureInfo.InvariantCulture)}";
                psi.ArgumentList.Add("--download-sections");
                psi.ArgumentList.Add(sectionArg);
                psi.ArgumentList.Add("--force-keyframes-at-cuts");
                usedDownloadSections = true;
            }

            string ffmpegDir = Path.GetDirectoryName(_dependencyManager.FfmpegExecutablePath) ?? AppContext.BaseDirectory;
            if (File.Exists(_dependencyManager.FfmpegExecutablePath) || _dependencyManager.IsFfmpegReady)
            {
                psi.ArgumentList.Add("--ffmpeg-location");
                psi.ArgumentList.Add(ffmpegDir);
            }

            AppendStreamHeadersIfRequired(psi, url);
            psi.ArgumentList.Add(url);
            psi.EnvironmentVariables["PYTHONIOENCODING"] = "utf-8";

            bool progressStarted = false;
            double lastPercentage = 0;
            var stderrOutput = new System.Text.StringBuilder();

            try
            {
                using (Process process = new Process { StartInfo = psi, EnableRaisingEvents = true })
                {
                    process.OutputDataReceived += (s, e) =>
                    {
                        if (e.Data != null)
                        {
                            ParseYtDlpProgress(e.Data, ref progressStarted, ref lastPercentage, progressCallback);
                        }
                    };
                    
                    process.ErrorDataReceived += (s, e) =>
                    {
                        if (e.Data != null)
                        {
                            stderrOutput.AppendLine(e.Data);
                            if (useTrimming && e.Data.Contains("time="))
                            {
                                ParseFfmpegProgress(e.Data, trimStartSeconds, trimEndSeconds, ref lastPercentage);
                            }
                            else if (!e.Data.Contains("[debug]") && !useTrimming)
                            {
                                Debug.WriteLine($"yt-dlp stderr: {e.Data}");
                            }
                        }
                    };

                    process.Start();
                    process.BeginOutputReadLine();
                    process.BeginErrorReadLine();

                    try
                    {
                        await process.WaitForExitAsync(cancellationToken);
                    }
                    catch (TaskCanceledException)
                    {
                        if (!process.HasExited) process.Kill(true);
                        CleanDirectory(jobTempFolder);
                        throw new OperationCanceledException();
                    }
                    catch (Exception)
                    {
                        if (!process.HasExited) process.Kill(true);
                        CleanDirectory(jobTempFolder);
                        throw;
                    }

                    if (process.ExitCode == 0)
                    {
                        // Clean any temporary / partial files from job folder
                        var initialFiles = Directory.GetFiles(jobTempFolder);
                        foreach (var f in initialFiles.Where(IsTemporaryOrPartFile))
                        {
                            try { File.Delete(f); } catch { }
                        }

                        var validFiles = Directory.GetFiles(jobTempFolder).Where(f => !IsTemporaryOrPartFile(f)).ToList();

                        if (extractAudio)
                        {
                            string targetExt = "." + (string.IsNullOrWhiteSpace(audioFormat) ? "mp3" : audioFormat.TrimStart('.').ToLowerInvariant());
                            string? targetAudioFile = validFiles.FirstOrDefault(f => Path.GetExtension(f).Equals(targetExt, StringComparison.OrdinalIgnoreCase))
                                                   ?? validFiles.FirstOrDefault(f => IsAudioFile(f));

                            if (targetAudioFile != null)
                            {
                                // Remove any intermediate video files (.mp4, .webm) that may have been saved alongside
                                foreach (var videoFile in validFiles.Where(f => !IsAudioFile(f)))
                                {
                                    try { File.Delete(videoFile); } catch { }
                                }
                                validFiles = new List<string> { targetAudioFile };
                            }
                        }

                        if (validFiles.Count > 0)
                        {
                            string downloadedFile = validFiles[0];
                            string extension = Path.GetExtension(downloadedFile);
                            
                            if (!string.IsNullOrWhiteSpace(overrideFileName))
                            {
                                string sanitized = Utilities.SanitizeFileName(overrideFileName);
                                string newFileName = sanitized;
                                if (!newFileName.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
                                {
                                    newFileName += extension;
                                }
                                string newFilePath = Path.Combine(jobTempFolder, newFileName);
                                try
                                {
                                    if (string.Compare(downloadedFile, newFilePath, StringComparison.OrdinalIgnoreCase) != 0)
                                    {
                                        if (File.Exists(newFilePath))
                                        {
                                            File.Delete(newFilePath);
                                        }
                                        File.Move(downloadedFile, newFilePath);
                                    }
                                    downloadedFile = newFilePath;
                                }
                                catch (Exception ex)
                                {
                                    Debug.WriteLine($"Failed to rename downloaded file to override name: {ex.Message}");
                                }
                            }

                            if (useTrimming && trimEndSeconds > trimStartSeconds && !usedDownloadSections)
                            {
                                await TrimLocalVideoAsync(downloadedFile, finalDestinationFolder, extractAudio, audioFormat, trimStartSeconds, trimEndSeconds, cancellationToken);
                            }
                            else
                            {
                                CopyToFinalDestinationAndClean(jobTempFolder, finalDestinationFolder, url, extractAudio, audioFormat);
                            }
                        }
                        else
                        {
                            throw new Exception("No downloaded files found in the temporary folder.");
                        }
                    }
                    else
                    {
                        CleanDirectory(jobTempFolder);

                        if (!useFallbackClients && IsYouTubeLink(url) && !cancellationToken.IsCancellationRequested)
                        {
                            try
                            {
                                return await ExecuteYtDlpDownloadAsync(url, formatSelection, tempDownloadFolder, finalDestinationFolder, extractAudio, audioFormat, useTrimming, trimStartSeconds, trimEndSeconds, cancellationToken, overrideFileName, cookiesFromBrowser, progressCallback, useFallbackClients: true);
                            }
                            catch (OperationCanceledException)
                            {
                                throw;
                            }
                            catch { /* fallback failed, proceed to report error */ }
                        }

                        string errorMsg = stderrOutput.ToString();
                        if (errorMsg.Contains("Sign in to confirm your age", StringComparison.OrdinalIgnoreCase) ||
                            errorMsg.Contains("inappropriate for some users", StringComparison.OrdinalIgnoreCase) ||
                            errorMsg.Contains("age-restricted", StringComparison.OrdinalIgnoreCase))
                        {
                            throw new Exception("This YouTube video is age-restricted and requires signing in. Export cookies.txt from your browser (e.g. using browser extension 'Get cookies.txt LOCALLY') and place it into your Downloads or Universal Downloader folder.");
                        }

                        var errorLines = errorMsg.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                                               .Where(line => line.ToLower().Contains("error") || line.ToLower().Contains("failed"))
                                               .Take(3)
                                               .ToArray();
                        string details = errorLines.Length > 0 ? string.Join("; ", errorLines) : "Unknown error";
                        throw new Exception($"yt-dlp failed (exit code {process.ExitCode}): {details}");
                    }

                    return process.ExitCode == 0;
                }
            }
            finally
            {
                try
                {
                    if (Directory.Exists(jobTempFolder))
                    {
                        Directory.Delete(jobTempFolder, true);
                    }
                }
                catch { }
            }
        }

        /// <summary>
        /// Downloads an Alloha/vkvideo.cloud token-signed HLS stream directly with ffmpeg.
        /// yt-dlp's generic extractor sends the m3u8 manifest request without the required
        /// Referer/Origin headers and is rejected with 403. ffmpeg passes -headers to every
        /// request including the manifest itself, so the CDN accepts it.
        /// </summary>
        private async Task<bool> DownloadAllohaHlsWithFfmpegAsync(
            string url,
            string tempDownloadFolder,
            string finalDestinationFolder,
            string? overrideFileName,
            CancellationToken cancellationToken,
            IProgress<DownloadProgressArgs>? progressCallback = null)
        {
            void ReportFfmpegProgress(string msg, double pct = 0, bool ind = false)
            {
                var args = new DownloadProgressArgs(pct, ind, msg);
                if (progressCallback != null) progressCallback.Report(args);
                else ProgressChanged?.Invoke(this, args);
            }

            url = CleanUrl(url);

            if (!_dependencyManager.IsFfmpegReady && !File.Exists(_dependencyManager.FfmpegExecutablePath))
            {
                throw new Exception("ffmpeg is not available — cannot download Alloha HLS stream.");
            }

            string jobTempFolder = Path.Combine(tempDownloadFolder, $"a_{Guid.NewGuid().ToString("N").Substring(0, 8)}");
            Directory.CreateDirectory(jobTempFolder);

            string safeName = string.IsNullOrWhiteSpace(overrideFileName) ? "movie" : Utilities.SanitizeFileName(overrideFileName);
            if (safeName.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase))
                safeName = Path.GetFileNameWithoutExtension(safeName);
            // Trim to avoid MAX_PATH issues
            if (safeName.Length > 60) safeName = safeName.Substring(0, 60).TrimEnd();
            string outputFile = Path.Combine(jobTempFolder, safeName + ".mp4");

            // Use separate ffmpeg options to avoid embedded CR+LF in command-line arguments.
            // Windows CreateProcess/CommandLineToArgvW truncates arguments at CR+LF even inside
            // double-quoted strings, so passing multi-line -headers breaks on Windows.
            const string ua = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

            var psi = new ProcessStartInfo
            {
                FileName = _dependencyManager.FfmpegExecutablePath,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
                StandardErrorEncoding = System.Text.Encoding.UTF8
            };
            psi.ArgumentList.Add("-y");
            // Pass UA and Referer as dedicated ffmpeg options (no embedded newlines).
            // Origin must be passed via -headers; a single-header string ending with \r\n
            // is required by the CDN. Confirmed working via direct ffmpeg test.
            psi.ArgumentList.Add("-user_agent");
            psi.ArgumentList.Add(ua);
            psi.ArgumentList.Add("-referer");
            psi.ArgumentList.Add("https://allo.cdnlbox.club/");
            psi.ArgumentList.Add("-headers");
            psi.ArgumentList.Add("Origin: https://allo.cdnlbox.club\r\n");
            // Reconnect options: allow ffmpeg to retry dropped connections and segments
            // instead of stalling or aborting mid-stream. (Never use -reconnect_at_eof on HLS as it causes stack overflow crashes).
            psi.ArgumentList.Add("-reconnect");
            psi.ArgumentList.Add("1");
            psi.ArgumentList.Add("-reconnect_streamed");
            psi.ArgumentList.Add("1");
            psi.ArgumentList.Add("-reconnect_delay_max");
            psi.ArgumentList.Add("5");
            psi.ArgumentList.Add("-i");
            psi.ArgumentList.Add(url);
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add("copy");
            psi.ArgumentList.Add("-movflags");
            psi.ArgumentList.Add("+faststart");
            psi.ArgumentList.Add(outputFile);

            ReportFfmpegProgress("Downloading via ffmpeg...", 0, true);

            var lastErrorLines = new System.Collections.Concurrent.ConcurrentQueue<string>();
            double lastPct = 0;

            // Try to get total duration from ffmpeg stderr for progress calculation
            double totalSeconds = 0;

            try
            {
                using (var process = new Process { StartInfo = psi, EnableRaisingEvents = true })
                {
                    process.OutputDataReceived += (s, e) => { /* ffmpeg writes to stderr */ };
                    process.ErrorDataReceived += (s, e) =>
                    {
                        if (e.Data == null) return;
                        lastErrorLines.Enqueue(e.Data);
                        while (lastErrorLines.Count > 40) lastErrorLines.TryDequeue(out _);

                        // Parse Duration line to get total length
                        if (totalSeconds == 0)
                        {
                            var durMatch = Regex.Match(e.Data, @"Duration:\s*(\d+):(\d+):(\d+\.\d+)");
                            if (durMatch.Success &&
                                int.TryParse(durMatch.Groups[1].Value, out int dh) &&
                                int.TryParse(durMatch.Groups[2].Value, out int dm) &&
                                double.TryParse(durMatch.Groups[3].Value, System.Globalization.NumberStyles.Any,
                                    System.Globalization.CultureInfo.InvariantCulture, out double ds))
                            {
                                totalSeconds = dh * 3600 + dm * 60 + ds;
                            }
                        }

                        // Parse time= progress lines
                        var timeMatch = Regex.Match(e.Data, @"time=(\d+):(\d+):(\d+\.\d+)");
                        if (timeMatch.Success &&
                            int.TryParse(timeMatch.Groups[1].Value, out int th) &&
                            int.TryParse(timeMatch.Groups[2].Value, out int tm) &&
                            double.TryParse(timeMatch.Groups[3].Value, System.Globalization.NumberStyles.Any,
                                System.Globalization.CultureInfo.InvariantCulture, out double ts))
                        {
                            double currentSec = th * 3600 + tm * 60 + ts;
                            double pct = totalSeconds > 0 ? Math.Min(100.0, currentSec / totalSeconds * 100.0) : 0;
                            if (Math.Abs(pct - lastPct) >= 1.0)
                            {
                                lastPct = pct;
                                var timeSpanC = TimeSpan.FromSeconds(currentSec);
                                var timeSpanT = TimeSpan.FromSeconds(totalSeconds);
                                string progressMsg = totalSeconds > 0
                                    ? $"Downloading: {pct:F1}% ({timeSpanC:mm\\:ss} / {timeSpanT:mm\\:ss})"
                                    : $"Downloading... ({timeSpanC:mm\\:ss})";
                                var progressArgs = new DownloadProgressArgs(pct, pct == 0, progressMsg);
                                if (progressCallback != null) progressCallback.Report(progressArgs);
                                else ProgressChanged?.Invoke(this, progressArgs);
                            }
                        }
                    };

                    process.Start();
                    process.BeginOutputReadLine();
                    process.BeginErrorReadLine();

                    try
                    {
                        await process.WaitForExitAsync(cancellationToken);
                    }
                    catch (OperationCanceledException)
                    {
                        try { if (!process.HasExited) process.Kill(true); } catch { }
                        try { Directory.Delete(jobTempFolder, true); } catch { }
                        throw;
                    }

                    if (cancellationToken.IsCancellationRequested)
                    {
                        try { if (!process.HasExited) process.Kill(true); } catch { }
                        try { Directory.Delete(jobTempFolder, true); } catch { }
                        throw new OperationCanceledException();
                    }

                    if (process.ExitCode != 0)
                    {
                        string stderr = string.Join("\n", lastErrorLines);
                        Debug.WriteLine($"ffmpeg HLS stderr: {stderr}");
                        // Extract last meaningful error line
                        string? errLine = lastErrorLines
                            .LastOrDefault(l => l.Contains("Error") || l.Contains("error") || l.Contains("Invalid") || l.Contains("No such"))?.Trim();
                        throw new Exception($"ffmpeg exited with code {process.ExitCode}. {errLine ?? ""}".Trim('.', ' '));
                    }
                }

                if (!File.Exists(outputFile) || new FileInfo(outputFile).Length < 1024)
                {
                    throw new Exception("ffmpeg produced no output file for HLS stream.");
                }

                ReportFfmpegProgress("Download complete. Saving...", 100, true);
                CopyToFinalDestinationAndClean(jobTempFolder, finalDestinationFolder, url);
                return true;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                Debug.WriteLine($"DownloadAllohaHlsWithFfmpegAsync failed: {ex.Message}");
                try { Directory.Delete(jobTempFolder, true); } catch { }
                throw;
            }
        }

        private static void AppendStreamHeadersIfRequired(ProcessStartInfo psi, string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return;

            if (url.Contains("interkh.com", StringComparison.OrdinalIgnoreCase) ||
                url.Contains("nextembed", StringComparison.OrdinalIgnoreCase) ||
                url.Contains("ortified.ws", StringComparison.OrdinalIgnoreCase) ||
                url.Contains("cinemar.cc", StringComparison.OrdinalIgnoreCase) ||
                url.Contains("showvid.ws", StringComparison.OrdinalIgnoreCase))
            {
                psi.ArgumentList.Add("--user-agent");
                psi.ArgumentList.Add("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/128.0.0.0 Safari/537.36");
                psi.ArgumentList.Add("--referer");
                psi.ArgumentList.Add("https://api.nextembed.ws/");
                psi.ArgumentList.Add("--add-header");
                psi.ArgumentList.Add("Origin:https://api.nextembed.ws");
            }
            else if (url.Contains("ceramet.net", StringComparison.OrdinalIgnoreCase) ||
                     url.Contains("flintraxvk", StringComparison.OrdinalIgnoreCase) ||
                     url.Contains("gencit", StringComparison.OrdinalIgnoreCase))
            {
                psi.ArgumentList.Add("--user-agent");
                psi.ArgumentList.Add("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/128.0.0.0 Safari/537.36");
                psi.ArgumentList.Add("--referer");
                psi.ArgumentList.Add("https://gencit.info/");
                psi.ArgumentList.Add("--add-header");
                psi.ArgumentList.Add("Origin:https://gencit.info");
            }
            else if (url.Contains("vkvideo.cloud", StringComparison.OrdinalIgnoreCase) ||
                     url.Contains("allplay", StringComparison.OrdinalIgnoreCase) ||
                     url.Contains("alloha", StringComparison.OrdinalIgnoreCase) ||
                     url.Contains("cdnlbox", StringComparison.OrdinalIgnoreCase))
            {
                psi.ArgumentList.Add("--user-agent");
                psi.ArgumentList.Add("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
                psi.ArgumentList.Add("--referer");
                psi.ArgumentList.Add("https://allo.cdnlbox.club/");
                psi.ArgumentList.Add("--add-header");
                psi.ArgumentList.Add("Origin:https://allo.cdnlbox.club");
                psi.ArgumentList.Add("--hls-prefer-native");
            }
            else
            {
                psi.ArgumentList.Add("--user-agent");
                psi.ArgumentList.Add("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/128.0.0.0 Safari/537.36");
            }
        }

        private static void AppendYouTubeExtractorArgs(ProcessStartInfo psi, bool useFallbackClients = false)
        {
            psi.ArgumentList.Add("--js-runtimes");
            psi.ArgumentList.Add("node,deno,quickjs,bun");
            psi.ArgumentList.Add("--extractor-args");
            if (useFallbackClients)
            {
                psi.ArgumentList.Add("youtube:player_client=android,ios,web");
            }
            else
            {
                psi.ArgumentList.Add("youtube:player_client=default");
            }
        }

        private static bool IsTemporaryOrPartFile(string filePath)
        {
            string fileName = Path.GetFileName(filePath);
            string ext = Path.GetExtension(filePath).ToLowerInvariant();

            return ext == ".part" || ext == ".ytdl" || ext == ".aria2" || ext == ".temp" || ext == ".tmp" ||
                   fileName.EndsWith(".part", StringComparison.OrdinalIgnoreCase) ||
                   fileName.EndsWith(".ytdl", StringComparison.OrdinalIgnoreCase) ||
                   fileName.Contains(".part-Frag", StringComparison.OrdinalIgnoreCase) ||
                   fileName.Contains(".temp.", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsAudioFile(string filePath)
        {
            string ext = Path.GetExtension(filePath).ToLowerInvariant();
            return ext is ".mp3" or ".m4a" or ".aac" or ".flac" or ".wav" or ".ogg" or ".opus" or ".wma" or ".aiff";
        }

        private void CleanDirectory(string path)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    foreach (var file in Directory.GetFiles(path))
                    {
                        try { File.Delete(file); } catch { }
                    }
                }
            }
            catch { }
        }

        private void CopyToFinalDestinationAndClean(string tempDownloadFolder, string finalDestinationFolder, string sourceUrl = "", bool extractAudio = false, string? expectedAudioFormat = null)
        {
            if (!Directory.Exists(finalDestinationFolder))
            {
                Directory.CreateDirectory(finalDestinationFolder);
            }

            if (!Directory.Exists(tempDownloadFolder)) return;

            string[] files = Directory.GetFiles(tempDownloadFolder);
            foreach (var sourceFile in files)
            {
                string fileName = Path.GetFileName(sourceFile);

                // 1. NEVER copy part/incomplete/temporary files
                if (IsTemporaryOrPartFile(sourceFile))
                {
                    try { File.Delete(sourceFile); } catch { }
                    continue;
                }

                // 2. If audio-only was requested, NEVER copy intermediate video files (.mp4/.webm/.mkv)
                if (extractAudio && !IsAudioFile(sourceFile))
                {
                    try { File.Delete(sourceFile); } catch { }
                    continue;
                }

                string destFile = Path.Combine(finalDestinationFolder, fileName);
                
                ReportProgress("Copying to destination...", fileName, 100, true);
                File.Copy(sourceFile, destFile, true);
                
                try { File.Delete(sourceFile); } catch { }

                try
                {
                    FileDownloaded?.Invoke(destFile, sourceUrl);
                }
                catch { }
            }
        }

        public async Task<SpotifyMetadata?> GetSpotifyMetadataAsync(string url)
        {
            var match = Regex.Match(url, @"/track/([a-zA-Z0-9]+)", RegexOptions.IgnoreCase);
            if (!match.Success) return null;
            string trackId = match.Groups[1].Value;

            string? oEmbedTitle = null;
            string? oEmbedArtist = null;

            // Layer 1: oEmbed Endpoint
            try
            {
                string oEmbedUrl = $"https://open.spotify.com/oembed?url={Uri.EscapeDataString(url)}";
                using (var request = new HttpRequestMessage(HttpMethod.Get, oEmbedUrl))
                {
                    request.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/91.0.4472.124 Safari/537.36");
                    using (var response = await _httpClient.SendAsync(request))
                    {
                        if (response.IsSuccessStatusCode)
                        {
                            string jsonStr = await response.Content.ReadAsStringAsync();
                            var jObj = JObject.Parse(jsonStr);
                            oEmbedTitle = jObj["title"]?.ToString()?.Trim();
                            oEmbedArtist = jObj["author_name"]?.ToString()?.Trim();

                            if (!string.IsNullOrWhiteSpace(oEmbedTitle))
                            {
                                if (string.IsNullOrWhiteSpace(oEmbedArtist))
                                {
                                    if (oEmbedTitle.Contains(" - "))
                                    {
                                        var parts = oEmbedTitle.Split(new[] { " - " }, StringSplitOptions.RemoveEmptyEntries);
                                        if (parts.Length >= 2)
                                        {
                                            oEmbedArtist = parts[0].Trim();
                                            oEmbedTitle = parts[1].Trim();
                                        }
                                    }
                                    else if (oEmbedTitle.Contains(" by "))
                                    {
                                        var parts = oEmbedTitle.Split(new[] { " by " }, StringSplitOptions.RemoveEmptyEntries);
                                        if (parts.Length >= 2)
                                        {
                                            oEmbedTitle = parts[0].Trim();
                                            oEmbedArtist = parts[1].Trim();
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Layer 1 (oEmbed) failed: {ex.Message}");
            }

            // Layer 2: initialState base64 parsing (from main track page)
            try
            {
                using (var request = new HttpRequestMessage(HttpMethod.Get, url))
                {
                    request.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/91.0.4472.124 Safari/537.36");
                    request.Headers.AcceptLanguage.ParseAdd("en-US,en;q=0.9");
                    using (var response = await _httpClient.SendAsync(request))
                    {
                        if (response.IsSuccessStatusCode)
                        {
                            string html = await response.Content.ReadAsStringAsync();
                            var scriptMatch = Regex.Match(html, @"<script\s+id=""initialState""\s+type=""text/plain""[^>]*>(.*?)</script>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
                            if (scriptMatch.Success)
                            {
                                string base64 = scriptMatch.Groups[1].Value.Trim();
                                byte[] bytes = Convert.FromBase64String(base64);
                                string jsonStr = System.Text.Encoding.UTF8.GetString(bytes);
                                var jObj = JObject.Parse(jsonStr);

                                // Find trackEntity at entities.items["spotify:track:{trackId}"]
                                string entityKey = $"spotify:track:{trackId}";
                                var trackEntity = jObj["entities"]?["items"]?[entityKey];
                                if (trackEntity != null)
                                {
                                    string? title = trackEntity["name"]?.ToString()?.Trim();
                                    
                                    // Primary artist
                                    string? primaryArtist = trackEntity["firstArtist"]?["items"]?[0]?["profile"]?["name"]?.ToString()?.Trim();
                                    
                                    // Other artists
                                    var otherArtistsList = new List<string>();
                                    var otherArtistsArray = trackEntity["otherArtists"]?["items"] as JArray;
                                    if (otherArtistsArray != null)
                                    {
                                        foreach (var artistItem in otherArtistsArray)
                                        {
                                            string? name = artistItem["profile"]?["name"]?.ToString()?.Trim();
                                            if (!string.IsNullOrWhiteSpace(name))
                                            {
                                                otherArtistsList.Add(name);
                                            }
                                        }
                                    }

                                    if (!string.IsNullOrWhiteSpace(title))
                                    {
                                        string artistStr = primaryArtist ?? "Unknown Artist";
                                        if (otherArtistsList.Count > 0)
                                        {
                                            artistStr = $"{artistStr}, {string.Join(", ", otherArtistsList)}";
                                        }

                                        return new SpotifyMetadata
                                        {
                                            Title = title,
                                            Artist = artistStr,
                                            TrackId = trackId
                                        };
                                    }
                                }
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Layer 2 (initialState) failed: {ex.Message}");
            }

            // Layer 3: Embed Widget Scraper (__NEXT_DATA__)
            try
            {
                string embedUrl = $"https://open.spotify.com/embed/track/{trackId}";
                using (var request = new HttpRequestMessage(HttpMethod.Get, embedUrl))
                {
                    request.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/91.0.4472.124 Safari/537.36");
                    using (var response = await _httpClient.SendAsync(request))
                    {
                        if (response.IsSuccessStatusCode)
                        {
                            string html = await response.Content.ReadAsStringAsync();
                            var jsonMatch = Regex.Match(html, @"<script\s+id=""__NEXT_DATA__""\s+type=""application/json""[^>]*>(.*?)</script>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
                            if (jsonMatch.Success)
                            {
                                string jsonStr = jsonMatch.Groups[1].Value.Trim();
                                var jObj = JObject.Parse(jsonStr);
                                var pageProps = jObj["props"]?["pageProps"];
                                if (pageProps != null)
                                {
                                    var entity = pageProps["state"]?["data"]?["entity"] ?? pageProps["state"]?["entity"];
                                    string? title = entity?["name"]?.ToString() ?? entity?["title"]?.ToString() ?? pageProps["name"]?.ToString() ?? pageProps["title"]?.ToString();
                                    
                                    string? artist = null;
                                    var artistsArray = (entity?["artists"] ?? pageProps["artists"]) as JArray;
                                    if (artistsArray != null && artistsArray.Count > 0)
                                    {
                                        var artistNames = new List<string>();
                                        foreach (var art in artistsArray)
                                        {
                                            string? name = art?["name"]?.ToString()?.Trim();
                                            if (!string.IsNullOrWhiteSpace(name)) artistNames.Add(name);
                                        }
                                        if (artistNames.Count > 0) artist = string.Join(", ", artistNames);
                                    }
                                    
                                    artist = artist ?? entity?["subtitle"]?.ToString() ?? entity?["author_name"]?.ToString() ?? pageProps["author_name"]?.ToString();

                                    if (!string.IsNullOrWhiteSpace(title))
                                    {
                                        return new SpotifyMetadata
                                        {
                                            Title = title.Trim(),
                                            Artist = !string.IsNullOrWhiteSpace(artist) ? artist.Trim() : "Unknown Artist",
                                            TrackId = trackId
                                        };
                                    }
                                }
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Layer 3 (Embed Widget) failed: {ex.Message}");
            }

            // Layer 4: HTML title / description meta tags on main track page
            try
            {
                using (var request = new HttpRequestMessage(HttpMethod.Get, url))
                {
                    request.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/91.0.4472.124 Safari/537.36");
                    request.Headers.AcceptLanguage.ParseAdd("en-US,en;q=0.9");
                    using (var response = await _httpClient.SendAsync(request))
                    {
                        if (response.IsSuccessStatusCode)
                        {
                            string html = await response.Content.ReadAsStringAsync();
                            var titleMatch = Regex.Match(html, @"<title[^>]*>(.*?)</title>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
                            var ogTitleMatch = Regex.Match(html, @"<meta\s+property=""og:title""\s+content=""([^""]+)""", RegexOptions.IgnoreCase);
                            var ogDescMatch = Regex.Match(html, @"<meta\s+property=""og:description""\s+content=""([^""]+)""", RegexOptions.IgnoreCase);
                            
                            string? scrapedTitle = null;
                            if (ogTitleMatch.Success) scrapedTitle = System.Net.WebUtility.HtmlDecode(ogTitleMatch.Groups[1].Value.Trim());
                            else if (titleMatch.Success) scrapedTitle = System.Net.WebUtility.HtmlDecode(titleMatch.Groups[1].Value.Trim());

                            if (!string.IsNullOrWhiteSpace(scrapedTitle))
                            {
                                // Remove general Spotify postfixes if present in title
                                if (scrapedTitle.EndsWith(" | Spotify", StringComparison.OrdinalIgnoreCase))
                                {
                                    scrapedTitle = scrapedTitle.Substring(0, scrapedTitle.Length - " | Spotify".Length).Trim();
                                }

                                string artist = "Unknown Artist";
                                if (ogDescMatch.Success)
                                {
                                    string ogDesc = System.Net.WebUtility.HtmlDecode(ogDescMatch.Groups[1].Value.Trim());
                                    var songDotMatch = Regex.Match(ogDesc, @"Song\s+·\s+(.+?)\s+·\s+\d{4}", RegexOptions.IgnoreCase);
                                    var byMatch = Regex.Match(ogDesc, @"Song by\s+(.+?)(?:\s+on\s+|\s+·|\s*$)", RegexOptions.IgnoreCase);
                                    if (songDotMatch.Success) artist = songDotMatch.Groups[1].Value;
                                    else if (byMatch.Success) artist = byMatch.Groups[1].Value;
                                    else
                                    {
                                        var parts = ogDesc.Split(new[] { " · ", " - " }, StringSplitOptions.RemoveEmptyEntries);
                                        if (parts.Length > 0) artist = parts[0];
                                    }
                                }

                                // Check if title regex matches the English style "scrapedTitle - song and lyrics by artist | Spotify"
                                // or Russian style "scrapedTitle - песня и текст от artist | Spotify"
                                var songByMatch = Regex.Match(scrapedTitle, @"^(?<title>.*?) - song (?:and lyrics )?by (?<artist>.*?)$", RegexOptions.IgnoreCase);
                                if (songByMatch.Success)
                                {
                                    scrapedTitle = songByMatch.Groups["title"].Value.Trim();
                                    artist = songByMatch.Groups["artist"].Value.Trim();
                                }

                                return new SpotifyMetadata
                                {
                                    Title = scrapedTitle,
                                    Artist = artist,
                                    TrackId = trackId
                                };
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Layer 4 failed: {ex.Message}");
            }

            // Layer 5 Fallback: oEmbed
            if (!string.IsNullOrWhiteSpace(oEmbedTitle))
            {
                return new SpotifyMetadata
                {
                    Title = oEmbedTitle,
                    Artist = !string.IsNullOrWhiteSpace(oEmbedArtist) ? oEmbedArtist : "Unknown Artist",
                    TrackId = trackId
                };
            }

            return null;
        }

        public class SpotifyMetadata
        {
            public string Title { get; set; } = "";
            public string Artist { get; set; } = "";
            public string TrackId { get; set; } = "";
        }

        public class SpotifyPlaylistMetadata
        {
            public string Name { get; set; } = "";
            public string Type { get; set; } = ""; // "playlist" or "album"
            public List<SpotifyTrack> Tracks { get; set; } = new List<SpotifyTrack>();
        }

        public class SpotifyTrack
        {
            public string Title { get; set; } = "";
            public string Artist { get; set; } = "";
            public string Uri { get; set; } = "";
        }

        public bool IsSpotifyPlaylistOrAlbumLink(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return false;
            return Regex.IsMatch(url, @"open\.spotify\.com/(playlist|album)/", RegexOptions.IgnoreCase);
        }

        public async Task<string?> GetSpotifyDeveloperTokenAsync(string clientId, string clientSecret)
        {
            try
            {
                using (var request = new HttpRequestMessage(HttpMethod.Post, "https://accounts.spotify.com/api/token"))
                {
                    var keyValues = new List<KeyValuePair<string, string>>
                    {
                        new KeyValuePair<string, string>("grant_type", "client_credentials")
                    };
                    request.Content = new FormUrlEncodedContent(keyValues);
                    
                    string credentials = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($"{clientId}:{clientSecret}"));
                    request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Basic", credentials);
                    
                    using (var response = await _httpClient.SendAsync(request))
                    {
                        if (response.IsSuccessStatusCode)
                        {
                            string json = await response.Content.ReadAsStringAsync();
                            var jObj = JObject.Parse(json);
                            return jObj["access_token"]?.ToString();
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Failed to get developer token: {ex.Message}");
            }
            return null;
        }



        public async Task<SpotifyPlaylistMetadata?> GetSpotifyPlaylistMetadataFromScrapingAsync(string type, string id)
        {
            string embedUrl = $"https://open.spotify.com/embed/{type}/{id}";
            try
            {
                using (var request = new HttpRequestMessage(HttpMethod.Get, embedUrl))
                {
                    request.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/91.0.4472.124 Safari/537.36");
                    using (var response = await _httpClient.SendAsync(request))
                    {
                        if (response.IsSuccessStatusCode)
                        {
                            string html = await response.Content.ReadAsStringAsync();
                            var match = Regex.Match(html, @"<script\s+id=""__NEXT_DATA__""\s+type=""application/json""[^>]*>(.*?)</script>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
                            if (match.Success)
                            {
                                string jsonStr = match.Groups[1].Value.Trim();
                                var jObj = JObject.Parse(jsonStr);
                                var pageProps = jObj["props"]?["pageProps"];
                                var entity = pageProps?["state"]?["data"]?["entity"] ?? pageProps?["state"]?["entity"];
                                
                                string name = entity?["name"]?.ToString() ?? entity?["title"]?.ToString() ?? pageProps?["name"]?.ToString() ?? pageProps?["title"]?.ToString() ?? (type == "playlist" ? "Spotify Playlist" : "Spotify Album");
                                
                                var metadata = new SpotifyPlaylistMetadata
                                {
                                    Name = name,
                                    Type = type,
                                    Tracks = new List<SpotifyTrack>()
                                };

                                var trackList = entity?["trackList"] as JArray;
                                if (trackList != null)
                                {
                                    foreach (var item in trackList)
                                    {
                                        string? trackTitle = item["title"]?.ToString();
                                        string? trackArtist = item["subtitle"]?.ToString() ?? item["artist"]?.ToString();
                                        string? trackUri = item["uri"]?.ToString();
                                        
                                        if (!string.IsNullOrEmpty(trackTitle))
                                        {
                                            metadata.Tracks.Add(new SpotifyTrack
                                            {
                                                Title = trackTitle,
                                                Artist = string.IsNullOrEmpty(trackArtist) ? "Unknown Artist" : trackArtist,
                                                Uri = trackUri ?? ""
                                            });
                                        }
                                    }
                                }
                                
                                return metadata;
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Spotify playlist scraping failed: {ex.Message}");
            }
            return null;
        }

        public async Task<SpotifyPlaylistMetadata?> GetSpotifyPlaylistMetadataAsync(string url, string? userToken, string? clientId, string? clientSecret)
        {
            var match = Regex.Match(url, @"open\.spotify\.com/(playlist|album)/([a-zA-Z0-9]+)", RegexOptions.IgnoreCase);
            if (!match.Success) return null;

            string type = match.Groups[1].Value.ToLower();
            string id = match.Groups[2].Value;

            string? token = null;

            // 1. Try User Account Token if valid
            if (!string.IsNullOrEmpty(userToken))
            {
                token = userToken;
            }
            // 2. Try Developer Client Credentials Flow
            else if (!string.IsNullOrEmpty(clientId) && !string.IsNullOrEmpty(clientSecret))
            {
                token = await GetSpotifyDeveloperTokenAsync(clientId, clientSecret);
            }

            // 3. If token is available, use API Mode
            if (!string.IsNullOrEmpty(token))
            {
                try
                {
                    string name = type == "playlist" ? "Spotify Playlist" : "Spotify Album";
                    using (var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.spotify.com/v1/{type}s/{id}"))
                    {
                        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
                        using (var response = await _httpClient.SendAsync(request))
                        {
                            string body = await response.Content.ReadAsStringAsync();
                            Debug.WriteLine($"[Spotify {type}] GET /{type}s/{id}: HTTP {(int)response.StatusCode}, Body={body.Substring(0, Math.Min(300, body.Length))}");
                            if (response.IsSuccessStatusCode)
                            {
                                var jObj = JObject.Parse(body);
                                name = jObj["name"]?.ToString() ?? name;
                            }
                            else
                            {
                                // Token is invalid, expired, or insufficient scope — fall through to scraping
                                Debug.WriteLine($"[Spotify] Playlist metadata fetch failed: {body}. Falling back to scraping.");
                                return await GetSpotifyPlaylistMetadataFromScrapingAsync(type, id);
                            }
                        }
                    }

                    var metadata = new SpotifyPlaylistMetadata
                    {
                        Name = name,
                        Type = type,
                        Tracks = new List<SpotifyTrack>()
                    };

                    int offset = 0;
                    int limit = (type == "playlist") ? 100 : 50;
                    bool hasMore = true;

                    while (hasMore)
                    {
                        string tracksUrl = $"https://api.spotify.com/v1/{type}s/{id}/tracks?offset={offset}&limit={limit}";
                        using (var request = new HttpRequestMessage(HttpMethod.Get, tracksUrl))
                        {
                            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
                            using (var response = await _httpClient.SendAsync(request))
                            {
                                if (!response.IsSuccessStatusCode)
                                {
                                    string errBody = await response.Content.ReadAsStringAsync();
                                    Debug.WriteLine($"[Spotify tracks] HTTP {(int)response.StatusCode}: {errBody}. Falling back to scraping.");
                                    return await GetSpotifyPlaylistMetadataFromScrapingAsync(type, id);
                                }

                                var jObj = JObject.Parse(await response.Content.ReadAsStringAsync());
                                var items = jObj["items"] as JArray;
                                if (items == null || items.Count == 0)
                                {
                                    hasMore = false;
                                    break;
                                }

                                foreach (var item in items)
                                {
                                    string title = "";
                                    string artist = "";
                                    string trackUri = "";

                                    if (type == "playlist")
                                    {
                                        var trackObj = item["track"];
                                        if (trackObj != null)
                                        {
                                            title = trackObj["name"]?.ToString() ?? "";
                                            trackUri = trackObj["uri"]?.ToString() ?? "";
                                            var artistsList = new List<string>();
                                            var artistsArr = trackObj["artists"] as JArray;
                                            if (artistsArr != null)
                                            {
                                                foreach (var art in artistsArr)
                                                {
                                                    string? aName = art["name"]?.ToString();
                                                    if (!string.IsNullOrEmpty(aName)) artistsList.Add(aName);
                                                }
                                            }
                                            artist = string.Join(", ", artistsList);
                                        }
                                    }
                                    else // album
                                    {
                                        title = item["name"]?.ToString() ?? "";
                                        trackUri = item["uri"]?.ToString() ?? "";
                                        var artistsList = new List<string>();
                                        var artistsArr = item["artists"] as JArray;
                                        if (artistsArr != null)
                                        {
                                            foreach (var art in artistsArr)
                                            {
                                                string? aName = art["name"]?.ToString();
                                                if (!string.IsNullOrEmpty(aName)) artistsList.Add(aName);
                                            }
                                        }
                                        artist = string.Join(", ", artistsList);
                                    }

                                    if (!string.IsNullOrEmpty(title))
                                    {
                                        metadata.Tracks.Add(new SpotifyTrack
                                        {
                                            Title = title,
                                            Artist = string.IsNullOrEmpty(artist) ? "Unknown Artist" : artist,
                                            Uri = trackUri
                                        });
                                    }
                                }

                                offset += items.Count;
                                hasMore = jObj["next"] != null && jObj["next"].Type != JTokenType.Null;
                            }
                        }
                    }

                    return metadata;
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"Spotify API retrieval failed: {ex.Message}. Falling back to scraping.");
                }
            }

            // 4. Fallback to scraping
            return await GetSpotifyPlaylistMetadataFromScrapingAsync(type, id);
        }


        private void ParseFfmpegProgress(string line, double trimStartSeconds, double trimEndSeconds, ref double lastPercentage)
        {
            var match = Regex.Match(line, @"time=(?<time>\d{2}:\d{2}:\d{2}\.\d+)");
            if (match.Success)
            {
                if (TimeSpan.TryParse(match.Groups["time"].Value, out TimeSpan currentTime))
                {
                    double currentSeconds = currentTime.TotalSeconds;
                    double totalSeconds = trimEndSeconds - trimStartSeconds;
                    
                    if (totalSeconds > 0)
                    {
                        double percentage = (currentSeconds / totalSeconds) * 100;
                        percentage = Math.Min(100, Math.Max(0, percentage));
                        
                        var sizeMatch = Regex.Match(line, @"size=\s*(?<size>\d+[a-zA-Z]+)");
                        var speedMatch = Regex.Match(line, @"speed=\s*(?<speed>[\d\.]+x)");
                        
                        string extraInfo = "";
                        if (sizeMatch.Success) extraInfo += $" ({sizeMatch.Groups["size"].Value})";
                        if (speedMatch.Success) extraInfo += $" Speed: {speedMatch.Groups["speed"].Value}";
                        
                        if (Math.Abs(percentage - lastPercentage) >= 0.1 || percentage >= 100)
                        {
                            var timeSpanCurrent = TimeSpan.FromSeconds(currentSeconds);
                            var timeSpanTotal = TimeSpan.FromSeconds(totalSeconds);
                            string currentStr = timeSpanCurrent.ToString(@"mm\:ss");
                            string totalStr = timeSpanTotal.ToString(@"mm\:ss");
                            
                            ReportProgress($"Downloading part: {percentage:F1}% ({currentStr} / {totalStr}){extraInfo}", null, percentage, false);
                            lastPercentage = percentage;
                        }
                    }
                }
            }
        }

        private void ParseYtDlpProgress(string line, ref bool progressStarted, ref double lastPercentage, IProgress<DownloadProgressArgs>? progressCallback = null)
        {
            if (string.IsNullOrWhiteSpace(line)) return;

            void EmitProgress(string msg, string? fn, double pct, bool ind)
            {
                var args = new DownloadProgressArgs
                {
                    StatusMessage = msg,
                    Filename = fn,
                    Percentage = pct,
                    IsIndeterminate = ind
                };
                if (progressCallback != null)
                {
                    progressCallback.Report(args);
                }
                else
                {
                    ProgressChanged?.Invoke(this, args);
                }
            }

            if (line.Contains("time ranges:", StringComparison.OrdinalIgnoreCase))
            {
                EmitProgress("Downloading requested time section...", null, 0, true);
                return;
            }

            string dlLabel = "[download]";
            if (line.StartsWith(dlLabel))
            {
                string dlContent = line.Substring(dlLabel.Length).Trim();
                if (dlContent.StartsWith("Destination:"))
                {
                    EmitProgress("Downloading...", null, 0, true);
                }
                else if (dlContent.Contains("has already been downloaded"))
                {
                    EmitProgress("File already downloaded.", null, 100, false);
                }
                else if (dlContent.Contains("Got error:") || dlContent.Contains("Retrying"))
                {
                    EmitProgress("Retrying stream connection...", null, lastPercentage, true);
                }
                else
                {
                    var match = Regex.Match(dlContent, @"(?<percent>[\d\.]+)%\s+of(?:\s+~)?\s*(?<size>[\d\.]+[\w]+)(?:\s+at\s+(?<speed>[\d\.]+[\w]+/s))?(?:\s+ETA\s+(?<eta>[\d:]+))?");
                    if (match.Success)
                    {
                        if (double.TryParse(match.Groups["percent"].Value, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out double percent))
                        {
                            if (percent != lastPercentage)
                            {
                                string sizeStr = match.Groups["size"].Value;
                                string speedStr = match.Groups["speed"].Success ? match.Groups["speed"].Value : "N/A";
                                string etaStr = match.Groups["eta"].Success ? match.Groups["eta"].Value : "N/A";
                                EmitProgress($"Downloading: {percent:F1}% of {sizeStr} ({speedStr}) ETA: {etaStr}", null, percent, false);
                                lastPercentage = percent;
                            }
                        }
                    }
                }
            }
            else if (line.StartsWith("[ExtractAudio]"))
            {
                EmitProgress("Extracting audio...", null, 100, true);
            }
            else if (line.StartsWith("[Merger]"))
            {
                EmitProgress("Merging streams...", null, 100, true);
            }
        }
    }
}
