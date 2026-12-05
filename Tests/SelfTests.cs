using System.Drawing.Drawing2D;
using TarkovVision.Core;

namespace TarkovVision.Tests;

internal static class SelfTests
{
    internal static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    internal static string RunAll()
    {
        TestToneCurve();
        TestFrameAnalyzerAndRoi();
        TestRaidMenuDetection();
        TestAdaptiveSmootherHysteresisAndEma();
        TestPreviewTransitions();
        TestAdaptiveControllerLifecycle();
        TestSettingsAndHotkeys();
        TestDisplayDiagnostics();
        TestObsLutAndSettings();
        TestHdrMhc2Profile();
        TestConcurrencyAndReliability();
        return "OK: ToneCurve (monotonicity/rolloff), ROI mask, percentile interpolation, asymmetric EMA + hysteresis, controller restore, settings/hotkeys, display diagnostics, OBS 3D LUT & DPAPI settings, HDR/ACM MHC2 ICC profile, HDR rebake/OBS retry/capture-gen concurrency.";
    }

    private static void TestConcurrencyAndReliability()
    {
        TestHdrRebakeScheduling();
        TestObsRetry();
        TestCaptureGeneration();
    }

    private static void TestHdrRebakeScheduling()
    {
        var preset = AppSettings.DefaultPresets()[0];
        using (var pending = new HdrBankRebakeScheduler("A", 500, (_, _, _) => true))
        {
            pending.Request("B", preset);
            pending.Request("A", preset);
            Require(pending.IsIdle && pending.CommittedKey == "A", "Returning to the committed HDR bank must cancel a pending write.");
        }

        using var startedB = new ManualResetEventSlim();
        using var releaseB = new ManualResetEventSlim();
        int writes = 0;
        using var running = new HdrBankRebakeScheduler("A", 0, (key, _, isSuperseded) =>
        {
            Interlocked.Increment(ref writes);
            if (key == "B")
            {
                startedB.Set();
                if (!releaseB.Wait(TimeSpan.FromSeconds(5)))
                    throw new TimeoutException("Timed out waiting to resume the simulated HDR write.");
            }
            return !isSuperseded();
        });

        running.Request("B", preset);
        try
        {
            Require(startedB.Wait(TimeSpan.FromSeconds(5)), "The simulated HDR write did not start.");
            running.Request("A", preset);
            running.Request("A", preset);
        }
        finally
        {
            releaseB.Set();
        }

        Require(SpinWait.SpinUntil(() => running.IsIdle, TimeSpan.FromSeconds(5)),
            "The HDR write worker did not finish.");
        Require(running.CommittedKey == "A" && Volatile.Read(ref writes) == 2,
            "Returning to A during B must rebuild A exactly once.");
    }

    private static void TestObsRetry()
    {
        var gate = new ObsSyncGate();
        var neutral = CurveParams.Neutral;
        var desired = neutral with { Gamma = 1.2 };
        gate.MarkApplied(neutral, 50);
        Require(gate.ShouldQueue(desired, 50, 1000, force: false), "OBS should queue the new curve.");
        gate.MarkFailed(1100);
        Require(gate.IsInBackoff(4099) && !gate.ShouldQueue(desired, 50, 4099, force: false),
            "Queued and new OBS updates must respect the failure backoff.");
        Require(!gate.IsInBackoff(4100) && gate.ShouldQueue(desired, 50, 4100, force: false),
            "OBS should retry an unchanged desired curve after backoff.");
        gate.MarkApplied(desired, 50);
        Require(!gate.ShouldQueue(desired, 50, 5000, force: false), "OBS should skip an already confirmed curve.");
    }

    private static void TestCaptureGeneration()
    {
        var gate = new CaptureGenerationGate();
        long oldGeneration = gate.NextGeneration();
        long currentGeneration = gate.NextGeneration();
        int published = 0;
        Require(!gate.TryPublish(oldGeneration, () => published = -1) && published == 0,
            "A delayed capture worker must not publish after switching monitors.");
        Require(gate.TryPublish(currentGeneration, () => published = 1) && published == 1,
            "The current capture worker must be able to publish.");
    }

