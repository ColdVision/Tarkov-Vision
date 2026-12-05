namespace TarkovVision.Core;

internal sealed class AdaptiveSmoother
{
    private FrameStats? anchoredStats;
    private VisionPreset? lastPreset;
    private CurveParams target = CurveParams.Neutral;
    private CurveParams current = CurveParams.Neutral;
    private bool daylightSuppressed;

    internal CurveParams Current => current;
    internal CurveParams Target => target;
    internal bool EnableInDaylight { get; set; } = true;
    internal bool IsDaylightSuppressed => daylightSuppressed;

    internal void Reset(CurveParams? initial = null)
    {
        anchoredStats = null;
        lastPreset = null;
        daylightSuppressed = false;
        var val = initial ?? CurveParams.Neutral;
        target = val;
        current = val;
    }

    private bool ShouldSuppressDaylight(in FrameStats stats)
    {
        if (EnableInDaylight)
        {
            daylightSuppressed = false;
            return false;
        }

        if (!daylightSuppressed)
        {
            // Lock to 1:1 on bright outdoor daylight scenes
            if (stats.MedianP50 >= 0.19 || (stats.ShadowP >= 0.11 && stats.MedianP50 >= 0.16))
                daylightSuppressed = true;
        }
        else
        {
            // Wake up only when entering genuinely dark interiors / bunkers / night raids
            if (stats.MedianP50 <= 0.125 && stats.ShadowP <= 0.085)
                daylightSuppressed = false;
        }

        return daylightSuppressed;
    }

    internal CurveParams ForceTarget(in FrameStats stats, VisionPreset preset, bool snapMostly = false)
    {
        anchoredStats = stats;
        lastPreset = preset;
        target = (!preset.IsManual && ShouldSuppressDaylight(stats))
            ? CurveParams.Neutral
            : ComputeTarget(stats, preset);
        if (snapMostly)
            current = CurveParams.Lerp(current, target, 0.80);
        return target;
    }

    internal CurveParams UpdateTarget(in FrameStats stats, VisionPreset preset)
    {
        if (preset.IsManual)
        {
            daylightSuppressed = false;
            anchoredStats = stats;
            lastPreset = preset;
            target = ComputeTarget(stats, preset);
            return target;
        }

        if (ShouldSuppressDaylight(stats))
        {
            anchoredStats = stats;
            lastPreset = preset;
            target = CurveParams.Neutral;
            return target;
        }

        // If user edited any slider or switched preset, bypass deadband immediately!
        bool presetChanged = lastPreset != preset;

        // Hysteresis deadband prevents micro-flicker from grass sway, FPS counter, or daytime sky glances.
        if (!presetChanged && anchoredStats is { } prev)
        {
            bool daylight = (prev.MedianP50 >= 0.14 || prev.HighlightP >= 0.45) && stats.P99 < 0.90;
            double shTh = daylight ? 0.026 : 0.010;
            double midTh = daylight ? 0.040 : 0.015;
            double hiTh = daylight ? 0.080 : 0.020;
            double spTh = daylight ? 0.120 : 0.030;

            bool shadowMoved = Math.Abs(stats.ShadowP - prev.ShadowP) >= shTh;
            bool midMoved = Math.Abs(stats.MedianP50 - prev.MedianP50) >= midTh;
            bool hiMoved = Math.Abs(stats.HighlightP - prev.HighlightP) >= hiTh;
            bool spikeMoved = Math.Abs(stats.P99 - prev.P99) >= spTh;
            double shadowDelta = stats.ShadowP - prev.ShadowP;
            double medianDelta = stats.MedianP50 - prev.MedianP50;
            bool coherentChange = (shadowDelta >= 0.023 && medianDelta >= 0.030)
                || (shadowDelta <= -0.023 && medianDelta <= -0.030);
            if (!coherentChange && !shadowMoved && !midMoved && !hiMoved && !spikeMoved)
                return target;

            var candidate = ComputeTarget(stats, preset);
            if (daylight && !coherentChange && candidate.MaxDelta(target) < 0.075)
                return target;

            anchoredStats = stats;
            lastPreset = preset;
            target = candidate;
            return target;
        }

        anchoredStats = stats;
        lastPreset = preset;
        target = ComputeTarget(stats, preset);
        return target;
    }

