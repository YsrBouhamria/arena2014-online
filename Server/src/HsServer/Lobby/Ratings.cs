using System.Text.Json;

namespace HsServer.Lobby;

/// <summary>
/// Local addition (not upstream OpenHS): an Elo rating per account for games between two players from the open queue.
/// Friendly lobby games and games against the computer are not rated. Stored as rating.json in the account's folder,
/// beside auth.json (rename / delete / restore carry it along).
/// </summary>
internal sealed class Ratings(AccountStore accounts)
{
    public const int Start = 1000, LadderSize = 10;
    private const double K = 32; // ponytail: one K for everyone; a larger K for a player's first games if ratings settle too slowly
    private readonly object gate = new();

    public sealed class Entry
    {
        public string Name { get; set; }
        public int Rating { get; set; } = Start;
        public int Games { get; set; }
        public int Wins { get; set; }
    }

    private string File(string name) => Path.Combine(accounts.Root, name.ToLowerInvariant(), "rating.json");

    /// <summary>A player's rating; someone who never played a rated game has the start rating (nothing is written).</summary>
    public Entry Of(string name)
    {
        lock (gate)
        {
            try { if (System.IO.File.Exists(File(name))) return JsonSerializer.Deserialize<Entry>(System.IO.File.ReadAllText(File(name))); }
            catch (Exception e) when (e is JsonException or IOException) { Log.Warn("rating", $"{name}: unreadable rating.json ({e.Message}), starting over"); }
            return new Entry { Name = name };
        }
    }

    /// <summary>What <paramref name="a"/> gains (and <paramref name="b"/> loses) for a score of 1 = won, 0.5 = draw, 0 = lost,
    /// both from the ratings before the game.</summary>
    public static int Delta(int a, int b, double scoreA) => (int)Math.Round(K * (scoreA - 1 / (1 + Math.Pow(10, (b - a) / 400.0))));

    /// <summary>One finished rated game: both ratings move by the same amount, once.</summary>
    public int Record(string a, string b, double scoreA)
    {
        lock (gate)
        {
            Entry ea = Of(a), eb = Of(b);
            int delta = Delta(ea.Rating, eb.Rating, scoreA);
            ea.Name = a; eb.Name = b;
            ea.Rating += delta; eb.Rating -= delta;
            ea.Games++; eb.Games++;
            if (scoreA == 1) ea.Wins++; else if (scoreA == 0) eb.Wins++;
            foreach (Entry e in new[] { ea, eb })
            {
                if (!accounts.Exists(e.Name)) continue; // (deleted while the match was running)
                Directory.CreateDirectory(Path.GetDirectoryName(File(e.Name))!);
                System.IO.File.WriteAllText(File(e.Name), JsonSerializer.Serialize(e));
            }
            Log.Info("rating", $"{a} {ea.Rating} ({delta:+0;-0;0}) vs {b} {eb.Rating} ({-delta:+0;-0;0})");
            return delta;
        }
    }

    /// <summary>What a two-player game calls when it ends (PvpGame.Result: did seat 1 win, did seat 2 win), or null when the
    /// game is not rated: a friendly lobby, a player without an account, or an account against itself.</summary>
    public Action<bool, bool> Rated(string seat1, string seat2, bool rated) =>
        !rated || seat1 == null || seat2 == null || seat1.Equals(seat2, StringComparison.OrdinalIgnoreCase) ? null
        : (won1, won2) => Record(seat1, seat2, won1 ? 1 : won2 ? 0 : 0.5);

    // ponytail: reads every account's rating.json on each call (the launcher asks every 4 s in a lobby); keep the
    // ratings in memory once there are more than a few hundred accounts
    private List<Entry> Ranked() => accounts.Names().Select(Of).Where(e => e.Games > 0)
        .OrderByDescending(e => e.Rating).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>One line for the draft screens.</summary>
    public string Status(string name)
    {
        Entry e = Of(name);
        if (e.Games == 0) return $"rating {Start}: no rated games yet. Games against another player from the open queue are rated; lobby games are not.";
        var ranked = Ranked();
        int place = ranked.FindIndex(r => r.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) + 1;
        return $"rating {e.Rating}: {e.Wins} won of {e.Games} rated games, place {place} of {ranked.Count}";
    }

    /// <summary>The best rated players, one per line: "1. Name 1016 (2 won of 3)".</summary>
    public string Ladder()
    {
        var top = Ranked().Take(LadderSize).ToList();
        return top.Count == 0 ? "no rated games yet"
            : string.Join("\n", top.Select((e, i) => $"{i + 1}. {e.Name} {e.Rating} ({e.Wins} won of {e.Games})"));
    }
}
