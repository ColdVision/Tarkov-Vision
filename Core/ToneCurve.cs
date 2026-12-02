namespace TarkovVision.Core;

internal readonly record struct CurveParams(
    double ShadowLift,
    double Gamma,
    double HighlightRolloff,
    double Contrast,
    double BlackAnchor = 0.0,
    double NightGain = 0.0)
{
    internal static readonly CurveParams Neutral = new(0.0, 1.0, 0.0, 0.0, 0.0, 0.0);

    internal bool IsNearNeutral =>
        ShadowLift < 0.002
        && Math.Abs(Gamma - 1.0) < 0.002
        && HighlightRolloff < 0.002
        && Contrast < 0.002
        && BlackAnchor < 0.0005
        && NightGain < 0.002;

    internal static CurveParams Lerp(in CurveParams a, in CurveParams b, double t)
    {
        t = Math.Clamp(t, 0.0, 1.0);
        return new CurveParams(
            a.ShadowLift + (b.ShadowLift - a.ShadowLift) * t,
            a.Gamma + (b.Gamma - a.Gamma) * t,
            a.HighlightRolloff + (b.HighlightRolloff - a.HighlightRolloff) * t,
            a.Contrast + (b.Contrast - a.Contrast) * t,
            a.BlackAnchor + (b.BlackAnchor - a.BlackAnchor) * t,
            a.NightGain + (b.NightGain - a.NightGain) * t);
    }

    internal double MaxDelta(in CurveParams other) => Math.Max(
        Math.Max(
            Math.Max(Math.Abs(ShadowLift - other.ShadowLift), Math.Abs(Gamma - other.Gamma)),
            Math.Max(Math.Abs(HighlightRolloff - other.HighlightRolloff), Math.Abs(Contrast - other.Contrast))),
        Math.Max(Math.Abs(BlackAnchor - other.BlackAnchor) * 10.0, Math.Abs(NightGain - other.NightGain)));
}

internal static class ToneCurve
{
    private static double SoftBlackAnchor(double x, double anchor)
    {
        if (anchor <= 0.0001)
            return x;
        double a = Math.Clamp(anchor, 0.0, 0.075);
        double eps = Math.Max(0.004, a * 0.38);
        static double Softplus(double v, double e) => 0.5 * (v + Math.Sqrt(v * v + e * e));
        double s0 = Softplus(-a, eps);
        double s1 = Softplus(1.0 - a, eps);
        double sx = Softplus(x - a, eps);
        return Math.Clamp((sx - s0) / (s1 - s0), 0.0, 1.0);
    }

    internal static double Evaluate(double x, in CurveParams p)
    {
        x = Math.Clamp(x, 0.0, 1.0);

        // 0) Anti-Haze Black Point Anchor: keeps lifted dark floor crisp & black
        if (p.BlackAnchor > 0.0001)
            x = SoftBlackAnchor(x, p.BlackAnchor);

        // 0.5) Adaptive Night Range Stretch (active only when entire scene is dark & narrow with no bright lights)
        if (p.NightGain > 0.001)
        {
            double g = 1.0 + Math.Clamp(p.NightGain, 0.0, 1.2) * 2.2;
            double stretched = (g * x) / (1.0 + (g - 1.0) * x);
            x = x + (stretched - x) * Math.Exp(-1.6 * x);
        }

        // 1) Localized Shadow Lift (Black Equalizer) keeping f(0) = 0
        if (p.ShadowLift > 0.0001)
        {
            double alpha = Math.Clamp(p.ShadowLift, 0.0, 1.5) * 5.8;
            double toe = ((1.0 + alpha) * x) / (1.0 + alpha * x);
            double weight = Math.Exp(-3.2 * x);
            x = x + (toe - x) * weight;
        }

        // 2) Midtone Gamma Lift
        if (p.Gamma > 1.0001)
        {
            x = Math.Pow(Math.Clamp(x, 0.0, 1.0), 1.0 / p.Gamma);
        }
        else if (p.Gamma < 0.9999)
        {
            double safeGamma = Math.Max(0.25, p.Gamma);
            x = Math.Pow(Math.Clamp(x, 0.0, 1.0), 1.0 / safeGamma);
        }

        // 3) Asymmetric S-curve contrast: full depth in shadows, gentler upper half so lamp halos don't bloom
        if (p.Contrast > 0.0001)
        {
            double ct = Math.Clamp(p.Contrast, 0.0, 0.65);
            double kDark = 1.0 + ct * 1.30;
            double kLight = 1.0 + ct * 0.48;
            const double pivot = 0.36;
            x = x <= pivot
                ? pivot * Math.Pow(x / pivot, kDark)
                : 1.0 - (1.0 - pivot) * Math.Pow((1.0 - x) / (1.0 - pivot), kLight);
        }

        // 4) Soft-knee Highlight Roll-off to tame blinding lamps, flashlights, and bright windows
        if (p.HighlightRolloff > 0.0001)
        {
            double hr = Math.Clamp(p.HighlightRolloff, 0.0, 1.0);
            double knee = 0.68 - 0.22 * hr;
            double ceiling = 1.0 - 0.18 * hr;
            if (x > knee)
            {
                double t = (x - knee) / (1.0 - knee);
                double r = (ceiling - knee) / (1.0 - knee);
                double b = Math.Max(0.0, (1.0 / r) - 1.0);
                x = knee + (1.0 - knee) * (t / (1.0 + b * t));
            }
        }

        return Math.Clamp(x, 0.0, 1.0);
    }

    internal static double[] BuildNormalizedLut(in CurveParams p)
    {
        var lut = new double[256];
        double prev = 0.0;
        for (int i = 0; i < 256; i++)
        {
            double val = Evaluate(i / 255.0, p);
            if (val < prev) val = prev;
            lut[i] = val;
            prev = val;
        }
        return lut;
    }

    internal static byte[] BuildByteLut(in CurveParams p)
    {
        var norm = BuildNormalizedLut(p);
        var lut = new byte[256];
        for (int i = 0; i < 256; i++)
            lut[i] = (byte)Math.Clamp((int)Math.Round(norm[i] * 255.0), 0, 255);
        return lut;
    }

    internal static ushort[] BuildRamp(ushort[] baseline, in CurveParams p)
    {
        if (p.IsNearNeutral)
            return (ushort[])baseline.Clone();

        var norm = BuildNormalizedLut(p);
        var result = new ushort[768];
        for (int i = 0; i < 256; i++)
        {
            double position = norm[i] * 255.0;
            int left = (int)position;
            int right = Math.Min(left + 1, 255);
            double frac = position - left;
            for (int ch = 0; ch < 768; ch += 256)
            {
                int v = (int)Math.Round(baseline[ch + left] + (baseline[ch + right] - baseline[ch + left]) * frac);
                result[ch + i] = (ushort)Math.Clamp(v, 0, ushort.MaxValue);
            }
        }
        return result;
    }
}
