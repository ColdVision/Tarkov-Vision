using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace TarkovVision.Core;

internal enum ActivationMode
{
    Always = 0,
    TarkovWindow = 1,
    TarkovRaid = 2
}

internal readonly record struct RaidProbeResult(
    double SilhouetteScore,
    bool IsTopTabBarMenu,
    bool HasOutOfRaidBottomBar)
{
    internal bool IsInRaidInventoryMenu => IsTopTabBarMenu && !HasOutOfRaidBottomBar;
}

internal static class RaidDetector
{
    private const int PatchW = 20;
    private const int PatchH = 44;
    private const int GradW = PatchW - 2; // 18
    private const int GradH = PatchH - 2; // 42

    internal const double EnterThreshold = 0.28;
    internal const double HoldThreshold = 0.22;

    // Pre-computed 42x18 normalized edge-magnitude template from Tarkov health silhouette.
    private const string TemplateBase64 =
        "AAAAAAVAwVlxY0CxnCMDAAAAAAAAAA1mnCtjI4EmoT4FAAAAAwAAABNpYy47EGMIiT4IAAMDAAAAABBjhkCMhqlGjjAIBQUF" +
        "AAAAABBRjnl7iWaMt2kuDQADAAADFUOezJRZaYlGz/SpURMABQUeXtHyK6GRgXGJrHvRzEsLAxNe7P9+oWMVEz7BOKE7uZ4j" +
        "CD6/5GNjriAFBUieIIleG9dWII7ZZiOOhhAFCDPRS+wVaaSZWdlOYT6eaQgDABOc156cbiu/pqZDWy6pYSszKBVAzwXMI0O5" +
        "1wtIoRuZma6WtJlhnHOkS3tpjnY+mVNAcTADO7SmHoZOlkYTCD6ZS1ZOtMGWz64opom0QChWVjguURCmjEg2Ua6McWapOEs7" +
        "O1lGMw1WGwMDAys+UV55azgwGDOGQyaZgTsQPqF7Y15ZgSYbGDaGToxht9le4cFOv4RTfiMrCzhmlmuUYWFzY3mhZq52iS4z" +
        "DTBxY1tz5JYgoed5QHNrIxUzGCY7TnMmY7QQsV4zaTAFLhOZhEBLJmMTOIwDhj4bcRhGhIzHlpmZCFMNQI4miUALZg12iXlI" +
        "Ll6WGFELW3ZRc1MFUSiZWR4LCDaOG1YDdithJnENOz5+axAFCDiME1YgaVFTS3kmMDhjcRADCD6JC047RpQ4pEhRLjZecxUD" +
        "CEOGA0ZjDbkmwSOBHkZeexgFCEOGBStrU6kYnqZxJllTjh4FCEaEBRVGfoQQVtQYY1YwrjYFCEOJBRMjeWYNKKZuXjYVsVkN" +
        "BUCECBMgdmETE3mRRgU4hmkTBUCGCxMblFkNDVapIyMuaW4YCD6BFSAVrEMFBTuuIz4gW24VCDuBMCtToSsDAyaZbjsLYWkV" +
        "BT6MPi5zgRsAABN2oTseYWYTDVGmQChrbhUAAAhOrEAobm4TG4SxKCBxcRMAAAU2lEsgeX4bOLdrAyO5Xg0AAAUzjjswYYwj" +
        "Tn5ZPrypMAUDAAU7jCMNM4QoNpmcrqxGDQAAAwU7lkMoe44m";

    private static readonly float[] Template = LoadTemplate();
    private static readonly float TemplateMean = Template.Average();
    private static readonly float TemplateNorm = (float)Math.Sqrt(Template.Sum(v => (v - TemplateMean) * (v - TemplateMean)));

    private static readonly double[] SearchYFracs = [0.018, 0.022, 0.026];
    private static readonly double[] SearchXFracs = [0.024, 0.028, 0.032];

    private static float[] LoadTemplate()
    {
        byte[] raw = Convert.FromBase64String(TemplateBase64);
        var arr = new float[raw.Length];
        for (int i = 0; i < raw.Length; i++)
            arr[i] = raw[i] / 255f;
        return arr;
    }

