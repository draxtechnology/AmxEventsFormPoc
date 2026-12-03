using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace AmxEventsFormPoc.FloorPlan;

// Moves a whole site to another PC as one .draxsite file: the database (floors,
// device positions, symbols, accounts, alarm sounds, events) plus every file it
// points at (each floor's drawing or AMX picture, the panel configuration, any
// sound chosen from a file).  The drawings are named by their full path on the PC
// they came from, so copying the data folder alone would lose them.
//
// Import happens in two halves because the database is open while the app runs:
// BeginImport unpacks into a waiting folder, the app restarts, and ApplyPending
// swaps it in before anything opens the database.  What was on the PC before is
// kept in a "Before import" folder, never deleted.
public static class SiteTransfer
{
    public const string Extension = ".draxsite";
    public const string FileFilter = "Drax site (*.draxsite)|*.draxsite";

    private const string DbEntry = "events.db";
    private const string ManifestEntry = "manifest.json";
    private const string FilesPrefix = "files/";

    public static string DataFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AmxEventsFormPoc");
    private static string PendingFolder => Path.Combine(DataFolder, "ImportPending");

    public sealed class Manifest
    {
        public int Version { get; set; } = 1;
        public string ExportedFrom { get; set; } = "";
        public DateTime ExportedAt { get; set; }
        public int Floors { get; set; }
        // Each file's full path on the exporting PC, and its name inside the .draxsite.
        public Dictionary<string, string> Files { get; set; } = new();
        // Folders a setting names (the AMX symbol pictures), and where their files are inside.
        public Dictionary<string, string> Folders { get; set; } = new();
    }

