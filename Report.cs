using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.ServiceProcess;
using System.Text;
using Microsoft.Win32;

namespace Warden;

/// <summary>Builds the markdown snapshot Claude reads first, so it starts with context instead of a blank slate.</summary>
static class Report
{
    public static string Build(Issue? issue)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Warden report").AppendLine();
        sb.AppendLine($"Generated {DateTime.Now:yyyy-MM-dd HH:mm:ss} on {Environment.MachineName}.").AppendLine();

        if (issue is not null)
        {
            sb.AppendLine("## What Warden noticed").AppendLine();
            sb.AppendLine($"**{issue.Title}** ({issue.Severity}, first seen {issue.When:HH:mm:ss})").AppendLine();
            sb.AppendLine(issue.Details).AppendLine();
        }
        else
        {
            sb.AppendLine("No specific alert: the owner asked for a general look at this PC.").AppendLine();
        }

        Section(sb, "This PC", MachineInfo);
        Section(sb, "Services Warden watches", Services);
        Section(sb, "Windows not responding right now", HungWindows);
        Section(sb, "Disk space", Disks);
        Section(sb, "Errors in the event logs, last 3 hours (newest first)", RecentErrors);
        Section(sb, "Recent Warden log", () => "```\n" + string.Join("\n", Log.Tail(25)) + "\n```");
        return sb.ToString();
    }

    static void Section(StringBuilder sb, string heading, Func<string> body)
    {
        sb.AppendLine($"## {heading}").AppendLine();
        try { sb.AppendLine(body().TrimEnd()); }
        catch (Exception ex) { sb.AppendLine($"(could not collect: {ex.Message})"); }
        sb.AppendLine();
    }

    static string MachineInfo()
    {
        using var nt = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
        var build = nt?.GetValue("CurrentBuild") as string ?? "?";
        var ubr = nt?.GetValue("UBR")?.ToString() ?? "?";
        var display = nt?.GetValue("DisplayVersion") as string ?? "";
        var edition = nt?.GetValue("EditionID") as string ?? "";
        var winName = int.TryParse(build, out var b) && b >= 22000 ? "Windows 11" : "Windows 10";
        var up = TimeSpan.FromMilliseconds(Environment.TickCount64);
        return $"- {winName} {edition} {display} (build {build}.{ubr})\n" +
               $"- Up for {(int)up.TotalDays}d {up.Hours}h {up.Minutes}m\n" +
               $"- {Environment.ProcessorCount} logical CPUs";
    }

    static string Services()
    {
        var sb = new StringBuilder("| Service | Status | Start type |\n|---|---|---|\n");
        foreach (var name in SystemMonitor.WatchedServices)
        {
            try
            {
                using var sc = new ServiceController(name);
                sb.AppendLine($"| {sc.DisplayName} ({name}) | {sc.Status} | {sc.StartType} |");
            }
            catch (InvalidOperationException) { sb.AppendLine($"| {name} | not installed | |"); }
        }
        return sb.ToString();
    }

    static string HungWindows()
    {
        var hung = Native.FindHungWindows();
        if (hung.Count == 0) return "None.";
        return string.Join("\n", hung.Select(h =>
        {
            string name = "?";
            try { using var p = Process.GetProcessById(h.Pid); name = p.ProcessName; } catch { }
            return $"- {name}.exe (PID {h.Pid}): \"{h.Title}\"";
        }));
    }

    static string Disks() => string.Join("\n", DriveInfo.GetDrives()
        .Where(d => d.DriveType == DriveType.Fixed && d.IsReady)
        .Select(d => $"- {d.Name} {d.AvailableFreeSpace / 1e9:0.0} GB free of {d.TotalSize / 1e9:0} GB"));

    static string RecentErrors()
    {
        var lines = new List<(DateTime When, string Text)>();
        const string xpath = "*[System[(Level=1 or Level=2) and TimeCreated[timediff(@SystemTime) <= 10800000]]]";
        foreach (var log in SystemMonitor.WatchedLogs)
        {
            try
            {
                using var reader = new EventLogReader(new EventLogQuery(log, PathType.LogName, xpath) { ReverseDirection = true });
                for (int i = 0; i < 20 && reader.ReadEvent() is { } r; i++)
                {
                    using (r)
                    {
                        string msg = SystemMonitor.Describe(r).ReplaceLineEndings(" ").Trim();
                        if (msg.Length > 300) msg = msg[..300] + "...";
                        var when = r.TimeCreated ?? DateTime.MinValue;
                        lines.Add((when, $"- {when:HH:mm:ss} [{log}] {r.ProviderName} #{r.Id}: {msg}"));
                    }
                }
            }
            catch (Exception ex) { lines.Add((DateTime.MaxValue, $"- (could not read {log}: {ex.Message})")); }
        }
        return lines.Count == 0 ? "None." : string.Join("\n", lines.OrderByDescending(l => l.When).Select(l => l.Text));
    }
}