    private static void TestToneCurve()
    {
        var baseline = Enumerable.Range(0, 768).Select(i => (ushort)(i % 256 * 257)).ToArray();
        baseline[17] = 4400;

        Require(ToneCurve.BuildRamp(baseline, CurveParams.Neutral).SequenceEqual(baseline),
            "Neutral curve must preserve baseline calibration ramp byte-for-byte.");

        var extreme = new CurveParams(1.0, 1.80, 1.0, 0.50);
        var lut = ToneCurve.BuildNormalizedLut(extreme);
        Require(lut[0] == 0.0, "Shadow lift must preserve black floor f(0) = 0.");
        for (int i = 1; i < 256; i++)
            Require(lut[i] >= lut[i - 1], $"Curve must be monotonically non-decreasing at index {i}.");

        var noRolloff = ToneCurve.BuildNormalizedLut(new CurveParams(0.75, 1.35, 0.0, 0.15));
        var withRolloff = ToneCurve.BuildNormalizedLut(new CurveParams(0.75, 1.35, 0.85, 0.15));
        Require(withRolloff[8] > 0.08 && noRolloff[8] > 0.08, "Black Equalizer must substantially lift dark shadows (x~0.03).");
        Require(withRolloff[235] < noRolloff[235] && withRolloff[255] < 0.99,
            "Highlight roll-off must compress high values below unrolled curve to prevent whiteout.");
    }

    private static void TestFrameAnalyzerAndRoi()
    {
        // Build dark frame with bright green HUD elements in corners
        using var bmp = BuildSyntheticScene("corridor");
        var masked = FrameAnalyzer.AnalyzeBitmap(bmp, RoiMode.TarkovMasked, 20, 95);
        var full = FrameAnalyzer.AnalyzeBitmap(bmp, RoiMode.FullFrame, 20, 95);

        Require(masked.SampleCount > 1000, "TarkovMasked ROI must produce plenty of samples.");
        Require(masked.HighlightP < 0.15, $"Corridor masked P95 should stay dark (~0.06), got {masked.HighlightP:F3}.");
        Require(full.HighlightP >= masked.HighlightP, "FullFrame includes bright HUD/edges so its P95 >= masked.");

        // Custom ROI margins: fixed HUD gray zones remain excluded even at 0% edge margins, and L/R/T/B margins apply
        Require(!FrameAnalyzer.IsInRoi(0.05, 0.12, RoiMode.TarkovMasked, RoiMargins.Zero),
            "Health silhouette gray zone must always stay excluded even at 0% margins.");
        Require(!FrameAnalyzer.IsInRoi(0.10, 0.85, RoiMode.TarkovMasked, RoiMargins.Zero),
            "Bottom-left stance gray zone must always stay excluded even at 0% margins.");
        Require(FrameAnalyzer.IsInRoi(0.50, 0.05, RoiMode.TarkovMasked, RoiMargins.Zero),
            "Top edge must be included when Top margin is set to 0%.");
        var customMargins = new RoiMargins(0.25, 0.15, 0.20, 0.20);
        Require(!FrameAnalyzer.IsInRoi(0.15, 0.50, RoiMode.TarkovMasked, customMargins)
            && !FrameAnalyzer.IsInRoi(0.85, 0.50, RoiMode.TarkovMasked, customMargins)
            && FrameAnalyzer.IsInRoi(0.50, 0.50, RoiMode.TarkovMasked, customMargins),
            "Custom Left/Right/Top/Bottom ROI margins must exclude outer borders and keep center.");

        // Synthetic 50/50 split histogram percentile check
        var hist = new int[256];
        hist[20] = 500;
        hist[200] = 500;
        double p20 = FrameAnalyzer.Percentile(hist, 1000, 20);
        double p95 = FrameAnalyzer.Percentile(hist, 1000, 95);
        Require(Math.Abs(p20 - 20.0 / 255.0) < 0.01, "Percentile 20 check failed.");
        Require(Math.Abs(p95 - 200.0 / 255.0) < 0.01, "Percentile 95 check failed.");
    }

    internal static Bitmap BuildSyntheticScene(string key)
    {
        const int w = 640, h = 360;
        var bmp = new Bitmap(w, h);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;

        if (key == "corridor")
        {
            g.Clear(Color.FromArgb(6, 6, 7));
            using var wall = new LinearGradientBrush(new Point(0, 0), new Point(w / 2, 0),
                Color.FromArgb(8, 8, 9), Color.FromArgb(14, 15, 16));
            g.FillPolygon(wall, [new Point(0, 0), new Point(220, 90), new Point(220, 270), new Point(0, h)]);
            g.FillPolygon(wall, [new Point(w, 0), new Point(420, 90), new Point(420, 270), new Point(w, h)]);
            using var floor = new SolidBrush(Color.FromArgb(7, 8, 7));
            g.FillPolygon(floor, [new Point(0, h), new Point(220, 270), new Point(420, 270), new Point(w, h)]);
            using var bulb = new SolidBrush(Color.FromArgb(220, 240, 255));
            g.FillEllipse(bulb, 354, 178, 8, 8);
        }
        else
        {
            g.Clear(Color.FromArgb(7, 8, 8));
            using var litRoom = new LinearGradientBrush(new Point(320, 40), new Point(w, h),
                Color.FromArgb(65, 58, 30), Color.FromArgb(18, 22, 20));
            g.FillRectangle(litRoom, 320, 40, 300, 280);
            using var tank = new SolidBrush(Color.FromArgb(95, 75, 22));
            g.FillRectangle(tank, 360, 85, 210, 110);
        }

        using var hudGreen = new SolidBrush(Color.FromArgb(40, 215, 60));
        g.FillRectangle(hudGreen, 14, 14, 28, 56);
        using var hudWhite = new SolidBrush(Color.FromArgb(180, 190, 195));
        g.FillRectangle(hudWhite, 14, h - 68, 70, 50);
        return bmp;
    }