    // Every folder a setting names that is still on this PC (the AMX symbols).
    private static List<string> ReferencedFolders(FloorPlanRepository repo) =>
        repo.GetAllSettings().Values
            .Where(p => !string.IsNullOrWhiteSpace(p) && Path.IsPathFullyQualified(p) && Directory.Exists(p))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    // Every file the database points at that is still on this PC.
    private static List<string> ReferencedFiles(FloorPlanRepository repo)
    {
        var paths = repo.GetFloors().Select(f => f.DwgPath)
            .Concat(repo.GetAllSettings().Values)
            .Where(p => !string.IsNullOrWhiteSpace(p) && Path.IsPathFullyQualified(p) && File.Exists(p));
        return paths.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    // Writes the site to `target`.  Call on the UI thread: every database write
    // happens there, so the copy of events.db taken here is consistent.  The rest
    // (reading and compressing the drawings) is slow and runs in the background.
    public static async Task<Manifest> ExportAsync(FloorPlanRepository repo, string target)
    {
        if (!File.Exists(repo.DatabasePath))
            throw new InvalidOperationException("This PC is running without a saved database, so there is nothing to export.");

        byte[] db;
        using (var s = new FileStream(repo.DatabasePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var m = new MemoryStream())
        {
            s.CopyTo(m);
            db = m.ToArray();
        }
        var files = ReferencedFiles(repo);
        var folders = ReferencedFolders(repo);
        var manifest = new Manifest
        {
            ExportedFrom = Environment.MachineName,
            ExportedAt = DateTime.Now,
            Floors = repo.GetFloors().Count,
        };

        await Task.Run(() =>
        {
            var temp = target + ".partial";
            using (var zip = ZipFile.Open(temp, ZipArchiveMode.Create))
            {
                using (var e = zip.CreateEntry(DbEntry, CompressionLevel.Optimal).Open()) e.Write(db);
                int n = 0;
                foreach (var file in files)
                {
                    var entry = FilesPrefix + $"{++n:D4}-{Path.GetFileName(file)}";
                    zip.CreateEntryFromFile(file, entry, CompressionLevel.Optimal);
                    manifest.Files[file] = entry;
                }
                int f = 0;
                foreach (var folder in folders)
                {
                    var prefix = $"folders/{++f:D4}/";
                    foreach (var file in Directory.GetFiles(folder))
                        zip.CreateEntryFromFile(file, prefix + Path.GetFileName(file), CompressionLevel.Optimal);
                    manifest.Folders[folder] = prefix;
                }
                using var me = zip.CreateEntry(ManifestEntry).Open();
                JsonSerializer.Serialize(me, manifest, new JsonSerializerOptions { WriteIndented = true });
            }
            File.Move(temp, target, overwrite: true);
        });
        return manifest;
    }

    // Reads a .draxsite's description without unpacking it, to show before importing.
    public static Manifest ReadManifest(string source)
    {
        using var zip = ZipFile.OpenRead(source);
        if (zip.GetEntry(DbEntry) == null) throw new InvalidDataException("This file has no site database in it.");
        var me = zip.GetEntry(ManifestEntry) ?? throw new InvalidDataException("This file isn't a Drax site.");
        using var s = me.Open();
        return JsonSerializer.Deserialize<Manifest>(s) ?? throw new InvalidDataException("This file isn't a Drax site.");
    }

    // Unpacks the site ready for the next start.  Nothing in use is touched.
    public static async Task BeginImportAsync(string source)
    {
        ReadManifest(source);   // throws if it isn't one
        await Task.Run(() =>
        {
            if (Directory.Exists(PendingFolder)) Directory.Delete(PendingFolder, recursive: true);
            ZipFile.ExtractToDirectory(source, PendingFolder);
        });
    }

    public static bool ImportPending => File.Exists(Path.Combine(PendingFolder, ManifestEntry));

    // Called at start-up, before the database is opened.  Swaps in a site unpacked
    // by BeginImportAsync; returns a line for the status bar, or null if there was
    // nothing to do.  Never throws: a failed import leaves the PC as it was.
    public static string? ApplyPending(string? encryptionKey)
    {
        if (!ImportPending) return null;
        var stamp = DateTime.Now.ToString("yyyy-MM-dd HHmmss");
        var db = Path.Combine(DataFolder, DbEntry);
        var before = Path.Combine(DataFolder, "Before import " + stamp);
        bool movedAside = false;
        try
        {
            Manifest manifest;
            using (var s = File.OpenRead(Path.Combine(PendingFolder, ManifestEntry)))
                manifest = JsonSerializer.Deserialize<Manifest>(s) ?? throw new InvalidDataException("Unreadable manifest");

            // The old database (and its journal) goes aside first, then the new one in.
            Directory.CreateDirectory(before);
            foreach (var f in new[] { db, db + "-journal", db + "-wal", db + "-shm" }.Where(File.Exists))
                File.Move(f, Path.Combine(before, Path.GetFileName(f)));
            movedAside = true;
            File.Move(Path.Combine(PendingFolder, DbEntry), db);

            // The site's files get a folder of their own, and the database is pointed at them.
            var filesFolder = Path.Combine(DataFolder, "Site files " + stamp);
            Directory.CreateDirectory(filesFolder);
            var moves = new List<(string From, string To)>();
            foreach (var (original, entry) in manifest.Files)
            {
                var unpacked = Path.Combine(PendingFolder, entry.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(unpacked)) continue;
                var to = Path.Combine(filesFolder, Path.GetFileName(unpacked));
                File.Move(unpacked, to, overwrite: true);
                moves.Add((original, to));
            }
            int folderNo = 0;
            foreach (var (original, prefix) in manifest.Folders)
            {
                var unpacked = Path.Combine(PendingFolder, prefix.TrimEnd('/').Replace('/', Path.DirectorySeparatorChar));
                if (!Directory.Exists(unpacked)) continue;
                var to = Path.Combine(filesFolder, $"{++folderNo:D2}-{Path.GetFileName(Path.TrimEndingDirectorySeparator(original))}");
                Directory.Move(unpacked, to);
                moves.Add((original, to));
            }
            using (var repo = new FloorPlanRepository(encryptionKey, db))
                foreach (var (from, to) in moves) repo.RewritePath(from, to);
            SqliteConnection.ClearAllPools();

            Directory.Delete(PendingFolder, recursive: true);
            return $"Site from {manifest.ExportedFrom} imported: {manifest.Floors} floors, {moves.Count} files.  What was here before is in \"{Path.GetFileName(before)}\".";
        }
        catch (Exception ex)
        {
            Program.LogError(ex, "importing a site");
            SqliteConnection.ClearAllPools();
            // Put the PC back as it was.
            if (movedAside)
            {
                try
                {
                    if (File.Exists(db)) File.Delete(db);
                    foreach (var f in Directory.GetFiles(before)) File.Move(f, Path.Combine(DataFolder, Path.GetFileName(f)));
                }
                catch (Exception restoreEx) { Program.LogError(restoreEx, "restoring after a failed import"); }
            }
            try { Directory.Delete(PendingFolder, recursive: true); } catch { }
            return "The site couldn't be imported, so nothing was changed.  Details are in " + Program.CrashLog;
        }
    }
}
