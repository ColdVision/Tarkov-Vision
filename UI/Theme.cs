using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using TarkovVision.Core;

namespace TarkovVision.UI;

internal static class Theme
{
    internal static void SetHelp(ToolTip tooltip, string ru, string en, params Control[] controls)
    {
        string text = Language.Text(ru, en);
        foreach (var control in controls)
        {
            tooltip.SetToolTip(control, text);
            control.AccessibleDescription = text;
        }
    }

    internal static readonly Color Canvas = Color.FromArgb(0x0A, 0x10, 0x16);
    internal static readonly Color Surface = Color.FromArgb(0x11, 0x1A, 0x23);
    internal static readonly Color SurfaceDeep = Color.FromArgb(0x0C, 0x13, 0x1B);
    internal static readonly Color Field = Color.FromArgb(0x18, 0x25, 0x33);
    internal static readonly Color Text = Color.FromArgb(0xE7, 0xEE, 0xF5);
    internal static readonly Color Muted = Color.FromArgb(0x98, 0xAB, 0xC0);
    internal static readonly Color Line = Color.FromArgb(0x24, 0x33, 0x42);
    internal static readonly Color Accent = Color.FromArgb(0x4F, 0xD1, 0xC0);
    internal static readonly Color AccentInk = Color.FromArgb(0x04, 0x20, 0x1C);
    internal static readonly Color Selected = Color.FromArgb(0x19, 0x34, 0x3A);
    internal static readonly Color Hover = Color.FromArgb(0x1D, 0x2E, 0x3F);
    internal static readonly Color Warning = Color.FromArgb(0xF5, 0xB0, 0x41);
    internal static readonly Color Error = Color.FromArgb(0xFF, 0x80, 0x89);
    internal static readonly Color ShadowMarker = Color.FromArgb(0x5C, 0xAC, 0xEE);

