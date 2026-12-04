using System.Runtime.InteropServices;

namespace TarkovVision.Core;

internal enum CaptureOutcome
{
    Captured,
    NoNewFrame,
    AccessLost,
    Failed
}

internal sealed unsafe class DxgiCapture : IDisposable
{
    private static readonly Guid IidIDXGIFactory1 = new("770aae78-f26f-4dba-a829-253c83d1b387");
    private static readonly Guid IidIDXGIOutput1 = new("00cddea8-939b-4b83-a340-a685226666cc");
    private static readonly Guid IidIDXGIOutput5 = new("80a07424-ab52-42eb-833c-0c42fd282d98");
    private static readonly Guid IidID3D11Texture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");

    private const uint DXGI_ERROR_NOT_FOUND = 0x887A0002;
    private const uint DXGI_ERROR_ACCESS_LOST = 0x887A0026;
    private const uint DXGI_ERROR_WAIT_TIMEOUT = 0x887A0027;
    private const uint D3D_DRIVER_TYPE_UNKNOWN = 0;
    private const uint D3D11_SDK_VERSION = 7;
    private const uint D3D11_USAGE_STAGING = 3;
    private const uint D3D11_CPU_ACCESS_READ = 0x20000;
    private const uint D3D11_MAP_READ = 1;

    private readonly string targetDeviceName;
    private readonly bool preferHdrFp16;
    private nint d3dDevice;
    private nint d3dContext;
    private nint duplication;
    private nint stagingTexture;
    private uint stagingWidth;
    private uint stagingHeight;
    private uint stagingFormat;
    private bool disposed;

    internal DxgiCapture(string deviceName, bool preferHdrFp16 = false)
    {
        targetDeviceName = deviceName;
        this.preferHdrFp16 = preferHdrFp16;
        Initialize();
    }

    internal static bool ProbeCapture(string deviceName, out string detail)
    {
        try
        {
            using var cap = new DxgiCapture(deviceName);
            for (int attempt = 0; attempt < 5; attempt++)
            {
                var outcome = cap.TryCapture(RoiMode.TarkovMasked, 20, 95, false, out var stats, out _, out string? error);
                if (outcome == CaptureOutcome.Captured)
                {
                    detail = $"DXGI OK ({cap.stagingWidth}x{cap.stagingHeight}, fmt={cap.stagingFormat}, samples={stats.SampleCount}, P20={stats.ShadowP:P1}, P95={stats.HighlightP:P1})";
                    return true;
                }
                if (outcome is CaptureOutcome.AccessLost or CaptureOutcome.Failed)
                {
                    detail = error ?? outcome.ToString();
                    return false;
                }
                Thread.Sleep(35);
            }
            detail = $"DXGI Duplication attached ({cap.stagingWidth}x{cap.stagingHeight}), static desktop (no new frame during probe).";
            return true;
        }
        catch (Exception ex)
        {
            detail = ex.Message;
            return false;
        }
    }