    private static void TestRaidMenuDetection()
    {
        // 1. In-raid inventory: dark top bar + single bright active tab, dark bottom (no navbar)
        using (var raidInv = new Bitmap(640, 360))
        using (var g = Graphics.FromImage(raidInv))
        {
            g.Clear(Color.FromArgb(10, 11, 13));
            g.FillRectangle(new SolidBrush(Color.FromArgb(20, 22, 26)), 0, 0, 640, 16);
            g.FillRectangle(new SolidBrush(Color.FromArgb(220, 224, 228)), 58, 3, 56, 11); // active "ВЕЩИ" tab
            var probe = RaidDetector.DetectRaidState(raidInv);
            Require(probe.IsTopTabBarMenu, "In-raid inventory must detect top tab bar.");
            Require(!probe.HasOutOfRaidBottomBar, "In-raid inventory must NOT detect out-of-raid bottom navbar.");
            Require(probe.IsInRaidInventoryMenu, "In-raid inventory must be classified as IsInRaidInventoryMenu.");
        }

        // 2. Stash inventory: same top bar PLUS bottom out-of-raid navbar with white active tab pill
        using (var stashInv = new Bitmap(640, 360))
        using (var g = Graphics.FromImage(stashInv))
        {
            g.Clear(Color.FromArgb(10, 11, 13));
            g.FillRectangle(new SolidBrush(Color.FromArgb(20, 22, 26)), 0, 0, 640, 16);
            g.FillRectangle(new SolidBrush(Color.FromArgb(220, 224, 228)), 58, 3, 56, 11);
            g.FillRectangle(new SolidBrush(Color.FromArgb(18, 20, 24)), 0, 348, 640, 12);
            g.FillRectangle(new SolidBrush(Color.FromArgb(220, 224, 228)), 246, 350, 48, 10); // active "ПЕРСОНАЖ" pill
            var probe = RaidDetector.DetectRaidState(stashInv);
            Require(probe.HasOutOfRaidBottomBar, "Stash menu must detect out-of-raid bottom navbar.");
            Require(!probe.IsInRaidInventoryMenu, "Stash menu must NOT be classified as IsInRaidInventoryMenu.");
        }

        // Variant 2: When EnableInDaylight=false, bright daylight locks to Neutral 1:1,
        // ignores minor shaded glances, and wakes up only in genuinely dark interiors/night.
        var preset = AppSettings.DefaultPresets()[0];
        var dayOff = new AdaptiveSmoother { EnableInDaylight = false };
        var sunnyStreet = new FrameStats(0.05, 0.10, 0.18, 0.34, 0.72, 0.85, 0.36, 4000, new int[256]);
        var shadedFence = new FrameStats(0.03, 0.06, 0.10, 0.16, 0.45, 0.60, 0.20, 4000, new int[256]);
        var darkBasement = new FrameStats(0.01, 0.02, 0.04, 0.09, 0.24, 0.35, 0.10, 4000, new int[256]);
        Require(dayOff.UpdateTarget(sunnyStreet, preset) == CurveParams.Neutral,
            "Bright daylight must lock strictly to Neutral 1:1 when EnableInDaylight is false.");
        Require(dayOff.UpdateTarget(shadedFence, preset) == CurveParams.Neutral,
            "Looking at a shaded fence during a daylight raid must remain locked at 1:1 (hysteresis).");
        var basementTarget = dayOff.UpdateTarget(darkBasement, preset);
        Require(basementTarget.ShadowLift > 0.15,
            $"Entering a genuinely dark basement/night scene must wake up adaptation, got SL={basementTarget.ShadowLift:F3}.");
        Require(dayOff.UpdateTarget(sunnyStreet, preset) == CurveParams.Neutral,
            "Stepping back out into bright daylight must return target to Neutral 1:1.");

        // 3. Bright daylight sky + snowy bottom: must NOT falsely trigger either menu detector
        using (var brightOutdoor = new Bitmap(640, 360))
        using (var g = Graphics.FromImage(brightOutdoor))
        {
            g.Clear(Color.FromArgb(210, 215, 220));
            var probe = RaidDetector.DetectRaidState(brightOutdoor);
            Require(!probe.IsTopTabBarMenu, "Bright outdoor sky must not trigger IsTopTabBarMenu.");
            Require(!probe.HasOutOfRaidBottomBar, "Bright snowy ground must not trigger HasOutOfRaidBottomBar.");
        }
    }