    /// <summary>
    /// Checks foreground window title/class via standard Win32 UI calls only (zero OpenProcess calls).
    /// </summary>
    internal static unsafe bool IsTarkovForegroundWindow()
    {
        nint hwnd = GetForegroundWindow();
        if (hwnd == 0)
            return false;

        char* titleBuf = stackalloc char[128];
        int titleLen = GetWindowTextW(hwnd, titleBuf, 128);
        if (titleLen <= 0)
            return false;

        var title = new ReadOnlySpan<char>(titleBuf, titleLen);
        bool titleMatches = title.Contains("EscapeFromTarkov", StringComparison.OrdinalIgnoreCase)
            || title.Contains("Escape from Tarkov", StringComparison.OrdinalIgnoreCase);
        if (!titleMatches)
            return false;

        char* classBuf = stackalloc char[64];
        int classLen = GetClassNameW(hwnd, classBuf, 64);
        if (classLen <= 0)
            return true;
        var cls = new ReadOnlySpan<char>(classBuf, classLen);
        // Exclude browser / explorer / editor windows whose title happens to mention Tarkov
        return cls.Equals("UnityWndClass", StringComparison.OrdinalIgnoreCase)
            || title.Equals("EscapeFromTarkov", StringComparison.OrdinalIgnoreCase);
    }

    internal static unsafe double DetectHealthSilhouette(
        byte* data,
        int rowPitch,
        int width,
        int height,
        uint dxgiFormat,
        double sdrWhiteScale = 1.0)
    {
        if (data == null || width < 320 || height < 240)
            return 0.0;

        int boxH = (int)Math.Round(height * 0.197);
        int boxW = (int)Math.Round(boxH * ((double)PatchW / PatchH));
        if (boxW < PatchW || boxH < PatchH)
            return 0.0;

        float[] rPatch = new float[PatchW * PatchH];
        float[] gPatch = new float[PatchW * PatchH];
        float[] bPatch = new float[PatchW * PatchH];
        float[] gradRgb = new float[GradW * GradH];
        float[] gradChroma = new float[GradW * GradH];

        double bestScore = -1.0;

        foreach (double yf in SearchYFracs)
        {
            int sy = (int)Math.Round(height * yf);
            if (sy + boxH >= height) continue;

            foreach (double xf in SearchXFracs)
            {
                int sx = (int)Math.Round(height * xf);
                if (sx + boxW >= width) continue;

                SamplePatch(data, rowPitch, dxgiFormat, sx, sy, boxW, boxH, rPatch, gPatch, bPatch, (float)(1.0 / Math.Clamp(sdrWhiteScale, 1.0, 12.5)));
                ComputeGradients(rPatch, gPatch, bPatch, gradRgb, gradChroma);

                double s1 = Ncc(gradRgb);
                double s2 = Ncc(gradChroma);
                double s = Math.Max(s1, s2);
                if (s > bestScore)
                    bestScore = s;
            }
        }
        return bestScore;
    }

    internal static unsafe RaidProbeResult DetectRaidState(
        byte* data,
        int rowPitch,
        int width,
        int height,
        uint dxgiFormat,
        double sdrWhiteScale = 1.0)
    {
        double score = DetectHealthSilhouette(data, rowPitch, width, height, dxgiFormat, sdrWhiteScale);
        float invWhiteScale = (float)(1.0 / Math.Clamp(sdrWhiteScale, 1.0, 12.5));
        bool hasOutOfRaidBar = DetectOutOfRaidBottomBar(data, rowPitch, width, height, dxgiFormat, invWhiteScale);
        bool isTopTabMenu = DetectTopTabBarMenu(data, rowPitch, width, height, dxgiFormat, invWhiteScale);
        return new RaidProbeResult(score, isTopTabMenu, hasOutOfRaidBar);
    }

