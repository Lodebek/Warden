# Warden

**A Windows tray app that notices when your PC is going wrong, and hands the problem to Claude Code with the
diagnosis already started.**

Warden watches for the usual ways Windows falls over: a hung print spooler, frozen windows, audio or print
services that have stopped, a full disk, crashes and hardware errors in the event logs. When it spots one, a
notification pops up. Click it and Claude Code opens in a terminal with a report about the problem already
written: what Warden saw, plus a snapshot of services, frozen windows, disk space and recent errors. Claude
starts from the evidence instead of a blank prompt.

Warden never calls Claude on its own. Watching is local and costs nothing. Claude only runs when you click, and
it runs as your normal `claude` login, so usage counts against your own Claude plan.

> Not affiliated with or endorsed by Anthropic. Claude and Claude Code are trademarks of Anthropic.

## What it watches

| Check | How | Every |
|---|---|---|
| Print spooler hung | Asks Windows for the printer list and default printer (the call that freezes Ctrl+P); alerts if no answer in 20 s | 30 s |
| Frozen windows | `IsHungAppWindow` on visible windows (Windows' "Not Responding" ghost windows are mapped back to the real app); alerts after 30 s | 15 s |
| Audio and print services | Audiosrv, AudioEndpointBuilder, Spooler set to Automatic but not Running (two readings in a row) | 15 s |
| Disk space | System drive under 15 GB or 5% free; other fixed drives under 3 GB | 10 min |
| Event logs | System, Application, PrintService/Admin errors: service crashes and hangs (7031/7034/7011/7009/7022), app crashes and hangs (1000/1002), unexpected restarts (Kernel-Power 41), blue screens, WHEA hardware errors, GPU driver resets, storage errors, print and audio errors | live |

The same alert is shown at most once every 30 minutes. "Snooze alerts for 1 hour" silences them all.

## Tray icon

Green: all quiet. Amber: alerts in the last hour. Red: a problem is happening right now.
Left- or right-click for the menu:

- **Ask Claude about this PC...**: opens Claude with a fresh snapshot, for a general checkup.
- **Problems right now** / **Recent alerts**: click one to open Claude on it.
- **Fix audio** / **Fix printing**: the two fixes that come up most, run as admin (one UAC prompt each).
- Snooze, Start with Windows, Open Warden folder, Exit.

Clicking an alert notification also opens Claude on it.

## The Claude side

Claude sessions open in `%LOCALAPPDATA%\Warden\workspace\`. The `CLAUDE.md` there tells Claude how to behave on
your machine: diagnose before acting, ask before restarting services, killing processes, changing drivers or
editing the registry, never kill an app that may hold unsaved work, and how to run admin commands through a UAC
prompt. It also keeps a list of **known fixes** for your machine, and Claude adds to it when it solves something
likely to come back, so each session starts out knowing more than the last.

Warden writes `CLAUDE.md` only if it's missing. After that it's yours to edit.

## Requirements

- Windows 10 or 11
- [.NET SDK](https://dotnet.microsoft.com/download) 7 or newer, to build
- PowerShell 7 (`pwsh`)
- [Claude Code](https://code.claude.com) (`claude`) on your PATH, signed in
- Windows Terminal (optional; Warden falls back to a plain PowerShell window)

## Build and install

```powershell
git clone https://github.com/Lodebek/Warden.git
cd Warden
.\deploy.ps1
```

`deploy.ps1` stops any running copy, publishes to `%LOCALAPPDATA%\Warden\app\`, turns on Start with Windows the
first time, and starts Warden. Run it again after pulling changes.

- `Warden.exe --snapshot <file>` writes a report without starting the tray app.
- `Warden.exe --exit` closes the running copy.

## Privacy

Everything stays on your PC until you click to open Claude. The report Claude reads contains your computer name,
Windows version, uptime, service states, the titles of frozen windows, drive space, recent event-log errors and
Warden's own log. Reports are kept in `%LOCALAPPDATA%\Warden\workspace\issues\`; delete them whenever you like.

## Where things live

- `%LOCALAPPDATA%\Warden\app\`: the installed app.
- `%LOCALAPPDATA%\Warden\warden.log`: alerts, fixes and resolutions.
- `%LOCALAPPDATA%\Warden\workspace\`: where Claude sessions open, with its `CLAUDE.md`.
- `%LOCALAPPDATA%\Warden\workspace\issues\`: one report (`.md`) per Claude handoff.

## Code map

- `SystemMonitor.cs`: all the checks; raises and clears issues.
- `TrayApp.cs`: tray icon, menu, notifications, alert cooldown.
- `Report.cs`: the markdown snapshot handed to Claude.
- `ClaudeHandoff.cs`: writes the report, opens Windows Terminal running `claude`, and holds the workspace `CLAUDE.md` template.
- `QuickFixes.cs`: elevated one-click fixes, and the Start with Windows registry entry.
- `Native.cs`: Win32 calls for frozen-window detection.

## License

[MIT](LICENSE)

## About

Built by [John Van Straalen](https://www.linkedin.com/in/john-van-straalen-6b16b65/) at
[Lodebek Computer Services LLC](https://lodebek.com). Twenty-five years shipping software: two decades in QA,
product management since 2020, and AI delivery for paying clients since 2024.

Want something like this built for your team or your clients' machines? Get in touch at
[lodebek.com](https://lodebek.com).

See also [Amberlight](https://github.com/Lodebek/Amberlight), a taskbar light that shows which of your
Claude Code sessions are waiting on you.
