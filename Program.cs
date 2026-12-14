namespace Warden;

static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        Paths.Ensure();

        // Warden.exe --snapshot <file>  writes a system report and exits (handy for testing,
        // and for a Claude session that wants a fresh look at the machine).
        if (args.Length == 2 && args[0] == "--snapshot")
        {
            File.WriteAllText(args[1], Report.Build(null));
            return 0;
        }

        // Warden.exe --apps <file>  writes the list of open apps that a restart would reopen.
        if (args.Length == 2 && args[0] == "--apps")
        {
            Session.Save(args[1], Session.Capture(Settings.Load()));
            return 0;
        }

        // Warden.exe --reopen <list> <report>       reopens what a list names and is not open now.
        // Warden.exe --reopen-plan <list> <report>  starts nothing: says what a restart would reopen.
        if (args.Length == 3 && args[0] is "--reopen" or "--reopen-plan")
        {
            if (Session.Load(args[1]) is not { } list) return 1;
            var result = Session.Reopen(list, Settings.Load(), planOnly: args[0] == "--reopen-plan");
            File.WriteAllLines(args[2], result.Lines());
            return 0;
        }

        // Warden.exe --exit  asks the running copy to shut down cleanly (used by deploy.ps1).
        if (args.Length == 1 && args[0] == "--exit")
        {
            if (EventWaitHandle.TryOpenExisting(TrayApp.ExitSignalName, out var signal))
                using (signal) signal.Set();
            return 0;
        }

        using var mutex = new Mutex(true, @"Local\Warden.SingleInstance" + Paths.Suffix, out bool first);
        if (!first) return 0;

        ApplicationConfiguration.Initialize();
        Application.Run(new TrayApp());
        return 0;
    }
}

static class Paths
{
    // WARDEN_HOME points a trial copy at a folder of its own, so it can run beside the installed one
    // without sharing its log, its lists or its place in the startup entry.
    static readonly string? TrialHome = Environment.GetEnvironmentVariable("WARDEN_HOME");
    public static readonly bool IsTrialCopy = !string.IsNullOrWhiteSpace(TrialHome);
    public static readonly string Suffix = IsTrialCopy ? ".Trial" : "";
    public static readonly string Root = IsTrialCopy ? Path.GetFullPath(TrialHome!) : Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Warden");
    public static readonly string Workspace = Path.Combine(Root, "workspace");
    public static readonly string Issues = Path.Combine(Workspace, "issues");
    public static readonly string LogFile = Path.Combine(Root, "warden.log");

    public static void Ensure()
    {
        Directory.CreateDirectory(Issues);
        // Written once; after that it belongs to you (and Claude) to edit.
        var instructions = Path.Combine(Workspace, "CLAUDE.md");
        if (!File.Exists(instructions))
            File.WriteAllText(instructions, ClaudeHandoff.WorkspaceInstructions);
    }
}

static class Log
{
    static readonly object Gate = new();

    public static void Write(string message)
    {
        lock (Gate)
        {
            try
            {
                var file = new FileInfo(Paths.LogFile);
                if (file.Exists && file.Length > 1_000_000)
                    File.Move(Paths.LogFile, Paths.LogFile + ".old", overwrite: true);
                File.AppendAllText(Paths.LogFile,
                    $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {message}{Environment.NewLine}");
            }
            catch { /* logging must never take the app down */ }
        }
    }

    public static IReadOnlyList<string> Tail(int lines)
    {
        lock (Gate)
        {
            try { return File.ReadLines(Paths.LogFile).TakeLast(lines).ToList(); }
            catch { return Array.Empty<string>(); }
        }
    }
}

enum Severity { Warning, Problem }

sealed class Issue
{
    public required string Key { get; init; }       // identifies the condition, for de-duplication
    public required Severity Severity { get; init; }
    public required string Title { get; init; }
    public required string Details { get; init; }
    public DateTime When { get; } = DateTime.Now;
    public string Id { get; } = $"{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..4]}";
}
