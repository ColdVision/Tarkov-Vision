using System.Drawing.Drawing2D;
using TarkovVision.Core;

namespace TarkovVision.UI;

internal sealed class RoiEditorControl : Control
{
    private enum DragEdge { None, Top, Bottom, Left, Right }

    private static readonly Lazy<Bitmap?> PreviewBitmap = new(() =>
    {
        try
        {
            using var stream = typeof(RoiEditorControl).Assembly.GetManifestResourceStream("TarkovVision.RoiPreview");
            if (stream is null) return null;
            using var img = Image.FromStream(stream);
            return new Bitmap(img);
        }
        catch
        {
            return null;
        }
    });

    private RoiMargins margins = RoiMargins.Default;
    private DragEdge activeDrag = DragEdge.None;
    private DragEdge hoverEdge = DragEdge.None;
    private readonly Font badgeFont = new("Segoe UI Semibold", 8.5F, FontStyle.Bold);
    private readonly Font tinyFont = new("Segoe UI Semibold", 7.8F, FontStyle.Bold);

    internal event Action<RoiMargins>? MarginsChanged;

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    internal RoiMargins MarginsValue
    {
        get => margins;
        set
        {
            var next = value.Normalized();
            if (Math.Abs(next.Top - margins.Top) < 0.0005
                && Math.Abs(next.Bottom - margins.Bottom) < 0.0005
                && Math.Abs(next.Left - margins.Left) < 0.0005
                && Math.Abs(next.Right - margins.Right) < 0.0005)
                return;
            margins = next;
            Invalidate();
        }
    }

