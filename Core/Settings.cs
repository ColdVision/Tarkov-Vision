using System.Text.Json;

namespace TarkovVision.Core;

internal sealed record VisionPreset(
    string Id,
    string NameRu,
    string NameEn,
    bool IsManual,
    int MaxShadowLift,
    int MaxGamma,
    int MaxHighlightRolloff,
    int Contrast,
    int TargetShadow,
    int ShadowPercentile,
    int HighlightPercentile,
    int AttackMs,
    int ReleaseMs,
    int Vibrance)
{
    internal string DisplayName => Language.Text(NameRu, NameEn);
    public override string ToString() => DisplayName;
}

internal sealed class AppSettings
{
    internal static readonly string DefaultFilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "TarkovVision", "settings.json");
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public int Version { get; set; } = 2;
    public string? DisplayId { get; set; }
    public string? Language { get; set; }
    public string ActivePresetId { get; set; } = "balanced";
    public bool AutoEnabled { get; set; } = true;
    public bool EnableInDaylight { get; set; } = false;
    public int CaptureHz { get; set; } = 4;
    public RoiMode RoiMode { get; set; } = RoiMode.TarkovMasked;
    public double RoiTop { get; set; } = 0.30;
    public double RoiBottom { get; set; } = 0.10;
    public double RoiLeft { get; set; } = 0.0;
    public double RoiRight { get; set; } = 0.0;
    public ActivationMode ActivationMode { get; set; } = ActivationMode.Always;
    public Hotkey? ToggleHotkey { get; set; } = Hotkey.DefaultToggle;
    public Hotkey? RestoreHotkey { get; set; }
    public List<VisionPreset> Presets { get; set; } = DefaultPresets();

    internal static List<VisionPreset> DefaultPresets() =>
    [
        new("balanced", "Auto · Сбалансированный", "Auto · Balanced", false,
            MaxShadowLift: 75, MaxGamma: 135, MaxHighlightRolloff: 70, Contrast: 26,
            TargetShadow: 16, ShadowPercentile: 20, HighlightPercentile: 95,
            AttackMs: 200, ReleaseMs: 1100, Vibrance: 62),
        new("night", "Auto · Ночной рейд", "Auto · Night Raid", false,
            MaxShadowLift: 95, MaxGamma: 152, MaxHighlightRolloff: 80, Contrast: 24,
            TargetShadow: 20, ShadowPercentile: 20, HighlightPercentile: 95,
            AttackMs: 160, ReleaseMs: 950, Vibrance: 58),
        new("subtle", "Auto · Мягкий", "Auto · Subtle", false,
            MaxShadowLift: 50, MaxGamma: 120, MaxHighlightRolloff: 55, Contrast: 20,
            TargetShadow: 14, ShadowPercentile: 20, HighlightPercentile: 95,
            AttackMs: 220, ReleaseMs: 1250, Vibrance: 56),
        new("manual", "Ручной режим", "Manual Mode", true,
            MaxShadowLift: 65, MaxGamma: 128, MaxHighlightRolloff: 55, Contrast: 24,
            TargetShadow: 16, ShadowPercentile: 20, HighlightPercentile: 95,
            AttackMs: 200, ReleaseMs: 1000, Vibrance: 60)
    ];

    internal RoiMargins GetRoiMargins() => new RoiMargins(RoiTop, RoiBottom, RoiLeft, RoiRight).Normalized();

    internal void SetRoiMargins(RoiMargins margins)
    {
        var m = margins.Normalized();
        RoiTop = Math.Round(m.Top, 3);
        RoiBottom = Math.Round(m.Bottom, 3);
        RoiLeft = Math.Round(m.Left, 3);
        RoiRight = Math.Round(m.Right, 3);
    }

    internal VisionPreset GetActivePreset() =>
        Presets.FirstOrDefault(p => string.Equals(p.Id, ActivePresetId, StringComparison.OrdinalIgnoreCase))
        ?? Presets[0];

    internal void UpdatePreset(VisionPreset updated)
    {
        int idx = Presets.FindIndex(p => string.Equals(p.Id, updated.Id, StringComparison.OrdinalIgnoreCase));
        if (idx >= 0)
            Presets[idx] = updated;
        else
            Presets.Add(updated);
    }

    internal static AppSettings Load(string? path = null)
    {
        path ??= DefaultFilePath;
        if (!File.Exists(path))
            return new AppSettings();

        var loaded = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path))
            ?? throw new InvalidDataException(global::TarkovVision.Core.Language.Text(
                "Файл настроек пуст.", "The settings file is empty."));

        if (loaded.Language is not null)
            global::TarkovVision.Core.Language.Apply(loaded.Language);

        if (loaded.Presets is null || loaded.Presets.Count == 0)
            loaded.Presets = DefaultPresets();
        else
            loaded.Presets = loaded.Presets.Select(ClampPreset).ToList();

        loaded.CaptureHz = Math.Clamp(loaded.CaptureHz, 1, 10);
        if (loaded.ToggleHotkey is { IsValid: false })
            loaded.ToggleHotkey = Hotkey.DefaultToggle;
        if (loaded.RestoreHotkey is { IsValid: false })
            loaded.RestoreHotkey = null;
        if (!Enum.IsDefined(loaded.RoiMode))
            loaded.RoiMode = RoiMode.TarkovMasked;
        loaded.SetRoiMargins(loaded.GetRoiMargins());
        if (!Enum.IsDefined(loaded.ActivationMode))
            loaded.ActivationMode = ActivationMode.Always;
        return loaded;
    }

    internal void Save(string? path = null)
    {
        path ??= DefaultFilePath;
        Version = 2;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(this, Json));
        File.Move(temp, path, overwrite: true);
    }

    private static VisionPreset ClampPreset(VisionPreset p) => p with
    {
        MaxShadowLift = Math.Clamp(p.MaxShadowLift, 0, 100),
        MaxGamma = Math.Clamp(p.MaxGamma, 100, 180),
        MaxHighlightRolloff = Math.Clamp(p.MaxHighlightRolloff, 0, 100),
        Contrast = Math.Clamp(p.Contrast, 0, 50),
        TargetShadow = Math.Clamp(p.TargetShadow, 8, 28),
        ShadowPercentile = Math.Clamp(p.ShadowPercentile, 10, 30),
        HighlightPercentile = Math.Clamp(p.HighlightPercentile, 85, 99),
        AttackMs = Math.Clamp(p.AttackMs, 60, 1000),
        ReleaseMs = Math.Clamp(p.ReleaseMs, 200, 3000),
        Vibrance = Math.Clamp(p.Vibrance, 0, 100)
    };
}