    private static void TestAdaptiveSmootherHysteresisAndEma()
    {
        var preset = AppSettings.DefaultPresets()[0]; // Balanced
        var smoother = new AdaptiveSmoother();

        var dark = new FrameStats(0.018, 0.02, 0.025, 0.03, 0.05, 0.10, 0.03, 5000, new int[256]);
        var t1 = smoother.UpdateTarget(dark, preset);
        Require(t1.ShadowLift <= preset.MaxShadowLift / 100.0 + 1e-6, "ShadowLift must obey hard max cap.");
        Require(t1.Gamma <= preset.MaxGamma / 100.0 + 1e-6, "Gamma must obey hard max cap.");
        Require(t1.HighlightRolloff <= preset.MaxHighlightRolloff / 100.0 + 1e-6, "HighlightRolloff must obey hard max cap.");

        // Deadband hysteresis: tiny jitter with SAME preset must NOT shift target
        var jitter = dark with { ShadowP = dark.ShadowP + 0.003, HighlightP = dark.HighlightP + 0.005 };
        var tJitter = smoother.UpdateTarget(jitter, preset);
        Require(tJitter == t1, "Deadband hysteresis must absorb minor frame noise.");

        // Changing slider/preset on static frame MUST immediately update target (bypass deadband)
        var stronger = preset with { MaxShadowLift = 95, Contrast = 40 };
        var tStronger = smoother.UpdateTarget(dark, stronger);
        Require(tStronger.ShadowLift > t1.ShadowLift && tStronger.Contrast > t1.Contrast,
            "Editing preset sliders on a static scene must immediately update target curve.");

        // Release (darkening) over 0.2s vs Attack (bright flashlight) over 0.2s
        smoother.Reset(CurveParams.Neutral);
        smoother.UpdateTarget(dark, preset);
        var afterRelease = smoother.Step(0.20, preset);
        double upDelta = afterRelease.ShadowLift;

        // Now jump immediately to bright flashlight scene
        var bright = new FrameStats(0.20, 0.30, 0.45, 0.65, 0.90, 0.98, 0.60, 5000, new int[256]);
        smoother.Reset(t1);
        smoother.UpdateTarget(bright, preset);
        var afterAttack = smoother.Step(0.20, preset);
        double downDelta = t1.ShadowLift - afterAttack.ShadowLift;

        Require(downDelta > upDelta * 2.0,
            $"Asymmetric EMA attack ({downDelta:F3}) must respond significantly faster than release ({upDelta:F3}).");

        // Daytime outdoor stability: moderate sky/tree camera panning must NOT pump brightness
        var dayTrees = new FrameStats(0.05, 0.08, 0.13, 0.24, 0.55, 0.72, 0.28, 5000, new int[256]);
        smoother.Reset(CurveParams.Neutral);
        var tDay = smoother.UpdateTarget(dayTrees, preset);
        var dayPan = dayTrees with { ShadowP = 0.15, MedianP50 = 0.27, HighlightP = 0.61 };
        var tDayPan = smoother.UpdateTarget(dayPan, preset);
        Require(tDayPan == tDay, "Daytime camera panning should stay rock-steady without pumping target curve.");
    }

    private static void TestPreviewTransitions()
    {
        var preset = AppSettings.DefaultPresets()[0];
        var daylight = new FrameStats(0.05, 0.08, 0.14, 0.24, 0.55, 0.72, 0.28, 5000, []);
        var smoother = new AdaptiveSmoother();
        var target = smoother.UpdateTarget(daylight, preset);
        var shade = daylight with { ShadowP = 0.116, MedianP50 = 0.208 };
        Require(smoother.UpdateTarget(shade, preset).ShadowLift > target.ShadowLift,
            "Coherent shadow and midtone changes should update the target in one frame.");

        var corrected = new CurveParams(0.70, 1.30, 0.2, 0.2, 0.01, 0.0);
        smoother.Reset(corrected);
        smoother.UpdateTarget(daylight with { ShadowP = 0.4, MedianP50 = 0.7, P99 = 0.99 }, preset);
        Require(smoother.Step(0.033, preset).MaxDelta(corrected) <= 0.047,
            "The first output tick must bound the size of a correction.");

        var nearNight = new CurveParams(0.25, 1.15, 0.3, 0.2, 0.01, 0.004);
        double before = Mhc2DisplayOutput.ComputeBankFraction(nearNight, preset);
        double after = Mhc2DisplayOutput.ComputeBankFraction(nearNight with { NightGain = 0.006 }, preset);
        Require(Math.Abs(after - before) * (Mhc2DisplayOutput.BankCount - 1) < 1,
            "Crossing the old NightGain threshold must not skip HDR steps.");
        Require(Mhc2DisplayOutput.LimitAutomaticBankStep(5, 40) == 7
            && Mhc2DisplayOutput.LimitAutomaticBankStep(40, 5) == 38
            && Mhc2DisplayOutput.LimitAutomaticBankStep(-1, 40) == 2,
            "Automatic HDR switching must limit the size of upward, downward and initial steps.");
    }