    internal static GraphicsPath Rounded(Rectangle bounds, int radius)
    {
        int d = Math.Min(radius * 2, Math.Min(bounds.Width, bounds.Height));
        var path = new GraphicsPath();
        if (d < 2)
        {
            path.AddRectangle(bounds);
            return path;
        }
        path.AddArc(bounds.Left, bounds.Top, d, d, 180, 90);
        path.AddArc(bounds.Right - d, bounds.Top, d, d, 270, 90);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
        path.AddArc(bounds.Left, bounds.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    internal static void Box(Graphics gfx, Rectangle bounds, int radius, Color fill, Color line)
    {
        if (bounds.Width < 1 || bounds.Height < 1)
            return;
        var previous = gfx.SmoothingMode;
        gfx.SmoothingMode = SmoothingMode.AntiAlias;
        using var path = Rounded(bounds, radius);
        using var brush = new SolidBrush(fill);
        using var pen = new Pen(line);
        gfx.FillPath(brush, path);
        gfx.DrawPath(pen, path);
        gfx.SmoothingMode = previous;
    }

    internal static void DarkTitleBar(Form window)
    {
        int enabled = 1;
        if (DwmSetWindowAttribute(window.Handle, 20, ref enabled, sizeof(int)) != 0)
            DwmSetWindowAttribute(window.Handle, 19, ref enabled, sizeof(int));
        int caption = ColorTranslator.ToWin32(Canvas);
        int ink = ColorTranslator.ToWin32(Text);
        DwmSetWindowAttribute(window.Handle, 35, ref caption, sizeof(int));
        DwmSetWindowAttribute(window.Handle, 36, ref ink, sizeof(int));
    }

    internal static void DarkControl(Control control)
    {
        void Update(object? _, EventArgs __) => SetWindowTheme(control.Handle, "DarkMode_Explorer", null);
        control.HandleCreated += Update;
        if (control.IsHandleCreated)
            Update(null, EventArgs.Empty);
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint window, int attribute, ref int value, int size);
    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
    private static extern int SetWindowTheme(nint window, string? subApp, string? subId);
}

internal sealed class VisionCard : Panel
{
    private readonly Color fillColor;
    private readonly int radius;
    private readonly Color? leftAccent;

    internal VisionCard(Color? fill = null, int cornerRadius = 12, Color? leftAccentBar = null)
    {
        fillColor = fill ?? Theme.Surface;
        radius = cornerRadius;
        leftAccent = leftAccentBar;
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        BackColor = fillColor;
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        e.Graphics.Clear(Parent?.BackColor ?? Theme.Canvas);
        var rect = Rectangle.Inflate(ClientRectangle, -1, -1);
        int r = (int)Math.Round(radius * DeviceDpi / 96.0);
        Theme.Box(e.Graphics, rect, r, BackColor, Theme.Line);
        if (leftAccent is { } barColor && rect.Height > 8)
        {
            int w = Math.Max(2, (int)Math.Round(2.5 * DeviceDpi / 96.0));
            int pad = Math.Max(3, (int)Math.Round(4 * DeviceDpi / 96.0));
            using var b = new SolidBrush(barColor);
            e.Graphics.FillRectangle(b, rect.Left + 1, rect.Top + pad, w, Math.Max(4, rect.Height - pad * 2));
        }
    }
}

internal sealed class ModeBadgePill : Control
{
    private Color dotColor = Theme.Accent;
    private bool active = true;

    internal void SetState(string text, bool isActive, Color? customDot = null)
    {
        Text = text;
        active = isActive;
        dotColor = customDot ?? (isActive ? Theme.Accent : Theme.Muted);
        Invalidate();
    }

    internal ModeBadgePill()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        Font = new Font("Segoe UI Semibold", 8.8F, FontStyle.Bold);
        Height = 26;
        Width = 170;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Parent?.BackColor ?? Theme.Canvas);
        Color fill = active ? Theme.Selected : Theme.Field;
        Color border = active ? Color.FromArgb(0x24, 0x52, 0x4E) : Theme.Line;
        Color ink = active ? Theme.Accent : Theme.Muted;
        int r = (int)Math.Round(7 * DeviceDpi / 96.0);
        var rect = Rectangle.Inflate(ClientRectangle, -1, -1);
        Theme.Box(g, rect, r, fill, border);

        int dot = Math.Max(6, (int)Math.Round(7 * DeviceDpi / 96.0));
        int padL = (int)Math.Round(9 * DeviceDpi / 96.0);
        var prev = g.SmoothingMode;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using (var b = new SolidBrush(dotColor))
            g.FillEllipse(b, rect.Left + padL, rect.Top + (rect.Height - dot) / 2, dot, dot);
        g.SmoothingMode = prev;

        int textX = rect.Left + padL + dot + (int)Math.Round(7 * DeviceDpi / 96.0);
        var textRect = new Rectangle(textX, rect.Top, Math.Max(1, rect.Right - textX - 6), rect.Height);
        TextRenderer.DrawText(g, Text, Font, textRect, ink,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
    }
}

internal enum AppTab
{
    Live = 0,
    Zones = 1,
    Obs = 2
}

internal sealed class SegmentedTabBar : Control
{
    private AppTab selectedTab = AppTab.Live;
    private bool obsActiveDot;
    private int hoverIdx = -1;
    private string liveText = "Адаптация";
    private string zonesText = "Зоны";
    private string obsText = "OBS";

    internal event Action<AppTab>? TabChanged;

    internal AppTab SelectedTab => selectedTab;

    internal void SetLabels(string live, string zones, string obs)
    {
        liveText = live;
        zonesText = zones;
        obsText = obs;
        Invalidate();
    }

    internal void SetSelected(AppTab tab)
    {
        if (selectedTab == tab) return;
        selectedTab = tab;
        Invalidate();
    }

    internal void SetObsDot(bool enabled)
    {
        if (obsActiveDot == enabled) return;
        obsActiveDot = enabled;
        Invalidate();
    }

    internal SegmentedTabBar()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        Font = new Font("Segoe UI Semibold", 8.8F, FontStyle.Bold);
        Cursor = Cursors.Hand;
    }

    private (Rectangle Live, Rectangle Zones, Rectangle Obs) GetSegmentRects()
    {
        var outer = Rectangle.Inflate(ClientRectangle, -1, -1);
        int pad = Math.Max(2, (int)Math.Round(3 * DeviceDpi / 96.0));
        int innerW = Math.Max(3, outer.Width - pad * 2);
        int innerH = Math.Max(1, outer.Height - pad * 2);
        int w0 = (int)Math.Round(innerW * 0.41);
        int w1 = (int)Math.Round(innerW * 0.29);
        int w2 = innerW - w0 - w1;
        return (
            new Rectangle(outer.Left + pad, outer.Top + pad, w0, innerH),
            new Rectangle(outer.Left + pad + w0, outer.Top + pad, w1, innerH),
            new Rectangle(outer.Left + pad + w0 + w1, outer.Top + pad, w2, innerH)
        );
    }

