using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace TarkovVision.Core;

internal static class Mhc2ProfileBuilder
{
    internal const int LutSize = 1024;

    // SMPTE ST.2084 (PQ) constants
    private const double PqM1 = 2610.0 / 16384.0;
    private const double PqM2 = 2523.0 / 32.0;
    private const double PqC1 = 3424.0 / 4096.0;
    private const double PqC2 = 2413.0 / 128.0;
    private const double PqC3 = 2392.0 / 128.0;

    // Rec.709 / sRGB D65 RGB <-> XYZ matrices
    private static readonly double[,] RgbToXyzD65 =
    {
        { 0.4124564, 0.3575761, 0.1804375 },
        { 0.2126729, 0.7151522, 0.0721750 },
        { 0.0193339, 0.1191920, 0.9503041 }
    };

    private static readonly double[,] XyzToRgbD65 =
    {
        {  3.2404542, -1.5371385, -0.4985314 },
        { -0.9692660,  1.8760108,  0.0415560 },
        {  0.0556434, -0.2040259,  1.0572252 }
    };

    internal static double PqToNits(double pq)
    {
        pq = Math.Clamp(pq, 0.0, 1.0);
        if (pq <= 0.0) return 0.0;
        double p = Math.Pow(pq, 1.0 / PqM2);
        double num = Math.Max(p - PqC1, 0.0);
        double den = PqC2 - PqC3 * p;
        if (den <= 1e-12) return 10000.0;
        return 10000.0 * Math.Pow(num / den, 1.0 / PqM1);
    }

    internal static double NitsToPq(double nits)
    {
        double y = Math.Clamp(nits / 10000.0, 0.0, 1.0);
        if (y <= 0.0) return 0.0;
        double ym = Math.Pow(y, PqM1);
        double pq = Math.Pow((PqC1 + PqC2 * ym) / (1.0 + PqC3 * ym), PqM2);
        return Math.Clamp(pq, 0.0, 1.0);
    }

    internal static double SrgbToLinear(double s)
    {
        s = Math.Clamp(s, 0.0, 1.0);
        return s <= 0.04045 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
    }

    internal static double LinearToSrgb(double l)
    {
        l = Math.Clamp(l, 0.0, 1.0);
        return l <= 0.0031308 ? 12.92 * l : 1.055 * Math.Pow(l, 1.0 / 2.4) - 0.055;
    }

    internal static double[] BuildLut1D(in CurveParams curve, bool isHdr, double sdrWhiteNits)
    {
        var lut = new double[LutSize];
        double whiteNits = Math.Clamp(sdrWhiteNits, 80.0, 1000.0);
        double whiteOutSrgb = ToneCurve.Evaluate(1.0, curve);
        double whiteOutNits = SrgbToLinear(whiteOutSrgb) * whiteNits;
        double blendSpan = whiteNits * 1.5;

        for (int i = 0; i < LutSize; i++)
        {
            double x = i / (double)(LutSize - 1);
            double y;
            if (!isHdr)
            {
                y = ToneCurve.Evaluate(x, curve);
            }
            else
            {
                double nitsIn = PqToNits(x);
                if (nitsIn <= whiteNits)
                {
                    double srgbIn = LinearToSrgb(nitsIn / whiteNits);
                    double srgbOut = ToneCurve.Evaluate(srgbIn, curve);
                    double nitsOut = SrgbToLinear(srgbOut) * whiteNits;
                    y = NitsToPq(nitsOut);
                }
                else
                {
                    double t = Math.Clamp((nitsIn - whiteNits) / blendSpan, 0.0, 1.0);
                    double smooth = t * t * (3.0 - 2.0 * t);
                    double offsetAtWhite = whiteOutNits - whiteNits;
                    double nitsOut = Math.Max(0.0, nitsIn + offsetAtWhite * (1.0 - smooth));
                    y = NitsToPq(nitsOut);
                }
            }

            y = Math.Clamp(y, 0.0, 1.0);
            if (i > 0 && y < lut[i - 1])
                y = lut[i - 1];
            lut[i] = y;
        }

        lut[0] = Math.Clamp(lut[0], 0.0, 0.25);
        lut[LutSize - 1] = 1.0;
        return lut;
    }

    internal static double[,] BuildXyzSaturationMatrix(int vibrancePercent)
    {
        double sat = 1.0 + (Math.Clamp(vibrancePercent, 0, 100) - 50) / 50.0;
        if (Math.Abs(sat - 1.0) <= 0.005)
        {
            return new double[,]
            {
                { 1.0, 0.0, 0.0 },
                { 0.0, 1.0, 0.0 },
                { 0.0, 0.0, 1.0 }
            };
        }

        // Linear Rec.709 saturation matrix S (preserves neutral gray: S * [1,1,1]^T = [1,1,1]^T)
        double rw = 0.2126 * (1.0 - sat);
        double gw = 0.7152 * (1.0 - sat);
        double bw = 0.0722 * (1.0 - sat);
        var s = new double[,]
        {
            { rw + sat, gw,       bw       },
            { rw,       gw + sat, bw       },
            { rw,       gw,       bw + sat }
        };

        // M_xyz = RgbToXyz * S * XyzToRgb
        return Multiply3x3(Multiply3x3(RgbToXyzD65, s), XyzToRgbD65);
    }