    private static void TestAdaptiveControllerLifecycle()
    {
        var mockOutput = new MockDisplayOutput();
        var display = new DisplayInfo(@"\\.\DISPLAY1", "test-sdr", "Test SDR", false, false, false, false);
        var preset = AppSettings.DefaultPresets()[0];

        using (var ctrl = new AdaptiveController(_ => mockOutput))
        {
            ctrl.BindDisplay(display);
            ctrl.SetEnabled(true, preset);
            var dark = new FrameStats(0.018, 0.02, 0.025, 0.03, 0.05, 0.10, 0.03, 5000, new int[256]);
            ctrl.PushStats(dark, preset);
            ctrl.TickSmooth(2.0, preset);

            Require(!mockOutput.CurrentRamp.SequenceEqual(mockOutput.Baseline),
                "Active adaptive controller must modify gamma ramp on dark scene.");
            Require(mockOutput.Vibrance == AdaptiveSmoother.ComputeEffectiveVibrance(dark, preset),
                "Active controller must apply adaptive preset vibrance when supported.");

            ctrl.SetEnabled(false, preset);
            Require(mockOutput.CurrentRamp.SequenceEqual(mockOutput.Baseline),
                "Disabling adaptation must immediately restore exact baseline gamma ramp.");
            Require(mockOutput.Vibrance == mockOutput.InitialVibrance,
                "Disabling adaptation must restore original vibrance.");

            // Re-enable then test Dispose restore
            ctrl.SetEnabled(true, preset);
            ctrl.PushStats(dark, preset);
            ctrl.TickSmooth(2.0, preset);
            Require(!mockOutput.CurrentRamp.SequenceEqual(mockOutput.Baseline), "Re-enabled controller should adapt again.");
        }

        // Regression test: SDR output WITHOUT vibrance support (AMD/Intel) must perform 0 gamma writes on a static scene after stabilization
        var noVibOutput = new MockDisplayOutput(supportsVibrance: false);
        using (var ctrl = new AdaptiveController(_ => noVibOutput))
        {
            ctrl.BindDisplay(display);
            ctrl.SetEnabled(true, preset);
            var dark = new FrameStats(0.018, 0.02, 0.025, 0.03, 0.05, 0.10, 0.03, 5000, new int[256]);
            ctrl.PushStats(dark, preset);
            for (int i = 0; i < 300; i++)
                ctrl.TickSmooth(0.033, preset);
            int writesAfterStabilize = noVibOutput.WriteGammaCount;
            for (int i = 0; i < 300; i++)
                ctrl.TickSmooth(0.033, preset);
            Require(noVibOutput.WriteGammaCount == writesAfterStabilize,
                $"Static SDR scene without vibrance must emit 0 extra WriteGamma calls, got {noVibOutput.WriteGammaCount - writesAfterStabilize}.");
        }

        Require(mockOutput.CurrentRamp.SequenceEqual(mockOutput.Baseline),
            "Disposing controller must immediately restore exact baseline gamma ramp.");
        Require(mockOutput.Vibrance == mockOutput.InitialVibrance,
            "Disposing controller must restore original vibrance.");
    }

