using System;
using System.Diagnostics;
using System.IO;
using ImageResizer.Configuration;
using ImageResizer.Configuration.Xml;
using ImageResizer.Plugins.Imageflow;
using ImageResizer.Tests.Helpers;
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

        private static readonly object _gdiBuildLock = new object();
        private static bool _gdiBuildAttempted;
        private static string _gdiExePath;

        public WatermarkComparisonTests(ITestOutputHelper output)
        {
            _output = output;
            _outputDir = Path.Combine(Path.GetTempPath(), "ImageResizer_WatermarkComparison");
            Directory.CreateDirectory(_outputDir);
            _output.WriteLine($"Output directory: {_outputDir}");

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

        private string GetOrBuildGdiExe()
        {
            lock (_gdiBuildLock)
            {
                if (_gdiBuildAttempted) return _gdiExePath;
                _gdiBuildAttempted = true;

                var repoRoot = FindRepoRoot();
                if (repoRoot == null)
                {
                    _output.WriteLine("GDI build: could not find repo root");
                    return null;
                }

                var projectPath = Path.Combine(repoRoot, "tests", "GdiWatermarkReference", "GdiWatermarkReference.csproj");
                if (!File.Exists(projectPath))
                {
                    _output.WriteLine($"GDI build: project not found at {projectPath}");
                    return null;
                }

                _output.WriteLine("Building GdiWatermarkReference...");
                var (exitCode, stdout, stderr) = RunProcess("dotnet", $"build \"{projectPath}\" -c Release", 120000);
                if (exitCode != 0)
                {
                    _output.WriteLine($"GDI build failed (exit {exitCode}):\n{stderr}");
                    return null;
                }

                var exePath = Path.Combine(repoRoot, "tests", "GdiWatermarkReference", "bin", "Release", "net472", "GdiWatermarkReference.exe");
                if (!File.Exists(exePath))
                {
                    _output.WriteLine($"GDI exe not found at {exePath}");
                    return null;
                }

                _output.WriteLine("GdiWatermarkReference built successfully.");
                _gdiExePath = exePath;
                return _gdiExePath;
            }
        }

        private void GenerateGdiReferences()
        {
            var exePath = GetOrBuildGdiExe();
            if (exePath == null) return;

            var (exitCode, stdout, stderr) = RunProcess(
                exePath,
                $"\"{_outputDir}\" \"{_sourceImage}\" \"{_watermarkImage}\"",
                60000);

            if (!string.IsNullOrWhiteSpace(stdout))
                _output.WriteLine(stdout.TrimEnd());

            if (exitCode != 0)
                _output.WriteLine($"GDI reference generation failed (exit {exitCode}):\n{stderr}");
        }

        private void CompareAndLog(string imageflowPath, string scenarioName)
        {
            var gdiPath = Path.Combine(_outputDir, $"{scenarioName}_gdi.jpg");
            if (!File.Exists(gdiPath))
            {
                _output.WriteLine("  GDI+ reference not available, comparison skipped");
                return;
            }

            var diffPath = Path.Combine(_outputDir, $"{scenarioName}_diff.png");
            var result = ImageDiffHelper.Compare(imageflowPath, gdiPath, diffPath);

            _output.WriteLine($"  PSNR:                {result.PeakSignalToNoiseRatio:F2} dB");
            _output.WriteLine($"  MAE:                 {result.MeanAbsoluteError:F2}");
            _output.WriteLine($"  Max channel diff:    {result.MaxChannelDifference}");
            _output.WriteLine($"  Pixels within threshold: {result.PercentWithinThreshold:F1}% ({result.TotalPixels - result.DifferingPixelCount}/{result.TotalPixels})");
            _output.WriteLine($"  Diff image:          {diffPath}");
        }

        private static (int ExitCode, string StdOut, string StdErr) RunProcess(
            string fileName, string arguments, int timeoutMs = 60000)
        {
            var psi = new ProcessStartInfo(fileName, arguments)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using (var process = Process.Start(psi))
            {
                var stdoutTask = process.StandardOutput.ReadToEndAsync();
                var stderrTask = process.StandardError.ReadToEndAsync();
                process.WaitForExit(timeoutMs);
                return (process.ExitCode, stdoutTask.GetAwaiter().GetResult(), stderrTask.GetAwaiter().GetResult());
            }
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
            var outputPath = Path.Combine(_outputDir, "simple_overlay_imageflow.jpg");

            config.CurrentImageBuilder.Build(
                _sourceImage,
                outputPath,
                new Instructions("width=800&watermark=sun"));

            Assert.True(File.Exists(outputPath), "Output image should be created");
            Assert.True(new FileInfo(outputPath).Length > 0, "Output image should not be empty");
            _output.WriteLine($"Imageflow: {outputPath} ({new FileInfo(outputPath).Length} bytes)");

            GenerateGdiReferences();
            CompareAndLog(outputPath, "simple_overlay");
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
            var outputPath = Path.Combine(_outputDir, "salpha_0.5_imageflow.jpg");

            config.CurrentImageBuilder.Build(
                _sourceImage,
                outputPath,
                new Instructions("width=800&watermark=sun"));

            Assert.True(File.Exists(outputPath), "Output image should be created");
            Assert.True(new FileInfo(outputPath).Length > 0, "Output image should not be empty");
            _output.WriteLine($"Imageflow: {outputPath} ({new FileInfo(outputPath).Length} bytes)");

            GenerateGdiReferences();
            CompareAndLog(outputPath, "salpha_0.5");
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
            var outputPath = Path.Combine(_outputDir, "bottom_right_imageflow.jpg");

            config.CurrentImageBuilder.Build(
                _sourceImage,
                outputPath,
                new Instructions("width=800&watermark=sun"));

            Assert.True(File.Exists(outputPath), "Output image should be created");
            _output.WriteLine($"Imageflow: {outputPath} ({new FileInfo(outputPath).Length} bytes)");

            GenerateGdiReferences();
            CompareAndLog(outputPath, "bottom_right");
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
            var outputPath = Path.Combine(_outputDir, "centered_pct_imageflow.jpg");

            config.CurrentImageBuilder.Build(
                _sourceImage,
                outputPath,
                new Instructions("width=800&watermark=sun"));

            Assert.True(File.Exists(outputPath), "Output image should be created");
            _output.WriteLine($"Imageflow: {outputPath} ({new FileInfo(outputPath).Length} bytes)");

            GenerateGdiReferences();
            CompareAndLog(outputPath, "centered_pct");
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
            var outputPath = Path.Combine(_outputDir, "fill_mode_imageflow.jpg");

            config.CurrentImageBuilder.Build(
                _sourceImage,
                outputPath,
                new Instructions("width=800&watermark=sun"));

            Assert.True(File.Exists(outputPath), "Output image should be created");
            _output.WriteLine($"Imageflow: {outputPath} ({new FileInfo(outputPath).Length} bytes)");

            GenerateGdiReferences();
            CompareAndLog(outputPath, "fill_mode");
        }
    }
}
