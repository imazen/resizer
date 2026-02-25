using System;
using System.IO;
using ImageResizer.Configuration;
using ImageResizer.Configuration.Xml;
using ImageResizer.Plugins.Imageflow;
using Xunit;
using Xunit.Abstractions;

namespace ImageResizer.Tests
{
    [Trait("Category", "Comparison")]
    public class WatermarkComparisonTests
    {
        private readonly ITestOutputHelper _output;
        private readonly string _outputDir;
        private readonly string _sourceImage;
        private readonly string _watermarkImage;

        public WatermarkComparisonTests(ITestOutputHelper output)
        {
            _output = output;
            _outputDir = Path.Combine(Path.GetTempPath(), "ImageResizer_WatermarkComparison");
            Directory.CreateDirectory(_outputDir);
            _output.WriteLine($"Output directory: {_outputDir}");

            // Resolve paths relative to repo root
            var baseDir = FindRepoRoot();
            if (baseDir != null)
            {
                _sourceImage = Path.Combine(baseDir, "examples", "images", "quality-original.jpg");
                _watermarkImage = Path.Combine(baseDir, "examples", "images", "Sun_256.png");
            }
        }

        private bool CanRunComparison()
        {
            if (_sourceImage == null || _watermarkImage == null)
            {
                _output.WriteLine("Skipping: could not locate repository root");
                return false;
            }
            if (!File.Exists(_sourceImage) || !File.Exists(_watermarkImage))
            {
                _output.WriteLine("Skipping: source or watermark image not found");
                return false;
            }
            return true;
        }

        private static string FindRepoRoot(
            [System.Runtime.CompilerServices.CallerFilePath] string sourceFilePath = "")
        {
            // Best approach: walk up from the source file location (compile-time constant)
            if (!string.IsNullOrEmpty(sourceFilePath))
            {
                var dir = Path.GetDirectoryName(sourceFilePath);
                while (dir != null)
                {
                    if (File.Exists(Path.Combine(dir, "ImageResizer.sln")))
                        return dir;
                    dir = Path.GetDirectoryName(dir);
                }
            }
            // Fallback: walk up from BaseDirectory
            var baseDir = AppDomain.CurrentDomain.BaseDirectory;
            while (baseDir != null)
            {
                if (File.Exists(Path.Combine(baseDir, "ImageResizer.sln")))
                    return baseDir;
                baseDir = Path.GetDirectoryName(baseDir);
            }
            return null;
        }

        private Config CreateConfig(string watermarksXml)
        {
            var xml = $@"<resizer>{watermarksXml}</resizer>";
            var config = new Config(new ResizerSection(xml));
            new ImageflowBackendPlugin().Install(config);
            return config;
        }

        [Fact]
        public void SimpleOverlay()
        {
            if (!CanRunComparison()) return;

            var xml = $@"
                <watermarks>
                    <image name=""sun"" path=""{_watermarkImage}"" right=""10px"" bottom=""10px"" width=""100px"" />
                </watermarks>";

            var config = CreateConfig(xml);
            var outputPath = Path.Combine(_outputDir, "simple_overlay.jpg");

            config.CurrentImageBuilder.Build(
                _sourceImage,
                outputPath,
                new Instructions("width=800&watermark=sun"));

            Assert.True(File.Exists(outputPath), "Output image should be created");
            Assert.True(new FileInfo(outputPath).Length > 0, "Output image should not be empty");
            _output.WriteLine($"Simple overlay: {outputPath} ({new FileInfo(outputPath).Length} bytes)");
        }

        [Fact]
        public void WithSAlphaOpacity()
        {
            if (!CanRunComparison()) return;

            var xml = $@"
                <watermarks>
                    <image name=""sun"" path=""{_watermarkImage}""
                           imageQuery=""s.alpha=0.5""
                           right=""10px"" bottom=""10px"" width=""100px"" />
                </watermarks>";

            var config = CreateConfig(xml);
            var outputPath = Path.Combine(_outputDir, "salpha_0.5.jpg");

            config.CurrentImageBuilder.Build(
                _sourceImage,
                outputPath,
                new Instructions("width=800&watermark=sun"));

            Assert.True(File.Exists(outputPath), "Output image should be created");
            Assert.True(new FileInfo(outputPath).Length > 0, "Output image should not be empty");
            _output.WriteLine($"s.alpha=0.5: {outputPath} ({new FileInfo(outputPath).Length} bytes)");
        }

        [Fact]
        public void BottomRightPositioning()
        {
            if (!CanRunComparison()) return;

            var xml = $@"
                <watermarks>
                    <image name=""sun"" path=""{_watermarkImage}""
                           right=""20px"" bottom=""20px""
                           align=""BottomRight"" />
                </watermarks>";

            var config = CreateConfig(xml);
            var outputPath = Path.Combine(_outputDir, "bottom_right.jpg");

            config.CurrentImageBuilder.Build(
                _sourceImage,
                outputPath,
                new Instructions("width=800&watermark=sun"));

            Assert.True(File.Exists(outputPath), "Output image should be created");
            _output.WriteLine($"Bottom-right: {outputPath} ({new FileInfo(outputPath).Length} bytes)");
        }

        [Fact]
        public void CenteredPercentageBased()
        {
            if (!CanRunComparison()) return;

            var xml = $@"
                <watermarks>
                    <image name=""sun"" path=""{_watermarkImage}""
                           left=""25%"" top=""25%"" right=""25%"" bottom=""25%""
                           align=""MiddleCenter"" />
                </watermarks>";

            var config = CreateConfig(xml);
            var outputPath = Path.Combine(_outputDir, "centered_pct.jpg");

            config.CurrentImageBuilder.Build(
                _sourceImage,
                outputPath,
                new Instructions("width=800&watermark=sun"));

            Assert.True(File.Exists(outputPath), "Output image should be created");
            _output.WriteLine($"Centered percentage: {outputPath} ({new FileInfo(outputPath).Length} bytes)");
        }

        [Fact]
        public void FillMode()
        {
            if (!CanRunComparison()) return;

            var xml = $@"
                <watermarks>
                    <image name=""sun"" path=""{_watermarkImage}""
                           fill=""true""
                           imageQuery=""s.alpha=0.3"" />
                </watermarks>";

            var config = CreateConfig(xml);
            var outputPath = Path.Combine(_outputDir, "fill_mode.jpg");

            config.CurrentImageBuilder.Build(
                _sourceImage,
                outputPath,
                new Instructions("width=800&watermark=sun"));

            Assert.True(File.Exists(outputPath), "Output image should be created");
            _output.WriteLine($"Fill mode: {outputPath} ({new FileInfo(outputPath).Length} bytes)");
        }
    }
}
