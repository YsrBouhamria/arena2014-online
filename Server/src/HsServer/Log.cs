namespace HsServer;

/// <summary>Timestamped console log (optionally mirrored to a file); one line per event so runs can be grepped.</summary>
internal static class Log
{
    private static readonly object Gate = new();
    private static StreamWriter file;
    public static bool Verbose { get; set; }

    /// <summary>Where console lines go instead of Console.WriteLine (the admin console's prompt keeps the typed command
    /// below the log); null = the console directly.</summary>
    public static Action<string> ConsoleLine { get; set; }

    /// <summary>Debug lines only in the file, not in the window (the admin console keeps the window readable).</summary>
    public static bool QuietConsoleDebug { get; set; }

    /// <summary>Also write every line to <paramref name="path"/> (flushed per line, readable while running); null: no longer.</summary>
    public static void ToFile(string path)
    {
        if (path != null) Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        lock (Gate)
        {
            file?.Dispose();
            file = path == null ? null : new StreamWriter(new FileStream(logPath = path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite)) { AutoFlush = true };
        }
    }

    // Local addition: anyone who reaches the encrypted port can cause log lines, so the file has an end. A full one becomes
    // "<name>.old" (the one before it goes) and a new one starts: at most twice MaxFileBytes on the disk.
    internal static long MaxFileBytes = 25 * 1024 * 1024;
    private static string logPath;

    private static void StartOverIfFull()
    {
        if (file.BaseStream.Length < MaxFileBytes) return;
        try
        {
            file.Dispose();
            File.Move(logPath, logPath + ".old", overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // (someone has the old one open: this one is emptied instead)
        file = new StreamWriter(new FileStream(logPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite)) { AutoFlush = true };
    }

    public static void Info(string area, string message) => Write("INF", area, message);
    public static void Warn(string area, string message) => Write("WRN", area, message);
    public static void Error(string area, string message) => Write("ERR", area, message);
    public static void Debug(string area, string message) { if (Verbose) Write("DBG", area, message); }

    // Local addition: the last warnings and errors, newest first, for the dashboard.
    internal sealed record Problem(DateTime At, bool Error, string Area, string Text);
    private static readonly Queue<Problem> problems = new();
    internal static Problem[] Problems() { lock (Gate) return problems.Reverse().ToArray(); }

    private static void Write(string level, string area, string message)
    {
        if (level is "WRN" or "ERR")
            lock (Gate)
            {
                string first = message.Split('\n')[0].Trim();
                problems.Enqueue(new(DateTime.UtcNow, level == "ERR", area, first.Length > 300 ? first[..300] + "..." : first));
                if (problems.Count > 30) problems.Dequeue();
            }
        string line = $"{DateTime.Now:HH:mm:ss.fff} {level} [{area}] {message}";
        lock (Gate)
        {
            if (!(QuietConsoleDebug && level == "DBG"))
            {
                if (ConsoleLine is { } toConsole) toConsole(line);
                else Console.WriteLine(line);
            }
            if (file == null) return;
            file.WriteLine(line);
            StartOverIfFull();
        }
    }

    /// <summary>A line for the window only (command output), through the same path as the log.</summary>
    public static void Print(string text)
    {
        lock (Gate)
        {
            foreach (string line in text.Replace("\r", "").Split('\n'))
                if (ConsoleLine is { } toConsole) toConsole(line);
                else Console.WriteLine(line);
        }
    }
}
