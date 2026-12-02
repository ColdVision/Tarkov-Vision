using System.ComponentModel;
using System.Runtime.InteropServices;

namespace TarkovVision.Core;

internal enum DisplayCompatibility
{
    SdrReady,
    HdrActive,
    AcmActive,
    Mirrored,
    UnknownMode
}

internal record DisplayInfo(
    string Source,
    string Id,
    string Name,
    bool? AdvancedColor,
    bool Mirrored,
    bool IsAmd = false,
    bool Hdr = false,
    long AdapterLuid = 0,
    uint SourceId = 0,
    double SdrWhiteNits = 200.0)
{
    internal DisplayCompatibility Compatibility =>
        Mirrored ? DisplayCompatibility.Mirrored
        : Hdr ? DisplayCompatibility.HdrActive
        : AdvancedColor == true ? DisplayCompatibility.AcmActive
        : AdvancedColor == false ? DisplayCompatibility.SdrReady
        : DisplayCompatibility.UnknownMode;

    internal bool SupportsSdrGamma => Compatibility == DisplayCompatibility.SdrReady;
    internal bool SupportsMhc2 => Compatibility is DisplayCompatibility.HdrActive or DisplayCompatibility.AcmActive;
    internal bool SupportsAdaptation => SupportsSdrGamma || SupportsMhc2;
    internal double SdrWhiteScale => Math.Clamp(SdrWhiteNits / 80.0, 1.0, 12.5);

    internal string DiagnosticMessage() => Compatibility switch
    {
        DisplayCompatibility.SdrReady => Language.Text(
            "SDR подтверждён · мгновенная гамма-коррекция активна",
            "SDR confirmed · instant gamma ramp ready"),
        DisplayCompatibility.HdrActive => Language.Text(
            $"HDR активен (SDR-белый {SdrWhiteNits:0} нит) · используется аппаратный профиль Windows MHC2 (AMD/NVIDIA/Intel).",
            $"HDR active (SDR white {SdrWhiteNits:0} nits) · using Windows MHC2 hardware profile (AMD/NVIDIA/Intel)."),
        DisplayCompatibility.AcmActive => Language.Text(
            "Windows ACM активен · используется аппаратный профиль Windows MHC2 (AMD/NVIDIA/Intel).",
            "Windows ACM active · using Windows MHC2 hardware profile (AMD/NVIDIA/Intel)."),
        DisplayCompatibility.Mirrored => Language.Text(
            "Экран в режиме дублирования. Переключи в «Расширить» или «Только этот экран» для раздельного управления гаммой.",
            "Display is duplicated. Switch to Extend or Second screen only for per-display gamma control."),
        _ => Language.Text(
            "Не удалось подтвердить режим экрана.",
            "Could not confirm color mode for this display.")
    };

    public override string ToString() => $"{Name} · {Source.Split('\\').Last()}";
}

