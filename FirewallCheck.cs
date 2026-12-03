using System.Diagnostics;
using System.Runtime.Versioning;

namespace PhoneRemote;

/// <summary>
/// Windows blocks the inbound port by default, and the resulting failure is
/// silent: the server looks healthy, the phone just never connects. That is
/// the single worst first-run experience this project has, so it is worth
/// detecting up front and naming.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class FirewallCheck
{
    private const string RuleName = "PhoneRemote";

    /// <summary>
    /// True when a rule by our name exists, false when it does not, and null
    /// when the check itself failed and nothing should be claimed either way.
    /// </summary>
    public static bool? RuleExists()
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = "netsh",
                Arguments = $"advfirewall firewall show rule name={RuleName}",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                UseShellExecute = false
            });

            if (process is null) return null;

            var output = process.StandardOutput.ReadToEnd();
            if (!process.WaitForExit(5000)) return null;

            // netsh exits non-zero and says so when no rule matches.
            return process.ExitCode == 0 && output.Contains(RuleName, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Adds the inbound rule, prompting for elevation. Returns false if the
    /// user declines the prompt or it otherwise fails.
    /// </summary>
    public static bool TryAddRule(int port)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = "netsh",
                Arguments = $"advfirewall firewall add rule name={RuleName} "
                            + $"dir=in action=allow protocol=TCP localport={port}",
                // Elevation needs the shell, which rules out redirecting output.
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden
            });

            if (process is null) return false;
            process.WaitForExit(30000);
            return process.ExitCode == 0;
        }
        catch (Exception)
        {
            // Declining the UAC prompt throws rather than returning a code.
            return false;
        }
    }

    /// <summary>Prints the warning when no rule is present.</summary>
    public static void WarnIfMissing(int port, TextWriter output)
    {
        if (RuleExists() != false) return;

        output.WriteLine("  ! No firewall rule found for PhoneRemote.");
        output.WriteLine("    If your phone cannot reach the page, run this once:");
        output.WriteLine();
        output.WriteLine($"      PhoneRemote.exe --setup-firewall");
        output.WriteLine();
        output.WriteLine("    or, as administrator:");
        output.WriteLine($"      netsh advfirewall firewall add rule name={RuleName} "
                         + $"dir=in action=allow protocol=TCP localport={port}");
        output.WriteLine();
    }
}