    internal static byte[] BuildIccProfile(
        in CurveParams curve,
        int vibrancePercent,
        bool isHdr,
        double sdrWhiteNits,
        string description = "Tarkov Vision MHC2")
    {
        double[] lut = BuildLut1D(curve, isHdr, sdrWhiteNits);
        double[,] xyzMatrix = BuildXyzSaturationMatrix(vibrancePercent);

        byte[] descTag = BuildMlucTag(description);
        byte[] cprtTag = BuildMlucTag("Tarkov Vision");
        byte[] wtptTag = BuildXyzTag(0.9642029, 1.0, 0.8249054); // D50
        byte[] rXyzTag = BuildXyzTag(0.4360657, 0.2224884, 0.0139160);
        byte[] gXyzTag = BuildXyzTag(0.3851471, 0.7168732, 0.0970764);
        byte[] bXyzTag = BuildXyzTag(0.1430664, 0.0606079, 0.7140961);
        byte[] trcTag = BuildSrgbParaTag();
        byte[] mhc2Tag = BuildMhc2Tag(lut, xyzMatrix, minNits: 0.005, maxNits: 1000.0);

        // Distinct data payloads (rTRC/gTRC/bTRC share the sRGB para payload)
        var payloads = new List<(string Sig, byte[] Data, int SharedWith)>
        {
            ("desc", descTag, -1),
            ("cprt", cprtTag, -1),
            ("wtpt", wtptTag, -1),
            ("rXYZ", rXyzTag, -1),
            ("gXYZ", gXyzTag, -1),
            ("bXYZ", bXyzTag, -1),
            ("rTRC", trcTag, -1),
            ("gTRC", trcTag, 6),
            ("bTRC", trcTag, 6),
            ("MHC2", mhc2Tag, -1)
        };

        int tagCount = payloads.Count;
        int tableSize = 4 + tagCount * 12;
        int dataOffset = Align4(128 + tableSize);

        var offsets = new int[tagCount];
        var sizes = new int[tagCount];
        int cursor = dataOffset;
        for (int i = 0; i < tagCount; i++)
        {
            if (payloads[i].SharedWith >= 0)
            {
                offsets[i] = offsets[payloads[i].SharedWith];
                sizes[i] = sizes[payloads[i].SharedWith];
            }
            else
            {
                offsets[i] = cursor;
                sizes[i] = payloads[i].Data.Length;
                cursor = Align4(cursor + sizes[i]);
            }
        }

        int totalSize = cursor;
        var icc = new byte[totalSize];

        // ICC v4.3 Header (128 bytes, big-endian)
        WriteU32(icc, 0, (uint)totalSize);
        WriteU32(icc, 8, 0x04300000); // Version 4.3.0.0
        WriteTag(icc, 12, "mntr");    // Display device profile
        WriteTag(icc, 16, "RGB ");    // Data color space
        WriteTag(icc, 20, "XYZ ");    // PCS
        WriteU16(icc, 24, 2026); WriteU16(icc, 26, 1); WriteU16(icc, 28, 1); // Date
        WriteTag(icc, 36, "acsp");    // Profile file signature
        WriteTag(icc, 40, "MSFT");    // Primary platform
        WriteS15F16(icc, 68, 0.9642029); // PCS Illuminant D50 X
        WriteS15F16(icc, 72, 1.0000000); // Y
        WriteS15F16(icc, 76, 0.8249054); // Z

        // Tag Table
        WriteU32(icc, 128, (uint)tagCount);
        for (int i = 0; i < tagCount; i++)
        {
            int entryOff = 132 + i * 12;
            WriteTag(icc, entryOff, payloads[i].Sig);
            WriteU32(icc, entryOff + 4, (uint)offsets[i]);
            WriteU32(icc, entryOff + 8, (uint)sizes[i]);
        }

        // Tag Payloads
        for (int i = 0; i < tagCount; i++)
        {
            if (payloads[i].SharedWith < 0)
                Buffer.BlockCopy(payloads[i].Data, 0, icc, offsets[i], payloads[i].Data.Length);
        }

        // Compute ICC v4 Profile ID (MD5 with flags/intent/profileId zeroed — already zero)
        byte[] md5 = MD5.HashData(icc);
        Buffer.BlockCopy(md5, 0, icc, 84, 16);

        return icc;
    }

    private static byte[] BuildMhc2Tag(double[] lut, double[,] xyzMatrix, double minNits, double maxNits)
    {
        const int headerSize = 36;
        const int matrixSize = 12 * 4; // 3x4 s15Fixed16
        int lutBlockSize = 8 + lut.Length * 4; // 'sf32' + 4-byte reserved + N * s15Fixed16

        int matrixOffset = headerSize;
        int rOffset = matrixOffset + matrixSize;
        int gOffset = rOffset + lutBlockSize;
        int bOffset = gOffset + lutBlockSize;
        int total = bOffset + lutBlockSize;

        var buf = new byte[total];
        WriteTag(buf, 0, "MHC2");
        WriteU32(buf, 4, 0);
        WriteU32(buf, 8, (uint)lut.Length);
        WriteS15F16(buf, 12, minNits);
        WriteS15F16(buf, 16, maxNits);
        WriteU32(buf, 20, (uint)matrixOffset);
        WriteU32(buf, 24, (uint)rOffset);
        WriteU32(buf, 28, (uint)gOffset);
        WriteU32(buf, 32, (uint)bOffset);

        // 3x4 row-major XYZ-to-XYZ matrix (4th column = 0)
        int m = matrixOffset;
        for (int row = 0; row < 3; row++)
        {
            WriteS15F16(buf, m, xyzMatrix[row, 0]); m += 4;
            WriteS15F16(buf, m, xyzMatrix[row, 1]); m += 4;
            WriteS15F16(buf, m, xyzMatrix[row, 2]); m += 4;
            WriteS15F16(buf, m, 0.0); m += 4;
        }

        WriteSf32Lut(buf, rOffset, lut);
        WriteSf32Lut(buf, gOffset, lut);
        WriteSf32Lut(buf, bOffset, lut);
        return buf;
    }