internal static class Displays
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Luid { public uint Low; public int High; }

    [StructLayout(LayoutKind.Explicit, Size = 72)]
    private struct Path
    {
        [FieldOffset(0)] public Luid SourceAdapter;
        [FieldOffset(8)] public uint SourceId;
        [FieldOffset(20)] public Luid TargetAdapter;
        [FieldOffset(28)] public uint TargetId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Header { public uint Type, Size; public Luid Adapter; public uint Id; }

    [DllImport("user32.dll")]
    private static extern int GetDisplayConfigBufferSizes(uint flags, out uint paths, out uint modes);

    [DllImport("user32.dll")]
    private static extern unsafe int QueryDisplayConfig(uint flags, ref uint paths, Path* path,
        ref uint modes, byte* mode, nint topology);

    [DllImport("user32.dll")]
    private static extern unsafe int DisplayConfigGetDeviceInfo(byte* request);

    private static unsafe byte[]? DeviceInfo(uint kind, int size, Luid adapter, uint id)
    {
        var buffer = new byte[size];
        fixed (byte* pointer = buffer)
        {
            *(Header*)pointer = new Header { Type = kind, Size = (uint)size, Adapter = adapter, Id = id };
            return DisplayConfigGetDeviceInfo(pointer) == 0 ? buffer : null;
        }
    }

    private static string ReadString(byte[] value, int offset, int length) =>
        System.Text.Encoding.Unicode.GetString(value, offset, length).Split('\0')[0];

    internal static unsafe List<DisplayInfo> List()
    {
        const uint activePaths = 2;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            int status = GetDisplayConfigBufferSizes(activePaths, out uint pathCount, out uint modeCount);
            if (status != 0)
                throw new Win32Exception(status, Language.Text(
                    $"Windows не предоставила список мониторов ({status}).",
                    $"Windows did not provide a monitor list ({status})."));
            var paths = new Path[pathCount];
            var modes = new byte[modeCount * 64];
            fixed (Path* path = paths)
            fixed (byte* mode = modes)
                status = QueryDisplayConfig(activePaths, ref pathCount, path, ref modeCount, mode, 0);
            if (status == 122)
                continue;
            if (status != 0)
                throw new Win32Exception(status, Language.Text(
                    $"Windows не предоставила конфигурацию мониторов ({status}).",
                    $"Windows did not provide the display configuration ({status})."));

            var displays = new List<DisplayInfo>();
            var amdAdapters = new Dictionary<Luid, bool>();
            foreach (var entry in paths.Take((int)pathCount))
            {
                var sourceInfo = DeviceInfo(1, 84, entry.SourceAdapter, entry.SourceId);
                var targetInfo = DeviceInfo(2, 420, entry.TargetAdapter, entry.TargetId);
                if (sourceInfo is null || targetInfo is null)
                    continue;
                string source = ReadString(sourceInfo, 20, 64);
                string name = ReadString(targetInfo, 36, 128);
                string id = ReadString(targetInfo, 164, 256);
                if (source.Length == 0 || id.Length == 0)
                    continue;
                var color2 = DeviceInfo(15, 36, entry.TargetAdapter, entry.TargetId);
                var color = color2 ?? DeviceInfo(9, 32, entry.TargetAdapter, entry.TargetId);
                bool hdr = color2 is not null && BitConverter.ToUInt32(color2, 32) == 2;
                bool? advancedColor = color is null ? null : (BitConverter.ToUInt32(color, 20) & 2) != 0;
                double sdrWhiteNits = 200.0;
                var sdrWhite = DeviceInfo(11, 24, entry.TargetAdapter, entry.TargetId);
                if (sdrWhite is not null)
                {
                    uint rawWhite = BitConverter.ToUInt32(sdrWhite, 20);
                    if (rawWhite >= 1000 && rawWhite <= 12500)
                        sdrWhiteNits = rawWhite * 80.0 / 1000.0;
                }
                if (!amdAdapters.TryGetValue(entry.TargetAdapter, out bool amd))
                {
                    var adapter = DeviceInfo(4, 276, entry.TargetAdapter, 0);
                    amd = adapter is not null && ReadString(adapter, 20, 256)
                        .Contains("PCI#VEN_1002&", StringComparison.OrdinalIgnoreCase);
                    amdAdapters.Add(entry.TargetAdapter, amd);
                }
                displays.Add(new DisplayInfo(
                    source,
                    id,
                    name.Length == 0 ? Language.Text("Монитор", "Monitor") : name,
                    advancedColor,
                    false,
                    amd,
                    hdr,
                    ((long)entry.TargetAdapter.High << 32) | entry.TargetAdapter.Low,
                    entry.SourceId,
                    sdrWhiteNits));
            }
            return displays.Select(d => d with { Mirrored = displays.Count(x => x.Source == d.Source) > 1 }).ToList();
        }
        throw new InvalidOperationException(Language.Text(
            "Конфигурация дисплеев меняется. Обнови список.",
            "The display configuration is changing. Refresh the list."));
    }
}

internal sealed class Gamma : IDisposable
{
    private readonly nint dc;
    private bool disposed;

    internal Gamma(string source)
    {
        dc = CreateDC("DISPLAY", source, null, 0);
        if (dc == 0)
            throw new InvalidOperationException(Language.Text(
                "Не удалось подключиться к монитору через Windows.",
                "Could not connect to the display through Windows."));
    }

    internal static ushort[] LinearRamp()
    {
        var ramp = new ushort[768];
        for (int i = 0; i < 256; i++)
        {
            ushort val = (ushort)(i * 257);
            ramp[i] = val;
            ramp[256 + i] = val;
            ramp[512 + i] = val;
        }
        return ramp;
    }

    internal unsafe ushort[] Read()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var values = new ushort[768];
        fixed (ushort* pointer = values)
            if (!GetDeviceGammaRamp(dc, pointer))
                throw new InvalidOperationException(Language.Text(
                    "Драйвер не предоставил гамма-таблицу.",
                    "The driver did not provide a gamma ramp."));
        return values;
    }

    internal unsafe bool TryWriteRaw(ushort[] desired)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        fixed (ushort* pointer = desired)
            return SetDeviceGammaRamp(dc, pointer);
    }

    internal void Write(ushort[] desired, ushort[]? baseline = null, bool verifyExact = false)
    {
        if (TryWriteRaw(desired))
        {
            if (verifyExact)
            {
                var observed = Read();
                if (MaxDiff(desired, observed) > 1024)
                    throw new InvalidOperationException(Language.Text(
                        "Windows не подтвердила цветовую кривую.",
                        "Windows did not confirm the gamma ramp."));
            }
            return;
        }

        // If driver rejects an extreme curve, gently attenuate toward baseline before failing.
        if (baseline is not null)
        {
            foreach (double factor in new[] { 0.85, 0.70, 0.55 })
            {
                var attenuated = Blend(baseline, desired, factor);
                if (TryWriteRaw(attenuated))
                    return;
            }
        }

        throw new InvalidOperationException(Language.Text(
            "Драйвер отклонил цветовую кривую. Проверь, что экран работает в SDR и без слишком агрессивного лимита.",
            "The driver rejected the gamma ramp. Verify the display is in SDR mode and try a milder limit."));
    }

    internal static ushort[] Blend(ushort[] baseline, ushort[] target, double factor)
    {
        var result = new ushort[768];
        for (int i = 0; i < 768; i++)
            result[i] = (ushort)Math.Clamp(
                Math.Round(baseline[i] + (target[i] - baseline[i]) * factor),
                0, ushort.MaxValue);
        return result;
    }

    internal static int MaxDiff(ushort[] a, ushort[] b)
    {
        int max = 0;
        for (int i = 0; i < Math.Min(a.Length, b.Length); i++)
        {
            int d = Math.Abs(a[i] - b[i]);
            if (d > max) max = d;
        }
        return max;
    }

    public void Dispose()
    {
        if (!disposed)
        {
            disposed = true;
            if (dc != 0)
                DeleteDC(dc);
        }
    }

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode, EntryPoint = "CreateDCW", ExactSpelling = true)]
    private static extern nint CreateDC(string driver, string device, string? output, nint data);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint dc);
    [DllImport("gdi32.dll")] private static extern unsafe bool GetDeviceGammaRamp(nint dc, ushort* ramp);
    [DllImport("gdi32.dll")] private static extern unsafe bool SetDeviceGammaRamp(nint dc, ushort* ramp);
}

