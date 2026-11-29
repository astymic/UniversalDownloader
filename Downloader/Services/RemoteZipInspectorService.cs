using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace UniversalDownloader.Services
{
    public class RemoteZipEntry
    {
        public string FileName { get; set; } = "";
        public long UncompressedSize { get; set; }
        public long CompressedSize { get; set; }
        public long LocalHeaderOffset { get; set; }
        public ushort CompressionMethod { get; set; }
        public string FormattedSize => Utilities.FormatBytesOutput(UncompressedSize);
    }

    /// <summary>
    /// Inspects remote ZIP archives over HTTP Range requests without downloading the full archive.
    /// Recreates Prism's ZipContents feature in .NET 8.
    /// Reads EOCD and Central Directory records, listing files and allowing single-file extraction.
    /// </summary>
    public class RemoteZipInspectorService
    {
        private readonly HttpClient _httpClient;
        private const uint EocdSignature = 0x06054b50;
        private const uint CentralDirectorySignature = 0x02014b50;
        private const uint LocalHeaderSignature = 0x04034b50;

        public RemoteZipInspectorService(HttpClient? httpClient = null)
        {
            _httpClient = httpClient ?? new HttpClient();
        }

        public async Task<List<RemoteZipEntry>> InspectRemoteZipAsync(string zipUrl, CancellationToken ct = default)
        {
            // Step 1: Probe total file length
            using var headReq = new HttpRequestMessage(HttpMethod.Head, zipUrl);
            headReq.Headers.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36");
            using var headResp = await _httpClient.SendAsync(headReq, HttpCompletionOption.ResponseHeadersRead, ct);
            headResp.EnsureSuccessStatusCode();

            long? totalLength = headResp.Content.Headers.ContentLength;
            if (!totalLength.HasValue || totalLength.Value < 22)
            {
                throw new InvalidOperationException("Could not determine total length of remote ZIP archive.");
            }

            // Step 2: Fetch last 65 KiB to locate EOCD
            int tailSize = (int)Math.Min(65536 + 22, totalLength.Value);
            long tailStart = totalLength.Value - tailSize;

            using var tailReq = new HttpRequestMessage(HttpMethod.Get, zipUrl);
            tailReq.Headers.Range = new RangeHeaderValue(tailStart, totalLength.Value - 1);
            tailReq.Headers.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36");
            using var tailResp = await _httpClient.SendAsync(tailReq, ct);
            tailResp.EnsureSuccessStatusCode();

            byte[] tailBytes = await tailResp.Content.ReadAsByteArrayAsync(ct);

            // Step 3: Find EOCD signature in tail backwards
            int eocdIndex = -1;
            for (int i = tailBytes.Length - 22; i >= 0; i--)
            {
                if (BitConverter.ToUInt32(tailBytes, i) == EocdSignature)
                {
                    eocdIndex = i;
                    break;
                }
            }

            if (eocdIndex == -1)
            {
                throw new InvalidDataException("End of Central Directory (EOCD) signature not found.");
            }

            ushort totalEntries = BitConverter.ToUInt16(tailBytes, eocdIndex + 10);
            uint cdSize = BitConverter.ToUInt32(tailBytes, eocdIndex + 12);
            uint cdOffset = BitConverter.ToUInt32(tailBytes, eocdIndex + 16);

            // Step 4: Fetch Central Directory bytes
            byte[] cdBytes;
            long tailCdOffset = cdOffset - tailStart;

            if (tailCdOffset >= 0 && tailCdOffset + cdSize <= tailBytes.Length)
            {
                // Already inside tail
                cdBytes = new byte[cdSize];
                Array.Copy(tailBytes, tailCdOffset, cdBytes, 0, cdSize);
            }
            else
            {
                // Range fetch Central Directory
                using var cdReq = new HttpRequestMessage(HttpMethod.Get, zipUrl);
                cdReq.Headers.Range = new RangeHeaderValue(cdOffset, cdOffset + cdSize - 1);
                cdReq.Headers.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36");
                using var cdResp = await _httpClient.SendAsync(cdReq, ct);
                cdResp.EnsureSuccessStatusCode();
                cdBytes = await cdResp.Content.ReadAsByteArrayAsync(ct);
            }

            // Step 5: Parse Central Directory entries
            var entries = new List<RemoteZipEntry>();
            int ptr = 0;

            while (ptr + 46 <= cdBytes.Length)
            {
                uint sig = BitConverter.ToUInt32(cdBytes, ptr);
                if (sig != CentralDirectorySignature) break;

                ushort compMethod = BitConverter.ToUInt16(cdBytes, ptr + 10);
                uint compSize = BitConverter.ToUInt32(cdBytes, ptr + 20);
                uint uncompSize = BitConverter.ToUInt32(cdBytes, ptr + 24);
                ushort nameLen = BitConverter.ToUInt16(cdBytes, ptr + 28);
                ushort extraLen = BitConverter.ToUInt16(cdBytes, ptr + 30);
                ushort commentLen = BitConverter.ToUInt16(cdBytes, ptr + 32);
                uint localOffset = BitConverter.ToUInt32(cdBytes, ptr + 42);

                string fileName = Encoding.UTF8.GetString(cdBytes, ptr + 46, nameLen);

                // Skip directory entries ending in /
                if (!fileName.EndsWith("/"))
                {
                    entries.Add(new RemoteZipEntry
                    {
                        FileName = fileName,
                        CompressedSize = compSize,
                        UncompressedSize = uncompSize,
                        CompressionMethod = compMethod,
                        LocalHeaderOffset = localOffset
                    });
                }

                ptr += 46 + nameLen + extraLen + commentLen;
            }

            return entries;
        }

        /// <summary>
        /// Extracts a single file directly from the remote ZIP archive using HTTP Range requests.
        /// </summary>
        public async Task ExtractSingleFileAsync(
            string zipUrl,
            RemoteZipEntry entry,
            string destinationFilePath,
            CancellationToken ct = default)
        {
            // Read local file header to find exact start of file payload
            using var headerReq = new HttpRequestMessage(HttpMethod.Get, zipUrl);
            headerReq.Headers.Range = new RangeHeaderValue(entry.LocalHeaderOffset, entry.LocalHeaderOffset + 30);
            using var headerResp = await _httpClient.SendAsync(headerReq, ct);
            headerResp.EnsureSuccessStatusCode();
            byte[] headerBytes = await headerResp.Content.ReadAsByteArrayAsync(ct);

            if (BitConverter.ToUInt32(headerBytes, 0) != LocalHeaderSignature)
            {
                throw new InvalidDataException("Invalid Local File Header in ZIP stream.");
            }

            ushort localNameLen = BitConverter.ToUInt16(headerBytes, 26);
            ushort localExtraLen = BitConverter.ToUInt16(headerBytes, 28);
            long dataStart = entry.LocalHeaderOffset + 30 + localNameLen + localExtraLen;
            long dataEnd = dataStart + entry.CompressedSize - 1;

            // Fetch compressed payload
            using var dataReq = new HttpRequestMessage(HttpMethod.Get, zipUrl);
            dataReq.Headers.Range = new RangeHeaderValue(dataStart, dataEnd);
            using var dataResp = await _httpClient.SendAsync(dataReq, HttpCompletionOption.ResponseHeadersRead, ct);
            dataResp.EnsureSuccessStatusCode();

            string? dir = Path.GetDirectoryName(destinationFilePath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            using var outStream = new FileStream(destinationFilePath, FileMode.Create, FileAccess.Write, FileShare.None);
            using var payloadStream = await dataResp.Content.ReadAsStreamAsync(ct);

            if (entry.CompressionMethod == 0) // Stored (no compression)
            {
                await payloadStream.CopyToAsync(outStream, ct);
            }
            else if (entry.CompressionMethod == 8) // Deflate
            {
                using var deflateStream = new DeflateStream(payloadStream, CompressionMode.Decompress);
                await deflateStream.CopyToAsync(outStream, ct);
            }
            else
            {
                throw new NotSupportedException($"Compression method {entry.CompressionMethod} is not supported.");
            }
        }
    }
}