    private int HitSegment(int x)
    {
        var (r0, r1, _) = GetSegmentRects();
        if (x < r0.Right) return 0;
        if (x < r1.Right) return 1;
        return 2;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        int next = HitSegment(e.X);
        if (next != hoverIdx) { hoverIdx = next; Invalidate(); }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (hoverIdx != -1) { hoverIdx = -1; Invalidate(); }
    }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        if (e.Button != MouseButtons.Left) return;
        var next = (AppTab)HitSegment(e.X);
        if (next != selectedTab)
        {
            selectedTab = next;
            Invalidate();
            TabChanged?.Invoke(selectedTab);
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Parent?.BackColor ?? Theme.Canvas);
        var outer = Rectangle.Inflate(ClientRectangle, -1, -1);
        int r = (int)Math.Round(9 * DeviceDpi / 96.0);
        Theme.Box(g, outer, r, Theme.SurfaceDeep, Theme.Line);

        var (liveRect, zonesRect, obsRect) = GetSegmentRects();
        var activeRect = selectedTab switch
        {
            AppTab.Zones => zonesRect,
            AppTab.Obs => obsRect,
            _ => liveRect
        };
        Theme.Box(g, activeRect, Math.Max(4, r - 2), Theme.Selected, Theme.Accent);

        Color liveInk = selectedTab == AppTab.Live ? Theme.Accent : hoverIdx == 0 ? Theme.Text : Theme.Muted;
        Color zonesInk = selectedTab == AppTab.Zones ? Theme.Accent : hoverIdx == 1 ? Theme.Text : Theme.Muted;
        Color obsInk = selectedTab == AppTab.Obs ? Theme.Accent : hoverIdx == 2 ? Theme.Text : Theme.Muted;

        TextRenderer.DrawText(g, liveText, Font, liveRect, liveInk,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
        TextRenderer.DrawText(g, zonesText, Font, zonesRect, zonesInk,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);

        int dot = Math.Max(5, (int)Math.Round(6 * DeviceDpi / 96.0));
        var obsTextRect = new Rectangle(obsRect.Left + 2, obsRect.Top, Math.Max(1, obsRect.Width - dot - 10), obsRect.Height);
        TextRenderer.DrawText(g, obsText, Font, obsTextRect, obsInk,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);

        var prev = g.SmoothingMode;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using (var b = new SolidBrush(obsActiveDot ? Theme.Accent : Theme.Muted))
            g.FillEllipse(b, obsRect.Right - dot - 8, obsRect.Top + (obsRect.Height - dot) / 2, dot, dot);
        g.SmoothingMode = prev;
    }
}

internal sealed class VisionComboBox : ComboBox
{
    private string emptyText = "";

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    internal string EmptyText
    {
        get => emptyText;
        set { emptyText = value; Invalidate(); }
    }

    internal VisionComboBox(string? emptyText = null)
    {
        this.emptyText = emptyText ?? "";
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer
            | ControlStyles.ResizeRedraw, true);
        Cursor = Cursors.Hand;
    }

    protected override void OnSelectedIndexChanged(EventArgs e) { base.OnSelectedIndexChanged(e); Invalidate(); }
    protected override void OnDropDown(EventArgs e) { base.OnDropDown(e); Invalidate(); }
    protected override void OnDropDownClosed(EventArgs e) { base.OnDropDownClosed(e); Invalidate(); }
    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

    protected override void OnPaint(PaintEventArgs e) => DrawClosed(e.Graphics);

    private void DrawClosed(Graphics gfx)
    {
        using var background = new SolidBrush(Parent?.BackColor ?? Theme.Surface);
        gfx.FillRectangle(background, ClientRectangle);
        bool focus = (Focused && ShowFocusCues) || DroppedDown;
        Theme.Box(gfx, Rectangle.Inflate(ClientRectangle, -1, -1), Logical(9), Theme.Field,
            focus ? Theme.Accent : Theme.Line);
        var bounds = new Rectangle(Logical(11), 0, Math.Max(1, Width - Logical(38)), Height);
        string text = GetItemText(SelectedItem) is { Length: > 0 } value ? value : emptyText;
        TextRenderer.DrawText(gfx, text, Font, bounds,
            SelectedItem is null ? Theme.Muted : Theme.Text,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine
            | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        int x = Width - Logical(15), y = Height / 2;
        var smoothing = gfx.SmoothingMode;
        gfx.SmoothingMode = SmoothingMode.AntiAlias;
        using var pen = new Pen(Theme.Muted, Logical(1));
        gfx.DrawLines(pen, [new Point(x - Logical(5), y - Logical(2)), new Point(x, y + Logical(3)), new Point(x + Logical(5), y - Logical(2))]);
        gfx.SmoothingMode = smoothing;
    }

    protected override void WndProc(ref Message message)
    {
        if (message.Msg is 0x317 or 0x318 && message.WParam != 0 && !DroppedDown)
        {
            using var gfx = Graphics.FromHdc(message.WParam);
            DrawClosed(gfx);
            return;
        }
        base.WndProc(ref message);
    }

    private int Logical(int number) => (int)Math.Round(number * DeviceDpi / 96.0);
}