    internal static string RunBenchmark(DisplayInfo display, int targetFrames = 32)
    {
        using var cap = new DxgiCapture(display.Source, preferHdrFp16: display.Hdr);
        var acqList = new List<double>(targetFrames);
        var mapList = new List<double>(targetFrames);
        var anaList = new List<double>(targetFrames);
        var totList = new List<double>(targetFrames);
        var swTotal = System.Diagnostics.Stopwatch.StartNew();

        // Warm up 2 frames (allocates staging texture on frame 1)
        int warmed = 0;
        while (warmed < 2 && swTotal.Elapsed.TotalSeconds < 3.0)
        {
            if (cap.TryCaptureTimed(RoiMode.TarkovMasked, 20, 95, true, display.SdrWhiteScale, out _, out _, out _, out _) == CaptureOutcome.Captured)
                warmed++;
            else
                Thread.Sleep(20);
        }

        while (totList.Count < targetFrames && swTotal.Elapsed.TotalSeconds < 12.0)
        {
            var outcome = cap.TryCaptureTimed(RoiMode.TarkovMasked, 20, 95, true, display.SdrWhiteScale,
                out double acqMs, out double mapMs, out double anaMs, out string? err);
            if (outcome == CaptureOutcome.Captured)
            {
                acqList.Add(acqMs);
                mapList.Add(mapMs);
                anaList.Add(anaMs);
                totList.Add(acqMs + mapMs + anaMs);
                Thread.Sleep(240); // ~4 Hz target cadence
            }
            else if (outcome is CaptureOutcome.AccessLost or CaptureOutcome.Failed)
            {
                return $"DXGI bench error: {err ?? outcome.ToString()}";
            }
            else
            {
                Thread.Sleep(25);
            }
        }

        if (totList.Count == 0)
            return $"DXGI bench: 0 new frames captured on {display.Name} ({display.Source}) during 12s (desktop completely static).";

        static string Fmt(List<double> v)
        {
            var s = v.OrderBy(x => x).ToList();
            double avg = s.Average();
            double p50 = s[s.Count / 2];
            double p95 = s[Math.Min(s.Count - 1, (int)Math.Floor(s.Count * 0.95))];
            double max = s[^1];
            return $"avg={avg:F2}ms  p50={p50:F2}ms  p95={p95:F2}ms  max={max:F2}ms";
        }

        double totalAvg = totList.Average();
        double cycleDutyAt4Hz = totalAvg * 4.0 / 10.0; // (ms/frame * 4 frames/s) / 1000ms * 100%
        int bpp = cap.stagingFormat == 10 ? 8 : 4;
        double frameMiB = cap.stagingWidth * (double)cap.stagingHeight * bpp / (1024.0 * 1024.0);

        return string.Join(Environment.NewLine, [
            $"Display: {display.Name} ({display.Source}) | HDR={display.Hdr} | Resolution={cap.stagingWidth}x{cap.stagingHeight} | DXGI_FORMAT={cap.stagingFormat} ({frameMiB:F1} MiB/frame, {frameMiB * 4:F1} MiB/s @ 4 Hz)",
            $"Frames captured: {totList.Count} (with full ROI + RaidDetector)",
            $"  Acquire+CopyResource : {Fmt(acqList)}",
            $"  Map (GPU->CPU wait)  : {Fmt(mapList)}",
            $"  Analyze+Raid+Unmap   : {Fmt(anaList)}",
            $"  TOTAL per frame      : {Fmt(totList)}",
            $"  Wall-clock cycle duty @ 4 Hz (incl. GPU->CPU Map wait): {cycleDutyAt4Hz:F2}%"
        ]);
    }

    private CaptureOutcome TryCaptureTimed(
        RoiMode roi, int shadowPercentile, int highlightPercentile, bool detectSilhouette, double sdrWhiteScale,
        out double acqCopyMs, out double mapMs, out double analyzeMs, out string? error)
    {
        acqCopyMs = mapMs = analyzeMs = 0;
        error = null;
        if (disposed || duplication == 0) { error = "Disposed"; return CaptureOutcome.Failed; }

        var sw = System.Diagnostics.Stopwatch.StartNew();
        int hr = AcquireNextFrame(duplication, 0, out DxgiOutDuplFrameInfo info, out nint resource);
        if ((uint)hr == DXGI_ERROR_WAIT_TIMEOUT) return CaptureOutcome.NoNewFrame;
        if ((uint)hr == DXGI_ERROR_ACCESS_LOST) { error = "ACCESS_LOST"; return CaptureOutcome.AccessLost; }
        if (hr < 0) { error = $"AcquireNextFrame 0x{hr:X8}"; return CaptureOutcome.Failed; }

        try
        {
            if (info.LastPresentTime == 0 || resource == 0) return CaptureOutcome.NoNewFrame;
            Guid texIid = IidID3D11Texture2D;
            hr = QueryInterface(resource, ref texIid, out nint frameTex);
            if (hr < 0 || frameTex == 0) { error = $"QI 0x{hr:X8}"; return CaptureOutcome.Failed; }
            try
            {
                Tex2DGetDesc(frameTex, out D3D11Texture2DDesc desc);
                EnsureStagingTexture(desc.Width, desc.Height, desc.Format);
                ContextCopyResource(d3dContext, stagingTexture, frameTex);
            }
            finally { Release(frameTex); }
        }
        finally
        {
            if (resource != 0) Release(resource);
            ReleaseFrame(duplication);
        }
        acqCopyMs = sw.Elapsed.TotalMilliseconds;

        sw.Restart();
        hr = ContextMap(d3dContext, stagingTexture, 0, D3D11_MAP_READ, 0, out D3D11MappedSubresource mapped);
        mapMs = sw.Elapsed.TotalMilliseconds;
        if (hr < 0 || mapped.pData == 0) { error = $"Map 0x{hr:X8}"; return CaptureOutcome.Failed; }

        sw.Restart();
        try
        {
            var stats = FrameAnalyzer.AnalyzePointer(
                (byte*)mapped.pData, (int)mapped.RowPitch, (int)stagingWidth, (int)stagingHeight,
                stagingFormat, roi, shadowPercentile, highlightPercentile, sdrWhiteScale: sdrWhiteScale);
            if (detectSilhouette)
            {
                _ = RaidDetector.DetectRaidState(
                    (byte*)mapped.pData, (int)mapped.RowPitch, (int)stagingWidth, (int)stagingHeight,
                    stagingFormat, sdrWhiteScale);
            }
            return stats.SampleCount > 0 ? CaptureOutcome.Captured : CaptureOutcome.NoNewFrame;
        }
        finally
        {
            ContextUnmap(d3dContext, stagingTexture, 0);
            analyzeMs = sw.Elapsed.TotalMilliseconds;
        }
    }

