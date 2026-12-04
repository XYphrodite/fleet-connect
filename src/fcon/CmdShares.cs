// `fcon shares` CLI command: list, add, rm, mount, unmount, edit, path, help.
// Shares live in shares.csv alongside pcs.csv; passwords are never stored there.
using System.Text.RegularExpressions;

namespace FleetConnect;

static class CmdShares
{
    public static int InvokeShares(List<string> args)
    {
        if (args.Count == 0)
            return InvokeList();

        string sub = args[0];
        var rest = args.Count > 1 ? args.GetRange(1, args.Count - 1) : new List<string>();

        if (Util.IsHelpCI(sub))
            return InvokeHelp();

        if (Regex.IsMatch(sub, "^(?i)(list|ls|status)$"))
            return rest.Count == 1 && Util.IsHelpCI(rest[0]) ? InvokeHelp() : InvokeList();

        if (Regex.IsMatch(sub, "^(?i)add$"))
            return InvokeAdd(rest);

        if (Regex.IsMatch(sub, "^(?i)(rm|remove|del|delete)$"))
            return InvokeRemove(rest);

        if (Regex.IsMatch(sub, "^(?i)(mount|up|on|connect)$"))
            return InvokeMount(rest);

        if (Regex.IsMatch(sub, "^(?i)(unmount|umount|down|off|disconnect)$"))
            return InvokeUnmount(rest);

        if (Regex.IsMatch(sub, "^(?i)edit$"))
            return InvokeEdit();

        if (Regex.IsMatch(sub, "^(?i)path$"))
            return InvokePath();

        Render.Fail("Unknown shares subcommand '" + sub + "'. Run \"fcon shares --help\".");
        return ExitCodes.Error;
    }

    static int InvokeHelp()
    {
        Console.WriteLine();
        Render.Paint("  fcon shares - manage and mount SMB shares from shares.csv", ConsoleColor.Cyan);
        Console.WriteLine();
        Console.WriteLine("    fcon shares                         list shares and live mount status");
        Console.WriteLine("    fcon shares list                    same as above");
        Console.WriteLine("    fcon shares add                     add a share interactively");
        Console.WriteLine("    fcon shares add <name> <server> <share> [drive] [ro|rw] [--user u] [--note text]");
        Console.WriteLine("    fcon shares add <name> \\\\server\\share [drive] [ro|rw] [--user u]");
        Console.WriteLine("    fcon shares rm <name>               remove a share from shares.csv");
        Console.WriteLine("    fcon shares mount [name...|--all]   mount share(s) (default: all)");
        Console.WriteLine("    fcon shares unmount [name...|Z:|--all]  unmount share(s) (default: all)");
        Console.WriteLine("    fcon shares edit                    open shares.csv in an editor");
        Console.WriteLine("    fcon shares path                    print where shares.csv lives");
        Console.WriteLine();
        Console.WriteLine("  Mount flags:");
        Console.WriteLine("    --all, -a            mount all shares from shares.csv");
        Console.WriteLine("    --drive, -d <X:>     override drive letter (single share)");
        Console.WriteLine("    --user, -u <user>    override SMB username");
        Console.WriteLine("    --pass, -p <pass>    supply password (or set FLEET_CONNECT_SMB_PASS)");
        Console.WriteLine("    --no-save            do not save credentials via cmdkey");
        Console.WriteLine("    --no-persist         mount with /persistent:no");
        Console.WriteLine("    --strict-drive       fail instead of auto-picking another free drive");
        Console.WriteLine("    --force, -f          remount even if already mounted");
        Console.WriteLine("    --dry-run            check port 445 & drive allocation without mounting");
        Console.WriteLine();
        Console.WriteLine("  Unmount flags:");
        Console.WriteLine("    --all, -a            unmount all shares listed in shares.csv");
        Console.WriteLine("    --forget             also delete saved cmdkey credential for the server");
        Console.WriteLine("    --dry-run            show what would be unmounted");
        Console.WriteLine();
        Console.WriteLine("  Config: %LOCALAPPDATA%\\fleet-connect\\shares.csv ($env:FLEET_CONNECT_SHARES_CSV).");
        Console.WriteLine("  Server can be a machine Name from pcs.csv (resolved automatically) or host/IP.");
        Console.WriteLine("  Passwords are NEVER stored in shares.csv; saved via Windows Credential Manager.");
        Console.WriteLine();
        return ExitCodes.Ok;
    }

