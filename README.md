# Warden

**A Windows tray app that notices when your PC is going wrong, and hands the problem to Claude Code with the
diagnosis already started.**

<img src="docs/alert.png" alt="A Windows notification from Warden: Printing is stuck: the print spooler is not responding. Click here and Claude will take a look." width="365" align="right">

Warden watches for the usual ways Windows falls over: a hung print spooler, frozen windows, audio or print
services that have stopped, a full disk, crashes and hardware errors in the event logs. When it spots one, a
notification pops up. Click it and Claude Code opens in a terminal with a report about the problem already
written: what Warden saw, plus a snapshot of services, frozen windows, disk space and recent errors. Claude
starts from the evidence instead of a blank prompt.

Warden never calls Claude on its own. Watching is local and costs nothing. Claude only runs when you click, and
it runs as your normal `claude` login, so usage counts against your own Claude plan.

<img src="docs/menu.png" alt="Warden's tray menu, with the stuck print spooler listed under Problems right now" width="681">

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

## Reopening your apps after a restart

Once a minute Warden notes which apps have windows open, and for Chrome, Edge and Brave which profiles. After
Windows restarts (or you sign out and back in), it waits 25 seconds for the apps that start by themselves, then
opens whatever is still missing:

- **Browsers**, one profile at a time. A profile's tabs come back if its **On startup** setting is **Continue
  where you left off** (`chrome://settings/onStartup`, once per profile). Browsers protect that setting from
  outside changes, so Warden cannot turn it on for you; without it the profile opens on a new tab, and Warden
  says which profiles those are. If the browser put up its profile picker at sign-in, Warden closes it first,
  because opening a profile behind it leaves an extra empty window.
- **Everything else** is simply started again. Editors and IDEs such as VS Code bring back their own windows, on
  the screens they were on. Warden does not move windows itself.

Left alone: anything already running, Windows' own apps, Store apps (Windows Terminal, Teams and the like have
their own start-up handling), installers running from a temp folder, apps that need admin rights, and any exe
named under `reopenSkip` in `%LOCALAPPDATA%\Warden\settings.json`, for example
`{ "reopenAfterRestart": true, "reopenSkip": ["steam.exe"] }`.

The list is taken from a minute before the shutdown, not during it, so apps that had already begun closing are
not missed. A notification says what was reopened, and `warden.log` has the detail.

## Tray icon

Green: all quiet. Amber: alerts in the last hour. Red: a problem is happening right now.
Left- or right-click for the menu:

- **Ask Claude about this PC...**: opens Claude with a fresh snapshot, for a general checkup.
- **Problems right now** / **Recent alerts**: click one to open Claude on it.
- **Fix audio** / **Fix printing**: the two fixes that come up most, run as admin (one UAC prompt each).
- **Reopen my apps after a restart**: on by default; untick to stop it.
- **Reopen what was open before the last restart**: does it again by hand, skipping what is already open.
- Snooze, Start with Windows, Open Warden folder, Exit.

Clicking an alert notification also opens Claude on it.

## The Claude side

Claude starts by reading the report Warden wrote. This is the top of one; drive space, recent event-log errors
and Warden's own log follow.

<img src="docs/report.png" alt="The top of a Warden report: what Warden noticed, the PC's Windows version and uptime, and the state of the audio and print services" width="760">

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
- `Warden.exe --apps <file>` writes the list of open apps that a restart would reopen.
- `Warden.exe --reopen-plan <list> <report>` starts nothing and writes what a restart would reopen;
  `--reopen <list> <report>` reopens what the list names and is not open now.
- Setting `WARDEN_HOME` to a folder runs a trial copy beside the installed one, with its own log and lists.

## Privacy

Everything stays on your PC until you click to open Claude. The report Claude reads contains your computer name,
Windows version, uptime, service states, the titles of frozen windows, drive space, recent event-log errors and
Warden's own log. Reports are kept in `%LOCALAPPDATA%\Warden\workspace\issues\`; delete them whenever you like.

The list of open apps holds exe paths, browser profile names, and the titles and positions of open windows. It
stays in `%LOCALAPPDATA%\Warden\` and is never put in a report.

## Where things live

- `%LOCALAPPDATA%\Warden\app\`: the installed app.
- `%LOCALAPPDATA%\Warden\warden.log`: alerts, fixes and resolutions.
- `%LOCALAPPDATA%\Warden\session.json`: the apps open now; `session-before-restart.json`: the apps open when
  Windows last shut down. `settings.json`: the reopen switch and skip list.
- `%LOCALAPPDATA%\Warden\workspace\`: where Claude sessions open, with its `CLAUDE.md`.
- `%LOCALAPPDATA%\Warden\workspace\issues\`: one report (`.md`) per Claude handoff.

## Code map

- `SystemMonitor.cs`: all the checks; raises and clears issues.
- `TrayApp.cs`: tray icon, menu, notifications, alert cooldown.
- `Report.cs`: the markdown snapshot handed to Claude.
- `ClaudeHandoff.cs`: writes the report, opens Windows Terminal running `claude`, and holds the workspace `CLAUDE.md` template.
- `QuickFixes.cs`: elevated one-click fixes, and the Start with Windows registry entry.
- `Session.cs`: the list of open apps, reopening them after a restart, and `settings.json`.
- `Native.cs`: Win32 calls for frozen-window detection and for listing open app windows.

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
