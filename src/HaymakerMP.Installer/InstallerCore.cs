using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace HaymakerMP.Installer;

/// <summary>Finds Haymaker through Steam: registry -> libraryfolders.vdf -> appmanifest_2855020.acf.</summary>
public static class GameLocator
{
    public const string AppId = "2855020";
    public const string ExeRel = @"Haymaker\Binaries\Win64\Haymaker-Win64-Shipping.exe";

    public static IEnumerable<string> SteamRoots()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (hive, key, val) in new[]
        {
            (Registry.CurrentUser, @"Software\Valve\Steam", "SteamPath"),
            (Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath"),
            (Registry.LocalMachine, @"SOFTWARE\Valve\Steam", "InstallPath"),
        })
        {
            string? p = null;
            try { p = hive.OpenSubKey(key)?.GetValue(val) as string; } catch { }
            if (!string.IsNullOrEmpty(p))
            {
                p = Path.GetFullPath(p.Replace('/', '\\'));
                if (Directory.Exists(p) && seen.Add(p)) yield return p;
            }
        }
        foreach (var guess in new[] { @"C:\Program Files (x86)\Steam", @"C:\Program Files\Steam" })
            if (Directory.Exists(guess) && seen.Add(guess)) yield return guess;
    }

    public static IEnumerable<string> Libraries(string steamRoot)
    {
        yield return steamRoot;
        var vdf = Path.Combine(steamRoot, "steamapps", "libraryfolders.vdf");
        if (!File.Exists(vdf)) yield break;
        foreach (Match m in Regex.Matches(File.ReadAllText(vdf), "\"path\"\\s+\"([^\"]+)\""))
            yield return m.Groups[1].Value.Replace(@"\\", @"\");
    }

    /// <summary>Returns the Haymaker install root (folder containing Haymaker\Binaries) or null.</summary>
    public static string? Find()
    {
        foreach (var root in SteamRoots())
            foreach (var lib in Libraries(root).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var manifest = Path.Combine(lib, "steamapps", $"appmanifest_{AppId}.acf");
                string dir = "Haymaker";
                if (File.Exists(manifest))
                {
                    var m = Regex.Match(File.ReadAllText(manifest), "\"installdir\"\\s+\"([^\"]+)\"");
                    if (m.Success) dir = m.Groups[1].Value;
                }
                var candidate = Path.Combine(lib, "steamapps", "common", dir);
                if (IsGameRoot(candidate)) return candidate;
            }
        return null;
    }

    public static bool IsGameRoot(string? p) => !string.IsNullOrEmpty(p) && File.Exists(Path.Combine(p, ExeRel));
}

/// <summary>
/// Installs/uninstalls HaymakerMP into Haymaker\Binaries\Win64. Every file it replaces is copied to
/// HaymakerMP_backup\&lt;time&gt; first; a manifest records what was added so uninstall removes exactly that.
/// Original game files are never modified (UE4SS loads through a dwmapi.dll proxy next to the exe).
/// </summary>
public sealed class InstallerCore
{
    public const string ManifestRel = @"ue4ss\Mods\HaymakerMP\install_manifest.txt";
    readonly Action<string> _log;
    public InstallerCore(Action<string> log) => _log = log;

    static string Win64(string root) => Path.Combine(root, "Haymaker", "Binaries", "Win64");

    public static bool GameRunning() =>
        System.Diagnostics.Process.GetProcessesByName("Haymaker-Win64-Shipping").Length > 0;

    public static Stream? OpenPayload() =>
        typeof(InstallerCore).Assembly.GetManifestResourceStream("payload.zip");

    public bool IsInstalled(string root) => File.Exists(Path.Combine(Win64(root), ManifestRel));

    public void Install(string root, Stream payload)
    {
        if (!GameLocator.IsGameRoot(root)) throw new InvalidOperationException("That folder is not a Haymaker install.");
        if (GameRunning()) throw new InvalidOperationException("Close Haymaker before installing.");
        var win64 = Win64(root);
        if (IsInstalled(root)) { _log("Existing HaymakerMP install found; updating it."); Uninstall(root, keepConfig: true); }

        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var backupDir = Path.Combine(win64, "HaymakerMP_backup", stamp);
        var added = new List<string>();
        var backedUp = new List<string>();

        using var zip = new ZipArchive(payload, ZipArchiveMode.Read);
        foreach (var e in zip.Entries)
        {
            if (string.IsNullOrEmpty(e.Name)) continue;   // directory entry
            var rel = e.FullName.Replace('/', '\\');
            var dest = Path.Combine(win64, rel);
            if (rel.Equals(@"ue4ss\Mods\mods.txt", StringComparison.OrdinalIgnoreCase) && File.Exists(dest))
            {
                Backup(win64, rel, backupDir, backedUp);
                EnableInModsTxt(dest);
                continue;
            }
            if (rel.Equals(@"ue4ss\Mods\HaymakerMP\config.json", StringComparison.OrdinalIgnoreCase) && File.Exists(dest))
                continue;                                      // keep the user's settings
            if (File.Exists(dest))
            {
                if (SameContent(e, dest)) { continue; }
                Backup(win64, rel, backupDir, backedUp);
            }
            else added.Add(rel);
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            e.ExtractToFile(dest, overwrite: true);
        }

        var manifest = new StringBuilder();
        manifest.AppendLine("# HaymakerMP install manifest - used by the uninstaller");
        manifest.AppendLine("backup=" + (backedUp.Count > 0 ? stamp : ""));
        foreach (var a in added) manifest.AppendLine("added=" + a);
        foreach (var b in backedUp) manifest.AppendLine("replaced=" + b);
        var mpath = Path.Combine(win64, ManifestRel);
        Directory.CreateDirectory(Path.GetDirectoryName(mpath)!);
        File.WriteAllText(mpath, manifest.ToString());
        _log($"Installed {added.Count} new files, updated {backedUp.Count} (backups in HaymakerMP_backup\\{stamp}).");
    }