    private void Initialize()
    {
        Guid factoryIid = IidIDXGIFactory1;
        int hr = CreateDXGIFactory1(ref factoryIid, out nint factory);
        if (hr < 0 || factory == 0)
            throw new InvalidOperationException(Language.Text(
                $"Не удалось создать DXGI Factory (0x{hr:X8}).",
                $"Failed to create DXGI Factory (0x{hr:X8})."));

        try
        {
            nint foundAdapter = 0;
            nint foundOutput1 = 0;
            uint adapterIndex = 0;

            while (EnumAdapters1(factory, adapterIndex++, out nint adapter) == 0)
            {
                try
                {
                    uint outputIndex = 0;
                    while (EnumOutputs(adapter, outputIndex++, out nint output) == 0)
                    {
                        try
                        {
                            hr = OutputGetDesc(output, out DxgiOutputDesc desc);
                            string outputName = desc.GetDeviceName();
                            if (hr == 0 && string.Equals(outputName, targetDeviceName, StringComparison.OrdinalIgnoreCase))
                            {
                                Guid out1Iid = IidIDXGIOutput1;
                                hr = QueryInterface(output, ref out1Iid, out foundOutput1);
                                if (hr < 0 || foundOutput1 == 0)
                                    throw new InvalidOperationException(Language.Text(
                                        $"IDXGIOutput1 недоступен (0x{hr:X8}).",
                                        $"IDXGIOutput1 unavailable (0x{hr:X8})."));
                                foundAdapter = adapter;
                                AddRef(foundAdapter);
                                break;
                            }
                        }
                        finally
                        {
                            Release(output);
                        }
                    }
                    if (foundOutput1 != 0)
                        break;
                }
                finally
                {
                    Release(adapter);
                }
            }

            if (foundAdapter == 0 || foundOutput1 == 0)
                throw new InvalidOperationException(Language.Text(
                    $"DXGI выход для монитора {targetDeviceName} не найден.",
                    $"DXGI output not found for display {targetDeviceName}."));

            try
            {
                uint[] featureLevels = [0xB100, 0xB000, 0xA100, 0xA000];
                fixed (uint* fl = featureLevels)
                {
                    hr = D3D11CreateDevice(
                        foundAdapter,
                        D3D_DRIVER_TYPE_UNKNOWN,
                        0,
                        0,
                        fl,
                        (uint)featureLevels.Length,
                        D3D11_SDK_VERSION,
                        out d3dDevice,
                        out _,
                        out d3dContext);
                }
                if (hr < 0 || d3dDevice == 0 || d3dContext == 0)
                    throw new InvalidOperationException(Language.Text(
                        $"Не удалось создать D3D11 устройство для захвата (0x{hr:X8}).",
                        $"Failed to create D3D11 capture device (0x{hr:X8})."));

                hr = -1;
                if (preferHdrFp16)
                {
                    Guid out5Iid = IidIDXGIOutput5;
                    if (QueryInterface(foundOutput1, ref out5Iid, out nint foundOutput5) == 0 && foundOutput5 != 0)
                    {
                        try
                        {
                            // Request true unclamped FP16 scRGB first on HDR displays (fallback to BGRA8)
                            uint[] hdrFormats = [10, 87];
                            hr = DuplicateOutput1(foundOutput5, d3dDevice, hdrFormats, out duplication);
                        }
                        finally
                        {
                            Release(foundOutput5);
                        }
                    }
                }
                if (hr < 0 || duplication == 0)
                    hr = DuplicateOutput(foundOutput1, d3dDevice, out duplication);
                if (hr < 0 || duplication == 0)
                {
                    string hint = unchecked((uint)hr) == 0x80070005
                        ? Language.Text(
                            "Доступ к захвату рабочего стола отклонён (0x80070005: изолированный рабочий стол / UAC / экран блокировки).",
                            "Desktop duplication access denied (0x80070005: non-input desktop / UAC / lock screen).")
                        : Language.Text(
                            $"Не удалось запустить DXGI Desktop Duplication (0x{hr:X8}). Включи режим «Без рамок» в игре, если активен эксклюзивный полноэкранный режим.",
                            $"Failed to start DXGI Desktop Duplication (0x{hr:X8}). Use Borderless Windowed mode in-game if exclusive fullscreen blocks capture.");
                    throw new InvalidOperationException(hint);
                }

                OutDuplGetDesc(duplication, out DxgiOutDuplDesc duplDesc);
                EnsureStagingTexture(duplDesc.ModeDesc.Width, duplDesc.ModeDesc.Height, duplDesc.ModeDesc.Format);
            }
            finally
            {
                Release(foundOutput1);
                Release(foundAdapter);
            }
        }
        finally
        {
            Release(factory);
        }
    }