    internal RoiEditorControl()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        BackColor = Theme.SurfaceDeep;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            badgeFont.Dispose();
            tinyFont.Dispose();
        }
        base.Dispose(disposing);
    }

    private RectangleF GetImageRect()
    {
        int pad = 6;
        float availW = Math.Max(10, Width - pad * 2);
        float availH = Math.Max(10, Height - pad * 2);
        const float aspect = 16f / 9f;
        float w = availW;
        float h = w / aspect;
        if (h > availH)
        {
            h = availH;
            w = h * aspect;
        }
        float x = (Width - w) * 0.5f;
        float y = (Height - h) * 0.5f;
        return new RectangleF(x, y, w, h);
    }

    private (RectangleF TopHandle, RectangleF BottomHandle, RectangleF LeftHandle, RectangleF RightHandle) GetHandleRects(RectangleF img)
    {
        float topY = img.Top + (float)(margins.Top * img.Height);
        float botY = img.Bottom - (float)(margins.Bottom * img.Height);
        float leftX = img.Left + (float)(margins.Left * img.Width);
        float rightX = img.Right - (float)(margins.Right * img.Width);

        float midX = (leftX + rightX) * 0.5f;
        float midY = (topY + botY) * 0.5f;

        const float hwH = 56f, hhH = 20f;
        const float hwV = 44f, hhV = 22f;

        float topHandleY = Math.Clamp(topY - hhH * 0.5f, img.Top + 3, img.Bottom - hhH - 3);
        float botHandleY = Math.Clamp(botY - hhH * 0.5f, img.Top + 3, img.Bottom - hhH - 3);
        float leftHandleX = Math.Clamp(leftX - hwV * 0.5f, img.Left + 3, img.Right - hwV - 3);
        float rightHandleX = Math.Clamp(rightX - hwV * 0.5f, img.Left + 3, img.Right - hwV - 3);

        return (
            new RectangleF(Math.Clamp(midX - hwH * 0.5f, img.Left + 6, img.Right - hwH - 6), topHandleY, hwH, hhH),
            new RectangleF(Math.Clamp(midX - hwH * 0.5f, img.Left + 6, img.Right - hwH - 6), botHandleY, hwH, hhH),
            new RectangleF(leftHandleX, Math.Clamp(midY - hhV * 0.5f, img.Top + 6, img.Bottom - hhV - 6), hwV, hhV),
            new RectangleF(rightHandleX, Math.Clamp(midY - hhV * 0.5f, img.Top + 6, img.Bottom - hhV - 6), hwV, hhV)
        );
    }

    private DragEdge HitTestEdge(Point p)
    {
        var img = GetImageRect();
        var (topH, botH, leftH, rightH) = GetHandleRects(img);

        if (RectangleF.Inflate(topH, 4, 4).Contains(p)) return DragEdge.Top;
        if (RectangleF.Inflate(botH, 4, 4).Contains(p)) return DragEdge.Bottom;
        if (RectangleF.Inflate(leftH, 4, 4).Contains(p)) return DragEdge.Left;
        if (RectangleF.Inflate(rightH, 4, 4).Contains(p)) return DragEdge.Right;

        if (!RectangleF.Inflate(img, 10, 10).Contains(p))
            return DragEdge.None;

        float topY = img.Top + (float)(margins.Top * img.Height);
        float botY = img.Bottom - (float)(margins.Bottom * img.Height);
        float leftX = img.Left + (float)(margins.Left * img.Width);
        float rightX = img.Right - (float)(margins.Right * img.Width);

        const float tol = 10f;
        if (Math.Abs(p.Y - topY) <= tol && p.X >= leftX - tol && p.X <= rightX + tol) return DragEdge.Top;
        if (Math.Abs(p.Y - botY) <= tol && p.X >= leftX - tol && p.X <= rightX + tol) return DragEdge.Bottom;
        if (Math.Abs(p.X - leftX) <= tol && p.Y >= topY - tol && p.Y <= botY + tol) return DragEdge.Left;
        if (Math.Abs(p.X - rightX) <= tol && p.Y >= topY - tol && p.Y <= botY + tol) return DragEdge.Right;

        return DragEdge.None;
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;
        var hit = HitTestEdge(e.Location);
        if (hit != DragEdge.None)
        {
            activeDrag = hit;
            Capture = true;
            UpdateFromDrag(e.Location);
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (activeDrag != DragEdge.None)
        {
            UpdateFromDrag(e.Location);
            return;
        }

        var nextHover = HitTestEdge(e.Location);
        if (nextHover != hoverEdge)
        {
            hoverEdge = nextHover;
            Cursor = hoverEdge switch
            {
                DragEdge.Top or DragEdge.Bottom => Cursors.SizeNS,
                DragEdge.Left or DragEdge.Right => Cursors.SizeWE,
                _ => Cursors.Default
            };
            Invalidate();
        }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (activeDrag != DragEdge.None)
        {
            activeDrag = DragEdge.None;
            Capture = false;
            Invalidate();
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (activeDrag == DragEdge.None && hoverEdge != DragEdge.None)
        {
            hoverEdge = DragEdge.None;
            Cursor = Cursors.Default;
            Invalidate();
        }
    }

    private void UpdateFromDrag(Point p)
    {
        var img = GetImageRect();
        double maxSpan = 1.0 - RoiMargins.MinActiveSpan;
        RoiMargins next = margins;

        switch (activeDrag)
        {
            case DragEdge.Top:
                {
                    double raw = (p.Y - img.Top) / img.Height;
                    double snapped = Math.Round(raw * 100.0) / 100.0;
                    double limit = Math.Min(RoiMargins.MaxSingleEdge, maxSpan - margins.Bottom);
                    next = margins with { Top = Math.Clamp(snapped, 0.0, limit) };
                    break;
                }
            case DragEdge.Bottom:
                {
                    double raw = (img.Bottom - p.Y) / img.Height;
                    double snapped = Math.Round(raw * 100.0) / 100.0;
                    double limit = Math.Min(RoiMargins.MaxSingleEdge, maxSpan - margins.Top);
                    next = margins with { Bottom = Math.Clamp(snapped, 0.0, limit) };
                    break;
                }
            case DragEdge.Left:
                {
                    double raw = (p.X - img.Left) / img.Width;
                    double snapped = Math.Round(raw * 100.0) / 100.0;
                    double limit = Math.Min(RoiMargins.MaxSingleEdge, maxSpan - margins.Right);
                    next = margins with { Left = Math.Clamp(snapped, 0.0, limit) };
                    break;
                }
            case DragEdge.Right:
                {
                    double raw = (img.Right - p.X) / img.Width;
                    double snapped = Math.Round(raw * 100.0) / 100.0;
                    double limit = Math.Min(RoiMargins.MaxSingleEdge, maxSpan - margins.Left);
                    next = margins with { Right = Math.Clamp(snapped, 0.0, limit) };
                    break;
                }
        }

        if (next != margins)
        {
            margins = next;
            Invalidate();
            MarginsChanged?.Invoke(margins);
        }
    }

    internal double ComputeActivePercent()
    {
        // Fast exact-grid estimate over 100x100 sample points
        int active = 0;
        const int n = 100;
        for (int y = 0; y < n; y++)
        {
            double yn = (y + 0.5) / n;
            for (int x = 0; x < n; x++)
            {
                double xn = (x + 0.5) / n;
                if (FrameAnalyzer.IsInRoi(xn, yn, RoiMode.TarkovMasked, margins))
                    active++;
            }
        }
        return active * 100.0 / (n * n);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.Clear(Parent?.BackColor ?? Theme.Surface);

        var img = GetImageRect();
        var imgRect = Rectangle.Round(img);

        // Outer subtle frame
        using (var bgBrush = new SolidBrush(Theme.SurfaceDeep))
            g.FillRectangle(bgBrush, Rectangle.Inflate(imgRect, 2, 2));

        var bmp = PreviewBitmap.Value;
        if (bmp is not null)
        {
            g.DrawImage(bmp, img);
        }
        else
        {
            using var fallback = new SolidBrush(Color.FromArgb(24, 28, 34));
            g.FillRectangle(fallback, img);
        }

        var prevClip = g.Clip;
        g.SetClip(img);

        // 1. Always-excluded GRAY HUD zones (health silhouette + stance/watermark)
        var healthRect = new RectangleF(img.Left, img.Top, img.Width * 0.14f, img.Height * 0.28f);
        var stanceRect = new RectangleF(img.Left, img.Top + img.Height * 0.68f, img.Width * 0.24f, img.Height * 0.32f);

        using (var grayFill = new SolidBrush(Color.FromArgb(148, 86, 94, 106)))
        using (var grayHatch = new HatchBrush(HatchStyle.BackwardDiagonal, Color.FromArgb(115, 190, 198, 210), Color.Transparent))
        using (var grayPen = new Pen(Color.FromArgb(220, 175, 184, 196), 1.5f) { DashStyle = DashStyle.Dash })
        {
            g.FillRectangle(grayFill, healthRect);
            g.FillRectangle(grayHatch, healthRect);
            g.DrawRectangle(grayPen, healthRect.X, healthRect.Y, healthRect.Width, healthRect.Height);

            g.FillRectangle(grayFill, stanceRect);
            g.FillRectangle(grayHatch, stanceRect);
            g.DrawRectangle(grayPen, stanceRect.X, stanceRect.Y, stanceRect.Width, stanceRect.Height);
        }

        // 2. Adjustable edge curtains (union region so corners never double-darken)
        float topH = (float)(margins.Top * img.Height);
        float botH = (float)(margins.Bottom * img.Height);
        float leftW = (float)(margins.Left * img.Width);
        float rightW = (float)(margins.Right * img.Width);

        using (var edgeRegion = new Region())
        {
            edgeRegion.MakeEmpty();
            if (topH > 0.5f) edgeRegion.Union(new RectangleF(img.Left, img.Top, img.Width, topH));
            if (botH > 0.5f) edgeRegion.Union(new RectangleF(img.Left, img.Bottom - botH, img.Width, botH));
            if (leftW > 0.5f) edgeRegion.Union(new RectangleF(img.Left, img.Top, leftW, img.Height));
            if (rightW > 0.5f) edgeRegion.Union(new RectangleF(img.Right - rightW, img.Top, rightW, img.Height));

            // Exclude fixed gray zones from crimson tint so they always stay visibly "gray"
            edgeRegion.Exclude(healthRect);
            edgeRegion.Exclude(stanceRect);

            using var redFill = new SolidBrush(Color.FromArgb(115, 224, 52, 62));
            using var redHatch = new HatchBrush(HatchStyle.ForwardDiagonal, Color.FromArgb(80, 255, 118, 124), Color.Transparent);
            g.FillRegion(redFill, edgeRegion);
            g.FillRegion(redHatch, edgeRegion);
        }

        // 3. Draw the 4 adjustable boundary lines
        float topY = img.Top + topH;
        float botY = img.Bottom - botH;
        float leftX = img.Left + leftW;
        float rightX = img.Right - rightW;

        DrawEdgeLine(g, new PointF(leftX, topY), new PointF(rightX, topY), DragEdge.Top);
        DrawEdgeLine(g, new PointF(leftX, botY), new PointF(rightX, botY), DragEdge.Bottom);
        DrawEdgeLine(g, new PointF(leftX, topY), new PointF(leftX, botY), DragEdge.Left);
        DrawEdgeLine(g, new PointF(rightX, topY), new PointF(rightX, botY), DragEdge.Right);

        // 4. Compact badges on the fixed gray HUD zones
        DrawMiniTag(g, Language.Text("HUD · Силуэт", "HUD · Health"), new PointF(healthRect.Left + 6, healthRect.Bottom - 22), Color.FromArgb(170, 180, 194));
        DrawMiniTag(g, Language.Text("HUD · Стойка", "HUD · Stance"), new PointF(stanceRect.Left + 6, stanceRect.Top + 6), Color.FromArgb(170, 180, 194));

        // 5. Draggable handle pills on all 4 edges
        var (topHandle, botHandle, leftHandle, rightHandle) = GetHandleRects(img);
        DrawHandle(g, topHandle, $"{(int)Math.Round(margins.Top * 100)}%", DragEdge.Top);
        DrawHandle(g, botHandle, $"{(int)Math.Round(margins.Bottom * 100)}%", DragEdge.Bottom);
        DrawHandle(g, leftHandle, $"{(int)Math.Round(margins.Left * 100)}%", DragEdge.Left);
        DrawHandle(g, rightHandle, $"{(int)Math.Round(margins.Right * 100)}%", DragEdge.Right);

        g.Clip = prevClip;

        // Crisp outer border
        using var borderPen = new Pen(Theme.Line, 1f);
        g.DrawRectangle(borderPen, imgRect);
    }

    private void DrawEdgeLine(Graphics g, PointF a, PointF b, DragEdge edge)
    {
        bool hot = activeDrag == edge || hoverEdge == edge;
        Color c = hot ? Theme.Accent : Color.FromArgb(235, 255, 82, 92);
        using var pen = new Pen(c, hot ? 2.5f : 1.8f);
        if (!hot) pen.DashStyle = DashStyle.Dash;
        g.DrawLine(pen, a, b);
    }

    private void DrawHandle(Graphics g, RectangleF rect, string label, DragEdge edge)
    {
        bool hot = activeDrag == edge || hoverEdge == edge;
        Color fill = hot ? Theme.Selected : Color.FromArgb(228, 16, 20, 26);
        Color border = hot ? Theme.Accent : Color.FromArgb(235, 255, 86, 96);
        Color textColor = hot ? Theme.Accent : Theme.Text;

        var r = Rectangle.Round(rect);
        Theme.Box(g, r, 7, fill, border);
        TextRenderer.DrawText(g, label, badgeFont, r, textColor,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
    }

    private void DrawMiniTag(Graphics g, string text, PointF pos, Color border)
    {
        var sz = TextRenderer.MeasureText(text, tinyFont, Size.Empty, TextFormatFlags.NoPadding);
        var r = new Rectangle((int)pos.X, (int)pos.Y, sz.Width + 10, sz.Height + 4);
        Theme.Box(g, r, 5, Color.FromArgb(205, 16, 19, 24), border);
        TextRenderer.DrawText(g, text, tinyFont, r, Color.FromArgb(220, 228, 236),
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
    }
}

internal sealed class RoiPanel : Panel
{
    private readonly ToolTip uiTips;
    private readonly Action<RoiMargins> onLiveChanged;
    private readonly Action<RoiMargins> onSave;
    private readonly List<Action> languageUpdates = [];

    private readonly RoiEditorControl editor;
    private readonly Label activeAreaLbl;
    private readonly VisionSlider slTop, slBottom, slLeft, slRight;
    private readonly Label valTop, valBottom, valLeft, valRight;
    private readonly VisionButton defaultBtn, clearBtn, saveBtn;
    private bool syncing;

    internal RoiPanel(ToolTip uiTips, RoiMargins initial, Action<RoiMargins> onLiveChanged, Action<RoiMargins> onSave)
    {
        this.uiTips = uiTips;
        this.onLiveChanged = onLiveChanged;
        this.onSave = onSave;
        Dock = DockStyle.Fill;
        BackColor = Theme.Canvas;
        Padding = new Padding(0, 4, 0, 0);

        var card = new VisionCard { Dock = DockStyle.Fill, Margin = Padding.Empty, Padding = new Padding(16, 12, 16, 12) };
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4 };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 76));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));
        card.Controls.Add(layout);
        Controls.Add(card);

        // --- Row 0: Header + Active Area Badge ---
        var headRow = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 2, Margin = Padding.Empty };
        headRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        headRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        headRow.RowStyles.Add(new RowStyle(SizeType.Absolute, 22));
        headRow.RowStyles.Add(new RowStyle(SizeType.Absolute, 20));

        var heading = new Label
        {
            Dock = DockStyle.Fill,
            Font = new Font("Segoe UI Semibold", 10.5F, FontStyle.Bold),
            ForeColor = Theme.Text,
            TextAlign = ContentAlignment.MiddleLeft
        };
        languageUpdates.Add(() => heading.Text = Language.Text("Зоны исключения анализа", "Analysis Exclusion Zones"));

        var sub = new Label
        {
            Dock = DockStyle.Fill,
            Font = new Font("Segoe UI", 8.5F),
            ForeColor = Theme.Muted,
            TextAlign = ContentAlignment.MiddleLeft
        };
        languageUpdates.Add(() => sub.Text = Language.Text(
            "Тяните границы на скриншоте к центру или до 0% (убрать). Серые зоны HUD исключены всегда.",
            "Drag edges toward the center or back to 0% to remove. Gray HUD zones are always excluded."));

        activeAreaLbl = new Label
        {
            AutoSize = true,
            Anchor = AnchorStyles.Right,
            Font = new Font("Segoe UI Semibold", 9.2F, FontStyle.Bold),
            ForeColor = Theme.Accent,
            Margin = new Padding(8, 2, 0, 0)
        };

        headRow.Controls.Add(heading, 0, 0);
        headRow.Controls.Add(activeAreaLbl, 1, 0);
        headRow.SetRowSpan(activeAreaLbl, 2);
        headRow.Controls.Add(sub, 0, 1);
        layout.Controls.Add(headRow, 0, 0);

        // --- Row 1: Interactive Screenshot Editor ---
        editor = new RoiEditorControl { Dock = DockStyle.Fill, Margin = new Padding(0, 6, 0, 8) };
        editor.MarginsChanged += m =>
        {
            SyncSlidersFrom(m);
            UpdateActiveBadge();
            this.onLiveChanged(m);
        };
        layout.Controls.Add(editor, 0, 1);

        // --- Row 2: 2x2 Fine-Tuning Sliders ---
        var sliderGrid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 6, RowCount = 2, Margin = new Padding(0, 0, 0, 6) };
        sliderGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 74));
        sliderGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        sliderGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 54));
        sliderGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 74));
        sliderGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        sliderGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 48));
        sliderGrid.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        sliderGrid.RowStyles.Add(new RowStyle(SizeType.Percent, 50));

        (slTop, valTop) = AddEdgeSlider(sliderGrid, 0, 0, () => Language.Text("Верх", "Top"));
        (slBottom, valBottom) = AddEdgeSlider(sliderGrid, 3, 0, () => Language.Text("Низ", "Bottom"));
        (slLeft, valLeft) = AddEdgeSlider(sliderGrid, 0, 1, () => Language.Text("Слева", "Left"));
        (slRight, valRight) = AddEdgeSlider(sliderGrid, 3, 1, () => Language.Text("Справа", "Right"));
        layout.Controls.Add(sliderGrid, 0, 2);

        // --- Row 3: Action Buttons ---
        var btnRow = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 4, RowCount = 1, Margin = new Padding(0, 2, 0, 0) };
        btnRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 210));
        btnRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 186));
        btnRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        btnRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 148));
        btnRow.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        defaultBtn = new VisionButton { Dock = DockStyle.Fill, Margin = new Padding(0, 2, 8, 2), Name = "RoiDefaultBtn" };
        languageUpdates.Add(() => defaultBtn.Text = Language.Text("По умолчанию (30 / 10%)", "Defaults (30 / 10%)"));
        defaultBtn.Click += (_, _) => ApplyProgrammatic(RoiMargins.Default);

        clearBtn = new VisionButton { Dock = DockStyle.Fill, Margin = new Padding(0, 2, 8, 2), Name = "RoiClearBtn" };
        languageUpdates.Add(() => clearBtn.Text = Language.Text("Убрать все края (0%)", "Clear All Edges (0%)"));
        clearBtn.Click += (_, _) => ApplyProgrammatic(RoiMargins.Zero);

        saveBtn = new VisionButton(primary: true) { Dock = DockStyle.Fill, Margin = new Padding(0, 2, 0, 2), Name = "RoiSaveBtn" };
        languageUpdates.Add(() => saveBtn.Text = Language.Text("Сохранить", "Save"));
        saveBtn.Click += (_, _) =>
        {
            this.onSave(editor.MarginsValue);
            FlashSaved();
        };

        btnRow.Controls.Add(defaultBtn, 0, 0);
        btnRow.Controls.Add(clearBtn, 1, 0);
        btnRow.Controls.Add(saveBtn, 3, 0);
        layout.Controls.Add(btnRow, 0, 3);

        LoadMargins(initial);
        ApplyLanguage();
    }

    private (VisionSlider Slider, Label ValueLabel) AddEdgeSlider(TableLayoutPanel grid, int colStart, int row, Func<string> getTitle)
    {
        var lbl = new Label
        {
            Dock = DockStyle.Fill,
            ForeColor = Theme.Text,
            Font = new Font("Segoe UI", 9F),
            TextAlign = ContentAlignment.MiddleLeft
        };
        languageUpdates.Add(() => lbl.Text = getTitle());

        var slider = new VisionSlider
        {
            Dock = DockStyle.Fill,
            Minimum = 0,
            Maximum = 45,
            Margin = new Padding(2, 0, 6, 0)
        };
        var val = new Label
        {
            Dock = DockStyle.Fill,
            ForeColor = Theme.Accent,
            Font = new Font("Consolas", 9.5F, FontStyle.Bold),
            TextAlign = ContentAlignment.MiddleRight,
            Padding = new Padding(0, 0, colStart == 0 ? 12 : 0, 0)
        };
        slider.ValueChanged += (_, _) =>
        {
            val.Text = $"{slider.Value}%";
            if (syncing) return;
            var next = new RoiMargins(
                slTop.Value / 100.0,
                slBottom.Value / 100.0,
                slLeft.Value / 100.0,
                slRight.Value / 100.0).Normalized();
            editor.MarginsValue = next;
            SyncSlidersFrom(next);
            UpdateActiveBadge();
            onLiveChanged(next);
        };

        grid.Controls.Add(lbl, colStart, row);
        grid.Controls.Add(slider, colStart + 1, row);
        grid.Controls.Add(val, colStart + 2, row);
        return (slider, val);
    }

    internal void LoadMargins(RoiMargins margins)
    {
        var m = margins.Normalized();
        editor.MarginsValue = m;
        SyncSlidersFrom(m);
        UpdateActiveBadge();
    }

    internal void ApplyLanguage()
    {
        foreach (var fn in languageUpdates)
            fn();
        void Tip(string ru, string en, params Control[] controls) => Theme.SetHelp(uiTips, ru, en, controls);
        Tip("Перетаскивай границы, чтобы исключить края из анализа яркости.", "Drag the edges to exclude parts of the frame from brightness analysis.", editor);
        Tip("Исключает верхнюю часть кадра, например небо или верхние элементы интерфейса.", "Excludes the top of the frame, such as the sky or upper HUD.", slTop, valTop);
        Tip("Исключает нижнюю часть кадра, например нижние элементы интерфейса.", "Excludes the bottom of the frame, such as the lower HUD.", slBottom, valBottom);
        Tip("Исключает полосу слева. Процент считается от ширины кадра.", "Excludes a strip on the left as a percentage of the frame width.", slLeft, valLeft);
        Tip("Исключает полосу справа. Процент считается от ширины кадра.", "Excludes a strip on the right as a percentage of the frame width.", slRight, valRight);
        Tip("Возвращает стандартные отступы: 30% сверху, 10% снизу, 0% по бокам.",
            "Restores the default margins: 30% top, 10% bottom, and 0% on the sides.", defaultBtn);
        Tip("Убирает все отступы, чтобы для анализа использовался весь кадр.",
            "Clears all margins so the entire frame can be analyzed.", clearBtn);
        Tip("Сохраняет текущие границы зоны анализа для следующих запусков.", "Saves the analysis area for future sessions.", saveBtn);
        UpdateActiveBadge();
        editor.Invalidate();
    }

    private void ApplyProgrammatic(RoiMargins target)
    {
        var m = target.Normalized();
        editor.MarginsValue = m;
        SyncSlidersFrom(m);
        UpdateActiveBadge();
        onLiveChanged(m);
    }

    private void SyncSlidersFrom(RoiMargins m)
    {
        syncing = true;
        try
        {
            slTop.Value = Math.Clamp((int)Math.Round(m.Top * 100), 0, 45);
            slBottom.Value = Math.Clamp((int)Math.Round(m.Bottom * 100), 0, 45);
            slLeft.Value = Math.Clamp((int)Math.Round(m.Left * 100), 0, 45);
            slRight.Value = Math.Clamp((int)Math.Round(m.Right * 100), 0, 45);
            valTop.Text = $"{slTop.Value}%";
            valBottom.Text = $"{slBottom.Value}%";
            valLeft.Text = $"{slLeft.Value}%";
            valRight.Text = $"{slRight.Value}%";
        }
        finally
        {
            syncing = false;
        }
    }

    private void UpdateActiveBadge()
    {
        int pct = (int)Math.Round(editor.ComputeActivePercent());
        activeAreaLbl.Text = Language.Text($"Активная зона: {pct}%", $"Active area: {pct}%");
    }

    private async void FlashSaved()
    {
        saveBtn.Text = Language.Text("✓ Сохранено", "✓ Saved");
        await Task.Delay(1200);
        if (!IsDisposed)
            saveBtn.Text = Language.Text("Сохранить", "Save");
    }
}
