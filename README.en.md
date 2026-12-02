<div align="center">

# Tarkov Vision

<a href="docs/screenshots/live.png"><img src="docs/screenshots/live.png" alt="Tarkov Vision — Live Adaptation" width="880"></a>

<p>
  <a href="README.md"><img src="docs/assets/btn-ru.svg" alt="RU" height="38" align="absmiddle"></a>&nbsp;&nbsp;<a href="README.en.md"><img src="docs/assets/btn-eng-active.svg" alt="ENG" height="38" align="absmiddle"></a>&nbsp;&nbsp;&nbsp;<a href="https://github.com/ColdVision/Tarkov-Vision/releases/latest"><img src="docs/assets/btn-download-en.svg" alt="Download" height="38" align="absmiddle"></a>
</p>

</div>

---

When playing **Escape From Tarkov**, many players manually tweak their Windows color settings, which is inconvenient and rarely produces the right image across all lighting conditions. **Tarkov Vision** automates this process, smoothly adjusting gamma and contrast on the fly based on what is currently on your screen. It never interacts with the game process or anti-cheat: the current brightness is read directly from your screen output, and the image is adjusted solely through standard Windows color profiles. Both **SDR** and **HDR** are supported on **NVIDIA**, **AMD**, and **Intel** GPUs. Every underlying mechanism is already built into Windows — Tarkov Vision simply brings them together and enforces the tone limits you choose.

---

## ❓ FAQ

<details>
<summary><b>Is it safe? Any risk of a BattlEye ban or viruses?</b></summary>