    internal CaptureOutcome TryCapture(
        RoiMode roi,
        int shadowPercentile,
        int highlightPercentile,
        bool detectSilhouette,
        out FrameStats stats,
        out RaidProbeResult raidProbe,
        out string? error,
        double sdrWhiteScale = 1.0,
        RoiMargins? roiMargins = null)
    {
        stats = FrameStats.Empty;
        raidProbe = default;
        error = null;
        if (disposed || duplication == 0)
        {
            error = "Disposed";
            return CaptureOutcome.Failed;
        }

        int hr = AcquireNextFrame(duplication, 0, out DxgiOutDuplFrameInfo info, out nint resource);
        if ((uint)hr == DXGI_ERROR_WAIT_TIMEOUT)
            return CaptureOutcome.NoNewFrame;

        if ((uint)hr == DXGI_ERROR_ACCESS_LOST)
        {
            error = Language.Text("Доступ DXGI потерян (смена разрешения / UAC / полноэкранный режим).",
                "DXGI desktop duplication access lost (mode change / UAC / fullscreen transition).");
            return CaptureOutcome.AccessLost;
        }

        if (hr < 0)
        {
            error = $"AcquireNextFrame failed: 0x{hr:X8}";
            return CaptureOutcome.Failed;
        }

        try
        {
            if (info.LastPresentTime == 0 || resource == 0)
                return CaptureOutcome.NoNewFrame;

            Guid texIid = IidID3D11Texture2D;
            hr = QueryInterface(resource, ref texIid, out nint frameTex);
            if (hr < 0 || frameTex == 0)
            {
                error = $"QueryInterface(ID3D11Texture2D) failed: 0x{hr:X8}";
                return CaptureOutcome.Failed;
            }

            try
            {
                Tex2DGetDesc(frameTex, out D3D11Texture2DDesc desc);
                EnsureStagingTexture(desc.Width, desc.Height, desc.Format);
                ContextCopyResource(d3dContext, stagingTexture, frameTex);
            }
            finally
            {
                Release(frameTex);
            }
        }
        finally
        {
            if (resource != 0)
                Release(resource);
            ReleaseFrame(duplication);
        }

        hr = ContextMap(d3dContext, stagingTexture, 0, D3D11_MAP_READ, 0, out D3D11MappedSubresource mapped);
        if (hr < 0 || mapped.pData == 0)
        {
            error = $"Map staging texture failed: 0x{hr:X8}";
            return CaptureOutcome.Failed;
        }

        try
        {
            stats = FrameAnalyzer.AnalyzePointer(
                (byte*)mapped.pData,
                (int)mapped.RowPitch,
                (int)stagingWidth,
                (int)stagingHeight,
                stagingFormat,
                roi,
                shadowPercentile,
                highlightPercentile,
                sdrWhiteScale: sdrWhiteScale,
                roiMargins: roiMargins);
            if (detectSilhouette)
            {
                raidProbe = RaidDetector.DetectRaidState(
                    (byte*)mapped.pData,
                    (int)mapped.RowPitch,
                    (int)stagingWidth,
                    (int)stagingHeight,
                    stagingFormat,
                    sdrWhiteScale);
            }
            return stats.SampleCount > 0 ? CaptureOutcome.Captured : CaptureOutcome.NoNewFrame;
        }
        finally
        {
            ContextUnmap(d3dContext, stagingTexture, 0);
        }
    }