    // ------------------------------------------------------------------ list

    public static int InvokeList()
    {
        var shares = ShareStore.ReadShareList();
        if (shares.Count == 0)
        {
            Render.Note("No shares yet. Run \"fcon shares add\" or \"fcon shares edit\".");
            Render.Note(ShareStore.GetSharesPath());
            return ExitCodes.NoChoice;
        }

        var pcs = CsvStore.ReadPcList(_ => { });
        var active = SmbClient.GetActiveMappings();

        Console.WriteLine();
        foreach (string line in FormatShareLines(shares, pcs, active))
            Console.WriteLine("  " + line);
        Console.WriteLine();
        return ExitCodes.Ok;
    }

    public static List<string> FormatShareLines(IReadOnlyList<ShareModel> shares,
                                                IReadOnlyList<PcModel> pcs,
                                                IReadOnlyList<NetUseEntry> active)
    {
        int wName = 4, wDrive = 4, wUnc = 8, wUser = 0;
        var rows = new List<(string Mark, string Name, string Drive, string Unc, string Mode, string User, string Note)>();

        foreach (var s in shares)
        {
            string host = ShareStore.ResolveServerHost(s.Server, pcs);
            string unc = ShareStore.BuildUncPath(host, s.Share);
            var hit = SmbClient.FindMappingForShare(active, host, s.Server, s.Share);

            string mark = hit == null ? ". " : hit.Healthy ? "* " : "! ";
            string driveCol;
            if (hit != null && !string.IsNullOrEmpty(hit.Drive))
            {
                if (s.Drive != "" && !string.Equals(hit.Drive, s.Drive, StringComparison.OrdinalIgnoreCase))
                    driveCol = hit.Drive + " (" + s.Drive + ")";
                else
                    driveCol = hit.Drive;
            }
            else
            {
                driveCol = s.Drive != "" ? s.Drive : "auto";
            }

            string displayUnc = !string.Equals(host, s.Server, StringComparison.OrdinalIgnoreCase)
                ? s.Server + " (" + unc + ")"
                : unc;

            wName = Math.Max(wName, s.Name.Length);
            wDrive = Math.Max(wDrive, driveCol.Length);
            wUnc = Math.Max(wUnc, displayUnc.Length);
            wUser = Math.Max(wUser, s.User.Length);

            rows.Add((mark, s.Name, driveCol, displayUnc, ShareModes.ToName(s.Mode), s.User, s.Note));
        }

        wName = Math.Min(wName, 20);
        wDrive = Math.Min(wDrive, 12);
        wUnc = Math.Min(wUnc, 52);
        wUser = Math.Min(wUser, 18);

        var lines = new List<string>();
        foreach (var r in rows)
        {
            var tail = new List<string> { r.Mode.PadRight(2) };
            if (wUser > 0)
                tail.Add(r.User.PadRight(wUser));
            if (r.Note != "")
                tail.Add(r.Note);
            lines.Add((r.Mark + r.Name.PadRight(wName) + "  " +
                       r.Drive.PadRight(wDrive) + "  " +
                       r.Unc.PadRight(wUnc) + "  " +
                       string.Join("  ", tail)).TrimEnd());
        }
        return lines;
    }

    // ------------------------------------------------------------------ add

