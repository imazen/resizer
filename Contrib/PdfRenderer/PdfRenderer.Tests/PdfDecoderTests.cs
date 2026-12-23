using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using ImageResizer.Configuration.Issues;
using Xunit;
using ImageResizer.Plugins.PdfRenderer;
using ImageResizer.Plugins.PdfRenderer.Ghostscript;

namespace ImageResizer.Plugins.Pdf.Tests
{
    [Trait("requiresghostscript", "true")]
    public class PdfRendererTests
    {
        private PdfRendererPlugin _decoder;

        /// <summary>
        ///   Name of embedded PDF test document.
        /// </summary>
        /// <remarks>
        ///   This document was generated in Word and printed to PDF. The page size is 8.5" x 11"
        ///   It has 2 pages:
        ///   Page 1: Portrait, with large letter 'A' in red box with black border centered vertically and horizontally,
        ///   Page 2: Landscape, with large letter 'B' in green box with black border centered vertically and horizontally.
        /// </remarks>
        private const string TestDocumentFileName = "Test.pdf";

        /// <summary>
        ///   Get the embedded resource stream for Test.pdf document.
        /// </summary>
        public static Stream TestDocumentStream
        {
            get
            {
                Assembly assembly = Assembly.GetExecutingAssembly();
                string resourceName = assembly.GetManifestResourceNames().Single(x => x.EndsWith(TestDocumentFileName));
                return assembly.GetManifestResourceStream(resourceName);
            }
        }

        public PdfRendererTests()
        {
            _decoder = new PdfRendererPlugin();

            IIssue[] issues = _decoder.GetIssues().ToArray();
            if(issues.Length > 0)
            {
                string issuesMessage = string.Join(Environment.NewLine, issues.Select(x => x.Summary).ToArray());
                Assert.Fail(string.Format("Expecting there are no plugin issues reported: {0}", issuesMessage));
            }
        }

        [Fact]
        public void GetSupportedFileExtensions_ExpectPdf()
        {
            // Act
            IEnumerable<string> supportedFileExtensions = _decoder.GetSupportedFileExtensions();

            // Assert
            Assert.Contains(".pdf", supportedFileExtensions);
        }

        #region Page1 (Portrait)

        [Fact]
        public void DecodeStream_WhenHeightSpecified_ExpectPage1()
        {
            // Arrange
            ResizeSettings settings = new ResizeSettings();
            settings["height"] = "400";

            // Act
            Bitmap bitmap = _decoder.DecodeStream(TestDocumentStream, settings, TestDocumentFileName);

            // Assert
            Assert.Equal(400, bitmap.Height);
            Assert.Equal(309, bitmap.Width);
        }

        [Fact]
        public void DecodeStream_WhenWidthSpecified_ExpectPage1()
        {
            // Arrange
            ResizeSettings settings = new ResizeSettings();
            settings["width"] = "400";

            // Act
            Bitmap bitmap = _decoder.DecodeStream(TestDocumentStream, settings, TestDocumentFileName);

            // Assert
            Assert.Equal(400, bitmap.Width);
            Assert.Equal(518, bitmap.Height);
        }

        [Fact]
        public void DecodeStream_WhenWidthHeightSpecified_ExpectPage1()
        {
            // Arrange
            ResizeSettings settings = new ResizeSettings();
            settings["height"] = "400";
            settings["width"] = "400";

            // Act
            Bitmap bitmap = _decoder.DecodeStream(TestDocumentStream, settings, TestDocumentFileName);

            // Assert
            Assert.Equal(400, bitmap.Height);
            Assert.Equal(309, bitmap.Width);
        }

        #endregion

        #region Page2 (Landscape)

        [Fact]
        public void DecodeStream_WhenHeightSpecified_ExpectPage2()
        {
            // Arrange
            ResizeSettings settings = new ResizeSettings();
            settings["height"] = "400";
            settings["page"] = "2";

            // Act
            Bitmap bitmap = _decoder.DecodeStream(TestDocumentStream, settings, TestDocumentFileName);

            // Assert
            Assert.Equal(400, bitmap.Height);
            Assert.Equal(518, bitmap.Width);
        }

        [Fact]
        public void DecodeStream_WhenWidthSpecified_ExpectPage2()
        {
            // Arrange
            ResizeSettings settings = new ResizeSettings();
            settings["width"] = "400";
            settings["page"] = "2";

            // Act
            Bitmap bitmap = _decoder.DecodeStream(TestDocumentStream, settings, TestDocumentFileName);

            // Assert
            Assert.Equal(400, bitmap.Width);
            Assert.Equal(309, bitmap.Height);
        }

        [Fact]
        public void DecodeStream_WhenWidthHeightSpecified_ExpectPage2()
        {
            // Arrange
            ResizeSettings settings = new ResizeSettings();
            settings["height"] = "400";
            settings["width"] = "400";
            settings["page"] = "2";

            // Act
            Bitmap bitmap = _decoder.DecodeStream(TestDocumentStream, settings, TestDocumentFileName);

            // Assert
            Assert.Equal(309, bitmap.Height);
            Assert.Equal(400, bitmap.Width);
        }