    private void EnsureStagingTexture(uint width, uint height, uint format)
    {
        if (stagingTexture != 0 && stagingWidth == width && stagingHeight == height && stagingFormat == format)
            return;

        if (stagingTexture != 0)
        {
            Release(stagingTexture);
            stagingTexture = 0;
        }

        var desc = new D3D11Texture2DDesc
        {
            Width = width,
            Height = height,
            MipLevels = 1,
            ArraySize = 1,
            Format = format,
            SampleCount = 1,
            SampleQuality = 0,
            Usage = D3D11_USAGE_STAGING,
            BindFlags = 0,
            CPUAccessFlags = D3D11_CPU_ACCESS_READ,
            MiscFlags = 0
        };

        int hr = DeviceCreateTexture2D(d3dDevice, ref desc, 0, out stagingTexture);
        if (hr < 0 || stagingTexture == 0)
            throw new InvalidOperationException($"CreateTexture2D(staging) failed: 0x{hr:X8}");

        stagingWidth = width;
        stagingHeight = height;
        stagingFormat = format;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        if (stagingTexture != 0) { Release(stagingTexture); stagingTexture = 0; }
        if (duplication != 0) { Release(duplication); duplication = 0; }
        if (d3dContext != 0) { Release(d3dContext); d3dContext = 0; }
        if (d3dDevice != 0) { Release(d3dDevice); d3dDevice = 0; }
    }

    // --- VTable Helpers ---
    private static nint Vtbl(nint comObj, int index) => ((nint**)comObj)[0][index];