internal sealed class VisionButton : Button
{
    private bool hovered, pressed, active, primaryAccent;
    private readonly bool destructive;

    internal void SetActive(bool value) { active = value; Invalidate(); }
    internal void SetPrimary(bool value) { primaryAccent = value; Invalidate(); }

    internal VisionButton(bool primary = false, bool destructive = false)
    {
        primaryAccent = primary;
        this.destructive = destructive;
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        UseVisualStyleBackColor = false;
        BackColor = Theme.Field;
        ForeColor = Theme.Text;
        Cursor = Cursors.Hand;
        Padding = new Padding(6, 0, 6, 0);
    }

    protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hovered = true; Invalidate(); }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hovered = pressed = false; Invalidate(); }
    protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); pressed = e.Button == MouseButtons.Left; Invalidate(); }
    protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); pressed = false; Invalidate(); }
    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(Parent?.BackColor ?? Theme.Surface);
        bool focus = Focused && ShowFocusCues;
        Color fill = !Enabled ? Theme.Surface
            : primaryAccent
                ? pressed ? Color.FromArgb(0x3C, 0xA9, 0x9E) : hovered ? Color.FromArgb(0x63, 0xDF, 0xCE) : Theme.Accent
                : destructive
                    ? pressed ? Color.FromArgb(0x3B, 0x1D, 0x24) : hovered ? Color.FromArgb(0x31, 0x1A, 0x20) : Color.FromArgb(0x22, 0x16, 0x1C)
                    : pressed || active ? Theme.Selected : hovered ? Theme.Hover : Theme.Field;
        Color border = !Enabled ? Theme.Line
            : destructive ? (hovered || focus ? Theme.Error : Color.FromArgb(0x5E, 0x31, 0x3A))
            : (focus || hovered || primaryAccent || active) ? Theme.Accent : Theme.Line;
        Theme.Box(e.Graphics, Rectangle.Inflate(ClientRectangle, -1, -1),
            (int)Math.Round(9 * DeviceDpi / 96.0), fill, border);
        if (focus && primaryAccent)
            Theme.Box(e.Graphics, Rectangle.Inflate(ClientRectangle, -3, -3),
                (int)Math.Round(7 * DeviceDpi / 96.0), fill, Theme.AccentInk);
        Color ink = !Enabled ? Theme.Muted
            : primaryAccent ? Theme.AccentInk
            : destructive ? Theme.Error
            : active ? Theme.Accent : Theme.Text;
        TextRenderer.DrawText(e.Graphics, Text, Font, Rectangle.Inflate(ClientRectangle, -3, 0), ink,
            TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter | TextFormatFlags.SingleLine
            | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
    }
}