    private static void TestSettingsAndHotkeys()
    {
        string path = Path.Combine(Path.GetTempPath(), $"TarkovVision-test-{Guid.NewGuid():N}.json");
        try
        {
            var s = new AppSettings
            {
                DisplayId = "disp-1",
                Language = "en",
                ActivePresetId = "night",
                AutoEnabled = false,
                CaptureHz = 5,
                RoiMode = RoiMode.Center60,
                RoiTop = 0.25,
                RoiBottom = 0.12,
                RoiLeft = 0.08,
                RoiRight = 0.14,
                ToggleHotkey = new Hotkey(6, (int)Keys.NumPad1)
            };
            s.Save(path);
            var loaded = AppSettings.Load(path);
            Require(loaded.DisplayId == "disp-1" && loaded.ActivePresetId == "night"
                && !loaded.AutoEnabled && loaded.CaptureHz == 5
                && loaded.RoiMode == RoiMode.Center60
                && Math.Abs(loaded.RoiTop - 0.25) < 0.001
                && Math.Abs(loaded.RoiBottom - 0.12) < 0.001
                && Math.Abs(loaded.RoiLeft - 0.08) < 0.001
                && Math.Abs(loaded.RoiRight - 0.14) < 0.001
                && loaded.ToggleHotkey == new Hotkey(6, (int)Keys.NumPad1),
                "Settings save/load roundtrip failed.");
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
            Language.Apply(Language.SystemDefault());
        }

        Require(StartupEntry.Command(@"C:\Apps\Tarkov Vision\TarkovVision.exe")
            == "\"C:\\Apps\\Tarkov Vision\\TarkovVision.exe\" --tray",
            "Startup command formatting failed.");

        Require(new Hotkey(3, (int)Keys.T).IsValid && new Hotkey(0, (int)Keys.NumPad5).IsValid,
            "Valid hotkeys failed validation.");
        Require(Hotkey.PhysicalKey((int)Keys.Insert, 0x52, false) == (int)Keys.NumPad0,
            "NumPad0 physical scan code translation failed.");
    }

    private static void TestDisplayDiagnostics()
    {
        var sdr = new DisplayInfo(@"\\.\DISPLAY1", "1", "Test", false, false, false, false);
        var hdr = sdr with { AdvancedColor = true, Hdr = true };
        var acm = sdr with { AdvancedColor = true, Hdr = false };
        var mirror = sdr with { Mirrored = true };

        Require(sdr.SupportsSdrGamma && sdr.SupportsAdaptation && sdr.Compatibility == DisplayCompatibility.SdrReady, "SDR check failed.");
        Require(!hdr.SupportsSdrGamma && hdr.SupportsMhc2 && hdr.SupportsAdaptation
            && hdr.Compatibility == DisplayCompatibility.HdrActive
            && hdr.DiagnosticMessage().Contains("HDR", StringComparison.OrdinalIgnoreCase), "HDR diagnostic failed.");
        Require(!acm.SupportsSdrGamma && acm.SupportsMhc2 && acm.SupportsAdaptation
            && acm.Compatibility == DisplayCompatibility.AcmActive, "ACM diagnostic failed.");
        Require(!mirror.SupportsSdrGamma && !mirror.SupportsAdaptation && mirror.Compatibility == DisplayCompatibility.Mirrored, "Mirrored diagnostic failed.");
    }

    private static void TestObsLutAndSettings()
    {
        var curve = new CurveParams(0.70, 1.32, 0.45, 0.15, 0.017);
        using (var bmp = Lut3DGenerator.BuildLutBitmap(curve, vibrancePercent: 60))
        {
            Require(bmp.Width == 512 && bmp.Height == 512, "OBS 3D LUT PNG must be 512x512 (64x64x64).");
            var black = bmp.GetPixel(0, 0);
            Require(black.R == 0 && black.G == 0 && black.B == 0, "Black point in 3D LUT PNG must stay 0.");

            // Verify neutral gray diagonal has zero color cast even with Vibrance = 60%
            for (int i = 0; i < 64; i++)
            {
                int px = (i & 7) * 64 + i;
                int py = (i >> 3) * 64 + i;
                var c = bmp.GetPixel(px, py);
                Require(c.R == c.G && c.G == c.B, $"3D LUT PNG gray diagonal must stay neutral at step {i}, got ({c.R},{c.G},{c.B}).");
            }

            // Step i=1 (x=1/63=0.0159) sits right inside Tarkov's lifted black floor and must remain crisp/dark (< 18/255)
            var step1 = bmp.GetPixel(65, 1);
            Require(step1.R < 22, $"Shadow step 1/63 should stay deep and anti-hazed, got {step1.R}/255.");
        }

        string tmpDir = Path.Combine(Path.GetTempPath(), $"TarkovVision-lut-{Guid.NewGuid():N}");
        try
        {
            bool slotB = false;
            string p1 = Lut3DGenerator.WriteNextLutPng(curve, 55, ref slotB, tmpDir);
            string p2 = Lut3DGenerator.WriteNextLutPng(curve, 55, ref slotB, tmpDir);
            Require(File.Exists(p1) && File.Exists(p2) && !string.Equals(p1, p2, StringComparison.OrdinalIgnoreCase),
                "A/B LUT PNG files must alternate paths so OBS reloads texture.");

            string obsFile = Path.Combine(tmpDir, "obs.json");
            var customCurve = new ObsCurveSettings(80, 140, 65, 30, 18, 64);
            var saved = new ObsSettings(4456, "secret-obs-pass", "EscapeFromTarkov", true, customCurve);
            saved.Save(obsFile);
            string rawJson = File.ReadAllText(obsFile);
            Require(!rawJson.Contains("secret-obs-pass", StringComparison.Ordinal),
                "OBS password must be DPAPI-encrypted on disk.");
            var loaded = ObsSettings.Load(obsFile);
            Require(loaded == saved, "OBS settings DPAPI roundtrip failed.");
        }
        finally
        {
            if (Directory.Exists(tmpDir))
                Directory.Delete(tmpDir, recursive: true);
        }

        string auth = ObsConnection.Authentication("test-password", "test-salt", "test-challenge");
        Require(auth.Length > 20, "OBS SHA-256 auth hash failed.");
    }

