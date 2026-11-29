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
    }
}
