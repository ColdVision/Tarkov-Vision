using System.Diagnostics;
using TarkovVision.Core;

namespace TarkovVision.UI;

internal sealed class ObsPanel : Panel
{
    private readonly ToolTip uiTips;
    private readonly TextBox portInput = new() { MaxLength = 5, BorderStyle = BorderStyle.None, TextAlign = HorizontalAlignment.Center };
    private readonly TextBox passwordInput = new() { UseSystemPasswordChar = true, BorderStyle = BorderStyle.None };
    private readonly VisionComboBox sourceCombo = new() { DropDownStyle = ComboBoxStyle.DropDownList, DrawMode = DrawMode.OwnerDrawFixed, ItemHeight = 26 };
    private readonly VisionButton obsToggleBtn = new(primary: true) { Dock = DockStyle.Fill, Name = "ObsSyncToggle" };
    private readonly VisionButton connectBtn = new() { Height = 32, Anchor = AnchorStyles.Left | AnchorStyles.Right };
    private readonly VisionButton saveBtn = new() { Dock = DockStyle.Fill };

    private readonly VisionButton copyFromLiveBtn = new() { Height = 30, Anchor = AnchorStyles.Left | AnchorStyles.Right, Name = "ObsCopyFromLive" };
    private readonly VisionButton screenshotBtn = new() { Dock = DockStyle.Fill, Name = "ObsScreenshot" };
    private readonly VisionButton openFolderBtn = new() { Dock = DockStyle.Fill };

    private readonly VisionSlider slShadowLift, slGamma, slRolloff, slContrast, slTargetShadow, slVibrance;
    private readonly Label lblShadowLift, lblGamma, lblRolloff, lblContrast, lblTargetShadow, lblVibrance;

    private readonly Label leftTitle = MakeHeading();
    private readonly Label rightTitle = MakeHeading();
    private readonly Label secCurveLabel = MakeSectionLabel();
    private readonly Label portLabel = MakeSectionLabel();
    private readonly Label passwordLabel = MakeSectionLabel();
    private readonly Label sourceLabel = MakeSectionLabel();
    private readonly Label infoFilterLabel = new() { Dock = DockStyle.Top, Height = 22, ForeColor = Theme.Accent, Font = new Font("Segoe UI Semibold", 8.8F), BackColor = Theme.SurfaceDeep };
    private readonly Label infoHdrLabel = new() { Dock = DockStyle.Top, Height = 22, ForeColor = Theme.Text, Font = new Font("Segoe UI", 8.5F), BackColor = Theme.SurfaceDeep };
    private readonly Label statusLabel = new() { Dock = DockStyle.Fill, TextAlign = ContentAlignment.TopLeft, BackColor = Theme.SurfaceDeep };

    private readonly Action<ObsSettings> onCommit;
    private readonly Action<ObsCurveSettings> onCurveChanged;
    private readonly Func<VisionPreset> getLivePreset;
    private readonly Func<ObsSettings, Task<string>> onTakeScreenshot;
    private readonly System.Windows.Forms.Timer curveDebounce = new() { Interval = 80 };
    private bool obsEnabled, hasCustomStatus, loading;