        #endregion

        #region Page3 (Does not exist)

        [Fact]
        public void DecodeStream_WhenInvalidPageSpecified_ExpectNull()
        {
            // Arrange
            ResizeSettings settings = new ResizeSettings();
            settings["page"] = "3";

            // Act
            Bitmap bitmap = _decoder.DecodeStream(TestDocumentStream, settings, TestDocumentFileName);

            // Assert
            Assert.Null(bitmap);
        }

        #endregion

        #region Engine & Stream Detection

        [Fact]
        public void GhostscriptEngine_ReportsValidNativeInfo()
        {
            Assert.True(GhostscriptEngine.IsAvailable());
            Assert.NotNull(GhostscriptEngine.NativeVersion);
            Assert.True(GhostscriptEngine.NativeVersion.Major >= 9);
            Assert.False(string.IsNullOrEmpty(GhostscriptEngine.NativeFileName));
            Assert.True(File.Exists(GhostscriptEngine.NativeFileName));
        }

        [Fact]
        public void DecodeStream_WhenOptionalPathIsNull_DetectsPdfHeader()
        {
            ResizeSettings settings = new ResizeSettings();
            settings["height"] = "400";

            using(Stream stream = TestDocumentStream)
            using(Bitmap bitmap = _decoder.DecodeStream(stream, settings, null))
            {
                Assert.NotNull(bitmap);
                Assert.Equal(400, bitmap.Height);
                Assert.Equal(309, bitmap.Width);
            }
        }

        [Fact]
        public void DecodeStream_WhenNonPdfStreamAndNullPath_ReturnsNullAndRestoresPosition()
        {
            byte[] data = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
            using(MemoryStream stream = new MemoryStream(data))
            {
                stream.Position = 2;
                Bitmap bitmap = _decoder.DecodeStream(stream, new ResizeSettings(), null);
                Assert.Null(bitmap);
                Assert.Equal(2, stream.Position);
            }
        }

        [Fact]
        public void DecodeStream_WhenUnsupportedExtension_ReturnsNull()
        {
            using(Stream stream = TestDocumentStream)
            {
                Bitmap bitmap = _decoder.DecodeStream(stream, new ResizeSettings(), "sample.jpg");
                Assert.Null(bitmap);
            }
        }

        [Fact]
        public void DecodeStream_RendersVisibleContentOnPages()
        {
            ResizeSettings page1Settings = new ResizeSettings();
            page1Settings["height"] = "200";
            using(Stream s1 = TestDocumentStream)
            using(Bitmap b1 = _decoder.DecodeStream(s1, page1Settings, TestDocumentFileName))
            {
                Assert.NotNull(b1);
                Assert.True(HasNonBlankPixels(b1), "Expected Page 1 rendered bitmap to contain visible non-blank pixels.");
            }

            ResizeSettings page2Settings = new ResizeSettings();
            page2Settings["height"] = "200";
            page2Settings["page"] = "2";
            using(Stream s2 = TestDocumentStream)
            using(Bitmap b2 = _decoder.DecodeStream(s2, page2Settings, TestDocumentFileName))
            {
                Assert.NotNull(b2);
                Assert.True(HasNonBlankPixels(b2), "Expected Page 2 rendered bitmap to contain visible non-blank pixels.");
            }
        }

        [Fact]
        public void GhostscriptEngine_ExecuteNullSettings_ThrowsArgumentNullException()
        {
            GhostscriptEngine engine = new GhostscriptEngine();
            Assert.Throws<ArgumentNullException>(() => engine.Execute(null));
        }

        [Fact]
        public void GhostscriptEngine_ExecuteInvalidInput_ThrowsGhostscriptException()
        {
            GhostscriptEngine engine = new GhostscriptEngine();
            string missingPath = Path.Combine(Path.GetTempPath(), "nonexistent_" + Guid.NewGuid().ToString("N") + ".pdf");
            GhostscriptSettings settings = new GhostscriptSettings
            {
                GhostscriptArgument.NoDisplay,
                GhostscriptArgument.Quiet,
                GhostscriptArgument.Batch,
                GhostscriptArgument.Safer,
                missingPath
            };

            GhostscriptException ex = Assert.Throws<GhostscriptException>(() => engine.Execute(settings));
            Assert.NotNull(ex.Data["args"]);
        }

        private static bool HasNonBlankPixels(Bitmap bitmap)
        {
            for(int y = 0; y < bitmap.Height; y += 4)
            {
                for(int x = 0; x < bitmap.Width; x += 4)
                {
                    Color c = bitmap.GetPixel(x, y);
                    if(c.A > 0 && (c.R < 250 || c.G < 250 || c.B < 250))
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        #endregion
    }
}
