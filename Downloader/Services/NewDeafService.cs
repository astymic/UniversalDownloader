using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using UniversalDownloader.Models;

namespace UniversalDownloader.Services
{
    public class NewDeafService
    {
        private static readonly HttpClient _httpClient = new HttpClient(new HttpClientHandler
        {
            AutomaticDecompression = System.Net.DecompressionMethods.All
        })
        {
            Timeout = TimeSpan.FromSeconds(20)
        };

        private readonly AllohaResolverService _allohaResolver = new();

        private const string UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/128.0.0.0 Safari/537.36";

        public static bool IsNewDeafUrl(string? url)
        {
            if (string.IsNullOrWhiteSpace(url)) return false;
            return Regex.IsMatch(url, @"https?://(?:[a-z0-9_-]+\.)?(?:newdeaf|deaf-mirror)\.[a-z]{2,8}/", RegexOptions.IgnoreCase);
        }

        public static string NormalizeUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return url;
            try
            {
                if (Regex.IsMatch(url, @"https?://(?:[a-z0-9_-]+\.)?newdeaf\.co", RegexOptions.IgnoreCase))
                {
                    string todaySubdomain = DateTime.UtcNow.ToString("ddMMM", System.Globalization.CultureInfo.InvariantCulture).ToLowerInvariant();
                    return Regex.Replace(url, @"https?://(?:[a-z0-9_-]+\.)?newdeaf\.co", $"https://{todaySubdomain}.newdeaf.co", RegexOptions.IgnoreCase);
                }
            }
            catch { }
            return url;
        }

        private static async Task<string?> FetchPageHtmlAsync(string url, string? referer = null, CancellationToken cancellationToken = default)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                AddDesktopHeaders(req);
                if (!string.IsNullOrWhiteSpace(referer))
                {
                    req.Headers.TryAddWithoutValidation("Referer", referer);
                }

                using var resp = await _httpClient.SendAsync(req, cancellationToken);
                if (resp.IsSuccessStatusCode)
                {
                    string html = await resp.Content.ReadAsStringAsync(cancellationToken);
                    if (!string.IsNullOrWhiteSpace(html) && !html.Contains("<title>Just a moment...</title>", StringComparison.OrdinalIgnoreCase))
                    {
                        return html;
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[NewDeafService] HttpClient failed for {url}: {ex.Message}");
            }

            // Fallback to curl (bypasses Cloudflare TLS fingerprint challenge natively on Windows and Linux)
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "curl",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    StandardOutputEncoding = Encoding.UTF8
                };

                psi.ArgumentList.Add("-s");
                psi.ArgumentList.Add("-L");
                psi.ArgumentList.Add("-A");
                psi.ArgumentList.Add(UserAgent);
                psi.ArgumentList.Add("-H");
                psi.ArgumentList.Add("Accept: text/html,application/xhtml+xml,application/xml;q=0.9,image/avif,image/webp,*/*;q=0.8");
                psi.ArgumentList.Add("-H");
                psi.ArgumentList.Add("Accept-Language: ru-RU,ru;q=0.9,uk-UA,uk;q=0.8,en-US;q=0.7,en;q=0.6");

                if (!string.IsNullOrWhiteSpace(referer))
                {
                    psi.ArgumentList.Add("-e");
                    psi.ArgumentList.Add(referer);
                }

                psi.ArgumentList.Add(url);

                using var proc = Process.Start(psi);
                if (proc != null)
                {
                    string output = await proc.StandardOutput.ReadToEndAsync();
                    await proc.WaitForExitAsync(cancellationToken);
                    if (!string.IsNullOrWhiteSpace(output))
                    {
                        return output;
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[NewDeafService] curl fallback failed: {ex.Message}");
            }

            return null;
        }

