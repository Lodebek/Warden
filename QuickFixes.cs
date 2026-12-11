using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using Microsoft.Win32;

namespace Warden;

/// <summary>Known fixes that need admin rights. Each run shows one UAC prompt.</summary>
static class QuickFixes
{
    public const string RestartAudio = """
        Get-Service AudioSrv, AudioEndpointBuilder | Restart-Service -Force
        Start-Sleep -Seconds 2
        if ((Get-Service Audiosrv).Status -eq 'Running') { exit 0 } else { exit 1 }
        """;

    // Stop-Service often hangs when the spooler is wedged, so give it 15 seconds, then kill it.
    public const string RestartSpooler = """
        $job = Start-Job { Stop-Service Spooler -Force }
        Wait-Job $job -Timeout 15 | Out-Null
        Remove-Job $job -Force
        Get-Process spoolsv, PrintIsolationHost -ErrorAction SilentlyContinue | Stop-Process -Force
        Start-Sleep -Seconds 2
        Start-Service Spooler
        Start-Sleep -Seconds 2
        if ((Get-Service Spooler).Status -eq 'Running') { exit 0 } else { exit 1 }
        """;

    /// <returns>true if it worked, false if it ran but failed, null if the UAC prompt was declined.</returns>
    public static async Task<bool?> RunElevatedAsync(string script)
    {
        // Passed inline, so no script file in a user-writable folder ever runs as admin.
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        var psi = new ProcessStartInfo("pwsh.exe", $"-NoProfile -NonInteractive -EncodedCommand {encoded}")
        {
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden,
        };
        try
        {
            using var p = Process.Start(psi)!;
            await p.WaitForExitAsync();
            return p.ExitCode == 0;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) // ERROR_CANCELLED
        {
            return null;
        }
    }
}

static class Startup
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string ValueName = "Warden";
    static string Command => $"\"{Environment.ProcessPath}\"";

    public static bool IsEnabled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(ValueName) is string s && s.Length > 0;
        }
    }

    public static void Set(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled) key.SetValue(ValueName, Command);
        else key.DeleteValue(ValueName, throwOnMissingValue: false);
    }

    /// <summary>Keep an existing startup entry pointing at wherever this exe now lives.</summary>
    public static void Refresh()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        if (key?.GetValue(ValueName) is string s && s.Length > 0 && s != Command) Set(true);
    }
}
