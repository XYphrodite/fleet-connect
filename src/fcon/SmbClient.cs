// SMB share client: TCP 445 reachability check, locale-independent `net use`
// and `cmdkey` parsing, automatic error-1219 session reset, busy drive-letter
// fallback, and Windows Credential Manager integration. Passwords are NEVER
// written to CSV or printed to stdout/stderr.
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace FleetConnect;

sealed class NetUseEntry
{
    public string Status = "";
    public string Drive = "";
    public string Remote = "";
    public bool Healthy = true;

    public string Host
    {
        get
        {
            if (string.IsNullOrEmpty(Remote) || !Remote.StartsWith("\\\\"))
                return "";
            string body = Remote.Substring(2);
            int sep = body.IndexOf('\\');
            return sep > 0 ? body.Substring(0, sep) : body;
        }
    }

    public string Share
    {
        get
        {
            if (string.IsNullOrEmpty(Remote) || !Remote.StartsWith("\\\\"))
                return "";
            string body = Remote.Substring(2);
            int sep = body.IndexOf('\\');
            if (sep <= 0 || sep + 1 >= body.Length)
                return "";
            return body.Substring(sep + 1).TrimEnd('\\');
        }
    }
}

sealed class MountOptions
{
    public string OverrideDrive;
    public string OverrideUser;
    public string ExplicitPassword;
    public bool NoSave;
    public bool NoPersist;
    public bool StrictDrive;
    public bool Force;
    public bool DryRun;
}

sealed class MountContext
{
    public Dictionary<string, bool> Port445Cache =
        new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> SessionPasswords =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    public HashSet<char> ClaimedDrives = new HashSet<char>();
}

sealed class MountResult
{
    public bool Success;
    public bool AlreadyMounted;
    public bool DryRun;
    public bool UsedFallbackDrive;
    public bool ResetError1219;
    public bool SavedCredential;
    public bool Port445Open = true;
    public string RequestedDrive = "";
    public string MountedDrive = "";
    public string ResolvedHost = "";
    public string UncPath = "";
    public string Message = "";
    public List<string> Notes = new List<string>();
}

static class SmbClient
{
    public const int SmbPort = 445;
    public const int DefaultProbeTimeoutMs = 1500;

    // Test hooks for hermetic cross-platform logic tests.
    internal static Func<string, int, int, bool> PortProbeOverride;
    internal static Func<HashSet<char>> SystemDrivesOverride;
    internal static Func<string, string, string> PasswordPromptOverride;
    internal static Func<string, IReadOnlyList<string>, Captured> RunToolOverride;

    public static void ResetTestHooks()
    {
        PortProbeOverride = null;
        SystemDrivesOverride = null;
        PasswordPromptOverride = null;
        RunToolOverride = null;
    }

    // ------------------------------------------------------------------ tools

    [DllImport("kernel32.dll")]
    static extern uint GetOEMCP();

