<div align="center">

![Q-Control](docs/assets/qcontrol-mark.png)

# Q-Control — Control Center for Quanta Laptops

[![Build](https://img.shields.io/github/actions/workflow/status/czyj1145/Q-Control/ci.yml?label=build)](https://github.com/czyj1145/Q-Control/actions/workflows/ci.yml)
[![Release](https://img.shields.io/github/v/release/czyj1145/Q-Control?label=release)](https://github.com/czyj1145/Q-Control/releases)
[![License](https://img.shields.io/badge/license-MIT-blue)](LICENSE)
[![Platform](https://img.shields.io/badge/platform-Windows%2010%20%2F%2011%20x64-0078d4)](#download)
[![.NET](https://img.shields.io/badge/.NET-10-512bd4)](#download)
[![Gitee](https://img.shields.io/badge/Gitee-mirror-c71d23?logo=gitee&logoColor=white)](https://gitee.com/czyj1145/Q-Control)

An unofficial EC control center for Quanta `RW_GMWMI` laptops, replacing the vendor's `NL5\ControlCenter`. Verified models are listed below; unadapted models have EC communication disabled during normal operation. The protocol was reverse-engineered from stock firmware.

[简体中文](README.md) · **English**

[Download](#download) · [Supported models](#supported-models) · [Documentation](#documentation) · [Contributing](CONTRIBUTING.md)

</div>

> ⚠️ Unofficial third-party tool, not affiliated with Colorful or Quanta. Writing to EC really changes hardware behavior — **use at your own risk**.

## Supported models

| Model | Status | Notes |
|---|---|---|
| Colorful YinXing G16 Pro (G16 Pro) | ✅ Verified | Full features, calibrated on hardware |
| Colorful YinXing G16 (G16) | ✅ Verified | 50-series tri-fan (extra SYS channel); 40-series dual-fan |
| Colorful R16 Pro (R16 Pro) | ✅ Same mold | Quanta version (5070 Ti / 5080); 5060 / 5070 use a Clevo mold and are not supported |
| Colorful YinXing G15 (G15) | ✅ Verified | No backlight page |
| Thunderobot Leiren 16 (NLY) | ✅ Same mold | Extra SYS fan channel and separate Logo light |
| Thunderobot ZERO (NLZD / NLZF) | ✅ Verified | Three-zone backlight + Logo / rear light |
| Thunderobot ZERO 2023 (NLZE · RTX 4060) | ✅ Verified | No per-zone keyboard color; brightness levels and Logo / rear light only |
| Hasee ZhanShen T8 Pro / T10 Pro / T11 Pro / T12 Pro (QNLYS) | ✅ Same mold | Shared configuration |
| Hasee ZhanShen S8D6 (QNLXS) | ✅ Same mold | No backlight page |
| Machenike Shuguang 16 (NLYA) | ✅ Verified | Three-zone backlight + Logo / rear light |
| Other Quanta `RW_GMWMI` | 🔌 Needs capture | Model recognized but EC is not read or written; use One-click capture to build a local profile |

During normal operation on unadapted models, EC reads and writes are disabled. Command tables and offsets borrowed from other firmware can leave EC stuck in the middle of a command, after which even shutting down requires holding the power button. Temperatures and usage still display from native CPU / GPU readings; fan speed and EC-dependent features wait for a local profile from **One-click capture**.

## Features

- **Fan curves**: automatic takeover or fixed manual speed; separate curves for the three modes, with CPU / GPU channels controlled by their own temperatures. Control returns to EC by default; enable "Custom fan" to take over. Auto-recovers every 30 seconds on failure; tri-fan models get an extra SYS channel.
- **Performance modes**: Office / Game / Beast, linked to APMD. Switching the mode also switches the matching Windows power plan; turn off the "Switch power plan with system mode" switch on the Performance page to isolate this link. Automatically switches to Office on battery and restores when plugged back in.
- **CPU power profiles**: three profiles (1 / 2 / 3) stored independently of system modes, master switch off by default. Intel models adjust PL1 / PL2 and six voltage offsets; AMD is experimental, currently verified only on Colorful R16 Pro (Ryzen 7 8745HX / DP118) with SPL / sPPT / fPPT; other AMD models are read-only.
- **Display brightness**: internal display only, via system WMI, no administrator required; brightness is saved per power plan.
- **GPU mode**: Hybrid / Discrete GPU only / Integrated GPU only (GFXT, takes effect after restart). **GPU overclocking**: core and VRAM offsets via NVML (P0 state only).
- **Monitoring & history**: CPU/GPU temperature, fan speed, power, voltage, PCH, battery, memory, disk SMART; rolling 150-second charts.
- **Keyboard backlight**: whole-bar brightness and three-zone colors, auto-off, FN hotkeys with OSD hints.
- **Camera switch**: one Fn key disables / enables the camera device; when disabled it disappears from Windows and no app can open it; press again to restore.
- **Tray, autostart, updates**: update check from two sources, in-app download and install (SHA256 verified before launching the installer).
- **Custom automation**: rules triggered by AC power state, battery level range, sustained CPU / GPU temperature or process list switch performance mode, brightness, CPU configuration, power plan or fan curve (off by default); manage with `--cli automation` or `POST /api/automation`, see [AUTOMATION.md](docs/AUTOMATION.md).
- **CLI**: `QControl.exe --cli status|mode|brightness|automation|get|post` operates the running instance; write commands need an elevated terminal.

> Design principle: if data cannot be read, hide the whole row instead of showing placeholders; EC writes require administrator and are explicitly blocked without elevation.

## Download

[GitHub Releases](https://github.com/czyj1145/Q-Control/releases) / [Gitee mirror](https://gitee.com/czyj1145/Q-Control/releases); attachments include `SHA256.txt`.

| File | Notes |
|---|---|
| `QControl-<version>-setup-win-x64.exe` | Installs to `%ProgramFiles%\Q-Control`, creates Start menu and desktop shortcuts; config and logs in `%ProgramData%\Q-Control` |
| `QControl-<version>-portable-win-x64.zip` | Extract and run; config and logs stay beside the app and move with it |

Both packages are **framework-dependent** (about 2 MB) and require the **.NET 10 Desktop Runtime**; both the installer and portable bootstrapper install it for you.

- Fan / performance mode / lighting changes require administrator: **one UAC prompt on first launch**, which also installs the HighestAvailable autostart task; no more prompts afterwards. Exit from the tray; force-killing skips handing fan control back.
- The portable build has **no uninstaller**: turn off "Start with Windows" in the app, exit from the tray, then delete the folder.
- The self-signed certificate may trigger "Unknown publisher" or SmartScreen; this is expected. Packages may be rebuilt without a version bump — **always verify SHA256 from the release page**.

In PowerShell, run `Get-FileHash -Algorithm SHA256 -LiteralPath <path>` with the downloaded file path. Compare the result with the matching filename in `SHA256.txt` for that release. If it differs, do not run the file.

## Sensors and PawnIO

Temperatures, power, PCH and disk SMART are read directly by Q-Control; no third-party monitoring software is needed.

**PCH temperature, CPU voltage and CPU PL1/PL2** require the ring0 driver PawnIO:

- Installer build: installed automatically during setup;
- Portable build: the first launch shows one UAC prompt and installs the bundled driver automatically (a few seconds), then continues.

Without it, other features still work; only those three rows are hidden (no placeholders). PawnIO is GPL-2.0; the full license is bundled at `third_party/pawnio/COPYING`.

## Model adaptation

Moving from "connect only" to "writable" needs no command line: **About › Machine adaptation › One-click capture** — about 20 seconds of sampling to identify temperature and backlight offsets (fan channel mapping follows the YinXing G16 Pro, with no separate load run), then about ten seconds to verify writes, followed by the five-step guide in the pinned window for the vendor Control Center; click "Enable this machine" afterwards. Only items confirmed by the guide are enabled, and the report lists every gap; `verified` stays `false` until reviewed by the author. For readings only, use "Read-only capture". See [`docs/DEVICES.md`](docs/DEVICES.md) for the process and evidence requirements.

## Documentation

| Document | Contents |
|---|---|
| [Supported models](#supported-models) | Verified models |
| [Features](#features) | Feature list |
| [Download](#download) | Installer packages |
| [Model adaptation](#model-adaptation) | One-click capture |
| [Technical documentation](docs/README.md) | [Architecture and code map](docs/ARCHITECTURE.md), device profiles and diagnostics (Chinese) |
| [PROTOCOL.md](docs/PROTOCOL.md) | EC protocol: interface, command IDs, frame layout, safety rules |
| [DEVICES.md](docs/DEVICES.md) | Device profile format, matching rules, capture flow |
| [SAMPLING.md](docs/SAMPLING.md) | Sampling latency diagnostics |
| [AUTOMATION.md](docs/AUTOMATION.md) | Custom automation rules and CLI usage (Chinese) |
| [SECURITY.md](SECURITY.md) | Reporting vulnerabilities |

## Contributing

See the [contribution guide](CONTRIBUTING.md) for build and test commands. UI / docs / build / tests are merged after review; hardware-writing changes (EC commands / fan curves / backlight / performance & GPU / device profiles) must be verified against vendor behavior on real hardware. Open an Issue first for larger changes; one PR does one thing; `dotnet test` must pass.

Bugs, suggestions and capture packages go to [Issues](https://github.com/czyj1145/Q-Control/issues); you're also welcome to join **QQ group 1127567085**. **Do not report security vulnerabilities publicly** — see [`SECURITY.md`](SECURITY.md). Before posting logs, replace serial numbers, UUIDs, hostnames and MAC addresses with `EXAMPLE-*`.

## License

Released under the [MIT License](LICENSE). This is an unofficial third-party tool, not affiliated with or endorsed by Colorful, Quanta or their affiliates; the protocol may be incomplete or vary by firmware, and incorrect writes may affect cooling, display output or system stability. The author is not liable for any resulting loss.
