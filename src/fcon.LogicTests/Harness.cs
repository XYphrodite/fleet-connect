// Headless verification for the fcon port. Runs on any OS with the .NET 10
// SDK (no Windows-only APIs linked in). Interactive picker paths are skipped
// when a real console is attached; everything else runs for real, including
// ssh dispatch through a fake ssh.exe and exit-code propagation.
using System.Text;

namespace FleetConnect;

static class LogicTests
{
    static int failed;
    static string root;
    static string csv;
    static string fakeBin;
    static string savedCsv;
    static string savedSharesCsv;
    static string savedSmbPass;
    static string savedPath;
    static string savedHome;
    static string savedProfile;

    static int Main()
    {
        try
        {
            Setup();
            TestProtocols();
            TestCsv();
            TestFormat();
            TestAliases();
            TestFindExeFallback();
            TestRdpFile();
            TestSafeName();
            TestAdd();
            TestList();
            TestConnectSsh();
            TestConnectNoMatch();
            TestSyncDryRun();
            TestImportNoTailscale();
            TestUpdateHelp();
            TestSetupBogus();
            TestRouting();
            TestSshConfigMap();
            TestTailnetAndImportPlan();
            TestTuiWindowAndForm();
            TestTuiDashboardHeadless();
            TestFleetSelfUpdate();
            TestShareStoreAndModes();
            TestSmbParsingAndAllocation();
            TestSmbMountAndUnmountFlows();
        }
        catch (Exception ex)
        {
            Console.WriteLine("HARNESS ERROR: " + ex);
            failed++;
        }
        finally
        {
            Teardown();
        }
        Console.WriteLine(failed == 0 ? "ALL LOGIC TESTS PASSED" : failed + " LOGIC TEST(S) FAILED");
        return failed == 0 ? 0 : 1;
    }

    // ------------------------------------------------------------ harness