Yes, it is completely safe. **Tarkov Vision** never opens `EscapeFromTarkov.exe`, never reads or writes game memory, never injects DLLs, and never touches game files. It relies exclusively on standard Windows display calibration APIs (`DXGI`, `GDI`, `WCS/MHC2`) — the exact same OS mechanisms used by OBS Studio, f.lux, and Windows HDR Calibration. The project has `0` third-party packages, makes zero external internet requests, and is 100% open source so you can audit or build it yourself. See [🛡️ Security, Anti-Cheat & Virus-Free Guarantee](#️-security-anti-cheat--virus-free-guarantee) for full details.

</details>

<details>
<summary><b>Does it reduce FPS in game?</b></summary>

No. Screen analysis runs at 2–8 Hz on a below-normal priority background thread, and both SDR gamma and pre-installed HDR `MHC2` profile switches run through Windows display APIs without touching the game's render pipeline.

</details>

<details>
<summary><b>Does HDR profile switching wear out my SSD?</b></summary>

No. Switching profiles writes **0 bytes** to disk — it selects from 48 pre-created files (~620 KB total) that Windows keeps cached in RAM. Reading from an SSD does not consume write endurance.

</details>

<details>
<summary><b>Do I need to run it as Administrator?</b></summary>

No. **SDR** never requires Administrator rights. **HDR / ACM** only asks for UAC once when clicking **Setup HDR (1-time)** to create the 48 profiles in Windows' system color folder; all subsequent runs, autostart, and slider adjustments work as a standard user.

</details>

<details>
<summary><b>How do I completely restore default display colors?</b></summary>

Click **Reset** in the top bar, pause adaptation (`Ctrl+Alt+T`), or exit from the tray menu — your original display gamma or ICC profile is restored automatically. To remove the installed HDR profile bank, run `TarkovVision.exe --hdr-cleanup` or uninstall via Windows.

</details>

---

## ✨ Key Features

| Feature | What It Does |
| :--- | :--- |
| 🌗 **Adaptive Tone Curve** | Lifts shadows (`Shadow Lift`) and midtones (`Gamma`) while preserving a crisp black floor (`Black Anchor`) and protecting bright highlights (`Highlight Roll-off`). |
| 🌙 **Night Range Stretch** | Automatically stretches the lowest luminance band on dark night maps so silhouettes and terrain remain readable. |
| 🖥️ **SDR & Windows 11 HDR / ACM** | Works on **NVIDIA, AMD, and Intel**. Uses hardware gamma LUT in SDR and a 48-step Windows `MHC2` color profile bank in HDR. |
| 🔓 **No Admin Rights Required** | SDR needs zero elevation. HDR requires one-time UAC setup to create the profile bank; after that, normal launches, autostart, and slider edits run without Admin rights. |
| 🎥 **Independent OBS 3D LUT** | Connects to **OBS WebSocket 5** and updates OBS's built-in `clut_filter` with a separate viewer-tuned curve and saturation. |
| ⚡ **Zero FPS Loss & Zero SSD Wear** | Low-priority background sampling (2–8 Hz), `0%` switch overhead on static scenes, and HDR profiles stay cached in Windows RAM. |
| 🎯 **Smart Activation Triggers** | Run *Always*, *Tarkov Window only*, or *In Raid only* — instantly restores 1:1 display colors when leaving a raid or alt-tabbing. |
| ⌨️ **Global Hotkey & System Tray** | Instant toggle (`Ctrl+Alt+T`), clean dark tray menu, Windows startup integration, and automatic system language (`RU` / `EN`). |
| 🔄 **Guaranteed 1:1 Restore** | Automatically restores your original display gamma or ICC profile on pause, exit, display change, or Windows logoff. |

---

## 🛡️ Security, Anti-Cheat & Virus-Free Guarantee

**Tarkov Vision** is designed from the ground up for complete transparency and **zero ban risk** with BattlEye or any other anti-cheat.

### What It Does vs. What It NEVER Does

| Check | Tarkov Vision |
| :--- | :--- |
| Reading or writing game memory (`ReadProcessMemory` / `WriteProcessMemory`) | ❌ **Never** — the game process is never opened |
| DLL injection, DirectX / Vulkan / DWM hooks, or in-game overlays | ❌ **Never** — zero hooks or injections |
| Modifying game files, shaders, configs, or PostFX | ❌ **Never** — game files are untouched |
| External network traffic, telemetry, analytics, or background updaters | ❌ **Never** — 100% offline (only local `127.0.0.1` to your OBS if enabled) |
| Closed-source libraries or third-party NuGet packages | ❌ **Never** — zero external dependencies, pure C# / .NET 10 |
| Standard documented Windows display APIs (`DXGI`, `GDI`, `WCS/MHC2`) | ✅ **Yes** — the exact same OS APIs used by Windows HDR Calibration, DisplayCAL, f.lux, and OBS |
| 100% open-source code | ✅ **Yes** — inspect every line and build the `.exe` yourself |

> [!IMPORTANT]
> **Why it is BattlEye-safe:**
> To Windows and any anti-cheat, Tarkov Vision behaves identically to **OBS Studio** (reading the desktop compositor frame via standard DXGI Desktop Duplication) combined with **Windows Color Management / f.lux** (updating the monitor's system gamma ramp or ICC profile). It never touches `EscapeFromTarkov.exe` at any layer.

<details>
<summary><b>🔍 Why Windows SmartScreen may warn on first run & how to verify</b></summary>

Independent open-source apps do not carry a paid commercial EV Code Signing certificate, so Windows SmartScreen warns by default on any new unsigned GitHub executable.

You can verify the binary in two ways:
1. **Scan the installer on [VirusTotal](https://www.virustotal.com/)** before running it.
2. **Build from source yourself** in 10 seconds — the repository contains zero prebuilt binaries or external packages:
   ```powershell
   git clone https://github.com/ColdVision/Tarkov-Vision.git
   cd Tarkov-Vision
   dotnet build -c Release
   ```

</details>

---

## ⚙️ How It Works Under the Hood

Every subsystem uses documented Windows APIs and can be audited directly in the source files linked below.

### 1. Screen Capture & Luminance Analysis — DXGI Desktop Duplication
*Source:* [`Core/DxgiCapture.cs`](Core/DxgiCapture.cs), [`Core/FrameAnalyzer.cs`](Core/FrameAnalyzer.cs)

- Captures the Windows desktop compositor via **DXGI Desktop Duplication** (`IDXGIOutput1::DuplicateOutput` for SDR, and `IDXGIOutput5::DuplicateOutput1` with `DXGI_FORMAT_R16G16B16A16_FLOAT` scRGB for HDR).
- Queries Windows' exact SDR white level via `DisplayConfigGetDeviceInfo` (`DISPLAYCONFIG_DEVICE_INFO_GET_SDR_WHITE_LEVEL`) so HDR brightness analysis stays accurate at any Windows SDR brightness slider setting.
- Computes a masked ROI luminance histogram (ignoring HUD corners, FPS counters, and chat) to extract `P01`, `P20`, `P50`, `P95`, and `P99` percentiles.

### 2. Tone Curve Math & Asymmetric EMA Smoothing
*Source:* [`Core/ToneCurve.cs`](Core/ToneCurve.cs), [`Core/AdaptiveController.cs`](Core/AdaptiveController.cs)

`ToneCurve.Evaluate(x)` is strictly monotonic across 5 stages:
1. **Soft Black Anchor** — keeps the lifted dark floor crisp and haze-free.
2. **Adaptive Night Range Stretch (`NightGain`)** — engages only when the entire frame is dark and narrow (`P95 < 22%`, `span < 14%`).
3. **Localized Shadow Lift** — lifts deep shadows while decaying smoothly into midtones (`exp(-3.2x)`).
4. **Midtone Gamma + S-Curve Contrast** — restores visibility without washing out depth.
5. **Highlight Roll-off** — gently compresses the top 35% to protect against flashlights and muzzle flashes.

Transitions are smoothed with an **asymmetric EMA + deadband hysteresis**: bright spikes pull down fast (`Attack ~200 ms`), while entering dark interiors lifts smoothly (`Release ~1.1 s`).

### 3. SDR Display Output — Hardware Gamma Ramp & NVAPI
*Source:* [`Core/DisplayColor.cs`](Core/DisplayColor.cs)

- Writes a 256-entry 16-bit hardware LUT via `SetDeviceGammaRamp` (`gdi32.dll`) on **NVIDIA, AMD, and Intel** GPUs.
- Optionally adjusts Digital Vibrance on NVIDIA GPUs via official `nvapi64.dll`.
- Captures and restores your original baseline ramp and vibrance on pause or exit.

### 4. HDR / ACM Display Output — Windows 11 ICC v4.3 `MHC2` Without Admin Rights
*Source:* [`Core/HdrMhc2.cs`](Core/HdrMhc2.cs)

Because Windows 11 ignores `SetDeviceGammaRamp` in HDR and Auto Color Management (ACM):
- Generates standards-compliant **ICC v4.3** profiles in pure C# with Microsoft's **`MHC2`** tag (`1024`-entry **PQ ST.2084** 1D LUT + `3×4` XYZ saturation matrix, enabling Vibrance on both AMD and NVIDIA in HDR).
- One-time setup installs a **48-step profile bank** (`TarkovVision_Bank_*.icm`, ~620 KB total: steps `0..35` for normal adaptation, `36..47` for `Night Stretch`) and grants the current user modify permission on those files.
- At runtime, Tarkov Vision runs **without Administrator rights** and performs **zero disk writes**, switching profiles via `ColorProfileSetDisplayDefaultAssociation` (`mscms.dll`, ~4–6 ms, 0 FPS impact).

### 5. OBS Studio Sync — WebSocket 5 + 3D HALD LUT
*Source:* [`Core/ObsConnection.cs`](Core/ObsConnection.cs), [`UI/ObsPanel.cs`](UI/ObsPanel.cs)

- Connects locally to `ws://127.0.0.1:<port>/` using **OBS WebSocket 5** with SHA-256 authentication (password stored encrypted with Windows **DPAPI** `CurrentUser`).
- Writes a `512×512` (`64×64×64`) PNG 3D HALD LUT applied through OBS's native **`clut_filter`** (`TarkovVision · LUT`) using A/B slot rotation.

### 6. Activation Modes ("Tarkov Window" & "In Raid")
*Source:* [`Core/RaidDetector.cs`](Core/RaidDetector.cs)

- Window detection uses standard `GetForegroundWindow` + window title/class only.
- **In Raid** mode detects the top-left PMC health silhouette purely from pixels in the already-captured DXGI frame.

---

## ⚡ Installation

### Option 1 — Windows Installer (Recommended)
1. Download **`TarkovVision-Setup-1.0.2.exe`** from [Releases](https://github.com/ColdVision/Tarkov-Vision/releases/latest).
2. Run the installer — language is selected automatically from your Windows UI language (**English** / **Русский**).
3. Optionally check **Create a desktop shortcut** and **Start Tarkov Vision automatically with Windows**.
4. Launch **Tarkov Vision**. If your monitor is in HDR mode, click **Setup HDR (1-time)** once on the top banner.

> [!TIP]
> The installer bundles a self-contained .NET 10 runtime — no extra downloads required. Uninstalling via Windows automatically cleans up HDR profiles (`--hdr-cleanup`) and the startup entry.

### Option 2 — Build From Source
Requires [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) (Windows x64):

```powershell
git clone https://github.com/ColdVision/Tarkov-Vision.git
cd Tarkov-Vision
dotnet build TarkovVision.csproj -c Release
```

Run built-in self-tests:
```powershell
.\bin\Release\net10.0-windows\TarkovVision.exe --self-test selftest.txt
```

---

## 🎥 OBS Synchronization

1. In **OBS Studio**, open **Tools → WebSocket Server Settings**, enable the server (default port `4455`), and copy your password.
2. In **Tarkov Vision**, open the **OBS** tab, enter port & password, click **Find Sources**, and choose your **Game Capture** source.
3. Click **Copy from Live** (or tune a separate viewer curve) and toggle **OBS Sync: ON**.

> [!TIP]
> **Playing in HDR?** Use **Game Capture** in OBS with **Force SDR** enabled and Color Space set to **Rec. 709** for the cleanest image with `TarkovVision · LUT`.

---

<div align="center">

<sub><a href="https://github.com/ColdVision/Tarkov-Vision">github.com/ColdVision/Tarkov-Vision</a></sub>

</div>
