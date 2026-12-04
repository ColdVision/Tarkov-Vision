using System.Drawing.Drawing2D;
using TarkovVision.Core;

namespace TarkovVision.UI;

internal sealed class CurveGraphControl : Control
{
    private const int HistBins = 48;
    private const int PointStep = 4;
    private const int PointCount = 256 / PointStep + 1;

    private readonly double[] groupedBins = new double[HistBins];
    private readonly PointF[] capPoints = new PointF[PointCount];
    private readonly PointF[] activePoints = new PointF[PointCount];
    private readonly Font axisFont = new("Segoe UI", 7.5F);
    private readonly Font tagFont = new("Segoe UI", 7.2F, FontStyle.Bold);

    private CurveParams activeCurve = CurveParams.Neutral;
    private CurveParams maxCapCurve = CurveParams.Neutral;
    private double shadowP;
    private double highlightP;
    private int sampleCount;
    private bool hasHistogram;
    private long lastStatsVersion = -1;
    private bool isEnabled = true;

    internal CurveGraphControl()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer
            | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        BackColor = Theme.Surface;
    }

    internal void UpdateState(in CurveParams active, in CurveParams cap, in FrameStats frameStats, bool enabled, long statsVersion = 0)
    {
        if (isEnabled == enabled
            && active.MaxDelta(activeCurve) < 0.0005
            && cap.MaxDelta(maxCapCurve) < 0.0005
            && lastStatsVersion == statsVersion
            && sampleCount == frameStats.SampleCount)
            return;

        activeCurve = active;
        maxCapCurve = cap;
        shadowP = frameStats.ShadowP;
        highlightP = frameStats.HighlightP;
        sampleCount = frameStats.SampleCount;
        lastStatsVersion = statsVersion;
        isEnabled = enabled;

        // Snapshot grouped & normalized histogram bars here so OnPaint never reads a shared Histogram256 array.
        Array.Clear(groupedBins);
        hasHistogram = false;
        if (frameStats.SampleCount > 0 && frameStats.Histogram256 is { Length: 256 } hist)
        {
            double maxBin = 1.0;
            for (int i = 0; i < 256; i++)
            {
                int b = Math.Min(HistBins - 1, i * HistBins / 256);
                groupedBins[b] += hist[i];
            }
            for (int b = 0; b < HistBins; b++)
                if (groupedBins[b] > maxBin) maxBin = groupedBins[b];
            for (int b = 0; b < HistBins; b++)
                groupedBins[b] = Math.Sqrt(groupedBins[b] / maxBin);
            hasHistogram = true;
        }

        Invalidate();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            axisFont.Dispose();
            tagFont.Dispose();
        }
        base.Dispose(disposing);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Parent?.BackColor ?? Theme.Surface);
        g.SmoothingMode = SmoothingMode.AntiAlias;

        int pad = Logical(8);
        var outer = Rectangle.Inflate(ClientRectangle, -1, -1);
        Theme.Box(g, outer, Logical(10), Theme.SurfaceDeep, Theme.Line);

        var plot = new Rectangle(
            outer.Left + Logical(28),
            outer.Top + Logical(16),
            Math.Max(40, outer.Width - Logical(42)),
            Math.Max(40, outer.Height - Logical(38)));

        // Grid lines at 25%, 50%, 75%
        using (var gridPen = new Pen(Color.FromArgb(45, Theme.Line), 1f))
        {
            for (int i = 1; i <= 3; i++)
            {
                float frac = i / 4f;
                float gx = plot.Left + plot.Width * frac;
                float gy = plot.Bottom - plot.Height * frac;
                g.DrawLine(gridPen, gx, plot.Top, gx, plot.Bottom);
                g.DrawLine(gridPen, plot.Left, gy, plot.Right, gy);
            }
        }

        // Histogram bars in background (pre-snapshotted in UpdateState)
        if (hasHistogram)
        {
            using var histBrush = new SolidBrush(Color.FromArgb(46, Theme.Accent));
            float barW = plot.Width / (float)HistBins;
            for (int b = 0; b < HistBins; b++)
            {
                float bh = (float)(groupedBins[b] * plot.Height * 0.42);
                if (bh >= 1f)
                    g.FillRectangle(histBrush, plot.Left + b * barW, plot.Bottom - bh, Math.Max(1f, barW - 1f), bh);
            }
        }

        // Plot border
        using (var borderPen = new Pen(Theme.Line, 1f))
            g.DrawRectangle(borderPen, plot);

        // Diagonal identity reference line (1:1)
        using (var idPen = new Pen(Color.FromArgb(110, Theme.Muted), 1f) { DashStyle = DashStyle.Dash })
            g.DrawLine(idPen, plot.Left, plot.Bottom, plot.Right, plot.Top);

        // Shadow & Highlight percentile markers
        if (sampleCount > 0)
        {
            DrawPercentileLine(g, plot, shadowP, Theme.ShadowMarker, "P20");
            DrawPercentileLine(g, plot, highlightP, Theme.Warning, "P95");
        }

        // Max cap envelope (dashed subtle teal)
        if (!maxCapCurve.IsNearNeutral)
        {
            var capLut = ToneCurve.BuildNormalizedLut(maxCapCurve);
            FillPoints(plot, capLut, capPoints);
            using var capPen = new Pen(Color.FromArgb(90, Theme.Accent), Logical(1.2f)) { DashStyle = DashStyle.Dot };
            g.DrawLines(capPen, capPoints);
        }

        // Active curve
        var curveToDraw = isEnabled ? activeCurve : CurveParams.Neutral;
        var activeLut = ToneCurve.BuildNormalizedLut(curveToDraw);
        FillPoints(plot, activeLut, activePoints);

        // Subtle filled area under curve
        using (var fillPath = new GraphicsPath())
        {
            fillPath.AddLines(activePoints);
            fillPath.AddLine(activePoints[^1], new PointF(plot.Right, plot.Bottom));
            fillPath.AddLine(new PointF(plot.Right, plot.Bottom), new PointF(plot.Left, plot.Bottom));
            fillPath.CloseFigure();
            using var areaBrush = new LinearGradientBrush(plot,
                Color.FromArgb(isEnabled ? 42 : 16, Theme.Accent),
                Color.FromArgb(4, Theme.Accent), LinearGradientMode.Vertical);
            g.FillPath(areaBrush, fillPath);
        }

        using (var curvePen = new Pen(isEnabled ? Theme.Accent : Theme.Muted, Logical(2.3f))
        {
            LineJoin = LineJoin.Round,
            StartCap = LineCap.Round,
            EndCap = LineCap.Round
        })
        {
            g.DrawLines(curvePen, activePoints);
        }

        // Axis labels
        TextRenderer.DrawText(g, "100%", axisFont, new Rectangle(outer.Left + 2, plot.Top - 5, Logical(26), Logical(14)),
            Theme.Muted, TextFormatFlags.Right | TextFormatFlags.NoPrefix);
        TextRenderer.DrawText(g, "0", axisFont, new Rectangle(outer.Left + 2, plot.Bottom - Logical(10), Logical(22), Logical(14)),
            Theme.Muted, TextFormatFlags.Right | TextFormatFlags.NoPrefix);
        TextRenderer.DrawText(g, Language.Text("Вход (кадр)", "Input (screen)"), axisFont,
            new Rectangle(plot.Left, plot.Bottom + Logical(3), plot.Width / 2, Logical(16)),
            Theme.Muted, TextFormatFlags.Left | TextFormatFlags.NoPrefix);

        string badge = isEnabled
            ? $"SL {activeCurve.ShadowLift * 100:0}% · γ {activeCurve.Gamma:0.00} · HR {activeCurve.HighlightRolloff * 100:0}%"
            : Language.Text("Кривая 1:1 (выкл)", "Bypass 1:1 (off)");
        TextRenderer.DrawText(g, badge, axisFont,
            new Rectangle(plot.Left + plot.Width / 3, plot.Bottom + Logical(3), plot.Width * 2 / 3, Logical(16)),
            isEnabled ? Theme.Accent : Theme.Muted, TextFormatFlags.Right | TextFormatFlags.NoPrefix);
        _ = pad;
    }

    private void DrawPercentileLine(Graphics g, Rectangle plot, double normX, Color color, string tag)
    {
        float x = plot.Left + (float)(Math.Clamp(normX, 0.0, 1.0) * plot.Width);
        using var pen = new Pen(Color.FromArgb(145, color), 1f) { DashStyle = DashStyle.Dash };
        g.DrawLine(pen, x, plot.Top, x, plot.Bottom);
        var rect = new Rectangle((int)x - Logical(16), plot.Top + Logical(2), Logical(34), Logical(13));
        TextRenderer.DrawText(g, tag, tagFont, rect, color, TextFormatFlags.HorizontalCenter | TextFormatFlags.NoPrefix);
    }

    private static void FillPoints(Rectangle plot, double[] lut, PointF[] dst)
    {
        int idx = 0;
        for (int i = 0; i < 256; i += PointStep)
        {
            float px = plot.Left + (i / 255f) * plot.Width;
            float py = plot.Bottom - (float)lut[i] * plot.Height;
            dst[idx++] = new PointF(px, py);
        }
        dst[idx] = new PointF(plot.Right, plot.Bottom - (float)lut[255] * plot.Height);
    }

    private int Logical(int number) => (int)Math.Round(number * DeviceDpi / 96.0);
    private float Logical(float number) => (float)(number * DeviceDpi / 96.0);
}
