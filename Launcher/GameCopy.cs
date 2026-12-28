#nullable disable
namespace Arena2014;

/// <summary>The private copy of the installed game: the installed game's files that the copy lacks or has differently, one
/// whole file at a time. Cut short (the window closed, the disk full), it goes on from there the next time; the same brings
/// a copy up to a game that Battle.net has updated since.</summary>
internal static class GameCopy
{
    /// <summary>Written into the copy when all of it is there.</summary>
    public const string Done = "arena2014-copy.txt";

    // What a real install may hold that is not the game: other mods and logs (as Server\setup.bat leaves them out).
    internal static bool NotTheGame(string file) =>
        file.StartsWith(@"BepInEx\", StringComparison.OrdinalIgnoreCase) || file.StartsWith(@"Logs\", StringComparison.OrdinalIgnoreCase) ||
        !file.Contains('\\') && (file.EndsWith(".log", StringComparison.OrdinalIgnoreCase) ||
            new[] { "winhttp.dll", "version.dll", "doorstop_config.ini", "HsMod.dll" }.Contains(file, StringComparer.OrdinalIgnoreCase));

    /// <summary>The files still to copy: missing, another size, or another time (a copied file keeps its time).</summary>
    public static List<(FileInfo From, FileInfo To)> Plan(string live, string game) =>
        Directory.EnumerateFiles(live, "*", SearchOption.AllDirectories)
            .Select(f => (Name: Path.GetRelativePath(live, f), From: new FileInfo(f)))
            .Where(f => !NotTheGame(f.Name))
            .Select(f => (f.From, To: new FileInfo(Path.Combine(game, f.Name))))
            .Where(f => !(f.To.Exists && f.To.Length == f.From.Length && Math.Abs((f.To.LastWriteTimeUtc - f.From.LastWriteTimeUtc).TotalSeconds) < 3))
            .ToList();

    /// <summary>Null, or what is missing: a sentence without its full stop.</summary>
    public static string NoRoom(List<(FileInfo From, FileInfo To)> plan, string game)
    {
        string drive = Path.GetPathRoot(Path.GetFullPath(game));
        long free = new DriveInfo(drive).AvailableFreeSpace, needed = plan.Sum(f => f.From.Length) + (1L << 30);
        return plan.Count == 0 || free >= needed ? null
            : $"drive {drive} has {free / 1e9:0.0} GB free, and the private copy of Hearthstone needs {needed / 1e9:0.0} GB. Make room and try again: it goes on where it stopped";
    }

    public static void Copy(List<(FileInfo From, FileInfo To)> plan, string game, IProgress<int> percent = null)
    {
        long total = Math.Max(1, plan.Sum(f => f.From.Length)), done = 0;
        foreach (var (from, to) in plan)
        {
            Directory.CreateDirectory(to.DirectoryName!);
            File.Copy(from.FullName, to.FullName + ".part", overwrite: true); // (the whole file first: a half one is never taken for it)
            if (to.Exists) File.SetAttributes(to.FullName, FileAttributes.Normal);
            File.Move(to.FullName + ".part", to.FullName, overwrite: true);
            done += from.Length;
            percent?.Report((int)(done * 100 / total));
        }
        File.WriteAllText(Path.Combine(game, Done), "");
    }
}
