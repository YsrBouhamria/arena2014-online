using System.Security.Cryptography;

namespace HsServer.Game;

/// <summary>
/// Local addition (not upstream OpenHS): friendly lobbies. One player creates a lobby and gets a short code, a friend joins
/// with it; while they share a lobby, the two are only ever matched with each other (Matchmaker). Kept in memory: a lobby
/// lasts until its players leave or the server restarts.
/// </summary>
internal sealed class ArenaLobbies
{
    public static readonly ArenaLobbies Shared = new();
    public const int Size = 2;
    /// <summary>Has this player pressed PLAY, and waits for the other one? (set by the Matchmaker)</summary>
    public Func<string, bool> Waits = _ => false;
    private const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789"; // no 0/O, 1/I
    private readonly Dictionary<string, string> codeOf = new(StringComparer.OrdinalIgnoreCase); // player -> lobby code

    public string Create(string player)
    {
        lock (codeOf)
        {
            string code;
            do code = RandomNumberGenerator.GetString(Alphabet, 5);
            while (codeOf.ContainsValue(code));
            return codeOf[player] = code;
        }
    }

    /// <summary>Null when the player is now in the lobby, otherwise why not.</summary>
    public string Join(string player, string code)
    {
        code = (code ?? "").Trim().ToUpperInvariant();
        lock (codeOf)
        {
            if (codeOf.TryGetValue(player, out string mine) && mine == code) return null;
            int members = codeOf.Values.Count(c => c == code);
            if (members == 0) return "no lobby has that code";
            if (members >= Size) return "that lobby is full";
            codeOf[player] = code;
            return null;
        }
    }

    /// <summary>What an invite does: like Join, but a lobby that is gone (its players left, the server restarted) opens again
    /// under the same code, so one invite serves two friends for good.</summary>
    public string Open(string player, string code)
    {
        code = (code ?? "").Trim().ToUpperInvariant();
        if (code.Length != 5 || !code.All(Alphabet.Contains)) return "that is not a lobby code";
        lock (codeOf)
        {
            if (!codeOf.ContainsValue(code)) codeOf[player] = code;
            return Join(player, code);
        }
    }

    public void Leave(string player) { lock (codeOf) codeOf.Remove(player); }

    public string CodeOf(string player) { lock (codeOf) return player != null && codeOf.TryGetValue(player, out string code) ? code : null; }

    public IReadOnlyList<string> Members(string code) { lock (codeOf) return codeOf.Where(p => p.Value == code).Select(p => p.Key).ToList(); }

    /// <summary>One line for the draft screens: "lobby CODE: A and B ..." or "no lobby".</summary>
    public string Status(string player)
    {
        string code = CodeOf(player);
        if (code == null) return "no lobby. Create one, or join with a friend's code.";
        List<string> members = Members(code).ToList();
        string early = members.Find(m => !m.Equals(player, StringComparison.OrdinalIgnoreCase) && Waits(m));
        return members.Count < Size
            ? $"lobby {code}: waiting for a friend to join with this code"
            : $"lobby {code}: {string.Join(" and ", members)}. " + (early != null ? $"{early} has pressed PLAY and waits for you."
                : "You are matched with each other when both have pressed PLAY.");
    }
}

/// <summary>Who is waiting for an opponent, per queue key ("" = the open queue, otherwise a lobby code). "distance" says how
/// good a partner someone is (0 = best), or null: not a partner for now (they go on waiting).</summary>
internal sealed class PairQueue<T> where T : class
{
    private readonly List<(string Key, T Item)> waiting = new();

    private T TakeNearest(string key, T item, Func<T, double?> distance)
    {
        T best = waiting.Where(p => p.Key == key && p.Item != item).Select(p => (p.Item, D: distance(p.Item)))
            .Where(p => p.D != null).OrderBy(p => p.D).FirstOrDefault().Item; // (equally near: who waited longest)
        if (best != null) waiting.RemoveAll(p => p.Item == best || p.Item == item);
        return best;
    }

    /// <summary>The nearest partner waiting under <paramref name="key"/> (who then stops waiting), or null: then <paramref name="item"/> waits.</summary>
    public T Enqueue(string key, T item, Func<T, double?> distance)
    {
        lock (waiting)
        {
            T other = TakeNearest(key, item, distance);
            if (other == null) waiting.Add((key, item));
            return other;
        }
    }

    /// <summary>Look again for someone still waiting: their nearest partner (both stop waiting), or null.</summary>
    public T Retry(T item, Func<T, double?> distance)
    {
        lock (waiting)
        {
            int at = waiting.FindIndex(p => p.Item == item);
            return at < 0 ? null : TakeNearest(waiting[at].Key, item, distance);
        }
    }

    /// <summary>True when <paramref name="item"/> was still waiting (it no longer is).</summary>
    public bool Remove(T item)
    {
        lock (waiting) return waiting.RemoveAll(p => p.Item == item) > 0;
    }

    public bool Has(Func<T, bool> match) { lock (waiting) return waiting.Exists(p => match(p.Item)); }

    public List<(string Key, T Item)> Items() { lock (waiting) return waiting.ToList(); }

    public void RemoveWhere(Func<T, bool> match)
    {
        lock (waiting) waiting.RemoveAll(p => match(p.Item));
    }
}