    static bool SameContent(ZipArchiveEntry e, string path)
    {
        var fi = new FileInfo(path);
        if (fi.Length != e.Length) return false;
        using var a = e.Open(); using var b = fi.OpenRead();
        var ba = new byte[81920]; var bb = new byte[81920];
        while (true)
        {
            int na = a.ReadAtLeast(ba, ba.Length, false), nb = b.ReadAtLeast(bb, bb.Length, false);
            if (na != nb || !ba.AsSpan(0, na).SequenceEqual(bb.AsSpan(0, nb))) return false;
            if (na == 0) return true;
        }
    }

    void Backup(string win64, string rel, string backupDir, List<string> list)
    {
        var dst = Path.Combine(backupDir, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
        File.Copy(Path.Combine(win64, rel), dst, overwrite: true);
        list.Add(rel);
    }

    /// <summary>Adds "HaymakerMP : 1" above UE4SS's built-in Keybinds line (which must stay last).</summary>
    public static void EnableInModsTxt(string path)
    {
        var lines = File.ReadAllLines(path).Where(l => !Regex.IsMatch(l, @"^\s*HaymakerMP\s*:")).ToList();
        int k = lines.FindIndex(l => Regex.IsMatch(l, @"^\s*Keybinds\s*:"));
        int comment = k > 0 && lines[k - 1].TrimStart().StartsWith(';') ? k - 1 : k;
        if (comment < 0) lines.Add("HaymakerMP : 1"); else lines.Insert(comment, "HaymakerMP : 1");
        File.WriteAllLines(path, lines);
    }

    public void Uninstall(string root, bool keepConfig = false)
    {
        if (GameRunning()) throw new InvalidOperationException("Close Haymaker before uninstalling.");
        var win64 = Win64(root);
        var mpath = Path.Combine(win64, ManifestRel);
        if (!File.Exists(mpath)) throw new InvalidOperationException("HaymakerMP is not installed here (no install manifest).");
        var lines = File.ReadAllLines(mpath);
        string stamp = lines.FirstOrDefault(l => l.StartsWith("backup="))?[7..] ?? "";
        var configPath = Path.Combine(win64, @"ue4ss\Mods\HaymakerMP\config.json");
        string? savedConfig = keepConfig && File.Exists(configPath) ? File.ReadAllText(configPath) : null;

        int removed = 0, restored = 0;
        foreach (var l in lines)
        {
            if (l.StartsWith("added="))
            {
                var p = Path.Combine(win64, l[6..]);
                if (File.Exists(p)) { File.Delete(p); removed++; }
            }
            else if (l.StartsWith("replaced=") && stamp.Length > 0)
            {
                var rel = l[9..];
                var src = Path.Combine(win64, "HaymakerMP_backup", stamp, rel);
                if (File.Exists(src)) { File.Copy(src, Path.Combine(win64, rel), overwrite: true); restored++; }
            }
        }
        var modsTxt = Path.Combine(win64, @"ue4ss\Mods\mods.txt");
        if (File.Exists(modsTxt))
            File.WriteAllLines(modsTxt, File.ReadAllLines(modsTxt).Where(l => !Regex.IsMatch(l, @"^\s*HaymakerMP\s*:")));

        var modDir = Path.Combine(win64, @"ue4ss\Mods\HaymakerMP");
        if (!keepConfig && Directory.Exists(modDir)) Directory.Delete(modDir, recursive: true);
        else if (File.Exists(mpath)) File.Delete(mpath);
        if (savedConfig != null) { Directory.CreateDirectory(modDir); File.WriteAllText(configPath, savedConfig); }
        DeleteEmptyDirs(Path.Combine(win64, "ue4ss"));
        _log($"Removed {removed} files, restored {restored} original files.");
    }

    static void DeleteEmptyDirs(string dir)
    {
        if (!Directory.Exists(dir)) return;
        foreach (var d in Directory.GetDirectories(dir)) DeleteEmptyDirs(d);
        if (!Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir);
    }
}