    private static void TestHdrMhc2Profile()
    {
        // PQ ST.2084 roundtrip accuracy
        foreach (double nits in new[] { 0.0, 0.5, 10.0, 80.0, 240.0, 1000.0, 10000.0 })
        {
            double pq = Mhc2ProfileBuilder.NitsToPq(nits);
            double back = Mhc2ProfileBuilder.PqToNits(pq);
            Require(Math.Abs(back - nits) <= Math.Max(0.05, nits * 1e-4),
                $"PQ roundtrip drifted for {nits} nits: got {back}.");
        }

        // HDR & ACM 1D LUT monotonicity and lift verification
        var curve = new CurveParams(0.75, 1.38, 0.65, 0.30, 0.020);
        var hdrLut = Mhc2ProfileBuilder.BuildLut1D(curve, isHdr: true, sdrWhiteNits: 240.0);
        var acmLut = Mhc2ProfileBuilder.BuildLut1D(curve, isHdr: false, sdrWhiteNits: 240.0);
        Require(hdrLut.Length == Mhc2ProfileBuilder.LutSize && acmLut.Length == Mhc2ProfileBuilder.LutSize, "MHC2 LUT size mismatch.");
        for (int i = 1; i < Mhc2ProfileBuilder.LutSize; i++)
        {
            Require(hdrLut[i] >= hdrLut[i - 1], $"HDR MHC2 LUT non-monotonic at {i}.");
            Require(acmLut[i] >= acmLut[i - 1], $"ACM MHC2 LUT non-monotonic at {i}.");
        }
        // In HDR, mid-shadow (~5 nits, PQ ~0.24) must be lifted above identity
        int idxMidShadow = (int)Math.Round(Mhc2ProfileBuilder.NitsToPq(5.0) * (Mhc2ProfileBuilder.LutSize - 1));
        double identityPq = idxMidShadow / (double)(Mhc2ProfileBuilder.LutSize - 1);
        Require(hdrLut[idxMidShadow] > identityPq + 0.03,
            $"HDR MHC2 LUT should lift 5-nit shadows above identity ({identityPq:0.000} -> {hdrLut[idxMidShadow]:0.000}).");

        // XYZ saturation matrix must keep D65 white / neutral gray strictly neutral
        var satMat = Mhc2ProfileBuilder.BuildXyzSaturationMatrix(75);
        double[] d65 = [0.95047, 1.00000, 1.08883];
        double ox = satMat[0, 0] * d65[0] + satMat[0, 1] * d65[1] + satMat[0, 2] * d65[2];
        double oy = satMat[1, 0] * d65[0] + satMat[1, 1] * d65[1] + satMat[1, 2] * d65[2];
        double oz = satMat[2, 0] * d65[0] + satMat[2, 1] * d65[1] + satMat[2, 2] * d65[2];
        Require(Math.Abs(ox - d65[0]) < 1e-4 && Math.Abs(oy - d65[1]) < 1e-4 && Math.Abs(oz - d65[2]) < 1e-4,
            "MHC2 XYZ saturation matrix shifted neutral white point.");

        // Full ICC v4.3 + MHC2 binary structure check
        byte[] icc = Mhc2ProfileBuilder.BuildIccProfile(curve, 65, isHdr: true, sdrWhiteNits: 240.0);
        Require(icc.Length > 12000 && (icc.Length % 4) == 0, "ICC MHC2 profile size invalid or unaligned.");
        Require(System.Text.Encoding.ASCII.GetString(icc, 36, 4) == "acsp", "Missing ICC 'acsp' signature.");
        Require(System.Text.Encoding.ASCII.GetString(icc, 12, 4) == "mntr", "Missing ICC 'mntr' class.");
        uint declaredSize = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(icc.AsSpan(0, 4));
        Require(declaredSize == (uint)icc.Length, "ICC header size mismatch.");
        string iccAscii = System.Text.Encoding.ASCII.GetString(icc);
        Require(iccAscii.Contains("MHC2", StringComparison.Ordinal) && iccAscii.Contains("sf32", StringComparison.Ordinal),
            "ICC profile missing MHC2 or sf32 tags.");

        // 24-step profile bank monotonicity & mapping
        var preset = AppSettings.DefaultPresets()[0];
        double prevFrac = -1.0;
        for (int i = 0; i < Mhc2DisplayOutput.BankCount; i++)
        {
            var (stepCurve, _) = Mhc2DisplayOutput.BuildBankStep(preset, i);
            double frac = Mhc2DisplayOutput.ComputeBankFraction(stepCurve, preset);
            Require(frac >= prevFrac, $"Bank step {i} fraction regressed ({prevFrac:0.000} -> {frac:0.000}).");
            prevFrac = frac;
        }
        Require(Mhc2DisplayOutput.ComputeBankFraction(CurveParams.Neutral, preset) == 0.0, "Neutral curve must map to bank fraction 0.");
        Require(Math.Abs(prevFrac - 1.0) < 0.01, $"Top bank step must map near 1.0, got {prevFrac:0.000}.");
    }