    public static int InvokeAdd(List<string> args)
    {
        if (args.Count == 1 && Util.IsHelpCI(args[0]))
            return InvokeHelp();

        string name = null, server = null, shareName = null;
        string drive = null, user = null, modeText = null, note = null;
        var positional = new List<string>();

        for (int i = 0; i < args.Count; i++)
        {
            string a = args[i];
            string low = a.ToLowerInvariant();
            if (low == "--server" || low == "-s" || low == "--host")
            {
                if (i + 1 >= args.Count) { Render.Fail("Missing value for " + a); return ExitCodes.Error; }
                server = args[++i];
                continue;
            }
            if (low == "--share")
            {
                if (i + 1 >= args.Count) { Render.Fail("Missing value for " + a); return ExitCodes.Error; }
                shareName = args[++i];
                continue;
            }
            if (low == "--unc")
            {
                if (i + 1 >= args.Count) { Render.Fail("Missing value for " + a); return ExitCodes.Error; }
                string rawUnc = args[++i];
                if (!ShareStore.TryParseUnc(rawUnc, out string uSrv, out string uSh))
                {
                    Render.Fail("Invalid UNC path '" + rawUnc + "'. Expected \\\\server\\share.");
                    return ExitCodes.Error;
                }
                server = uSrv;
                shareName = uSh;
                continue;
            }
            if (low == "--drive" || low == "-d")
            {
                if (i + 1 >= args.Count) { Render.Fail("Missing value for " + a); return ExitCodes.Error; }
                drive = args[++i];
                continue;
            }
            if (low == "--user" || low == "-u")
            {
                if (i + 1 >= args.Count) { Render.Fail("Missing value for " + a); return ExitCodes.Error; }
                user = args[++i];
                continue;
            }
            if (low == "--mode" || low == "-m")
            {
                if (i + 1 >= args.Count) { Render.Fail("Missing value for " + a); return ExitCodes.Error; }
                modeText = args[++i];
                continue;
            }
            if (low == "--note" || low == "-n")
            {
                if (i + 1 >= args.Count) { Render.Fail("Missing value for " + a); return ExitCodes.Error; }
                note = args[++i];
                continue;
            }
            positional.Add(a);
        }

        // Positional parsing:
        //   <name> \\server\share [drive] [ro|rw]
        //   <name> <server> <share> [drive] [ro|rw]
        int pIdx = 0;
        if (name == null && pIdx < positional.Count)
            name = positional[pIdx++];

        if (server == null && shareName == null && pIdx < positional.Count &&
            ShareStore.TryParseUnc(positional[pIdx], out string uncServer, out string uncShare))
        {
            server = uncServer;
            shareName = uncShare;
            pIdx++;
        }
        else
        {
            if (server == null && pIdx < positional.Count)
                server = positional[pIdx++];
            if (shareName == null && pIdx < positional.Count)
                shareName = positional[pIdx++];
        }

        while (pIdx < positional.Count)
        {
            string tok = positional[pIdx++];
            if (modeText == null && ShareModes.LooksLikeMode(tok))
                modeText = tok;
            else if (drive == null && (ShareStore.LooksLikeDriveArg(tok) || (tok.Length == 1 && char.IsLetter(tok[0]))))
                drive = tok;
            else if (user == null)
                user = tok;
            else if (note == null)
                note = tok;
            else
                note = note + " " + tok;
        }

        bool interactive = Picker.Interactive();
        bool pureInteractive = interactive && args.Count == 0;

        if (string.IsNullOrWhiteSpace(name))
        {
            if (!interactive)
            {
                Render.Fail("Name is required. Usage: fcon shares add <name> <server> <share> [drive] [ro|rw]");
                return ExitCodes.Error;
            }
            Console.Write("  Name (short, e.g. media): ");
            name = (Console.ReadLine() ?? "").Trim();
            if (name == "") { Render.Note("Cancelled."); return ExitCodes.NoChoice; }
        }
        if (string.IsNullOrWhiteSpace(server))
        {
            if (!interactive)
            {
                Render.Fail("Server is required. Usage: fcon shares add <name> <server> <share>");
                return ExitCodes.Error;
            }
            Console.Write("  Server (machine name from pcs.csv or host/IP, or \\\\server\\share): ");
            string ans = (Console.ReadLine() ?? "").Trim();
            if (ans == "") { Render.Note("Cancelled."); return ExitCodes.NoChoice; }
            if (ShareStore.TryParseUnc(ans, out string uSrv, out string uSh))
            {
                server = uSrv;
                shareName ??= uSh;
            }
            else
            {
                server = ans;
            }
        }
        if (string.IsNullOrWhiteSpace(shareName))
        {
            if (!interactive)
            {
                Render.Fail("Share name is required. Usage: fcon shares add <name> <server> <share>");
                return ExitCodes.Error;
            }
            Console.Write("  Share name (e.g. Media): ");
            shareName = (Console.ReadLine() ?? "").Trim();
            if (shareName == "") { Render.Note("Cancelled."); return ExitCodes.NoChoice; }
        }

        if (drive == null && pureInteractive)
        {
            Console.Write("  Drive letter (e.g. M:, empty = auto): ");
            drive = (Console.ReadLine() ?? "").Trim();
        }
        if (user == null && pureInteractive)
        {
            Console.Write("  SMB user (empty = current Windows user): ");
            user = (Console.ReadLine() ?? "").Trim();
        }
        if (modeText == null && pureInteractive)
        {
            Console.Write("  Mode [ro/rw, default ro]: ");
            string ans = (Console.ReadLine() ?? "").Trim();
            if (ans != "") modeText = ans;
        }
        if (note == null && pureInteractive)
        {
            Console.Write("  Note (empty = none): ");
            note = (Console.ReadLine() ?? "").Trim();
        }

        string normDrive;
        ShareMode mode;
        try
        {
            normDrive = ShareStore.NormalizeDrive(drive ?? "");
            mode = ShareModes.Parse(modeText);
        }
        catch (Exception ex)
        {
            Render.Fail(ex.Message);
            return ExitCodes.Error;
        }

        string normServer = ShareStore.NormalizeServer(server);
        string normShare = ShareStore.NormalizeShareName(shareName);

        var existing = ShareStore.ReadShareList();
        if (existing.Any(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            Render.Fail("A share named '" + name + "' already exists.");
            return ExitCodes.Error;
        }

        existing.Add(new ShareModel
        {
            Name = name.Trim(),
            Server = normServer,
            Share = normShare,
            Drive = normDrive,
            User = (user ?? "").Trim(),
            Mode = mode,
            Note = (note ?? "").Trim(),
        });
        ShareStore.WriteShareList(existing);

        Console.WriteLine();
        Render.Paint("  Added share " + name.Trim() + "  " +
                     ShareStore.BuildUncPath(normServer, normShare) +
                     "  " + (normDrive != "" ? normDrive : "auto") +
                     "  " + ShareModes.ToName(mode), ConsoleColor.Green);
        if (!string.IsNullOrWhiteSpace(user))
            Render.Note("  user: " + user.Trim());
        Render.Note("  list: " + ShareStore.GetSharesPath());
        Console.WriteLine();
        return ExitCodes.Ok;
    }

    // ------------------------------------------------------------------ rm

    public static int InvokeRemove(List<string> args)
    {
        if (args.Count == 0 || (args.Count == 1 && Util.IsHelpCI(args[0])))
        {
            Render.Fail("Share name is required. Usage: fcon shares rm <name>");
            return args.Count == 1 && Util.IsHelpCI(args[0]) ? ExitCodes.Ok : ExitCodes.Error;
        }

        var existing = ShareStore.ReadShareList();
        int removedCount = 0;
        foreach (string want in args)
        {
            int idx = existing.FindIndex(s => string.Equals(s.Name, want, StringComparison.OrdinalIgnoreCase));
            if (idx < 0)
            {
                Render.Fail("No share named '" + want + "'.");
                return ExitCodes.NoChoice;
            }
            existing.RemoveAt(idx);
            removedCount++;
        }

        ShareStore.WriteShareList(existing);
        Console.WriteLine();
        Render.Paint("  Removed " + removedCount + " share(s) from " + ShareStore.GetSharesPath(), ConsoleColor.Yellow);
        Console.WriteLine();
        return ExitCodes.Ok;
    }

    // ------------------------------------------------------------------ mount

    public static int InvokeMount(List<string> args)
    {
        if (args.Count == 1 && Util.IsHelpCI(args[0]))
            return InvokeHelp();

        var opts = new MountOptions();
        bool wantAll = false;
        var wants = new List<string>();

        for (int i = 0; i < args.Count; i++)
        {
            string a = args[i];
            string low = a.ToLowerInvariant();
            if (low == "--all" || low == "-a") { wantAll = true; continue; }
            if (low == "--no-save" || low == "--nosave") { opts.NoSave = true; continue; }
            if (low == "--no-persist" || low == "--nopersist" || low == "--temp") { opts.NoPersist = true; continue; }
            if (low == "--strict-drive" || low == "--strict") { opts.StrictDrive = true; continue; }
            if (low == "--force" || low == "-f") { opts.Force = true; continue; }
            if (low == "--dry-run" || low == "-n") { opts.DryRun = true; continue; }
            if (low == "--drive" || low == "-d")
            {
                if (i + 1 >= args.Count) { Render.Fail("Missing value for " + a); return ExitCodes.Error; }
                opts.OverrideDrive = args[++i];
                continue;
            }
            if (low == "--user" || low == "-u")
            {
                if (i + 1 >= args.Count) { Render.Fail("Missing value for " + a); return ExitCodes.Error; }
                opts.OverrideUser = args[++i];
                continue;
            }
            if (low == "--pass" || low == "--password" || low == "-p")
            {
                if (i + 1 >= args.Count) { Render.Fail("Missing value for " + a); return ExitCodes.Error; }
                opts.ExplicitPassword = args[++i];
                continue;
            }
            wants.Add(a);
        }

        var allShares = ShareStore.ReadShareList();
        if (allShares.Count == 0)
        {
            Render.Fail("No shares configured yet.");
            Render.Note("Run \"fcon shares add\" or \"fcon shares edit\" (" + ShareStore.GetSharesPath() + ").");
            return ExitCodes.NoChoice;
        }

        List<ShareModel> targets;
        if (wantAll || wants.Count == 0)
        {
            targets = allShares;
        }
        else
        {
            targets = ResolveShareTargets(allShares, wants, out string err);
            if (targets == null)
            {
                Render.Fail(err);
                return ExitCodes.NoChoice;
            }
        }

        if (!string.IsNullOrWhiteSpace(opts.OverrideDrive) && targets.Count > 1)
        {
            Render.Fail("--drive can only be used when mounting a single share.");
            return ExitCodes.Error;
        }

        var pcs = CsvStore.ReadPcList(_ => { });
        var ctx = new MountContext();

        Console.WriteLine();
        if (opts.DryRun)
            Render.Paint("  Dry run - no shares will be mounted", ConsoleColor.Yellow);

        int ok = 0, failed = 0;
        foreach (var share in targets)
        {
            MountResult res = SmbClient.MountShare(share, pcs, opts, ctx);
            if (res.Success)
            {
                ok++;
                string tag = res.DryRun ? "dry-run"
                    : res.AlreadyMounted ? "ok (already mounted)"
                    : "ok";
                ConsoleColor color = res.DryRun ? ConsoleColor.DarkGray : ConsoleColor.Green;
                Render.Paint("  * " + share.Name + " -> " + res.MountedDrive + " (" + res.UncPath + ") [" + tag + "]", color);
                foreach (string note in res.Notes)
                    Render.Note("    " + note);
            }
            else
            {
                failed++;
                Render.Fail("x " + share.Name + " (" + res.UncPath + "): " + res.Message);
                foreach (string note in res.Notes)
                    Render.Note("    " + note);
            }
        }

        Console.WriteLine();
        if (failed > 0)
        {
            Render.Fail(failed + " of " + targets.Count + " share(s) failed.");
            return ExitCodes.Error;
        }
        Render.Paint("  Mounted " + ok + " share(s).", ConsoleColor.Green);
        Console.WriteLine();
        return ExitCodes.Ok;
    }

    // ------------------------------------------------------------------ unmount

    public static int InvokeUnmount(List<string> args)
    {
        if (args.Count == 1 && Util.IsHelpCI(args[0]))
            return InvokeHelp();

        bool wantAll = false;
        bool forget = false;
        bool dryRun = false;
        var wants = new List<string>();

        foreach (string a in args)
        {
            string low = a.ToLowerInvariant();
            if (low == "--all" || low == "-a") { wantAll = true; continue; }
            if (low == "--forget" || low == "--clear-creds") { forget = true; continue; }
            if (low == "--dry-run" || low == "-n") { dryRun = true; continue; }
            wants.Add(a);
        }

        var allShares = ShareStore.ReadShareList();
        var pcs = CsvStore.ReadPcList(_ => { });
        var active = SmbClient.GetActiveMappings();

        // Direct drive letter unmount (e.g. `fcon shares unmount Z:`) works even
        // if that drive is not in shares.csv.
        var directDrives = new List<string>();
        var shareWants = new List<string>();
        foreach (string w in wants)
        {
            if (ShareStore.LooksLikeDriveArg(w))
                directDrives.Add(ShareStore.NormalizeDrive(w));
            else
                shareWants.Add(w);
        }

        var targets = new List<ShareModel>();
        if (wantAll || (wants.Count == 0))
        {
            targets.AddRange(allShares);
        }
        else if (shareWants.Count > 0)
        {
            var resolved = ResolveShareTargets(allShares, shareWants, out string err);
            if (resolved == null)
            {
                Render.Fail(err);
                return ExitCodes.NoChoice;
            }
            targets.AddRange(resolved);
        }

        if (targets.Count == 0 && directDrives.Count == 0)
        {
            Render.Note("No shares to unmount.");
            return ExitCodes.NoChoice;
        }

        Console.WriteLine();
        if (dryRun)
            Render.Paint("  Dry run - no shares will be unmounted", ConsoleColor.Yellow);

        int failed = 0, unmounted = 0;
        var serversToForget = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var share in targets)
        {
            string host = ShareStore.ResolveServerHost(share.Server, pcs);
            if (forget && host != "")
                serversToForget.Add(host);

            var hit = SmbClient.FindMappingForShare(active, host, share.Server, share.Share);
            if (hit == null)
            {
                Render.Note("  - " + share.Name + ": not mounted");
                continue;
            }
            string target = !string.IsNullOrEmpty(hit.Drive) ? hit.Drive : hit.Remote;
            if (dryRun)
            {
                Render.Paint("  - " + share.Name + " (" + target + ") [dry-run]", ConsoleColor.DarkGray);
                unmounted++;
                continue;
            }
            if (SmbClient.UnmountTarget(target, out string err))
            {
                Render.Paint("  - " + share.Name + " (" + target + ") unmounted", ConsoleColor.Green);
                unmounted++;
            }
            else
            {
                Render.Fail("x " + share.Name + " (" + target + "): " + err);
                failed++;
            }
        }

        foreach (string drive in directDrives)
        {
            if (dryRun)
            {
                Render.Paint("  - " + drive + " [dry-run]", ConsoleColor.DarkGray);
                unmounted++;
                continue;
            }
            if (SmbClient.UnmountTarget(drive, out string err))
            {
                Render.Paint("  - " + drive + " unmounted", ConsoleColor.Green);
                unmounted++;
            }
            else
            {
                Render.Fail("x " + drive + ": " + err);
                failed++;
            }
        }

        if (forget && !dryRun)
        {
            foreach (string host in serversToForget)
            {
                if (SmbClient.DeleteCredential(host))
                    Render.Note("  forgot saved credential for " + host);
            }
        }

        Console.WriteLine();
        if (failed > 0)
            return ExitCodes.Error;
        if (unmounted == 0 && !forget)
            Render.Note("Nothing was mounted.");
        return ExitCodes.Ok;
    }

