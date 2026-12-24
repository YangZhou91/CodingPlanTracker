# PlanMeter

**English** · [简体中文](README.zh-CN.md)

[![build](https://github.com/YangZhou91/CodingPlanTracker/actions/workflows/build.yml/badge.svg)](https://github.com/YangZhou91/CodingPlanTracker/actions/workflows/build.yml)

A compact, always-on-top desktop widget for **LLM coding-plan quota**, available on Windows and Linux. See how much of each plan is left this period without opening multiple provider dashboards.

![PlanMeter floating quota widget on an illustrated Windows desktop](docs/widget-desktop.png)

*Windows desktop context illustration, rendered from the widget artwork with synthetic example values; not a live desktop capture.*

Each row is one plan. The bar is **remaining quota**. The chip is the window that is binding right now (`5H` / `WEEK` / `MONTH`). The number beside it is when that window resets.

## Settings preview

Manage provider connections, visibility, general preferences, networking and automatic updates in the full-height Settings sidebar.

![PlanMeter 1.7.0 Settings, Providers page in dark mode](docs/settings-providers-dark.png)

<details>
<summary>Light theme</summary>

![PlanMeter 1.7.0 Settings, Providers page in light mode](docs/settings-providers-light.png)

</details>

Actual native Linux desktop screenshots of version 1.7.0 in mock mode; no real account credentials or quota data are shown.

## Providers

| Provider | How it authenticates |
|---|---|
| **Z.ai** | API key (Settings) |
| **Grok** | Device-code login (Settings) |
| **OpenCode GO** | API key (Settings) |
| **MiniMax** | API key (Settings) |
| **Command Code (Beta)** | Personal-plan API key (Settings; opt-in) |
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

- Windows 10 / 11 or Debian 12/13 amd64 (Linux desktop)
- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) to build

## Run

```bash
dotnet run --project src/PlanMeter.App
```

Right-click the widget → **Settings…** to add keys, log in to Grok, or enable providers.

Grok Build usage uses the first-party CLI credits JSON endpoint (`cli-chat-proxy.grok.com/v1/billing?format=credits`) with PlanMeter’s own device-authorized OAuth session. The prior web billing route is retired. A billing HTTP 403 is an access error, not a request to log in again; the credential remains stored. A 401 has one bounded renewal attempt. No account token is copied from the Grok CLI.

Command Code (Beta) is opt-in and uses a user-created personal-plan API key from [Studio API Keys](https://commandcode.ai/settings/keys). Its read-only `GET https://api.commandcode.ai/alpha/billing/credits` route is community-reported in [Command Code issue #675](https://github.com/CommandCodeAI/command-code/issues/675), not an official stable usage API. It shows 5-hour and weekly limits using explicit used/cap values, and monthly only if a complete monthly window or an explicit included monthly grant and balance are returned. No guessed total, inference calls, CLI credentials, or purchases. Unsupported/missing/malformed data is an error, not zero remaining. A key is saved only after successful quota validation. GOAT-compatible personal-plan access must be verified with a real key; Go and organizations are not claimed supported.

## Build

```bash
dotnet publish src/PlanMeter.App/PlanMeter.App.csproj -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true
```

Or `pwsh scripts/publish-sign.ps1` for a signed single-file EXE.

Pushing a git tag matching `v*` publishes a GitHub Release with `PlanMeter.exe` attached.

## Privacy

PlanMeter never phones home. Manual keys live under `%LOCALAPPDATA%\PlanMeter\credentials\` as DPAPI blobs. Codex credentials are read from the local Codex CLI file and are never written back.

## Linux desktop

The Linux host is a separate Avalonia desktop app sharing `PlanMeter.Core`. The existing Windows WPF host and DPAPI credential files are unchanged. On Debian/Ubuntu install `libsecret-tools` and run inside a desktop session with an unlocked Secret Service keyring (for example GNOME Keyring or a compatible service). For .NET 8 development:

```bash
dotnet build src/PlanMeter.Linux
dotnet test tests/PlanMeter.Core.Tests --filter 'Category!=Dogfood&Category!=LinuxNative'
dotnet run --project src/PlanMeter.Linux -- --headless-smoke --preview-dir artifacts/previews
dotnet run --project src/PlanMeter.Linux -- --mock  # native desktop fixture; no real auth/network
dotnet run --project src/PlanMeter.Linux           # actual providers and local OS keyring
```

The native Linux window provides enabled-provider controls, quota and reset time, manual refresh, credential validation, Grok device authorization, polling interval, theme and proxy settings. Mock mode is explicitly labeled; it never reads real accounts or writes configuration. Linux manual keys and PlanMeter-owned tokens use Secret Service under the current desktop session; no insecure file fallback. If an OS keyring is unavailable, credential operations fail rather than saving plaintext. The Codex credential source stays read-only. Linux starts without assuming a local Clash proxy; configure it explicitly if needed.

Use the Linux Actions lane for native Xvfb smoke and packaging; Windows-native DPAPI/COM tests are explicitly skipped only outside Windows. Fullscreen auto-hide parity is not yet provided on Linux; compositor topmost behavior can vary. Native live authorization and real keyring environments must be verified separately from the mock preview.

```bash
dotnet publish src/PlanMeter.Linux -c Release -r linux-x64 --self-contained true -o artifacts/linux-x64
```

### Desktop version updates

Both desktop widgets check GitHub's public latest stable release on startup and every six hours while open, and offer **Check for updates** in Settings. The Updates page shows the latest stable release version and its GitHub release notes, even when there is no newer version to install. Notes are displayed as text; use GitHub Releases for the full formatted changelog. A newer release is offered only when it contains the matching platform asset and its GitHub SHA-256 digest. Click **Install and restart** to download, verify, stage in a new user-local version directory and launch after the current instance exits. No sudo, no in-place replacement, no provider credentials sent to GitHub; settings and Secret Service remain separate. Temporary files are cleaned on failure. Old binaries remain available; to bypass the managed update redirect and start an old binary, pass `--no-update`. The updater supports Linux x64 ZIP and Windows x64 single-file EXE; it selects only the matching asset. Linux is validated by isolated package launch; Windows native behavior requires Windows acceptance. Published-release installation requires a genuine tagged package; Linux mock mode cannot install or contact GitHub. The tag-triggered Windows and Linux workflows require a tag matching the central version in Directory.Build.props. They attach the portable PlanMeter.exe and PlanMeter-linux-x64.zip as well as the Windows Setup and Debian installer.

## Native installers and startup

- Windows: run `PlanMeter-Setup.exe` for a per-user installation, then open PlanMeter from the Start Menu. In Settings → Startup, enable or disable **Start with Windows**. Setup does not elect to start at login on a new install; upgrades preserve an existing opt-in and point it to the installed launcher. Close PlanMeter before upgrading or uninstalling.
- Debian 12/13 amd64 and compatible desktops: `sudo apt install ./planmeter_1.7.0_amd64.deb`, then launch PlanMeter from the applications menu or `planmeter`. In Settings, **Start PlanMeter when I sign in** writes/removes a per-user XDG autostart entry; it is off by default.
- Both installers retain provider credentials and user settings on uninstall. Installer-managed files are removed; user-local staged versions remain with the user data. Automatic startup is not enabled by the package installation. For Debian, turn off startup in Settings before uninstalling to remove the user-owned entry (system package removal must not edit every user's home).
- The portable Windows EXE and Linux ZIP remain available for the verified built-in updater. Installers are additional CI/release assets. Native CI checks the Windows Setup lifecycle and Debian 12/13 container package install, mock desktop launch and removal; generated artifacts are not a published release until tagged.