        private static void AddDesktopHeaders(HttpRequestMessage req)
        {
            req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            req.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,image/avif,image/webp,*/*;q=0.8");
            req.Headers.TryAddWithoutValidation("Accept-Language", "ru-RU,ru;q=0.9,uk-UA,uk;q=0.8,en-US;q=0.7,en;q=0.6");
            req.Headers.TryAddWithoutValidation("Sec-Fetch-Dest", "document");
            req.Headers.TryAddWithoutValidation("Sec-Fetch-Mode", "navigate");
            req.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "none");
            req.Headers.TryAddWithoutValidation("Sec-Fetch-User", "?1");
            req.Headers.TryAddWithoutValidation("Upgrade-Insecure-Requests", "1");
        }

        public async Task<AnimeSeriesInfo?> FetchSeriesAsync(string url, CancellationToken cancellationToken = default)
        {
            url = NormalizeUrl(url);
            string? html = await FetchPageHtmlAsync(url, null, cancellationToken);
            if (string.IsNullOrWhiteSpace(html))
            {
                throw new Exception("Не удалось загрузить страницу NewDeaf. Проверьте интернет-соединение или адрес.");
            }

            var series = new AnimeSeriesInfo
            {
                AnimeId = Guid.NewGuid().ToString("N"),
                SourceService = "NewDeaf",
                Slug = url
            };

            // 1. Parse Metadata (JSON-LD schema first, then HTML elements)
            ExtractMetadata(html, url, series);

            // 2. Discover Player Iframes
            var iframeMatches = Regex.Matches(html, @"<iframe\b[^>]*\b(?:data-src|src)=[""']([^""']+)[""']", RegexOptions.IgnoreCase);
            var playerUrls = new List<string>();
            foreach (Match m in iframeMatches)
            {
                string pUrl = m.Groups[1].Value.Trim().Replace("&amp;", "&");
                if (pUrl.StartsWith("//")) pUrl = "https:" + pUrl;
                if (!playerUrls.Contains(pUrl, StringComparer.OrdinalIgnoreCase) &&
                    (pUrl.Contains("nextembed", StringComparison.OrdinalIgnoreCase) ||
                     pUrl.Contains("alloha", StringComparison.OrdinalIgnoreCase) ||
                     pUrl.Contains("cdnlbox", StringComparison.OrdinalIgnoreCase) ||
                     pUrl.Contains("gencit", StringComparison.OrdinalIgnoreCase) ||
                     pUrl.Contains("ashdi", StringComparison.OrdinalIgnoreCase) ||
                     pUrl.Contains("bil", StringComparison.OrdinalIgnoreCase)))
                {
                    playerUrls.Add(pUrl);
                }
            }

            var dubMap = new ConcurrentDictionary<string, List<AnimeEpisodeInfo>>(StringComparer.OrdinalIgnoreCase);

            // 3. Process Players in Parallel
            var playerTasks = playerUrls.Select(async pUrl =>
            {
                try
                {
                    Uri? uri = null;
                    try { uri = new Uri(pUrl); } catch { }
                    string host = uri?.Host?.ToLowerInvariant() ?? "";
                    string path = uri?.AbsolutePath?.ToLowerInvariant() ?? "";

                    if (host.Contains("gencit") || host.Contains("ashdi") || path.Contains("/bil/"))
                    {
                        await ProcessGencitPlayerAsync(pUrl, url, dubMap, cancellationToken);
                    }
                    else if (host.Contains("alloha") || host.Contains("cdnlbox"))
                    {
                        await ProcessAllohaPlayerAsync(pUrl, url, dubMap, cancellationToken);
                    }
                    else if (host.Contains("nextembed"))
                    {
                        await ProcessNextEmbedPlayerAsync(pUrl, url, dubMap, cancellationToken);
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[NewDeafService] Error processing player {pUrl}: {ex.Message}");
                }
            });

            await Task.WhenAll(playerTasks);

            // 4. Merge Episodes into Dubs
            foreach (var kvp in dubMap.OrderByDescending(x => x.Value.Count).ThenBy(x => x.Key))
            {
                string dubName = kvp.Key;
                var episodes = kvp.Value;

                var distinctEpisodes = episodes
                    .GroupBy(e => (e.SeasonNumber, e.EpisodeNumber))
                    .Select(g =>
                    {
                        var best = g.First();
                        // Merge all player options and deduplicate
                        var allPlayers = g.SelectMany(x => x.Players)
                                          .DistinctBy(p => (p.PlayerName, p.IframeUrl, p.StreamUrl, p.FormatCode))
                                          .ToList();
                        best.Players = allPlayers;
                        best.Subtitles = g.SelectMany(x => x.Subtitles)
                                          .DistinctBy(s => s.Url)
                                          .ToList();

                        // Player fallback priority: NextEmbed (direct unencrypted HLS) -> Alloha (1080p ClearScript) -> Gencit (720p)
                        var chosenPlayer = allPlayers.FirstOrDefault(p => p.PlayerName.Contains("NextEmbed", StringComparison.OrdinalIgnoreCase))
                                        ?? allPlayers.FirstOrDefault(p => p.PlayerName.Contains("Alloha", StringComparison.OrdinalIgnoreCase))
                                        ?? allPlayers.FirstOrDefault(p => p.PlayerName.Contains("Gencit", StringComparison.OrdinalIgnoreCase))
                                        ?? allPlayers.FirstOrDefault();

                        if (chosenPlayer != null)
                        {
                            best.SelectedPlayer = chosenPlayer;
                            best.BestPlayerName = chosenPlayer.PlayerName;
                            best.BestQualityText = chosenPlayer.Quality;
                        }

                        return best;
                    })
                    .OrderBy(e => e.SeasonNumber)
                    .ThenBy(e => e.EpisodeNumber)
                    .ToList();

                var dubInfo = new AnimeDubInfo
                {
                    DubId = Guid.NewGuid().ToString("N"),
                    Name = dubName,
                    AvailableEpisodesCount = distinctEpisodes.Count,
                    TotalEpisodesCount = distinctEpisodes.Count
                };

                foreach (var ep in distinctEpisodes)
                {
                    dubInfo.Episodes.Add(ep);
                }

                series.Dubs.Add(dubInfo);
            }

            series.TotalEpisodesCount = series.Dubs.Count > 0 ? series.Dubs.Max(d => d.Episodes.Count) : 0;
            series.IsMovie = series.TotalEpisodesCount <= 1 && series.Dubs.All(d => d.Episodes.Count <= 1);

            return series;
        }

        private static void ExtractMetadata(string html, string url, AnimeSeriesInfo series)
        {
            try
            {
                var jsonLdMatch = Regex.Match(html, @"<script\s+type=[""']application/ld\+json[""']\s*>(.*?)</script>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
                if (jsonLdMatch.Success)
                {
                    using var doc = JsonDocument.Parse(jsonLdMatch.Groups[1].Value);
                    var root = doc.RootElement;

                    if (root.TryGetProperty("name", out var nameProp))
                    {
                        series.Title = nameProp.GetString() ?? "";
                    }
                    if (root.TryGetProperty("alternativeHeadline", out var altProp))
                    {
                        series.OriginalTitle = altProp.GetString() ?? "";
                    }
                    else if (root.TryGetProperty("alternateName", out var altProp2))
                    {
                        series.OriginalTitle = altProp2.GetString() ?? "";
                    }
                    if (root.TryGetProperty("image", out var imgProp))
                    {
                        series.PosterUrl = imgProp.GetString() ?? "";
                    }
                    if (root.TryGetProperty("description", out var descProp))
                    {
                        series.Description = descProp.GetString() ?? "";
                    }
                    if (root.TryGetProperty("datePublished", out var dateProp))
                    {
                        series.Year = dateProp.GetString() ?? "";
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[NewDeafService] JSON-LD metadata parsing error: {ex.Message}");
            }

            if (string.IsNullOrWhiteSpace(series.Title))
            {
                var titleMatch = Regex.Match(html, @"<h1\b[^>]*>(.*?)</h1>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
                if (titleMatch.Success)
                {
                    series.Title = Regex.Replace(titleMatch.Groups[1].Value, @"<[^>]+>", "").Trim();
                }
            }

            if (string.IsNullOrWhiteSpace(series.OriginalTitle))
            {
                var origMatch = Regex.Match(html, @"<div class=[""'][^""']*pmovie__original-title[^""']*[""'][^>]*>(.*?)</div>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
                if (origMatch.Success)
                {
                    series.OriginalTitle = Regex.Replace(origMatch.Groups[1].Value, @"<[^>]+>", "").Trim();
                }
            }

            if (string.IsNullOrWhiteSpace(series.PosterUrl))
            {
                var posterMatch = Regex.Match(html, @"<div class=[""'][^""']*pmovie__poster[^""']*[""'][^>]*>.*?<img\b[^>]*\b(?:data-src|src)=[""']([^""']+)[""']", RegexOptions.Singleline | RegexOptions.IgnoreCase);
                if (posterMatch.Success)
                {
                    string p = posterMatch.Groups[1].Value.Trim();
                    if (p.StartsWith("//")) p = "https:" + p;
                    else if (p.StartsWith("/")) p = new Uri(new Uri(url), p).ToString();
                    series.PosterUrl = p;
                }
            }

            if (string.IsNullOrWhiteSpace(series.Year))
            {
                var yearMatch = Regex.Match(html, @"(?:Год|Дата выхода|datePublished)[^<0-9]*\b(19\d\d|20\d\d)\b", RegexOptions.IgnoreCase);
                if (yearMatch.Success)
                {
                    series.Year = yearMatch.Groups[1].Value;
                }
            }
        }

        private async Task ProcessNextEmbedPlayerAsync(string playerUrl, string pageReferer, ConcurrentDictionary<string, List<AnimeEpisodeInfo>> dubMap, CancellationToken cancellationToken)
        {
            string? html = await FetchPageHtmlAsync(playerUrl, pageReferer, cancellationToken);
            if (string.IsNullOrWhiteSpace(html)) return;

            string? seasonsJson = ExtractBalancedJson(html, "seasons:") 
                               ?? ExtractBalancedJson(html, "\"seasons\":") 
                               ?? ExtractBalancedJson(html, "seasons");
            if (string.IsNullOrWhiteSpace(seasonsJson))
            {
                // Fallback for single movie: look for hls or file in makePlayer
                var hlsMatch = Regex.Match(html, @"[""']hls[""']\s*:\s*[""']([^""']+)[""']", RegexOptions.IgnoreCase);
                if (hlsMatch.Success)
                {
                    string hlsUrl = hlsMatch.Groups[1].Value.Replace("\\/", "/");
                    var player = new AnimePlayerInfo
                    {
                        PlayerName = "NextEmbed",
                        Quality = "1080p",
                        SeasonNumber = 1,
                        EpisodeNumber = 1,
                        StreamUrl = hlsUrl,
                        IframeUrl = playerUrl
                    };

                    var ep = new AnimeEpisodeInfo
                    {
                        SeasonNumber = 1,
                        SeasonTitle = "Фильм",
                        EpisodeNumber = 1,
                        Title = "Фильм",
                        BestQualityText = "1080p",
                        BestPlayerName = "NextEmbed",
                        SelectedPlayer = player,
                        Players = new List<AnimePlayerInfo> { player }
                    };

                    dubMap.GetOrAdd("NextEmbed (Оригинал/Субтитры)", _ => new List<AnimeEpisodeInfo>()).Add(ep);
                }
                return;
            }

            try
            {
                using var doc = JsonDocument.Parse(seasonsJson);
                var root = doc.RootElement;

                if (root.ValueKind == JsonValueKind.Array)
                {
                    foreach (var seasonEl in root.EnumerateArray())
                    {
                        int seasonNum = seasonEl.TryGetProperty("season", out var sProp) && sProp.TryGetInt32(out int sVal) ? sVal : 1;
                        if (!seasonEl.TryGetProperty("episodes", out var epsEl) || epsEl.ValueKind != JsonValueKind.Array) continue;

                        foreach (var epEl in epsEl.EnumerateArray())
                        {
                            int epNum = 1;
                            if (epEl.TryGetProperty("episode", out var epProp))
                            {
                                if (epProp.ValueKind == JsonValueKind.Number) epNum = epProp.GetInt32();
                                else if (epProp.ValueKind == JsonValueKind.String && int.TryParse(epProp.GetString(), out int parsed)) epNum = parsed;
                            }

                            string hlsUrl = "";
                            if (epEl.TryGetProperty("hls", out var hlsProp))
                            {
                                hlsUrl = hlsProp.GetString() ?? "";
                            }
                            else if (epEl.TryGetProperty("dash", out var dashProp))
                            {
                                hlsUrl = dashProp.GetString() ?? "";
                            }

                            string title = epEl.TryGetProperty("title", out var titleProp) ? titleProp.GetString() ?? $"Серия {epNum}" : $"Серия {epNum}";

                            // Extract subtitles
                            var subtitles = new List<SubtitleTrackInfo>();
                            if (epEl.TryGetProperty("cc", out var ccEl) && ccEl.ValueKind == JsonValueKind.Array)
                            {
                                foreach (var ccItem in ccEl.EnumerateArray())
                                {
                                    string subUrl = ccItem.TryGetProperty("url", out var u) ? u.GetString() ?? "" : "";
                                    string subName = ccItem.TryGetProperty("name", out var n) ? n.GetString() ?? "Субтитры" : "Субтитры";
                                    if (!string.IsNullOrWhiteSpace(subUrl))
                                    {
                                        subtitles.Add(new SubtitleTrackInfo { Url = subUrl, Language = subName });
                                    }
                                }
                            }

                            // Extract audio voices and their track order indices
                            var audioVoices = new List<string>();
                            var voiceOrderMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

                            if (epEl.TryGetProperty("audio", out var audioEl) && audioEl.TryGetProperty("names", out var namesEl) && namesEl.ValueKind == JsonValueKind.Array)
                            {
                                int idx = 0;
                                foreach (var n in namesEl.EnumerateArray())
                                {
                                    string aName = n.GetString()?.Trim() ?? "";
                                    if (!string.IsNullOrWhiteSpace(aName))
                                    {
                                        if (!audioVoices.Contains(aName, StringComparer.OrdinalIgnoreCase))
                                        {
                                            audioVoices.Add(aName);
                                        }
                                        voiceOrderMap[aName] = idx;
                                    }
                                    idx++;
                                }

                                if (audioEl.TryGetProperty("order", out var orderEl) && orderEl.ValueKind == JsonValueKind.Array)
                                {
                                    int oIdx = 0;
                                    foreach (var ord in orderEl.EnumerateArray())
                                    {
                                        if (ord.TryGetInt32(out int actualOrder) && oIdx < audioVoices.Count)
                                        {
                                            voiceOrderMap[audioVoices[oIdx]] = actualOrder;
                                        }
                                        oIdx++;
                                    }
                                }
                            }

                            if (audioVoices.Count == 0 || subtitles.Count > 0)
                            {
                                if (!audioVoices.Contains("Субтитры", StringComparer.OrdinalIgnoreCase))
                                {
                                    audioVoices.Add("Субтитры");
                                }

                                // Map "Субтитры" to the original Japanese voice track
                                var japVoice = audioVoices.FirstOrDefault(v =>
                                    v.Contains("Japan", StringComparison.OrdinalIgnoreCase) ||
                                    v.Contains("Япон", StringComparison.OrdinalIgnoreCase) ||
                                    v.Contains("Original", StringComparison.OrdinalIgnoreCase) ||
                                    v.Contains("Оригинал", StringComparison.OrdinalIgnoreCase));

                                if (japVoice != null && voiceOrderMap.TryGetValue(japVoice, out int jIdx))
                                {
                                    voiceOrderMap["Субтитры"] = jIdx;
                                }
                                else if (audioVoices.Count > 1)
                                {
                                    var candidate = audioVoices.Where(v => !v.Equals("Субтитры", StringComparison.OrdinalIgnoreCase)).LastOrDefault();
                                    if (candidate != null && voiceOrderMap.TryGetValue(candidate, out int cIdx))
                                    {
                                        voiceOrderMap["Субтитры"] = cIdx;
                                    }
                                }
                            }

                            foreach (var voiceName in audioVoices)
                            {
                                int trackIdx = voiceOrderMap.TryGetValue(voiceName, out int ti) ? ti : -1;
                                string formatCode;

                                if (voiceName.Contains("Japan", StringComparison.OrdinalIgnoreCase) || 
                                    voiceName.Contains("Япон", StringComparison.OrdinalIgnoreCase) ||
                                    voiceName.Contains("Субтитры", StringComparison.OrdinalIgnoreCase) ||
                                    voiceName.Contains("Original", StringComparison.OrdinalIgnoreCase) ||
                                    voiceName.Contains("Оригинал", StringComparison.OrdinalIgnoreCase))
                                {
                                    formatCode = trackIdx >= 0 
                                        ? $"bestvideo+bestaudio[format_id$={trackIdx}]/bestvideo+bestaudio[language^=ja]/bestvideo+bestaudio[format_id*=jpn]/bestvideo+bestaudio/best"
                                        : "bestvideo+bestaudio[language^=ja]/bestvideo+bestaudio[format_id*=jpn]/bestvideo+bestaudio/best";
                                }
                                else if (trackIdx >= 0)
                                {
                                    formatCode = $"bestvideo+bestaudio[format_id$={trackIdx}]/bestvideo+bestaudio[format_id*=rus{trackIdx}]/bestvideo+bestaudio/best";
                                }
                                else
                                {
                                    formatCode = "bestvideo+bestaudio/best";
                                }

                                var player = new AnimePlayerInfo
                                {
                                    PlayerName = "NextEmbed",
                                    Quality = "1080p",
                                    SeasonNumber = seasonNum,
                                    EpisodeNumber = epNum,
                                    StreamUrl = hlsUrl,
                                    IframeUrl = playerUrl,
                                    AudioTrackName = voiceName,
                                    FormatCode = formatCode,
                                    Subtitles = new List<SubtitleTrackInfo>(subtitles)
                                };

                                var episode = new AnimeEpisodeInfo
                                {
                                    SeasonNumber = seasonNum,
                                    SeasonTitle = $"Сезон {seasonNum}",
                                    EpisodeNumber = epNum,
                                    Title = title,
                                    BestQualityText = "1080p",
                                    BestPlayerName = "NextEmbed",
                                    SelectedPlayer = player,
                                    Players = new List<AnimePlayerInfo> { player },
                                    Subtitles = new List<SubtitleTrackInfo>(subtitles)
                                };

                                dubMap.GetOrAdd(voiceName, _ => new List<AnimeEpisodeInfo>()).Add(episode);
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[NewDeafService] Error parsing NextEmbed seasons JSON: {ex.Message}");
            }
        }

        private async Task ProcessAllohaPlayerAsync(string playerUrl, string pageReferer, ConcurrentDictionary<string, List<AnimeEpisodeInfo>> dubMap, CancellationToken cancellationToken)
        {
            string? html = await FetchPageHtmlAsync(playerUrl, pageReferer, cancellationToken);
            if (string.IsNullOrWhiteSpace(html)) return;

            string? fileListJson = ExtractBalancedJson(html, "fileList");
            if (string.IsNullOrWhiteSpace(fileListJson)) return;

            try
            {
                using var doc = JsonDocument.Parse(fileListJson);
                var root = doc.RootElement;

                var uri = new Uri(playerUrl);
                string tokenMovie = Regex.Match(playerUrl, @"token_movie=([^&]+)").Groups[1].Value;
                string token = Regex.Match(playerUrl, @"[?&]token=([^&]+)").Groups[1].Value;

                if (root.TryGetProperty("all", out var allEl) && allEl.ValueKind == JsonValueKind.Object)
                {
                    bool isMovie = (root.TryGetProperty("type", out var typeProp) && typeProp.GetString() == "movie") ||
                                   allEl.TryGetProperty("theatrical", out _) ||
                                   allEl.TryGetProperty("directors", out _);

                    if (isMovie)
                    {
                        foreach (var categoryProp in allEl.EnumerateObject()) // "theatrical", "directors", etc.
                        {
                            if (categoryProp.Value.ValueKind != JsonValueKind.Object) continue;
                            bool isDirectors = categoryProp.Name.Equals("directors", StringComparison.OrdinalIgnoreCase);

                            foreach (var transGroup in categoryProp.Value.EnumerateObject()) // "t34", "t87", etc.
                            {
                                if (transGroup.Value.ValueKind != JsonValueKind.Object) continue;
                                string transId = transGroup.Name.TrimStart('t');

                                foreach (var qProp in transGroup.Value.EnumerateObject()) // "WEB-DL", "BDRip", etc.
                                {
                                    var qObj = qProp.Value;
                                    if (qObj.ValueKind != JsonValueKind.Object) continue;

                                    string transName = "Субтитры";
                                    if (qObj.TryGetProperty("translation", out var tProp))
                                    {
                                        string? s = tProp.GetString()?.Trim();
                                        if (!string.IsNullOrWhiteSpace(s)) transName = s;
                                    }

                                    int uhd = 0;
                                    if (qObj.TryGetProperty("uhd", out var uhdProp) && uhdProp.TryGetInt32(out int uVal))
                                    {
                                        uhd = uVal;
                                    }

                                    string quality = qProp.Name;
                                    if (qObj.TryGetProperty("quality", out var qNameProp) && !string.IsNullOrWhiteSpace(qNameProp.GetString()))
                                    {
                                        quality = qNameProp.GetString()!;
                                    }

                                    string displayName = uhd == 1 && !transName.Contains("4K", StringComparison.OrdinalIgnoreCase)
                                        ? $"{transName} 4K"
                                        : transName;

                                    if (isDirectors && !displayName.Contains("Режиссер", StringComparison.OrdinalIgnoreCase))
                                    {
                                        displayName += " (Режиссерская версия)";
                                    }

                                    string epAllohaUrl = $"{uri.Scheme}://{uri.Authority}/?token_movie={tokenMovie}&token={token}&translation={transId}&only_translation={transId}&directors_cut={(isDirectors ? 1 : 0)}";

                                    var player = new AnimePlayerInfo
                                    {
                                        PlayerName = "Alloha",
                                        Quality = uhd == 1 ? "4K" : (quality.Contains("BDRip") || quality.Contains("WEB-DL") ? "1080p" : quality),
                                        SeasonNumber = 1,
                                        EpisodeNumber = 1,
                                        IframeUrl = epAllohaUrl,
                                        AudioTrackName = displayName
                                    };

                                    var episode = new AnimeEpisodeInfo
                                    {
                                        SeasonNumber = 1,
                                        SeasonTitle = "Фильм",
                                        EpisodeNumber = 1,
                                        Title = "Фильм",
                                        BestQualityText = player.Quality,
                                        BestPlayerName = "Alloha",
                                        SelectedPlayer = player,
                                        Players = new List<AnimePlayerInfo> { player }
                                    };

                                    dubMap.GetOrAdd(displayName, _ => new List<AnimeEpisodeInfo>()).Add(episode);
                                }
                            }
                        }

                        if (dubMap.IsEmpty && root.TryGetProperty("active", out var activeEl) && activeEl.ValueKind == JsonValueKind.Object)
                        {
                            string transName = activeEl.TryGetProperty("translation", out var atProp) ? atProp.GetString() ?? "Оригинал" : "Оригинал";
                            string transId = activeEl.TryGetProperty("id_translation", out var tidProp) ? tidProp.ToString() : "";
                            int uhd = activeEl.TryGetProperty("uhd", out var auhd) && auhd.TryGetInt32(out int au) ? au : 0;
                            string displayName = uhd == 1 ? $"{transName} 4K" : transName;

                            string epAllohaUrl = $"{uri.Scheme}://{uri.Authority}/?token_movie={tokenMovie}&token={token}&translation={transId}&only_translation={transId}";
                            var player = new AnimePlayerInfo
                            {
                                PlayerName = "Alloha",
                                Quality = uhd == 1 ? "4K" : "1080p",
                                SeasonNumber = 1,
                                EpisodeNumber = 1,
                                IframeUrl = epAllohaUrl,
                                AudioTrackName = displayName
                            };

                            var episode = new AnimeEpisodeInfo
                            {
                                SeasonNumber = 1,
                                SeasonTitle = "Фильм",
                                EpisodeNumber = 1,
                                Title = "Фильм",
                                BestQualityText = player.Quality,
                                BestPlayerName = "Alloha",
                                SelectedPlayer = player,
                                Players = new List<AnimePlayerInfo> { player }
                            };

                            dubMap.GetOrAdd(displayName, _ => new List<AnimeEpisodeInfo>()).Add(episode);
                        }
                    }
                    else
                    {
                        foreach (var seasonProp in allEl.EnumerateObject())
                        {
                            if (!int.TryParse(seasonProp.Name, out int seasonNum)) continue;
                            if (seasonProp.Value.ValueKind != JsonValueKind.Object) continue;

                            foreach (var epProp in seasonProp.Value.EnumerateObject())
                            {
                                if (!int.TryParse(epProp.Name, out int epNum)) continue;
                                if (epProp.Value.ValueKind != JsonValueKind.Object) continue;

                                foreach (var transProp in epProp.Value.EnumerateObject())
                                {
                                    string transName = "Субтитры";
                                    string transId = transProp.Name.TrimStart('t');
                                    if (transProp.Value.TryGetProperty("translation", out var tNameProp))
                                    {
                                        string val = tNameProp.GetString()?.Trim() ?? "";
                                        if (!string.IsNullOrWhiteSpace(val)) transName = val;
                                    }

                                    string epAllohaUrl = $"{uri.Scheme}://{uri.Authority}/?token_movie={tokenMovie}&token={token}&season={seasonNum}&episode={epNum}&translation={transId}&only_translation={transId}&directors_cut=1";

                                    var player = new AnimePlayerInfo
                                    {
                                        PlayerName = "Alloha",
                                        Quality = "1080p",
                                        SeasonNumber = seasonNum,
                                        EpisodeNumber = epNum,
                                        IframeUrl = epAllohaUrl,
                                        AudioTrackName = transName
                                    };

                                    var episode = new AnimeEpisodeInfo
                                    {
                                        SeasonNumber = seasonNum,
                                        SeasonTitle = $"Сезон {seasonNum}",
                                        EpisodeNumber = epNum,
                                        Title = $"Серия {epNum}",
                                        BestQualityText = "1080p",
                                        BestPlayerName = "Alloha",
                                        SelectedPlayer = player,
                                        Players = new List<AnimePlayerInfo> { player }
                                    };

                                    dubMap.GetOrAdd(transName, _ => new List<AnimeEpisodeInfo>()).Add(episode);
                                }
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[NewDeafService] Error parsing Alloha fileList: {ex.Message}");
            }
        }

        private async Task ProcessGencitPlayerAsync(string playerUrl, string pageReferer, ConcurrentDictionary<string, List<AnimeEpisodeInfo>> dubMap, CancellationToken cancellationToken)
        {
            string? html = await FetchPageHtmlAsync(playerUrl, pageReferer, cancellationToken);
            if (string.IsNullOrWhiteSpace(html)) return;

            string? playerDataJson = ExtractBalancedJson(html, "playerData");
            if (string.IsNullOrWhiteSpace(playerDataJson)) return;

            try
            {
                using var doc = JsonDocument.Parse(playerDataJson);
                var root = doc.RootElement;

                // 1. Voices map
                var voicesMap = new Dictionary<int, string>();
                if (root.TryGetProperty("voices", out var vEl) && vEl.ValueKind == JsonValueKind.Object)
                {
                    foreach (var vProp in vEl.EnumerateObject())
                    {
                        if (int.TryParse(vProp.Name, out int vId))
                        {
                            voicesMap[vId] = vProp.Value.GetString() ?? $"Озвучка {vId}";
                        }
                    }
                }

                string bilId = Regex.Match(playerUrl, @"/bil/(\d+)").Groups[1].Value;
                if (string.IsNullOrWhiteSpace(bilId) && root.TryGetProperty("playlist", out var pl1) && pl1.TryGetProperty("current", out var cur1) && cur1.TryGetProperty("id", out var curIdProp))
                {
                    bilId = curIdProp.ToString();
                }

                // 2. Playlist serial list (seasons & episodes)
                bool hasSerial = root.TryGetProperty("playlist", out var plEl) &&
                                 plEl.TryGetProperty("serial", out var serialEl) &&
                                 serialEl.TryGetProperty("list", out var listEl) &&
                                 listEl.ValueKind == JsonValueKind.Array &&
                                 listEl.GetArrayLength() > 0;

                if (hasSerial && plEl.TryGetProperty("serial", out var sEl) && sEl.TryGetProperty("list", out var lEl))
                {
                    int seasonIdx = 1;
                    foreach (var seasonArr in lEl.EnumerateArray())
                    {
                        int currentSeasonNum = seasonIdx++;
                        if (seasonArr.ValueKind != JsonValueKind.Array) continue;

                        foreach (var epItem in seasonArr.EnumerateArray())
                        {
                            int epNum = epItem.TryGetProperty("num", out var n) ? n.GetInt32() : 1;
                            if (epItem.TryGetProperty("voices", out var vArr) && vArr.ValueKind == JsonValueKind.Array)
                            {
                                foreach (var vItem in vArr.EnumerateArray())
                                {
                                    int voiceId = vItem.TryGetProperty("voice_id", out var vidProp) ? vidProp.GetInt32() : 2;
                                    string voiceName = voicesMap.TryGetValue(voiceId, out var vn) ? vn : "Субтитры";

                                    string epGencitUrl = !string.IsNullOrWhiteSpace(bilId)
                                        ? $"https://gencit.info/bil/{bilId}?season={currentSeasonNum}&episode={epNum}&voice={voiceId}"
                                        : playerUrl;

                                    var player = new AnimePlayerInfo
                                    {
                                        PlayerName = "Gencit",
                                        Quality = "720p",
                                        SeasonNumber = currentSeasonNum,
                                        EpisodeNumber = epNum,
                                        IframeUrl = epGencitUrl,
                                        AudioTrackName = voiceName
                                    };

                                    var episode = new AnimeEpisodeInfo
                                    {
                                        SeasonNumber = currentSeasonNum,
                                        SeasonTitle = $"Сезон {currentSeasonNum}",
                                        EpisodeNumber = epNum,
                                        Title = $"Серия {epNum}",
                                        BestQualityText = "720p",
                                        BestPlayerName = "Gencit",
                                        SelectedPlayer = player,
                                        Players = new List<AnimePlayerInfo> { player }
                                    };

                                    dubMap.GetOrAdd(voiceName, _ => new List<AnimeEpisodeInfo>()).Add(episode);
                                }
                            }
                        }
                    }
                }
                else
                {
                    // Movie mode in Gencit
                    if (voicesMap.Count > 0)
                    {
                        foreach (var (voiceId, voiceName) in voicesMap)
                        {
                            string epGencitUrl = !string.IsNullOrWhiteSpace(bilId)
                                ? $"https://gencit.info/bil/{bilId}?voice={voiceId}"
                                : playerUrl;

                            var player = new AnimePlayerInfo
                            {
                                PlayerName = "Gencit",
                                Quality = "720p",
                                SeasonNumber = 1,
                                EpisodeNumber = 1,
                                IframeUrl = epGencitUrl,
                                AudioTrackName = voiceName
                            };

                            var episode = new AnimeEpisodeInfo
                            {
                                SeasonNumber = 1,
                                SeasonTitle = "Фильм",
                                EpisodeNumber = 1,
                                Title = "Фильм",
                                BestQualityText = "720p",
                                BestPlayerName = "Gencit",
                                SelectedPlayer = player,
                                Players = new List<AnimePlayerInfo> { player }
                            };

                            dubMap.GetOrAdd(voiceName, _ => new List<AnimeEpisodeInfo>()).Add(episode);
                        }
                    }
                    else
                    {
                        string? directVideo = null;
                        if (root.TryGetProperty("config", out var cfgEl))
                        {
                            if (cfgEl.TryGetProperty("h", out var hProp))
                            {
                                directVideo = DecodeGencitH(hProp.GetString() ?? "");
                            }
                            if (string.IsNullOrWhiteSpace(directVideo) && cfgEl.TryGetProperty("video", out var vProp))
                            {
                                directVideo = vProp.GetString()?.Replace("\\/", "/");
                            }
                        }

                        var player = new AnimePlayerInfo
                        {
                            PlayerName = "Gencit",
                            Quality = "720p",
                            SeasonNumber = 1,
                            EpisodeNumber = 1,
                            StreamUrl = directVideo ?? "",
                            IframeUrl = playerUrl,
                            AudioTrackName = "Gencit"
                        };

                        var episode = new AnimeEpisodeInfo
                        {
                            SeasonNumber = 1,
                            SeasonTitle = "Фильм",
                            EpisodeNumber = 1,
                            Title = "Фильм",
                            BestQualityText = "720p",
                            BestPlayerName = "Gencit",
                            SelectedPlayer = player,
                            Players = new List<AnimePlayerInfo> { player }
                        };

                        dubMap.GetOrAdd("Gencit", _ => new List<AnimeEpisodeInfo>()).Add(episode);
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[NewDeafService] Error parsing Gencit playerData: {ex.Message}");
            }
        }

        public async Task<(string? streamUrl, AnimePlayerInfo? usedPlayer)> ResolveEpisodeDownloadUrlAsync(
            AnimeEpisodeInfo episode,
            string pageReferer,
            CancellationToken cancellationToken = default)
        {
            pageReferer = NormalizeUrl(pageReferer);
            if (episode.Players == null || episode.Players.Count == 0)
            {
                if (episode.SelectedPlayer != null)
                {
                    episode.Players = new List<AnimePlayerInfo> { episode.SelectedPlayer };
                }
                else
                {
                    return (null, null);
                }
            }

            // Fallback order: NextEmbed -> Gencit -> Alloha -> Other
            var sortedPlayers = episode.Players
                .OrderBy(p => p.PlayerName.Contains("NextEmbed", StringComparison.OrdinalIgnoreCase) ? 0 :
                              p.PlayerName.Contains("Gencit", StringComparison.OrdinalIgnoreCase) ? 1 :
                              p.PlayerName.Contains("Alloha", StringComparison.OrdinalIgnoreCase) ? 2 : 3)
                .ToList();

            foreach (var player in sortedPlayers)
            {
                try
                {
                    if (player.PlayerName.Contains("NextEmbed", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!string.IsNullOrWhiteSpace(player.StreamUrl))
                        {
                            string clean = CleanStreamUrl(player.StreamUrl) ?? "";
                            bool reachable = await IsStreamReachableAsync(clean);
                            if (reachable)
                            {
                                player.StreamUrl = clean;
                                return (clean, player);
                            }
                            Debug.WriteLine($"[NewDeafService] NextEmbed stream unreachable, trying fallback for ep {episode.EpisodeNumber}");
                        }
                    }
                    else if (player.PlayerName.Contains("Gencit", StringComparison.OrdinalIgnoreCase))
                    {
                        string? streamUrl = player.StreamUrl;
                        if (string.IsNullOrWhiteSpace(streamUrl) && !string.IsNullOrWhiteSpace(player.IframeUrl))
                        {
                            string? gencitHtml = await FetchPageHtmlAsync(player.IframeUrl, pageReferer, cancellationToken);
                            if (!string.IsNullOrWhiteSpace(gencitHtml))
                            {
                                var hMatch = Regex.Match(gencitHtml, @"[""']h[""']\s*:\s*[""']([^""']+)[""']");
                                if (hMatch.Success)
                                {
                                    streamUrl = DecodeGencitH(hMatch.Groups[1].Value);
                                }

                                if (string.IsNullOrWhiteSpace(streamUrl))
                                {
                                    var match = Regex.Match(gencitHtml, @"[""']video[""']\s*:\s*[""']([^""']+)[""']");
                                    if (match.Success)
                                    {
                                        streamUrl = match.Groups[1].Value.Replace("\\/", "/");
                                    }
                                }
                            }
                        }

                        if (!string.IsNullOrWhiteSpace(streamUrl))
                        {
                            streamUrl = CleanStreamUrl(streamUrl);
                            bool reachable = await IsStreamReachableAsync(streamUrl!);
                            if (reachable)
                            {
                                player.StreamUrl = streamUrl;
                                return (streamUrl, player);
                            }
                            Debug.WriteLine($"[NewDeafService] Gencit stream unreachable, trying fallback for ep {episode.EpisodeNumber}");
                        }
                    }
                    else if (player.PlayerName.Contains("Alloha", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!string.IsNullOrWhiteSpace(player.IframeUrl))
                        {
                            var resolved = await _allohaResolver.ResolveStreamUrlAsync(player.IframeUrl, pageReferer, cancellationToken);
                            if (!string.IsNullOrWhiteSpace(resolved))
                            {
                                resolved = CleanStreamUrl(resolved);
                                // Alloha CDN URLs are token-signed — trust the resolved URL directly
                                // (a plain HTTP GET check often fails due to missing auth context)
                                player.StreamUrl = resolved;
                                return (resolved, player);
                            }
                            Debug.WriteLine($"[NewDeafService] Alloha resolution failed for ep {episode.EpisodeNumber}");
                        }
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[NewDeafService] Failed player {player.PlayerName}: {ex.Message}");
                }
            }

            // Only return a direct media stream URL (never an iframe webpage URL!)
            var fallback = sortedPlayers.FirstOrDefault(p => !string.IsNullOrWhiteSpace(p.StreamUrl) &&
                (p.StreamUrl.Contains(".m3u8", StringComparison.OrdinalIgnoreCase) || p.StreamUrl.Contains(".mp4", StringComparison.OrdinalIgnoreCase)));

            string? fallbackUrl = CleanStreamUrl(fallback?.StreamUrl);
            if (fallback != null && fallbackUrl != null)
            {
                fallback.StreamUrl = fallbackUrl;
            }
            return (fallbackUrl, fallback);
        }

        private static string? CleanStreamUrl(string? url)
        {
            if (string.IsNullOrWhiteSpace(url)) return url;
            url = url.Trim();
            if (url.Contains(" or ", StringComparison.OrdinalIgnoreCase))
            {
                var parts = url.Split(new[] { " or ", " OR " }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length > 0)
                {
                    url = parts[0].Trim();
                }
            }
            return url;
        }

        private static readonly byte[] GencitKey = Convert.FromBase64String("eHUwdktUTDR3SkJ1VTJqNw=="); // "xu0vKTL4wJBuU2j7"

        public static string? DecodeGencitH(string h)
        {
            if (string.IsNullOrWhiteSpace(h)) return null;
            try
            {
                int pad = h.Length % 4;
                if (pad > 0)
                {
                    h += new string('=', 4 - pad);
                }
                string base64 = h.Replace('-', '+').Replace('_', '/');
                byte[] raw = Convert.FromBase64String(base64);

                byte[] result = new byte[raw.Length];
                for (int i = 0; i < raw.Length; i++)
                {
                    result[i] = (byte)(raw[i] ^ GencitKey[i % GencitKey.Length]);
                }

                string url = Encoding.UTF8.GetString(result);
                if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || 
                    url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                {
                    return url;
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[NewDeafService] Error decoding Gencit 'h': {ex.Message}");
            }
            return null;
        }

        public static async Task<bool> IsStreamReachableAsync(string url, int timeoutMs = 3000)
        {
            try
            {
                using var cts = new CancellationTokenSource(timeoutMs);
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
                if (url.Contains("ceramet.net", StringComparison.OrdinalIgnoreCase) ||
                    url.Contains("flintraxvk", StringComparison.OrdinalIgnoreCase) ||
                    url.Contains("gencit", StringComparison.OrdinalIgnoreCase))
                {
                    req.Headers.TryAddWithoutValidation("Referer", "https://gencit.info/");
                    req.Headers.TryAddWithoutValidation("Origin", "https://gencit.info");
                }

                using var resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
                return (int)resp.StatusCode >= 200 && (int)resp.StatusCode < 400;
            }
            catch
            {
                return false;
            }
        }

        public static string? ExtractBalancedJson(string text, string key)
        {
            int keyIdx = text.IndexOf(key, StringComparison.OrdinalIgnoreCase);
            if (keyIdx < 0) return null;
            int startIdx = text.IndexOfAny(new[] { '{', '[' }, keyIdx + key.Length);
            if (startIdx < 0) return null;

            char openChar = text[startIdx];
            char closeChar = openChar == '{' ? '}' : ']';
            int depth = 0;
            bool inString = false;
            bool escape = false;

            for (int i = startIdx; i < text.Length; i++)
            {
                char c = text[i];
                if (escape)
                {
                    escape = false;
                    continue;
                }
                if (c == '\\')
                {
                    escape = true;
                    continue;
                }
                if (c == '"')
                {
                    inString = !inString;
                    continue;
                }
                if (!inString)
                {
                    if (c == openChar) depth++;
                    else if (c == closeChar)
                    {
                        depth--;
                        if (depth == 0)
                        {
                            return text.Substring(startIdx, i - startIdx + 1);
                        }
                    }
                }
            }
            return null;
        }
    }
}