    // ------------------------------------------------------------------ edit / path

    public static int InvokeEdit()
    {
        string path = ShareStore.GetSharesPath();
        if (!File.Exists(path))
            path = ShareStore.NewEmptySharesList();
        string editor = Environment.GetEnvironmentVariable("FLEET_CONNECT_EDITOR");
        if (string.IsNullOrWhiteSpace(editor))
            editor = "notepad.exe";
        return Util.RunDetached(editor, "\"" + path + "\"") < 0
            ? ExitCodes.Error
            : ExitCodes.Ok;
    }

    public static int InvokePath()
    {
        Console.WriteLine(ShareStore.GetSharesPath());
        return ExitCodes.Ok;
    }

    // ------------------------------------------------------------------ helpers

    static List<ShareModel> ResolveShareTargets(List<ShareModel> all, List<string> wants, out string error)
    {
        error = null;
        var targets = new List<ShareModel>();
        foreach (string want in wants)
        {
            var hits = all.Where(s => string.Equals(s.Name, want, StringComparison.OrdinalIgnoreCase)).ToList();
            if (hits.Count == 0)
                hits = all.Where(s => s.Name.StartsWith(want, StringComparison.OrdinalIgnoreCase)).ToList();
            if (hits.Count == 0)
                hits = all.Where(s => string.Equals(s.Share, want, StringComparison.OrdinalIgnoreCase)).ToList();
            if (hits.Count == 0)
            {
                error = "No share matches '" + want + "'.";
                return null;
            }
            if (hits.Count > 1)
            {
                error = "'" + want + "' matches multiple shares: " + string.Join(", ", hits.Select(h => h.Name));
                return null;
            }
            if (!targets.Contains(hits[0]))
                targets.Add(hits[0]);
        }
        return targets;
    }
}
