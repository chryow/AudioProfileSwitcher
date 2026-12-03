# AudioProfileSwitcher
- **One-Line Summary:** Portable Windows system-tray utility that switches paired playback, communications, and microphone devices—along with target volumes, global Push-to-Mute/Push-to-Talk, and anti-AGC Mic Volume Lock—in one click, global hotkey, or offline voice command.
- **Category & Platform:** Windows Desktop App (WinForms / `.NET 8` `WinExe`, Windows 10/11 `x64`, Per-Monitor V2 DPI-aware; cross-compilable and unit-testable on Linux via `EnableWindowsTargeting`).
- **Current Status:** `v1.8.0` published on `main` (GitHub Release `v1.8.0` live with dual single-file EXEs + `SHA256SUMS.txt`); `58 / 58` xUnit test cases passing; MIT licensed.

## 1. Tech Stack & Runtime
| Layer | Technology / Package | Exact Version | Purpose |
| :--- | :--- | :--- | :--- |
| Runtime / Target (App) | `.NET` (`net8.0-windows`, `UseWindowsForms`) | `8.0.x` (CI) / `net8.0-windows` | Windows desktop runtime and WinForms UI host (`WinExe`) |
| Runtime / Target (Tests) | `.NET` (`net8.0`) | `net8.0` | Cross-platform unit test execution without Windows GUI host |
| Language | C# (`Nullable=enable`, `ImplicitUsings=enable`) | C# 12 (.NET 8 SDK) | Primary implementation language across app and tests |
| Audio / CoreAudio | `NAudio.Wasapi` | `2.2.1` | CoreAudio endpoint enumeration, `IMMNotificationClient`, `AudioEndpointVolume`, and `WasapiCapture` |
| Native Windows Interop | COM `PolicyConfigClient` (`IPolicyConfig` / `IPolicyConfigVista`), `user32.dll`, `dwmapi.dll` | Windows 10 / 11 OS | Default Multimedia/Communications endpoint switching, `RegisterHotKey`, `GetAsyncKeyState`, DWM window styling |
| Offline Voice Recognition | `System.Speech` | `8.0.0` | Local grammar-based speech recognition (`SpeechRecognitionEngine`) |
| Persistence / Crypto / HTTP | `System.Text.Json`, `System.Security.Cryptography`, `System.Net.Http` | .NET 8 BCL | Atomic JSON config/import/export, SHA-256 verification, GitHub Releases API & asset downloads |
| Unit Testing | `Microsoft.NET.Test.Sdk` | `17.11.1` | Test host and discovery |
| Unit Testing | `xunit` | `2.9.2` | Test framework (`[Fact]` / `[Theory]`) |
| Unit Testing | `xunit.runner.visualstudio` | `2.8.2` | VSTest adapter for `dotnet test` |
| CI / CD | GitHub Actions (`checkout`, `setup-dotnet`, `upload-artifact`, `download-artifact`) | `v4` (commit-SHA pinned) | Automated `-warnaserror` build, test, dual single-file publish, checksum generation, and release attachment |

## 2. Architecture & Codebase Map
- **Architectural Pattern:** Core/UI split inside a single `WinExe` project. Pure, platform-independent domain logic (`Models.cs`, `ProfileLogic.cs`, `ChimeSynth.cs`) has zero WinForms dependencies (using a `#if !WINDOWS` `Keys` enum subset) and is linked directly into the `net8.0` test project. All CoreAudio COM access is isolated inside `AudioService` behind a serialization lock on MTA `ThreadPool` threads; `IMMNotificationClient` and `AudioEndpointVolume.OnVolumeNotification` callbacks are strictly lock-free and marshal notifications back to `ThreadPool` + UI coalescing (`SingleFlightCoalescer` and a 120 ms timer) to prevent Windows `AudioSes` AB-BA deadlocks.