    internal CurveParams Step(double dtSeconds, VisionPreset preset)
    {
        if (dtSeconds <= 0)
            return current;

        if (preset.IsManual)
        {
            double manualAlpha = 1.0 - Math.Exp(-dtSeconds / 0.09);
            current = new CurveParams(
                MoveChannel(current.ShadowLift, target.ShadowLift, manualAlpha),
                MoveChannel(current.Gamma, target.Gamma, manualAlpha),
                MoveChannel(current.HighlightRolloff, target.HighlightRolloff, manualAlpha),
                MoveChannel(current.Contrast, target.Contrast, manualAlpha),
                MoveChannel(current.BlackAnchor, target.BlackAnchor, manualAlpha),
                MoveChannel(current.NightGain, target.NightGain, manualAlpha));
            return current;
        }

        double attackTau = Math.Max(0.05, preset.AttackMs / 1000.0);
        double releaseTau = Math.Max(0.15, preset.ReleaseMs / 1000.0);
        double fastAlpha = 1.0 - Math.Exp(-dtSeconds / attackTau);
        double slowAlpha = 1.0 - Math.Exp(-dtSeconds / releaseTau);

        double urgency = Math.Max(
            Math.Clamp((current.ShadowLift - target.ShadowLift - 0.08) / 0.22, 0.0, 1.0),
            Math.Clamp((target.HighlightRolloff - current.HighlightRolloff - 0.12) / 0.25, 0.0, 1.0));
        if (anchoredStats is { } stats)
            urgency = Math.Max(urgency, Math.Clamp((stats.P99 - 0.80) / 0.16, 0.0, 1.0));
        double downAlpha = slowAlpha + (fastAlpha - slowAlpha) * urgency;

        double slAlpha = target.ShadowLift < current.ShadowLift ? downAlpha : slowAlpha;
        double gmAlpha = target.Gamma < current.Gamma ? downAlpha : slowAlpha;
        double hrAlpha = target.HighlightRolloff > current.HighlightRolloff ? downAlpha : slowAlpha;
        double ctAlpha = target.Contrast < current.Contrast ? downAlpha : slowAlpha;
        double baAlpha = target.BlackAnchor < current.BlackAnchor ? downAlpha : slowAlpha;
        double ngAlpha = target.NightGain < current.NightGain ? downAlpha : slowAlpha;

        var proposed = new CurveParams(
            MoveChannel(current.ShadowLift, target.ShadowLift, slAlpha),
            MoveChannel(current.Gamma, target.Gamma, gmAlpha),
            MoveChannel(current.HighlightRolloff, target.HighlightRolloff, hrAlpha),
            MoveChannel(current.Contrast, target.Contrast, ctAlpha),
            MoveChannel(current.BlackAnchor, target.BlackAnchor, baAlpha),
            MoveChannel(current.NightGain, target.NightGain, ngAlpha));
        double delta = proposed.MaxDelta(current);
        const double maxChangePerSecond = 1.4;
        double maxStep = maxChangePerSecond * dtSeconds;
        current = delta > maxStep ? CurveParams.Lerp(current, proposed, maxStep / delta) : proposed;
        return current;
    }

