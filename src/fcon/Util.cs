// Small process / environment helpers shared by the commands.
using System.Diagnostics;
using System.Text;

namespace FleetConnect;

sealed class Captured
{
    public int ExitCode;
    public string StdOut = "";
    public string StdErr = "";
}

static class Util
{
    // PATH lookup for an .exe, the C# equivalent of Get-Command -ErrorAction
    // SilentlyContinue. Returns the full path or null. The exact name wins
    // (PS parity); afterwards extensionless companions resolve the way
    // Windows shells do, so wrappers and test doubles are found too.
    public static string FindExe(string fileName)
    {
        string hit = FindExact(fileName);
        if (hit != null)
            return hit;
        if (fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            string stem = fileName.Substring(0, fileName.Length - 4);
            foreach (string ext in new[] { ".bat", ".cmd", ".com" })
            {
                hit = FindExact(stem + ext);
                if (hit != null)
                    return hit;
            }
        }
        return null;
    }

    static string FindExact(string fileName)
    {
        if (fileName.IndexOfAny(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }) >= 0)
            return File.Exists(fileName) ? Path.GetFullPath(fileName) : null;
        string path = Environment.GetEnvironmentVariable("PATH") ?? "";
        // PathSeparator (';' on Windows, ':' on Linux) so the lookup - and the
        // cross-platform logic tests - work on either OS.
        foreach (string dir in path.Split(Path.PathSeparator))
        {
            if (string.IsNullOrWhiteSpace(dir))
                continue;
            try
            {
                string candidate = Path.Combine(dir.Trim(), fileName);
                if (File.Exists(candidate))
                    return candidate;
            }
            catch { }
        }
        return null;
    }

    // Runs a program and captures both streams. For short-lived helpers only;
    // interactive programs (ssh sessions, mstsc) are started inheriting the
    // console instead - redirecting their stdio would detach the session.
    public static Captured RunCapture(string exe, string args)
    {
        var psi = BuildPsi(exe, args);
        psi.UseShellExecute = false;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.CreateNoWindow = true;
        using var proc = Process.Start(psi);
        var errTask = proc.StandardError.ReadToEndAsync();
        string stdout = proc.StandardOutput.ReadToEnd();
        string stderr = errTask.GetAwaiter().GetResult();
        proc.WaitForExit();
        return new Captured { ExitCode = proc.ExitCode, StdOut = stdout, StdErr = stderr };
    }

    // Runs a program with structured arguments (no shell metacharacter
    // parsing for native executables) and optionally closes stdin immediately
    // so tools like net.exe cannot hang waiting for interactive prompts.
    public static Captured RunCaptureArgs(
        string exe, IReadOnlyList<string> argv, bool closeStdin = true, Encoding outputEncoding = null)
    {
        ProcessStartInfo psi;
        if (OperatingSystem.IsWindows() &&
            (exe.EndsWith(".bat", StringComparison.OrdinalIgnoreCase) ||
             exe.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase)))
        {
            string joined = string.Join(" ", argv.Select(QuoteForCmd));
            string inner = "\"" + exe + "\"" + (joined.Length > 0 ? " " + joined : "");
            psi = new ProcessStartInfo("cmd.exe", "/c \"" + inner + "\"");
        }
        else
        {
            psi = new ProcessStartInfo(exe);
            foreach (string arg in argv)
                psi.ArgumentList.Add(arg);
        }
        psi.UseShellExecute = false;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        if (outputEncoding != null)
        {
            psi.StandardOutputEncoding = outputEncoding;
            psi.StandardErrorEncoding = outputEncoding;
        }
        psi.RedirectStandardInput = closeStdin;
        psi.CreateNoWindow = true;
        using var proc = Process.Start(psi);
        if (closeStdin)
            proc.StandardInput.Close();
        var errTask = proc.StandardError.ReadToEndAsync();
        string stdout = proc.StandardOutput.ReadToEnd();
        string stderr = errTask.GetAwaiter().GetResult();
        proc.WaitForExit();
        return new Captured { ExitCode = proc.ExitCode, StdOut = stdout, StdErr = stderr };
    }

    static string QuoteForCmd(string s)
    {
        if (string.IsNullOrEmpty(s))
            return "\"\"";
        if (s.IndexOfAny(new[] { ' ', '\t', '"', '&', '|', '<', '>', '^', '(', ')' }) < 0)
            return s;
        return "\"" + s.Replace("\"", "\"\"") + "\"";
    }

    // Batch files are not directly executable: shells run them through
    // cmd.exe, so do the same (Windows only - elsewhere a .bat never runs).
    static ProcessStartInfo BuildPsi(string exe, string args)
    {
        if (OperatingSystem.IsWindows() &&
            (exe.EndsWith(".bat", StringComparison.OrdinalIgnoreCase) ||
             exe.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase)))
        {
            string inner = "\"" + exe + "\"" + (args.Length > 0 ? " " + args : "");
            return new ProcessStartInfo("cmd.exe", "/c \"" + inner + "\"");
        }
        return new ProcessStartInfo(exe, args);
    }

    // Starts an interactive console program (ssh) inheriting this console
    // and waits for it. Returns its exit code; -1 when it could not start.
    public static int RunInherited(string exe, string args)
    {
        try
        {
            var psi = BuildPsi(exe, args);
            psi.UseShellExecute = false;
            using var proc = Process.Start(psi);
            if (proc == null)
                return -1;
            proc.WaitForExit();
            return proc.ExitCode;
        }
        catch
        {
            return -1;
        }
    }

    // Fire-and-forget for GUI programs (mstsc, editors): like Start-Process
    // in the PS version, the terminal returns at once instead of waiting for
    // the window to close. Returns 0 when started, -1 when it could not.
    public static int RunDetached(string exe, string args)
    {
        try
        {
            var psi = BuildPsi(exe, args);
            psi.UseShellExecute = false;
            var proc = Process.Start(psi);
            if (proc == null)
                return -1;
            proc.Dispose();
            return 0;
        }
        catch
        {
            return -1;
        }
    }

    public static bool IsHelp(string text) =>
        text == "help" || text == "-h" || text == "/?" || text == "--help";

    public static bool IsHelpCI(string text) =>
        string.Equals(text, "help", StringComparison.OrdinalIgnoreCase) ||
        text == "-h" || text == "/?" ||
        string.Equals(text, "--help", StringComparison.OrdinalIgnoreCase);
}
