using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UniversalDownloader.Services;
using Xunit;

namespace UniversalDownloader.Tests
{
    public class PrismEngineTests
    {
        [Fact]
        public async Task SparseFileHelper_CreatesSparseFile_And_AllowsPositionedWrites()
        {
            string tempFile = Path.Combine(Path.GetTempPath(), $"sparse_test_{Guid.NewGuid():N}.dat");
            try
            {
                long targetSize = 10 * 1024 * 1024; // 10 MB
                using (var handle = SparseFileHelper.CreateSparseFile(tempFile, targetSize))
                {
                    Assert.False(handle.IsInvalid);

                    // Write chunk at beginning (offset 0)
                    byte[] dataStart = Encoding.UTF8.GetBytes("START_CHUNK");
                    await RandomAccess.WriteAsync(handle, dataStart, 0);

                    // Write chunk at end (offset 9,000,000) - out of order without filling zeroes
                    long highOffset = 9 * 1024 * 1024;
                    byte[] dataEnd = Encoding.UTF8.GetBytes("END_CHUNK");
                    await RandomAccess.WriteAsync(handle, dataEnd, highOffset);
                }

                var fi = new FileInfo(tempFile);
                Assert.Equal(targetSize, fi.Length);

                // Read back bytes at highOffset
                using (var readHandle = File.OpenHandle(tempFile, FileMode.Open, FileAccess.Read))
                {
                    byte[] readBuf = new byte[9];
                    await RandomAccess.ReadAsync(readHandle, readBuf, 9 * 1024 * 1024);
                    Assert.Equal("END_CHUNK", Encoding.UTF8.GetString(readBuf));
                }
            }
            finally
            {
                if (File.Exists(tempFile))
                {
                    try { File.Delete(tempFile); } catch { }
                }
            }
        }

        [Fact]
        public async Task HostLimits_TracksConcurrency_And_BacksOffOnRateLimit()
        {
            var hostLimits = HostLimits.Instance;
            string testHost = "test-host.example.com";

            int initialMax = hostLimits.GetMaxConnectionsForHost(testHost, 16);
            Assert.Equal(16, initialMax);

            // Report rate limit (e.g. 429)
            hostLimits.ReportRateLimit(testHost);
            int throttledMax = hostLimits.GetMaxConnectionsForHost(testHost, 16);
            Assert.True(throttledMax <= 8, "Max connections should be halved upon rate limit");

            // Acquire slot
            using (var slot = await hostLimits.AcquireSlotAsync(testHost, 16, CancellationToken.None))
            {
                Assert.NotNull(slot);
            }

            // Report consecutive successes
            for (int i = 0; i < 15; i++)
            {
                hostLimits.ReportSuccess(testHost, 16);
            }

            int recoveredMax = hostLimits.GetMaxConnectionsForHost(testHost, 16);
            Assert.True(recoveredMax > throttledMax, "Max connections should gradually recover after successes");
        }

        [Theory]
        [InlineData("https://www.youtube.com/watch?v=dQw4w9WgXcQ", "dQw4w9WgXcQ")]
        [InlineData("https://youtu.be/dQw4w9WgXcQ", "dQw4w9WgXcQ")]
        [InlineData("https://www.youtube.com/shorts/dQw4w9WgXcQ", "dQw4w9WgXcQ")]
        [InlineData("https://www.youtube.com/embed/dQw4w9WgXcQ", "dQw4w9WgXcQ")]
        [InlineData("https://music.youtube.com/watch?v=dQw4w9WgXcQ&list=RDAMVM", "dQw4w9WgXcQ")]
        public void SponsorBlockService_ExtractsYouTubeVideoId(string url, string expectedId)
        {
            string? id = SponsorBlockService.ExtractYouTubeVideoId(url);
            Assert.Equal(expectedId, id);
        }

        [Fact]
        public void MidpointWorkStealing_ClusterAlignmentMath()
        {
            long currentOffset = 1000;
            long endOffset = 10_000_000;
            long remaining = endOffset - currentOffset + 1;

            long midpoint = currentOffset + (remaining / 2);
            long alignedMidpoint = (midpoint + 4095) & ~0xFFFL;

            // Aligned to 4096 bytes (4 KiB)
            Assert.Equal(0, alignedMidpoint % 4096);
            Assert.True(alignedMidpoint > currentOffset);
            Assert.True(alignedMidpoint < endOffset);
        }

        [Fact]
        public void InspectWpfUiResources()
        {
            var asm = typeof(Wpf.Ui.Controls.FluentWindow).Assembly;
            var stream = asm.GetManifestResourceStream("Wpf.Ui.g.resources");
            Assert.NotNull(stream);
        }

        [Fact]
        public async Task BandwidthLimiter_AdjustsSpeedLimit()
        {
            var limiter = BandwidthLimiter.Instance;
            limiter.MaxBytesPerSecond = 5 * 1024 * 1024; // 5 MB/s
            Assert.Equal(5 * 1024 * 1024, limiter.MaxBytesPerSecond);

            await limiter.ConsumeAsync(1024, CancellationToken.None);

            limiter.MaxBytesPerSecond = 0; // Unlimited
            Assert.Equal(0, limiter.MaxBytesPerSecond);
        }

        [Fact]
        public void DownloadCheckpoint_SavesAndLoads()
        {
            string tempMeta = Path.Combine(Path.GetTempPath(), $"cp_test_{Guid.NewGuid():N}.udpart.meta");
            try
            {
                var cp = new DownloadCheckpoint
                {
                    Url = "https://example.com/largefile.iso",
                    TotalLength = 500_000_000,
                    Segments = new System.Collections.Generic.List<SegmentCheckpoint>
                    {
                        new SegmentCheckpoint { WorkerId = 0, StartOffset = 0, CurrentOffset = 50_000, EndOffset = 100_000, IsCompleted = false },
                        new SegmentCheckpoint { WorkerId = 1, StartOffset = 100_001, CurrentOffset = 200_000, EndOffset = 200_000, IsCompleted = true }
                    }
                };

                cp.Save(tempMeta);
                Assert.True(File.Exists(tempMeta));

                var loaded = DownloadCheckpoint.Load(tempMeta);
                Assert.NotNull(loaded);
                Assert.Equal(cp.Url, loaded.Url);
                Assert.Equal(cp.TotalLength, loaded.TotalLength);
                Assert.Equal(2, loaded.Segments.Count);
                Assert.True(loaded.Segments[1].IsCompleted);
            }
            finally
            {
                DownloadCheckpoint.Delete(tempMeta);
                Assert.False(File.Exists(tempMeta));
            }
        }

        [Fact]
        public void TorrentService_ParsesMagnetUri()
        {
            string magnet = "magnet:?xt=urn:btih:4638707e4d8a11e7b233a0058b7381283c847e30&dn=Ubuntu+22.04+LTS&tr=udp%3A%2F%2Ftracker.opentrackr.org%3A1337%2Fannounce";
            Assert.True(TorrentService.IsTorrentOrMagnet(magnet));

            var meta = TorrentService.ParseMagnetUri(magnet);
            Assert.Equal("4638707e4d8a11e7b233a0058b7381283c847e30", meta.InfoHashHex);
            Assert.Equal("Ubuntu 22.04 LTS", meta.Name);
            Assert.Contains("udp://tracker.opentrackr.org:1337/announce", meta.Trackers);
        }
    }
}
