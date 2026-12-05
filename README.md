# GameTuner

An all-in-one Windows tool for PC gamers: scan your library, fix what's broken, and tune your system, with a backup taken before every change.

GameTuner pulls together the jobs players usually spread across a dozen separate tools and wiki pages, and puts safety first: every change it makes can be rolled back.

The interface is available in Arabic and English.

## Features

- **Game library:** scans Steam libraries and manually added games, detects each game's engine, and notices game updates.
- **FPS and stutter fixes:** looks up known fixes for each game on PCGamingWiki and GitHub and helps you apply them.
- **CPU tools:** shows CPU topology and live monitoring, controls processor boost, and keeps background load down while shaders compile.
- **Memory tools:** analyses and frees RAM, and manages startup programs.
- **Platform tweaks:** borderless windows, per-game GPU preference, power plans and NVIDIA profiles.
- **Save center:** backs up and restores game saves automatically, and can import from [Ludusavi](https://github.com/mtkennerly/ludusavi).
- **Safety:** atomic file writes, a backup before every change, a crash guard, and a full change history.
- **Optional AI assist:** maps unusual game configs with Claude (bring your own Anthropic API key).
- **Reports and CLI:** HTML reports, plus a command-line interface for scripting.

## Project layout

| Path | What it is |
| --- | --- |
| `src/GameTuner.Core` | All logic: scanning, fixes, CPU/memory, safety, saves |
| `src/GameTuner.App` | WPF desktop app |
| `src/GameTuner.Cli` | Command-line interface |
| `tests/GameTuner.Core.Tests` | xUnit tests for the core library |

## Build

You need Windows and the [.NET 10 SDK](https://dotnet.microsoft.com/download).

```powershell
dotnet build GameTuner.slnx
dotnet test GameTuner.slnx
dotnet run --project src/GameTuner.App
```

To make a portable build:

```powershell
dotnet publish src/GameTuner.App -p:PublishProfile=Portable
```

## License

[MIT](LICENSE)