    internal static CurveParams ComputeTarget(in FrameStats stats, VisionPreset preset)
    {
        double maxSl = preset.MaxShadowLift / 100.0;
        double maxGamma = preset.MaxGamma / 100.0;
        double maxHr = preset.MaxHighlightRolloff / 100.0;
        double maxContrast = preset.Contrast / 100.0;

        if (preset.IsManual)
        {
            double manualAnchor = 0.015 * Math.Clamp(maxSl / 0.60, 0.0, 1.0);
            return new CurveParams(maxSl, maxGamma, maxHr, maxContrast, manualAnchor, 0.0);
        }

        double targetShadow = preset.TargetShadow / 100.0;
        double darkNeed = Math.Clamp((targetShadow - stats.ShadowP) / Math.Max(0.05, targetShadow - 0.02), 0.0, 1.0);
        double midNeed = Math.Clamp((0.24 - stats.MedianP50) / 0.20, 0.0, 1.0);
        double brightPressure = Math.Clamp((stats.HighlightP - 0.28) / 0.52, 0.0, 1.0);
        double glareSpike = Math.Clamp((stats.P99 - 0.80) / 0.18, 0.0, 1.0);
        double combinedBright = Math.Max(brightPressure, 0.75 * glareSpike);

        double shadowLift = maxSl * Math.Clamp(darkNeed * (1.0 - 0.22 * combinedBright), 0.0, 1.0);
        double gamma = 1.0 + (maxGamma - 1.0) * Math.Clamp(midNeed * (0.95 - 0.52 * combinedBright), 0.0, 1.0);
        double slRatio = maxSl > 0.01 ? shadowLift / maxSl : 0.0;
        double highlightRolloff = maxHr * Math.Clamp(0.15 * slRatio + 0.85 * combinedBright, 0.0, 1.0);
        // Keep strong contrast even in overcast daytime raids (instead of dropping contrast when shadows aren't pitch-black)
        double contrast = maxContrast * Math.Clamp(0.75 + 0.25 * slRatio, 0.0, 1.0);

        // Adaptive Night Range Stretch: triggers ONLY when the entire frame is dark & narrow with no bright lights
        double span = Math.Max(0.0, stats.HighlightP - stats.P01);
        double noBrights = Math.Clamp((0.22 - stats.HighlightP) / 0.12, 0.0, 1.0);
        double narrow = Math.Clamp((0.14 - span) / 0.10, 0.0, 1.0);
        double nightFactor = noBrights * narrow;
        double nightGain = nightFactor * maxSl;

        // Anti-haze black anchor: normally capped at 0.022, in narrow night scenes allowed up to 0.068 (0.90*P01)
        double maxAnchor = 0.022 + 0.046 * nightFactor;
        double anchorScale = 0.78 + 0.12 * nightFactor;
        double blackAnchor = Math.Clamp(stats.P01 * anchorScale, 0.0, maxAnchor) * Math.Clamp(shadowLift / 0.40, 0.0, 1.0);

        return new CurveParams(shadowLift, gamma, highlightRolloff, contrast, blackAnchor, nightGain);
    }

    internal static int ComputeEffectiveVibrance(in FrameStats stats, VisionPreset preset)
    {
        if (preset.IsManual || preset.Vibrance <= 50 || stats.SampleCount == 0)
            return preset.Vibrance;
        // In pitch-black basements (P50 < 0.06), slightly ease extra vibrance above 50% to avoid color noise;
        // in daylight/overcast outdoor scenes (P50 >= 0.12), apply full vivid vibrance.
        double daylightFactor = Math.Clamp((stats.MedianP50 - 0.04) / 0.08, 0.0, 1.0);
        double scale = 0.65 + 0.35 * daylightFactor;
        return Math.Clamp((int)Math.Round(50.0 + (preset.Vibrance - 50) * scale), 0, 100);
    }

    private static double MoveChannel(double from, double to, double alpha)
    {
        if (Math.Abs(to - from) < 0.0005)
            return to;
        return from + (to - from) * alpha;
    }
}

internal interface IDisplayOutput : IDisposable
{
    bool UsesDirectCurve => false;
    bool NeedsCurveTick => false;
    ushort[] ReadGamma();
    void WriteGamma(ushort[] ramp, ushort[]? baseline = null);
    int? ReadVibrancePercent();
    void WriteVibrancePercent(int percent);
    void RestoreVibrance();
    void ApplyCurve(in CurveParams curve, int vibrancePercent, VisionPreset? preset = null, bool force = false) { }
    void RestoreOriginal() { }
    void ResetToCleanDefault() { }
}

