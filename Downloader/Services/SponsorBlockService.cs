using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace UniversalDownloader.Services
{
    public class SponsorSegment
    {
        public double Start { get; set; }
        public double End { get; set; }
        public string Category { get; set; } = "sponsor";
        public string ActionType { get; set; } = "skip";
    }

    /// <summary>
    /// Integrates with the SponsorBlock API (https://sponsor.ajay.app)
    /// to fetch and filter crowdsourced sponsored, intro, outro, and promotion segments
    /// using privacy-preserving 4-hex SHA-256 hash prefixes.
    /// </summary>
    public class SponsorBlockService
    {
        private const string BaseApi = "https://sponsor.ajay.app";
        private readonly HttpClient _httpClient;

        public SponsorBlockService(HttpClient? httpClient = null)
        {
            _httpClient = httpClient ?? new HttpClient();
        }

        public static string? ExtractYouTubeVideoId(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return null;

            var match = Regex.Match(url, @"(?:youtu\.be\/|youtube\.com\/(?:embed\/|v\/|watch\?v=|watch\?.+&v=|shorts\/))([A-Za-z0-9_-]{11})");
            return match.Success ? match.Groups[1].Value : null;
        }

        public async Task<List<SponsorSegment>> FetchSegmentsAsync(
            string videoId,
            IReadOnlyList<string>? categories = null,
            CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(videoId)) return new List<SponsorSegment>();

            categories ??= new[] { "sponsor", "intro", "outro", "selfpromo", "preview" };

            // Compute privacy hash prefix: first 4 hex chars of SHA256(videoId)
            byte[] hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(videoId));
            string prefix = Convert.ToHexString(hashBytes).ToLowerInvariant().Substring(0, 4);

            string catsJson = JsonSerializer.Serialize(categories);
            string actionTypesJson = JsonSerializer.Serialize(new[] { "skip", "mute" });
            string requestUrl = $"{BaseApi}/api/skipSegments/{prefix}?categories={Uri.EscapeDataString(catsJson)}&actionTypes={Uri.EscapeDataString(actionTypesJson)}";

            try
            {
                using var response = await _httpClient.GetAsync(requestUrl, ct);
                if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
                {
                    return new List<SponsorSegment>();
                }

                response.EnsureSuccessStatusCode();
                string json = await response.Content.ReadAsStringAsync(ct);

                return ParseSegments(json, videoId);
            }
            catch
            {
                return new List<SponsorSegment>();
            }
        }

        private static List<SponsorSegment> ParseSegments(string json, string targetVideoId)
        {
            var result = new List<SponsorSegment>();
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return result;

            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (item.TryGetProperty("videoID", out var vIdProp) && vIdProp.GetString() == targetVideoId)
                {
                    if (item.TryGetProperty("segments", out var segsProp) && segsProp.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var seg in segsProp.EnumerateArray())
                        {
                            var parsed = ParseSingleSegment(seg);
                            if (parsed != null) result.Add(parsed);
                        }
                    }
                }
                else
                {
                    var parsed = ParseSingleSegment(item);
                    if (parsed != null) result.Add(parsed);
                }
            }

            result.RemoveAll(s => s.End <= s.Start || s.Start < 0);
            result.Sort((a, b) => a.Start.CompareTo(b.Start));
            return result;
        }

        private static SponsorSegment? ParseSingleSegment(JsonElement el)
        {
            try
            {
                if (!el.TryGetProperty("segment", out var segArr) || segArr.GetArrayLength() < 2)
                    return null;

                double start = segArr[0].GetDouble();
                double end = segArr[1].GetDouble();

                string category = el.TryGetProperty("category", out var c) ? c.GetString() ?? "sponsor" : "sponsor";
                string actionType = el.TryGetProperty("actionType", out var a) ? a.GetString() ?? "skip" : "skip";

                return new SponsorSegment
                {
                    Start = start,
                    End = end,
                    Category = category,
                    ActionType = actionType
                };
            }
            catch
            {
                return null;
            }
        }
    }
}
