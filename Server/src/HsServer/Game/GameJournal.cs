using System.Text.Json;
using HsServer.Engine;
using HsServer.Lobby;

namespace HsServer.Game;

/// <summary>
/// Local addition (not upstream OpenHS): what a two-player game needs to survive a server restart. One file per game: a first
/// line with the players, decks and random seed, then a line for everything done to the game, in order. The rules engine
/// plays the same game again from the same seed and moves; each line carries a check of the position after it, so a game that
/// would come out differently (other card data, say) is noticed (Matchmaker.Restore ends it without a result).
/// </summary>
internal sealed class GameJournal
{
    /// <summary>A game left longer than this is not restored: its players are gone.</summary>
    public static readonly TimeSpan KeepFor = TimeSpan.FromMinutes(10);
    private static readonly JsonSerializerOptions Json = new() { IncludeFields = true };

    public sealed record Seat(string Player, long Scenario, long GameType, long DeckId, long HeroCardDbId, int GameHandle, int ClientHandle, string Password, PlayerSetup Setup)
    {
        public GameAllocation Allocation() => new() { GameHandle = GameHandle, ClientHandle = ClientHandle, Password = Password, Scenario = Scenario };
        public QueueRequest Queued(AccountStore accounts) => new(Scenario, GameType, DeckId, HeroCardDbId, Player == null ? null : accounts.Get(Player));
    }
    public sealed record Header(DateTime At, int Seed, int Scenario, byte[] GameSetupBody, bool Rated, Seat One, Seat Two);

    /// <summary>One thing done to the game (PvpEngineGame.Apply).</summary>
    public sealed record Move(string Do, int Seat = 0, int Id = 0, int Index = 0, int Target = 0, int Position = 0, int SubOption = -1, List<int> Entities = null, int Check = 0);

    private readonly string file;
    public Header Start { get; private init; }
    public List<Move> Moves { get; } = new();
    public DateTime LastWrite => File.GetLastWriteTimeUtc(file);

    private GameJournal(string file) => this.file = file;

    public static Seat SeatOf(GameAllocation game, QueueRequest queued, PlayerSetup setup) =>
        new(game.Player, queued.Scenario, queued.GameType, queued.DeckId, queued.HeroCardDbId, game.GameHandle, game.ClientHandle, game.Password, setup);

    public static GameJournal Create(string dir, Header start)
    {
        Directory.CreateDirectory(dir);
        var journal = new GameJournal(Path.Combine(dir, start.One.GameHandle + ".jsonl")) { Start = start };
        File.WriteAllText(journal.file, JsonSerializer.Serialize(start, Json) + "\n");
        return journal;
    }

    /// <summary>The games a stopped server left in the folder. A last line cut short by the stop is dropped.</summary>
    public static IEnumerable<GameJournal> Left(string dir)
    {
        if (dir == null || !Directory.Exists(dir)) yield break;
        foreach (string file in Directory.GetFiles(dir, "*.jsonl"))
        {
            GameJournal journal = null;
            try
            {
                string text = File.ReadAllText(file);
                string[] lines = text[..(text.LastIndexOf('\n') + 1)].Split('\n', StringSplitOptions.RemoveEmptyEntries);
                journal = new GameJournal(file) { Start = JsonSerializer.Deserialize<Header>(lines[0], Json) };
                journal.Moves.AddRange(lines.Skip(1).Select(l => JsonSerializer.Deserialize<Move>(l, Json)));
                if (text[^1] != '\n') // (so that the next move starts on a line of its own)
                {
                    DateTime last = File.GetLastWriteTimeUtc(file);
                    File.WriteAllText(file, string.Join('\n', lines) + "\n");
                    File.SetLastWriteTimeUtc(file, last);
                }
            }
            catch (Exception e) when (e is JsonException or IOException or IndexOutOfRangeException)
            {
                Log.Warn("matchmaking", $"unreadable game journal {Path.GetFileName(file)}: {e.Message}");
                File.Delete(file);
                continue;
            }
            yield return journal;
        }
    }

    public void Add(Move move) => File.AppendAllText(file, JsonSerializer.Serialize(move, Json) + "\n");
    public void Delete() => File.Delete(file);
}