internal sealed class HardwareDisplayOutput : IDisposable, IDisplayOutput
{
    private readonly DisplayInfo display;
    private readonly Gamma gamma;
    private readonly Vibrance? vibrance;
    private readonly Vibrance.Info? originalVibrance;

    internal HardwareDisplayOutput(DisplayInfo display, Vibrance? sharedVibrance)
    {
        this.display = display;
        gamma = new Gamma(display.Source);
        if (!display.IsAmd && sharedVibrance is not null)
        {
            try
            {
                originalVibrance = sharedVibrance.Read(display.Source);
                vibrance = sharedVibrance;
            }
            catch
            {
                vibrance = null;
            }
        }
    }

    public ushort[] ReadGamma() => gamma.Read();
    public void WriteGamma(ushort[] ramp, ushort[]? baseline = null) => gamma.Write(ramp, baseline);

    public int? ReadVibrancePercent() =>
        originalVibrance is { } info ? Vibrance.RawToPercent(info) : null;

    public void WriteVibrancePercent(int percent)
    {
        if (vibrance is null || originalVibrance is not { } info)
            return;
        int raw = Vibrance.PercentToRaw(percent, info);
        vibrance.WriteRaw(display.Source, raw);
    }

    public void RestoreVibrance()
    {
        if (vibrance is null || originalVibrance is not { } info)
            return;
        try { vibrance.WriteRaw(display.Source, info.Current); }
        catch { }
    }

    public void Dispose() => gamma.Dispose();
}

internal sealed class AdaptiveController : IDisposable
{
    private readonly Lock sync = new();
    private readonly AdaptiveSmoother smoother = new();
    private readonly Func<DisplayInfo, IDisplayOutput> outputFactory;

    private DisplayInfo? activeDisplay;
    private IDisplayOutput? output;
    private ushort[]? baselineRamp;
    private int? originalVibrancePercent;
    private int? lastAppliedVibrance;
    private CurveParams lastAppliedCurve = CurveParams.Neutral;
    private FrameStats lastStats = FrameStats.Empty;
    private long statsVersion;
    private bool enabled;
    private bool disposed;

    internal AdaptiveController(Func<DisplayInfo, IDisplayOutput>? outputFactory = null)
    {
        this.outputFactory = outputFactory ?? (d => d.SupportsMhc2
            ? new Mhc2DisplayOutput(d)
            : new HardwareDisplayOutput(d, Vibrance.TryCreate()));
    }

    internal (bool Enabled, DisplayInfo? Display, FrameStats Stats, CurveParams Current, CurveParams Target, ushort[]? Baseline, long StatsVersion) Snapshot()
    {
        lock (sync)
            return (enabled, activeDisplay, lastStats, smoother.Current, smoother.Target, baselineRamp, statsVersion);
    }

    internal void BindDisplay(DisplayInfo? display, bool forceRebind = false)
    {
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!forceRebind && activeDisplay?.Id == display?.Id && activeDisplay?.Compatibility == display?.Compatibility && output is not null)
                return;

            RestoreInternal();
            output?.Dispose();
            output = null;
            baselineRamp = null;
            originalVibrancePercent = null;
            lastAppliedVibrance = null;
            activeDisplay = display;
            smoother.Reset();
            lastAppliedCurve = CurveParams.Neutral;

