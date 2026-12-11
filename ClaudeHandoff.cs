using System.Diagnostics;

namespace Warden;

/// <summary>
/// Opens an interactive Claude Code session (your own `claude` login, so your Claude plan)
/// in Warden's workspace, pointed at a report about the problem.
/// </summary>
static class ClaudeHandoff
{
    public static void Open(Issue? issue)
    {
        try
        {
            var id = issue?.Id ?? $"{DateTime.Now:yyyyMMdd-HHmmss}-checkup";
            File.WriteAllText(Path.Combine(Paths.Issues, id + ".md"), Report.Build(issue));

            var prompt = issue is null
                ? $"Warden opened you for a general checkup. A snapshot of this PC is in issues\\{id}.md. " +
                  "Read it, point out anything that looks wrong, then ask me what I need help with."
                : $"Warden flagged a problem on this PC: {issue.Title.ReplaceLineEndings(" ")}. " +
                  $"The details and a system snapshot are in issues\\{id}.md. Read it, work out what is going on, and help me fix it.";

            // A tiny script avoids quoting trouble between Windows Terminal, pwsh and the prompt text.
            var launcher = Path.Combine(Paths.Issues, id + ".ps1");
            File.WriteAllText(launcher,
                "$Host.UI.RawUI.WindowTitle = 'Warden + Claude'\r\n" +
                $"Set-Location -LiteralPath {Quote(Paths.Workspace)}\r\n" +
                $"claude {Quote(prompt)}\r\n");

            Launch(launcher);
            Log.Write($"Opened Claude for: {issue?.Title ?? "general checkup"} ({id})");
        }
        catch (Exception ex)
        {
            Log.Write($"Could not open Claude: {ex.Message}");
            MessageBox.Show($"Warden could not open Claude Code:\n\n{ex.Message}", "Warden",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    static string Quote(string s) => "'" + s.Replace("'", "''") + "'";

    static void Launch(string script)
    {
        var wt = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft", "WindowsApps", "wt.exe");
        string[] pwshArgs = { "pwsh.exe", "-NoLogo", "-NoExit", "-ExecutionPolicy", "Bypass", "-File", script };

        ProcessStartInfo psi;
        if (File.Exists(wt))
        {
            psi = new ProcessStartInfo(wt) { UseShellExecute = false };
            foreach (var a in new[] { "-w", "new", "new-tab", "--title", "Warden + Claude", "-d", Paths.Workspace })
                psi.ArgumentList.Add(a);
        }
        else
        {
            psi = new ProcessStartInfo("pwsh.exe") { UseShellExecute = true, WorkingDirectory = Paths.Workspace };
            pwshArgs = pwshArgs[1..];
        }
        foreach (var a in pwshArgs) psi.ArgumentList.Add(a);
        Process.Start(psi)?.Dispose();
    }

    public const string WorkspaceInstructions = """
        # Warden workspace

        You were opened by Warden, a small tray app that watches this Windows 11 PC for problems.
        The person talking to you owns this PC and is technical. They want the problem fixed with
        little fuss, not a lecture.

        ## How to work

        - Start with the report named in the first message (in `issues\`). It has what Warden saw
          plus a snapshot of services, frozen windows, disk space and recent event-log errors.
          Dig further with PowerShell as needed: event logs, services, processes, devices, drivers.
        - Diagnose before acting. Read-only checks need no permission.
        - Before restarting services, killing processes, changing drivers or editing the registry,
          say in one line what you will do and why, and wait for a yes.
        - Never kill an app that may hold unsaved work (Office, editors, browsers) without asking.
          Look for a fix that leaves it running first.
        - This shell is not elevated. For admin actions run:
          `Start-Process pwsh -Verb RunAs -Wait -WindowStyle Hidden -ArgumentList '-NoProfile','-Command','<command>'`
          The owner gets a UAC prompt. Afterwards, check the fix actually worked (for example, the
          service has a new process ID, or the call that hung now returns).
        - Calls that can hang (printers, WMI, network shares) go in a job with a timeout:
          `$j = Start-Job { ... }; Wait-Job $j -Timeout 20`.
        - Keep the owner's real goal in view (for example "get this deck saved as a PDF") and offer
          a way around the problem if the proper fix will take a while.
        - `& "$env:LOCALAPPDATA\Warden\app\Warden.exe" --snapshot <file>` writes a fresh report.

        ## Known fixes on this machine

        - Audio crackling or dropping out: `Get-Service AudioSrv, AudioEndpointBuilder | Restart-Service -Force` (admin).
        - Print spooler hung (Ctrl+P stuck on "Getting printer info" or "default printer"): stop
          Spooler; if it will not stop within 15 seconds, kill spoolsv.exe; then start Spooler (admin).
        - Warden's tray menu has both of these as one-click fixes.

        ## Keep this file useful

        When you solve something that is likely to come back, add it to "Known fixes" above
        so the next session starts out knowing it.
        """;
}
