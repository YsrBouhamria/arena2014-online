using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using HsServer.Game;
using HsServer.Lobby;
using HsServer.Net;

namespace HsServer.Admin;

/// <summary>A two-player game that ended: who won (1 or 2, 0 = a draw, null = no result).</summary>
internal sealed record FinishedGame(DateTime At, string One, string HeroOne, string Two, string HeroTwo, int? Winner, int Turn, double Minutes, bool Rated);

/// <summary>
/// Local addition: a page for whoever runs the server (`--dashboard-port PORT`, off without it): the matches now, who searches, the
/// last results, the machine's load, and seven days of numbers. It only shows, it changes nothing. On 127.0.0.1 only and never
/// through the encrypted port: from another PC over ssh (Server/linux/dashboard.cmd).
///   GET /                 the page (dashboard.html)
///   GET /data             now, as JSON
///   GET /history?hours=N  the past, as JSON
/// The numbers of each minute are kept in telemetry.csv in the state folder, without names. Names of finished games stay in memory only.
/// </summary>
internal sealed class Dashboard(int port, string stateDir, AccountStore accounts, Matchmaker matchmaker, SecureDoor door)
{
    /// <summary>One minute: the most players and games at once, the processor (% of the whole machine), the memory, the games that ended.</summary>
    internal readonly record struct Minute(long At, int Online, int Searching, int Games, double Cpu, int Memory, int Finished)
    {
        public string Line => string.Create(CultureInfo.InvariantCulture, $"{At},{Online},{Searching},{Games},{Cpu:0.0},{Memory},{Finished}");

        public static Minute? Parse(string line)
        {
            string[] p = line.Split(',');
            return p.Length == 7 && long.TryParse(p[0], out long at) && int.TryParse(p[1], out int online) && int.TryParse(p[2], out int searching)
                && int.TryParse(p[3], out int games) && double.TryParse(p[4], NumberStyles.Float, CultureInfo.InvariantCulture, out double cpu)
                && int.TryParse(p[5], out int memory) && int.TryParse(p[6], out int finished) ? new(at, online, searching, games, cpu, memory, finished) : null;
        }
    }

    internal const int KeepDays = 7;
    private static readonly DateTime Started = Process.GetCurrentProcess().StartTime.ToUniversalTime();
    private readonly string file = Path.Combine(stateDir, "telemetry.csv");
    private readonly List<Minute> minutes = new(); // (under its own lock)
    private readonly Queue<FinishedGame> recent = new(); // (under its own lock)
    private int finished;
    private double cpuNow;