            if (display is { SupportsAdaptation: true })
            {
                output = outputFactory(display);
                baselineRamp = output.ReadGamma();
                originalVibrancePercent = output.ReadVibrancePercent();
            }
        }
    }

    internal void SetEnabled(bool active, VisionPreset preset)
    {
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            enabled = active;
            if (!active)
            {
                RestoreInternal();
                smoother.Reset();
                return;
            }

            if (activeDisplay is { SupportsAdaptation: true } && output is null)
            {
                output = outputFactory(activeDisplay);
                baselineRamp = output.ReadGamma();
                originalVibrancePercent = output.ReadVibrancePercent();
            }

            if (preset.IsManual)
            {
                var target = AdaptiveSmoother.ComputeTarget(lastStats, preset);
                smoother.Reset(target);
                ApplyOutputsLocked(target, preset.Vibrance, preset, force: true);
            }
            else if (lastStats.SampleCount > 0)
            {
                smoother.ForceTarget(lastStats, preset);
            }
        }
    }

    internal void RefreshPresetImmediate(VisionPreset preset)
    {
        lock (sync)
        {
            if (disposed || !enabled || output is null || baselineRamp is null)
                return;
            if (preset.IsManual)
            {
                var target = AdaptiveSmoother.ComputeTarget(lastStats, preset);
                smoother.Reset(target);
                ApplyOutputsLocked(target, preset.Vibrance, preset, force: true);
            }
            else if (lastStats.SampleCount > 0)
            {
                smoother.ForceTarget(lastStats, preset, snapMostly: true);
                int vib = AdaptiveSmoother.ComputeEffectiveVibrance(lastStats, preset);
                ApplyOutputsLocked(smoother.Current, vib, preset, force: true);
            }
        }
    }

    internal void SetEnableInDaylight(bool enable, VisionPreset preset)
    {
        lock (sync)
        {
            smoother.EnableInDaylight = enable;
            if (!disposed && enabled && lastStats.SampleCount > 0)
                smoother.ForceTarget(lastStats, preset, snapMostly: false);
        }
    }

    internal void PushStats(in FrameStats stats, VisionPreset preset)
    {
        lock (sync)
        {
            lastStats = stats;
            statsVersion++;
            if (enabled)
                smoother.UpdateTarget(stats, preset);
        }
    }

    internal void TickSmooth(double dtSeconds, VisionPreset preset)
    {
        lock (sync)
        {
            if (disposed || !enabled || output is null || baselineRamp is null)
                return;

            if (preset.IsManual)
                smoother.UpdateTarget(lastStats, preset);

            var next = smoother.Step(dtSeconds, preset);
            int targetVibrance = AdaptiveSmoother.ComputeEffectiveVibrance(lastStats, preset);
            bool curveChanged = next.MaxDelta(lastAppliedCurve) >= 0.002;
            bool vibranceSupported = output.UsesDirectCurve || originalVibrancePercent is not null;
            bool vibranceChanged = vibranceSupported && lastAppliedVibrance != targetVibrance;

            if (curveChanged || vibranceChanged || output.NeedsCurveTick)
                ApplyOutputsLocked(next, targetVibrance, preset, writeCurve: curveChanged, writeVibrance: vibranceChanged);
        }
    }

    internal void ApplyManualImmediate(VisionPreset preset)
    {
        lock (sync)
        {
            if (disposed || !enabled || output is null || baselineRamp is null)
                return;
            var target = AdaptiveSmoother.ComputeTarget(lastStats, preset);
            smoother.Reset(target);
            ApplyOutputsLocked(target, preset.Vibrance, preset);
        }
    }

    internal void RestoreOriginal()
    {
        lock (sync)
        {
            enabled = false;
            RestoreInternal();
            smoother.Reset();
        }
    }

    internal void ResetToLinear1to1()
    {
        lock (sync)
        {
            enabled = false;
            smoother.Reset();
            lastAppliedCurve = CurveParams.Neutral;
            if (output is not null)
            {
                if (output.UsesDirectCurve)
                {
                    output.ResetToCleanDefault();
                    lastAppliedVibrance = originalVibrancePercent;
                }
                else
                {
                    var linear = Gamma.LinearRamp();
                    output.WriteGamma(linear);
                    baselineRamp = linear;
                    output.RestoreVibrance();
                    lastAppliedVibrance = originalVibrancePercent;
                }
            }
        }
    }

    private void ApplyOutputsLocked(
        in CurveParams curve,
        int targetVibrance,
        VisionPreset? preset = null,
        bool force = false,
        bool writeCurve = true,
        bool writeVibrance = true)
    {
        if (output is null || baselineRamp is null)
            return;

        if (output.UsesDirectCurve)
        {
            output.ApplyCurve(curve, targetVibrance, preset, force);
            lastAppliedCurve = curve;
            lastAppliedVibrance = targetVibrance;
            return;
        }

        if (writeCurve || force)
        {
            var ramp = ToneCurve.BuildRamp(baselineRamp, curve);
            output.WriteGamma(ramp, baselineRamp);
            lastAppliedCurve = curve;
        }

        if ((writeVibrance || force) && originalVibrancePercent is not null && lastAppliedVibrance != targetVibrance)
        {
            try
            {
                output.WriteVibrancePercent(targetVibrance);
                lastAppliedVibrance = targetVibrance;
            }
            catch
            {
                // Keep gamma adaptation working even if NVAPI rejects vibrance write.
            }
        }
    }

    private void RestoreInternal()
    {
        if (output is null)
            return;
        if (output.UsesDirectCurve)
        {
            output.RestoreOriginal();
            lastAppliedCurve = CurveParams.Neutral;
            lastAppliedVibrance = originalVibrancePercent;
            return;
        }
        if (baselineRamp is not null && !lastAppliedCurve.IsNearNeutral)
        {
            try { output.WriteGamma(baselineRamp); }
            catch { }
        }
        lastAppliedCurve = CurveParams.Neutral;

        if (lastAppliedVibrance is not null && lastAppliedVibrance != originalVibrancePercent)
        {
            output.RestoreVibrance();
            lastAppliedVibrance = originalVibrancePercent;
        }
    }

    public void Dispose()
    {
        lock (sync)
        {
            if (disposed)
                return;
            disposed = true;
            RestoreInternal();
            output?.Dispose();
            output = null;
        }
    }
}