```text
AudioProfileSwitcher/
├── AudioProfileSwitcher.sln          # Solution containing app and unit test project
├── AudioProfileSwitcher.csproj       # net8.0-windows WinExe config (defines SELF_CONTAINED_BUILD when self-contained)
├── Program.cs                        # Entry point, single-instance Mutex/EventWaitHandle, CLI routing, crash hooks, Native P/Invokes
├── Models.cs                         # AppInfo, AppConfig, AudioCard, HotKeyBinding, AudioSnapshot, ConfigStore, rolling AppLog
├── ProfileLogic.cs                   # Pure logic: GUID parsing, migration, relinking, fallback/cycling, import/export, update/SHA-256 verification, voice grammar & 16 kHz resampler, SingleFlightCoalescer, Mic Lock math, PushMicStateMachine
├── Services.cs                       # AudioService (CoreAudio + anti-AGC lock), PolicyConfigClient (COM), UpdateService, HotKeyService (RegisterHotKey), ChimePlayer
├── VoiceControlService.cs            # Offline System.Speech + WasapiCapture pipeline with 96 KB BlockingAudioStream ring buffer
├── ChimeSynth.cs                     # Continuous-phase 44.1 kHz 16-bit mono two-tone PCM WAV synthesizer
├── MainForm.cs                       # Frameless main window, diffed card list with drag-reorder, Settings UI, tray menu, Mouse 3/4/5 capture filter, power/session recovery
├── Ui.cs                             # Centralized Editorial E-Ink Theme, Gfx vector primitives, custom controls, OSD & MIC MUTED overlays, TrayIcons
├── Dialogs.cs                        # Modal dialogs: DarkDialog, CardEditorDialog, DeviceFilterDialog, UpdateDialog
├── app.ico                           # Embedded multi-resolution application icon
├── tests/AudioProfileSwitcher.Tests/
│   ├── AudioProfileSwitcher.Tests.csproj  # net8.0 xUnit test project linking Models.cs, ProfileLogic.cs, ChimeSynth.cs
│   └── AudioProfileSwitcherTests.cs       # 58 unit test cases across 31 test methods
└── .github/
    ├── workflows/ci.yml              # Windows build/test/publish + SHA256SUMS.txt + Ubuntu GitHub Release uploader
    └── ISSUE_TEMPLATE/               # Structured YAML bug report and feature request forms
```

