# PlanMeter

[![build](https://github.com/YangZhou91/CodingPlanTracker/actions/workflows/build.yml/badge.svg)](https://github.com/YangZhou91/CodingPlanTracker/actions/workflows/build.yml)

A compact, always-on-top Windows widget for **LLM coding-plan quota**. See how much of each plan is left this period — without opening five provider dashboards.

![PlanMeter widget](docs/widget.svg)

Each row is one plan. The bar is **remaining quota**. The chip is the window that is binding right now (`5H` / `WEEK` / `MONTH`). The number beside it is when that window resets.

## Providers

| Provider | How it authenticates |
|---|---|
| **Z.ai** | API key (Settings) |
| **Grok** | Device-code login (Settings) |
| **OpenCode GO** | API key (Settings) |
| **MiniMax** | API key (Settings) |
| **Codex** | Reuses `%USERPROFILE%\.codex\auth.json` (read-only) |

## Features

- Always on top, does not steal focus while you type
- Remaining-quota bar, window chip, and compact reset time
- Hover a row for used % and full reset timestamps
- Polls about every 10 minutes (manual refresh is available)
- Optional start-with-Windows from Settings
- Keys stored with Windows DPAPI; logs redact tokens
- No telemetry. Outbound traffic is allow-listed to the provider hosts only

## Requirements

- Windows 10 / 11
- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) to build

## Run

```bash
dotnet run --project src/PlanMeter.App
```

Right-click the widget → **Settings…** to add keys, log in to Grok, or enable providers.

## Build

```bash
dotnet publish src/PlanMeter.App/PlanMeter.App.csproj -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true
```

Or `pwsh scripts/publish-sign.ps1` for a signed single-file EXE.

Pushing a git tag matching `v*` publishes a GitHub Release with `PlanMeter.exe` attached.

## Privacy

PlanMeter never phones home. Manual keys live under `%LOCALAPPDATA%\PlanMeter\credentials\` as DPAPI blobs. Codex credentials are read from the local Codex CLI file and are never written back.

## Linux desktop (development)

The Linux host is a separate Avalonia desktop app sharing `PlanMeter.Core`. The existing Windows WPF host and DPAPI credential files are unchanged. On Debian/Ubuntu install `libsecret-tools` and run inside a desktop session with an unlocked Secret Service keyring (for example GNOME Keyring or a compatible service). For .NET 8 development:

```bash
dotnet build src/PlanMeter.Linux
dotnet test tests/PlanMeter.Core.Tests --filter 'Category!=Dogfood&Category!=LinuxNative'
dotnet run --project src/PlanMeter.Linux -- --headless-smoke --preview-dir artifacts/previews
dotnet run --project src/PlanMeter.Linux -- --mock  # native desktop fixture; no real auth/network
dotnet run --project src/PlanMeter.Linux           # actual providers and local OS keyring
```

The native Linux window provides enabled-provider controls, quota and reset time, manual refresh, credential validation, Grok device authorization, polling interval, theme and proxy settings. Mock mode is explicitly labeled; it never reads real accounts or writes configuration. Linux manual keys and PlanMeter-owned tokens use Secret Service under the current desktop session; no insecure file fallback. If an OS keyring is unavailable, credential operations fail rather than saving plaintext. The Codex credential source stays read-only. Linux starts without assuming a local Clash proxy; configure it explicitly if needed.

Use the Linux Actions lane for native Xvfb smoke and packaging; Windows-native DPAPI/COM tests are explicitly skipped only outside Windows. Fullscreen auto-hide and desktop autostart parity are not yet provided on Linux; compositor topmost behavior can vary. Native live authorization and real keyring environments must be verified separately from the mock preview.

```bash
dotnet publish src/PlanMeter.Linux -c Release -r linux-x64 --self-contained true -o artifacts/linux-x64
```

### Desktop version updates

Both desktop widgets check GitHub's public latest stable release on startup and every six hours while open, and offers **Check for updates** in Settings. A newer release is offered only when it contains the matching `PlanMeter-linux-x64.zip` asset and its GitHub SHA-256 digest. Click **Install and restart** to download, verify, stage in a new user-local version directory and launch after the current instance exits. No sudo, no in-place replacement, no provider credentials sent to GitHub; settings and Secret Service remain separate. Temporary files are cleaned on failure. Old binaries remain available; to bypass the managed update redirect and start an old binary, pass `--no-update`. The updater supports Linux x64 ZIP and Windows x64 single-file EXE; it selects only the matching asset. Linux is validated by isolated package launch; Windows native behavior requires Windows acceptance. Published-release installation requires a genuine tagged package; Linux mock mode cannot install or contact GitHub. The tag-triggered Windows and Linux workflows require a tag matching the central version in Directory.Build.props. They attach PlanMeter.exe and PlanMeter-linux-x64.zip. The local candidate is 1.5.0; upstream v1.4.0 remains unchanged.