internal sealed class ObsSyncGate
{
    private const long MinIntervalMs = 250;
    private const long DefaultBackoffMs = 3000;

    internal CurveParams AppliedCurve { get; private set; } = CurveParams.Neutral;
    internal int AppliedVibrance { get; private set; } = -1;
    internal bool FilterActive { get; private set; }
    internal bool NeedsRetry { get; private set; }
    internal long LastAttemptMs { get; private set; }
    internal long RetryAfterMs { get; private set; }

    internal bool ShouldQueue(in CurveParams desiredCurve, int desiredVibrance, long nowMs, bool force)
    {
        if (force)
        {
            RetryAfterMs = 0;
            LastAttemptMs = nowMs;
            return true;
        }

        if (IsInBackoff(nowMs))
            return false;
        if (nowMs - LastAttemptMs < MinIntervalMs)
            return false;

        if (FilterActive && !NeedsRetry
            && desiredCurve.MaxDelta(AppliedCurve) < 0.015
            && desiredVibrance == AppliedVibrance)
            return false;

        LastAttemptMs = nowMs;
        return true;
    }

    internal bool IsInBackoff(long nowMs) => nowMs < RetryAfterMs;

    internal void MarkApplied(in CurveParams curve, int vibrance)
    {
        AppliedCurve = curve;
        AppliedVibrance = vibrance;
        FilterActive = true;
        NeedsRetry = false;
        RetryAfterMs = 0;
    }

    internal void MarkDisabled()
    {
        FilterActive = false;
        NeedsRetry = false;
        RetryAfterMs = 0;
    }

    internal void MarkFailed(long nowMs, long backoffMs = DefaultBackoffMs)
    {
        // Preserve AppliedCurve/AppliedVibrance/FilterActive as the last confirmed OBS state;
        // mark NeedsRetry so the current desired curve is retried after backoff even on a static scene.
        NeedsRetry = true;
        RetryAfterMs = nowMs + backoffMs;
    }
}

internal sealed class CaptureGenerationGate
{
    private readonly Lock sync = new();
    private long currentGeneration;

    internal long NextGeneration()
    {
        lock (sync)
            return Interlocked.Increment(ref currentGeneration);
    }

    internal bool IsCurrent(long generation) => Volatile.Read(ref currentGeneration) == generation;

    internal bool TryPublish(long generation, Action publish)
    {
        lock (sync)
        {
            if (!IsCurrent(generation))
                return false;
            publish();
            return true;
        }
    }
}
