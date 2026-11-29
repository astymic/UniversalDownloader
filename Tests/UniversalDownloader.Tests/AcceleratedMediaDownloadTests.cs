using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UniversalDownloader.Services;
using Xunit;

namespace UniversalDownloader.Tests
{
    public class AcceleratedMediaDownloadTests
    {
        [Fact]
        public void MediaFormat_Classification_IdentifiesVideoAudioMuxedAndDirectHttp()
        {
            var directVideo = new MediaFormat
            {
                FormatId = "137",
                Url = "https://rr1---sn-4g5ednks.googlevideo.com/videoplayback?expire=123",
                VCodec = "avc1.640028",
                ACodec = "none",
                Height = 1080,
                Ext = "mp4",
                Protocol = "https"
            };

            var directAudio = new MediaFormat
            {
                FormatId = "251",
                Url = "https://rr1---sn-4g5ednks.googlevideo.com/videoplayback?expire=123",
                VCodec = "none",
                ACodec = "opus",
                Abr = 160,
                Ext = "webm",
                Protocol = "https"
            };

            var hlsManifest = new MediaFormat
            {
                FormatId = "hls-1080",
                Url = "https://example.com/playlist.m3u8",
                VCodec = "avc1",
                ACodec = "mp4a",
                Protocol = "m3u8_native"
            };

            Assert.True(directVideo.IsVideoOnly);
            Assert.False(directVideo.IsAudioOnly);
            Assert.True(directVideo.IsDirectHttp);

            Assert.True(directAudio.IsAudioOnly);
            Assert.False(directAudio.IsVideoOnly);
            Assert.True(directAudio.IsDirectHttp);

            Assert.False(hlsManifest.IsDirectHttp, "HLS manifests should not be treated as direct progressive HTTP streams");
        }

        [Fact]
        public void SelectBestFormats_PairsVideoAndAudioCorrectly()
        {
            var probe = new MediaProbeResult
            {
                Id = "dQw4w9WgXcQ",
                Title = "Test Video",
                Formats = new List<MediaFormat>
                {
                    new MediaFormat { FormatId = "18", Url = "https://cdn.example.com/18", Height = 360, VCodec = "avc", ACodec = "mp4a", Protocol = "https" },
                    new MediaFormat { FormatId = "137", Url = "https://cdn.example.com/137", Height = 1080, VCodec = "avc", ACodec = "none", Tbr = 4000, Protocol = "https" },
                    new MediaFormat { FormatId = "248", Url = "https://cdn.example.com/248", Height = 1080, VCodec = "vp9", ACodec = "none", Tbr = 3000, Protocol = "https" },
                    new MediaFormat { FormatId = "140", Url = "https://cdn.example.com/140", ACodec = "mp4a", VCodec = "none", Abr = 128, Protocol = "https" },
                    new MediaFormat { FormatId = "251", Url = "https://cdn.example.com/251", ACodec = "opus", VCodec = "none", Abr = 160, Protocol = "https" }
                }
            };

            var service = new AcceleratedMediaDownloadService(new DependencyManager(), new HttpClient());

            // 1. Request 1080p video
            var (video, audio, needsTranscode) = service.SelectBestFormats(probe, "1080p", extractAudio: false, audioFormat: "mp4");
            Assert.NotNull(video);
            Assert.Equal("137", video.FormatId);
            Assert.Equal(1080, video.Height);

            Assert.NotNull(audio);
            Assert.Equal("251", audio.FormatId); // picks highest bitrate audio (160 kbps Opus)
            Assert.False(needsTranscode);

            // 2. Request audio-only (mp3)
            var (aVid, aAud, aNeedsTranscode) = service.SelectBestFormats(probe, null, extractAudio: true, audioFormat: "mp3");
            Assert.Null(aVid);
            Assert.NotNull(aAud);
            Assert.Equal("251", aAud.FormatId);
            Assert.True(aNeedsTranscode, "Opus audio stream requires transcode when mp3 is requested");
        }

        [Fact]
        public async Task SegmentedDownloadEngine_BoundedChunkDownload_DownloadsFileCorrectly()
        {
            // Create a synthetic in-memory HTTP handler supporting byte ranges
            byte[] testPayload = new byte[64 * 1024]; // 64 KiB
            for (int i = 0; i < testPayload.Length; i++)
            {
                testPayload[i] = (byte)(i % 256);
            }

            var mockHandler = new MockRangeHttpHandler(testPayload);
            var httpClient = new HttpClient(mockHandler);

            var engine = new SegmentedDownloadEngine(httpClient);
            string dest = Path.Combine(Path.GetTempPath(), $"bounded_chunk_test_{Guid.NewGuid():N}.bin");

            try
            {
                // Download with 16 KiB chunk slices (tests bounded range loop)
                await engine.DownloadFileAsync(
                    url: "https://synthetic-cdn.example.com/media.mp4",
                    destinationPath: dest,
                    maxConnections: 2,
                    ct: CancellationToken.None,
                    progress: null,
                    customHeaders: null,
                    maxChunkSize: 16 * 1024);

                Assert.True(File.Exists(dest));
                byte[] downloaded = await File.ReadAllBytesAsync(dest);
                Assert.Equal(testPayload.Length, downloaded.Length);
                Assert.Equal(testPayload, downloaded);
            }
            finally
            {
                if (File.Exists(dest)) File.Delete(dest);
                string part = dest + ".udpart";
                if (File.Exists(part)) File.Delete(part);
            }
        }

        private class MockRangeHttpHandler : HttpMessageHandler
        {
            private readonly byte[] _data;

            public MockRangeHttpHandler(byte[] data)
            {
                _data = data;
            }

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                if (request.Headers.Range != null && request.Headers.Range.Ranges.Count > 0)
                {
                    var range = request.Headers.Range.Ranges.GetEnumerator();
                    range.MoveNext();
                    long from = range.Current.From ?? 0;
                    long to = range.Current.To ?? (_data.Length - 1);
                    if (to >= _data.Length) to = _data.Length - 1;

                    int count = (int)(to - from + 1);
                    byte[] slice = new byte[count];
                    Array.Copy(_data, from, slice, 0, count);

                    var resp = new HttpResponseMessage(HttpStatusCode.PartialContent)
                    {
                        Content = new ByteArrayContent(slice)
                    };
                    resp.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, to, _data.Length);
                    resp.Content.Headers.ContentLength = count;
                    return Task.FromResult(resp);
                }

                var fullResp = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(_data)
                };
                fullResp.Content.Headers.ContentLength = _data.Length;
                return Task.FromResult(fullResp);
            }
        }
    }
}
