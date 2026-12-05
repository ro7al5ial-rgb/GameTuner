# GamePulse

**An all-in-one Windows tool for PC gamers: scan your library, fix what's broken, and tune your system, with a backup taken before every change.**

GamePulse pulls together the jobs players usually spread across a dozen separate tools and wiki pages, and puts safety first: every change it makes can be rolled back.

The interface is available in English and Arabic.

[**⬇ Download the latest release**](https://github.com/ro7al5ial-rgb/GameTuner/releases/latest): one portable `.exe`, nothing to install, Windows 10/11 x64.

<p align="center">
  <img src="docs/screenshots/home.jpg" width="85%" alt="GamePulse home screen">
</p>

## Features

- **Game library:** scans Steam libraries and manually added games, detects each game's engine, and notices game updates.
- **FPS and stutter fixes:** looks up known fixes for each game on PCGamingWiki and GitHub and helps you apply them.
- **CPU tools:** shows CPU topology and live monitoring, controls processor boost, and keeps background load down while shaders compile.
- **Memory tools:** live RAM usage, one-click RAM optimization (with an optional automatic mode), browser memory trimming, a game mode, and startup program management.
- **Platform tweaks:** borderless windows, per-game GPU preference, power plans and NVIDIA profiles.
- **Save center:** backs up and restores game saves automatically, and can import from [Ludusavi](https://github.com/mtkennerly/ludusavi).
- **Safety:** atomic file writes, a backup before every change, a crash guard, and a full change history.
- **Tray and widget:** runs in the system tray with a small floating widget.
- **Optional AI assist:** maps unusual game configs with Claude (bring your own Anthropic API key).
- **Reports and CLI:** HTML reports, plus a command-line interface for scripting.

## Screenshots

| RAM & processes | CPU Shield |
| --- | --- |
| ![Performance tab: live RAM usage and per-app memory](docs/screenshots/performance.jpg) | ![CPU Shield: calm background apps while gaming](docs/screenshots/cpu.jpg) |

| Arabic interface |
| --- |
| ![GamePulse home screen in Arabic](docs/screenshots/home-ar.jpg) |

## Install

1. Download `GamePulse.exe` from [Releases](https://github.com/ro7al5ial-rgb/GameTuner/releases/latest).
2. Run it. If Windows SmartScreen warns you, click **More info → Run anyway** (the exe isn't code-signed yet).

Some features, such as RAM optimization and CPU or power settings, may need the app to run as administrator.

## Build from source

You need Windows and the [.NET 10 SDK](https://dotnet.microsoft.com/download).

```powershell
dotnet build GameTuner.slnx
dotnet test GameTuner.slnx
dotnet run --project src/GameTuner.App
```

To make the portable single-file exe:

```powershell
dotnet publish src/GameTuner.App -p:PublishProfile=Portable
```

### Project layout

| Path | What it is |
| --- | --- |
| `src/GameTuner.Core` | All logic: scanning, fixes, CPU/memory, safety, saves |
| `src/GameTuner.App` | WPF desktop app |
| `src/GameTuner.Cli` | Command-line interface |
| `tests/GameTuner.Core.Tests` | xUnit tests for the core library |

## Contributing

Bug reports, game-specific fixes and pull requests are welcome. Please [open an issue](https://github.com/ro7al5ial-rgb/GameTuner/issues) first for bigger changes.

## License

[MIT](LICENSE)