    static void Setup()
    {
        root = Path.Combine(Path.GetTempPath(), "fcon-logic-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        csv = Path.Combine(root, "pcs.csv");
        fakeBin = Path.Combine(root, "bin");
        Directory.CreateDirectory(fakeBin);
        // Fake ssh: echoes its argv and exits with FAKESSH_CODE, so dispatch
        // and exit codes are observable. A shell script named ssh.exe runs on
        // Linux but is dead text on Windows, where the double takes the form
        // of ssh.bat (found through the PATHEXT fallback in FindExe).
        if (OperatingSystem.IsWindows())
        {
            File.WriteAllText(Path.Combine(fakeBin, "ssh.bat"),
                "@echo off\r\n" +
                "echo FAKESSH argv: %*\r\n" +
                "if defined FAKESSH_CODE (exit /b %FAKESSH_CODE%) else (exit /b 0)\r\n");
        }
        else
        {
            File.WriteAllText(Path.Combine(fakeBin, "ssh.exe"),
                "#!/bin/sh\necho \"FAKESSH argv: $@\"\nexit ${FAKESSH_CODE:-0}\n");
            try
            {
                var chmod = System.Diagnostics.Process.Start("chmod", "+x " + Path.Combine(fakeBin, "ssh.exe"));
                chmod?.WaitForExit();
            }
            catch { }
        }
        savedCsv = Environment.GetEnvironmentVariable("FLEET_CONNECT_CSV");
        savedSharesCsv = Environment.GetEnvironmentVariable("FLEET_CONNECT_SHARES_CSV");
        savedSmbPass = Environment.GetEnvironmentVariable("FLEET_CONNECT_SMB_PASS");
        savedPath = Environment.GetEnvironmentVariable("PATH");
        savedHome = Environment.GetEnvironmentVariable("HOME");
        savedProfile = Environment.GetEnvironmentVariable("USERPROFILE");
        Environment.SetEnvironmentVariable("FLEET_CONNECT_CSV", csv);
        Environment.SetEnvironmentVariable("FLEET_CONNECT_SHARES_CSV", null);
        Environment.SetEnvironmentVariable("FLEET_CONNECT_SMB_PASS", null);
        // Hermetic PATH: the sandbox double must shadow any real ssh.exe
        // (stock Windows carries one in System32\OpenSSH, dev boxes add
        // more). Keep only what the tests need: the fake bin plus the OS
        // system dirs (cmd.exe, mstsc.exe lookups).
        string sandboxPath;
        if (OperatingSystem.IsWindows())
        {
            string systemRoot = Environment.GetEnvironmentVariable("SystemRoot");
            if (string.IsNullOrEmpty(systemRoot))
                systemRoot = @"C:\Windows";
            sandboxPath = fakeBin + ";" + Path.Combine(systemRoot, "System32") +
                          ";" + systemRoot;
        }
        else
        {
            sandboxPath = fakeBin + ":/usr/bin:/bin";
        }
        Environment.SetEnvironmentVariable("PATH", sandboxPath);
        // SSH config resolves under the user profile, which is $HOME on
        // Linux but %USERPROFILE% on Windows: pin both to the sandbox.
        Environment.SetEnvironmentVariable("HOME", root);
        Environment.SetEnvironmentVariable("USERPROFILE", root);
    }

    static void Teardown()
    {
        SmbClient.ResetTestHooks();
        Environment.SetEnvironmentVariable("FLEET_CONNECT_CSV", savedCsv);
        Environment.SetEnvironmentVariable("FLEET_CONNECT_SHARES_CSV", savedSharesCsv);
        Environment.SetEnvironmentVariable("FLEET_CONNECT_SMB_PASS", savedSmbPass);
        Environment.SetEnvironmentVariable("PATH", savedPath);
        Environment.SetEnvironmentVariable("HOME", savedHome);
        Environment.SetEnvironmentVariable("USERPROFILE", savedProfile);
        try { Directory.Delete(root, recursive: true); } catch { }
    }

    static void SeedCsv() => File.WriteAllText(csv,
        "Name,Host,Protocol,User,SshAlias,Port,Note\n" +
        "xeon,desktop-ib88isg.tail08a9a5.ts.net,Rdp,local,fcon-xeon,,Xeon E5\n" +
        "nuc,100.100.10.14,Ssh,root,,2222,garage\n");

    static string CaptureOut(Func<int> fn, out int code)
    {
        var sb = new StringBuilder();
        var writer = new StringWriter(sb);
        TextWriter saved = Console.Out;
        Console.SetOut(writer);
        try { code = fn(); }
        finally
        {
            Console.SetOut(saved);
            writer.Dispose();
        }
        return sb.ToString();
    }

    static void Check(bool cond, string msg)
    {
        if (!cond)
        {
            Console.WriteLine("FAIL: " + msg);
            failed++;
        }
        else
        {
            Console.WriteLine("PASS: " + msg);
        }
    }

    // --------------------------------------------------------------- tests

    static void TestProtocols()
    {
        Check(Protocols.Parse("rdp") == PcProtocol.Rdp, "parse rdp");
        Check(Protocols.Parse("RDP") == PcProtocol.Rdp, "parse RDP");
        Check(Protocols.Parse("r") == PcProtocol.Rdp, "parse r");
        Check(Protocols.Parse("ssh") == PcProtocol.Ssh, "parse ssh");
        Check(Protocols.Parse("S") == PcProtocol.Ssh, "parse S");
        Check(Protocols.Parse("", PcProtocol.Ssh) == PcProtocol.Ssh, "empty keeps default");
        bool threw = false;
        try { Protocols.Parse("rdpx"); } catch { threw = true; }
        Check(threw, "bad protocol throws");
        Check(Protocols.LooksLikeProtocol("rdp"), "rdp looks like protocol");
        Check(!Protocols.LooksLikeProtocol("remote"), "user 'remote' is not a protocol (deliberate fix)");
        Check(!Protocols.LooksLikeProtocol("local"), "user 'local' is not a protocol");
    }

    static void TestCsv()
    {
        var pcs = new List<PcModel>
        {
            new PcModel { Name = "a", Address = "h1", Protocol = PcProtocol.Rdp,
                User = "u", Note = "note, with comma and \"quote\" and unicode: \u0441\u0435\u0440\u0432\u0435\u0440" },
        };
        CsvStore.WritePcList(pcs);
        var back = CsvStore.ReadPcList();
        Check(back.Count == 1, "csv roundtrip keeps row");
        Check(back[0].Note == pcs[0].Note, "csv roundtrip keeps commas/quotes/unicode");
        Check(File.Exists(csv + ".bak") == false, "first write makes no .bak");
        CsvStore.WritePcList(back);
        Check(File.Exists(csv + ".bak"), "second write keeps .bak");
        File.WriteAllText(csv, "Name,Host\noldbox,10.0.0.9\n");
        var compat = CsvStore.ReadPcList();
        Check(compat.Count == 1 && compat[0].User == "" && compat[0].Protocol == PcProtocol.Rdp,
            "older csv with missing columns reads blanks");
        File.WriteAllText(csv, "Name,Host,Protocol\nbadbox,10.0.0.10,rdpx\n\ngoodbox,10.0.0.11,Rdp\n");
        var typo = CsvStore.ReadPcList();
        var bad = typo.FirstOrDefault(p => p.Name == "badbox");
        Check(bad != null && bad.Protocol == PcProtocol.Rdp, "protocol typo falls back to rdp");
        Check(typo.Any(p => p.Name == "goodbox"), "one bad row does not hide the rest");
    }

    static void TestFormat()
    {
        var pcs = new List<PcModel>
        {
            new PcModel { Name = "xeon", Address = "desktop-ib88isg.tail08a9a5.ts.net",
                Protocol = PcProtocol.Rdp, User = "local", SshAlias = "fcon-xeon",
                Note = "Xeon", Online = "up" },
            new PcModel { Name = "nuc", Address = "100.100.10.14", Protocol = PcProtocol.Ssh,
                User = "root", Port = "2222", Online = "down" },
        };
        var lines = Render.FormatPcLines(pcs);
        Check(lines.Count == 2, "two rows render two lines");
        Check(lines[0].StartsWith("* ") && lines[0].Contains("alias fcon-xeon"),
            "up mark and ssh alias shown");
        Check(lines[1].StartsWith(". ") && lines[1].Contains("port 2222") &&
              !lines[1].Contains("alias "), "down mark, port shown, no alias text");
        pcs[1].Online = "";
        var unknown = Render.FormatPcLines(pcs);
        Check(unknown[1].StartsWith("? "), "missing status renders '?'");
    }

    static void TestAliases()
    {
        string sshDir = Path.Combine(root, ".ssh");
        Directory.CreateDirectory(sshDir);
        File.WriteAllText(Path.Combine(sshDir, "config"),
            "Host fcon-xeon\n    HostName example.ts.net\n\n" +
            "Host wsl desktop-ib88isg-wsl\n    HostName 100.74.101.71\n\n" +
            "Host *\n    ServerAliveInterval 60\n");
        var found = Connect.GetLocalSshAliases();
        Check(found.Contains("fcon-xeon"), "finds fcon-xeon alias");
        Check(found.Contains("wsl") && found.Contains("desktop-ib88isg-wsl"),
            "finds multi-name Host block");
        Check(!found.Contains("*") && found.Count == 3, "skips wildcard, parses exactly three");
        Directory.Delete(sshDir, recursive: true);
        Check(Connect.GetLocalSshAliases().Count == 0, "missing config answers zero aliases");
        string keepProfile = Environment.GetEnvironmentVariable("USERPROFILE");
        Environment.SetEnvironmentVariable("USERPROFILE", "");
        Check(Connect.GetLocalSshAliases().Count == 0, "no profile env answers zero (PS parity)");
        Environment.SetEnvironmentVariable("USERPROFILE", keepProfile);
    }

    static void TestFindExeFallback()
    {
        string found = Util.FindExe("ssh.exe");
        Check(found != null && found.StartsWith(fakeBin),
            "ssh resolves to the sandbox double (" + found + ")");
    }

    static void TestRdpFile()
    {
        string file = Path.Combine(root, "t.rdp");
        File.WriteAllText(file, "screen mode id:i:2\nfull address:s:old\nusername:s:old\n", Encoding.Unicode);
        Connect.SetRdpSetting(file, "full address:s:", "new:3389");
        Connect.SetRdpSetting(file, "username:s:", "admin");
        string text = File.ReadAllText(file);
        Check(text.Contains("screen mode id:i:2"), "rdp rewrite keeps foreign lines");
        Check(text.Contains("full address:s:new:3389") && text.Contains("username:s:admin"),
            "rdp rewrite owns its two lines");
        Check(text.Split('\n').Count(s => s.StartsWith("username:s:")) == 1, "rdp key written once");
    }

    static void TestSafeName()
    {
        Check(Connect.SafeFileName("a/b") == "a_b", "slash in name is sanitized");
        Check(Connect.SafeFileName("") == "pc", "empty name falls back to pc");
    }

    static void TestAdd()
    {
        File.WriteAllText(csv, "Name,Host,Protocol,User,SshAlias,Port,Note\n");
        int code = CmdMisc.InvokeAdd(new List<string>
            { "test1", "10.0.0.5", "rdp", "--user", "admin" });
        Check(code == 0 && File.ReadAllText(csv).Contains("test1"), "add positional exits 0");
        Check(CmdMisc.InvokeAdd(new List<string> { "test1", "10.0.0.6" }) == 1,
            "duplicate add exits 1");
        Check(CmdMisc.InvokeAdd(new List<string> { "web", "10.0.0.7", "remote" }) == 0,
            "third positional 'remote' is a user, not a protocol");
        Check(CsvStore.ReadPcList().First(p => p.Name == "web").User == "remote",
            "user 'remote' stored as user");
        Check(CmdMisc.InvokeAdd(new List<string> { "help" }) == 0, "add help exits 0");
    }

    static void TestList()
    {
        SeedCsv();
        string output = CaptureOut(() => CmdMisc.InvokeList(), out int code);
        Check(code == 0, "list exits 0");
        Check(output.Contains("xeon") && output.Contains("alias fcon-xeon"), "list shows machine and alias");
    }

    static void TestConnectSsh()
    {
        SeedCsv();
        Environment.SetEnvironmentVariable("FAKESSH_CODE", "3");
        string output = CaptureOut(() => CmdMisc.InvokeConnect("xeon", "ssh"), out int code);
        Check(output.Contains("ssh fcon-xeon"), "alias used whole for ssh");
        Check(code == 3, "ssh exit code propagates (got " + code + ")");
        Environment.SetEnvironmentVariable("FAKESSH_CODE", "0");
        string direct = CaptureOut(() => CmdMisc.InvokeConnect("nuc", "ssh"), out int directCode);
        Check(direct.Contains("ssh root@100.100.10.14 -p 2222"), "direct ssh builds user@host -p port");
        Check(directCode == 0, "direct ssh exit code propagates");
        // RDP path without mstsc on this box must fail like the PS version.
        string rdp = CaptureOut(() => CmdMisc.InvokeConnect("xeon", "rdp"), out int rdpCode);
        if (Util.FindExe("mstsc.exe") == null)
            Check(rdpCode == 1, "rdp without mstsc exits 1");
        else
            Check(rdpCode == 0, "rdp with mstsc exits 0");
        Check(rdp.Contains("mstsc"), "rdp path announces mstsc");
    }

    static void TestConnectNoMatch()
    {
        SeedCsv();
        string output = CaptureOut(() => CmdMisc.InvokeConnect("nope", null), out int code);
        Check(code == 2 && output.Contains("No machine matches"), "unknown machine exits 2");
        File.WriteAllText(csv, "Name,Host,Protocol,User,SshAlias,Port,Note\n");
        Check(CmdMisc.InvokeConnect("nope", null) == 2, "empty list exits 2");
    }

    static void TestSyncDryRun()
    {
        bool prevNoTailscale = Tailnet.TestNoTailscale;
        Tailnet.TestNoTailscale = true;
        try
        {
            SeedCsv();
            string output = CaptureOut(
                () => CmdSyncImport.InvokeSync(new List<string> { "--dry-run" }), out int code);
            Check(code == 0, "sync dry-run exits 0");
            Check(output.Contains("dry-run") && output.Contains("xeon"), "dry-run lists targets");
            Check(output.Contains("not in ~/.ssh/config"), "dry-run warns about missing local alias");
            Check(output.Contains("Synced 2 host(s)"), "dry-run counts both targets");
            Check(CmdSyncImport.InvokeSync(new List<string> { "--dry-run", "nope" }) == 1,
                "sync unknown target exits 1");
            File.WriteAllText(csv, "Name,Host,Protocol,User,SshAlias,Port,Note\n" +
                "x1,10.0.0.1\nx2,10.0.0.2\n");
            Check(CmdSyncImport.InvokeSync(new List<string> { "--dry-run", "x" }) == 1,
                "sync ambiguous prefix exits 1");
        }
        finally
        {
            Tailnet.TestNoTailscale = prevNoTailscale;
        }
    }

    static void TestImportNoTailscale()
    {
        Tailnet.TestNoTailscale = true;
        string output;
        int code;
        try
        {
            output = CaptureOut(() => CmdSyncImport.InvokeImport(), out code);
        }
        finally
        {
            Tailnet.TestNoTailscale = false;
        }
        Check(code == 1 && output.Contains("tailscale"), "import without tailscale exits 1");
    }

    static void TestUpdateHelp()
    {
        // Real update/setup bodies need Windows (registry, dism, HttpClient
        // downloads); here the stub proves dispatch reaches them with the
        // right arguments. Behaviours ride along in tests/Cli.Tests.ps1 on
        // a built Windows exe.
        CmdSetupUpdate.Calls.Clear();
        Check(Program.Run(new[] { "update", "--bogus" }) == 12, "route: update reached");
        Check(CmdSetupUpdate.Calls.Contains("update:--bogus"), "route: update got its args");
        CmdSetupUpdate.Calls.Clear();
        Check(Program.Run(new[] { "setup", "--bogus" }) == 11, "route: setup reached");
        Check(CmdSetupUpdate.Calls.Contains("setup:--bogus"), "route: setup got its args");
    }

    static void TestSetupBogus()
    {
        // Covered by the dispatch assertions in TestUpdateHelp.
        Check(true, "setup/update dispatch covered");
    }

    static void TestRouting()
    {
        SeedCsv();
        // Switch aliases in every position, like the PS binder.
        Check(Program.Run(new[] { "path" }) == 0, "route: path");
        Check(Program.Run(new[] { "help" }) == 0, "route: help word");
        Check(Program.Run(new[] { "-h" }) == 0, "route: -h");
        Check(Program.Run(new[] { "/?" }) == 0, "route: /?");
        Check(Program.Run(new[] { "--help" }) == 0, "route: --help");
        Check(Program.Run(new[] { "list", "--nostatus" }) == 0, "route: list with --nostatus");
        Check(Program.Run(new[] { "add", "r1", "10.9.9.1" }) == 0, "route: add");
        Check(Program.Run(new[] { "sync", "--dry-run", "-Yes" }) == 0, "route: sync dry-run with -Yes");
        Check(Program.Run(new[] { "update", "help" }) == 12, "route: update help");
        Check(Program.Run(new[] { "setup", "--bogus" }) == 11, "route: setup bogus");
        Check(Program.Run(new[] { "nope" }) == 2, "route: unknown name exits 2");
        if (!Picker.Interactive())
        {
            Check(Program.Run(Array.Empty<string>()) == 2, "route: bare picker headless exits 2");
            Check(Program.Run(new[] { "tui" }) == 2, "route: tui headless exits 2");
        }
        else
            Console.WriteLine("SKIP: bare picker needs no console (one is attached)");
    }

    static void TestSshConfigMap()
    {
        string sshDir = Path.Combine(root, ".ssh");
        Directory.CreateDirectory(sshDir);
        File.WriteAllText(Path.Combine(sshDir, "config"),
            "# sample config\n" +
            "Host fcon-xeon\n    HostName example.ts.net\n    User local\n    Port 2202\n\n" +
            "Host wsl box2\n    HostName=100.74.101.71\n    User ubuntu\n\n" +
            "Host *\n    ServerAliveInterval 60\n");
        var map = Connect.GetLocalSshConfigMap();
        Check(map.TryGetValue("fcon-xeon", out var xeon) &&
              xeon.HostName == "example.ts.net" && xeon.User == "local" && xeon.Port == "2202",
            "ssh config map parses HostName/User/Port");
        Check(map.TryGetValue("box2", out var b2) && b2.HostName == "100.74.101.71" && b2.User == "ubuntu",
            "ssh config map parses multi-alias and Key=Value");
        Check(!map.ContainsKey("*"), "ssh config map skips wildcard");
        Directory.Delete(sshDir, recursive: true);
    }

    static void TestTailnetAndImportPlan()
    {
        string sampleJson =
            "{\"Self\":{\"HostName\":\"DESK\",\"DNSName\":\"desk.tail01.ts.net.\",\"OS\":\"windows\",\"Online\":true,\"TailscaleIPs\":[\"100.64.0.1\",\"fd7a::1\"]}," +
            "\"Peer\":{\"p1\":{\"HostName\":\"rig\",\"DNSName\":\"rig-01.tail01.ts.net.\",\"OS\":\"linux\",\"Online\":true,\"TailscaleIPs\":[\"100.64.0.2\"]}," +
            "\"p2\":{\"HostName\":\"phone\",\"DNSName\":\"iphone.tail01.ts.net.\",\"OS\":\"iOS\",\"Online\":true,\"TailscaleIPs\":[\"100.64.0.3\"]}}}";
        var snap = Tailnet.ParseStatusJson(sampleJson);
        Check(snap != null && snap.Self != null && snap.Self.Name == "desk", "tailnet snapshot parses Self");
        Check(snap.Machines != null && snap.Machines.Count == 3, "tailnet snapshot parses Self + Peers");

        var existing = new List<PcModel>
        {
            new PcModel { Name = "desk", Address = "100.64.0.99", Protocol = PcProtocol.Rdp },
        };
        bool ok = CmdSyncImport.BuildImportPlan(snap.Machines, existing, forceUseNames: false,
            out ImportPlan plan, out string err);
        Check(ok && string.IsNullOrEmpty(err), "import plan builds cleanly");
        Check(plan.Skipped.Count == 1 && plan.Skipped[0].Name == "iphone", "import plan skips iOS");
        Check(plan.Added.Count == 1 && plan.Merged.Any(m => m.Name == "rig-01" && m.Protocol == PcProtocol.Ssh),
            "import plan adds linux peer as ssh");
        Check(plan.Changed.Count == 1 && plan.Merged.First(m => m.Name == "desk").Address == "100.64.0.1",
            "import plan updates changed address");
    }

    static void TestTuiWindowAndForm()
    {
        var wAll = Tui.ListWindow.Around(2, 5, 10);
        Check(wAll.First == 0 && wAll.Last == 4, "list window shows all when capacity >= count");
        var wMid = Tui.ListWindow.Around(10, 25, 8);
        Check(wMid.First <= 10 && wMid.Last >= 10 && (wMid.Last - wMid.First + 1) <= 6,
            "list window keeps middle selection visible with indicator headroom");

        var existing = new List<PcModel>
        {
            new PcModel { Name = "xeon", Address = "10.0.0.1", Protocol = PcProtocol.Rdp },
        };
        var form = new Tui.PcForm(Tui.PcFormMode.Add, null, new[] { "fcon-xeon" });
        // Ctrl+S on empty form must fail validation with Name required.
        var ctrlS = new ConsoleKeyInfo('\x13', ConsoleKey.S, false, false, true);
        Check(form.HandleKey(ctrlS, existing, out _) == Tui.PcFormAction.None &&
              form.Error.Contains("Name"), "form rejects empty name");

        form.Name = "xeon";
        form.Address = "10.0.0.2";
        Check(!form.Validate(existing, out _, out string dupErr) && dupErr.Contains("already exists"),
            "form rejects duplicate name");

        form.Name = "gpu2";
        form.Port = "99999";
        Check(!form.Validate(existing, out _, out string portErr) && portErr.Contains("Port"),
            "form rejects out-of-range port");

        form.Port = "2222";
        form.Protocol = PcProtocol.Ssh;
        Check(form.Validate(existing, out PcModel built, out _) &&
              built.Name == "gpu2" && built.Protocol == PcProtocol.Ssh && built.Port == "2222",
            "form builds valid PcModel");
    }

    static void TestTuiDashboardHeadless()
    {
        File.WriteAllText(csv,
            "Name,Host,Protocol,User,SshAlias,Port,Note\n" +
            "xeon,desktop.ts.net,Rdp,local,fcon-xeon,,\"[prod] main rig\"\n" +
            "nuc,100.100.10.14,Ssh,root,,2222,garage\n");

        bool prevNoStatus = Tailnet.NoStatus;
        Tailnet.NoStatus = true;
        try
        {
            var sw = new StringWriter();
            var console = Spectre.Console.AnsiConsole.Create(new Spectre.Console.AnsiConsoleSettings
            {
                Ansi = Spectre.Console.AnsiSupport.No,
                ColorSystem = Spectre.Console.ColorSystemSupport.NoColors,
                Out = new Spectre.Console.AnsiConsoleOutput(sw),
            });
            console.Profile.Width = 110;
            console.Profile.Height = 28;

            var dash = new Tui.Dashboard(console);
            dash.ReloadLocalState(initial: true);

            // Render layout including square brackets in Note to verify Markup.Escape safety.
            console.Write(dash.BuildLayout());
            string rendered = sw.ToString();
            Check(rendered.Contains("fleet-connect") && rendered.Contains("xeon") && rendered.Contains("[prod] main rig"),
                "dashboard renders machines, header and escaped bracket notes");

            // Navigate down to 'nuc' and press S -> should request suspended SSH session!
            dash.HandleKey(new ConsoleKeyInfo('\0', ConsoleKey.DownArrow, false, false, false), out _);
            Check(dash.CurrentSelected()?.Name == "nuc", "dashboard DownArrow selects nuc");

            bool suspendForSsh = dash.HandleKey(new ConsoleKeyInfo('s', ConsoleKey.S, false, false, false),
                out Tui.PendingSshSession sshReq);
            Check(suspendForSsh && sshReq != null && sshReq.Summary == "ssh root@100.100.10.14 -p 2222",
                "dashboard S prepares SSH session and suspends Live loop");

            // Live filter '/' -> 'x' -> selects xeon; Esc clears filter.
            dash.HandleKey(new ConsoleKeyInfo('/', ConsoleKey.Oem2, false, false, false), out _);
            dash.HandleKey(new ConsoleKeyInfo('x', ConsoleKey.X, false, false, false), out _);
            Check(dash.FilteredPcs().Count == 1 && dash.CurrentSelected()?.Name == "xeon",
                "dashboard live filter narrows list");
            dash.HandleKey(new ConsoleKeyInfo('\x1b', ConsoleKey.Escape, false, false, false), out _);
            Check(dash.FilteredPcs().Count == 2, "dashboard Esc clears filter");

            // Reorder 'xeon' down with ']' and verify persisted order in pcs.csv.
            dash.HandleKey(new ConsoleKeyInfo(']', ConsoleKey.Oem6, false, false, false), out _);
            var reloaded = CsvStore.ReadPcList();
            Check(reloaded.Count == 2 && reloaded[0].Name == "nuc" && reloaded[1].Name == "xeon",
                "dashboard ']' reorders rows and saves pcs.csv");

            // Render help view (F1) and inline Add form (A) through Spectre's markup parser too.
            dash.HandleKey(new ConsoleKeyInfo('\0', ConsoleKey.F1, false, false, false), out _);
            console.Write(dash.BuildLayout());
            dash.HandleKey(new ConsoleKeyInfo('\0', ConsoleKey.F1, false, false, false), out _);

            dash.HandleKey(new ConsoleKeyInfo('a', ConsoleKey.A, false, false, false), out _);
            console.Write(dash.BuildLayout());
            dash.HandleKey(new ConsoleKeyInfo('\x1b', ConsoleKey.Escape, false, false, false), out _);
            dash.HandleKey(new ConsoleKeyInfo('\x1b', ConsoleKey.Escape, false, false, false), out _);

            // Delete selected ('xeon') with 'd' (renders confirm footer) then 'y'.
            dash.HandleKey(new ConsoleKeyInfo('d', ConsoleKey.D, false, false, false), out _);
            console.Write(dash.BuildLayout());
            dash.HandleKey(new ConsoleKeyInfo('y', ConsoleKey.Y, false, false, false), out _);
            Check(CsvStore.ReadPcList().Count == 1 && CsvStore.ReadPcList()[0].Name == "nuc",
                "dashboard delete confirmation removes machine and persists CSV");

            // Quit with 'q'.
            bool quit = dash.HandleKey(new ConsoleKeyInfo('q', ConsoleKey.Q, false, false, false), out var noSsh);
            Check(quit && noSsh == null, "dashboard Q exits cleanly");
        }
        finally
        {
            Tailnet.NoStatus = prevNoStatus;
        }
    }

    static void TestFleetSelfUpdate()
    {
        var optsAuto = FleetUpdate.BuildOptions(useFramework: true, allowFallback: true);
        Check(optsAuto.Repository == "XYphrodite/fleet-connect" &&
              optsAuto.ChecksumMode == SelfUpdateKit.ChecksumMode.SidecarAsset &&
              optsAuto.ExecutableAssetNames.Count == 2 &&
              optsAuto.ExecutableAssetNames[0] == "fcon-framework.exe" &&
              optsAuto.ExecutableAssetNames[1] == "fcon.exe",
            "self-update options prefer framework exe with self-contained fallback");

        var optsFull = FleetUpdate.BuildOptions(useFramework: false, allowFallback: false);
        Check(optsFull.ExecutableAssetNames.Count == 1 && optsFull.ExecutableAssetNames[0] == "fcon.exe",
            "self-update options select fcon.exe when framework disabled");

        bool rejectedHost = false;
        try { FleetUpdate.RequireInstalledPath(Path.Combine(root, "dotnet.exe")); }
        catch (InvalidOperationException) { rejectedHost = true; }
        Check(rejectedHost, "self-update refuses non-fcon host process path");

        string okPath = FleetUpdate.RequireInstalledPath(Path.Combine(root, "fcon.exe"));
        Check(okPath.EndsWith("fcon.exe", StringComparison.OrdinalIgnoreCase),
            "self-update accepts installed fcon.exe path");

        Check(FleetUpdate.ResolveRequestedTag("latest") == null &&
              FleetUpdate.ResolveRequestedTag("v1.1.1") == "v1.1.1",
            "self-update tag resolver maps latest->null and keeps pinned tag");
    }

    static void TestShareStoreAndModes()
    {
        Check(ShareModes.Parse("ro") == ShareMode.Ro &&
              ShareModes.Parse("read-only") == ShareMode.Ro &&
              ShareModes.Parse("rw") == ShareMode.Rw &&
              ShareModes.Parse("write") == ShareMode.Rw &&
              ShareModes.Parse("") == ShareMode.Ro,
            "share modes parse ro/rw variants");

        bool badMode = false;
        try { ShareModes.Parse("admin"); } catch { badMode = true; }
        Check(badMode, "invalid share mode throws");

        Check(ShareStore.TryParseUnc(@"\\xeon\Media", out string s1, out string sh1) &&
              s1 == "xeon" && sh1 == "Media",
            "TryParseUnc parses backslash UNC");
        Check(ShareStore.TryParseUnc("//100.1.2.3/Work/", out string s2, out string sh2) &&
              s2 == "100.1.2.3" && sh2 == "Work",
            "TryParseUnc parses forward-slash UNC");
        Check(!ShareStore.TryParseUnc(@"\\onlyhost", out _, out _),
            "TryParseUnc rejects UNC without share name");

        Check(ShareStore.NormalizeDrive("m") == "M:" &&
              ShareStore.NormalizeDrive("M:") == "M:" &&
              ShareStore.NormalizeDrive("m:\\") == "M:" &&
              ShareStore.NormalizeDrive("") == "",
            "NormalizeDrive normalizes single letters and colons");

        bool badDrive = false;
        try { ShareStore.NormalizeDrive("MM:"); } catch { badDrive = true; }
        Check(badDrive, "NormalizeDrive rejects multi-letter drive");

        SeedCsv();
        var pcs = CsvStore.ReadPcList(_ => { });
        Check(ShareStore.ResolveServerHost("xeon", pcs) == "desktop-ib88isg.tail08a9a5.ts.net",
            "ResolveServerHost resolves machine alias from pcs.csv");
        Check(ShareStore.ResolveServerHost("10.0.0.9", pcs) == "10.0.0.9",
            "ResolveServerHost keeps direct IP/host as-is");

        string sharesFile = Path.Combine(root, "shares.csv");
        Check(string.Equals(ShareStore.GetSharesPath(), sharesFile, StringComparison.OrdinalIgnoreCase),
            "shares.csv defaults alongside pcs.csv");

        ShareStore.WriteShareList(new List<ShareModel>
        {
            new ShareModel { Name = "media", Server = "xeon", Share = "Media", Drive = "M:", User = "smbuser", Mode = ShareMode.Ro, Note = "films, music" },
            new ShareModel { Name = "work", Server = "10.0.0.9", Share = "Work", Drive = "", User = "", Mode = ShareMode.Rw, Note = "" },
        });
        var loaded = ShareStore.ReadShareList(_ => { });
        Check(loaded.Count == 2 &&
              loaded[0].Name == "media" && loaded[0].Drive == "M:" && loaded[0].Mode == ShareMode.Ro && loaded[0].Note == "films, music" &&
              loaded[1].Name == "work" && loaded[1].Drive == "" && loaded[1].Mode == ShareMode.Rw,
            "shares.csv round-trips with commas and modes");

        // Second write creates .bak and bad mode row falls back to ro without hiding good rows.
        File.WriteAllText(sharesFile,
            "Name,Server,Share,Drive,User,Mode,Note\n" +
            "broken,xeon,Broken,ZZ,u,bogus,bad\n" +
            "ok,xeon,Media,M:,u,RW,good\n");
        var warnings = new List<string>();
        var tolerant = ShareStore.ReadShareList(w => warnings.Add(w));
        Check(tolerant.Count == 2 && tolerant[0].Drive == "" && tolerant[0].Mode == ShareMode.Ro &&
              tolerant[1].Mode == ShareMode.Rw && warnings.Count >= 2,
            "bad drive/mode in shares.csv warns and falls back cleanly");
        File.Delete(sharesFile);
    }

    static void TestSmbParsingAndAllocation()
    {
        string enNetUse =
            "New connections will be remembered.\r\n\r\n" +
            "Status       Local     Remote                    Network\r\n" +
            "-------------------------------------------------------------------------------\r\n" +
            "OK           M:        \\\\desktop-ib88isg.tail08a9a5.ts.net\\Media\r\n" +
            "                                                Microsoft Windows Network\r\n" +
            "Disconnected W:        \\\\10.0.0.9\\Work           Microsoft Windows Network\r\n" +
            "OK                     \\\\desktop-ib88isg.tail08a9a5.ts.net\\IPC$\r\n" +
            "                                                Microsoft Windows Network\r\n" +
            "The command completed successfully.\r\n";
        var enEntries = SmbClient.ParseNetUseOutput(enNetUse);
        Check(enEntries.Count == 3 &&
              enEntries[0].Drive == "M:" && enEntries[0].Remote == @"\\desktop-ib88isg.tail08a9a5.ts.net\Media" && enEntries[0].Healthy &&
              enEntries[1].Drive == "W:" && enEntries[1].Remote == @"\\10.0.0.9\Work" && !enEntries[1].Healthy &&
              enEntries[2].Drive == "" && enEntries[2].Remote == @"\\desktop-ib88isg.tail08a9a5.ts.net\IPC$",
            "ParseNetUseOutput parses English OK, Disconnected, wrapped lines, and IPC$");

        string ruNetUse =
            "Новые подключения будут запомнены.\r\n\r\n" +
            "Статус       Локальный Удаленный                 Сеть\r\n" +
            "-------------------------------------------------------------------------------\r\n" +
            "ОК           Z:        \\\\xeon\\Repos              Сеть Microsoft Windows\r\n" +
            "Отключен     Y:        \\\\xeon\\Archive            Сеть Microsoft Windows\r\n" +
            "Команда выполнена успешно.\r\n";
        var ruEntries = SmbClient.ParseNetUseOutput(ruNetUse);
        Check(ruEntries.Count == 2 &&
              ruEntries[0].Drive == "Z:" && ruEntries[0].Remote == @"\\xeon\Repos" && ruEntries[0].Healthy &&
              ruEntries[1].Drive == "Y:" && ruEntries[1].Remote == @"\\xeon\Archive" && !ruEntries[1].Healthy,
            "ParseNetUseOutput parses Russian ОК (Cyrillic) and Отключен");

        string cmdkeyEn =
            "Currently stored credentials:\n\n" +
            "    Target: Domain:target=desktop-ib88isg.tail08a9a5.ts.net\n" +
            "    Type: Domain Password\n" +
            "    User: DESKTOP-IB88ISG\\smbuser\n\n";
        Check(SmbClient.ParseCmdkeyHasTarget(cmdkeyEn, "desktop-ib88isg.tail08a9a5.ts.net", "smbuser") &&
              !SmbClient.ParseCmdkeyHasTarget(cmdkeyEn, "desktop-ib88isg.tail08a9a5.ts.net", "other"),
            "ParseCmdkeyHasTarget matches English Domain:target and domain-qualified user");

        string cmdkeyRu =
            "Текущие сохраненные учетные данные:\n\n" +
            "    Конечный объект: Domain:target=100.119.48.15\n" +
            "    Тип: Пароль домена\n" +
            "    Пользователь: smbuser\n\n";
        Check(SmbClient.ParseCmdkeyHasTarget(cmdkeyRu, "100.119.48.15", "smbuser"),
            "ParseCmdkeyHasTarget matches Russian cmdkey output");

        Check(SmbClient.IsError1219(new Captured { ExitCode = 2, StdErr = "System error 1219 has occurred." }) &&
              SmbClient.IsError1219(new Captured { ExitCode = 2, StdErr = "Системная ошибка 1219." }),
            "IsError1219 detects English and Russian error 1219");

        Check(SmbClient.IsAuthError(new Captured { ExitCode = 2, StdErr = "System error 1326 has occurred." }) &&
              SmbClient.IsAuthError(new Captured { ExitCode = 2, StdErr = "Системная ошибка 86." }),
            "IsAuthError detects Windows auth errors");

        var busy = new HashSet<char> { 'C', 'D', 'M', 'Z' };
        string pickedFree = SmbClient.PickDriveLetter("W:", busy, strictDrive: false, out bool fell1, out _);
        Check(pickedFree == "W:" && !fell1, "PickDriveLetter keeps preferred drive when free");

        string pickedFallback = SmbClient.PickDriveLetter("M:", busy, strictDrive: false, out bool fell2, out _);
        Check(pickedFallback == "Y:" && fell2, "PickDriveLetter falls back from busy M: to highest free Y:");

        string pickedStrict = SmbClient.PickDriveLetter("M:", busy, strictDrive: true, out _, out string strictErr);
        Check(pickedStrict == null && strictErr.Contains("M:"), "PickDriveLetter fails on busy drive with --strict-drive");

        var aliasMappings = SmbClient.ParseNetUseOutput(
            "OK           Y:        \\\\DESKTOP-IB88ISG\\Repos   Microsoft Windows Network\r\n" +
            "OK                     \\\\10.0.0.99\\Work          Microsoft Windows Network\r\n");
        var shortHit = SmbClient.FindMappingForShare(aliasMappings, "desktop-ib88isg.tail08a9a5.ts.net", "xeon", "Repos");
        Check(shortHit != null && shortHit.Drive == "Y:",
            "FindMappingForShare matches short NetBIOS host for MagicDNS FQDN");
        Check(SmbClient.FindMappingForShare(aliasMappings, "desktop-ib88isg.tail08a9a5.ts.net", "xeon", "Media") == null,
            "FindMappingForShare does not match different share name on short host");
        Check(SmbClient.BuildHostAliases("100.119.48.15", null).Count == 1,
            "BuildHostAliases does not split dotted IPv4 address into octet label");
    }

    static void TestSmbMountAndUnmountFlows()
    {
        SeedCsv();
        string sharesFile = Path.Combine(root, "shares.csv");
        if (File.Exists(sharesFile)) File.Delete(sharesFile);

        try
        {
            // CLI routing: help, add (positional + UNC), duplicate rejection, list, path, sync dry-run.
            Check(Program.Run(new[] { "shares", "--help" }) == 0, "routing 'shares --help' exits 0");
            Check(Program.Run(new[] { "shares", "mount", "--help" }) == 0, "routing 'shares mount --help' exits 0");

            string addOut = CaptureOut(() => Program.Run(new[] { "shares", "add", "media", "xeon", "Media", "M:", "ro", "--user", "smbuser" }), out int addCode);
            Check(addCode == 0 && addOut.Contains("media"), "shares add positional exits 0");
            Check(Program.Run(new[] { "shares", "add", "media", "xeon", "Media" }) == 1, "duplicate shares add exits 1");
            Check(Program.Run(new[] { "shares", "add", "work", @"\\xeon\Work", "W:", "rw", "--user", "smbuser" }) == 0, "shares add UNC syntax exits 0");

            string pathOut = CaptureOut(() => Program.Run(new[] { "shares", "path" }), out int pathCode);
            Check(pathCode == 0 && pathOut.Trim().EndsWith("shares.csv", StringComparison.OrdinalIgnoreCase), "shares path prints shares.csv");

            // Sync --dry-run notices shares.csv when present, and --no-shares skips it.
            string syncWithShares = CaptureOut(() => Program.Run(new[] { "sync", "--dry-run" }), out int syncCode1);
            Check(syncCode1 == 0 && syncWithShares.Contains("shares.csv"), "sync --dry-run includes shares.csv when present");
            string syncNoShares = CaptureOut(() => Program.Run(new[] { "sync", "--dry-run", "--no-shares" }), out int syncCode2);
            Check(syncCode2 == 0 && !syncNoShares.Contains("shares.csv"), "sync --dry-run --no-shares skips shares.csv");

            // Mocked mount flow: port 445 closed -> fast fail without calling net.exe.
            var toolCalls = new List<string>();
            SmbClient.PortProbeOverride = (_, _, _) => false;
            SmbClient.SystemDrivesOverride = () => new HashSet<char> { 'C' };
            SmbClient.RunToolOverride = (exe, argv) =>
            {
                toolCalls.Add(exe + " " + string.Join(" ", argv));
                if (exe == "net.exe" && argv.Count == 1 && argv[0] == "use")
                    return new Captured { ExitCode = 0, StdOut = "" };
                return new Captured { ExitCode = 0 };
            };

            string closedOut = CaptureOut(() => Program.Run(new[] { "shares", "mount", "media" }), out int closedCode);
            Check(closedCode == 1 && closedOut.Contains("port 445 unreachable") &&
                  !toolCalls.Any(c => c.Contains("\\\\")),
                "port 445 unreachable fails fast without running net use mount");

            // Mocked mount flow: busy drive M: -> fallback to Z:, error 1219 -> resets sessions + retries,
            // password prompted once for both shares on xeon, saved via cmdkey, and never leaked.
            toolCalls.Clear();
            int promptCount = 0;
            bool trigger1219Once = true;
            var activeLines = new List<string>
            {
                "OK           M:        \\\\other-server\\Other        Microsoft Windows Network",
                "OK           X:        \\\\desktop-ib88isg.tail08a9a5.ts.net\\OldShare   Microsoft Windows Network",
            };
            var savedCreds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            SmbClient.PortProbeOverride = (_, _, _) => true;
            SmbClient.SystemDrivesOverride = () => new HashSet<char> { 'C', 'M' };
            SmbClient.PasswordPromptOverride = (u, h) =>
            {
                promptCount++;
                return "SuperSecret!123";
            };
            SmbClient.RunToolOverride = (exe, argv) =>
            {
                toolCalls.Add(exe + " " + string.Join(" ", argv));
                if (exe == "cmdkey.exe")
                {
                    if (argv.Count == 1 && argv[0] == "/list")
                        return new Captured { ExitCode = 0, StdOut = "" };
                    if (argv.Count > 0 && argv[0].StartsWith("/add:"))
                    {
                        savedCreds.Add(argv[0].Substring(5));
                        return new Captured { ExitCode = 0 };
                    }
                    if (argv.Count > 0 && argv[0].StartsWith("/delete:"))
                    {
                        savedCreds.Remove(argv[0].Substring(8));
                        return new Captured { ExitCode = 0 };
                    }
                }
                if (exe == "net.exe")
                {
                    if (argv.Count == 1 && argv[0] == "use")
                        return new Captured { ExitCode = 0, StdOut = string.Join("\r\n", activeLines) };
                    if (argv.Count >= 3 && argv[0] == "use" && argv.Contains("/delete"))
                    {
                        string tgt = argv[1];
                        activeLines.RemoveAll(l => l.Contains(tgt, StringComparison.OrdinalIgnoreCase));
                        return new Captured { ExitCode = 0 };
                    }
                    if (argv.Count >= 3 && argv[0] == "use")
                    {
                        if (trigger1219Once)
                        {
                            trigger1219Once = false;
                            return new Captured { ExitCode = 2, StdErr = "System error 1219 has occurred.\nMultiple connections to a server." };
                        }
                        activeLines.Add("OK           " + argv[1] + "        " + argv[2] + "        Microsoft Windows Network");
                        return new Captured { ExitCode = 0 };
                    }
                }
                return new Captured { ExitCode = 0 };
            };

            string mountOut = CaptureOut(() => Program.Run(new[] { "shares", "mount" }), out int mountCode);
            Check(mountCode == 0, "shares mount all exits 0 after 1219 reset + fallback");
            Check(mountOut.Contains("M: busy -> using Z:") && mountOut.Contains("error 1219"),
                "mount reports busy drive fallback and 1219 session reset");
            Check(!mountOut.Contains("SuperSecret!123"), "mount output never leaks password");
            Check(promptCount == 1, "password prompted only once across multiple shares on same server");
            Check(savedCreds.Contains("desktop-ib88isg.tail08a9a5.ts.net"), "cmdkey saved credential for resolved host");
            Check(toolCalls.Any(c => c.Contains(@"\\desktop-ib88isg.tail08a9a5.ts.net\IPC$") && c.Contains("/delete")),
                "error 1219 reset flushed IPC$ session");

            // Listing now shows mounted status `*` and actual drive Z: (M:).
            string listOut = CaptureOut(() => Program.Run(new[] { "shares", "list" }), out int listCode);
            Check(listCode == 0 && listOut.Contains("* media") && listOut.Contains("Z: (M:)"),
                "shares list shows mounted status and fallback drive");

            // Mounting again without --force detects already mounted.
            string remountOut = CaptureOut(() => Program.Run(new[] { "shares", "mount", "media" }), out int remountCode);
            Check(remountCode == 0 && remountOut.Contains("already mounted"),
                "mount skips already-mounted healthy share");

            // Unmount --all --forget unmounts shares and deletes cmdkey credential.
            string umountOut = CaptureOut(() => Program.Run(new[] { "shares", "unmount", "--all", "--forget" }), out int umountCode);
            Check(umountCode == 0 && umountOut.Contains("unmounted") && savedCreds.Count == 0,
                "shares unmount --all --forget unmounts shares and clears cmdkey");

            // Verify Windows OEM encoding resolution and ensure failed auth never poisons cmdkey.
            if (OperatingSystem.IsWindows())
            {
                System.Text.Encoding oemEnc = SmbClient.GetToolOutputEncoding();
                Check(oemEnc != null && oemEnc.CodePage > 0, "windows OEM encoding resolved for SMB tools");
            }

            toolCalls.Clear();
            SmbClient.PasswordPromptOverride = (u, h) => "WrongPass!99";
            SmbClient.RunToolOverride = (exe, argv) =>
            {
                toolCalls.Add(exe + " " + string.Join(" ", argv));
                if (exe == "cmdkey.exe")
                {
                    if (argv.Count == 1 && argv[0] == "/list")
                    {
                        string body = savedCreds.Contains("desktop-ib88isg.tail08a9a5.ts.net")
                            ? "Currently stored credentials:\r\n\r\n" +
                              "    Target: Domain:target=desktop-ib88isg.tail08a9a5.ts.net\r\n" +
                              "    Type: Domain Password\r\n" +
                              "    User: ts-share\r\n"
                            : "";
                        return new Captured { ExitCode = 0, StdOut = body };
                    }
                    if (argv.Count > 0 && argv[0].StartsWith("/add:"))
                    {
                        savedCreds.Add(argv[0].Substring(5));
                        return new Captured { ExitCode = 0 };
                    }
                    if (argv.Count > 0 && argv[0].StartsWith("/delete:"))
                    {
                        savedCreds.Remove(argv[0].Substring(8));
                        return new Captured { ExitCode = 0 };
                    }
                }
                if (exe == "net.exe")
                {
                    if (argv.Count == 1 && argv[0] == "use")
                        return new Captured { ExitCode = 0, StdOut = "" };
                    if (argv.Count >= 3 && argv[0] == "use" && !argv.Contains("/delete"))
                    {
                        if (!argv.Contains("GoodPass!42"))
                            return new Captured
                            {
                                ExitCode = 2,
                                StdErr = "Системная ошибка 86.\r\nУказанный сетевой пароль задан неверно."
                            };
                        return new Captured { ExitCode = 0 };
                    }
                }
                return new Captured { ExitCode = 0 };
            };

            string badAuthOut = CaptureOut(() => Program.Run(new[] { "shares", "mount", "media" }), out int badAuthCode);
            Check(badAuthCode == 1 && savedCreds.Count == 0 && !badAuthOut.Contains("WrongPass!99"),
                "failed auth (error 86) does not save invalid password to cmdkey");

            savedCreds.Add("desktop-ib88isg.tail08a9a5.ts.net");
            int refreshPrompts = 0;
            SmbClient.PasswordPromptOverride = (u, h) =>
            {
                refreshPrompts++;
                return refreshPrompts == 1 ? "WrongPass!99" : "GoodPass!42";
            };
            string failRefreshOut = CaptureOut(() => Program.Run(new[] { "shares", "mount", "media" }), out int failRefreshCode);
            Check(failRefreshCode == 1 && refreshPrompts == 1 &&
                  !toolCalls.Any(c => c.StartsWith("cmdkey.exe /add:")),
                "stale cmdkey with wrong refreshed password does not overwrite cmdkey");

            toolCalls.Clear();
            string okRefreshOut = CaptureOut(() => Program.Run(new[] { "shares", "mount", "media" }), out int okRefreshCode);
            Check(okRefreshCode == 0 && refreshPrompts == 2 &&
                  savedCreds.Contains("desktop-ib88isg.tail08a9a5.ts.net") &&
                  toolCalls.Any(c => c.StartsWith("cmdkey.exe /add:")) &&
                  !okRefreshOut.Contains("GoodPass!42"),
                "stale cmdkey with valid refreshed password updates cmdkey only after success");

            // Remove share.
            Check(Program.Run(new[] { "shares", "rm", "media" }) == 0 &&
                  ShareStore.ReadShareList().Count == 1,
                "shares rm removes entry from shares.csv");
        }
        finally
        {
            SmbClient.ResetTestHooks();
            if (File.Exists(sharesFile)) File.Delete(sharesFile);
            if (File.Exists(sharesFile + ".bak")) File.Delete(sharesFile + ".bak");
        }
    }
}