internal sealed class VisionSlider : TrackBar
{
    internal VisionSlider()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer
            | ControlStyles.ResizeRedraw, true);
        AutoSize = false;
        BackColor = Theme.Surface;
    }

    protected override void OnValueChanged(EventArgs e) { base.OnValueChanged(e); Invalidate(); }
    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }
    protected override void OnEnabledChanged(EventArgs e) { base.OnEnabledChanged(e); Invalidate(); }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(Parent?.BackColor ?? BackColor);
        var first = new NativeRect();
        var thumb = new NativeRect();
        SendMessage(Handle, 0x41A, 0, ref first);
        SendMessage(Handle, 0x419, 0, ref thumb);
        int start = first.Left;
        int end = first.Right;
        int center = (thumb.Left + thumb.Right) / 2;
        if (end <= start + 1)
        {
            start = Logical(10);
            end = Width - start;
            double ratio = Maximum > Minimum ? (Value - Minimum) / (double)(Maximum - Minimum) : 0;
            center = start + (int)((end - start) * ratio);
        }
        if (end <= start)
            return;
        center = Math.Clamp(center, start, end);
        int y = Height / 2;
        int h = Logical(5);
        Color activeColor = Enabled ? Theme.Accent : Theme.Muted;
        Theme.Box(e.Graphics, new Rectangle(start, y - h / 2, end - start, h), h / 2, Theme.Line, Theme.Line);
        if (center > start)
            Theme.Box(e.Graphics, new Rectangle(start, y - h / 2, center - start, h), h / 2, activeColor, activeColor);
        int size = Logical(15);
        Theme.Box(e.Graphics, new Rectangle(center - size / 2, y - size / 2, size, size), size / 2, activeColor, Theme.Canvas);
        if (Focused && ShowFocusCues)
            Theme.Box(e.Graphics, new Rectangle(center - size / 2 - Logical(3), y - size / 2 - Logical(3),
                size + Logical(6), size + Logical(6)), size / 2 + Logical(3), Color.Transparent, Theme.Accent);
    }

    private int Logical(int number) => (int)Math.Round(number * DeviceDpi / 96.0);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern nint SendMessage(nint window, int message, nint parameter, ref NativeRect value);
}

internal sealed class GitHubButton : Button
{
    private bool hovered, pressed;

    internal GitHubButton()
    {
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        UseVisualStyleBackColor = false;
        BackColor = Theme.Field;
        ForeColor = Theme.Muted;
        Cursor = Cursors.Hand;
        Name = "GitHubLink";
    }

    protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hovered = true; Invalidate(); }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hovered = pressed = false; Invalidate(); }
    protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); pressed = e.Button == MouseButtons.Left; Invalidate(); }
    protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); pressed = false; Invalidate(); }
    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(Parent?.BackColor ?? Theme.Canvas);
        bool focus = Focused && ShowFocusCues;
        Color fill = pressed ? Theme.Selected : hovered ? Theme.Hover : Theme.Field;
        Color border = (focus || hovered) ? Theme.Accent : Theme.Line;
        Theme.Box(e.Graphics, Rectangle.Inflate(ClientRectangle, -1, -1),
            (int)Math.Round(9 * DeviceDpi / 96.0), fill, border);

        // Crisp vector GitHub Octocat mark centered inside the button
        float iconSize = 17f * DeviceDpi / 96f;
        float cx = Width / 2f;
        float cy = Height / 2f;
        float r = iconSize / 2f;

        var g = e.Graphics;
        var prev = g.SmoothingMode;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        Color ink = hovered ? Theme.Text : Theme.Muted;
        using var brush = new SolidBrush(ink);
        using var cut = new SolidBrush(fill);

        // Outer circle
        g.FillEllipse(brush, cx - r, cy - r, iconSize, iconSize);
        // Inner cat silhouette cutout (head + ears + body + tail)
        using var head = new GraphicsPath();
        float s = iconSize / 24f;
        float ox = cx - 12f * s;
        float oy = cy - 12f * s;
        // Ears
        head.AddPolygon([
            new PointF(ox + 6.8f * s, oy + 9.2f * s),
            new PointF(ox + 7.4f * s, oy + 5.6f * s),
            new PointF(ox + 10.2f * s, oy + 7.3f * s)
        ]);
        head.AddPolygon([
            new PointF(ox + 17.2f * s, oy + 9.2f * s),
            new PointF(ox + 16.6f * s, oy + 5.6f * s),
            new PointF(ox + 13.8f * s, oy + 7.3f * s)
        ]);
        // Head oval
        head.AddEllipse(ox + 6.4f * s, oy + 7.0f * s, 11.2f * s, 8.6f * s);
        // Shoulders/body down to bottom edge
        head.AddRectangle(new RectangleF(ox + 8.9f * s, oy + 14.5f * s, 6.2f * s, 9.6f * s));
        g.FillPath(cut, head);
        // Tail curve
        using var tailPen = new Pen(fill, Math.Max(1.4f, 1.7f * s)) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        g.DrawBezier(tailPen,
            new PointF(ox + 9.2f * s, oy + 18.6f * s),
            new PointF(ox + 6.2f * s, oy + 19.2f * s),
            new PointF(ox + 6.0f * s, oy + 16.8f * s),
            new PointF(ox + 4.4f * s, oy + 16.5f * s));

        g.SmoothingMode = prev;
    }
}

