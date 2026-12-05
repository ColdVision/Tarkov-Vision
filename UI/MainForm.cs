using System.Runtime.InteropServices;
using Microsoft.Win32;
using TarkovVision.Core;

namespace TarkovVision.UI;

internal sealed class MainForm : Form
{
    private const int ToggleHotkeyId = 201;
    private const string GitHubRepoUrl = "https://github.com/ColdVision/Tarkov-Vision";
    private static string AppName => "Tarkov Vision";
    private static readonly string AppVersionTag = FormatVersion();

    private static string FormatVersion()
    {
        var v = typeof(MainForm).Assembly.GetName().Version;
        return v is null ? "v1.0.0" : $"v{v.Major}.{v.Minor}.{v.Build}";
    }

    private static readonly Lazy<Icon> AppIcon = new(() =>
    {
        using var stream = typeof(MainForm).Assembly.GetManifestResourceStream("TarkovVision.AppIcon");
        return stream is null ? SystemIcons.Application : new Icon(stream);
    });
    private static readonly Lazy<bool> NvapiAvailable = new(() => Vibrance.TryCreate() is not null);

    private readonly AppSettings settings;
    private readonly AdaptiveController controller;
    private readonly AdaptiveSmoother obsSmoother = new();
    private readonly bool testMode;
    private readonly List<Action> languageUpdates = [];
    private readonly ContextMenuStrip trayMenu = new();
    private readonly NotifyIcon tray = new() { Text = AppName, Icon = AppIcon.Value };
    private readonly System.Windows.Forms.Timer smoothTimer = new() { Interval = 33 };

    private FileSystemWatcher? settingsWatcher;
    private long lastSelfSaveMs;
    private volatile bool raidSilhouettePresent;
    private volatile bool raidInventoryOpen;
    private long lastSilhouetteSeenMs;
    private bool activationGateOpen = true;
    private bool engineOutputApplied;

    private readonly Lock captureLock = new();
    private readonly CaptureGenerationGate captureGate = new();
    private Thread? captureThread;
    private CancellationTokenSource? captureCts;
    private string? captureTargetDevice;
    private string? captureWarning;

    private bool uiBuilt, trayDirty = true, loadingUi, capturingHotkey, exiting, opening;
    private long lastTickMs;
    private long lastGateCheckMs;
    private int uiRefreshCounter;
    private Font? trayBoldFont;

    // Header & Tabs
    private SegmentedTabBar tabBar = null!;
    private VisionButton autoToggleBtn = null!;
    private VisionToggleSwitch daylightToggle = null!;
    private VisionButton langBtn = null!;
    private GitHubButton githubBtn = null!;
    private readonly ToolTip uiTips = new() { InitialDelay = 450, ReshowDelay = 200, AutoPopDelay = 9000 };
    private ModeBadgePill modeBadge = null!;
    private Panel liveView = null!;
    private RoiPanel? roiPanel;
    private ObsPanel? obsPanel;

    // OBS sync state
    private ObsSettings? obsSettings;
    private ObsConnection? obsConnection;
    private System.Windows.Forms.Timer? obsIdleTimer;
    private CancellationTokenSource? obsCts;
    private (bool Disable, CurveParams Curve, int Vibrance)? pendingObs;
    private bool obsSending, obsClosing, obsCleanupDone, obsSlotB;
    private long obsRevision, lastObsStatsVersion = -1;
    private readonly ObsSyncGate obsGate = new();
    private Task? obsWorkTask;
    private readonly Dictionary<(int Port, string Source), ObsSettings> touchedObsSources = [];

    // Monitor & Diagnostics
    private VisionComboBox monitorCombo = null!;
    private VisionButton refreshMonitorsBtn = null!;
    private Panel diagnosticBanner = null!;
    private Label diagnosticLabel = null!;
    private VisionButton hdrSetupBtn = null!;

    // Left Column (Curve & Telemetry)
    private CurveGraphControl curveGraph = null!;
    private Label valP20 = null!, valP50 = null!, valP95 = null!;
    private Label valLift = null!, valGamma = null!, valRolloff = null!;
    private Label statusLabel = null!;

    // Right Column (Presets, Limits, Hotkey)
    private readonly List<(string Id, VisionButton Button)> presetButtons = [];
    private VisionSlider slShadowLift = null!, slGamma = null!, slRolloff = null!, slContrast = null!;
    private VisionSlider slTargetShadow = null!, slReleaseMs = null!, slVibrance = null!, slCaptureHz = null!;
    private Label lblShadowLiftTitle = null!, lblGammaTitle = null!;
    private Label lblTargetShadowTitle = null!, lblReleaseTitle = null!, lblVibranceTitle = null!;
    private VisionComboBox activationCombo = null!;
    private VisionButton hotkeyBtn = null!, clearHotkeyBtn = null!;
    private VisionButton linearBtn = null!, saveBtn = null!, resetPresetBtn = null!;
    private CheckBox startupCheck = null!;

    private DisplayInfo? selectedDisplay;
    private int? registeredToggleHotkeyId;
    private PhysicalShortcuts? physicalShortcuts;
    private readonly Dictionary<(uint Modifiers, int Key), int> physicalBindings = [];
    private long lastToggleTickMs;

    internal MainForm(AppSettings settings, bool testMode = false)
    {
        this.settings = settings;
        this.testMode = testMode;
        controller = testMode
            ? new AdaptiveController(_ => new NoOpDisplayOutput())
            : new AdaptiveController();
        controller.SetEnableInDaylight(settings.EnableInDaylight, settings.GetActivePreset());
        obsSmoother.EnableInDaylight = settings.EnableInDaylight;

        tray.ContextMenuStrip = trayMenu;
        trayMenu.Renderer = new VisionMenuRenderer();
        trayMenu.ForeColor = Theme.Text;
        trayMenu.Opening += (_, e) => { PrepareTrayMenu(); e.Cancel = trayMenu.Items.Count == 0; };
        tray.DoubleClick += (_, _) => ShowWindow();

        smoothTimer.Tick += OnSmoothTick;
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        SystemEvents.SessionEnding += OnSessionEnding;

        LoadDisplays(initial: true);
    }

    internal void Start(bool trayOnly)
    {
        CreateHandle();
        tray.Visible = true;
        RegisterHotkeys();
        StartSettingsWatcher();

        if (!testMode && settings.AutoEnabled && selectedDisplay is { SupportsAdaptation: true })
        {
            try
            {
                StartEngine();
            }
            catch (HdrSetupRequiredException)
            {
                // Window will display the one-time HDR setup banner once built.
            }
            catch
            {
                settings.AutoEnabled = false;
            }
        }

        if (!trayOnly)
            ShowWindow();
    }

    protected override void SetVisibleCore(bool value)
    {
        if (value && !uiBuilt)
            BuildUi();
        base.SetVisibleCore(value);
    }

    private void BuildUi()
    {
        uiBuilt = true;
        Text = $"{AppName} {AppVersionTag}";
        Font = new Font("Segoe UI", 9.5F);
        BackColor = Theme.Canvas;
        ForeColor = Theme.Text;
        AutoScaleMode = AutoScaleMode.Dpi;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(996, 706);
        MinimumSize = new Size(940, 660);
        Icon = AppIcon.Value;

        HandleCreated += (_, _) => Theme.DarkTitleBar(this);
        if (IsHandleCreated)
            Theme.DarkTitleBar(this);

        var shell = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(20, 12, 20, 10),
            ColumnCount = 1,
            RowCount = 3
        };
        shell.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        shell.RowStyles.Add(new RowStyle(SizeType.Absolute, 52));
        shell.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        shell.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
        Controls.Add(shell);