    private static void WriteSf32Lut(byte[] buf, int offset, double[] lut)
    {
        WriteTag(buf, offset, "sf32");
        WriteU32(buf, offset + 4, 0);
        int p = offset + 8;
        for (int i = 0; i < lut.Length; i++)
        {
            WriteS15F16(buf, p, lut[i]);
            p += 4;
        }
    }

    private static byte[] BuildMlucTag(string text)
    {
        byte[] utf16 = Encoding.BigEndianUnicode.GetBytes(text);
        var buf = new byte[28 + utf16.Length];
        WriteTag(buf, 0, "mluc");
        WriteU32(buf, 4, 0);
        WriteU32(buf, 8, 1);  // 1 record
        WriteU32(buf, 12, 12); // record size
        buf[16] = (byte)'e'; buf[17] = (byte)'n';
        buf[18] = (byte)'U'; buf[19] = (byte)'S';
        WriteU32(buf, 20, (uint)utf16.Length);
        WriteU32(buf, 24, 28);
        Buffer.BlockCopy(utf16, 0, buf, 28, utf16.Length);
        return buf;
    }

    private static byte[] BuildXyzTag(double x, double y, double z)
    {
        var buf = new byte[20];
        WriteTag(buf, 0, "XYZ ");
        WriteU32(buf, 4, 0);
        WriteS15F16(buf, 8, x);
        WriteS15F16(buf, 12, y);
        WriteS15F16(buf, 16, z);
        return buf;
    }

    private static byte[] BuildSrgbParaTag()
    {
        // ICC parametricCurveType functionType 3: Y = (a*X+b)^g (X >= d), c*X (X < d)
        var buf = new byte[32];
        WriteTag(buf, 0, "para");
        WriteU32(buf, 4, 0);
        WriteU16(buf, 8, 3);
        WriteU16(buf, 10, 0);
        WriteS15F16(buf, 12, 2.4);
        WriteS15F16(buf, 16, 1.0 / 1.055);
        WriteS15F16(buf, 20, 0.055 / 1.055);
        WriteS15F16(buf, 24, 1.0 / 12.92);
        WriteS15F16(buf, 28, 0.04045);
        return buf;
    }

    private static double[,] Multiply3x3(double[,] a, double[,] b)
    {
        var r = new double[3, 3];
        for (int i = 0; i < 3; i++)
            for (int j = 0; j < 3; j++)
                r[i, j] = a[i, 0] * b[0, j] + a[i, 1] * b[1, j] + a[i, 2] * b[2, j];
        return r;
    }

    private static int Align4(int n) => (n + 3) & ~3;

    private static void WriteTag(byte[] buf, int offset, string fourCc)
    {
        buf[offset] = (byte)fourCc[0];
        buf[offset + 1] = (byte)fourCc[1];
        buf[offset + 2] = (byte)fourCc[2];
        buf[offset + 3] = (byte)fourCc[3];
    }

    private static void WriteU16(byte[] buf, int offset, ushort val) =>
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(offset, 2), val);

    private static void WriteU32(byte[] buf, int offset, uint val) =>
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(offset, 4), val);

    private static void WriteS15F16(byte[] buf, int offset, double val)
    {
        int fixedVal = (int)Math.Clamp(Math.Round(val * 65536.0), int.MinValue, int.MaxValue);
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(offset, 4), fixedVal);
    }
}

internal sealed class HdrSetupRequiredException : UnauthorizedAccessException
{
    internal HdrSetupRequiredException(string message) : base(message) { }
}

internal sealed class Mhc2DisplayOutput : IDisplayOutput
{
    internal const int BankCount = 48;
    private const int NormalMaxIndex = 35; // 0..35 = daylight/indoor adaptation; 36..47 = adaptive Night Range Stretch
    private const int MaxLegacyBankScan = 128;
    private const long MinSwitchIntervalMs = 50; // ~20 Hz cap (fast switch, 0 FPS drop; 0 switches when steady)
    private const double IndexHysteresis = 0.78;
    private const int MaxAutomaticIndexStep = 2;
    private const double PerceptualGamma = 1.25; // Finer steps in low-lift range where eye sensitivity is highest
    private const int RebakeDebounceMs = 250;

    private const int ScopeCurrentUser = 1; // WCS_PROFILE_MANAGEMENT_SCOPE_CURRENT_USER
    private const int ProfileTypeIcc = 0;   // CPT_ICC
    private const int SubTypeStandard = 7;  // CPST_STANDARD_DISPLAY_COLOR_MODE
    private const int SubTypeExtended = 8;  // CPST_EXTENDED_DISPLAY_COLOR_MODE

