// shares.csv storage, located alongside pcs.csv (or at $env:FLEET_CONNECT_SHARES_CSV).
// Columns: Name,Server,Share,Drive,User,Mode,Note. Passwords are NEVER stored here.
using System.Text;

namespace FleetConnect;

static class ShareStore
{
    static readonly string[] Columns =
        { "Name", "Server", "Share", "Drive", "User", "Mode", "Note" };

    public static string GetSharesPath()
    {
        string custom = Environment.GetEnvironmentVariable("FLEET_CONNECT_SHARES_CSV");
        if (!string.IsNullOrWhiteSpace(custom))
            return custom;
        string dir = CsvStore.GetListDirectory();
        return string.IsNullOrEmpty(dir) ? "shares.csv" : Path.Combine(dir, "shares.csv");
    }

    public static string NormalizeServer(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "";
        return raw.Trim().Trim('\\', '/');
    }

    public static string NormalizeShareName(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "";
        return raw.Trim().Trim('\\', '/');
    }

    public static bool TryParseUnc(string raw, out string server, out string share)
    {
        server = "";
        share = "";
        if (string.IsNullOrWhiteSpace(raw))
            return false;
        string t = raw.Trim();
        if (!t.StartsWith("\\\\") && !t.StartsWith("//"))
            return false;
        string body = t.TrimStart('\\', '/').TrimEnd('\\', '/');
        int sep = body.IndexOfAny(new[] { '\\', '/' });
        if (sep <= 0 || sep >= body.Length - 1)
            return false;
        server = body.Substring(0, sep).Trim();
        share = body.Substring(sep + 1).Trim().Trim('\\', '/');
        return server != "" && share != "";
    }

    public static string BuildUncPath(string server, string share) =>
        "\\\\" + NormalizeServer(server) + "\\" + NormalizeShareName(share);

    public static bool TryNormalizeDrive(string raw, out string normalized)
    {
        normalized = "";
        if (string.IsNullOrWhiteSpace(raw))
            return true;
        string t = raw.Trim().TrimEnd('\\', '/');
        if (t.EndsWith(":"))
            t = t.Substring(0, t.Length - 1);
        if (t.Length == 1 && ((t[0] >= 'A' && t[0] <= 'Z') || (t[0] >= 'a' && t[0] <= 'z')))
        {
            normalized = char.ToUpperInvariant(t[0]) + ":";
            return true;
        }
        return false;
    }

    public static string NormalizeDrive(string raw)
    {
        if (TryNormalizeDrive(raw, out string normalized))
            return normalized;
        throw new Exception("Invalid drive letter '" + raw + "'. Use a single letter like Z or Z:.");
    }

    // Strict check for positional CLI args like `Z:` (avoids confusing a 1-letter
    // share/user name unless it has a colon or is explicitly in the drive slot).
    public static bool LooksLikeDriveArg(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;
        string t = text.Trim().TrimEnd('\\', '/');
        return t.Length == 2 && t[1] == ':' &&
               ((t[0] >= 'A' && t[0] <= 'Z') || (t[0] >= 'a' && t[0] <= 'z'));
    }

    // If Share.Server matches a machine Name in pcs.csv, resolve it to that
    // machine's Host/Address; otherwise use Share.Server directly.
    public static string ResolveServerHost(string server, IReadOnlyList<PcModel> pcs = null)
    {
        string norm = NormalizeServer(server);
        if (norm == "")
            return "";
        var list = pcs ?? CsvStore.ReadPcList(_ => { });
        var hit = list.FirstOrDefault(p =>
            string.Equals(p.Name, norm, StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(p.Address));
        return hit != null ? hit.Address.Trim() : norm;
    }

    public static List<ShareModel> ReadShareList(Action<string> onWarning = null)
    {
        var list = new List<ShareModel>();
        string path = GetSharesPath();
        if (!File.Exists(path))
            return list;
        var rows = CsvStore.ParseFile(path);
        foreach (var row in rows)
        {
            string name = CsvStore.Field(row, "Name");
            string server = NormalizeServer(CsvStore.Field(row, "Server"));
            string shareName = NormalizeShareName(CsvStore.Field(row, "Share"));
            if (server == "" && shareName == "" && name == "")
                continue;
            if (server == "" || shareName == "")
            {
                string warn = (name != "" ? name : "(unnamed)") + ": missing Server or Share; row skipped.";
                if (onWarning != null)
                    onWarning(warn);
                else
                    Render.Note(warn);
                continue;
            }

            string driveRaw = CsvStore.Field(row, "Drive");
            string drive = "";
            if (!TryNormalizeDrive(driveRaw, out drive))
            {
                string warn = (name != "" ? name : shareName) + ": invalid Drive '" + driveRaw + "'; will auto-pick.";
                if (onWarning != null)
                    onWarning(warn);
                else
                    Render.Note(warn);
                drive = "";
            }

            var item = new ShareModel
            {
                Name = name != "" ? name : shareName,
                Server = server,
                Share = shareName,
                Drive = drive,
                User = CsvStore.Field(row, "User"),
                Note = CsvStore.Field(row, "Note"),
            };
            try
            {
                item.Mode = ShareModes.Parse(CsvStore.Field(row, "Mode"));
            }
            catch (Exception ex)
            {
                string warn = item.Name + ": " + ex.Message + " Falling back to ro.";
                if (onWarning != null)
                    onWarning(warn);
                else
                    Render.Note(warn);
                item.Mode = ShareMode.Ro;
            }
            list.Add(item);
        }
        return list;
    }

    public static void WriteShareList(List<ShareModel> shares)
    {
        string path = GetSharesPath();
        string dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        if (File.Exists(path))
            File.Copy(path, path + ".bak", overwrite: true);
        var sb = new StringBuilder();
        sb.AppendLine(string.Join(",", Columns));
        foreach (var s in shares)
        {
            sb.AppendLine(string.Join(",", new[]
            {
                CsvStore.Escape(s.Name),
                CsvStore.Escape(NormalizeServer(s.Server)),
                CsvStore.Escape(NormalizeShareName(s.Share)),
                CsvStore.Escape(TryNormalizeDrive(s.Drive, out string d) ? d : ""),
                CsvStore.Escape(s.User),
                CsvStore.Escape(ShareModes.ToCsv(s.Mode)),
                CsvStore.Escape(s.Note),
            }));
        }
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    public static string NewEmptySharesList()
    {
        string path = GetSharesPath();
        string dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        File.WriteAllText(path, string.Join(",", Columns) + "\n",
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return path;
    }
}