    internal static unsafe RaidProbeResult DetectRaidState(Bitmap bitmap)
    {
        var rect = new Rectangle(0, 0, bitmap.Width, bitmap.Height);
        var locked = bitmap.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            return DetectRaidState((byte*)locked.Scan0, locked.Stride, bitmap.Width, bitmap.Height, 87);
        }
        finally
        {
            bitmap.UnlockBits(locked);
        }
    }

    private static unsafe bool DetectOutOfRaidBottomBar(
        byte* data, int rowPitch, int width, int height, uint dxgiFormat, float invWhiteScale)
    {
        if (data == null || width < 320 || height < 240)
            return false;

        const int buckets = 14;
        const int rows = 5;
        const int colsPerBucket = 10;
        int pillBuckets = 0;
        int darkBuckets = 0;

        for (int b = 0; b < buckets; b++)
        {
            double x0 = 0.02 + b * (0.96 / buckets);
            double x1 = 0.02 + (b + 1) * (0.96 / buckets);
            int brightNeutral = 0;
            float sumLuma = 0f;
            float sumChroma = 0f;
            int total = 0;

            for (int r = 0; r < rows; r++)
            {
                int y = Math.Clamp((int)Math.Round(height * (0.974 + r * 0.005)), 0, height - 1);
                byte* row = data + (nint)y * rowPitch;
                for (int c = 0; c < colsPerBucket; c++)
                {
                    int x = Math.Clamp((int)Math.Round(width * (x0 + (c + 0.5) * (x1 - x0) / colsPerBucket)), 0, width - 1);
                    ReadPixelSrgb(row, x, dxgiFormat, invWhiteScale, out float pr, out float pg, out float pb);
                    float luma = 0.2126f * pr + 0.7152f * pg + 0.0722f * pb;
                    float chroma = MathF.Max(pr, MathF.Max(pg, pb)) - MathF.Min(pr, MathF.Min(pg, pb));
                    if (luma >= 0.58f && chroma <= 0.06f)
                        brightNeutral++;
                    sumLuma += luma;
                    sumChroma += chroma;
                    total++;
                }
            }

            float brightFrac = brightNeutral / (float)total;
            float meanLuma = sumLuma / total;
            float meanChroma = sumChroma / total;
            if (brightFrac >= 0.30f && meanChroma <= 0.06f)
                pillBuckets++;
            else if (meanLuma <= 0.24f && meanChroma <= 0.07f && brightFrac < 0.18f)
                darkBuckets++;
        }

        return pillBuckets is >= 1 and <= 2 && darkBuckets >= 9;
    }

    private static unsafe bool DetectTopTabBarMenu(
        byte* data, int rowPitch, int width, int height, uint dxgiFormat, float invWhiteScale)
    {
        if (data == null || width < 320 || height < 240)
            return false;

        const int buckets = 10;
        const int rows = 5;
        const int colsPerBucket = 10;
        int activeTabBuckets = 0;
        int darkBuckets = 0;

        for (int b = 0; b < buckets; b++)
        {
            double x0 = 0.01 + b * (0.71 / buckets);
            double x1 = 0.01 + (b + 1) * (0.71 / buckets);
            int brightNeutral = 0;
            float sumLuma = 0f;
            int total = 0;

            for (int r = 0; r < rows; r++)
            {
                int y = Math.Clamp((int)Math.Round(height * (0.011 + r * 0.0052)), 0, height - 1);
                byte* row = data + (nint)y * rowPitch;
                for (int c = 0; c < colsPerBucket; c++)
                {
                    int x = Math.Clamp((int)Math.Round(width * (x0 + (c + 0.5) * (x1 - x0) / colsPerBucket)), 0, width - 1);
                    ReadPixelSrgb(row, x, dxgiFormat, invWhiteScale, out float pr, out float pg, out float pb);
                    float luma = 0.2126f * pr + 0.7152f * pg + 0.0722f * pb;
                    float chroma = MathF.Max(pr, MathF.Max(pg, pb)) - MathF.Min(pr, MathF.Min(pg, pb));
                    if (luma >= 0.58f && chroma <= 0.16f)
                        brightNeutral++;
                    sumLuma += luma;
                    total++;
                }
            }

            float brightFrac = brightNeutral / (float)total;
            float meanLuma = sumLuma / total;
            if (brightFrac >= 0.22f)
                activeTabBuckets++;
            else if (meanLuma <= 0.30f && brightFrac < 0.15f)
                darkBuckets++;
        }

        if (activeTabBuckets is < 1 or > 2 || darkBuckets < 6)
            return false;

        // Verify dark header gap between tabs and right-edge BACK button (X: 72%..88%)
        float gapSum = 0f;
        int gapCount = 0;
        for (int r = 0; r < rows; r++)
        {
            int y = Math.Clamp((int)Math.Round(height * (0.011 + r * 0.0052)), 0, height - 1);
            byte* row = data + (nint)y * rowPitch;
            for (int c = 0; c < 12; c++)
            {
                int x = Math.Clamp((int)Math.Round(width * (0.72 + (c + 0.5) * (0.16 / 12.0))), 0, width - 1);
                ReadPixelSrgb(row, x, dxgiFormat, invWhiteScale, out float pr, out float pg, out float pb);
                gapSum += 0.2126f * pr + 0.7152f * pg + 0.0722f * pb;
                gapCount++;
            }
        }
        return (gapSum / gapCount) <= 0.26f;
    }

    private static unsafe void ReadPixelSrgb(
        byte* row, int srcX, uint dxgiFormat, float invWhiteScale, out float r, out float g, out float b)
    {
        switch (dxgiFormat)
        {
            case 28:
            case 29:
                {
                    uint v = *(uint*)(row + srcX * 4);
                    r = (v & 0xFF) / 255f;
                    g = ((v >> 8) & 0xFF) / 255f;
                    b = ((v >> 16) & 0xFF) / 255f;
                    return;
                }
            case 24:
                {
                    uint v = *(uint*)(row + srcX * 4);
                    r = (v & 0x3FF) / 1023f;
                    g = ((v >> 10) & 0x3FF) / 1023f;
                    b = ((v >> 20) & 0x3FF) / 1023f;
                    return;
                }
            case 10:
                {
                    ushort* hp = (ushort*)(row + srcX * 8);
                    r = (float)Mhc2ProfileBuilder.LinearToSrgb((float)BitConverter.UInt16BitsToHalf(hp[0]) * invWhiteScale);
                    g = (float)Mhc2ProfileBuilder.LinearToSrgb((float)BitConverter.UInt16BitsToHalf(hp[1]) * invWhiteScale);
                    b = (float)Mhc2ProfileBuilder.LinearToSrgb((float)BitConverter.UInt16BitsToHalf(hp[2]) * invWhiteScale);
                    return;
                }
            default:
                {
                    uint v = *(uint*)(row + srcX * 4);
                    b = (v & 0xFF) / 255f;
                    g = ((v >> 8) & 0xFF) / 255f;
                    r = ((v >> 16) & 0xFF) / 255f;
                    return;
                }
        }
    }

    internal static unsafe double DetectHealthSilhouette(Bitmap bitmap)
    {
        var rect = new Rectangle(0, 0, bitmap.Width, bitmap.Height);
        var locked = bitmap.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            return DetectHealthSilhouette((byte*)locked.Scan0, locked.Stride, bitmap.Width, bitmap.Height, 87);
        }
        finally
        {
            bitmap.UnlockBits(locked);
        }
    }

    private static unsafe void SamplePatch(
        byte* data,
        int rowPitch,
        uint dxgiFormat,
        int sx,
        int sy,
        int boxW,
        int boxH,
        float[] rOut,
        float[] gOut,
        float[] bOut,
        float invWhiteScale = 1f)
    {
        for (int py = 0; py < PatchH; py++)
        {
            int srcY = sy + (int)((py + 0.5) * boxH / PatchH);
            byte* row = data + (nint)srcY * rowPitch;
            int rowBase = py * PatchW;

            for (int px = 0; px < PatchW; px++)
            {
                int srcX = sx + (int)((px + 0.5) * boxW / PatchW);
                float r, g, b;
                switch (dxgiFormat)
                {
                    case 28:
                    case 29:
                        {
                            uint v = *(uint*)(row + srcX * 4);
                            r = (v & 0xFF) / 255f;
                            g = ((v >> 8) & 0xFF) / 255f;
                            b = ((v >> 16) & 0xFF) / 255f;
                            break;
                        }
                    case 24:
                        {
                            uint v = *(uint*)(row + srcX * 4);
                            r = (v & 0x3FF) / 1023f;
                            g = ((v >> 10) & 0x3FF) / 1023f;
                            b = ((v >> 20) & 0x3FF) / 1023f;
                            break;
                        }
                    case 10:
                        {
                            ushort* hp = (ushort*)(row + srcX * 8);
                            r = (float)Mhc2ProfileBuilder.LinearToSrgb((float)BitConverter.UInt16BitsToHalf(hp[0]) * invWhiteScale);
                            g = (float)Mhc2ProfileBuilder.LinearToSrgb((float)BitConverter.UInt16BitsToHalf(hp[1]) * invWhiteScale);
                            b = (float)Mhc2ProfileBuilder.LinearToSrgb((float)BitConverter.UInt16BitsToHalf(hp[2]) * invWhiteScale);
                            break;
                        }
                    default: // BGRA8
                        {
                            uint v = *(uint*)(row + srcX * 4);
                            b = (v & 0xFF) / 255f;
                            g = ((v >> 8) & 0xFF) / 255f;
                            r = ((v >> 16) & 0xFF) / 255f;
                            break;
                        }
                }
                int idx = rowBase + px;
                rOut[idx] = r;
                gOut[idx] = g;
                bOut[idx] = b;
            }
        }
    }

    private static void ComputeGradients(float[] r, float[] g, float[] b, float[] gradRgb, float[] gradChroma)
    {
        for (int y = 1; y < PatchH - 1; y++)
        {
            int dstRow = (y - 1) * GradW;
            int row = y * PatchW;
            int up = (y - 1) * PatchW;
            int dn = (y + 1) * PatchW;

            for (int x = 1; x < PatchW - 1; x++)
            {
                int l = row + x - 1;
                int ri = row + x + 1;
                int u = up + x;
                int d = dn + x;

                float mr = MathF.Abs(r[ri] - r[l]) + MathF.Abs(r[d] - r[u]);
                float mg = MathF.Abs(g[ri] - g[l]) + MathF.Abs(g[d] - g[u]);
                float mb = MathF.Abs(b[ri] - b[l]) + MathF.Abs(b[d] - b[u]);
                gradRgb[dstRow + (x - 1)] = MathF.Max(mr, MathF.Max(mg, mb));

                // Color-opponent gradients isolate colored HUD (green/yellow/red) even on bright sky/trees
                float c1 = MathF.Abs((g[ri] - r[ri]) - (g[l] - r[l])) + MathF.Abs((g[d] - r[d]) - (g[u] - r[u]));
                float c2 = MathF.Abs((r[ri] - b[ri]) - (r[l] - b[l])) + MathF.Abs((r[d] - b[d]) - (r[u] - b[u]));
                float c3 = MathF.Abs((g[ri] - b[ri]) - (g[l] - b[l])) + MathF.Abs((g[d] - b[d]) - (g[u] - b[u]));
                gradChroma[dstRow + (x - 1)] = MathF.Max(c1, MathF.Max(c2, c3));
            }
        }
    }

    private static double Ncc(float[] values)
    {
        int n = values.Length;
        float sum = 0f;
        for (int i = 0; i < n; i++)
            sum += values[i];
        float mean = sum / n;

        double dot = 0.0;
        double normSq = 0.0;
        for (int i = 0; i < n; i++)
        {
            float v = values[i] - mean;
            normSq += v * v;
            dot += v * (Template[i] - TemplateMean);
        }
        double denom = Math.Sqrt(normSq) * TemplateNorm;
        return denom > 1e-6 ? dot / denom : 0.0;
    }

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern unsafe int GetWindowTextW(nint hwnd, char* text, int maxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern unsafe int GetClassNameW(nint hwnd, char* className, int maxCount);
}