    public async Task RunAsync(CancellationToken ct)
    {
        var listener = new TcpListener(IPAddress.Loopback, port);
        try { listener.Start(); }
        catch (SocketException e) { Log.Warn("dashboard", $"port {port} unavailable ({e.Message}): no dashboard"); return; }
        Log.Info("dashboard", $"on 127.0.0.1:{port}");
        matchmaker.GameEnded = game =>
        {
            Interlocked.Increment(ref finished);
            lock (recent) { recent.Enqueue(game); while (recent.Count > 30) recent.Dequeue(); }
        };
        Load();
        _ = Task.Run(() => MeasureAsync(ct), ct);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient client = await listener.NextAsync(ct);
                _ = Task.Run(async () => { using (client) await ServeAsync(client.GetStream(), ct); }, ct);
            }
        }
        catch (OperationCanceledException) { }
        finally { listener.Stop(); }
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(file)) return;
            long oldest = DateTimeOffset.UtcNow.AddDays(-KeepDays).ToUnixTimeSeconds();
            lock (minutes) minutes.AddRange(File.ReadLines(file).Select(Minute.Parse).OfType<Minute>().Where(m => m.At >= oldest));
            lock (minutes) StateFiles.WriteAtomic(file, Encoding.ASCII.GetBytes(string.Concat(minutes.Select(m => m.Line + "\n"))));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Warn("dashboard", "the past numbers could not be read: " + e.Message); }
    }

    private async Task MeasureAsync(CancellationToken ct)
    {
        using var me = Process.GetCurrentProcess();
        TimeSpan used = me.TotalProcessorTime, usedAtMinute = used;
        long at = Stopwatch.GetTimestamp(), atMinute = at;
        int online = 0, searching = 0, games = 0;
        double Percent(TimeSpan since, long from) => 100 * (me.TotalProcessorTime - since) / Stopwatch.GetElapsedTime(from) / Environment.ProcessorCount;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
                me.Refresh();
                cpuNow = Percent(used, at);
                (used, at) = (me.TotalProcessorTime, Stopwatch.GetTimestamp());
                online = Math.Max(online, Online().Count);
                searching = Math.Max(searching, matchmaker.Searching().Count);
                games = Math.Max(games, matchmaker.RunningCount);
                if (Stopwatch.GetElapsedTime(atMinute) < TimeSpan.FromSeconds(59)) continue;
                var minute = new Minute(DateTimeOffset.UtcNow.ToUnixTimeSeconds(), online, searching, games, Percent(usedAtMinute, atMinute),
                    (int)(me.WorkingSet64 >> 20), Interlocked.Exchange(ref finished, 0));
                (usedAtMinute, atMinute, online, searching, games) = (used, at, 0, 0, 0);
                lock (minutes)
                {
                    minutes.Add(minute);
                    if (minutes.Count > KeepDays * 1440) minutes.RemoveRange(0, minutes.Count - KeepDays * 1440);
                }
                await File.AppendAllTextAsync(file, minute.Line + "\n", ct); // ponytail: shortened at each start only, 50 KB a day
            }
            catch (OperationCanceledException) { return; }
            catch (Exception e) { Log.Warn("dashboard", "measuring failed: " + e.Message); }
        }
    }

    /// <summary>At most <paramref name="most"/> points: the highest of each stretch, and the sum of the games that ended in it.</summary>
    internal static (int Step, List<Minute> Points) Shorten(IEnumerable<Minute> all, long now, int hours, int most = 180)
    {
        int step = Math.Max(60, hours * 3600 / most);
        long from = now - hours * 3600L;
        return (step, all.Where(m => m.At > from && m.At <= now).GroupBy(m => (m.At - from - 1) / step).OrderBy(g => g.Key)
            .Select(g => new Minute(from + (g.Key + 1) * step, g.Max(m => m.Online), g.Max(m => m.Searching), g.Max(m => m.Games), g.Max(m => m.Cpu), g.Max(m => m.Memory), g.Sum(m => m.Finished))).ToList());
    }

    private List<string> Online() => accounts.Names().Where(accounts.IsOnline).ToList();

    private object Now()
    {
        string Known(string name) => name == null ? "?" : accounts.Exists(name) ? name : "(deleted)";
        DriveInfo disk = new(stateDir);
        var (total, free) = MachineMemory();
        FinishedGame[] last;
        lock (recent) last = recent.Reverse().ToArray();
        int today;
        long dayAgo = DateTimeOffset.UtcNow.AddDays(-1).ToUnixTimeSeconds();
        lock (minutes) today = minutes.Where(m => m.At > dayAgo).Sum(m => m.Finished) + finished;
        return new
        {
            version = Program.Version, upSeconds = (long)(DateTime.UtcNow - Started).TotalSeconds,
            accounts = accounts.Names().Count(n => !n.Equals(AccountStore.DefaultName, StringComparison.OrdinalIgnoreCase)),
            online = Online(), searching = matchmaker.Searching(), games = matchmaker.Running(), finishedToday = today,
            recent = last.Select(g => g with { One = Known(g.One), Two = Known(g.Two) }),
            cpu = cpuNow, memory = Environment.WorkingSet >> 20, machineMemory = total, machineFree = free,
            diskFree = disk.AvailableFreeSpace >> 30, diskTotal = disk.TotalSize >> 30,
            connections = door?.Connections ?? 0, turnedAway = door?.TurnedAway ?? 0, connectionLimit = SecureDoor.AtOnce,
            problems = Log.Problems(),
        };
    }

    // In MB. (Linux says what is free without the file cache; elsewhere only the total is known.)
    private static (long Total, long? Free) MachineMemory()
    {
        try
        {
            long Kb(string key) => long.Parse(File.ReadLines("/proc/meminfo").First(l => l.StartsWith(key)).Split(' ', StringSplitOptions.RemoveEmptyEntries)[1]);
            return (Kb("MemTotal:") >> 10, Kb("MemAvailable:") >> 10);
        }
        catch (Exception) { return (GC.GetGCMemoryInfo().TotalAvailableMemoryBytes >> 20, null); }
    }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private async Task ServeAsync(Stream stream, CancellationToken outer)
    {
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(outer);
        patience.CancelAfter(TimeSpan.FromSeconds(15));
        CancellationToken ct = patience.Token;
        try
        {
            using var reader = new StreamReader(stream, new UTF8Encoding(false), leaveOpen: true);
            string[] request = (await reader.ReadLineAsync(2000, ct) ?? "").Split(' ');
            string host = "";
            int headers = 0;
            for (string line; !string.IsNullOrEmpty(line = await reader.ReadLineAsync(8000, ct));)
            {
                if (++headers > 100) return;
                if (line.StartsWith("Host:", StringComparison.OrdinalIgnoreCase)) host = line[5..].Trim().Split(':')[0];
            }
            Task Send(string status, string type, string body) => DraftWeb.SendAsync(stream, status, type + "; charset=utf-8", Encoding.UTF8.GetBytes(body), ct);
            // (another site open in the same browser could point a name of its own at 127.0.0.1 and read this: only these two names)
            if (host is not ("127.0.0.1" or "localhost")) { await Send("403 Forbidden", "text/plain", "open it as http://127.0.0.1"); return; }
            if (request.Length < 2 || request[0] != "GET") { await Send("405 Method Not Allowed", "text/plain", "GET only"); return; }
            string[] target = request[1].Split('?', 2);
            switch (target[0])
            {
                case "/":
                    using (var page = new StreamReader(typeof(Dashboard).Assembly.GetManifestResourceStream("dashboard.html")!))
                        await Send("200 OK", "text/html", await page.ReadToEndAsync(ct));
                    break;
                case "/data":
                    await Send("200 OK", "application/json", JsonSerializer.Serialize(Now(), Json));
                    break;
                case "/history":
                    int hours = target.Length > 1 && target[1].StartsWith("hours=") && int.TryParse(target[1][6..], out int h) ? Math.Clamp(h, 1, KeepDays * 24) : 24;
                    long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    List<Minute> all;
                    lock (minutes) all = minutes.ToList();
                    var (step, points) = Shorten(all, now, hours);
                    await Send("200 OK", "application/json", JsonSerializer.Serialize(new { from = now - hours * 3600L, to = now, step, points }, Json));
                    break;
                default:
                    await Send("404 Not Found", "text/plain", "not found");
                    break;
            }
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or InvalidDataException) { }
        catch (Exception e) { Log.Warn("dashboard", "a request failed: " + e.Message); }
    }
}