    // Native Windows networking tools (net.exe, cmdkey.exe) emit localized text in the
    // system OEM code page (e.g. CP866 on Russian Windows) when redirected to a pipe.
    internal static Encoding GetToolOutputEncoding()
    {
        if (!OperatingSystem.IsWindows())
            return null;
        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            int codePage = (int)GetOEMCP();
            if (codePage <= 0)
                codePage = CultureInfo.InstalledUICulture.TextInfo.OEMCodePage;
            return codePage > 0 ? Encoding.GetEncoding(codePage) : null;
        }
        catch
        {
            return null;
        }
    }

    static Captured RunTool(string exeName, IReadOnlyList<string> argv)
    {
        if (RunToolOverride != null)
            return RunToolOverride(exeName, argv);

        string exe = Util.FindExe(exeName);
        if (exe == null)
        {
            string sys32 = Environment.GetFolderPath(Environment.SpecialFolder.System);
            if (!string.IsNullOrEmpty(sys32))
            {
                string candidate = Path.Combine(sys32, exeName);
                if (File.Exists(candidate))
                    exe = candidate;
            }
        }
        if (exe == null)
            return new Captured { ExitCode = -1, StdErr = exeName + " not found on PATH." };
        return Util.RunCaptureArgs(exe, argv, closeStdin: true, outputEncoding: GetToolOutputEncoding());
    }

    // ------------------------------------------------------------------ port 445

    public static bool ProbePort445(string host, MountContext ctx = null, int timeoutMs = DefaultProbeTimeoutMs)
    {
        string h = ShareStore.NormalizeServer(host);
        if (string.IsNullOrWhiteSpace(h))
            return false;
        if (ctx != null && ctx.Port445Cache.TryGetValue(h, out bool cached))
            return cached;

        bool open;
        if (PortProbeOverride != null)
        {
            open = PortProbeOverride(h, SmbPort, timeoutMs);
        }
        else
        {
            open = ProbeTcp(h, SmbPort, timeoutMs);
        }

        if (ctx != null)
            ctx.Port445Cache[h] = open;
        return open;
    }

    static bool ProbeTcp(string host, int port, int timeoutMs)
    {
        try
        {
            using var client = new TcpClient();
            var connectTask = client.ConnectAsync(host, port);
            if (!connectTask.Wait(timeoutMs))
                return false;
            return client.Connected;
        }
        catch
        {
            return false;
        }
    }

    // ------------------------------------------------------------------ net use parsing

    static readonly string[] KnownProviders =
    {
        "Microsoft Windows Network",
        "Сеть Microsoft Windows",
        "Web Client Network",
        "Сеть веб-клиента",
        "NFS Network",
    };

    public static List<NetUseEntry> GetActiveMappings()
    {
        var run = RunTool("net.exe", new[] { "use" });
        if (run.ExitCode != 0 && string.IsNullOrWhiteSpace(run.StdOut))
            return new List<NetUseEntry>();
        return ParseNetUseOutput(run.StdOut ?? "");
    }

    public static List<NetUseEntry> ParseNetUseOutput(string output)
    {
        var entries = new List<NetUseEntry>();
        if (string.IsNullOrWhiteSpace(output))
            return entries;

        string pendingStatus = null;
        string pendingDrive = null;

        string[] lines = output.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        foreach (string rawLine in lines)
        {
            string line = rawLine.TrimEnd();
            if (string.IsNullOrWhiteSpace(line))
            {
                pendingStatus = null;
                pendingDrive = null;
                continue;
            }
            string trimmed = line.Trim();
            if (trimmed.StartsWith("---", StringComparison.Ordinal))
            {
                pendingStatus = null;
                pendingDrive = null;
                continue;
            }

            int uncIdx = line.IndexOf("\\\\", StringComparison.Ordinal);
            if (uncIdx < 0)
            {
                // Possible wrapped line where status and drive are on this line
                // and `\\server\share` appears on the next line.
                var mWrap = Regex.Match(trimmed, @"^(?:(\S+)\s+)?([A-Za-z]:)$");
                if (mWrap.Success)
                {
                    pendingStatus = mWrap.Groups[1].Success ? mWrap.Groups[1].Value : "";
                    pendingDrive = mWrap.Groups[2].Value.ToUpperInvariant();
                }
                else
                {
                    pendingStatus = null;
                    pendingDrive = null;
                }
                continue;
            }

            string prefix = line.Substring(0, uncIdx).Trim();
            string rest = line.Substring(uncIdx);

            string status = "";
            string drive = "";

            if (prefix == "" && (pendingStatus != null || pendingDrive != null))
            {
                status = pendingStatus ?? "";
                drive = pendingDrive ?? "";
            }
            else if (prefix != "")
            {
                string[] tokens = Regex.Split(prefix, @"\s+");
                if (tokens.Length == 1)
                {
                    if (ShareStore.LooksLikeDriveArg(tokens[0]))
                        drive = tokens[0].ToUpperInvariant();
                    else
                        status = tokens[0];
                }
                else
                {
                    string last = tokens[tokens.Length - 1];
                    if (ShareStore.LooksLikeDriveArg(last))
                    {
                        drive = last.ToUpperInvariant();
                        status = string.Join(" ", tokens, 0, tokens.Length - 1);
                    }
                    else
                    {
                        status = prefix;
                    }
                }
            }

            pendingStatus = null;
            pendingDrive = null;

            string remote = ExtractRemoteFromRest(rest);
            if (string.IsNullOrEmpty(remote))
                continue;

            entries.Add(new NetUseEntry
            {
                Status = status,
                Drive = drive,
                Remote = remote,
                Healthy = IsStatusHealthy(status),
            });
        }

        return entries;
    }

    static string ExtractRemoteFromRest(string rest)
    {
        string s = rest.TrimEnd();
        foreach (string prov in KnownProviders)
        {
            int idx = s.IndexOf(prov, StringComparison.OrdinalIgnoreCase);
            if (idx > 0)
            {
                s = s.Substring(0, idx).TrimEnd();
                break;
            }
        }
        // Fallback: columns in `net use` are separated by 2+ spaces.
        int twoSpaces = s.IndexOf("  ", StringComparison.Ordinal);
        if (twoSpaces > 0)
            s = s.Substring(0, twoSpaces);

        s = s.Trim().TrimEnd('\\');
        return s.StartsWith("\\\\", StringComparison.Ordinal) ? s : "";
    }

    public static bool IsStatusHealthy(string status)
    {
        if (string.IsNullOrWhiteSpace(status))
            return true;
        string t = status.Trim();
        // Matches both Latin "OK" and Cyrillic "ОК" (or mixed).
        return Regex.IsMatch(t, @"^(?i)[oо][kк]$");
    }

    internal static HashSet<string> BuildHostAliases(string resolvedHost, string aliasServer = null,
                                                     bool includeDnsIps = false)
    {
        var hosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AddHostAndShortLabel(string raw)
        {
            string h = ShareStore.NormalizeServer(raw);
            if (h == "")
                return;
            hosts.Add(h);
            // Match Windows NetBIOS short names (e.g. DESKTOP-IB88ISG for desktop-ib88isg.tail08a9a5.ts.net).
            if (!IPAddress.TryParse(h, out _))
            {
                int dot = h.IndexOf('.');
                if (dot > 0)
                    hosts.Add(h.Substring(0, dot));
            }
        }

        AddHostAndShortLabel(resolvedHost);
        AddHostAndShortLabel(aliasServer);

        if (includeDnsIps && RunToolOverride == null)
        {
            foreach (string h in hosts.ToList())
            {
                if (IPAddress.TryParse(h, out _))
                    continue;
                try
                {
                    foreach (var ip in Dns.GetHostAddresses(h))
                        hosts.Add(ip.ToString());
                }
                catch { }
            }
        }
        return hosts;
    }

    public static NetUseEntry FindMappingForShare(IReadOnlyList<NetUseEntry> mappings,
                                                  string resolvedHost, string aliasServer,
                                                  string shareName)
    {
        if (mappings == null || mappings.Count == 0)
            return null;
        string normShare = ShareStore.NormalizeShareName(shareName);
        if (normShare == "")
            return null;
        var hostAliases = BuildHostAliases(resolvedHost, aliasServer);
        if (hostAliases.Count == 0)
            return null;

        // Prefer a mapped drive letter over a driveless UNC session.
        NetUseEntry drivelessHit = null;
        foreach (var e in mappings)
        {
            bool match = hostAliases.Contains(e.Host) &&
                         string.Equals(e.Share, normShare, StringComparison.OrdinalIgnoreCase);
            if (!match)
                continue;
            if (!string.IsNullOrEmpty(e.Drive))
                return e;
            drivelessHit ??= e;
        }
        return drivelessHit;
    }

    // ------------------------------------------------------------------ drive allocation

    public static HashSet<char> GetBusyDrives(IReadOnlyList<NetUseEntry> mappings = null,
                                              MountContext ctx = null)
    {
        var busy = new HashSet<char>();
        if (SystemDrivesOverride != null)
        {
            foreach (char c in SystemDrivesOverride())
                busy.Add(char.ToUpperInvariant(c));
        }
        else
        {
            try
            {
                foreach (var d in DriveInfo.GetDrives())
                {
                    if (!string.IsNullOrEmpty(d.Name))
                        busy.Add(char.ToUpperInvariant(d.Name[0]));
                }
            }
            catch { }
        }

        if (mappings != null)
        {
            foreach (var m in mappings)
            {
                if (!string.IsNullOrEmpty(m.Drive))
                    busy.Add(char.ToUpperInvariant(m.Drive[0]));
            }
        }

        if (ctx != null)
        {
            foreach (char c in ctx.ClaimedDrives)
                busy.Add(char.ToUpperInvariant(c));
        }

        return busy;
    }

    public static string PickDriveLetter(string preferredDrive, HashSet<char> busyDrives,
                                         bool strictDrive, out bool fellBack, out string error)
    {
        fellBack = false;
        error = null;
        string pref = "";
        if (!string.IsNullOrWhiteSpace(preferredDrive))
            pref = ShareStore.NormalizeDrive(preferredDrive);

        if (pref != "")
        {
            char p = char.ToUpperInvariant(pref[0]);
            if (p == 'A' || p == 'B' || p == 'C')
            {
                if (strictDrive)
                {
                    error = "Drive " + p + ": is reserved.";
                    return null;
                }
                fellBack = true;
            }
            else if (!busyDrives.Contains(p))
            {
                return p + ":";
            }
            else if (strictDrive)
            {
                error = "Drive " + p + ": is already in use.";
                return null;
            }
            else
            {
                fellBack = true;
            }
        }

        for (char c = 'Z'; c >= 'D'; c--)
        {
            if (!busyDrives.Contains(c))
                return c + ":";
        }

        error = "No free drive letters available (D:-Z: are all in use).";
        return null;
    }

    // ------------------------------------------------------------------ error detection

    public static bool IsError1219(Captured run)
    {
        if (run == null || run.ExitCode == 0)
            return false;
        string combined = (run.StdOut ?? "") + "\n" + (run.StdErr ?? "");
        if (Regex.IsMatch(combined, @"(?i)(system\s+error|системная\s+ошибка|error|ошибка)\s+1219\b"))
            return true;
        if (Regex.IsMatch(combined, @"\b1219\b") &&
            Regex.IsMatch(combined, @"(?i)(multiple\s+connections|more\s+than\s+one\s+user|несколько\s+подключений|одним\s+пользователем)"))
            return true;
        return false;
    }

    public static bool IsAuthError(Captured run)
    {
        if (run == null || run.ExitCode == 0)
            return false;
        string combined = (run.StdOut ?? "") + "\n" + (run.StdErr ?? "");
        if (Regex.IsMatch(combined, @"(?i)(system\s+error|системная\s+ошибка|error|ошибка)\s+(5|86|1326|1909)\b"))
            return true;
        if (Regex.IsMatch(combined, @"(?i)(logon\s+failure|access\s+is\s+denied|invalid\s+password|unknown\s+user|неверный\s+пароль|неизвестное\s+имя\s+пользователя|отказано\s+в\s+доступе)"))
            return true;
        return false;
    }

    public static string SummarizeError(Captured run, string secretToRedact = null)
    {
        if (run == null)
            return "command failed";
        string combined = ((run.StdErr ?? "") + "\n" + (run.StdOut ?? "")).Trim();
        if (!string.IsNullOrEmpty(secretToRedact))
            combined = combined.Replace(secretToRedact, "***");
        var lines = combined.Replace("\r\n", "\n").Replace('\r', '\n')
            .Split('\n')
            .Select(l => l.Trim())
            .Where(l => l != "" && !l.StartsWith("More help is available", StringComparison.OrdinalIgnoreCase) &&
                        !l.StartsWith("Для получения дополнительных сведений", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (lines.Count == 0)
            return "exit code " + run.ExitCode;
        return string.Join(" | ", lines.Take(2));
    }

    // ------------------------------------------------------------------ cmdkey

    public static bool HasSavedCredential(string host, string user = null)
    {
        var run = RunTool("cmdkey.exe", new[] { "/list" });
        if (run.ExitCode != 0 || string.IsNullOrWhiteSpace(run.StdOut))
            return false;
        return ParseCmdkeyHasTarget(run.StdOut, host, user);
    }

    public static bool ParseCmdkeyHasTarget(string output, string host, string user = null)
    {
        string targetHost = ShareStore.NormalizeServer(host);
        if (string.IsNullOrWhiteSpace(output) || string.IsNullOrWhiteSpace(targetHost))
            return false;

        // Split into entry blocks on blank lines (locale-independent: works for
        // English "Target:/User:" and Russian "Конечный объект:/Пользователь:").
        var blocks = Regex.Split(output.Replace("\r\n", "\n").Replace('\r', '\n'), @"\n\s*\n");
        string escapedHost = Regex.Escape(targetHost);
        var hostRegex = new Regex(@"(?i)(?:target\s*=|[/:\\])\s*" + escapedHost + @"(?:\s*$|:|\s)");

        foreach (string block in blocks)
        {
            if (!hostRegex.IsMatch(block))
                continue;
            if (string.IsNullOrWhiteSpace(user))
                return true;
            if (BlockMatchesUser(block, user.Trim()))
                return true;
        }
        return false;
    }

    static bool BlockMatchesUser(string block, string user)
    {
        string[] lines = block.Split('\n');
        foreach (string line in lines)
        {
            int colon = line.IndexOf(':');
            if (colon <= 0)
                continue;
            string key = line.Substring(0, colon).Trim();
            // English: "User", Russian: "Пользователь".
            if (!key.Equals("User", StringComparison.OrdinalIgnoreCase) &&
                !key.Equals("Пользователь", StringComparison.OrdinalIgnoreCase))
                continue;
            string val = line.Substring(colon + 1).Trim();
            if (val.Equals(user, StringComparison.OrdinalIgnoreCase))
                return true;
            if (val.EndsWith("\\" + user, StringComparison.OrdinalIgnoreCase))
                return true;
            // If user was given as HOST\user, compare bare username as fallback.
            int slash = user.LastIndexOf('\\');
            if (slash >= 0 && slash + 1 < user.Length)
            {
                string bare = user.Substring(slash + 1);
                if (val.Equals(bare, StringComparison.OrdinalIgnoreCase) ||
                    val.EndsWith("\\" + bare, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        return false;
    }

    public static bool SaveCredential(string host, string user, string password)
    {
        string h = ShareStore.NormalizeServer(host);
        if (string.IsNullOrWhiteSpace(h) || string.IsNullOrWhiteSpace(user))
            return false;
        var run = RunTool("cmdkey.exe", new[]
        {
            "/add:" + h,
            "/user:" + user,
            "/pass:" + (password ?? ""),
        });
        return run.ExitCode == 0;
    }

    public static bool DeleteCredential(string host)
    {
        string h = ShareStore.NormalizeServer(host);
        if (string.IsNullOrWhiteSpace(h))
            return false;
        var run = RunTool("cmdkey.exe", new[] { "/delete:" + h });
        return run.ExitCode == 0;
    }

    // ------------------------------------------------------------------ session reset (1219)

    public static List<string> ResetServerSessions(string resolvedHost, string aliasServer = null)
    {
        var removed = new List<string>();
        var hosts = BuildHostAliases(resolvedHost, aliasServer, includeDnsIps: true);

        var active = GetActiveMappings();
        foreach (var m in active)
        {
            if (string.IsNullOrEmpty(m.Host) || !hosts.Contains(m.Host))
                continue;
            string target = !string.IsNullOrEmpty(m.Drive) ? m.Drive : m.Remote;
            var del = RunTool("net.exe", new[] { "use", target, "/delete", "/y" });
            if (del.ExitCode == 0)
                removed.Add(target);
        }

        // Always flush IPC$ on the target host(s) as well, since Windows holds
        // hidden SMB sessions there that trigger error 1219.
        foreach (string h in hosts)
        {
            string ipc = "\\\\" + h + "\\IPC$";
            var del = RunTool("net.exe", new[] { "use", ipc, "/delete", "/y" });
            if (del.ExitCode == 0 && !removed.Contains(ipc, StringComparer.OrdinalIgnoreCase))
                removed.Add(ipc);
        }

        return removed;
    }

    // ------------------------------------------------------------------ password prompt

    public static string PromptPassword(string user, string host)
    {
        if (PasswordPromptOverride != null)
            return PasswordPromptOverride(user, host);
        if (!Picker.Interactive())
            return null;

        Console.Write("  Password for " + user + "@" + host + ": ");
        var sb = new StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter)
            {
                Console.WriteLine();
                return sb.ToString();
            }
            if (key.Key == ConsoleKey.Escape)
            {
                Console.WriteLine();
                return null;
            }
            if (key.Key == ConsoleKey.Backspace)
            {
                if (sb.Length > 0)
                {
                    sb.Length--;
                    Console.Write("\b \b");
                }
                continue;
            }
            if (!char.IsControl(key.KeyChar))
            {
                sb.Append(key.KeyChar);
                Console.Write('*');
            }
        }
    }

    // ------------------------------------------------------------------ mount / unmount

    public static MountResult MountShare(ShareModel share, IReadOnlyList<PcModel> pcs,
                                         MountOptions opts, MountContext ctx)
    {
        opts ??= new MountOptions();
        ctx ??= new MountContext();

        string resolvedHost = ShareStore.ResolveServerHost(share.Server, pcs);
        string unc = ShareStore.BuildUncPath(resolvedHost, share.Share);
        string requestedDrive = !string.IsNullOrWhiteSpace(opts.OverrideDrive)
            ? ShareStore.NormalizeDrive(opts.OverrideDrive)
            : share.Drive;

        var result = new MountResult
        {
            ResolvedHost = resolvedHost,
            UncPath = unc,
            RequestedDrive = requestedDrive,
        };

        var active = GetActiveMappings();
        var existing = FindMappingForShare(active, resolvedHost, share.Server, share.Share);

        if (existing != null && !string.IsNullOrEmpty(existing.Drive))
        {
            bool driveMatches = requestedDrive == "" ||
                                string.Equals(existing.Drive, requestedDrive, StringComparison.OrdinalIgnoreCase);
            if (existing.Healthy && !opts.Force && (driveMatches || string.IsNullOrWhiteSpace(opts.OverrideDrive)))
            {
                result.Success = true;
                result.AlreadyMounted = true;
                result.MountedDrive = existing.Drive;
                result.Message = "already mounted at " + existing.Drive;
                ctx.ClaimedDrives.Add(char.ToUpperInvariant(existing.Drive[0]));
                return result;
            }

            if (!opts.DryRun)
            {
                string reason = !existing.Healthy ? "stale (" + existing.Status + ")" : "remount";
                result.Notes.Add("removing " + existing.Drive + " (" + reason + ")");
                RunTool("net.exe", new[] { "use", existing.Drive, "/delete", "/y" });
                active = GetActiveMappings();
            }
        }

        // Check TCP 445 before invoking `net use` (avoids 20s+ Windows SMB hang).
        bool portOpen = ProbePort445(resolvedHost, ctx);
        result.Port445Open = portOpen;
        if (!portOpen)
        {
            result.Success = false;
            result.Message = "port 445 unreachable on " + resolvedHost +
                             " (offline, Tailscale down, or SMB firewall blocked)";
            if (!opts.DryRun)
                return result;
        }

        var busy = GetBusyDrives(active, ctx);
        // If we are doing a dry-run --force on an existing mapping, consider its drive free.
        if (opts.DryRun && existing != null && !string.IsNullOrEmpty(existing.Drive) &&
            (opts.Force || !existing.Healthy))
        {
            busy.Remove(char.ToUpperInvariant(existing.Drive[0]));
        }

        string chosenDrive = PickDriveLetter(requestedDrive, busy, opts.StrictDrive,
            out bool fellBack, out string driveErr);
        if (chosenDrive == null)
        {
            result.Success = false;
            result.Message = driveErr;
            return result;
        }

        result.MountedDrive = chosenDrive;
        result.UsedFallbackDrive = fellBack;
        if (fellBack && requestedDrive != "")
            result.Notes.Add(requestedDrive + " busy -> using " + chosenDrive);

        if (opts.DryRun)
        {
            result.DryRun = true;
            result.Success = portOpen;
            if (portOpen)
                result.Message = "dry-run " + chosenDrive + " -> " + unc;
            ctx.ClaimedDrives.Add(char.ToUpperInvariant(chosenDrive[0]));
            return result;
        }

        string effectiveUser = !string.IsNullOrWhiteSpace(opts.OverrideUser)
            ? opts.OverrideUser.Trim()
            : share.User.Trim();

        string persistFlag = "/persistent:" + (opts.NoPersist ? "no" : "yes");
        string credKey = resolvedHost + "|" + effectiveUser;

        string password = null;
        bool usingSavedCmdkey = false;

        if (effectiveUser != "")
        {
            if (opts.ExplicitPassword != null)
            {
                password = opts.ExplicitPassword;
            }
            else
            {
                string envPass = Environment.GetEnvironmentVariable("FLEET_CONNECT_SMB_PASS");
                if (string.IsNullOrEmpty(envPass))
                    envPass = Environment.GetEnvironmentVariable("FCON_SMB_PASS");
                if (!string.IsNullOrEmpty(envPass))
                    password = envPass;
            }

            if (password == null && ctx.SessionPasswords.TryGetValue(credKey, out string cachedPass))
                password = cachedPass;

            if (password == null)
            {
                if (HasSavedCredential(resolvedHost, effectiveUser))
                {
                    usingSavedCmdkey = true;
                }
                else
                {
                    password = PromptPassword(effectiveUser, resolvedHost);
                    if (password == null)
                    {
                        result.Success = false;
                        result.Message = "no saved credential for " + effectiveUser + "@" + resolvedHost +
                                         " (run interactively, pass --pass, or set FLEET_CONNECT_SMB_PASS)";
                        return result;
                    }
                }
            }
        }

        Captured MountWithReset(string activePassword, bool useSavedCred)
        {
            Captured attempt = InvokeNetUseMount(chosenDrive, unc, effectiveUser, activePassword, useSavedCred, persistFlag);
            // Handle Windows error 1219 (conflicting credentials/sessions on same server).
            if (IsError1219(attempt))
            {
                var cleared = ResetServerSessions(resolvedHost, share.Server);
                result.ResetError1219 = true;
                result.Notes.Add("error 1219: reset session(s) on " + resolvedHost +
                                 (cleared.Count > 0 ? " (" + string.Join(", ", cleared) + ")" : ""));
                attempt = InvokeNetUseMount(chosenDrive, unc, effectiveUser, activePassword, useSavedCred, persistFlag);
            }
            return attempt;
        }

        bool replaceSavedCredential = false;
        Captured run = MountWithReset(password, usingSavedCmdkey);

        // If saved cmdkey credential failed authentication, refresh it interactively.
        if (run.ExitCode != 0 && usingSavedCmdkey && IsAuthError(run))
        {
            string refreshed = PromptPassword(effectiveUser, resolvedHost);
            if (refreshed != null)
            {
                password = refreshed;
                replaceSavedCredential = true;
                run = MountWithReset(password, false);
            }
        }

        if (run.ExitCode == 0)
        {
            if (effectiveUser != "" && password != null)
            {
                // Persist credential only after net use authenticates successfully so a
                // wrong password never poisons Windows Credential Manager.
                if (!opts.NoSave)
                {
                    if (replaceSavedCredential)
                        DeleteCredential(resolvedHost);
                    if (SaveCredential(resolvedHost, effectiveUser, password))
                        result.SavedCredential = true;
                }
                ctx.SessionPasswords[credKey] = password;
            }
            ctx.ClaimedDrives.Add(char.ToUpperInvariant(chosenDrive[0]));
            result.Success = true;
            result.Message = chosenDrive + " -> " + unc;
            return result;
        }

        result.Success = false;
        result.Message = SummarizeError(run, password);
        return result;
    }

    static Captured InvokeNetUseMount(string drive, string unc, string user, string password,
                                      bool usingSavedCmdkey, string persistFlag)
    {
        var argv = new List<string> { "use", drive, unc };
        if (!string.IsNullOrEmpty(user) && !usingSavedCmdkey && password != null)
        {
            argv.Add(password);
            argv.Add("/user:" + user);
        }
        argv.Add(persistFlag);
        return RunTool("net.exe", argv);
    }

    public static bool UnmountTarget(string driveOrRemote, out string error)
    {
        error = null;
        var run = RunTool("net.exe", new[] { "use", driveOrRemote, "/delete", "/y" });
        if (run.ExitCode == 0)
            return true;
        error = SummarizeError(run);
        return false;
    }
}