        // --- Header ---
        var header = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 7, RowCount = 1, Margin = Padding.Empty };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 256));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 84));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 48));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 42));

        var title = new Label
        {
            Text = "Tarkov Vision",
            Font = new Font("Segoe UI Semibold", 18.5F, FontStyle.Bold),
            ForeColor = Theme.Text,
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            Margin = new Padding(0, 0, 6, 0)
        };
        var versionLbl = new Label
        {
            Text = AppVersionTag,
            Font = new Font("Segoe UI Semibold", 8.8F),
            ForeColor = Theme.Muted,
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            Margin = new Padding(0, 7, 12, 0)
        };
        modeBadge = new ModeBadgePill
        {
            Anchor = AnchorStyles.Left,
            Size = new Size(192, 28),
            Margin = new Padding(0, 2, 8, 2)
        };

        tabBar = new SegmentedTabBar { Dock = DockStyle.Fill, Margin = new Padding(3, 6, 6, 6), Name = "MainTabs" };
        tabBar.TabChanged += SwitchTab;
        linearBtn = new VisionButton(destructive: true) { Dock = DockStyle.Fill, Margin = new Padding(3, 6, 3, 6), Name = "ResetGamma" };
        languageUpdates.Add(() => linearBtn.Text = Language.Text("Сброс", "Reset"));
        langBtn = new VisionButton { Dock = DockStyle.Fill, Margin = new Padding(3, 6, 3, 6), Name = "LanguageSwitch" };
        githubBtn = new GitHubButton { Dock = DockStyle.Fill, Margin = new Padding(3, 6, 0, 6) };
        AddHelp("В «Адаптации» настраивай монитор, в «Зонах» — область анализа, в OBS — картинку для зрителей.",
            "Use Live to tune the monitor, Zones to choose the analysis area, and OBS to tune viewer output.", tabBar);
        AddHelp("Отключает адаптацию и сбрасывает цветокоррекцию монитора.", "Turns off adaptation and resets monitor color correction.", linearBtn);
        AddHelp("Переключает язык интерфейса и подсказок.", "Switches the language of the interface and tooltips.", langBtn);
        AddHelp("Открывает страницу проекта на GitHub в браузере.", "Opens the project on GitHub in your browser.", githubBtn);

        linearBtn.Click += (_, _) => ResetLinearGamma();
        langBtn.Click += (_, _) => ToggleLanguage();
        githubBtn.Click += (_, _) =>
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(GitHubRepoUrl) { UseShellExecute = true });
            }
            catch { }
        };

        header.Controls.Add(title, 0, 0);
        header.Controls.Add(versionLbl, 1, 0);
        header.Controls.Add(modeBadge, 2, 0);
        header.Controls.Add(tabBar, 3, 0);
        header.Controls.Add(linearBtn, 4, 0);
        header.Controls.Add(langBtn, 5, 0);
        header.Controls.Add(githubBtn, 6, 0);
        shell.Controls.Add(header, 0, 0);

        // --- View Host ---
        var viewHost = new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty };
        shell.Controls.Add(viewHost, 0, 1);

        liveView = new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty };
        viewHost.Controls.Add(liveView);

        var mainGrid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 3 };
        mainGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 420));
        mainGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        mainGrid.RowStyles.Add(new RowStyle(SizeType.Absolute, 60));
        mainGrid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        mainGrid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        liveView.Controls.Add(mainGrid);

        // --- Monitor Card ---
        var monitorCard = new VisionCard { Dock = DockStyle.Fill, Margin = new Padding(0, 4, 0, 8), Padding = new Padding(14, 6, 12, 6) };
        var monitorRow = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1 };
        monitorRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 88));
        monitorRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        monitorRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 114));
        monitorRow.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var monitorLbl = MakeRowLabel();
        languageUpdates.Add(() => monitorLbl.Text = Language.Text("Монитор", "Display"));

        monitorCombo = new VisionComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Anchor = AnchorStyles.Left | AnchorStyles.Right };
        monitorCombo.DrawMode = DrawMode.OwnerDrawFixed;
        monitorCombo.ItemHeight = 26;
        monitorCombo.BackColor = Theme.Field;
        monitorCombo.ForeColor = Theme.Text;
        monitorCombo.FlatStyle = FlatStyle.Flat;
        monitorCombo.Margin = new Padding(0, 2, 10, 2);
        monitorCombo.DrawItem += DrawMonitorItem;
        Theme.DarkControl(monitorCombo);
        monitorCombo.SelectedIndexChanged += (_, _) => OnMonitorChanged();

        refreshMonitorsBtn = new VisionButton { Height = 32, Anchor = AnchorStyles.Left | AnchorStyles.Right, Margin = new Padding(0, 2, 0, 2) };
        languageUpdates.Add(() => refreshMonitorsBtn.Text = Language.Text("Обновить", "Refresh"));
        refreshMonitorsBtn.Click += (_, _) => LoadDisplays(initial: false);
        AddHelp("Выбирает монитор для захвата и коррекции изображения.", "Selects the monitor to capture and adjust.", monitorCombo);
        AddHelp("Обновляет список мониторов и проверяет их текущий режим SDR или HDR.", "Refreshes the monitor list and checks each display's current SDR or HDR mode.", refreshMonitorsBtn);

        monitorRow.Controls.Add(monitorLbl, 0, 0);
        monitorRow.Controls.Add(monitorCombo, 1, 0);
        monitorRow.Controls.Add(refreshMonitorsBtn, 2, 0);
        monitorCard.Controls.Add(monitorRow);
        mainGrid.Controls.Add(monitorCard, 0, 0);
        mainGrid.SetColumnSpan(monitorCard, 2);

        // --- Diagnostic Banner (HDR / ACM / Mirrored) ---
        diagnosticBanner = new Panel
        {
            Dock = DockStyle.Top,
            Height = 42,
            Visible = false,
            Margin = new Padding(0, 0, 0, 8),
            Padding = new Padding(12, 5, 8, 5),
            BackColor = Color.FromArgb(46, 26, 20)
        };
        hdrSetupBtn = new VisionButton(primary: true)
        {
            Dock = DockStyle.Right,
            Width = 176,
            Visible = false,
            Margin = new Padding(8, 0, 0, 0),
            Name = "HdrSetupBtn"
        };
        languageUpdates.Add(() => hdrSetupBtn.Text = Language.Text("Настроить HDR (1 раз)", "Setup HDR (1-time)"));
        hdrSetupBtn.Click += (_, _) => RunOneTimeHdrSetup();
        AddHelp("Создаёт цветовые профили для адаптации в HDR. Потребуется подтверждение Windows.", "Creates HDR adaptation profiles. Windows will ask for permission.", hdrSetupBtn);
        diagnosticLabel = new Label
        {
            Dock = DockStyle.Fill,
            ForeColor = Theme.Warning,
            TextAlign = ContentAlignment.MiddleLeft,
            Font = new Font("Segoe UI Semibold", 9F)
        };
        diagnosticBanner.Controls.Add(diagnosticLabel);
        diagnosticBanner.Controls.Add(hdrSetupBtn);
        mainGrid.Controls.Add(diagnosticBanner, 0, 1);
        mainGrid.SetColumnSpan(diagnosticBanner, 2);

        // --- Left Card: Live Tone Curve + Telemetry ---
        var leftCard = new VisionCard { Dock = DockStyle.Fill, Margin = new Padding(0, 0, 12, 0), Padding = new Padding(14, 12, 14, 12) };
        var leftLayout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4 };
        leftLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        leftLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 28));
        leftLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        leftLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 112));
        leftLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));
        leftCard.Controls.Add(leftLayout);

        var leftHeading = MakeHeading();
        languageUpdates.Add(() => leftHeading.Text = Language.Text("Адаптивная кривая тона", "Adaptive Tone Curve"));
        leftLayout.Controls.Add(leftHeading, 0, 0);

        curveGraph = new CurveGraphControl { Dock = DockStyle.Fill, Margin = new Padding(0, 4, 0, 8) };
        leftLayout.Controls.Add(curveGraph, 0, 1);

        var telemetryGrid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 2, Margin = new Padding(0, 2, 0, 8) };
        for (int c = 0; c < 3; c++)
            telemetryGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.33f));
        telemetryGrid.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        telemetryGrid.RowStyles.Add(new RowStyle(SizeType.Percent, 50));

        valP20 = AddStatTile(telemetryGrid, 0, 0, () => Language.Text("Тени P20", "Shadows P20"), Theme.ShadowMarker, Theme.ShadowMarker);
        valP50 = AddStatTile(telemetryGrid, 1, 0, () => Language.Text("Медиана P50", "Median P50"), Theme.Text, Theme.Muted);
        valP95 = AddStatTile(telemetryGrid, 2, 0, () => Language.Text("Света P95", "Highlights P95"), Theme.Warning, Theme.Warning);
        valLift = AddStatTile(telemetryGrid, 0, 1, () => Language.Text("Подъём теней", "Shadow Lift"), Theme.Accent);
        valGamma = AddStatTile(telemetryGrid, 1, 1, () => Language.Text("Гамма", "Gamma"), Theme.Accent);
        valRolloff = AddStatTile(telemetryGrid, 2, 1, () => Language.Text("Срез светов", "Roll-off"), Theme.Accent);
        leftLayout.Controls.Add(telemetryGrid, 0, 2);

        var leftActionRow = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = Padding.Empty };
        leftActionRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        leftActionRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 152));
        leftActionRow.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        autoToggleBtn = new VisionButton(primary: true) { Dock = DockStyle.Fill, Margin = new Padding(0, 2, 10, 2), Name = "AutoToggle" };
        autoToggleBtn.Click += (_, _) => ToggleAutoEnabled();
        AddHelp("Включает адаптацию в выбранном режиме или возвращает исходные цвета.", "Enables adaptation in the selected mode or restores the original colors.", autoToggleBtn);

        daylightToggle = new VisionToggleSwitch
        {
            Dock = DockStyle.Fill,
            Margin = new Padding(2, 2, 0, 2),
            Name = "DaylightToggle",
            Checked = settings.EnableInDaylight
        };
        languageUpdates.Add(() =>
        {
            daylightToggle.Text = Language.Text("Включать днём", "Daytime");
            Theme.SetHelp(uiTips, "Включает коррекцию и на ярких сценах. Если выключить, светлые сцены сохранят исходную яркость.",
                "Allows correction in bright scenes too. When off, bright scenes keep their original brightness.", daylightToggle);
        });
        daylightToggle.CheckedChanged += (_, _) =>
        {
            if (loadingUi) return;
            settings.EnableInDaylight = daylightToggle.Checked;
            controller.SetEnableInDaylight(settings.EnableInDaylight, settings.GetActivePreset());
            obsSmoother.EnableInDaylight = settings.EnableInDaylight;
            SaveSettingsSafe();
        };

        leftActionRow.Controls.Add(autoToggleBtn, 0, 0);
        leftActionRow.Controls.Add(daylightToggle, 1, 0);
        leftLayout.Controls.Add(leftActionRow, 0, 3);
        mainGrid.Controls.Add(leftCard, 0, 2);

        // --- Right Card: Presets, Limits, Hotkey ---
        var rightCard = new VisionCard { Dock = DockStyle.Fill, Margin = Padding.Empty, Padding = new Padding(16, 12, 16, 12) };
        var rightLayout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4 };
        rightLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        rightLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 26));
        rightLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 38));
        rightLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        rightLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 106));
        rightCard.Controls.Add(rightLayout);

        var rightHeading = MakeHeading();
        languageUpdates.Add(() => rightHeading.Text = Language.Text("Пресеты и жёсткие лимиты", "Presets & Hard Limits"));
        rightLayout.Controls.Add(rightHeading, 0, 0);

        // Preset buttons strip
        var presetRow = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = settings.Presets.Count, RowCount = 1, Margin = new Padding(0, 4, 0, 4) };
        float[] colWidths = settings.Presets.Count == 4 ? [31f, 24f, 20f, 25f] : Enumerable.Repeat(100f / settings.Presets.Count, settings.Presets.Count).ToArray();
        for (int i = 0; i < settings.Presets.Count; i++)
            presetRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, colWidths[i]));
        foreach (var preset in settings.Presets)
        {
            var btn = new VisionButton { Dock = DockStyle.Fill, Margin = new Padding(2, 0, 2, 0), Padding = new Padding(2, 0, 2, 0), Font = new Font("Segoe UI", 8.8F) };
            string pid = preset.Id;
            btn.Click += (_, _) => SelectPreset(pid);
            var (ru, en) = pid switch
            {
                "balanced" => ("Автоматически подстраивает картинку для обычных рейдов.", "Adapts the picture automatically for typical raids."),
                "night" => ("Сильнее осветляет тёмные участки в ночных рейдах.", "Lifts dark areas more strongly in night raids."),
                "subtle" => ("Мягко корректирует картинку с более низкими пределами усиления.", "Applies gentler correction with lower adjustment limits."),
                "manual" => ("Применяет настройки ползунков без адаптации к яркости сцены.", "Applies your slider settings without adapting to scene brightness."),
                _ => ("Выбирает сохранённый набор параметров.", "Selects a saved set of adjustments.")
            };
            AddHelp(ru, en, btn);
            presetButtons.Add((pid, btn));
            presetRow.Controls.Add(btn);
        }
        languageUpdates.Add(() =>
        {
            foreach (var (pid, btn) in presetButtons)
            {
                var p = settings.Presets.FirstOrDefault(x => x.Id == pid);
                if (p is not null)
                    btn.Text = p.DisplayName.Replace("Auto · ", "");
            }
        });
        rightLayout.Controls.Add(presetRow, 0, 1);

        // Sliders panel (grouped: Tone Curve & Color + Auto Dynamics)
        var sliders = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 10, Margin = new Padding(0, 4, 0, 4) };
        sliders.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 185));
        sliders.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        sliders.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 68));
        sliders.RowStyles.Add(new RowStyle(SizeType.Absolute, 20));
        for (int r = 0; r < 5; r++)
            sliders.RowStyles.Add(new RowStyle(SizeType.Percent, 12.5f));
        sliders.RowStyles.Add(new RowStyle(SizeType.Absolute, 24));
        for (int r = 0; r < 3; r++)
            sliders.RowStyles.Add(new RowStyle(SizeType.Percent, 12.5f));

        Label MakeSectionLabel(Func<string> getText, int topPad = 0)
        {
            var lbl = new Label
            {
                Dock = DockStyle.Fill,
                ForeColor = Theme.Muted,
                Font = new Font("Segoe UI Semibold", 7.8F, FontStyle.Bold),
                TextAlign = ContentAlignment.BottomLeft,
                Padding = new Padding(0, topPad, 0, 2)
            };
            languageUpdates.Add(() => lbl.Text = getText().ToUpperInvariant());
            return lbl;
        }

        var secTone = MakeSectionLabel(() => Language.Text("Кривая тона и цвет", "Tone Curve & Color"));
        sliders.Controls.Add(secTone, 0, 0);
        sliders.SetColumnSpan(secTone, 3);

        (lblShadowLiftTitle, slShadowLift) = AddSliderRow(sliders, 1, () =>
            settings.GetActivePreset().IsManual
                ? Language.Text("Подъём теней", "Shadow Lift")
                : Language.Text("Макс. подъём теней", "Max Shadow Lift"),
            0, 100, v => $"{v}%", "Выше значение — светлее тёмные участки. В авторежиме задаёт предел подъёма.",
            "Higher values brighten dark areas. In auto mode, this sets the maximum lift.");

        (lblGammaTitle, slGamma) = AddSliderRow(sliders, 2, () =>
            settings.GetActivePreset().IsManual
                ? Language.Text("Гамма", "Gamma")
                : Language.Text("Макс. гамма", "Max Gamma"),
            100, 180, v => $"{v / 100.0:0.00}", "Осветляет средние тона. В авторежиме задаёт предел. 1,00 оставляет гамму без изменений.",
            "Brightens midtones. In auto mode, this sets the maximum. 1.00 leaves gamma unchanged.");

        (_, slRolloff) = AddSliderRow(sliders, 3, () =>
            settings.GetActivePreset().IsManual
                ? Language.Text("Ограничение светов", "Highlight Roll-off")
                : Language.Text("Макс. срез светов", "Max Highlight Roll-off"),
            0, 100, v => $"{v}%", "Выше значение — сильнее приглушаются яркие участки, например небо и фонари.",
            "Higher values soften bright areas such as sky and flashlights.");

        (_, slContrast) = AddSliderRow(sliders, 4, () => Language.Text("Контраст теней", "Shadow Contrast"),
            0, 50, v => $"{v}%", "Усиливает различие между тёмными оттенками. Слишком высокое значение может скрыть детали.",
            "Increases separation between dark tones. High values can hide detail.");

        (lblVibranceTitle, slVibrance) = AddSliderRow(sliders, 5, () => Language.Text("Насыщенность (DVC)", "Digital Vibrance"),
            0, 100, v => $"{v}%", "Меняет насыщенность цветов монитора. Около 50% соответствует нейтральному уровню.",
            "Adjusts monitor color saturation. Around 50% is neutral.");

        var secAuto = MakeSectionLabel(() => Language.Text("Динамика авто-адаптации", "Auto Adaptation Dynamics"), topPad: 4);
        sliders.Controls.Add(secAuto, 0, 6);
        sliders.SetColumnSpan(secAuto, 3);

        (lblTargetShadowTitle, slTargetShadow) = AddSliderRow(sliders, 7, () => Language.Text("Целевые тени (P20)", "Target Shadows (P20)"),
            8, 28, v => $"{v}%", "Выше цель — активнее программа осветляет тёмные сцены по уровню яркости P20.",
            "A higher target lifts dark scenes more aggressively based on their P20 brightness.");

        (lblReleaseTitle, slReleaseMs) = AddSliderRow(sliders, 8, () => Language.Text("Плавность подъёма", "Shadow Release EMA"),
            200, 3000, v => $"{v / 1000.0:0.0}s", "Больше секунд — тени осветляются медленнее при переходе из света в темноту.",
            "More seconds make shadows brighten more slowly when you move from light into darkness.");

        (_, slCaptureHz) = AddSliderRow(sliders, 9, () => Language.Text("Частота анализа", "Analysis Rate"),
            2, 8, v => $"{v} Hz", "Сколько кадров в секунду анализировать. Выше частота — быстрее реакция и больше нагрузка.",
            "Frames analyzed per second. Higher values respond sooner and use more resources.");

        rightLayout.Controls.Add(sliders, 0, 2);

        // Bottom controls in Right Card (Side-by-side Activation + Hotkey, then Reset/Save)
        var bottomBox = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Margin = new Padding(0, 4, 0, 0) };
        bottomBox.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        bottomBox.RowStyles.Add(new RowStyle(SizeType.Absolute, 60));
        bottomBox.RowStyles.Add(new RowStyle(SizeType.Absolute, 40));

        var triggerHotkeyGrid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 2, Margin = Padding.Empty };
        triggerHotkeyGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        triggerHotkeyGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        triggerHotkeyGrid.RowStyles.Add(new RowStyle(SizeType.Absolute, 18));
        triggerHotkeyGrid.RowStyles.Add(new RowStyle(SizeType.Absolute, 38));

        var actLbl = MakeSectionLabel(() => Language.Text("Активация", "Trigger"));
        var hkLbl = MakeSectionLabel(() => Language.Text("Горячая клавиша", "Toggle Hotkey"));
        hkLbl.Padding = new Padding(6, 0, 0, 2);

        activationCombo = new VisionComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Anchor = AnchorStyles.Left | AnchorStyles.Right, Margin = new Padding(0, 2, 6, 2), Name = "ActivationCombo" };
        AddHelp("Где применять коррекцию — всегда, в активном окне Tarkov или только в рейде.",
            "Choose whether correction runs always, in the focused Tarkov window, or only in a raid.", activationCombo);
        activationCombo.DrawMode = DrawMode.OwnerDrawFixed;
        activationCombo.ItemHeight = 26;
        activationCombo.BackColor = Theme.Field;
        activationCombo.ForeColor = Theme.Text;
        activationCombo.FlatStyle = FlatStyle.Flat;
        activationCombo.DrawItem += DrawActivationItem;
        Theme.DarkControl(activationCombo);
        activationCombo.SelectedIndexChanged += (_, _) =>
        {
            if (loadingUi) return;
            settings.ActivationMode = (ActivationMode)Math.Clamp(activationCombo.SelectedIndex, 0, 2);
            SaveSettingsSafe();
            EvaluateActivationGate(force: true);
            UpdateModeAndBadges();
        };
        languageUpdates.Add(RefreshActivationItems);

        var hkRow = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = new Padding(6, 0, 0, 0) };
        hkRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        hkRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 36));
        hkRow.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        hotkeyBtn = new VisionButton { Height = 32, Anchor = AnchorStyles.Left | AnchorStyles.Right, Margin = new Padding(0, 2, 4, 2), Name = "HotkeyButton" };
        clearHotkeyBtn = new VisionButton { Height = 32, Anchor = AnchorStyles.Left | AnchorStyles.Right, Margin = new Padding(2, 2, 0, 2), Name = "ClearHotkey", Text = "✕" };
        AddHelp("Нажми кнопку, затем нужные клавиши для включения и выключения адаптации.",
            "Click, then press the shortcut you want to use to toggle adaptation.", hotkeyBtn);
        AddHelp("Удаляет назначенную горячую клавишу адаптации.", "Removes the adaptation shortcut.", clearHotkeyBtn);
        hotkeyBtn.Click += (_, _) => { if (capturingHotkey) EndHotkeyCapture(); else BeginHotkeyCapture(); };
        hotkeyBtn.Leave += (_, _) => EndHotkeyCapture();
        clearHotkeyBtn.Click += (_, _) =>
        {
            settings.ToggleHotkey = null;
            RegisterHotkeys();
            SaveSettingsSafe();
            RefreshHotkeyButton();
        };
        hkRow.Controls.Add(hotkeyBtn, 0, 0);
        hkRow.Controls.Add(clearHotkeyBtn, 1, 0);

        triggerHotkeyGrid.Controls.Add(actLbl, 0, 0);
        triggerHotkeyGrid.Controls.Add(hkLbl, 1, 0);
        triggerHotkeyGrid.Controls.Add(activationCombo, 0, 1);
        triggerHotkeyGrid.Controls.Add(hkRow, 1, 1);
        bottomBox.Controls.Add(triggerHotkeyGrid, 0, 0);

        var actionRow = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1 };
        actionRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        actionRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));

        resetPresetBtn = new VisionButton { Dock = DockStyle.Fill, Margin = new Padding(0, 3, 6, 3) };
        saveBtn = new VisionButton { Dock = DockStyle.Fill, Margin = new Padding(6, 3, 0, 3) };
        saveBtn.SetActive(true);
        AddHelp("Возвращает параметры выбранного пресета к значениям по умолчанию.", "Restores the selected preset's default values.", resetPresetBtn);
        AddHelp("Сохраняет текущий пресет и настройки программы.", "Saves the current preset and app settings.", saveBtn);
        languageUpdates.Add(() =>
        {
            resetPresetBtn.Text = Language.Text("Сбросить пресет", "Reset Preset");
            saveBtn.Text = Language.Text("Сохранить", "Save");
        });
        resetPresetBtn.Click += (_, _) => ResetActivePreset();
        saveBtn.Click += (_, _) =>
        {
            SaveSettingsSafe();
            SetStatus(Language.Text("Настройки сохранены.", "Settings saved."));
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

        actionRow.Controls.Add(resetPresetBtn, 0, 0);
        actionRow.Controls.Add(saveBtn, 1, 0);
        bottomBox.Controls.Add(actionRow, 0, 1);

        rightLayout.Controls.Add(bottomBox, 0, 3);
        mainGrid.Controls.Add(rightCard, 1, 2);

        // --- Footer ---
        var footer = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = new Padding(2, 4, 2, 0) };
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        statusLabel = new Label
        {
            Dock = DockStyle.Fill,
            ForeColor = Theme.Muted,
            TextAlign = ContentAlignment.MiddleLeft,
            AutoEllipsis = true
        };
        startupCheck = new CheckBox
        {
            AutoSize = true,
            ForeColor = Theme.Text,
            BackColor = Theme.Canvas,
            Cursor = Cursors.Hand,
            Anchor = AnchorStyles.Right
        };
        Theme.DarkControl(startupCheck);
        AddHelp("Запускает эту версию в трее при входе в Windows.", "Starts this version in the tray when you sign in to Windows.", startupCheck);
        startupCheck.Checked = SafeIsStartupEnabled();
        startupCheck.CheckedChanged += (_, _) =>
        {
            if (loadingUi) return;
            try
            {
                StartupEntry.SetEnabled(startupCheck.Checked);
                SetStatus(startupCheck.Checked
                    ? Language.Text("Автозапуск с Windows включён.", "Windows startup enabled.")
                    : Language.Text("Автозапуск с Windows выключен.", "Windows startup disabled."));
            }
            catch (Exception ex)
            {
                loadingUi = true;
                startupCheck.Checked = SafeIsStartupEnabled();
                loadingUi = false;
                SetStatus(ex.Message, error: true);
            }
        };
        languageUpdates.Add(() => startupCheck.Text = Language.Text("Запускать с Windows", "Start with Windows"));

        footer.Controls.Add(statusLabel, 0, 0);
        footer.Controls.Add(startupCheck, 1, 0);
        shell.Controls.Add(footer, 0, 2);

        // Populate bound UI controls
        PopulateMonitorCombo();
        ApplyLanguageUi();
        LoadPresetIntoEditor(settings.GetActivePreset());
        SyncDiagnosticBanner();
        UpdateModeAndBadges();
    }

    private void SyncDiagnosticBanner()
    {
        if (!uiBuilt) return;
        if (selectedDisplay is null)
        {
            hdrSetupBtn.Visible = false;
            diagnosticLabel.Text = Language.Text("Активный монитор не найден.", "No active display found.");
            diagnosticBanner.Visible = true;
            return;
        }
        if (!selectedDisplay.SupportsAdaptation)
        {
            hdrSetupBtn.Visible = false;
            diagnosticLabel.Text = selectedDisplay.DiagnosticMessage();
            diagnosticBanner.Visible = true;
            return;
        }
        if (!testMode && selectedDisplay.SupportsMhc2 && !Mhc2DisplayOutput.IsBankReady(selectedDisplay) && !Mhc2DisplayOutput.IsAdministrator())
        {
            diagnosticLabel.Text = Language.Text(
                "Для плавного HDR без прав администратора выполни одноразовую настройку — нажми «Настроить HDR (1 раз)».",
                "For smooth HDR without Administrator rights, run the one-time setup — click \"Setup HDR (1-time)\".");
            hdrSetupBtn.Visible = true;
            diagnosticBanner.Visible = true;
            return;
        }
        hdrSetupBtn.Visible = false;
        diagnosticBanner.Visible = false;
    }

    private void SwitchTab(AppTab tab)
    {
        if (tab == AppTab.Zones && roiPanel is null && liveView.Parent is { } hostRoi)
        {
            roiPanel = new RoiPanel(
                uiTips,
                settings.GetRoiMargins(),
                margins => settings.SetRoiMargins(margins),
                margins =>
                {
                    settings.SetRoiMargins(margins);
                    SaveSettingsSafe();
                    SetStatus(Language.Text("Зоны анализа сохранены.", "Analysis zones saved."));
                });
            hostRoi.Controls.Add(roiPanel);
        }

        if (tab == AppTab.Obs && obsPanel is null && liveView.Parent is { } hostObs)
        {
            obsPanel = new ObsPanel(
                uiTips,
                GetObsSettings(),
                SaveObsSettings,
                UpdateObsCurveLive,
                () => settings.GetActivePreset(),
                TakeObsScreenshotAsync);
            hostObs.Controls.Add(obsPanel);
        }

        liveView.Visible = tab == AppTab.Live;
        if (roiPanel is not null)
        {
            roiPanel.Visible = tab == AppTab.Zones;
            if (tab == AppTab.Zones)
                roiPanel.BringToFront();
        }
        if (obsPanel is not null)
        {
            obsPanel.Visible = tab == AppTab.Obs;
            if (tab == AppTab.Obs)
                obsPanel.BringToFront();
        }

        tabBar.SetSelected(tab);
    }

    private void LoadDisplays(bool initial)
    {
        try
        {
            var list = Displays.List();
            DisplayInfo? preferred = list.FirstOrDefault(d => string.Equals(d.Id, settings.DisplayId, StringComparison.OrdinalIgnoreCase))
                ?? list.FirstOrDefault(d => d.SupportsAdaptation)
                ?? list.FirstOrDefault();

            selectedDisplay = preferred;
            if (preferred is not null)
                settings.DisplayId = preferred.Id;

            if (uiBuilt)
                PopulateMonitorCombo(list);

            BindSelectedDisplay();
            if (!initial)
                SetStatus(Language.Text($"Список мониторов обновлён ({list.Count}).", $"Monitor list refreshed ({list.Count})."));
        }
        catch (Exception ex)
        {
            selectedDisplay = null;
            if (uiBuilt)
            {
                monitorCombo.Items.Clear();
                SetStatus(ex.Message, error: true);
            }
        }
    }

    private void PopulateMonitorCombo(List<DisplayInfo>? preloaded = null)
    {
        loadingUi = true;
        try
        {
            var list = preloaded ?? Displays.List();
            monitorCombo.Items.Clear();
            foreach (var d in list)
                monitorCombo.Items.Add(d);
            if (selectedDisplay is not null)
            {
                int idx = list.FindIndex(d => string.Equals(d.Id, selectedDisplay.Id, StringComparison.OrdinalIgnoreCase));
                if (idx >= 0)
                    monitorCombo.SelectedIndex = idx;
            }
        }
        finally
        {
            loadingUi = false;
        }
    }

    private void OnMonitorChanged()
    {
        if (loadingUi || monitorCombo.SelectedItem is not DisplayInfo next)
            return;
        selectedDisplay = next;
        settings.DisplayId = next.Id;
        SaveSettingsSafe();
        BindSelectedDisplay();
    }

    private void BindSelectedDisplay(bool forceRebind = false)
    {
        StopCaptureWorker();
        try
        {
            controller.BindDisplay(selectedDisplay, forceRebind);
            if (selectedDisplay is { SupportsAdaptation: true })
            {
                if (uiBuilt)
                {
                    hdrSetupBtn.Visible = false;
                    diagnosticBanner.Visible = false;
                }
                if (!testMode && settings.AutoEnabled)
                    StartEngine();
                else
                    SetStatus(selectedDisplay.DiagnosticMessage());
            }
            else if (selectedDisplay is not null)
            {
                controller.SetEnabled(false, settings.GetActivePreset());
                if (uiBuilt)
                {
                    hdrSetupBtn.Visible = false;
                    diagnosticLabel.Text = selectedDisplay.DiagnosticMessage();
                    diagnosticBanner.Visible = true;
                }
                SetStatus(selectedDisplay.DiagnosticMessage(), error: true);
            }
            else
            {
                if (uiBuilt)
                {
                    hdrSetupBtn.Visible = false;
                    diagnosticLabel.Text = Language.Text("Активный монитор не найден.", "No active display found.");
                    diagnosticBanner.Visible = true;
                }
            }
        }
        catch (HdrSetupRequiredException ex)
        {
            if (uiBuilt)
            {
                diagnosticLabel.Text = ex.Message;
                hdrSetupBtn.Visible = true;
                diagnosticBanner.Visible = true;
            }
            SetStatus(ex.Message, error: true);
        }
        catch (Exception ex)
        {
            if (uiBuilt)
            {
                hdrSetupBtn.Visible = false;
                diagnosticLabel.Text = ex.Message;
                diagnosticBanner.Visible = true;
            }
            SetStatus(ex.Message, error: true);
        }
        UpdateModeAndBadges();
        trayDirty = true;
    }

    private void RunOneTimeHdrSetup()
    {
        if (selectedDisplay is not { SupportsMhc2: true })
            return;

        string? exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath))
            return;

        string? sid = Mhc2DisplayOutput.CurrentUserSid();
        string args = $"--hdr-setup \"--display={selectedDisplay.Id}\"";
        if (!string.IsNullOrWhiteSpace(sid))
            args += $" \"--user={sid}\"";

        try
        {
            hdrSetupBtn.Enabled = false;
            SetStatus(Language.Text(
                $"Создаём {Mhc2DisplayOutput.BankCount} HDR-профилей (один раз)...",
                $"Creating {Mhc2DisplayOutput.BankCount} HDR profiles (one-time setup)..."));
            using var proc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = exePath,
                Arguments = args,
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden
            });
            proc?.WaitForExit();
            if (proc is not null && proc.ExitCode == 0 && Mhc2DisplayOutput.IsBankReady(selectedDisplay))
            {
                BindSelectedDisplay(forceRebind: true);
                SetStatus(Language.Text(
                    "HDR настроен! Теперь Tarkov Vision работает плавно и без прав администратора.",
                    "HDR ready! Tarkov Vision now runs smoothly without Administrator rights."));
            }
            else
            {
                SetStatus(Language.Text(
                    "Настройка HDR отменена или не завершилась.",
                    "HDR setup was cancelled or did not complete."), error: true);
            }
        }
        catch (System.ComponentModel.Win32Exception)
        {
            SetStatus(Language.Text("Запрос UAC отменён.", "UAC prompt cancelled."), error: true);
        }
        catch (Exception ex)
        {
            SetStatus(ex.Message, error: true);
        }
        finally
        {
            hdrSetupBtn.Enabled = true;
        }
    }

    internal void ToggleAutoEnabled()
    {
        if (selectedDisplay is { SupportsAdaptation: false })
        {
            SetStatus(selectedDisplay.DiagnosticMessage(), error: true);
            return;
        }

        if (!testMode && selectedDisplay is { SupportsMhc2: true } && !Mhc2DisplayOutput.IsBankReady(selectedDisplay) && !Mhc2DisplayOutput.IsAdministrator())
        {
            string msg = Language.Text(
                "Для плавного HDR без прав администратора выполни одноразовую настройку — нажми «Настроить HDR (1 раз)».",
                "For smooth HDR without Administrator rights, run the one-time setup — click \"Setup HDR (1-time)\".");
            if (uiBuilt)
            {
                diagnosticLabel.Text = msg;
                hdrSetupBtn.Visible = true;
                diagnosticBanner.Visible = true;
            }
            SetStatus(msg, error: true);
            return;
        }

        settings.AutoEnabled = !settings.AutoEnabled;
        SaveSettingsSafe();

        if (settings.AutoEnabled)
        {
            try
            {
                StartEngine();
                SetStatus(Language.Text("Адаптация включена.", "Adaptation enabled."));
                if (activationGateOpen)
                    PushObsCurrent(force: true);
            }
            catch (Exception ex)
            {
                settings.AutoEnabled = false;
                SaveSettingsSafe();
                if (uiBuilt)
                {
                    diagnosticLabel.Text = ex.Message;
                    diagnosticBanner.Visible = true;
                }
                SetStatus(ex.Message, error: true);
            }
        }
        else
        {
            StopCaptureWorker();
            controller.SetEnabled(false, settings.GetActivePreset());
            obsSmoother.Reset();
            engineOutputApplied = false;
            smoothTimer.Stop();
            QueueObsDisable();
            SetStatus(Language.Text("Адаптация выключена · исходная гамма восстановлена.", "Adaptation paused · original gamma restored."));
        }
        UpdateModeAndBadges();
        trayDirty = true;
    }

    private void StartEngine()
    {
        if (selectedDisplay is not { SupportsAdaptation: true })
            return;

        EvaluateActivationGate(force: true);
        var preset = settings.GetActivePreset();
        if (activationGateOpen)
        {
            controller.SetEnabled(true, preset);
            engineOutputApplied = true;
        }
        else
        {
            controller.SetEnabled(false, preset);
            engineOutputApplied = false;
        }

        lastTickMs = Environment.TickCount64;
        if (!testMode)
        {
            smoothTimer.Start();
            if (!preset.IsManual || settings.ActivationMode == ActivationMode.TarkovRaid)
                StartCaptureWorker(selectedDisplay);
            else
                StopCaptureWorker();
        }
    }

    private void StartCaptureWorker(DisplayInfo display)
    {
        lock (captureLock)
        {
            string deviceName = display.Source;
            if (captureThread is { IsAlive: true } && string.Equals(captureTargetDevice, deviceName, StringComparison.OrdinalIgnoreCase))
                return;
            StopCaptureWorkerLocked();
            long gen = captureGate.NextGeneration();
            captureTargetDevice = deviceName;
            captureWarning = null;
            var cts = new CancellationTokenSource();
            captureCts = cts;
            captureThread = new Thread(() => CaptureLoop(display, cts, gen))
            {
                IsBackground = true,
                Name = "TarkovVision.DXGI",
                Priority = ThreadPriority.BelowNormal
            };
            captureThread.Start();
        }
    }

    private void StopCaptureWorker()
    {
        lock (captureLock)
            StopCaptureWorkerLocked();
    }

    private void StopCaptureWorkerLocked()
    {
        captureGate.NextGeneration();
        raidSilhouettePresent = false;
        raidInventoryOpen = false;
        lastSilhouetteSeenMs = 0;
        if (captureCts is not null)
        {
            try { captureCts.Cancel(); }
            catch { }
            // Disposed by CaptureLoop's finally block after the worker exits (avoids WaitHandle disposal race
            // and keeps UI non-blocking if DXGI takes a moment to return).
            captureCts = null;
        }
        captureThread = null;
        captureTargetDevice = null;
    }

    private void CaptureLoop(DisplayInfo display, CancellationTokenSource cts, long gen)
    {
        var token = cts.Token;
        DxgiCapture? capture = null;
        try
        {
            while (!token.IsCancellationRequested && captureGate.IsCurrent(gen))
            {
                // Skip GPU/PCIe DXGI capture completely when Tarkov is not focused in window/raid-gated modes
                if (!testMode && settings.ActivationMode != ActivationMode.Always && !RaidDetector.IsTarkovForegroundWindow())
                {
                    captureGate.TryPublish(gen, () =>
                    {
                        raidSilhouettePresent = false;
                        raidInventoryOpen = false;
                    });
                    if (token.WaitHandle.WaitOne(250))
                        break;
                    continue;
                }

                int hz = Math.Clamp(settings.CaptureHz, 1, 10);
                int intervalMs = 1000 / hz;

                if (capture is null)
                {
                    try
                    {
                        capture = new DxgiCapture(display.Source, preferHdrFp16: display.Hdr);
                        captureGate.TryPublish(gen, () => captureWarning = null);
                    }
                    catch (Exception ex)
                    {
                        captureGate.TryPublish(gen, () => captureWarning = ex.Message);
                        if (token.WaitHandle.WaitOne(1000)) break;
                        continue;
                    }
                }

                if (token.IsCancellationRequested || !captureGate.IsCurrent(gen))
                    break;

                var preset = settings.GetActivePreset();
                bool needSilhouette = settings.ActivationMode == ActivationMode.TarkovRaid;
                double sdrWhiteScale = display.Hdr ? display.SdrWhiteScale : 1.0;
                var outcome = capture.TryCapture(
                    settings.RoiMode,
                    preset.ShadowPercentile,
                    preset.HighlightPercentile,
                    needSilhouette,
                    out var stats,
                    out RaidProbeResult raidProbe,
                    out string? error,
                    sdrWhiteScale,
                    settings.GetRoiMargins());

                // Immediately drop stale frame / raid state if this worker was superseded during DXGI capture
                if (token.IsCancellationRequested || !captureGate.IsCurrent(gen))
                    break;

                if (outcome == CaptureOutcome.Captured)
                {
                    if (!captureGate.TryPublish(gen, () => PublishCapturedFrame(stats, preset, needSilhouette, raidProbe)))
                        break;
                }
                else if (outcome == CaptureOutcome.AccessLost)
                {
                    captureGate.TryPublish(gen, () => captureWarning = error);
                    capture.Dispose();
                    capture = null;
                    if (token.WaitHandle.WaitOne(450)) break;
                    continue;
                }
                else if (outcome == CaptureOutcome.Failed)
                {
                    captureGate.TryPublish(gen, () => captureWarning = error);
                    capture.Dispose();
                    capture = null;
                    if (token.WaitHandle.WaitOne(900)) break;
                    continue;
                }

                if (token.WaitHandle.WaitOne(intervalMs))
                    break;
            }
        }
        finally
        {
            capture?.Dispose();
            cts.Dispose();
        }
    }

    private void PublishCapturedFrame(in FrameStats stats, VisionPreset preset, bool needSilhouette, in RaidProbeResult raidProbe)
    {
        captureWarning = null;
        bool freezeCurve = false;
        if (needSilhouette)
        {
            long nowMs = Environment.TickCount64;
            double threshold = raidSilhouettePresent ? RaidDetector.HoldThreshold : RaidDetector.EnterThreshold;
            if (raidProbe.SilhouetteScore >= threshold && !raidProbe.HasOutOfRaidBottomBar)
            {
                raidSilhouettePresent = true;
                raidInventoryOpen = false;
                lastSilhouetteSeenMs = nowMs;
            }
            else if (raidProbe.HasOutOfRaidBottomBar)
            {
                raidSilhouettePresent = false;
                raidInventoryOpen = false;
            }
            else if (raidSilhouettePresent && raidProbe.IsInRaidInventoryMenu)
            {
                raidInventoryOpen = true;
                lastSilhouetteSeenMs = nowMs;
                freezeCurve = true;
            }
            else if (nowMs - lastSilhouetteSeenMs > 450)
            {
                raidSilhouettePresent = false;
                raidInventoryOpen = false;
            }
            else if (raidInventoryOpen)
            {
                freezeCurve = true;
            }
        }

        if (!freezeCurve)
            controller.PushStats(stats, preset);
    }

    private void EvaluateActivationGate(bool force)
    {
        long now = Environment.TickCount64;
        if (!force && now - lastGateCheckMs < 200)
            return;
        lastGateCheckMs = now;

        bool nextOpen = settings.ActivationMode switch
        {
            ActivationMode.Always => true,
            ActivationMode.TarkovWindow => testMode || RaidDetector.IsTarkovForegroundWindow(),
            ActivationMode.TarkovRaid => testMode || (RaidDetector.IsTarkovForegroundWindow() && raidSilhouettePresent),
            _ => true
        };

        if (nextOpen != activationGateOpen || force)
        {
            activationGateOpen = nextOpen;
            if (uiBuilt)
                UpdateModeAndBadges();
        }
    }

    private void OnSmoothTick(object? sender, EventArgs e)
    {
        long now = Environment.TickCount64;
        double dt = Math.Clamp((now - lastTickMs) / 1000.0, 0.005, 0.05);
        lastTickMs = now;

        var preset = settings.GetActivePreset();
        try
        {
            if (settings.AutoEnabled && selectedDisplay is { SupportsAdaptation: true })
            {
                EvaluateActivationGate(force: false);
                if (!activationGateOpen)
                {
                    if (engineOutputApplied)
                    {
                        controller.SetEnabled(false, preset);
                        obsSmoother.Reset();
                        engineOutputApplied = false;
                        QueueObsDisable();
                    }
                }
                else
                {
                    if (!engineOutputApplied)
                    {
                        controller.SetEnabled(true, preset);
                        engineOutputApplied = true;
                        PushObsCurrent(force: true);
                    }
                    else
                    {
                        controller.TickSmooth(dt, preset);
                    }

                    var obs = GetObsSettings();
                    if (obs.Enabled && !string.IsNullOrWhiteSpace(obs.Source))
                    {
                        var obsPreset = obs.EffectiveCurve.ToPreset(preset);
                        var snap = controller.Snapshot();
                        if (obsPreset.IsManual || snap.StatsVersion != lastObsStatsVersion)
                        {
                            lastObsStatsVersion = snap.StatsVersion;
                            obsSmoother.UpdateTarget(snap.Stats, obsPreset);
                        }
                        var obsCurve = obsSmoother.Step(dt, obsPreset);
                        int obsVib = AdaptiveSmoother.ComputeEffectiveVibrance(snap.Stats, obsPreset);
                        MaybeQueueObsUpdate(obsCurve, obsVib, force: false);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            smoothTimer.Stop();
            StopCaptureWorker();
            settings.AutoEnabled = false;
            engineOutputApplied = false;
            SetStatus(ex.Message, error: true);
            UpdateModeAndBadges();
            trayDirty = true;
            return;
        }

        if (uiBuilt && Visible && ++uiRefreshCounter % 2 == 0)
            RefreshLiveTelemetry();
    }

    private void RefreshLiveTelemetry()
    {
        var (enabled, _, stats, current, _, _, statsVersion) = controller.Snapshot();
        var preset = settings.GetActivePreset();
        var cap = new CurveParams(preset.MaxShadowLift / 100.0, preset.MaxGamma / 100.0,
            preset.MaxHighlightRolloff / 100.0, preset.Contrast / 100.0);

        curveGraph.UpdateState(current, cap, stats, enabled, statsVersion);

        if (stats.SampleCount > 0)
        {
            valP20.Text = $"{stats.ShadowP * 100:0.0}%";
            valP50.Text = $"{stats.MedianP50 * 100:0.0}%";
            valP95.Text = $"{stats.HighlightP * 100:0.0}%";
        }
        else
        {
            valP20.Text = "—";
            valP50.Text = "—";
            valP95.Text = "—";
        }

        valLift.Text = enabled ? $"+{current.ShadowLift * 100:0}%" : "0%";
        valGamma.Text = enabled ? $"{current.Gamma:0.00}" : "1.00";
        valRolloff.Text = enabled ? $"{current.HighlightRolloff * 100:0}%" : "0%";

        if (captureWarning is not null && enabled && !preset.IsManual)
            SetStatus(captureWarning, error: true);
    }

    private void SelectPreset(string presetId)
    {
        settings.ActivePresetId = presetId;
        var preset = settings.GetActivePreset();
        LoadPresetIntoEditor(preset);

        if (settings.AutoEnabled && selectedDisplay is { SupportsAdaptation: true })
        {
            if (activationGateOpen)
                controller.RefreshPresetImmediate(preset);
            if (preset.IsManual && settings.ActivationMode != ActivationMode.TarkovRaid)
            {
                StopCaptureWorker();
                if (activationGateOpen)
                    PushObsCurrent(force: true);
            }
            else if (!testMode)
            {
                StartCaptureWorker(selectedDisplay);
            }
        }
        SaveSettingsSafe();
        UpdateModeAndBadges();
        trayDirty = true;
    }

    private void LoadPresetIntoEditor(VisionPreset preset)
    {
        if (!uiBuilt) return;
        loadingUi = true;
        try
        {
            foreach (var (pid, btn) in presetButtons)
                btn.SetActive(string.Equals(pid, preset.Id, StringComparison.OrdinalIgnoreCase));

            slShadowLift.Value = preset.MaxShadowLift;
            slGamma.Value = preset.MaxGamma;
            slRolloff.Value = preset.MaxHighlightRolloff;
            slContrast.Value = preset.Contrast;
            slTargetShadow.Value = preset.TargetShadow;
            slReleaseMs.Value = preset.ReleaseMs;
            slVibrance.Value = preset.Vibrance;
            slCaptureHz.Value = settings.CaptureHz;
            if (activationCombo.Items.Count > 0)
                activationCombo.SelectedIndex = Math.Clamp((int)settings.ActivationMode, 0, activationCombo.Items.Count - 1);

            bool autoMode = !preset.IsManual;
            slTargetShadow.Enabled = autoMode;
            slReleaseMs.Enabled = autoMode;
            slCaptureHz.Enabled = autoMode;
            lblTargetShadowTitle.ForeColor = autoMode ? Theme.Text : Theme.Muted;
            lblReleaseTitle.ForeColor = autoMode ? Theme.Text : Theme.Muted;

            var disp = controller.Snapshot().Display ?? selectedDisplay;
            bool hasVibrance = disp is { SupportsMhc2: true } || (disp is { IsAmd: false } && NvapiAvailable.Value);
            slVibrance.Enabled = hasVibrance;
            lblVibranceTitle.ForeColor = hasVibrance ? Theme.Text : Theme.Muted;

            lblShadowLiftTitle.Text = autoMode
                ? Language.Text("Макс. подъём теней", "Max Shadow Lift")
                : Language.Text("Подъём теней", "Shadow Lift");
            lblGammaTitle.Text = autoMode
                ? Language.Text("Макс. гамма", "Max Gamma")
                : Language.Text("Гамма", "Gamma");

            RefreshHotkeyButton();
        }
        finally
        {
            loadingUi = false;
        }
        RefreshLiveTelemetry();
    }

    private void OnSliderEdited()
    {
        if (loadingUi) return;
        var current = settings.GetActivePreset();
        var updated = current with
        {
            MaxShadowLift = slShadowLift.Value,
            MaxGamma = slGamma.Value,
            MaxHighlightRolloff = slRolloff.Value,
            Contrast = slContrast.Value,
            TargetShadow = slTargetShadow.Value,
            ReleaseMs = slReleaseMs.Value,
            Vibrance = slVibrance.Value
        };
        settings.UpdatePreset(updated);
        settings.CaptureHz = slCaptureHz.Value;

        if (settings.AutoEnabled && activationGateOpen && selectedDisplay is { SupportsAdaptation: true })
            controller.RefreshPresetImmediate(updated);

        RefreshLiveTelemetry();
    }

    private void ResetActivePreset()
    {
        var active = settings.GetActivePreset();
        var def = AppSettings.DefaultPresets().FirstOrDefault(p => p.Id == active.Id) ?? active;
        settings.UpdatePreset(def);
        LoadPresetIntoEditor(def);
        if (settings.AutoEnabled && activationGateOpen && selectedDisplay is { SupportsAdaptation: true })
            controller.RefreshPresetImmediate(def);
        SaveSettingsSafe();
        SetStatus(Language.Text("Параметры пресета сброшены по умолчанию.", "Preset parameters reset to defaults."));
    }

    private void ResetLinearGamma()
    {
        settings.AutoEnabled = false;
        StopCaptureWorker();
        smoothTimer.Stop();
        try
        {
            controller.ResetToLinear1to1();
            QueueObsDisable();
            SetStatus(Language.Text("Аварийный сброс выполнен · записана линейная кривая 1:1.", "Emergency reset complete · linear 1:1 gamma applied."));
        }
        catch (Exception ex)
        {
            SetStatus(ex.Message, error: true);
        }
        UpdateModeAndBadges();
        RefreshLiveTelemetry();
        trayDirty = true;
    }

    private void UpdateModeAndBadges()
    {
        if (!uiBuilt) return;
        var preset = settings.GetActivePreset();
        bool dispOk = selectedDisplay is { SupportsAdaptation: true };
        bool active = settings.AutoEnabled && dispOk;
        string modeTag = selectedDisplay is { Hdr: true } ? "HDR"
            : selectedDisplay is { SupportsMhc2: true } ? "ACM"
            : "SDR";

        autoToggleBtn.SetPrimary(active);
        autoToggleBtn.Text = active
            ? Language.Text("Отключить", "Disable")
            : Language.Text("Включить", "Enable");

        if (selectedDisplay is null)
        {
            modeBadge.SetState(Language.Text("Нет монитора", "No Display"), false, Theme.Error);
        }
        else if (!dispOk)
        {
            modeBadge.SetState(selectedDisplay.Mirrored ? "Mirror" : "Unknown", false, Theme.Warning);
        }
        else if (!active)
        {
            modeBadge.SetState(Language.Text($"{modeTag} · Пауза", $"{modeTag} · Paused"), false, Theme.Muted);
        }
        else if (!activationGateOpen)
        {
            string waitText = settings.ActivationMode == ActivationMode.TarkovRaid
                ? Language.Text($"{modeTag} · Вне рейда", $"{modeTag} · Out of Raid")
                : Language.Text($"{modeTag} · Ожидание Tarkov", $"{modeTag} · Waiting Tarkov");
            modeBadge.SetState(waitText, false, Theme.Warning);
        }
        else if (preset.IsManual)
        {
            string mText = selectedDisplay.SupportsMhc2
                ? Language.Text($"{modeTag} · MHC2 Ручной", $"{modeTag} · MHC2 Manual")
                : Language.Text("SDR · Ручной", "SDR · Manual");
            modeBadge.SetState(mText, true, Theme.Accent);
        }
        else
        {
            string liveText = selectedDisplay.SupportsMhc2
                ? Language.Text($"{modeTag} · MHC2 · {Mhc2DisplayOutput.BankCount} шагов", $"{modeTag} · MHC2 · {Mhc2DisplayOutput.BankCount} steps")
                : $"SDR · DXGI {settings.CaptureHz} Hz";
            modeBadge.SetState(liveText, true, Theme.Accent);
        }

        tabBar.SetObsDot(GetObsSettings().Enabled);
        RefreshLiveTelemetry();
    }

    // --- Language ---
    private void ToggleLanguage()
    {
        Language.Apply(Language.IsEnglish ? "ru" : "en");
        settings.Language = Language.Code;
        SaveSettingsSafe();
        ApplyLanguageUi();
        trayDirty = true;
    }

    private void ApplyLanguageUi()
    {
        if (!uiBuilt) return;
        tabBar.SetLabels(Language.Text("Адаптация", "Live"), Language.Text("Зоны", "Zones"), "OBS");
        langBtn.Text = Language.IsEnglish ? "RU" : "EN";

        foreach (var update in languageUpdates)
            update();

        RefreshHotkeyButton();
        UpdateModeAndBadges();
        if (selectedDisplay is { SupportsAdaptation: false })
            diagnosticLabel.Text = selectedDisplay.DiagnosticMessage();
        roiPanel?.ApplyLanguage();
        obsPanel?.ApplyLanguage();
    }

    private void RefreshActivationItems()
    {
        loadingUi = true;
        try
        {
            int idx = (int)settings.ActivationMode;
            activationCombo.Items.Clear();
            activationCombo.Items.Add(Language.Text("Всегда", "Always"));
            activationCombo.Items.Add(Language.Text("Окно Tarkov", "Tarkov Window"));
            activationCombo.Items.Add(Language.Text("Только в рейде", "In Raid (HUD)"));
            activationCombo.SelectedIndex = Math.Clamp(idx, 0, 2);
        }
        finally { loadingUi = false; }
    }

    // --- Hotkeys ---
    private void RefreshHotkeyButton()
    {
        if (!uiBuilt) return;
        hotkeyBtn.Text = capturingHotkey
            ? Language.Text("Нажми клавиши…", "Press keys…")
            : settings.ToggleHotkey?.ToString() ?? Language.Text("Назначить…", "Assign…");
        clearHotkeyBtn.Enabled = !capturingHotkey && settings.ToggleHotkey is not null;
    }

    private void BeginHotkeyCapture()
    {
        if (capturingHotkey) return;
        UnregisterHotkeys();
        try
        {
            physicalShortcuts = new PhysicalShortcuts(Handle, [], () => false, capture: true);
        }
        catch (InvalidOperationException ex)
        {
            RegisterHotkeys();
            SetStatus(ex.Message, error: true);
            return;
        }
        capturingHotkey = true;
        RefreshHotkeyButton();
        SetStatus(Language.Text(
            "Нажми сочетание (например Ctrl+Alt+T или NumPad). Esc — отмена.",
            "Press a shortcut (e.g. Ctrl+Alt+T or NumPad). Press Esc to cancel."));
    }

    private void EndHotkeyCapture()
    {
        if (!capturingHotkey) return;
        capturingHotkey = false;
        UnregisterHotkeys();
        RegisterHotkeys();
        RefreshHotkeyButton();
        SetStatus(Language.Text("Готово.", "Ready."));
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (!capturingHotkey || (keyData & Keys.KeyCode) == Keys.Tab)
            return base.ProcessCmdKey(ref msg, keyData);
        var e = new KeyEventArgs(keyData);
        if (e.KeyCode == Keys.Escape)
        {
            EndHotkeyCapture();
            return true;
        }
        long bits = (long)msg.LParam;
        int key = Hotkey.PhysicalKey((int)e.KeyCode, (uint)(bits >> 16) & 0xFF, (bits & 0x01000000) != 0);
        FinishHotkeyCapture(new Hotkey((e.Alt ? 1U : 0U) | (e.Control ? 2U : 0U) | (e.Shift ? 4U : 0U), key));
        return true;
    }

    private void FinishHotkeyCapture(Hotkey hk)
    {
        if (!hk.IsValid) return;
        settings.ToggleHotkey = hk;
        capturingHotkey = false;
        UnregisterHotkeys();
        RegisterHotkeys();
        RefreshHotkeyButton();
        SaveSettingsSafe();
        SetStatus(Language.Text($"Горячая клавиша вкл/выкл: {hk}.", $"Toggle hotkey set: {hk}."));
    }

    private void RegisterHotkeys()
    {
        if (testMode || capturingHotkey || !IsHandleCreated)
            return;
        UnregisterHotkeys();
        if (settings.ToggleHotkey is not { } hk)
            return;

        if (hk.UsesPhysicalInput)
        {
            physicalBindings[(hk.Modifiers, hk.Key)] = ToggleHotkeyId;
            try
            {
                physicalShortcuts = new PhysicalShortcuts(Handle, physicalBindings, () => ActiveControl is ComboBox);
            }
            catch
            {
                physicalBindings.Clear();
            }
        }
        else if (RegisterHotKey(Handle, ToggleHotkeyId, hk.Modifiers | 0x4000, (uint)hk.Key))
        {
            registeredToggleHotkeyId = ToggleHotkeyId;
        }
        else if (uiBuilt)
        {
            SetStatus(Language.Text(
                $"Сочетание {hk} занято другой программой.",
                $"Shortcut {hk} is already used by another app."), error: true);
        }
        trayDirty = true;
    }

    private void UnregisterHotkeys()
    {
        physicalShortcuts?.Dispose();
        physicalShortcuts = null;
        physicalBindings.Clear();
        if (registeredToggleHotkeyId is { } id)
        {
            UnregisterHotKey(Handle, id);
            registeredToggleHotkeyId = null;
        }
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x0312 && (int)m.WParam == ToggleHotkeyId)
        {
            OnToggleHotkeyPressed();
        }
        else if (m.Msg == PhysicalShortcuts.MessageId && !capturingHotkey)
        {
            uint bits = (uint)m.LParam;
            if (physicalBindings.TryGetValue((bits & 0xFFFF, (int)(bits >> 16)), out int id) && id == ToggleHotkeyId)
                OnToggleHotkeyPressed();
        }
        else if (m.Msg == PhysicalShortcuts.CaptureMessageId && capturingHotkey)
        {
            uint bits = (uint)m.LParam;
            FinishHotkeyCapture(new Hotkey(bits & 0xFFFF, (int)(bits >> 16)));
        }
        base.WndProc(ref m);
    }

    private void OnToggleHotkeyPressed()
    {
        long now = Environment.TickCount64;
        if (now - lastToggleTickMs < 150) return;
        lastToggleTickMs = now;
        ToggleAutoEnabled();
    }

    // --- Tray & Lifecycle ---
    private void PrepareTrayMenu()
    {
        if (trayDirty)
        {
            RefreshTrayMenu();
            trayDirty = false;
        }
        if (trayMenu.Items["Startup"] is ToolStripMenuItem startup)
            startup.Checked = SafeIsStartupEnabled();
    }

    private void RefreshTrayMenu()
    {
        foreach (ToolStripItem item in trayMenu.Items.Cast<ToolStripItem>().ToArray())
            item.Dispose();

        // Compact status header
        string modeText = selectedDisplay switch
        {
            { Hdr: true } => "HDR · MHC2",
            { SupportsMhc2: true } => "ACM · MHC2",
            { SupportsSdrGamma: true } => "SDR",
            _ => "—"
        };
        string statusText = settings.AutoEnabled
            ? Language.Text($"● Tarkov Vision · {modeText}", $"● Tarkov Vision · {modeText}")
            : Language.Text($"○ Tarkov Vision · Пауза", $"○ Tarkov Vision · Paused");
        var headerItem = new ToolStripMenuItem(statusText)
        {
            Enabled = false,
            ForeColor = settings.AutoEnabled ? Theme.Accent : Theme.Muted
        };
        trayMenu.Items.Add(headerItem);

        trayBoldFont ??= new Font(trayMenu.Font, FontStyle.Bold);
        var openItem = new ToolStripMenuItem(Language.Text("Открыть окно", "Open Window"), null, (_, _) => ShowWindow())
        {
            Font = trayBoldFont
        };
        trayMenu.Items.Add(openItem);

        var toggleItem = new ToolStripMenuItem(settings.AutoEnabled
            ? Language.Text("Адаптация: ВКЛ", "Adaptation: ON")
            : Language.Text("Адаптация: ВЫКЛ", "Adaptation: OFF"))
        {
            Checked = settings.AutoEnabled,
            ShortcutKeyDisplayString = settings.ToggleHotkey?.ToString() ?? ""
        };
        toggleItem.Click += (_, _) => ToggleAutoEnabled();
        trayMenu.Items.Add(toggleItem);

        trayMenu.Items.Add(new ToolStripSeparator());
        foreach (var preset in settings.Presets)
        {
            string pid = preset.Id;
            var item = new ToolStripMenuItem(preset.DisplayName.Replace("Auto · ", ""))
            {
                Checked = string.Equals(settings.ActivePresetId, pid, StringComparison.OrdinalIgnoreCase)
            };
            item.Click += (_, _) => SelectPreset(pid);
            trayMenu.Items.Add(item);
        }

        trayMenu.Items.Add(new ToolStripSeparator());

        var obs = GetObsSettings();
        if (!string.IsNullOrWhiteSpace(obs.Source))
        {
            var obsItem = new ToolStripMenuItem(obs.Enabled
                ? Language.Text("OBS-синхро: ВКЛ", "OBS Sync: ON")
                : Language.Text("OBS-синхро: ВЫКЛ", "OBS Sync: OFF"))
            {
                Checked = obs.Enabled
            };
            obsItem.Click += (_, _) =>
            {
                var cur = GetObsSettings();
                SaveObsSettings(cur with { Enabled = !cur.Enabled });
                trayDirty = true;
            };
            trayMenu.Items.Add(obsItem);
        }

        trayMenu.Items.Add(Language.Text("Сброс (1:1)", "Reset (1:1)"), null, (_, _) => ResetLinearGamma());
        var startupItem = new ToolStripMenuItem(Language.Text("Запускать с Windows", "Start with Windows")) { Name = "Startup" };
        startupItem.Click += (_, _) =>
        {
            try
            {
                bool next = !SafeIsStartupEnabled();
                StartupEntry.SetEnabled(next);
                startupItem.Checked = next;
                if (uiBuilt)
                {
                    loadingUi = true;
                    startupCheck.Checked = next;
                    loadingUi = false;
                }
            }
            catch (Exception ex)
            {
                tray.ShowBalloonTip(3000, AppName, ex.Message, ToolTipIcon.Warning);
            }
        };
        trayMenu.Items.Add(startupItem);
        trayMenu.Items.Add(Language.Text("Язык: English", "Language: Русский"), null, (_, _) => ToggleLanguage());
        trayMenu.Items.Add(new ToolStripSeparator());
        trayMenu.Items.Add(Language.Text("Выход (сброс гаммы)", "Exit (restore gamma)"), null, (_, _) => { exiting = true; Close(); });
    }

    private void ShowWindow()
    {
        opening = true;
        try
        {
            Show();
            if (WindowState == FormWindowState.Minimized)
                WindowState = FormWindowState.Normal;
            Activate();
        }
        finally { opening = false; }
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (!opening && WindowState == FormWindowState.Minimized && Visible && tray.Visible)
            BeginInvoke(() =>
            {
                if (!IsDisposed && Visible && WindowState == FormWindowState.Minimized)
                    Hide();
            });
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        if (IsDisposed || !IsHandleCreated) return;
        BeginInvoke(() => LoadDisplays(initial: false));
    }

    private void OnSessionEnding(object sender, SessionEndingEventArgs e)
    {
        StopCaptureWorker();
        smoothTimer.Stop();
        controller.RestoreOriginal();
    }

    // --- Hot-Reload settings.json ---
    private void StartSettingsWatcher()
    {
        if (testMode || settingsWatcher is not null)
            return;
        try
        {
            string dir = Path.GetDirectoryName(AppSettings.DefaultFilePath)!;
            Directory.CreateDirectory(dir);
            settingsWatcher = new FileSystemWatcher(dir, Path.GetFileName(AppSettings.DefaultFilePath))
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
                EnableRaisingEvents = true
            };
            settingsWatcher.Changed += OnSettingsFileChanged;
            settingsWatcher.Created += OnSettingsFileChanged;
            settingsWatcher.Renamed += OnSettingsFileChanged;
        }
        catch { }
    }

    private void OnSettingsFileChanged(object sender, FileSystemEventArgs e)
    {
        if (Environment.TickCount64 - lastSelfSaveMs < 400 || IsDisposed || !IsHandleCreated)
            return;

        BeginInvoke(async () =>
        {
            await Task.Delay(120);
            if (IsDisposed || Environment.TickCount64 - lastSelfSaveMs < 400)
                return;
            try
            {
                var reloaded = AppSettings.Load();
                settings.ActivePresetId = reloaded.ActivePresetId;
                settings.Presets = reloaded.Presets;
                settings.CaptureHz = reloaded.CaptureHz;
                settings.RoiMode = reloaded.RoiMode;
                settings.SetRoiMargins(reloaded.GetRoiMargins());
                settings.EnableInDaylight = reloaded.EnableInDaylight;
                settings.ActivationMode = reloaded.ActivationMode;

                controller.SetEnableInDaylight(settings.EnableInDaylight, settings.GetActivePreset());
                obsSmoother.EnableInDaylight = settings.EnableInDaylight;

                if (uiBuilt)
                {
                    loadingUi = true;
                    daylightToggle.Checked = settings.EnableInDaylight;
                    loadingUi = false;
                    LoadPresetIntoEditor(settings.GetActivePreset());
                    roiPanel?.LoadMargins(settings.GetRoiMargins());
                }
                EvaluateActivationGate(force: true);
                if (settings.AutoEnabled && activationGateOpen && settings.GetActivePreset().IsManual)
                    controller.ApplyManualImmediate(settings.GetActivePreset());
                SetStatus(Language.Text("Настройки обновлены из settings.json.", "Settings hot-reloaded from settings.json."));
            }
            catch { }
        });
    }

    // --- OBS WebSocket 5 Sync ---
    private ObsSettings GetObsSettings()
    {
        if (obsSettings is not null)
            return obsSettings;
        if (testMode)
            return obsSettings = new ObsSettings();
        try { obsSettings = ObsSettings.Load(); }
        catch { obsSettings = new ObsSettings(); }
        return obsSettings;
    }

    private void SaveObsSettings(ObsSettings draft)
    {
        if (!testMode)
            draft.Save();
        obsSettings = draft;
        obsRevision++;
        obsCts?.Cancel();
        CloseObsConnection();
        if (uiBuilt)
            tabBar.SetObsDot(draft.Enabled);

        if (draft.Enabled && !string.IsNullOrWhiteSpace(draft.Source))
        {
            obsPanel?.SetStatus(Language.Text(
                $"Связь с OBS сохранена · источник «{draft.Source}».",
                $"OBS connection saved · source \"{draft.Source}\"."));
            if (settings.AutoEnabled && activationGateOpen)
                PushObsCurrent(force: true);
        }
        else
        {
            obsPanel?.SetStatus(Language.Text("Синхронизация с OBS выключена.", "OBS sync disabled."));
            if (!string.IsNullOrWhiteSpace(draft.Source))
                QueueObsDisable();
        }
    }

    private void UpdateObsCurveLive(ObsCurveSettings curve)
    {
        var current = GetObsSettings();
        var updated = current with { Curve = curve };
        obsSettings = updated;
        if (!testMode)
        {
            try { updated.Save(); }
            catch { }
        }
        if (updated.Enabled && !string.IsNullOrWhiteSpace(updated.Source) && settings.AutoEnabled && activationGateOpen)
            PushObsCurrent(force: true);
    }

    private void PushObsCurrent(bool force)
    {
        var obs = GetObsSettings();
        if (!obs.Enabled || string.IsNullOrWhiteSpace(obs.Source))
            return;
        var activePreset = settings.GetActivePreset();
        var obsPreset = obs.EffectiveCurve.ToPreset(activePreset);
        var stats = controller.Snapshot().Stats;
        var target = AdaptiveSmoother.ComputeTarget(stats, obsPreset);
        obsSmoother.Reset(target);
        int vib = AdaptiveSmoother.ComputeEffectiveVibrance(stats, obsPreset);
        MaybeQueueObsUpdate(target, vib, force);
    }

    private void MaybeQueueObsUpdate(in CurveParams curve, int vibrance, bool force)
    {
        if (obsClosing || testMode)
            return;
        var obs = GetObsSettings();
        if (!obs.Enabled || string.IsNullOrWhiteSpace(obs.Source))
            return;

        if (!obsGate.ShouldQueue(curve, vibrance, Environment.TickCount64, force))
            return;

        obsIdleTimer?.Stop();
        pendingObs = (Disable: false, Curve: curve, Vibrance: vibrance);
        if (!obsSending)
            obsWorkTask = SendObsLoopAsync();
    }

    private void QueueObsDisable()
    {
        if (obsClosing || testMode)
            return;
        var obs = GetObsSettings();
        if (string.IsNullOrWhiteSpace(obs.Source) || (!obsGate.FilterActive && touchedObsSources.Count == 0))
            return;

        obsIdleTimer?.Stop();
        pendingObs = (Disable: true, Curve: CurveParams.Neutral, Vibrance: 50);
        if (!obsSending)
            obsWorkTask = SendObsLoopAsync();
    }

    private void CloseObsConnection()
    {
        obsIdleTimer?.Stop();
        obsConnection?.Dispose();
        obsConnection = null;
    }

    private async Task SendObsLoopAsync()
    {
        obsSending = true;
        try
        {
            while (!IsDisposed && pendingObs is { } job)
            {
                pendingObs = null;
                // The smoothing tick will requeue the latest live state after the backoff.
                // An explicit disable can still run while sending is paused.
                if (!job.Disable && obsGate.IsInBackoff(Environment.TickCount64))
                    continue;

                var obs = GetObsSettings();
                if (string.IsNullOrWhiteSpace(obs.Source))
                    continue;

                long rev = obsRevision;
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                obsCts = timeout;
                try
                {
                    if (obsConnection is { IsOpen: false })
                        CloseObsConnection();

                    if (job.Disable)
                    {
                        obsConnection ??= await ObsConnection.ConnectAsync(obs, timeout.Token);
                        await obsConnection.DisableAsync(obs.Source, timeout.Token);
                        if (rev == obsRevision)
                            obsGate.MarkDisabled();
                    }
                    else
                    {
                        // Connect to OBS BEFORE generating/writing a 512x512 PNG LUT so an offline OBS causes zero disk/CPU waste.
                        bool reused = obsConnection is not null;
                        obsConnection ??= await ObsConnection.ConnectAsync(obs, timeout.Token);

                        bool slotB = obsSlotB;
                        string lutPath = await Task.Run(
                            () => Lut3DGenerator.WriteNextLutPng(job.Curve, job.Vibrance, ref slotB),
                            timeout.Token);
                        obsSlotB = slotB;

                        try
                        {
                            await obsConnection.ApplyLutAsync(obs.Source, lutPath, timeout.Token);
                        }
                        catch (System.Net.WebSockets.WebSocketException) when (reused && !timeout.Token.IsCancellationRequested)
                        {
                            CloseObsConnection();
                            obsConnection = await ObsConnection.ConnectAsync(obs, timeout.Token);
                            await obsConnection.ApplyLutAsync(obs.Source, lutPath, timeout.Token);
                        }

                        // Record applied curve/vibrance ONLY after OBS confirms ApplyLutAsync succeeded.
                        if (rev == obsRevision)
                            obsGate.MarkApplied(job.Curve, job.Vibrance);
                        touchedObsSources[(obs.Port, obs.Source)] = obs;
                    }
                }
                catch (Exception ex)
                {
                    CloseObsConnection();
                    if (rev == obsRevision)
                    {
                        obsGate.MarkFailed(Environment.TickCount64);
                        if (!IsDisposed)
                            obsPanel?.SetStatus(ObsErrors.Message(ex), error: true);
                    }
                }
                finally
                {
                    obsCts = null;
                }
            }
        }
        finally
        {
            obsSending = false;
            if (!IsDisposed && !obsClosing && obsConnection is not null)
            {
                if (obsIdleTimer is null)
                {
                    obsIdleTimer = new System.Windows.Forms.Timer { Interval = 12000 };
                    obsIdleTimer.Tick += (_, _) => CloseObsConnection();
                }
                obsIdleTimer.Start();
            }
        }
    }

    private async Task<string> TakeObsScreenshotAsync(ObsSettings draft)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        using var conn = await ObsConnection.ConnectAsync(draft, timeout.Token);

        var stats = controller.Snapshot().Stats;
        var obsPreset = draft.EffectiveCurve.ToPreset(settings.GetActivePreset());
        var obsCurve = AdaptiveSmoother.ComputeTarget(stats, obsPreset);
        if (settings.AutoEnabled && activationGateOpen && !obsCurve.IsNearNeutral)
        {
            bool slotB = obsSlotB;
            int vibrance = AdaptiveSmoother.ComputeEffectiveVibrance(stats, obsPreset);
            string lutPath = await Task.Run(
                () => Lut3DGenerator.WriteNextLutPng(obsCurve, vibrance, ref slotB),
                timeout.Token);
            obsSlotB = slotB;
            await conn.ApplyLutAsync(draft.Source, lutPath, timeout.Token);
            touchedObsSources[(draft.Port, draft.Source)] = draft;
            obsGate.MarkApplied(obsCurve, vibrance);
            await Task.Delay(60, timeout.Token);
        }

        string fileName = $"TarkovVision_{DateTime.Now:yyyyMMdd_HHmmss}.png";
        string fullPath = Path.Combine(ObsPanel.ScreenshotFolder, fileName);
        await conn.SaveScreenshotAsync(draft.Source, fullPath, timeout.Token);
        return fullPath;
    }

    private async Task FinishObsExitAsync()
    {
        if (obsWorkTask is { } task)
        {
            try { await task; }
            catch { }
        }
        CloseObsConnection();

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        foreach (var (key, target) in touchedObsSources.ToArray())
        {
            try
            {
                using var conn = await ObsConnection.ConnectAsync(target, timeout.Token);
                await conn.DisableAsync(target.Source, timeout.Token);
                touchedObsSources.Remove(key);
            }
            catch { }
        }

        obsCleanupDone = true;
        Close();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (exiting && !obsCleanupDone && e.CloseReason == CloseReason.UserClosing
            && (obsClosing || obsSending || touchedObsSources.Count > 0))
        {
            e.Cancel = true;
            if (!obsClosing)
            {
                obsClosing = true;
                pendingObs = null;
                BeginInvoke(async () => await FinishObsExitAsync());
            }
            base.OnFormClosing(e);
            return;
        }

        if (!exiting && !testMode && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            EndHotkeyCapture();
            Hide();
            base.OnFormClosing(e);
            return;
        }

        StopCaptureWorker();
        smoothTimer.Stop();
        controller.RestoreOriginal();
        UnregisterHotkeys();
        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
            SystemEvents.SessionEnding -= OnSessionEnding;
            settingsWatcher?.Dispose();
            settingsWatcher = null;
            obsCts?.Cancel();
            CloseObsConnection();
            obsIdleTimer?.Dispose();
            obsIdleTimer = null;
            StopCaptureWorker();
            smoothTimer.Dispose();
            UnregisterHotkeys();
            controller.Dispose();
            tray.Dispose();
            trayMenu.Dispose();
            trayBoldFont?.Dispose();
            trayBoldFont = null;
            uiTips.Dispose();
        }
        base.Dispose(disposing);
    }

    // --- UI Helpers ---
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

    private Label AddStatTile(TableLayoutPanel parent, int col, int row, Func<string> getTitle, Color valueColor, Color? leftAccentBar = null)
    {
        var box = new VisionCard(Theme.SurfaceDeep, cornerRadius: 9, leftAccentBar: leftAccentBar)
        {
            Dock = DockStyle.Fill,
            Margin = new Padding(3),
            Padding = new Padding(leftAccentBar.HasValue ? 11 : 9, 4, 8, 4)
        };
        var caption = new Label { Dock = DockStyle.Top, Height = 16, ForeColor = Theme.Muted, Font = new Font("Segoe UI", 8F), BackColor = Theme.SurfaceDeep };
        var value = new Label { Dock = DockStyle.Fill, ForeColor = valueColor, Font = new Font("Segoe UI Semibold", 11F, FontStyle.Bold), Text = "—", BackColor = Theme.SurfaceDeep };
        languageUpdates.Add(() => caption.Text = getTitle());
        box.Controls.Add(value);
        box.Controls.Add(caption);
        parent.Controls.Add(box, col, row);
        return value;
    }

    private void AddHelp(string ru, string en, params Control[] controls) =>
        languageUpdates.Add(() => Theme.SetHelp(uiTips, ru, en, controls));

    private (Label Title, VisionSlider Slider) AddSliderRow(
        TableLayoutPanel parent, int row, Func<string> getTitle, int min, int max, Func<int, string> format,
        string helpRu, string helpEn)
    {
        var title = MakeRowLabel();
        languageUpdates.Add(() => title.Text = getTitle());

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
            OnSliderEdited();
        };
        AddHelp(helpRu, helpEn, title, slider, badge);

        parent.Controls.Add(title, 0, row);
        parent.Controls.Add(slider, 1, row);
        parent.Controls.Add(badge, 2, row);
        return (title, slider);
    }

    private void DrawMonitorItem(object? sender, DrawItemEventArgs e)
    {
        if (e.Index < 0) return;
        bool selected = (e.State & DrawItemState.Selected) != 0;
        using var bg = new SolidBrush(selected ? Theme.Selected : Theme.Field);
        e.Graphics.FillRectangle(bg, e.Bounds);
        if (monitorCombo.Items[e.Index] is DisplayInfo d)
        {
            string tag = d.SupportsSdrGamma ? "SDR" : d.Hdr ? "HDR · MHC2" : d.SupportsMhc2 ? "ACM · MHC2" : "MIRROR";
            string text = $"{d}  [{tag}]";
            TextRenderer.DrawText(e.Graphics, text, e.Font ?? Font, Rectangle.Inflate(e.Bounds, -8, 0),
                d.SupportsAdaptation ? Theme.Text : Theme.Warning,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }
    }

    private void DrawActivationItem(object? sender, DrawItemEventArgs e)
    {
        if (e.Index < 0) return;
        bool selected = (e.State & DrawItemState.Selected) != 0;
        using var bg = new SolidBrush(selected ? Theme.Selected : Theme.Field);
        e.Graphics.FillRectangle(bg, e.Bounds);
        TextRenderer.DrawText(e.Graphics, activationCombo.GetItemText(activationCombo.Items[e.Index]), e.Font ?? Font,
            Rectangle.Inflate(e.Bounds, -8, 0), Theme.Text,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
    }

    private void SetStatus(string message, bool error = false)
    {
        if (!uiBuilt) return;
        statusLabel.ForeColor = error ? Theme.Error : Theme.Muted;
        statusLabel.Text = message;
    }

    private void SaveSettingsSafe()
    {
        if (testMode) return;
        try
        {
            lastSelfSaveMs = Environment.TickCount64;
            settings.Save();
        }
        catch { }
    }

    private static bool SafeIsStartupEnabled()
    {
        try { return StartupEntry.IsEnabled(); }
        catch { return false; }
    }

    // --- Automated Self-Check Hooks ---
    internal string CheckUi(string screenshotPath)
    {
        // Push realistic dark Factory stats so the live curve visualization renders actively in screenshot
        var mockScene = Tests.SelfTests.BuildSyntheticScene("cage");
        var stats = FrameAnalyzer.AnalyzeBitmap(mockScene, RoiMode.TarkovMasked, 20, 95);
        mockScene.Dispose();
        controller.SetEnabled(true, settings.GetActivePreset());
        controller.PushStats(stats, settings.GetActivePreset());
        controller.TickSmooth(3.0, settings.GetActivePreset());
        RefreshLiveTelemetry();
        Application.DoEvents();

        using (var bmp = new Bitmap(Width, Height))
        {
            DrawToBitmap(bmp, new Rectangle(Point.Empty, bmp.Size));
            bmp.Save(screenshotPath, System.Drawing.Imaging.ImageFormat.Png);
        }

        // Test Zones tab + screenshot
        SwitchTab(AppTab.Zones);
        Application.DoEvents();
        if (roiPanel is null || !roiPanel.Visible)
            throw new InvalidOperationException("Zones tab failed to open.");
        string zonesPath = Path.ChangeExtension(screenshotPath, ".zones.png");
        using (var bmp = new Bitmap(Width, Height))
        {
            DrawToBitmap(bmp, new Rectangle(Point.Empty, bmp.Size));
            bmp.Save(zonesPath, System.Drawing.Imaging.ImageFormat.Png);
        }

        // Test OBS tab + Copy from Live button + screenshot
        SwitchTab(AppTab.Obs);
        Application.DoEvents();
        if (obsPanel is null || !obsPanel.Visible)
            throw new InvalidOperationException("OBS tab failed to open.");
        ((Button)obsPanel.Controls.Find("ObsCopyFromLive", true).Single()).PerformClick();
        Application.DoEvents();
        string obsPath = Path.ChangeExtension(screenshotPath, ".obs.png");
        using (var bmp = new Bitmap(Width, Height))
        {
            DrawToBitmap(bmp, new Rectangle(Point.Empty, bmp.Size));
            bmp.Save(obsPath, System.Drawing.Imaging.ImageFormat.Png);
        }

        SwitchTab(AppTab.Live);
        Application.DoEvents();

        // Test hotkey capture & language toggle
        hotkeyBtn.PerformClick();
        if (!capturingHotkey)
            throw new InvalidOperationException("Hotkey capture did not start.");
        var msg = new Message();
        ProcessCmdKey(ref msg, Keys.Control | Keys.Shift | Keys.F9);
        if (capturingHotkey || settings.ToggleHotkey != new Hotkey(6, (int)Keys.F9))
            throw new InvalidOperationException("Hotkey capture failed for Ctrl+Shift+F9.");

        bool wasEn = Language.IsEnglish;
        var tooltipControls = new List<Control>();
        CollectTooltipControls(this, tooltipControls);
        var originalTips = tooltipControls.Select(uiTips.GetToolTip).ToArray();
        int missingTip = Array.FindIndex(originalTips, string.IsNullOrWhiteSpace);
        if (tooltipControls.Count == 0 || missingTip >= 0)
            throw new InvalidOperationException(missingTip < 0 ? "No tooltip targets found."
                : $"Missing tooltip for {tooltipControls[missingTip].GetType().Name} '{tooltipControls[missingTip].Text}'.");
        langBtn.PerformClick();
        if (Language.IsEnglish == wasEn)
            throw new InvalidOperationException("Language toggle did not switch.");
        if (tooltipControls.Where((control, index) => uiTips.GetToolTip(control) == originalTips[index]).Any())
            throw new InvalidOperationException("Some tooltips did not change language.");
        langBtn.PerformClick();
        if (Language.IsEnglish != wasEn)
            throw new InvalidOperationException("Language toggle did not restore.");

        return $"OK: UI + CurveGraph + OBS Graphics/Copy + ActivationMode + HotkeyCapture + LanguageToggle. Monitors: {monitorCombo.Items.Count}. Localized tooltips: {tooltipControls.Count}.";
    }

    private static void CollectTooltipControls(Control parent, List<Control> targets)
    {
        foreach (Control child in parent.Controls)
        {
            if (child is VisionButton or GitHubButton or TrackBar or ComboBox or CheckBox or TextBox
                or VisionToggleSwitch or SegmentedTabBar or RoiEditorControl)
                targets.Add(child);
            CollectTooltipControls(child, targets);
        }
    }

    internal string CheckTrayStartup()
    {
        bool everShown = false;
        VisibleChanged += (_, _) => everShown |= Visible;
        Start(trayOnly: true);
        Application.DoEvents();
        if (!IsHandleCreated || !tray.Visible || Visible || everShown || uiBuilt)
            throw new InvalidOperationException("Tray startup did not stay hidden and deferred.");
        PrepareTrayMenu();
        if (trayMenu.Items["Startup"] is not ToolStripMenuItem)
            throw new InvalidOperationException("Startup tray item missing.");
        ShowWindow();
        Application.DoEvents();
        if (!Visible || !uiBuilt)
            throw new InvalidOperationException("Window failed to open from tray.");
        exiting = true;
        Close();
        return "OK: Tray startup hidden, deferred UI, tray menu, open & clean exit.";
    }

    [DllImport("user32.dll")] private static extern bool RegisterHotKey(nint window, int id, uint mod, uint key);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(nint window, int id);

    private sealed class NoOpDisplayOutput : IDisplayOutput
    {
        private ushort[] ramp = Gamma.LinearRamp();
        private int vibrance = 50;
        public ushort[] ReadGamma() => (ushort[])ramp.Clone();
        public void WriteGamma(ushort[] next, ushort[]? baseline = null) => ramp = (ushort[])next.Clone();
        public int? ReadVibrancePercent() => vibrance;
        public void WriteVibrancePercent(int percent) => vibrance = percent;
        public void RestoreVibrance() => vibrance = 50;
        public void Dispose() { }
    }
}
