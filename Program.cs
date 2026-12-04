using TarkovVision.Core;
using TarkovVision.Tests;
using TarkovVision.UI;

namespace TarkovVision;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        ApplicationConfiguration.Initialize();

        string? langArg = args.FirstOrDefault(a => a.StartsWith("--lang=", StringComparison.OrdinalIgnoreCase));
        if (langArg is not null)
        {
            Language.Apply(langArg[7..]);
            args = args.Where(a => !ReferenceEquals(a, langArg)).ToArray();
        }

        if (args.Length >= 1 && string.Equals(args[0], "--hdr-setup", StringComparison.OrdinalIgnoreCase))
        {
            string? displayId = args.FirstOrDefault(a => a.StartsWith("--display=", StringComparison.OrdinalIgnoreCase))?[10..];
            string? userSid = args.FirstOrDefault(a => a.StartsWith("--user=", StringComparison.OrdinalIgnoreCase))?[7..];
            try
            {
                var settings = AppSettings.Load();
                var preset = settings.GetActivePreset();
                var displays = Displays.List();
                var targets = !string.IsNullOrWhiteSpace(displayId)
                    ? displays.Where(d => string.Equals(d.Id, displayId, StringComparison.OrdinalIgnoreCase) && d.SupportsMhc2).ToList()
                    : displays.Where(d => d.SupportsMhc2).ToList();
                if (targets.Count == 0)
                    throw new InvalidOperationException(Language.Text(
                        "Не найден монитор в режиме HDR или ACM.",
                        "No display in HDR or ACM mode found."));

                foreach (var d in targets)
                    Mhc2DisplayOutput.InstallBank(d, preset, userSid);
                return 0;
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, "Tarkov Vision · HDR Setup", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 1;
            }
        }

        if (args.Length >= 1 && string.Equals(args[0], "--hdr-cleanup", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                foreach (var d in Displays.List().Where(x => x.SupportsMhc2))
                    Mhc2DisplayOutput.UninstallBank(d);
                return 0;
            }
            catch
            {
                return 1;
            }
        }

        if (args.Length >= 1 && string.Equals(args[0], "--hdr-smooth-test", StringComparison.OrdinalIgnoreCase))
        {
            string reportPath = args.Length >= 2
                ? args[1]
                : Path.Combine(Path.GetDirectoryName(AppSettings.DefaultFilePath)!, "hdr_smooth_test.txt");
            try
            {
                var displays = Displays.List();
                var target = displays.FirstOrDefault(d => d.SupportsMhc2)
                    ?? throw new InvalidOperationException(Language.Text(
                        "Не найден монитор в режиме HDR или ACM. Включи HDR (Win+Alt+B) и повтори тест.",
                        "No display in HDR or ACM mode found. Enable HDR (Win+Alt+B) and retry."));
                string report = Mhc2DisplayOutput.RunSmoothBenchmark(target);
                Directory.CreateDirectory(Path.GetDirectoryName(reportPath)!);
                File.WriteAllText(reportPath, report);
                if (args.Length == 1)
                    MessageBox.Show(report, "Tarkov Vision · HDR Smooth Test", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return 0;
            }
            catch (Exception ex)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(reportPath)!);
                File.WriteAllText(reportPath, ex.ToString());
                if (args.Length == 1)
                    MessageBox.Show(ex.Message, "Tarkov Vision · HDR Smooth Test", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return 1;
            }
        }

        if (args is ["--obs-check", var portArg, var obsReport])
        {
            try
            {
                CheckObsProtocolAsync(int.Parse(portArg)).GetAwaiter().GetResult();
                File.WriteAllText(obsReport, "OK: OBS WebSocket 5 auth, sources, clut_filter A/B LUT update, SaveSourceScreenshot, and disable.");
                return 0;
            }
            catch (Exception ex)
            {
                File.WriteAllText(obsReport, ex.ToString());
                return 1;
            }
        }

        if (args.Length >= 2 && args[0] is "--self-test" or "--probe" or "--dxgi-check" or "--dxgi-bench" or "--roundtrip" or "--ui-check" or "--tray-check" or "--bench-refs" or "--raid-check")
        {
            try
            {
                string report = args[0] switch
                {
                    "--self-test" => SelfTests.RunAll(),
                    "--probe" => ProbeDisplays(),
                    "--dxgi-check" => ProbeDxgi(),
                    "--dxgi-bench" => BenchDxgi(),
                    "--roundtrip" => VerifyHardwareRoundtrip(),
                    "--ui-check" => CheckUi(args[1] + ".png"),
                    "--tray-check" => CheckTray(),
                    "--raid-check" => string.Join(Environment.NewLine, args.Skip(2).Select(p =>
                    {
                        using var bmp = new Bitmap(p);
                        var r = RaidDetector.DetectRaidState(bmp);
                        return $"{Path.GetFileName(p)}: Sil={r.SilhouetteScore:F3} TopTab={r.IsTopTabBarMenu} OutOfRaidBar={r.HasOutOfRaidBottomBar} InRaidInv={r.IsInRaidInventoryMenu}";
                    })),
                    "--bench-refs" => SelfTests.BenchmarkReferenceScreenshots(
                        args.Skip(2).Where(a => !a.StartsWith("--out=")).ToArray(),
                        args.FirstOrDefault(a => a.StartsWith("--out="))?[6..]),
                    _ => throw new InvalidOperationException("Unknown check")
                };
                File.WriteAllText(args[1], report);
                return 0;
            }
            catch (Exception ex)
            {
                File.WriteAllText(args[1], ex.ToString());
                return 1;
            }
        }

        bool trayOnly = args.Contains(StartupEntry.TrayArgument, StringComparer.OrdinalIgnoreCase);
        using var mutex = new Mutex(true, @"Local\TarkovVision.Windows", out bool first);
        if (!first)
        {
            if (!trayOnly)
            {
                try { AppSettings.Load(); } catch { }
                MessageBox.Show(
                    Language.Text(
                        "Tarkov Vision уже запущен. Открой окно через значок в трее.",
                        "Tarkov Vision is already running. Open it from the tray icon."),
                    "Tarkov Vision");
            }
            return 0;
        }

        try
        {
            var settings = AppSettings.Load();
            using var window = new MainForm(settings);
            using var context = new ApplicationContext();
            window.FormClosed += (_, _) => context.ExitThread();
            window.Start(trayOnly);
            Application.Run(context);
            return 0;
        }
        catch (Exception ex)
        {
            if (!trayOnly)
                MessageBox.Show(ex.Message, "Tarkov Vision", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
    }

    private static string ProbeDisplays()
    {
        var displays = Displays.List();
        if (displays.Count == 0)
            throw new InvalidOperationException("No active monitors found.");

        var vibrance = Vibrance.TryCreate();
        var lines = new List<string>();
        foreach (var d in displays)
        {
            string mode = d.SupportsSdrGamma ? "SDR" : d.Compatibility.ToString();
            string dvc = "N/A";
            if (!d.IsAmd && vibrance is not null)
            {
                try
                {
                    var info = vibrance.Read(d.Source);
                    dvc = $"{Vibrance.RawToPercent(info)}% (raw={info.Current})";
                }
                catch { }
            }
            lines.Add($"{d} | {mode} | DVC={dvc}");
        }
        return string.Join(Environment.NewLine, lines);
    }

    private static string BenchDxgi()
    {
        var list = Displays.List();
        var target = list.FirstOrDefault(d => d.Hdr) ?? list.FirstOrDefault()
            ?? throw new InvalidOperationException("No displays found.");
        return DxgiCapture.RunBenchmark(target, targetFrames: 32);
    }

    private static string ProbeDxgi()
    {
        var displays = Displays.List();
        if (displays.Count == 0)
            throw new InvalidOperationException("No active displays.");
        var lines = new List<string>();
        foreach (var d in displays)
        {
            bool ok = DxgiCapture.ProbeCapture(d.Source, out string detail);
            lines.Add($"{d} | {(ok ? "OK" : "FAIL")} | {detail}");
        }
        return string.Join(Environment.NewLine, lines);
    }

    private static string VerifyHardwareRoundtrip()
    {
        var displays = Displays.List().Where(d => d.SupportsSdrGamma).ToArray();
        SelfTests.Require(displays.Length > 0, "No SDR displays found for hardware roundtrip test.");

        var vibrance = Vibrance.TryCreate();
        var report = new List<string>();
        var preset = AppSettings.DefaultPresets()[0];

        foreach (var d in displays)
        {
            using var gamma = new Gamma(d.Source);
            var original = gamma.Read();
            int? origDvc = null;
            if (!d.IsAmd && vibrance is not null)
            {
                try { origDvc = vibrance.Read(d.Source).Current; }
                catch { }
            }

            try
            {
                // Apply adaptive curve as if in dark corridor, then verify and restore
                var curve = new CurveParams(0.70, 1.32, 0.45, 0.15);
                var targetRamp = ToneCurve.BuildRamp(original, curve);
                gamma.Write(targetRamp, original, verifyExact: true);
                var readBack = gamma.Read();
                SelfTests.Require(Gamma.MaxDiff(targetRamp, readBack) <= 1024, "Hardware gamma ramp did not stick.");

                if (origDvc is not null && vibrance is not null)
                {
                    var info = vibrance.Read(d.Source);
                    int targetRaw = Vibrance.PercentToRaw(preset.Vibrance, info);
                    vibrance.WriteRaw(d.Source, targetRaw);
                    SelfTests.Require(vibrance.Read(d.Source).Current == targetRaw, "NVAPI vibrance did not stick.");
                }
                report.Add($"{d}: Adaptive curve write & verify OK.");
            }
            finally
            {
                gamma.Write(original, verifyExact: true);
                if (origDvc is not null && vibrance is not null)
                    vibrance.WriteRaw(d.Source, origDvc.Value);
                SelfTests.Require(gamma.Read().SequenceEqual(original), $"{d}: Failed to restore original gamma ramp.");
                report.Add($"{d}: Baseline gamma restored byte-for-byte OK.");
            }
        }
        return string.Join(Environment.NewLine, report);
    }

    private static string CheckUi(string screenshot)
    {
        using var window = new MainForm(new AppSettings(), testMode: true);
        window.Show();
        Application.DoEvents();
        try { return window.CheckUi(screenshot); }
        finally { window.Close(); }
    }

    private static async Task CheckObsProtocolAsync(int port)
    {
        var obs = new ObsSettings(port, "test-password", "EscapeFromTarkov", true);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var conn = await ObsConnection.ConnectAsync(obs, timeout.Token);
        var sources = await conn.SourcesAsync(timeout.Token);
        SelfTests.Require(sources.Contains("EscapeFromTarkov") && sources.Contains("Сцена"), "OBS sources list mismatch.");

        string tmpDir = Path.Combine(Path.GetTempPath(), $"TarkovVision-obs-test-{Guid.NewGuid():N}");
        try
        {
            bool slotB = false;
            string lut1 = Lut3DGenerator.WriteNextLutPng(new CurveParams(0.65, 1.28, 0.40, 0.24, 0.016), 60, ref slotB, tmpDir);
            await conn.ApplyLutAsync(obs.Source, lut1, timeout.Token);

            string lut2 = Lut3DGenerator.WriteNextLutPng(new CurveParams(0.80, 1.35, 0.25, 0.28, 0.017), 62, ref slotB, tmpDir);
            await conn.ApplyLutAsync(obs.Source, lut2, timeout.Token);

            string shotPath = Path.Combine(tmpDir, "shot.png");
            await conn.SaveScreenshotAsync(obs.Source, shotPath, timeout.Token);
            await conn.DisableAsync(obs.Source, timeout.Token);
        }
        finally
        {
            if (Directory.Exists(tmpDir))
                Directory.Delete(tmpDir, recursive: true);
        }
    }

    private static string CheckTray()
    {
        using var window = new MainForm(new AppSettings(), testMode: true);
        return window.CheckTrayStartup();
    }
}