    private static int QueryInterface(nint obj, ref Guid iid, out nint result)
    {
        fixed (Guid* pIid = &iid)
        fixed (nint* pOut = &result)
            return ((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Vtbl(obj, 0))(obj, pIid, pOut);
    }

    private static uint AddRef(nint obj) =>
        ((delegate* unmanaged[Stdcall]<nint, uint>)Vtbl(obj, 1))(obj);

    private static uint Release(nint obj) =>
        ((delegate* unmanaged[Stdcall]<nint, uint>)Vtbl(obj, 2))(obj);

    private static int EnumAdapters1(nint factory1, uint index, out nint adapter)
    {
        fixed (nint* pOut = &adapter)
            return ((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Vtbl(factory1, 12))(factory1, index, pOut);
    }

    private static int EnumOutputs(nint adapter, uint index, out nint output)
    {
        fixed (nint* pOut = &output)
            return ((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Vtbl(adapter, 7))(adapter, index, pOut);
    }

    private static int OutputGetDesc(nint output, out DxgiOutputDesc desc)
    {
        fixed (DxgiOutputDesc* pDesc = &desc)
            return ((delegate* unmanaged[Stdcall]<nint, DxgiOutputDesc*, int>)Vtbl(output, 7))(output, pDesc);
    }

    private static int DuplicateOutput(nint output1, nint device, out nint dupl)
    {
        fixed (nint* pOut = &dupl)
            return ((delegate* unmanaged[Stdcall]<nint, nint, nint*, int>)Vtbl(output1, 22))(output1, device, pOut);
    }

    private static int DuplicateOutput1(nint output5, nint device, uint[] formats, out nint dupl)
    {
        fixed (uint* pFmt = formats)
        fixed (nint* pOut = &dupl)
            return ((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint*, nint*, int>)Vtbl(output5, 26))(
                output5, device, 0, (uint)formats.Length, pFmt, pOut);
    }

    private static void OutDuplGetDesc(nint dupl, out DxgiOutDuplDesc desc)
    {
        fixed (DxgiOutDuplDesc* pDesc = &desc)
            ((delegate* unmanaged[Stdcall]<nint, DxgiOutDuplDesc*, void>)Vtbl(dupl, 7))(dupl, pDesc);
    }

    private static int AcquireNextFrame(nint dupl, uint timeoutMs, out DxgiOutDuplFrameInfo info, out nint resource)
    {
        fixed (DxgiOutDuplFrameInfo* pInfo = &info)
        fixed (nint* pRes = &resource)
            return ((delegate* unmanaged[Stdcall]<nint, uint, DxgiOutDuplFrameInfo*, nint*, int>)Vtbl(dupl, 8))(dupl, timeoutMs, pInfo, pRes);
    }

    private static int ReleaseFrame(nint dupl) =>
        ((delegate* unmanaged[Stdcall]<nint, int>)Vtbl(dupl, 14))(dupl);

    private static int DeviceCreateTexture2D(nint device, ref D3D11Texture2DDesc desc, nint initData, out nint tex)
    {
        fixed (D3D11Texture2DDesc* pDesc = &desc)
        fixed (nint* pTex = &tex)
            return ((delegate* unmanaged[Stdcall]<nint, D3D11Texture2DDesc*, nint, nint*, int>)Vtbl(device, 5))(device, pDesc, initData, pTex);
    }

    private static void Tex2DGetDesc(nint tex, out D3D11Texture2DDesc desc)
    {
        fixed (D3D11Texture2DDesc* pDesc = &desc)
            ((delegate* unmanaged[Stdcall]<nint, D3D11Texture2DDesc*, void>)Vtbl(tex, 10))(tex, pDesc);
    }

    private static int ContextMap(nint ctx, nint res, uint subresource, uint mapType, uint mapFlags, out D3D11MappedSubresource mapped)
    {
        fixed (D3D11MappedSubresource* pMapped = &mapped)
            return ((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, D3D11MappedSubresource*, int>)Vtbl(ctx, 14))(ctx, res, subresource, mapType, mapFlags, pMapped);
    }

    private static void ContextUnmap(nint ctx, nint res, uint subresource) =>
        ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)Vtbl(ctx, 15))(ctx, res, subresource);

    private static void ContextCopyResource(nint ctx, nint dst, nint src) =>
        ((delegate* unmanaged[Stdcall]<nint, nint, nint, void>)Vtbl(ctx, 47))(ctx, dst, src);

    // --- Native Structs & Imports ---
    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct DxgiOutputDesc
    {
        public fixed char DeviceName[32];
        public int Left, Top, Right, Bottom;
        public int AttachedToDesktop;
        public uint Rotation;
        public nint Monitor;

        public string GetDeviceName()
        {
            fixed (char* ptr = DeviceName)
            {
                int len = 0;
                while (len < 32 && ptr[len] != '\0')
                    len++;
                return new string(ptr, 0, len);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DxgiModeDesc
    {
        public uint Width, Height, RefreshNumerator, RefreshDenominator, Format, ScanlineOrdering, Scaling;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DxgiOutDuplDesc
    {
        public DxgiModeDesc ModeDesc;
        public uint Rotation;
        public int DesktopImageInSystemMemory;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DxgiOutDuplFrameInfo
    {
        public long LastPresentTime;
        public long LastMouseUpdateTime;
        public uint AccumulatedFrames;
        public int RectsCoalesced;
        public int ProtectedContentMaskedOut;
        public int PointerX, PointerY;
        public int PointerVisible;
        public uint TotalMetadataBufferSize;
        public uint PointerShapeBufferSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11Texture2DDesc
    {
        public uint Width, Height, MipLevels, ArraySize, Format, SampleCount, SampleQuality, Usage, BindFlags, CPUAccessFlags, MiscFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11MappedSubresource
    {
        public nint pData;
        public uint RowPitch, DepthPitch;
    }

    [DllImport("dxgi.dll")]
    private static extern int CreateDXGIFactory1(ref Guid riid, out nint ppFactory);

    [DllImport("d3d11.dll")]
    private static extern int D3D11CreateDevice(
        nint pAdapter,
        uint DriverType,
        nint Software,
        uint Flags,
        uint* pFeatureLevels,
        uint FeatureLevels,
        uint SDKVersion,
        out nint ppDevice,
        out uint pFeatureLevel,
        out nint ppImmediateContext);
}