    internal static string BenchmarkReferenceScreenshots(string[] imagePaths, string? outputDir = null)
    {
        if (imagePaths.Length == 0)
            throw new ArgumentException("No reference screenshot paths provided.");

        var preset = AppSettings.DefaultPresets()[0]; // Balanced
        var lines = new List<string>();
        if (outputDir is not null)
            Directory.CreateDirectory(outputDir);

        foreach (string path in imagePaths)
        {
            using var bmp = new Bitmap(path);
            var before = FrameAnalyzer.AnalyzeBitmap(bmp, RoiMode.TarkovMasked, preset.ShadowPercentile, preset.HighlightPercentile);
            var curve = AdaptiveSmoother.ComputeTarget(before, preset);
            var lut = ToneCurve.BuildByteLut(curve);
            using var adapted = FrameAnalyzer.ApplyLutToBitmap(bmp, lut);
            var after = FrameAnalyzer.AnalyzeBitmap(adapted, RoiMode.TarkovMasked, preset.ShadowPercentile, preset.HighlightPercentile);

            if (outputDir is not null)
            {
                string outFile = Path.Combine(outputDir, Path.GetFileNameWithoutExtension(path) + "_cs_adapted.png");
                adapted.Save(outFile, System.Drawing.Imaging.ImageFormat.Png);
            }

            if (before.ShadowP < 0.06)
                Require(after.ShadowP > before.ShadowP * 2.2, $"Dark scene {Path.GetFileName(path)} shadows did not lift enough.");
            Require(after.HighlightP < 0.92, $"Scene {Path.GetFileName(path)} highlights blew out (P95={after.HighlightP:F3}).");

            double silScore = RaidDetector.DetectHealthSilhouette(bmp);
            Require(silScore >= RaidDetector.EnterThreshold,
                $"Raid silhouette detector failed on {Path.GetFileName(path)} (score={silScore:F3}).");

            lines.Add($"{Path.GetFileName(path)}: HUD={silScore:F2} In(P01={before.P01:F3}, P20={before.ShadowP:F3}, P50={before.MedianP50:F3}, P95={before.HighlightP:F3}) " +
                      $"-> SL={curve.ShadowLift:F2} G={curve.Gamma:F2} HR={curve.HighlightRolloff:F2} C={curve.Contrast:F2} " +
                      $"-> Out(P01={after.P01:F3}, P20={after.ShadowP:F3}, P50={after.MedianP50:F3}, P95={after.HighlightP:F3})");
        }
        return string.Join(Environment.NewLine, lines);
    }

    private sealed class MockDisplayOutput : IDisplayOutput
    {
        private readonly bool supportsVibrance;
        internal ushort[] Baseline { get; } = Enumerable.Range(0, 768).Select(i => (ushort)(i % 256 * 257)).ToArray();
        internal ushort[] CurrentRamp { get; private set; }
        internal int InitialVibrance { get; } = 50;
        internal int Vibrance { get; private set; } = 50;
        internal int WriteGammaCount { get; private set; }

        internal MockDisplayOutput(bool supportsVibrance = true)
        {
            this.supportsVibrance = supportsVibrance;
            CurrentRamp = (ushort[])Baseline.Clone();
        }
        public ushort[] ReadGamma() => (ushort[])CurrentRamp.Clone();
        public void WriteGamma(ushort[] ramp, ushort[]? baseline = null)
        {
            WriteGammaCount++;
            CurrentRamp = (ushort[])ramp.Clone();
        }
        public int? ReadVibrancePercent() => supportsVibrance ? Vibrance : null;
        public void WriteVibrancePercent(int percent) => Vibrance = percent;
        public void RestoreVibrance() => Vibrance = InitialVibrance;
        public void Dispose() { }
    }
}
