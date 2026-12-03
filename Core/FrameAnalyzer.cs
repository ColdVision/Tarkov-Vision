using System.Drawing.Imaging;

namespace TarkovVision.Core;

internal enum RoiMode
{
    TarkovMasked = 0,
    Center60 = 1,
    FullFrame = 2
}

internal readonly record struct RoiMargins(double Top, double Bottom, double Left, double Right)
{
    internal static readonly RoiMargins Default = new(0.30, 0.10, 0.0, 0.0);
    internal static readonly RoiMargins Zero = new(0.0, 0.0, 0.0, 0.0);

    internal const double MaxSingleEdge = 0.45;
    internal const double MinActiveSpan = 0.20;

    internal RoiMargins Normalized()
    {
        double t = Math.Clamp(Top, 0.0, MaxSingleEdge);
        double b = Math.Clamp(Bottom, 0.0, MaxSingleEdge);
        if (t + b > 1.0 - MinActiveSpan)
        {
            double excess = (t + b) - (1.0 - MinActiveSpan);
            t = Math.Max(0.0, t - excess * 0.5);
            b = Math.Max(0.0, b - excess * 0.5);
        }

        double l = Math.Clamp(Left, 0.0, MaxSingleEdge);
        double r = Math.Clamp(Right, 0.0, MaxSingleEdge);
        if (l + r > 1.0 - MinActiveSpan)
        {
            double excess = (l + r) - (1.0 - MinActiveSpan);
            l = Math.Max(0.0, l - excess * 0.5);
            r = Math.Max(0.0, r - excess * 0.5);
        }

        return new RoiMargins(t, b, l, r);
    }
}

internal readonly record struct FrameStats(
    double P01,
    double P05,
    double ShadowP,
    double MedianP50,
    double HighlightP,
    double P99,
    double Mean,
    int SampleCount,
    int[] Histogram256)
{
    internal static readonly FrameStats Empty = new(0, 0, 0.5, 0.5, 0.5, 0.5, 0.5, 0, new int[256]);
}

internal static class FrameAnalyzer
{
    private const int TargetGridWidth = 160;
    private const int TargetGridHeight = 90;
    private const int LinearLutMax = 4095;
    private static readonly byte[] LinearToSrgbByteLut = BuildLinearToSrgbByteLut();

    private static byte[] BuildLinearToSrgbByteLut()
    {
        var lut = new byte[LinearLutMax + 1];
        for (int i = 0; i <= LinearLutMax; i++)
        {
            double lin = i / (double)LinearLutMax;
            double srgb = lin <= 0.0031308 ? 12.92 * lin : 1.055 * Math.Pow(lin, 1.0 / 2.4) - 0.055;
            lut[i] = (byte)Math.Clamp((int)Math.Round(srgb * 255.0), 0, 255);
        }
        return lut;
    }

    internal static bool IsFixedHudExcluded(double xn, double yn) =>
        (xn < 0.14 && yn < 0.28)     // Top-left health silhouette (always excluded)
        || (xn < 0.24 && yn > 0.68); // Bottom-left stance / noise / watermark (always excluded)

    internal static bool IsInRoi(double xn, double yn, RoiMode mode, RoiMargins? margins = null)
    {
        if (mode == RoiMode.Center60)
            return xn is >= 0.20 and <= 0.80 && yn is >= 0.20 and <= 0.80;
        if (mode == RoiMode.FullFrame)
            return true;

        var m = margins ?? RoiMargins.Default;
        return yn >= m.Top && yn <= 1.0 - m.Bottom
            && xn >= m.Left && xn <= 1.0 - m.Right
            && !IsFixedHudExcluded(xn, yn);
    }

