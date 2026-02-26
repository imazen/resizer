using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace ImageResizer.Tests.Helpers
{
    public class DiffResult
    {
        public double MeanAbsoluteError { get; set; }
        public double PeakSignalToNoiseRatio { get; set; }
        public int MaxChannelDifference { get; set; }
        public double PercentWithinThreshold { get; set; }
        public int TotalPixels { get; set; }
        public int DifferingPixelCount { get; set; }
    }

    public static class ImageDiffHelper
    {
        public static DiffResult Compare(string pathA, string pathB, string diffOutputPath = null, int threshold = 25)
        {
            using (var bmpA = new Bitmap(pathA))
            using (var bmpB = new Bitmap(pathB))
            {
                var width = Math.Min(bmpA.Width, bmpB.Width);
                var height = Math.Min(bmpA.Height, bmpB.Height);

                var result = new DiffResult { TotalPixels = width * height };

                var pixelsA = GetPixels(bmpA, width, height);
                var pixelsB = GetPixels(bmpB, width, height);

                long totalDiff = 0;
                double mseSum = 0;
                int maxDiff = 0;
                int withinThreshold = 0;
                int differingPixels = 0;

                byte[] diffPixels = diffOutputPath != null ? new byte[width * height * 4] : null;

                for (int i = 0; i < width * height; i++)
                {
                    int idx = i * 4;
                    int dB = pixelsA[idx] - pixelsB[idx];
                    int dG = pixelsA[idx + 1] - pixelsB[idx + 1];
                    int dR = pixelsA[idx + 2] - pixelsB[idx + 2];

                    int abB = Math.Abs(dB);
                    int abG = Math.Abs(dG);
                    int abR = Math.Abs(dR);

                    int pixelMaxDiff = Math.Max(abR, Math.Max(abG, abB));
                    totalDiff += abR + abG + abB;
                    mseSum += dR * dR + dG * dG + dB * dB;
                    maxDiff = Math.Max(maxDiff, pixelMaxDiff);

                    if (pixelMaxDiff <= threshold)
                        withinThreshold++;
                    else
                        differingPixels++;

                    if (diffPixels != null)
                    {
                        diffPixels[idx] = (byte)Math.Min(255, abB * 8);
                        diffPixels[idx + 1] = (byte)Math.Min(255, abG * 8);
                        diffPixels[idx + 2] = (byte)Math.Min(255, abR * 8);
                        diffPixels[idx + 3] = 255;
                    }
                }

                int totalChannels = width * height * 3;
                result.MeanAbsoluteError = (double)totalDiff / totalChannels;
                result.MaxChannelDifference = maxDiff;
                result.PercentWithinThreshold = (double)withinThreshold / (width * height) * 100.0;
                result.DifferingPixelCount = differingPixels;

                double mse = mseSum / totalChannels;
                result.PeakSignalToNoiseRatio = mse > 0
                    ? 10.0 * Math.Log10(255.0 * 255.0 / mse)
                    : double.PositiveInfinity;

                if (diffPixels != null)
                    SaveDiffImage(diffPixels, width, height, diffOutputPath);

                return result;
            }
        }

        private static byte[] GetPixels(Bitmap bmp, int width, int height)
        {
            Bitmap source = bmp;
            bool needsDispose = false;

            if (bmp.Width != width || bmp.Height != height)
            {
                source = new Bitmap(bmp, width, height);
                needsDispose = true;
            }

            try
            {
                var rect = new Rectangle(0, 0, width, height);
                var data = source.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                try
                {
                    var pixels = new byte[width * height * 4];
                    for (int y = 0; y < height; y++)
                    {
                        Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), pixels, y * width * 4, width * 4);
                    }
                    return pixels;
                }
                finally
                {
                    source.UnlockBits(data);
                }
            }
            finally
            {
                if (needsDispose) source.Dispose();
            }
        }

        private static void SaveDiffImage(byte[] pixels, int width, int height, string path)
        {
            using (var bmp = new Bitmap(width, height, PixelFormat.Format32bppArgb))
            {
                var rect = new Rectangle(0, 0, width, height);
                var data = bmp.LockBits(rect, ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
                try
                {
                    for (int y = 0; y < height; y++)
                    {
                        Marshal.Copy(pixels, y * width * 4, IntPtr.Add(data.Scan0, y * data.Stride), width * 4);
                    }
                }
                finally
                {
                    bmp.UnlockBits(data);
                }
                bmp.Save(path, ImageFormat.Png);
            }
        }
    }
}
