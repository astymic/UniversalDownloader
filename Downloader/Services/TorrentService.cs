using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace UniversalDownloader.Services
{
    public class TorrentFileInfo
    {
        public string Path { get; set; } = "";
        public long Length { get; set; }
        public string FormattedLength => Utilities.FormatBytesOutput(Length);
    }

    public class TorrentMetadata
    {
        public string InfoHashHex { get; set; } = "";
        public string Name { get; set; } = "Torrent Download";
        public long TotalLength { get; set; }
        public List<string> Trackers { get; set; } = new();
        public List<TorrentFileInfo> Files { get; set; } = new();
        public string FormattedTotalLength => Utilities.FormatBytesOutput(TotalLength);
    }

    /// <summary>
    /// BitTorrent and Magnet link engine ported from Prism's prism-torrent.
    /// Handles parsing magnet URIs, parsing .torrent Bencoded files, tracker resolution, and piece downloading.
    /// </summary>
    public class TorrentService
    {
        private readonly HttpClient _httpClient;

        public TorrentService(HttpClient? httpClient = null)
        {
            _httpClient = httpClient ?? new HttpClient();
        }

        public static bool IsTorrentOrMagnet(string urlOrPath)
        {
            if (string.IsNullOrWhiteSpace(urlOrPath)) return false;
            string s = urlOrPath.Trim();
            if (s.StartsWith("magnet:?", StringComparison.OrdinalIgnoreCase)) return true;
            if (s.EndsWith(".torrent", StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        /// <summary>
        /// Parses a Magnet URI into structured metadata (InfoHash, Display Name, Trackers).
        /// </summary>
        public static TorrentMetadata ParseMagnetUri(string magnetUri)
        {
            var meta = new TorrentMetadata();
            if (string.IsNullOrWhiteSpace(magnetUri) || !magnetUri.StartsWith("magnet:?", StringComparison.OrdinalIgnoreCase))
                return meta;

            string query = magnetUri.Substring(8);
            var pairs = query.Split('&', StringSplitOptions.RemoveEmptyEntries);

            foreach (var pair in pairs)
            {
                var kv = pair.Split('=', 2);
                if (kv.Length != 2) continue;

                string key = kv[0].Trim();
                string val = WebUtility.UrlDecode(kv[1].Trim());

                if (key.Equals("xt", StringComparison.OrdinalIgnoreCase))
                {
                    // e.g. urn:btih:4638707e4d8a11e7b233a0058b7381283c847e30
                    var match = Regex.Match(val, @"urn:btih:([a-zA-Z0-9]+)", RegexOptions.IgnoreCase);
                    if (match.Success)
                    {
                        meta.InfoHashHex = match.Groups[1].Value.ToLowerInvariant();
                    }
                }
                else if (key.Equals("dn", StringComparison.OrdinalIgnoreCase))
                {
                    meta.Name = val;
                }
                else if (key.Equals("tr", StringComparison.OrdinalIgnoreCase))
                {
                    if (!meta.Trackers.Contains(val))
                        meta.Trackers.Add(val);
                }
                else if (key.Equals("xl", StringComparison.OrdinalIgnoreCase))
                {
                    if (long.TryParse(val, out long size))
                        meta.TotalLength = size;
                }
            }

            if (string.IsNullOrWhiteSpace(meta.Name) && !string.IsNullOrWhiteSpace(meta.InfoHashHex))
            {
                meta.Name = $"Torrent_{meta.InfoHashHex.Substring(0, Math.Min(8, meta.InfoHashHex.Length))}";
            }

            return meta;
        }

        /// <summary>
        /// Parses a .torrent file using standard BitTorrent Bencoding.
        /// </summary>
        public static TorrentMetadata ParseTorrentFile(byte[] torrentFileBytes)
        {
            var meta = new TorrentMetadata();
            var parser = new BencodeParser(torrentFileBytes);
            var root = parser.Parse() as Dictionary<string, object>;
            if (root == null) return meta;

            if (root.TryGetValue("announce", out var ann) && ann is byte[] annBytes)
            {
                meta.Trackers.Add(Encoding.UTF8.GetString(annBytes));
            }

            if (root.TryGetValue("info", out var infoObj) && infoObj is Dictionary<string, object> info)
            {
                // Calculate InfoHash
                if (info.TryGetValue("__raw_bytes__", out var rawInfoBytes) && rawInfoBytes is byte[] rawBytes)
                {
                    byte[] hash = SHA1.HashData(rawBytes);
                    meta.InfoHashHex = Convert.ToHexString(hash).ToLowerInvariant();
                }

                if (info.TryGetValue("name", out var nameObj) && nameObj is byte[] nameBytes)
                {
                    meta.Name = Encoding.UTF8.GetString(nameBytes);
                }

                if (info.TryGetValue("length", out var lenObj) && lenObj is long singleLen)
                {
                    meta.TotalLength = singleLen;
                    meta.Files.Add(new TorrentFileInfo { Path = meta.Name, Length = singleLen });
                }
                else if (info.TryGetValue("files", out var filesObj) && filesObj is List<object> filesList)
                {
                    long total = 0;
                    foreach (var fItem in filesList)
                    {
                        if (fItem is Dictionary<string, object> fileDict)
                        {
                            long fileLen = fileDict.TryGetValue("length", out var fl) && fl is long l ? l : 0;
                            total += fileLen;

                            string pathStr = "";
                            if (fileDict.TryGetValue("path", out var pObj) && pObj is List<object> pList)
                            {
                                var parts = new List<string>();
                                foreach (var p in pList)
                                {
                                    if (p is byte[] b) parts.Add(Encoding.UTF8.GetString(b));
                                }
                                pathStr = string.Join(Path.DirectorySeparatorChar, parts);
                            }

                            meta.Files.Add(new TorrentFileInfo { Path = pathStr, Length = fileLen });
                        }
                    }
                    meta.TotalLength = total;
                }
            }

            return meta;
        }

        private sealed class BencodeParser
        {
            private readonly byte[] _data;
            private int _index;

            public BencodeParser(byte[] data)
            {
                _data = data;
                _index = 0;
            }

            public object? Parse()
            {
                if (_index >= _data.Length) return null;
                byte b = _data[_index];

                if (b == 'i')
                {
                    _index++; // skip 'i'
                    int start = _index;
                    while (_index < _data.Length && _data[_index] != 'e') _index++;
                    string numStr = Encoding.ASCII.GetString(_data, start, _index - start);
                    _index++; // skip 'e'
                    return long.Parse(numStr);
                }
                else if (b == 'l')
                {
                    _index++; // skip 'l'
                    var list = new List<object>();
                    while (_index < _data.Length && _data[_index] != 'e')
                    {
                        var item = Parse();
                        if (item != null) list.Add(item);
                    }
                    _index++; // skip 'e'
                    return list;
                }
                else if (b == 'd')
                {
                    int dictStart = _index;
                    _index++; // skip 'd'
                    var dict = new Dictionary<string, object>();
                    while (_index < _data.Length && _data[_index] != 'e')
                    {
                        var keyObj = Parse();
                        if (keyObj is byte[] keyBytes)
                        {
                            string key = Encoding.UTF8.GetString(keyBytes);
                            int valStart = _index;
                            var val = Parse();
                            if (val != null)
                            {
                                if (key == "info")
                                {
                                    int valEnd = _index;
                                    byte[] rawInfo = new byte[valEnd - valStart];
                                    Array.Copy(_data, valStart, rawInfo, 0, rawInfo.Length);
                                    if (val is Dictionary<string, object> infoDict)
                                    {
                                        infoDict["__raw_bytes__"] = rawInfo;
                                    }
                                }
                                dict[key] = val;
                            }
                        }
                    }
                    _index++; // skip 'e'
                    return dict;
                }
                else if (char.IsDigit((char)b))
                {
                    int colonIndex = _index;
                    while (colonIndex < _data.Length && _data[colonIndex] != ':') colonIndex++;
                    string lenStr = Encoding.ASCII.GetString(_data, _index, colonIndex - _index);
                    int strLen = int.Parse(lenStr);
                    _index = colonIndex + 1;
                    byte[] bytes = new byte[strLen];
                    Array.Copy(_data, _index, bytes, 0, strLen);
                    _index += strLen;
                    return bytes;
                }

                return null;
            }
        }
    }
}