    internal static unsafe FrameStats AnalyzePointer(
        byte* data,
        int rowPitch,
        int width,
        int height,
        uint dxgiFormat,
        RoiMode roi,
        int shadowPercentile,
        int highlightPercentile,
        int[]? reusableHistogram = null,
        double sdrWhiteScale = 1.0,
        RoiMargins? roiMargins = null)
    {
        if (data == null || width <= 0 || height <= 0)
            return FrameStats.Empty;
        double invWhiteScale = 1.0 / Math.Clamp(sdrWhiteScale, 1.0, 12.5);
        bool unscale8BitHdr = sdrWhiteScale > 1.05 && dxgiFormat != 10;
        byte* unscaleLut = stackalloc byte[256];
        if (unscale8BitHdr)
        {
            for (int i = 0; i < 256; i++)
            {
                double lin = Mhc2ProfileBuilder.SrgbToLinear(i / 255.0) * invWhiteScale;
                unscaleLut[i] = (byte)Math.Clamp((int)Math.Round(Mhc2ProfileBuilder.LinearToSrgb(lin) * 255.0), 0, 255);
            }
        }

        int[] hist = reusableHistogram ?? new int[256];
        Array.Clear(hist);

        int stepX = Math.Max(1, width / TargetGridWidth);
        int stepY = Math.Max(1, height / TargetGridHeight);
        double invW = 1.0 / width;
        double invH = 1.0 / height;

        long sum = 0;
        int count = 0;

        var effectiveMargins = (roiMargins ?? RoiMargins.Default).Normalized();

        for (int y = stepY / 2; y < height; y += stepY)
        {
            double yn = y * invH;
            byte* row = data + (nint)y * rowPitch;
            for (int x = stepX / 2; x < width; x += stepX)
            {
                double xn = x * invW;
                if (!IsInRoi(xn, yn, roi, effectiveMargins))
                    continue;

                int luma;
                switch (dxgiFormat)
                {
                    case 87: // DXGI_FORMAT_B8G8R8A8_UNORM
                    case 88: // DXGI_FORMAT_B8G8R8X8_UNORM
                    case 91: // DXGI_FORMAT_B8G8R8A8_UNORM_SRGB
                        {
                            uint px = *(uint*)(row + x * 4);
                            int b = (int)(px & 0xFF);
                            int g = (int)((px >> 8) & 0xFF);
                            int r = (int)((px >> 16) & 0xFF);
                            if (unscale8BitHdr) { r = unscaleLut[r]; g = unscaleLut[g]; b = unscaleLut[b]; }
                            luma = (54 * r + 183 * g + 19 * b) >> 8;
                            break;
                        }
                    case 28: // DXGI_FORMAT_R8G8B8A8_UNORM
                    case 29: // DXGI_FORMAT_R8G8B8A8_UNORM_SRGB
                        {
                            uint px = *(uint*)(row + x * 4);
                            int r = (int)(px & 0xFF);
                            int g = (int)((px >> 8) & 0xFF);
                            int b = (int)((px >> 16) & 0xFF);
                            if (unscale8BitHdr) { r = unscaleLut[r]; g = unscaleLut[g]; b = unscaleLut[b]; }
                            luma = (54 * r + 183 * g + 19 * b) >> 8;
                            break;
                        }
                    case 24: // DXGI_FORMAT_R10G10B10A2_UNORM
                        {
                            uint px = *(uint*)(row + x * 4);
                            int r = (int)((px & 0x3FF) >> 2);
                            int g = (int)(((px >> 10) & 0x3FF) >> 2);
                            int b = (int)(((px >> 20) & 0x3FF) >> 2);
                            luma = (54 * r + 183 * g + 19 * b) >> 8;
                            break;
                        }
                    case 10: // DXGI_FORMAT_R16G16B16A16_FLOAT (scRGB: 1.0 = 80 nits)
                        {
                            ushort* hp = (ushort*)(row + x * 8);
                            double r = Math.Clamp((double)BitConverter.UInt16BitsToHalf(hp[0]) * invWhiteScale, 0.0, 1.0);
                            double g = Math.Clamp((double)BitConverter.UInt16BitsToHalf(hp[1]) * invWhiteScale, 0.0, 1.0);
                            double b = Math.Clamp((double)BitConverter.UInt16BitsToHalf(hp[2]) * invWhiteScale, 0.0, 1.0);
                            // Fast 4096-entry linear -> sRGB LUT (avoids ~10k Math.Pow calls per HDR frame)
                            double lin = 0.2126 * r + 0.7152 * g + 0.0722 * b;
                            luma = LinearToSrgbByteLut[Math.Clamp((int)(lin * LinearLutMax + 0.5), 0, LinearLutMax)];
                            break;
                        }
                    default:
                        {
                            uint px = *(uint*)(row + x * 4);
                            int b = (int)(px & 0xFF);
                            int g = (int)((px >> 8) & 0xFF);
                            int r = (int)((px >> 16) & 0xFF);
                            luma = (54 * r + 183 * g + 19 * b) >> 8;
                            break;
                        }
                }

                luma = Math.Clamp(luma, 0, 255);
                hist[luma]++;
                sum += luma;
                count++;
            }
        }

        if (count == 0)
            return FrameStats.Empty;

        return ComputeStats(hist, count, sum, shadowPercentile, highlightPercentile);
    }