    private static readonly string SystemColorDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.System),
        "spool", "drivers", "color");

    private readonly DisplayInfo display;
    private readonly Luid adapterLuid;
    private readonly int subType;
    private readonly string safeTag;
    private readonly string[] bankNames = new string[BankCount];
    private readonly bool[] associated = new bool[BankCount];
    private readonly string? previousDefaultProfile;
    private readonly Lock switchSync = new();
    private readonly HdrBankRebakeScheduler rebakeScheduler;

    private VisionPreset activePreset = AppSettings.DefaultPresets()[0];
    private int currentIndex = -1;
    private bool applied;
    private bool transitionPending;
    private bool disposed;
    private long lastApplyMs;

    internal Mhc2DisplayOutput(DisplayInfo display, VisionPreset? initialPreset = null)
    {
        this.display = display;
        adapterLuid = MakeLuid(display.AdapterLuid);
        subType = display.Hdr ? SubTypeExtended : SubTypeStandard;
        safeTag = SanitizeTag(display.Source);
        activePreset = initialPreset ?? AppSettings.DefaultPresets()[0];

        for (int i = 0; i < BankCount; i++)
            bankNames[i] = BankProfileName(safeTag, i);

        if (!IsBankReady(display))
        {
            if (IsAdministrator())
            {
                InstallBank(display, activePreset);
            }
            else
            {
                throw new HdrSetupRequiredException(Language.Text(
                    "Для плавного HDR без прав администратора выполни одноразовую настройку — нажми «Настроить HDR (1 раз)».",
                    "For smooth HDR without Administrator rights, run the one-time setup — click \"Setup HDR (1-time)\"."));
            }
        }

        previousDefaultProfile = QueryCurrentDefaultProfile();
        EnsureAllAssociated();
        // Ensure bank matches the current preset (fast in-place overwrite, no admin needed)
        BakeBankFiles(activePreset, isSuperseded: () => disposed);
        rebakeScheduler = new HdrBankRebakeScheduler(
            PresetBakeKey(activePreset, display.Hdr, display.SdrWhiteNits),
            RebakeDebounceMs,
            (_, preset, isSuperseded) => BakeBankFiles(preset, isSuperseded),
            NudgeActiveProfile);
    }

    public bool UsesDirectCurve => true;
    public bool NeedsCurveTick => transitionPending;
    public ushort[] ReadGamma() => Gamma.LinearRamp();
    public void WriteGamma(ushort[] ramp, ushort[]? baseline = null) { }
    public int? ReadVibrancePercent() => 50;
    public void WriteVibrancePercent(int percent) { }
    public void RestoreVibrance() { }

    internal static string BankProfileName(string safeTag, int index) =>
        $"TarkovVision_Bank_{safeTag}_{index:D2}.icm";

    internal static bool IsBankReady(DisplayInfo display)
    {
        string tag = SanitizeTag(display.Source);
        for (int i = 0; i < BankCount; i++)
        {
            string path = Path.Combine(SystemColorDir, BankProfileName(tag, i));
            if (!File.Exists(path))
                return false;
        }

        // If excess profiles from an older/larger bank exist (e.g. 64 -> 48), require one-time cleanup
        // so Windows ICMProfileAC stays safely below its 64-entry ceiling.
        if (File.Exists(Path.Combine(SystemColorDir, BankProfileName(tag, BankCount))))
            return false;

        if (IsAdministrator())
            return true;

        // Verify the non-admin user has write permission on the bank files
        try
        {
            foreach (int checkIdx in new[] { 0, BankCount - 1 })
            {
                string path = Path.Combine(SystemColorDir, BankProfileName(tag, checkIdx));
                using var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    internal static void InstallBank(DisplayInfo display, VisionPreset preset, string? userSid = null)
    {
        if (!IsAdministrator())
            throw new UnauthorizedAccessException(Language.Text(
                "Для одноразовой установки HDR-профилей требуются права администратора.",
                "Administrator rights are required for one-time HDR profile installation."));

        string tag = SanitizeTag(display.Source);
        var luid = MakeLuid(display.AdapterLuid);

        // Clean up any legacy A/B files, stale bank tags from prior DISPLAY numbering (e.g. DISPLAY1 -> DISPLAY11),
        // and any excess bank files >= BankCount so Windows ICMProfileAC stays safely under its 64-entry ceiling.
        CleanupLegacyAbProfiles(tag, luid, display.SourceId, display.Hdr);
        DissociateOtherBankTags(tag, luid, display.SourceId, display.Hdr);
        for (int i = BankCount; i < MaxLegacyBankScan; i++)
        {
            string excessName = BankProfileName(tag, i);
            string excessPath = Path.Combine(SystemColorDir, excessName);
            if (!File.Exists(excessPath)) continue;
            try
            {
                _ = ColorProfileRemoveDisplayAssociation(
                    ScopeCurrentUser, excessName, luid, display.SourceId,
                    dissociateAdvancedColor: display.Hdr);
                File.Delete(excessPath);
            }
            catch { }
        }

        SecurityIdentifier? targetSid = null;
        if (!string.IsNullOrWhiteSpace(userSid))
        {
            try { targetSid = new SecurityIdentifier(userSid); }
            catch { }
        }
        targetSid ??= WindowsIdentity.GetCurrent().User;

        for (int i = 0; i < BankCount; i++)
        {
            string name = BankProfileName(tag, i);
            string path = Path.Combine(SystemColorDir, name);
            var (curve, vib) = BuildBankStep(preset, i);
            byte[] icc = Mhc2ProfileBuilder.BuildIccProfile(
                curve, vib, display.Hdr, display.SdrWhiteNits,
                $"Tarkov Vision {(display.Hdr ? "HDR" : "ACM")} #{i:D2}");

            File.WriteAllBytes(path, icc);

            if (targetSid is not null)
            {
                var fi = new FileInfo(path);
                var acl = fi.GetAccessControl();
                acl.AddAccessRule(new FileSystemAccessRule(
                    targetSid,
                    FileSystemRights.Modify,
                    AccessControlType.Allow));
                fi.SetAccessControl(acl);
            }

            int hr = ColorProfileAddDisplayAssociation(
                ScopeCurrentUser,
                name,
                luid,
                display.SourceId,
                setAsDefault: false,
                associateAsAdvancedColor: display.Hdr);
            if (hr < 0)
                throw new InvalidOperationException(Language.Text(
                    $"Windows отклонила MHC2-профиль #{i:D2} (0x{hr:X8}). Убедись, что установлена Windows 11 22H2+.",
                    $"Windows rejected MHC2 profile #{i:D2} (0x{hr:X8}). Ensure Windows 11 22H2 or later is installed."));
        }
    }

    internal static void UninstallBank(DisplayInfo display)
    {
        string tag = SanitizeTag(display.Source);
        var luid = MakeLuid(display.AdapterLuid);
        CleanupLegacyAbProfiles(tag, luid, display.SourceId, display.Hdr);
        DissociateOtherBankTags(tag, luid, display.SourceId, display.Hdr);

        for (int i = 0; i < MaxLegacyBankScan; i++)
        {
            string name = BankProfileName(tag, i);
            string path = Path.Combine(SystemColorDir, name);
            if (i >= BankCount && !File.Exists(path)) continue;
            try
            {
                _ = ColorProfileRemoveDisplayAssociation(
                    ScopeCurrentUser, name, luid, display.SourceId,
                    dissociateAdvancedColor: display.Hdr);
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch { }
        }
    }

    internal static (CurveParams Curve, int Vibrance) BuildBankStep(VisionPreset preset, int index)
    {
        index = Math.Clamp(index, 0, BankCount - 1);
        double maxSl = preset.MaxShadowLift / 100.0;
        double maxGamma = preset.MaxGamma / 100.0;
        double maxHr = preset.MaxHighlightRolloff / 100.0;
        double maxContrast = preset.Contrast / 100.0;

        if (preset.IsManual && index == BankCount - 1)
        {
            double manualAnchor = 0.015 * Math.Clamp(maxSl / 0.60, 0.0, 1.0);
            return (new CurveParams(maxSl, maxGamma, maxHr, maxContrast, manualAnchor, 0.0), preset.Vibrance);
        }

        if (index == 0)
            return (CurveParams.Neutral, preset.Vibrance);

        if (index <= NormalMaxIndex)
        {
            double u = index / (double)NormalMaxIndex;
            double t = Math.Pow(u, PerceptualGamma);
            double sl = maxSl * t;
            double gamma = 1.0 + (maxGamma - 1.0) * Math.Pow(t, 0.92);
            double hr = maxHr * Math.Clamp(0.20 + 0.80 * t, 0.0, 1.0) * Math.Min(1.0, t * 2.5);
            double ct = maxContrast * Math.Clamp(0.55 + 0.45 * t, 0.0, 1.0) * Math.Min(1.0, t * 3.0);
            double ba = 0.012 * Math.Clamp(sl / 0.45, 0.0, 1.0);
            int vib = preset.Vibrance <= 50
                ? preset.Vibrance
                : Math.Clamp((int)Math.Round(50.0 + (preset.Vibrance - 50) * (0.65 + 0.35 * (1.0 - t))), 0, 100);
            return (new CurveParams(sl, gamma, hr, ct, ba, 0.0), vib);
        }

        // Steps 36..47: Adaptive Night Range Stretch (matches OBS / SDR NightGain on dark night maps)
        double nightU = (index - NormalMaxIndex) / (double)(BankCount - 1 - NormalMaxIndex);
        double nightGain = maxSl * nightU;
        double nightAnchor = 0.012 + 0.008 * nightU;
        int nightVib = preset.Vibrance <= 50
            ? preset.Vibrance
            : Math.Clamp((int)Math.Round(50.0 + (preset.Vibrance - 50) * 0.65), 0, 100);
        return (new CurveParams(maxSl, maxGamma, maxHr, maxContrast, nightAnchor, nightGain), nightVib);
    }

    internal static double ComputeBankFraction(in CurveParams curve, VisionPreset preset)
    {
        if (preset.IsManual)
            return 1.0;
        if (curve.IsNearNeutral)
            return 0.0;

        double maxSl = preset.MaxShadowLift / 100.0;
        double maxGamma = preset.MaxGamma / 100.0;
        double normalCap = NormalMaxIndex / (double)(BankCount - 1);

        double slFrac = maxSl > 0.01 ? Math.Clamp(curve.ShadowLift / maxSl, 0.0, 1.0) : 0.0;
        double gmFrac = (maxGamma - 1.0) > 0.01 ? Math.Clamp((curve.Gamma - 1.0) / (maxGamma - 1.0), 0.0, 1.0) : slFrac;
        double linearT = Math.Clamp(maxSl > 0.01 ? (0.72 * slFrac + 0.28 * gmFrac) : gmFrac, 0.0, 1.0);
        double normalPosition = Math.Pow(linearT, 1.0 / PerceptualGamma) * normalCap;
        if (maxSl <= 0.01 || curve.NightGain <= 0)
            return normalPosition;

        double nightFraction = Math.Clamp(curve.NightGain / maxSl, 0.0, 1.0);
        double blend = Math.Min(1.0, nightFraction / 0.20);
        blend *= blend * (3.0 - 2.0 * blend);
        return normalPosition + (normalCap - normalPosition) * blend + (1.0 - normalCap) * nightFraction;
    }

    internal static int LimitAutomaticBankStep(int current, int requested)
    {
        int start = Math.Max(0, current);
        return Math.Clamp(requested, start - MaxAutomaticIndexStep, start + MaxAutomaticIndexStep);
    }

    public void ApplyCurve(in CurveParams curve, int vibrancePercent, VisionPreset? preset = null, bool force = false)
    {
        if (disposed) return;

        if (preset is not null)
        {
            activePreset = preset;
            ScheduleRebakeIfNeeded(preset);
        }

        double t = ComputeBankFraction(curve, activePreset);
        double rawPos = t * (BankCount - 1);
        long now = Environment.TickCount64;

        lock (switchSync)
        {
            if (disposed) return;

            transitionPending = false;
            if (!force && applied && currentIndex >= 0)
            {
                if (Math.Abs(rawPos - currentIndex) < IndexHysteresis)
                    return;
                if (now - lastApplyMs < MinSwitchIntervalMs)
                {
                    transitionPending = true;
                    return;
                }
            }

            int nextIndex = Math.Clamp((int)Math.Round(rawPos), 0, BankCount - 1);
            if (!force && !activePreset.IsManual)
            {
                int requested = nextIndex;
                nextIndex = LimitAutomaticBankStep(currentIndex, requested);
                transitionPending = nextIndex != requested;
            }
            if (!force && applied && nextIndex == currentIndex)
                return;

            SwitchToIndexLocked(nextIndex);
            applied = true;
            currentIndex = nextIndex;
            lastApplyMs = now;
        }
    }

    public void RestoreOriginal()
    {
        lock (switchSync)
        {
            if (disposed) return;
            try
            {
                if (!string.IsNullOrWhiteSpace(previousDefaultProfile)
                    && !previousDefaultProfile.StartsWith("TarkovVision_", StringComparison.OrdinalIgnoreCase))
                {
                    ColorProfileSetDisplayDefaultAssociation(
                        ScopeCurrentUser,
                        previousDefaultProfile,
                        ProfileTypeIcc,
                        subType,
                        adapterLuid,
                        display.SourceId);
                }
                else if (currentIndex >= 0 && currentIndex < BankCount)
                {
                    // No prior custom profile existed: removing the active bank association restores factory Windows HDR/ACM.
                    _ = ColorProfileRemoveDisplayAssociation(
                        ScopeCurrentUser,
                        bankNames[currentIndex],
                        adapterLuid,
                        display.SourceId,
                        dissociateAdvancedColor: display.Hdr);
                    associated[currentIndex] = false;
                }
            }
            catch { }
            applied = false;
            transitionPending = false;
            currentIndex = -1;
        }
    }

    public void ResetToCleanDefault()
    {
        if (disposed) return;
        lock (switchSync)
        {
            try
            {
                for (int i = 0; i < BankCount; i++)
                {
                    _ = ColorProfileRemoveDisplayAssociation(
                        ScopeCurrentUser,
                        bankNames[i],
                        adapterLuid,
                        display.SourceId,
                        dissociateAdvancedColor: display.Hdr);
                    associated[i] = false;
                }
            }
            catch { }
            applied = false;
            transitionPending = false;
            currentIndex = -1;
        }
    }

    public void Dispose()
    {
        lock (switchSync)
        {
            if (disposed) return;
            rebakeScheduler.Dispose();
            RestoreOriginal();
            disposed = true;
        }
    }

    private void SwitchToIndexLocked(int index)
    {
        string name = bankNames[index];
        if (!associated[index])
        {
            int addHr = ColorProfileAddDisplayAssociation(
                ScopeCurrentUser,
                name,
                adapterLuid,
                display.SourceId,
                setAsDefault: false,
                associateAsAdvancedColor: display.Hdr);
            if (addHr >= 0)
                associated[index] = true;
        }

        int hr = ColorProfileSetDisplayDefaultAssociation(
            ScopeCurrentUser,
            name,
            ProfileTypeIcc,
            subType,
            adapterLuid,
            display.SourceId);
        if (hr < 0)
        {
            // Fallback: re-associate with setAsDefault=true in case Windows cleared associations on display mode change
            int retryHr = ColorProfileAddDisplayAssociation(
                ScopeCurrentUser,
                name,
                adapterLuid,
                display.SourceId,
                setAsDefault: true,
                associateAsAdvancedColor: display.Hdr);
            if (retryHr < 0)
                throw new InvalidOperationException(Language.Text(
                    $"Windows отклонила переключение MHC2-профиля (0x{retryHr:X8}).",
                    $"Windows rejected MHC2 profile switch (0x{retryHr:X8})."));
            associated[index] = true;
        }
    }

    private static void DissociateOtherBankTags(string activeTag, Luid luid, uint sourceId, bool isHdr)
    {
        string activePrefix = $"TarkovVision_Bank_{activeTag}_";
        try
        {
            foreach (string path in Directory.EnumerateFiles(SystemColorDir, "TarkovVision_Bank_*.icm"))
            {
                string name = Path.GetFileName(path);
                if (name.StartsWith(activePrefix, StringComparison.OrdinalIgnoreCase))
                    continue;
                try
                {
                    _ = ColorProfileRemoveDisplayAssociation(
                        ScopeCurrentUser,
                        name,
                        luid,
                        sourceId,
                        dissociateAdvancedColor: isHdr);
                }
                catch { }
            }
        }
        catch { }
    }

    private void EnsureAllAssociated()
    {
        // Self-heal if Windows renumbered this display (e.g. DISPLAY1 -> DISPLAY11) and left old bank associations
        // attached to the same hardware monitor, which would otherwise exceed Windows' 64-profile ICMProfileAC limit.
        DissociateOtherBankTags(safeTag, adapterLuid, display.SourceId, display.Hdr);

        for (int i = 0; i < BankCount; i++)
        {
            int hr = ColorProfileAddDisplayAssociation(
                ScopeCurrentUser,
                bankNames[i],
                adapterLuid,
                display.SourceId,
                setAsDefault: false,
                associateAsAdvancedColor: display.Hdr);
            associated[i] = hr >= 0;
        }
    }

    private static string PresetBakeKey(VisionPreset p, bool hdr, double sdrNits) =>
        $"{p.MaxShadowLift}|{p.MaxGamma}|{p.MaxHighlightRolloff}|{p.Contrast}|{p.Vibrance}|{p.IsManual}|{hdr}|{sdrNits:0}";

    private void ScheduleRebakeIfNeeded(VisionPreset preset)
    {
        if (disposed) return;
        string key = PresetBakeKey(preset, display.Hdr, display.SdrWhiteNits);
        rebakeScheduler.Request(key, preset);
    }

    private bool BakeBankFiles(VisionPreset preset, Func<bool> isSuperseded)
    {
        // Overwrite existing files in place via FileMode.Create (no File.Move/new-file creation needed,
        // so standard non-admin users with Modify ACL on the .icm files can update them freely).
        // Runs sequentially on a single worker without holding any UI state lock.
        for (int i = 0; i < BankCount; i++)
        {
            if (disposed || isSuperseded())
                return false;
            var (curve, vib) = BuildBankStep(preset, i);
            byte[] icc = Mhc2ProfileBuilder.BuildIccProfile(
                curve, vib, display.Hdr, display.SdrWhiteNits,
                $"Tarkov Vision {(display.Hdr ? "HDR" : "ACM")} #{i:D2}");
            string path = Path.Combine(SystemColorDir, bankNames[i]);
            using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);
            fs.Write(icc, 0, icc.Length);
        }
        return !disposed && !isSuperseded();
    }

    private void NudgeActiveProfile()
    {
        lock (switchSync)
        {
            if (!disposed && applied && currentIndex >= 0 && currentIndex < BankCount)
            {
                int other = currentIndex == 0 ? 1 : currentIndex - 1;
                try
                {
                    SwitchToIndexLocked(other);
                    SwitchToIndexLocked(currentIndex);
                }
                catch { }
            }
        }
    }

    internal static string RunSmoothBenchmark(DisplayInfo display)
    {
        if (!IsAdministrator() && !IsBankReady(display))
            throw new UnauthorizedAccessException(Language.Text(
                "Запусти бенчмарк от имени администратора или сначала выполни настройку HDR.",
                "Run benchmark as Administrator or complete HDR setup first."));

        var benchPreset = AppSettings.DefaultPresets()[0];
        using var output = new Mhc2DisplayOutput(display, benchPreset);
        var sw = new System.Diagnostics.Stopwatch();
        var times = new List<double>();
        try
        {
            for (int step = 0; step < BankCount * 2; step++)
            {
                int idx = step < BankCount ? step : (BankCount * 2 - 1) - step;
                var (curve, vib) = BuildBankStep(benchPreset, idx);
                sw.Restart();
                output.ApplyCurve(curve, vib, benchPreset, force: true);
                sw.Stop();
                times.Add(sw.Elapsed.TotalMilliseconds);
                int sleep = Math.Max(0, (int)MinSwitchIntervalMs - (int)sw.ElapsedMilliseconds);
                if (sleep > 0) Thread.Sleep(sleep);
            }
        }
        finally
        {
            output.RestoreOriginal();
        }

        return $"""
            Display: {display} ({display.Compatibility}, SDR white {display.SdrWhiteNits:0} nits)
            Bank ({BankCount} profiles, ~15 Hz switch-only): avg {times.Average():0.0} ms | min {times.Min():0.0} ms | max {times.Max():0.0} ms
            Original profile restored.
            """;
    }

    private static void CleanupLegacyAbProfiles(string tag, Luid luid, uint sourceId, bool isHdr)
    {
        foreach (string suffix in new[] { "A", "B" })
        {
            string name = $"TarkovVision_{tag}_{suffix}.icm";
            try
            {
                _ = ColorProfileRemoveDisplayAssociation(
                    ScopeCurrentUser, name, luid, sourceId, dissociateAdvancedColor: isHdr);
                string path = Path.Combine(SystemColorDir, name);
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch { }
        }
    }

    private string? QueryCurrentDefaultProfile()
    {
        try
        {
            int hr = ColorProfileGetDisplayDefault(
                ScopeCurrentUser,
                adapterLuid,
                display.SourceId,
                ProfileTypeIcc,
                subType,
                out nint ptr);
            if (hr >= 0 && ptr != 0)
            {
                try { return Marshal.PtrToStringUni(ptr); }
                finally { LocalFree(ptr); }
            }
        }
        catch { }
        return null;
    }

    private static Luid MakeLuid(long luid) => new()
    {
        Low = unchecked((uint)(luid & 0xFFFFFFFFL)),
        High = unchecked((int)(luid >> 32))
    };

    internal static bool IsAdministrator()
    {
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    internal static string? CurrentUserSid()
    {
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            return id.User?.Value;
        }
        catch
        {
            return null;
        }
    }

    private static string SanitizeTag(string source)
    {
        var sb = new StringBuilder(16);
        foreach (char c in source)
            if (char.IsLetterOrDigit(c))
                sb.Append(c);
        return sb.Length > 0 ? sb.ToString() : "DISP";
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Luid
    {
        public uint Low;
        public int High;
    }

    [DllImport("mscms.dll", CharSet = CharSet.Unicode)]
    private static extern int ColorProfileAddDisplayAssociation(
        int scope,
        string profileName,
        Luid targetAdapterId,
        uint sourceId,
        [MarshalAs(UnmanagedType.Bool)] bool setAsDefault,
        [MarshalAs(UnmanagedType.Bool)] bool associateAsAdvancedColor);

    [DllImport("mscms.dll", CharSet = CharSet.Unicode)]
    private static extern int ColorProfileSetDisplayDefaultAssociation(
        int scope,
        string profileName,
        int profileType,
        int profileSubType,
        Luid targetAdapterId,
        uint sourceId);

    [DllImport("mscms.dll", CharSet = CharSet.Unicode)]
    private static extern int ColorProfileRemoveDisplayAssociation(
        int scope,
        string profileName,
        Luid targetAdapterId,
        uint sourceId,
        [MarshalAs(UnmanagedType.Bool)] bool dissociateAdvancedColor);

    [DllImport("mscms.dll", CharSet = CharSet.Unicode)]
    private static extern int ColorProfileGetDisplayDefault(
        int scope,
        Luid targetAdapterId,
        uint sourceId,
        int profileType,
        int profileSubType,
        out nint profileName);

    [DllImport("kernel32.dll")]
    private static extern nint LocalFree(nint hMem);
}

internal sealed class HdrBankRebakeScheduler : IDisposable
{
    private readonly Lock stateLock = new();
    private readonly int debounceMs;
    private readonly Func<string, VisionPreset, Func<bool>, bool> bakeAction;
    private readonly Action? onCommitted;

    private string? committedKey;
    private string? desiredKey;
    private VisionPreset? desiredPreset;
    private CancellationTokenSource? debounceCts;
    private bool workerRunning;
    private bool disposed;

    internal string? CommittedKey { get { lock (stateLock) return committedKey; } }
    internal bool IsIdle { get { lock (stateLock) return !workerRunning && debounceCts is null; } }

    internal HdrBankRebakeScheduler(
        string initialCommittedKey,
        int debounceMs,
        Func<string, VisionPreset, Func<bool>, bool> bakeAction,
        Action? onCommitted = null)
    {
        committedKey = initialCommittedKey;
        desiredKey = initialCommittedKey;
        this.debounceMs = debounceMs;
        this.bakeAction = bakeAction;
        this.onCommitted = onCommitted;
    }

    internal void Request(string key, VisionPreset preset)
    {
        lock (stateLock)
        {
            if (disposed) return;
            bool sameAsDesired = string.Equals(desiredKey, key, StringComparison.Ordinal);
            desiredKey = key;
            desiredPreset = preset;

            // Returning to the already-committed bank before any write starts (e.g. A -> B -> A):
            // cancel the pending debounce for B and leave A intact with 0 disk writes.
            if (!workerRunning && string.Equals(committedKey, key, StringComparison.Ordinal))
            {
                CancelDebounceLocked();
                return;
            }

            // Duplicate request for the exact same desired state already pending or baking:
            // do not restart debounce or schedule extra bakes.
            if (sameAsDesired && (debounceCts is not null || workerRunning))
                return;

            // A single writer is already running: it checks desiredKey between files and loops
            // until committedKey == desiredKey without blocking this caller on disk I/O.
            if (workerRunning)
            {
                CancelDebounceLocked();
                return;
            }

            CancelDebounceLocked();
            var cts = new CancellationTokenSource();
            debounceCts = cts;
            var token = cts.Token;
            _ = Task.Run(() => DebounceAndRunAsync(cts, token));
        }
    }

    private void CancelDebounceLocked()
    {
        if (debounceCts is null) return;
        try { debounceCts.Cancel(); }
        catch { }
        debounceCts = null;
    }

    private bool IsSuperseded(string workKey)
    {
        lock (stateLock)
            return disposed || !string.Equals(desiredKey, workKey, StringComparison.Ordinal);
    }

    private async Task DebounceAndRunAsync(CancellationTokenSource cts, CancellationToken token)
    {
        try
        {
            if (debounceMs > 0)
                await Task.Delay(debounceMs, token);
        }
        catch (OperationCanceledException)
        {
            cts.Dispose();
            return;
        }

        lock (stateLock)
        {
            if (ReferenceEquals(debounceCts, cts))
                debounceCts = null;
            cts.Dispose();

            if (disposed || token.IsCancellationRequested || workerRunning)
                return;
            if (desiredKey is null || desiredPreset is null || string.Equals(committedKey, desiredKey, StringComparison.Ordinal))
                return;
            workerRunning = true;
        }

        try
        {
            while (true)
            {
                string workKey;
                VisionPreset workPreset;
                lock (stateLock)
                {
                    if (disposed || desiredKey is null || desiredPreset is null
                        || string.Equals(committedKey, desiredKey, StringComparison.Ordinal))
                    {
                        workerRunning = false;
                        return;
                    }
                    workKey = desiredKey;
                    workPreset = desiredPreset;
                    // Disk is about to be modified: mark committedKey dirty so returning to A
                    // while B is mid-write forces A to be cleanly re-baked afterward.
                    committedKey = null;
                }

                bool completed = bakeAction(workKey, workPreset, () => IsSuperseded(workKey));
                bool notify = false;

                lock (stateLock)
                {
                    if (completed && !disposed && string.Equals(desiredKey, workKey, StringComparison.Ordinal))
                    {
                        committedKey = workKey;
                        workerRunning = false;
                        notify = true;
                    }
                    else if (disposed)
                    {
                        workerRunning = false;
                        return;
                    }
                }

                if (notify)
                {
                    onCommitted?.Invoke();
                    return;
                }
            }
        }
        catch
        {
            lock (stateLock) { workerRunning = false; }
        }
    }

    public void Dispose()
    {
        lock (stateLock)
        {
            if (disposed) return;
            disposed = true;
            CancelDebounceLocked();
        }
    }
}