internal sealed class VisionMenuColors : ProfessionalColorTable
{
    internal VisionMenuColors() => UseSystemColors = false;
    public override Color ToolStripDropDownBackground => Theme.Surface;
    public override Color ImageMarginGradientBegin => Theme.Surface;
    public override Color ImageMarginGradientMiddle => Theme.Surface;
    public override Color ImageMarginGradientEnd => Theme.Surface;
    public override Color MenuBorder => Color.FromArgb(0x2D, 0x40, 0x53);
    public override Color MenuItemBorder => Color.Transparent;
    public override Color MenuItemSelected => Theme.Hover;
    public override Color SeparatorDark => Theme.Line;
    public override Color SeparatorLight => Theme.Surface;
    public override Color CheckBackground => Color.Transparent;
    public override Color CheckSelectedBackground => Color.Transparent;
}

internal sealed class VisionMenuRenderer : ToolStripProfessionalRenderer
{
    internal VisionMenuRenderer() : base(new VisionMenuColors()) => RoundedEdges = false;

    protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
    {
        var g = e.Graphics;
        var prev = g.SmoothingMode;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var r = e.ImageRectangle;
        int cx = r.Left + r.Width / 2;
        int cy = r.Top + r.Height / 2;
        using var pen = new Pen(Theme.Accent, 2f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        g.DrawLines(pen, [new Point(cx - 4, cy), new Point(cx - 1, cy + 3), new Point(cx + 5, cy - 3)]);
        g.SmoothingMode = prev;
    }

    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
    {
        if (!e.Item.Enabled)
            e.TextColor = Theme.Muted;
        else if (e.Item.Selected)
            e.TextColor = Theme.Text;
        base.OnRenderItemText(e);
    }
}

internal sealed class VisionToggleSwitch : Control
{
    private bool isChecked;
    private bool hovered;

    internal event EventHandler? CheckedChanged;

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    internal bool Checked
    {
        get => isChecked;
        set
        {
            if (isChecked == value) return;
            isChecked = value;
            Invalidate();
            CheckedChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    internal VisionToggleSwitch()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        Font = new Font("Segoe UI Semibold", 8.8F);
        Cursor = Cursors.Hand;
    }

    protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hovered = true; Invalidate(); }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hovered = false; Invalidate(); }
    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        if (e.Button == MouseButtons.Left)
            Checked = !Checked;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Parent?.BackColor ?? Theme.Surface);
        var prev = g.SmoothingMode;
        g.SmoothingMode = SmoothingMode.AntiAlias;

        float scale = DeviceDpi / 96f;
        int trackW = (int)Math.Round(36 * scale);
        int trackH = (int)Math.Round(20 * scale);
        int pad = (int)Math.Round(3 * scale);
        int trackX = 2;
        int trackY = (Height - trackH) / 2;
        var trackRect = new Rectangle(trackX, trackY, trackW, trackH);

        Color trackFill = isChecked ? Theme.Accent : hovered ? Theme.Hover : Theme.Field;
        Color trackBorder = isChecked ? Theme.Accent : hovered ? Theme.Accent : Theme.Line;
        Theme.Box(g, trackRect, trackH / 2, trackFill, trackBorder);

        int knob = trackH - pad * 2;
        int knobX = isChecked ? trackRect.Right - pad - knob : trackRect.Left + pad;
        int knobY = trackRect.Top + pad;
        using (var knobBrush = new SolidBrush(isChecked ? Color.FromArgb(0x0D, 0x16, 0x18) : Theme.Text))
            g.FillEllipse(knobBrush, knobX, knobY, knob, knob);

        g.SmoothingMode = prev;

        int textX = trackRect.Right + (int)Math.Round(8 * scale);
        var textRect = new Rectangle(textX, 0, Math.Max(1, Width - textX), Height);
        Color ink = isChecked || hovered ? Theme.Text : Theme.Muted;
        TextRenderer.DrawText(g, Text, Font, textRect, ink,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
    }
}