    internal static string ScreenshotFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "TarkovVision");

    internal ObsPanel(
        ToolTip uiTips,
        ObsSettings initial,
        Action<ObsSettings> onCommit,
        Action<ObsCurveSettings> onCurveChanged,
        Func<VisionPreset> getLivePreset,
        Func<ObsSettings, Task<string>> onTakeScreenshot)
    {
        this.uiTips = uiTips;
        this.onCommit = onCommit;
        this.onCurveChanged = onCurveChanged;
        this.getLivePreset = getLivePreset;
        this.onTakeScreenshot = onTakeScreenshot;

        curveDebounce.Tick += (_, _) =>
        {
            curveDebounce.Stop();
            this.onCurveChanged(ReadCurve());
        };

        Dock = DockStyle.Fill;
        BackColor = Theme.Canvas;
        Visible = false;

        var columns = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = Padding.Empty };
        columns.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 420));
        columns.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        columns.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        Controls.Add(columns);

        // --- Left Card: WebSocket Connection (matching mockup) ---
        var leftCard = new VisionCard { Dock = DockStyle.Fill, Margin = new Padding(0, 6, 12, 0), Padding = new Padding(16, 14, 16, 14) };
        var leftGrid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 5 };
        leftGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        leftGrid.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
        leftGrid.RowStyles.Add(new RowStyle(SizeType.Absolute, 60));
        leftGrid.RowStyles.Add(new RowStyle(SizeType.Absolute, 60));
        leftGrid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        leftGrid.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));
        leftCard.Controls.Add(leftGrid);
        columns.Controls.Add(leftCard, 0, 0);

        leftGrid.Controls.Add(leftTitle, 0, 0);

        // Row 1: Source (left) + Port (right, clean dark textbox)
        var sourcePortRow = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 2, Margin = new Padding(0, 4, 0, 0) };
        sourcePortRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        sourcePortRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 96));
        sourcePortRow.RowStyles.Add(new RowStyle(SizeType.Absolute, 18));
        sourcePortRow.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));

        portLabel.Padding = new Padding(8, 0, 0, 2);
        sourceCombo.BackColor = Theme.Field;
        sourceCombo.ForeColor = Theme.Text;
        sourceCombo.FlatStyle = FlatStyle.Flat;
        sourceCombo.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        sourceCombo.Margin = new Padding(0, 2, 0, 2);
        sourceCombo.DrawItem += DrawSourceItem;
        Theme.DarkControl(sourceCombo);

        portInput.ForeColor = Theme.Text;
        portInput.BackColor = Theme.Field;
        portInput.KeyPress += (_, e) => { if (!char.IsControl(e.KeyChar) && !char.IsDigit(e.KeyChar)) e.Handled = true; };
        var portFrame = new InputFrame(portInput) { Margin = new Padding(8, 2, 0, 2), Height = 32, Anchor = AnchorStyles.Left | AnchorStyles.Right };

        sourcePortRow.Controls.Add(sourceLabel, 0, 0);
        sourcePortRow.Controls.Add(portLabel, 1, 0);
        sourcePortRow.Controls.Add(sourceCombo, 0, 1);
        sourcePortRow.Controls.Add(portFrame, 1, 1);
        leftGrid.Controls.Add(sourcePortRow, 0, 1);

        // Row 2: Password (left) + Find Sources button (right)
        var passConnectRow = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 2, Margin = new Padding(0, 4, 0, 0) };
        passConnectRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        passConnectRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 138));
        passConnectRow.RowStyles.Add(new RowStyle(SizeType.Absolute, 18));
        passConnectRow.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));

        passwordInput.ForeColor = Theme.Text;
        passwordInput.BackColor = Theme.Field;
        var passFrame = new InputFrame(passwordInput) { Margin = new Padding(0, 2, 0, 2), Height = 32, Anchor = AnchorStyles.Left | AnchorStyles.Right };
        connectBtn.Margin = new Padding(8, 2, 0, 2);

        passConnectRow.Controls.Add(passwordLabel, 0, 0);
        passConnectRow.Controls.Add(passFrame, 0, 1);
        passConnectRow.Controls.Add(connectBtn, 1, 1);
        leftGrid.Controls.Add(passConnectRow, 0, 2);

        // Row 3: Deep Info & Live Status Well
        var infoWell = new VisionCard(Theme.SurfaceDeep, cornerRadius: 10)
        {
            Dock = DockStyle.Fill,
            Margin = new Padding(0, 10, 0, 10),
            Padding = new Padding(12, 12, 12, 12)
        };
        statusLabel.ForeColor = Theme.Muted;
        statusLabel.Padding = new Padding(0, 10, 0, 0);
        infoWell.Controls.Add(statusLabel);
        infoWell.Controls.Add(infoHdrLabel);
        infoWell.Controls.Add(infoFilterLabel);
        leftGrid.Controls.Add(infoWell, 0, 3);

        obsToggleBtn.Margin = new Padding(0, 2, 0, 0);
        leftGrid.Controls.Add(obsToggleBtn, 0, 4);

        // --- Right Card: Viewer Curve (OBS) + Compact Sliders + Screenshot / Folder / Save ---
        var rightCard = new VisionCard { Dock = DockStyle.Fill, Margin = new Padding(0, 6, 0, 0), Padding = new Padding(16, 14, 16, 14) };
        var rightGrid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4 };
        rightGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        rightGrid.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));
        rightGrid.RowStyles.Add(new RowStyle(SizeType.Absolute, 22));
        rightGrid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        rightGrid.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));
        rightCard.Controls.Add(rightGrid);
        columns.Controls.Add(rightCard, 1, 0);

        var rightHeader = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = Padding.Empty };
        rightHeader.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        rightHeader.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 194));
        copyFromLiveBtn.Margin = new Padding(8, 2, 0, 2);
        rightHeader.Controls.Add(rightTitle, 0, 0);
        rightHeader.Controls.Add(copyFromLiveBtn, 1, 0);
        rightGrid.Controls.Add(rightHeader, 0, 0);

        rightGrid.Controls.Add(secCurveLabel, 0, 1);

        var sliders = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 7, Margin = new Padding(0, 2, 0, 8) };
        sliders.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 180));
        sliders.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        sliders.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 62));
        for (int r = 0; r < 6; r++)
            sliders.RowStyles.Add(new RowStyle(SizeType.Absolute, 44));
        sliders.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        (lblShadowLift, slShadowLift) = AddSliderRow(sliders, 0, 0, 100, v => $"{v}%");
        (lblGamma, slGamma) = AddSliderRow(sliders, 1, 100, 180, v => $"{v / 100.0:0.00}");
        (lblRolloff, slRolloff) = AddSliderRow(sliders, 2, 0, 100, v => $"{v}%");
        (lblContrast, slContrast) = AddSliderRow(sliders, 3, 0, 50, v => $"{v}%");
        (lblTargetShadow, slTargetShadow) = AddSliderRow(sliders, 4, 8, 28, v => $"{v}%");
        (lblVibrance, slVibrance) = AddSliderRow(sliders, 5, 0, 100, v => $"{v}%");
        rightGrid.Controls.Add(sliders, 0, 2);

        var shotRow = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1, Margin = new Padding(0, 2, 0, 0) };
        shotRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 40));
        shotRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 22));
        shotRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 38));
        screenshotBtn.Margin = new Padding(0, 2, 4, 0);
        openFolderBtn.Margin = new Padding(4, 2, 4, 0);
        saveBtn.Margin = new Padding(4, 2, 0, 0);
        saveBtn.SetActive(true);
        shotRow.Controls.Add(screenshotBtn, 0, 0);
        shotRow.Controls.Add(openFolderBtn, 1, 0);
        shotRow.Controls.Add(saveBtn, 2, 0);
        rightGrid.Controls.Add(shotRow, 0, 3);

        // Load initial settings
        loading = true;
        portInput.Text = Math.Clamp(initial.Port, 1, 65535).ToString();
        passwordInput.Text = initial.Password;
        obsEnabled = initial.Enabled;
        if (!string.IsNullOrWhiteSpace(initial.Source))
        {
            sourceCombo.Items.Add(initial.Source);
            sourceCombo.SelectedIndex = 0;
        }
        LoadCurveSliders(initial.EffectiveCurve);
        loading = false;

        copyFromLiveBtn.Click += (_, _) => CopyFromLive();
        connectBtn.Click += async (_, _) => await RefreshSourcesAsync();
        obsToggleBtn.Click += (_, _) =>
        {
            if (!obsEnabled && string.IsNullOrWhiteSpace(sourceCombo.SelectedItem as string))
            {
                SetStatus(Language.Text("Сначала выбери источник или сцену OBS.", "Select an OBS source or scene first."), error: true);
                return;
            }
            obsEnabled = !obsEnabled;
            UpdateToggleVisual();
            CommitSettings(silentWhenInvalid: false);
        };
        saveBtn.Click += (_, _) =>
        {
            CommitSettings(silentWhenInvalid: false);
            saveBtn.Text = Language.Text("✓ Сохранено", "✓ Saved");
            var flash = new System.Windows.Forms.Timer { Interval = 1200 };
            flash.Tick += (_, _) =>
            {
                flash.Stop();
                flash.Dispose();
                if (!IsDisposed)
                    saveBtn.Text = Language.Text("Сохранить", "Save");
            };
            flash.Start();
        };
        screenshotBtn.Click += async (_, _) => await CaptureScreenshotAsync();
        openFolderBtn.Click += (_, _) => OpenScreenshotFolder();

        ApplyLanguage();
    }

    private void UpdateToggleVisual()
    {
        obsToggleBtn.SetPrimary(obsEnabled);
        obsToggleBtn.Text = obsEnabled
            ? Language.Text("OBS-синхро: ВКЛ", "OBS Sync: ON")
            : Language.Text("OBS-синхро: ВЫКЛ", "OBS Sync: OFF");
    }

    internal void ApplyLanguage()
    {
        leftTitle.Text = Language.Text("Подключение OBS WebSocket 5", "OBS WebSocket 5 Connection");
        rightTitle.Text = Language.Text("Отдельная кривая для зрителей (OBS)", "Viewer Curve (OBS)");
        secCurveLabel.Text = Language.Text("КРИВАЯ ТОНА И ЦВЕТ OBS", "OBS TONE CURVE & COLOR");
        portLabel.Text = Language.Text("ПОРТ", "PORT");
        passwordLabel.Text = Language.Text("ПАРОЛЬ WEBSOCKET", "WEBSOCKET PASSWORD");
        sourceLabel.Text = Language.Text("ИСТОЧНИК OBS", "OBS SOURCE");
        sourceCombo.EmptyText = Language.Text("Выбрать источник", "Select a source");
        connectBtn.Text = Language.Text("Найти источники", "Find Sources");
        saveBtn.Text = Language.Text("Сохранить", "Save");
        infoFilterLabel.Text = Language.Text("Фильтр в OBS: TarkovVision · LUT (3D PNG)", "OBS Filter: TarkovVision · LUT (3D PNG)");
        infoHdrLabel.Text = Language.Text("HDR: Захват игры · Force SDR · Rec. 709", "HDR: Game Capture · Force SDR · Rec. 709");
        UpdateToggleVisual();

        copyFromLiveBtn.Text = Language.Text("Скопировать с монитора", "Copy from Live");
        lblShadowLift.Text = Language.Text("Макс. подъём теней", "Max Shadow Lift");
        lblGamma.Text = Language.Text("Макс. гамма", "Max Gamma");
        lblRolloff.Text = Language.Text("Макс. срез светов", "Max Highlight Roll-off");
        lblContrast.Text = Language.Text("Контраст теней", "Shadow Contrast");
        lblTargetShadow.Text = Language.Text("Целевые тени (P20)", "Target Shadows (P20)");
        lblVibrance.Text = Language.Text("Насыщенность OBS", "OBS Saturation");

        screenshotBtn.Text = Language.Text("Скриншот OBS", "OBS Screenshot");
        openFolderBtn.Text = Language.Text("Папка", "Folder");

        void Tip(string ru, string en, params Control[] controls) => Theme.SetHelp(uiTips, ru, en, controls);
        Tip("Порт сервера WebSocket в OBS. Обычно это 4455.", "OBS WebSocket server port. The default is 4455.", portInput, portLabel);
        Tip("Пароль из настроек WebSocket в OBS. Оставь пустым, если проверка пароля выключена.",
            "Enter the password from OBS WebSocket settings. Leave it blank if authentication is disabled.", passwordInput, passwordLabel);
        Tip("Выбирает источник или сцену OBS, к которой будет применяться фильтр.", "Selects the OBS source or scene the filter will adjust.", sourceCombo, sourceLabel);
        Tip("Подключается к OBS и загружает список источников и сцен.", "Connects to OBS and lists its sources and scenes.", connectBtn);
        Tip("Сохраняет параметры подключения и выбранный источник OBS.", "Saves the connection settings and selected OBS source.", saveBtn);
        Tip("Включает или выключает коррекцию для выбранного источника OBS.", "Enables or disables correction for the selected OBS source.", obsToggleBtn);
        Tip("Переносит параметры активного пресета монитора в настройки OBS.", "Copies the active monitor preset settings to OBS.", copyFromLiveBtn);
        Tip("Задаёт предел осветления теней в картинке для зрителей.", "Limits how much dark areas can brighten in the viewer output.", slShadowLift, lblShadowLift);
        Tip("Задаёт, насколько сильно могут осветляться средние тона в OBS.", "Sets the maximum midtone brightening in OBS.", slGamma, lblGamma);
        Tip("Задаёт предел приглушения самых ярких участков в OBS.", "Limits how much the brightest areas can be softened in OBS.", slRolloff, lblRolloff);
        Tip("Усиливает различие между тёмными оттенками в OBS.", "Increases separation between dark tones in OBS.", slContrast, lblContrast);
        Tip("Чем выше цель, тем активнее кривая OBS осветляет тёмные сцены.", "Higher targets lift dark scenes more aggressively in OBS.", slTargetShadow, lblTargetShadow);
        Tip("Меняет насыщенность для зрителей. 50% оставляет её без изменений.", "Adjusts color saturation for viewers. 50% leaves it unchanged.", slVibrance, lblVibrance);
        Tip("Сохраняет текущий кадр выбранного источника OBS в PNG.", "Saves the current frame of the selected OBS source as a PNG.", screenshotBtn);
        Tip("Открывает папку со скриншотами OBS.", "Opens the OBS screenshot folder.", openFolderBtn);

        if (!hasCustomStatus)
            statusLabel.Text = Language.Text(
                "В OBS включи WebSocket (Инструменты → Настройки сервера WebSocket), нажми «Найти источники» и включи OBS-синхро.",
                "Enable WebSocket in OBS (Tools → WebSocket Server Settings), click 'Find Sources', and turn on OBS Sync.");
    }

    internal void SetStatus(string message, bool error = false)
    {
        hasCustomStatus = true;
        statusLabel.ForeColor = error ? Theme.Error : Theme.Muted;
        statusLabel.Text = message;
    }

    private void LoadCurveSliders(ObsCurveSettings curve)
    {
        slShadowLift.Value = Math.Clamp(curve.MaxShadowLift, 0, 100);
        slGamma.Value = Math.Clamp(curve.MaxGamma, 100, 180);
        slRolloff.Value = Math.Clamp(curve.MaxHighlightRolloff, 0, 100);
        slContrast.Value = Math.Clamp(curve.Contrast, 0, 50);
        slTargetShadow.Value = Math.Clamp(curve.TargetShadow, 8, 28);
        slVibrance.Value = Math.Clamp(curve.Vibrance, 0, 100);
    }

    private void CopyFromLive()
    {
        var live = getLivePreset();
        loading = true;
        try
        {
            LoadCurveSliders(ObsCurveSettings.FromPreset(live));
        }
        finally
        {
            loading = false;
        }
        curveDebounce.Stop();
        onCurveChanged(ReadCurve());
        SetStatus(Language.Text(
            "Настройки графики скопированы из вкладки «Адаптация».",
            "Graphics settings copied from the Live tab."));
    }

    private ObsCurveSettings ReadCurve() => new(
        slShadowLift.Value,
        slGamma.Value,
        slRolloff.Value,
        slContrast.Value,
        slTargetShadow.Value,
        slVibrance.Value);

    private ObsSettings ReadDraft() => new(
        int.TryParse(portInput.Text.Trim(), out int p) ? Math.Clamp(p, 1, 65535) : 4455,
        passwordInput.Text,
        sourceCombo.SelectedItem as string ?? "",
        obsEnabled,
        ReadCurve());

    private void CommitSettings(bool silentWhenInvalid = false)
    {
        try
        {
            var draft = ReadDraft();
            if (draft.Enabled && string.IsNullOrWhiteSpace(draft.Source))
            {
                if (silentWhenInvalid) return;
                throw new InvalidOperationException(Language.Text(
                    "Сначала выбери источник или сцену OBS.",
                    "Select an OBS source or scene first."));
            }
            onCommit(draft);
        }
        catch (Exception ex)
        {
            if (!silentWhenInvalid)
                SetStatus(ex.Message, error: true);
        }
    }

    private (Label Title, VisionSlider Slider) AddSliderRow(
        TableLayoutPanel parent, int row, int min, int max, Func<int, string> format)
    {
        var title = MakeRowLabel();
        var slider = new VisionSlider
        {
            Minimum = min,
            Maximum = max,
            Value = min,
            Height = 30,
            Anchor = AnchorStyles.Left | AnchorStyles.Right,
            TickStyle = TickStyle.None,
            BackColor = Theme.Surface
        };
        var badge = new Label
        {
            Dock = DockStyle.Fill,
            ForeColor = Theme.Accent,
            Font = new Font("Segoe UI Semibold", 9.5F),
            TextAlign = ContentAlignment.MiddleRight,
            Text = format(min)
        };
        slider.ValueChanged += (_, _) =>
        {
            badge.Text = format(slider.Value);
            if (!loading)
            {
                curveDebounce.Stop();
                curveDebounce.Start();
            }
        };
        parent.Controls.Add(title, 0, row);
        parent.Controls.Add(slider, 1, row);
        parent.Controls.Add(badge, 2, row);
        return (title, slider);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            curveDebounce.Dispose();
        base.Dispose(disposing);
    }

    private async Task RefreshSourcesAsync()
    {
        connectBtn.Enabled = saveBtn.Enabled = false;
        SetStatus(Language.Text("Подключение к OBS…", "Connecting to OBS…"));
        try
        {
            var draft = ReadDraft();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var conn = await ObsConnection.ConnectAsync(draft, timeout.Token);
            var list = await conn.SourcesAsync(timeout.Token);
            if (IsDisposed) return;

            sourceCombo.Items.Clear();
            foreach (string item in list)
                sourceCombo.Items.Add(item);
            int idx = Array.IndexOf(list, draft.Source);
            if (idx >= 0)
                sourceCombo.SelectedIndex = idx;
            else if (list.Length > 0)
                sourceCombo.SelectedIndex = 0;

            SetStatus(list.Length == 0
                ? Language.Text("OBS подключён, но источников пока нет.", "Connected to OBS, no sources found.")
                : Language.Text($"OBS подключён · найдено источников: {list.Length}.", $"Connected to OBS · found {list.Length} sources."));
        }
        catch (Exception ex)
        {
            if (!IsDisposed)
                SetStatus(ObsErrors.Message(ex), error: true);
        }
        finally
        {
            if (!IsDisposed)
                connectBtn.Enabled = saveBtn.Enabled = true;
        }
    }

    private async Task CaptureScreenshotAsync()
    {
        var draft = ReadDraft();
        if (string.IsNullOrWhiteSpace(draft.Source))
        {
            SetStatus(Language.Text("Сначала выбери источник OBS.", "Select an OBS source first."), error: true);
            return;
        }
        screenshotBtn.Enabled = false;
        try
        {
            string savedPath = await onTakeScreenshot(draft);
            if (!IsDisposed)
                SetStatus(Language.Text(
                    $"Скриншот сохранён: {Path.GetFileName(savedPath)}",
                    $"Screenshot saved: {Path.GetFileName(savedPath)}"));
        }
        catch (Exception ex)
        {
            if (!IsDisposed)
                SetStatus(ObsErrors.Message(ex), error: true);
        }
        finally
        {
            if (!IsDisposed)
                screenshotBtn.Enabled = true;
        }
    }

    private void OpenScreenshotFolder()
    {
        try
        {
            Directory.CreateDirectory(ScreenshotFolder);
            Process.Start(new ProcessStartInfo("explorer.exe", ScreenshotFolder) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            SetStatus(ex.Message, error: true);
        }
    }

    private void DrawSourceItem(object? sender, DrawItemEventArgs e)
    {
        if (e.Index < 0) return;
        bool selected = (e.State & DrawItemState.Selected) != 0;
        using var bg = new SolidBrush(selected ? Theme.Selected : Theme.Field);
        e.Graphics.FillRectangle(bg, e.Bounds);
        string text = sourceCombo.GetItemText(sourceCombo.Items[e.Index]) ?? "";
        TextRenderer.DrawText(e.Graphics, text, e.Font ?? Font, Rectangle.Inflate(e.Bounds, -8, 0), Theme.Text,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
    }

    private static Label MakeHeading() => new()
    {
        Dock = DockStyle.Fill,
        Font = new Font("Segoe UI Semibold", 11.5F, FontStyle.Bold),
        ForeColor = Theme.Text,
        TextAlign = ContentAlignment.MiddleLeft,
        UseMnemonic = false
    };

    private static Label MakeRowLabel() => new()
    {
        Dock = DockStyle.Fill,
        ForeColor = Theme.Text,
        TextAlign = ContentAlignment.MiddleLeft
    };

    private static Label MakeSectionLabel() => new()
    {
        Dock = DockStyle.Fill,
        ForeColor = Theme.Muted,
        Font = new Font("Segoe UI Semibold", 7.8F, FontStyle.Bold),
        TextAlign = ContentAlignment.BottomLeft,
        Padding = new Padding(0, 0, 0, 2)
    };

    private sealed class InputFrame : Panel
    {
        private readonly Control input;

        internal InputFrame(Control input)
        {
            this.input = input;
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            Anchor = AnchorStyles.Left | AnchorStyles.Right;
            Padding = new Padding(8, 6, 6, 2);
            Height = 32;
            TabStop = false;
            input.Dock = DockStyle.Top;
            Controls.Add(input);
            Enter += (_, _) => Invalidate();
            Leave += (_, _) => Invalidate();
            Click += (_, _) => input.Focus();
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            e.Graphics.Clear(Parent?.BackColor ?? Theme.Surface);
            Theme.Box(e.Graphics, Rectangle.Inflate(ClientRectangle, -1, -1),
                (int)Math.Round(9 * DeviceDpi / 96.0), Theme.Field,
                input.ContainsFocus ? Theme.Accent : Theme.Line);
        }
    }
}
