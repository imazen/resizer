using System;
using System.IO;
using System.Linq;
using ImageResizer.Configuration;
using ImageResizer.Plugins.Basic;
using ImageResizer.Plugins.Imageflow;
using Xunit;

namespace ImageResizer.AllPlugins.Tests
{
    public class ImageflowRiapiSafetyTests
    {
        private static readonly byte[] TinyPng = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAACklEQVR4nGMAAQAABQABDQottAAAAABJRU5ErkJggg==");

        private static Config CreateConfigWithImageflow(Action<ImageflowBackendPlugin> configure = null)
        {
            var c = new Config();
            var plugin = new ImageflowBackendPlugin();
            configure?.Invoke(plugin);
            plugin.Install(c);
            return c;
        }

        private sealed class NonSeekableStream : Stream
        {
            private readonly Stream inner;
            public NonSeekableStream(Stream inner) => this.inner = inner;
            public override bool CanRead => inner.CanRead;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }
            public override void Flush() => inner.Flush();
            public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }

        [Fact]
        public void LongUrlWithReferrerUtmsAndNonRiapiCommas_Succeeds()
        {
            var c = CreateConfigWithImageflow();
            var longRef = "https://referrer.example.com/" + new string('a', 2000) + "?tags=" + string.Join(",", Enumerable.Range(1, 50));
            var instructions = new Instructions
            {
                ["w"] = "4",
                ["h"] = "4",
                ["crop"] = "0,0,1,1",
                ["ref"] = longRef,
                ["utm_campaign"] = new string('b', 1500),
            };

            using (var source = new MemoryStream(TinyPng))
            using (var dest = new MemoryStream())
            {
                c.CurrentImageBuilder.Build(new ImageJob(source, dest, instructions));
                Assert.True(dest.Length > 0);
            }
        }

        [Theory]
        [InlineData("crop")]
        [InlineData("c")]
        [InlineData("s.roundcorners")]
        [InlineData("c.gravity")]
        [InlineData("anchor")]
        public void ExcessiveCommaListInRiapiKey_ThrowsArgumentException(string key)
        {
            var c = CreateConfigWithImageflow();
            var instructions = new Instructions
            {
                ["w"] = "4",
                [key] = string.Join(",", Enumerable.Repeat("1", 25)),
            };

            using (var source = new MemoryStream(TinyPng))
            using (var dest = new MemoryStream())
            {
                Assert.Throws<ArgumentException>(() =>
                    c.CurrentImageBuilder.Build(new ImageJob(source, dest, instructions)));
            }
        }

        [Fact]
        public void GifOutput_RemainsSupported()
        {
            var c = CreateConfigWithImageflow();
            var instructions = new Instructions
            {
                ["w"] = "4",
                ["format"] = "gif",
            };

            using (var source = new MemoryStream(TinyPng))
            using (var dest = new MemoryStream())
            {
                var job = new ImageJob(source, dest, instructions);
                c.CurrentImageBuilder.Build(job);

                Assert.True(dest.Length > 0);
                Assert.Equal("image/gif", job.ResultInfo["result.mime"]);
            }
        }

        [Fact]
        public void MaxInputBytes_RejectsOversizedSeekableSource()
        {
            var c = CreateConfigWithImageflow(p => p.MaxInputBytes = 10);
            var instructions = new Instructions { ["w"] = "4" };

            using (var source = new MemoryStream(TinyPng))
            using (var dest = new MemoryStream())
            {
                Assert.Throws<InvalidOperationException>(() =>
                    c.CurrentImageBuilder.Build(new ImageJob(source, dest, instructions)));
            }
        }

        [Fact]
        public void MaxInputBytes_RejectsOversizedNonSeekableSource()
        {
            var c = CreateConfigWithImageflow(p => p.MaxInputBytes = 10);
            var instructions = new Instructions { ["w"] = "4" };

            using (var raw = new MemoryStream(TinyPng))
            using (var source = new NonSeekableStream(raw))
            using (var dest = new MemoryStream())
            {
                Assert.Throws<InvalidOperationException>(() =>
                    c.CurrentImageBuilder.Build(new ImageJob(source, dest, instructions)));
            }
        }

        [Fact]
        public void SizeLimitsTotalSize_EnforcesMaxEncodeSize()
        {
            var c = CreateConfigWithImageflow();
            var sizeLimiting = c.Plugins.Get<SizeLimiting>() ?? (SizeLimiting)new SizeLimiting().Install(c);
            sizeLimiting.Limits.TotalSize = new System.Drawing.Size(16, 16);
            sizeLimiting.Limits.TotalBehavior = SizeLimits.TotalSizeBehavior.ThrowException;

            // Within limit succeeds
            using (var sourceOk = new MemoryStream(TinyPng))
            using (var destOk = new MemoryStream())
            {
                c.CurrentImageBuilder.Build(new ImageJob(sourceOk, destOk, new Instructions
                {
                    ["w"] = "16",
                    ["h"] = "16",
                    ["scale"] = "both",
                }));
                Assert.True(destOk.Length > 0);
            }

            var instructions = new Instructions
            {
                ["w"] = "64",
                ["h"] = "64",
                ["scale"] = "both",
            };

            using (var source = new MemoryStream(TinyPng))
            using (var dest = new MemoryStream())
            {
                Assert.ThrowsAny<Exception>(() =>
                    c.CurrentImageBuilder.Build(new ImageJob(source, dest, instructions)));
            }
        }
    }
}