internal sealed class Vibrance
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct Info { public uint Version; public int Current, Min, Max, Default; }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate nint Query(uint id);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Initialize();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
    private delegate int Lookup([MarshalAs(UnmanagedType.LPStr)] string display, out nint handle);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int DigitalVibrance(nint handle, uint output, ref Info value);

    private readonly Lookup lookup;
    private readonly DigitalVibrance read, write;

    internal static Vibrance? TryCreate()
    {
        try { return new Vibrance(); }
        catch { return null; }
    }

    internal Vibrance()
    {
        string path = System.IO.Path.Combine(Environment.SystemDirectory,
            Environment.Is64BitProcess ? "nvapi64.dll" : "nvapi.dll");
        if (!NativeLibrary.TryLoad(path, out nint library))
            throw new InvalidOperationException(Language.Text("NVIDIA NVAPI недоступен.", "NVIDIA NVAPI is unavailable."));
        var query = Marshal.GetDelegateForFunctionPointer<Query>(NativeLibrary.GetExport(library, "nvapi_QueryInterface"));
        T Function<T>(uint id) where T : Delegate
        {
            nint address = query(id);
            return address != 0 ? Marshal.GetDelegateForFunctionPointer<T>(address)
                : throw new InvalidOperationException(Language.Text(
                    "Драйвер не предоставляет Digital Vibrance.",
                    "Driver does not support Digital Vibrance."));
        }
        Check(Function<Initialize>(0x0150E828)(), Language.Text("инициализация", "initialization"));
        lookup = Function<Lookup>(0x35C29134);
        read = Function<DigitalVibrance>(0x0E45002D);
        write = Function<DigitalVibrance>(0x4A82C2B1);
    }

    private static void Check(int status, string operation)
    {
        if (status != 0)
            throw new InvalidOperationException($"NVIDIA Digital Vibrance · {operation} ({status}).");
    }

    private nint Handle(string device)
    {
        Check(lookup(device, out nint handle), Language.Text("поиск монитора", "monitor lookup"));
        if (handle == 0)
            throw new InvalidOperationException(Language.Text(
                "NVIDIA не вернула идентификатор монитора.",
                "NVIDIA did not return a display handle."));
        return handle;
    }

    private static Info NewInfo() => new() { Version = 0x10000U | (uint)Marshal.SizeOf<Info>() };

    internal Info Read(string device)
    {
        var value = NewInfo();
        Check(read(Handle(device), 0, ref value), Language.Text("чтение насыщенности", "read saturation"));
        if (value.Min >= value.Max || value.Default < value.Min || value.Default > value.Max
            || value.Current < value.Min || value.Current > value.Max)
            throw new InvalidOperationException(Language.Text(
                "Некорректный диапазон насыщенности NVIDIA.",
                "Invalid NVIDIA saturation range."));
        return value;
    }

    internal void WriteRaw(string device, int rawValue)
    {
        if (Read(device).Current == rawValue)
            return;
        var request = NewInfo();
        request.Current = rawValue;
        Check(write(Handle(device), 0, ref request), Language.Text("установка насыщенности", "set saturation"));
    }

    internal static int PercentToRaw(int percent, Info state) =>
        percent <= 50
            ? state.Min + (int)Math.Round((state.Default - state.Min) * (percent / 50.0))
            : state.Default + (int)Math.Round((state.Max - state.Default) * ((percent - 50) / 50.0));

    internal static int RawToPercent(Info state)
    {
        if (state.Current == state.Default)
            return 50;
        double percent = state.Current < state.Default
            ? 50.0 * (state.Current - state.Min) / (state.Default - state.Min)
            : 50.0 + 50.0 * (state.Current - state.Default) / (state.Max - state.Default);
        return Math.Clamp((int)Math.Round(percent), 0, 100);
    }
}
