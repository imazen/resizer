using System;
using System.IO;
using ImageResizer;
using ImageResizer.Configuration;
using ImageResizer.Configuration.Xml;
using ImageResizer.Plugins.SimpleFilters;
using ImageResizer.Plugins.Watermark;

namespace GdiWatermarkReference
{
    class Program
    {
        static int Main(string[] args)
        {
            if (args.Length < 3)
            {
                Console.Error.WriteLine("Usage: GdiWatermarkReference.exe <outputDir> <sourceImage> <watermarkImage>");
                return 1;
            }

            var outputDir = args[0];
            var sourceImage = args[1];
            var watermarkImage = args[2];

            if (!File.Exists(sourceImage))
            {
                Console.Error.WriteLine($"Source image not found: {sourceImage}");
                return 1;
            }
            if (!File.Exists(watermarkImage))
            {
                Console.Error.WriteLine($"Watermark image not found: {watermarkImage}");
                return 1;
            }

            Directory.CreateDirectory(outputDir);
            var wmPath = EscapeXml(watermarkImage);

            try
            {
                // Scenario 1: simple overlay
                RenderScenario(sourceImage, outputDir, "simple_overlay_gdi.jpg",
                    $@"<watermarks>
                        <image name=""wm"" path=""{wmPath}"" right=""10px"" bottom=""10px"" width=""100px"" />
                    </watermarks>");

                // Scenario 2: s.alpha=0.5
                RenderScenario(sourceImage, outputDir, "salpha_0.5_gdi.jpg",
                    $@"<watermarks>
                        <image name=""wm"" path=""{wmPath}""
                               imageQuery=""s.alpha=0.5""
                               right=""10px"" bottom=""10px"" width=""100px"" />
                    </watermarks>");

                // Scenario 3: bottom-right positioning
                RenderScenario(sourceImage, outputDir, "bottom_right_gdi.jpg",
                    $@"<watermarks>
                        <image name=""wm"" path=""{wmPath}""
                               right=""20px"" bottom=""20px""
                               align=""BottomRight"" />
                    </watermarks>");

                // Scenario 4: centered percentage-based
                RenderScenario(sourceImage, outputDir, "centered_pct_gdi.jpg",
                    $@"<watermarks>
                        <image name=""wm"" path=""{wmPath}""
                               left=""25%"" top=""25%"" right=""25%"" bottom=""25%""
                               align=""MiddleCenter"" />
                    </watermarks>");

                // Scenario 5: fill mode
                RenderScenario(sourceImage, outputDir, "fill_mode_gdi.jpg",
                    $@"<watermarks>
                        <image name=""wm"" path=""{wmPath}""
                               fill=""true""
                               imageQuery=""s.alpha=0.3"" />
                    </watermarks>");
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Error: {ex}");
                return 1;
            }

            Console.WriteLine("All GDI+ reference images generated successfully.");
            return 0;
        }

        static void RenderScenario(string sourceImage, string outputDir, string outputName, string watermarksXml)
        {
            var xml = $"<resizer>{watermarksXml}</resizer>";
            var config = new Config(new ResizerSection(xml));
            new SimpleFilters().Install(config);
            new WatermarkPlugin().Install(config);

            var outputPath = Path.Combine(outputDir, outputName);
            config.CurrentImageBuilder.Build(
                sourceImage,
                outputPath,
                new ResizeSettings("width=800&watermark=wm"));

            Console.WriteLine($"  Generated: {outputName} ({new FileInfo(outputPath).Length} bytes)");
        }

        static string EscapeXml(string value)
        {
            return value
                .Replace("&", "&amp;")
                .Replace("<", "&lt;")
                .Replace(">", "&gt;")
                .Replace("\"", "&quot;")
                .Replace("'", "&apos;");
        }
    }
}