- **External Dependencies & APIs:**
  - **Runtime Cost:** `$0` — runs 100% locally on Windows with no backend server, accounts, or cloud APIs.
  - **Optional Network Calls:** Only the built-in self-updater talks to GitHub (`https://api.github.com/repos/chryow/AudioProfileSwitcher/releases/latest` and GitHub's own release/CDN download hosts).
  - **Optional OS Dependency:** Offline Voice Control requires at least one installed Windows Speech recognition pack (`Settings → Time & Language → Speech`). Lightweight builds require the Windows `.NET 8 Desktop Runtime (x64)`; standalone builds bundle it.

## 3. Core Features Implemented
- **Profile Cards & CoreAudio Switching:**
  - Pair Output (`Role.Multimedia`), optional separate Communications output (`Role.Communications`), Microphone (`DataFlow.Capture`), and optional Output/Input volume presets (`0–100%`) into cards.
  - Drag-to-reorder, duplicate, edit (with device-derived card name suggestions), two-click delete confirmation, and portable JSON Export/Import (`ProfileExportBundle`).
  - Direct Output/Input quick-switch submenus in the system tray plus configurable allowlist filters for cycling (`DeviceFilterDialog`).
  - Automatic GUID re-linking by device friendly name (`RelinkByName`), debounced auto-activate on device connect (2 s debounce + flapping guard ignoring ≥3 connects in 30 s), and disconnect fallback (`None`, `PreviousCard`, `SpecificCard`).
- **Global Hotkeys & Push-to-Mute / Push-to-Talk:**
  - Rebindable, conflict-checked global hotkeys (`MOD_NOREPEAT` via `RegisterHotKey`): Cycle Cards (`Ctrl + Shift + A`), Direct Card Jump 1–9 (`<Card Mods> + 1..9`), Cycle Output (`Ctrl + Shift + O`), Cycle Input (`Ctrl + Shift + I`), Mic Mute (`Ctrl + Shift + M`), Show / Hide Window (`Ctrl + Shift + Space`).
  - **Mic Modes (`MicMuteMode`):** `Toggle` (press), `PushToMute` (hold to mute; restores pre-hold mute state on release), and `PushToTalk` (resting muted; live while held; keeps newly selected mics muted while resting).
  - Push modes accept modifier-free single keys (e.g., `V`, `CapsLock`, `F13`) and **Mouse 3 / 4 / 5** (`MButton`, `XButton1`, `XButton2`) captured via `CaptureMouseMessageFilter` during rebind, polled at 25 ms via `GetAsyncKeyState` (no low-level keyboard hooks; extra held game modifiers do not block activation), with configurable `0–500 ms` release-delay tail (default `150 ms`) and automatic unmute restoration on mode exit or app close.
- **Mic Volume Lock (Anti-AGC):**
  - Blocks external apps (Discord, Zoom, Teams, Steam, games) from changing Windows capture gain using lock-free `OnVolumeNotification` detection + 45 ms coalesced MTA enforcement with a 1% deadband.
  - Global target (`0–100%`, default `85%`) automatically yields to the active profile card's `InputVolume` preset (applied atomically during card switches).
  - Live `LOCK XX%` and `PTM`/`PTT` stamps in `LiveNowPanel`, status bar notifications on blocked changes, and tray menu toggles.
- **Offline Voice Control:**
  - Local `System.Speech` grammar engine fed by `WasapiCapture` resampled to 16 kHz / 16-bit mono PCM through a 96 KB (~3 s) ring buffer.
  - Supports pinning a desk/USB microphone (keeping Bluetooth headsets in A2DP stereo), customizable wake phrase (default `"Audio"`), confidence threshold (`50–95%`, default `78%`), and 1200 ms cooldown.
  - Supported commands (`<wake> ...`): `switch to <card>`, `<card>`, `card 1–9`, `next/cycle card(s)`, `next/cycle output`, `next/cycle input`, `mute/unmute [mic|microphone]`, `toggle mute`, `show/open window`, `hide/close window`.
- **Overlays, Chimes & System Integration:**
  - Always-on-top, non-activating, Per-Monitor V2 DPI-aware overlays: fading switch OSD (`OsdBannerForm`) and persistent `MIC MUTED` slip (`MuteBannerForm`: click-through or interactive drag + click-to-unmute; `TopCenter`, `TopRight`, `BottomRight`, `ActiveScreenTop`, `Custom`).
  - Preloaded in-memory continuous-phase WAV chimes (`Switch` E5→A5, `Muted` A5→D5, `Unmuted` E5→B5).
  - Single-instance wake (`Local\AudioProfileSwitcher.Instance` / `Local\AudioProfileSwitcher.Show`), Start with Windows (`HKCU\SOFTWARE\Microsoft\Windows\CurrentVersion\Run`), persisted screen-clamped window bounds, and automatic recovery on `PowerModeChanged` (`Resume`) and `SessionSwitch`.
  - **CLI Flags:** `--minimized` (launch hidden in tray), `--apply-update` (internal staged self-updater mode), `--updated-to <version>` (post-update OSD confirmation + 5 s mutex handoff).
- **One-Click SHA-256 Self-Updater:**
  - Checks GitHub Releases on startup (toggleable) or manually, matches build flavor (`AudioProfileSwitcher.exe` vs. `AudioProfileSwitcher-standalone.exe`), streams download with progress, verifies PE header + SHA-256 checksum, swaps the executable cleanly after parent exit (25×250 ms retry), relaunches, and removes staging files.

## 4. UI / Design & Security Notes
- **Visual System ("Editorial E-Ink"):**
  - Centralized in `Theme` (`Ui.cs`) with deterministic GDI+ disposal on `Application.ApplicationExit`.
  - Color tokens: Unbleached Paper `#F7F5F0`, Crisp Sheet `#FFFFFF`, Pressed Paper `#EFECE4`, Rich Ink `#1A1A18`, Graphite `#6B6963`, Hairline Rule `#D8D4CA`, Stamp Vermilion `#C83E2B`, Fountain Pen Green `#234E3D`.
  - System typography: `Georgia` (title & card headings), `Segoe UI` (labels & device names), `Cascadia Mono` with `Consolas` fallback (hotkeys, status tags, badges, colophon).
  - Flat geometry (`0–2px` corners, 4px max cap, zero gradients/glows/pills), `1px` solid `#1A1A18` outer window border (`DWMWCP_DONOTROUND` + DWM tint on Windows 11), `DoubleBuffered = true`, `ClearTypeGridFit`, custom `DarkMenuRenderer`, and `CRAFTED BY CHRYOW` + 5×5 px vermilion square colophon.
- **Security, Privacy & Reliability Guardrails:**
  - **DLL Search-Order Hardening:** `[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]` pins Win32 P/Invoke loads to `System32`.
  - **Self-Updater Defense-in-Depth:** Strict HTTPS-only allowlist (`github.com/chryow/AudioProfileSwitcher/releases/download/`, `objects.githubusercontent.com`, `release-assets.githubusercontent.com`, `github-releases.githubusercontent.com`) validated on every manual redirect hop (`AllowAutoRedirect = false`, max 5 hops, default port, no `UserInfo`); response/binary size bounds (`64 KiB`–`150 MiB` binary, `256 KiB` API JSON, `16 KiB` checksums); PE `"MZ"` header check; cross-validation of GitHub API `digest` vs. `SHA256SUMS.txt` (fails closed on mismatch); constant-time SHA-256 comparison (`CryptographicOperations.FixedTimeEquals`); `--apply-update` strictly restricted to `%AppData%\AudioProfileSwitcher\updates\` (`IsPathStrictlyInsideDirectory`), one-shot manifest deletion, self-hash re-verification, and symlink/reparse-point target rejection; `SanitizeReleaseUrl` guards browser `ShellExecute`.
  - **Input & Persistence Safety:** Profile JSON import enforces a 1 MiB cap, max 100 cards, max 200 cycle entries, control-character-stripped names (≤128 chars), and `0–100` volume clamping. Config persists atomically (`config.json.tmp` → `File.Move`) in `%AppData%\AudioProfileSwitcher\` and creates a timestamped `.corrupt-*` backup instead of discarding unreadable files.
  - **Deadlock & Shutdown Safety:** Zero locks/COM calls in CoreAudio callbacks; bounded shutdown waits (`TrySetMuteBestEffortOnShutdown` 200/300 ms, `AudioService.Dispose` 300/400 ms, `VoiceControlService.Dispose` 300/400 ms). Global exception hooks (`Application.ThreadException`, `AppDomain.UnhandledException`, `TaskScheduler.UnobservedTaskException`) write to rolling 512 KB `%AppData%\AudioProfileSwitcher\app.log` (`app.log.1` rotation).
  - **Privacy:** Zero telemetry, zero cloud voice uploads, and zero low-level keyboard/mouse hooks.

## 5. Build, Testing & Deployment
- **Build:**
  ```bash
  # Build full solution (warnings treated as errors)
  dotnet build AudioProfileSwitcher.sln -c Release -warnaserror

  # Publish lightweight single-file EXE (framework-dependent, ~1.5 MB)
  dotnet publish AudioProfileSwitcher.csproj -c Release -r win-x64 --no-self-contained -p:PublishSingleFile=true -o publish

  # Publish standalone single-file EXE (self-contained with .NET 8 Desktop Runtime, ~69 MB)
  dotnet publish AudioProfileSwitcher.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o publish-standalone
  ```
- **Testing:**
  - Suite: `tests/AudioProfileSwitcher.Tests/AudioProfileSwitcher.Tests.csproj` (`net8.0`, xUnit `2.9.2`).
  - Command: `dotnet test AudioProfileSwitcher.sln -c Release`
  - Verified Result: **58 passed, 0 failed, 0 skipped** (31 `[Fact]`/`[Theory]` test methods covering GUID parsing, config migration/clamping, relinking, fallback/cycle logic, hotkey conflict rules, DPI layout clamping, import/export limits, release parsing/SHA-256 verification/HTTPS allowlist/path containment, voice grammar & 16 kHz resampler, `ChimeSynth` WAV output, `SingleFlightCoalescer`, Mic Volume Lock math, and `PushMicStateMachine`).
- **Deployment (CI/CD):**
  - Defined in `.github/workflows/ci.yml`, triggered on `push`/`pull_request` to `main`, `release` (`published`), and `workflow_dispatch`.
  - `build-and-test` (`windows-latest`, `contents: read`): runs `-warnaserror` build, xUnit suite, dual single-file `win-x64` publishes, `sha256sum` → `SHA256SUMS.txt`, and uploads artifact `AudioProfileSwitcher-win-x64`.
  - `attach-release` (`ubuntu-latest`, `contents: write`): validates semver tag format and attaches `AudioProfileSwitcher.exe`, `AudioProfileSwitcher-standalone.exe`, and `SHA256SUMS.txt` to the GitHub Release via `gh release upload --clobber` (consumed directly by both manual downloaders and the in-app self-updater).