    internal static unsafe FrameStats AnalyzeBitmap(
        Bitmap bitmap,
        RoiMode roi,
        int shadowPercentile,
        int highlightPercentile,
        RoiMargins? roiMargins = null)
    {
        var rect = new Rectangle(0, 0, bitmap.Width, bitmap.Height);
        var locked = bitmap.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            return AnalyzePointer(
                (byte*)locked.Scan0,
                locked.Stride,
                bitmap.Width,
                bitmap.Height,
                87, // BGRA
                roi,
                shadowPercentile,
                highlightPercentile,
                roiMargins: roiMargins);
        }
        finally
        {
            bitmap.UnlockBits(locked);
        }
    }

    internal static unsafe Bitmap ApplyLutToBitmap(Bitmap source, byte[] lut256)
    {
        var copy = new Bitmap(source.Width, source.Height, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(copy))
            g.DrawImage(source, 0, 0, source.Width, source.Height);

        var rect = new Rectangle(0, 0, copy.Width, copy.Height);
        var data = copy.LockBits(rect, ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
        try
        {
            byte* basePtr = (byte*)data.Scan0;
            int w = copy.Width;
            int h = copy.Height;
            int stride = data.Stride;
            for (int y = 0; y < h; y++)
            {
                byte* row = basePtr + (nint)y * stride;
                for (int x = 0; x < w; x++)
                {
                    int off = x * 4;
                    row[off] = lut256[row[off]];
                    row[off + 1] = lut256[row[off + 1]];
                    row[off + 2] = lut256[row[off + 2]];
                }
            }
        }
        finally
        {
            copy.UnlockBits(data);
        }
        return copy;
    }

    private static FrameStats ComputeStats(int[] hist, int count, long sum, int shadowPct, int highlightPct)
    {
        int[] copyHist = (int[])hist.Clone();
        return new FrameStats(
            Percentile(copyHist, count, 1),
            Percentile(copyHist, count, 5),
            Percentile(copyHist, count, Math.Clamp(shadowPct, 5, 40)),
            Percentile(copyHist, count, 50),
            Percentile(copyHist, count, Math.Clamp(highlightPct, 70, 99)),
            Percentile(copyHist, count, 99),
            sum / (255.0 * count),
            count,
            copyHist);
    }

    internal static double Percentile(int[] hist, int totalCount, double percentile)
    {
        if (totalCount <= 0)
            return 0.0;

        double target = Math.Clamp(percentile, 0.0, 100.0) / 100.0 * (totalCount - 1);
        int cumulative = 0;
        for (int i = 0; i < 256; i++)
        {
            int next = cumulative + hist[i];
            if (next > target)
            {
                double frac = hist[i] > 0 ? (target - cumulative) / hist[i] : 0.0;
                return Math.Clamp((i + frac) / 255.0, 0.0, 1.0);
            }
            cumulative = next;
        }
        return 1.0;
    }
}
