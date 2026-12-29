using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using HsServer.Engine;
using HsServer.Game;
using HsServer.Protocol;
using PegasusGame;
using Xunit.Abstractions;
using static HsServer.Tests.ArenaLobbyTests;

namespace HsServer.Tests;

/// <summary>Local addition: the two-player game's turn timer and reconnect window, with bot clients over the network.</summary>
[Collection("bind address")]
public class PvpTimerTests(ITestOutputHelper output)
{
    private enum Kind { Plays, Idle, DropsAndReturns, ReturnsBeforeDropping, DropsForGood, NeverComes, LeavesBeforeTheStart, ComesLate, Floods }
    private sealed record Seen(bool Over, bool Rope, int Choices, List<int> Ropes = null!)
    {
        public List<int> Mulligan = new(); // the timers seen while this player had the starting hand to answer
    }

    [Fact]
    public async Task A_player_who_never_answers_is_timed_out_turn_after_turn()
    {
        var (won, seen, _) = await PlayAsync(Kind.Plays, Kind.Idle, fastClock: true);
        Assert.All(seen, s => Assert.True(s.Over, "the game must end without the idle player ever answering"));
        Assert.True(seen[1].Rope, "the idle player is shown the rope");
        Assert.True(seen[0].Rope, "and so is the opponent");
        Assert.NotEqual(won[0], won[1]);
        // 19 seconds of rope at the end of the first turn; after a turn nobody touched, the next one is 7 seconds in all
        Assert.Equal(19, seen[1].Ropes[0]);
        // the starting hand: a countdown, then the 0 that makes the client go on (only for the one who did not answer)
        Assert.Equal(new[] { 20, 0 }, seen[1].Mulligan);
        Assert.Empty(seen[0].Mulligan);
        Assert.True(seen[1].Ropes.Count > 2);
        Assert.All(seen[1].Ropes.Skip(1), s => Assert.Equal(RopeClock.IdleFuseSeconds, s));
    }

    [Theory]
    [InlineData(Kind.NeverComes)]
    [InlineData(Kind.LeavesBeforeTheStart)]
    public async Task A_player_whose_opponent_never_comes_gets_the_win(object kind)
    {
        var (won, seen, ratings) = await PlayAsync(Kind.Plays, (Kind)kind, fastClock: true);
        Assert.True(seen[0].Over, "the game starts and ends without the other one");
        Assert.Equal((true, false), (won[0], won[1]));
        Assert.Equal((1016, 984), (ratings.Of("Ann").Rating, ratings.Of("Bob").Rating));
    }

    [Fact]
    public async Task A_player_who_comes_after_the_game_started_without_them_plays()
    {
        var (won, seen, _) = await PlayAsync(Kind.Plays, Kind.ComesLate, fastClock: true, speed: 60);
        Assert.All(seen, s => Assert.True(s.Over));
        Assert.True(seen[1].Choices > 0, "the late player gets their turns");
        Assert.NotEqual(won[0], won[1]);
    }

    [Fact]
    public async Task A_game_nobody_comes_to_ends_without_a_result()
    {
        var (won, _, ratings) = await PlayAsync(Kind.NeverComes, Kind.NeverComes, fastClock: true);
        Assert.Equal((null, null), (won[0], won[1]));
        Assert.Equal((0, 0), (ratings.Of("Ann").Games, ratings.Of("Bob").Games));
    }

    [Theory]
    [InlineData(Kind.DropsAndReturns)]        // the connection is lost, then the same handshake again
    [InlineData(Kind.ReturnsBeforeDropping)]  // the new connection is there before the old one ends: that is not leaving
    public async Task A_player_who_comes_back_plays_on(object kind)
    {
        var (won, seen, ratings) = await PlayAsync(Kind.Plays, (Kind)kind, fastClock: false);
        Assert.All(seen, s => Assert.True(s.Over));
        Assert.True(seen[1].Choices > 6, "the player went on playing after coming back");
        Assert.NotEqual(won[0], won[1]);
        Assert.Equal((2000, 1, 1), (ratings.Of("Ann").Rating + ratings.Of("Bob").Rating, ratings.Of("Ann").Games, ratings.Of("Bob").Games)); // rated once
    }

    [Fact]
    public async Task A_player_who_stays_away_loses_when_the_window_ends()
    {
        var (won, seen, ratings) = await PlayAsync(Kind.Plays, Kind.DropsForGood, fastClock: true);
        Assert.True(seen[0].Over);
        Assert.Equal((true, false), (won[0], won[1]));
        Assert.Equal((1016, 984), (ratings.Of("Ann").Rating, ratings.Of("Bob").Rating));
    }

    // Each refused move costs a log line and a journal line: a client that sends them in a loop loses the game instead.
    [Fact]
    public async Task A_player_who_floods_the_game_with_refused_moves_concedes()
    {
        var (won, seen, _) = await PlayAsync(Kind.Plays, Kind.Floods, fastClock: false);
        Assert.Equal((true, false), (won[0], won[1]));
        Assert.True(seen[1].Over);
    }

    [Fact]
    public void Queueing_again_leaves_no_unclaimed_game_behind()
    {
        var allocations = new GameAllocations();
        GameAllocation first = allocations.Allocate(1, null), other = allocations.Allocate(1, null);
        (first.Player, other.Player) = ("Ann", "Bob");
        allocations.DropUnclaimed("Ann");
        allocations.DropUnclaimed(null);
        Assert.Null(allocations.Claim(first.GameHandle, first.Password));
        Assert.NotNull(allocations.Claim(other.GameHandle, other.Password));
        Assert.Equal(32, first.Password.Length); // 16 random bytes: not to be guessed
    }

    [Fact]
    public async Task A_game_both_players_left_ends_without_a_result()
    {
        var (won, _, ratings) = await PlayAsync(Kind.DropsForGood, Kind.DropsForGood, fastClock: true);
        Assert.Equal((null, null), (won[0], won[1]));
        Assert.Equal((0, 0), (ratings.Of("Ann").Games, ratings.Of("Bob").Games));
    }

    private async Task<(bool?[] Won, Seen[] Seen, HsServer.Lobby.Ratings Ratings)> PlayAsync(Kind first, Kind second, bool fastClock, int speed = 400)
    {
        CardDb cards = CardDb.Load(CardDb.FindDefaultDir(TestEnvironment.ProjectRoot));
        var setup = new EngineSetup
        {
            Cards = cards, Scenario = 260, Seed = 21, Rules = RulesEngine.Sabber, TurnTimer = true, Arena = true,
            GameSetupBody = PegasusPackets.Serialize(new GameSetup { Board = 8, MaxFriendlyMinionsPerPlayer = 7 }),
            Human = new PlayerSetup { HeroCardId = "HERO_01", Deck = Decks.BasicDeck(cards), AccountHi = 1, AccountLo = 2 },
            Opponent = new PlayerSetup { HeroCardId = "HERO_08", Deck = Decks.BasicDeck(cards), AccountHi = 1, AccountLo = 3 },
        };
        var allocations = new GameAllocations();
        var pvp = new PvpGame(setup);
        if (fastClock) // 400 game seconds a second
        {
            DateTime start = DateTime.UtcNow;
            var watch = Stopwatch.StartNew();
            pvp.Now = () => start + watch.Elapsed * speed;
            pvp.TickEvery = TimeSpan.FromMilliseconds(5);
        }
        GameAllocation a = allocations.Allocate(260, null), b = allocations.Allocate(260, null);
        a.Pvp = b.Pvp = pvp;
        a.Seat = 1; b.Seat = 2;
        var won = new bool?[2];
        pvp.Finished[0] = o => { won[0] = o.Won; return Task.CompletedTask; };
        pvp.Finished[1] = o => { won[1] = o.Won; return Task.CompletedTask; };
        string root = Path.Combine(Path.GetTempPath(), "hs-timer-" + Guid.NewGuid().ToString("N"));
        var ratings = new HsServer.Lobby.Ratings(new HsServer.Lobby.AccountStore(root, new HsServer.Lobby.RecordedAccount(), null, null));
        foreach (string name in new[] { "ann", "bob" }) Directory.CreateDirectory(Path.Combine(root, name)); // (only accounts are rated)
        pvp.Result = ratings.Rated("Ann", "Bob", rated: true);
        var reported = new TaskCompletionSource();
        pvp.Release = () => reported.TrySetResult();
        pvp.Open("test"); // as the matchmaker does
        int port = FreePort();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        Task server = new GameServer(allocations, new GameOptions(), port).RunAsync(cts.Token);
        try
        {
            var seen = await Task.WhenAll(Bot(a, 1, port, first, cts.Token), Bot(b, 2, port, second, cts.Token));
            await reported.Task.WaitAsync(TimeSpan.FromSeconds(30), cts.Token);
            output.WriteLine($"seat 1 ({first}): {seen[0]}; seat 2 ({second}): {seen[1]}; won: {won[0]} / {won[1]}");
            return (won, seen, ratings);
        }
        finally
        {
            cts.Cancel();
            try { await server; } catch (OperationCanceledException) { }
        }
    }

    private static async Task<NetworkStream> ConnectAsync(TcpClient tcp, GameAllocation game, int port, CancellationToken ct)
    {
        await tcp.ConnectAsync(IPAddress.Loopback, port);
        var s = tcp.GetStream();
        await Write(s, new Handshake { GameHandle = game.GameHandle, Password = game.Password, ClientHandle = game.ClientHandle, Version = "test", Platform = new PegasusShared.Platform { Name = "test", UniqueDeviceIdentifier = "test" } });
        Assert.IsType<GameSetup>(await Read(s, ct));
        return s;
    }

    // A client that keeps its mulligan and ends its turns (Plays), answers nothing at all (Idle), or loses its connection
    // after three turns and then comes back or not.
    private static async Task<Seen> Bot(GameAllocation game, int seat, int port, Kind kind, CancellationToken ct)
    {
        if (kind == Kind.NeverComes) return new Seen(false, false, 0, new());
        if (kind == Kind.ComesLate) await Task.Delay(1500, ct); // 90 game seconds: the game started without them after 60
        var tcp = new TcpClient();
        var ropes = new List<int>();
        try
        {
            NetworkStream s = await ConnectAsync(tcp, game, port, ct);
            if (kind == Kind.LeavesBeforeTheStart) return new Seen(false, false, 0, ropes); // connected, but gone before asking for the game
            await Write(s, new GetGameState());
            int choices = 0;
            bool over = false, rope = false, myTurn = false, answered = false;
            var mulligan = new List<int>();
            while (!over)
            {
                IProtoBuf packet = await Read(s, ct);
                if (packet is EntitiesChosen chosen && chosen.PlayerId == seat) answered = true;
                if (packet is TurnTimer early && !answered) mulligan.Add(early.Seconds);
                if (packet is AllOptions) myTurn = true;
                else if (packet is TurnTimer { Show: true } && !myTurn) { rope = true; continue; }
                if (packet is PowerHistory history)
                {
                    over = history.List.Any(d => d.TagChange is { } t && t.Tag == (int)GAME_TAG.STATE && t.Value == (int)TAG_STATE.COMPLETE);
                    if (history.List.Any(d => d.TagChange is { } t && t.Tag == (int)GAME_TAG.TURN)) myTurn = false;
                }
                else if (packet is TurnTimer { Show: true } t) { rope = true; if (kind == Kind.Idle && myTurn) ropes.Add(t.Seconds); }
                else if (kind == Kind.Idle) { }
                else if (packet is EntityChoices ec && ec.PlayerId == seat)
                    await Write(s, new ChooseEntities { Id = ec.Id, Entities = ec.Entities.Take(Math.Max(ec.CountMin, Math.Min(ec.CountMax, ec.Entities.Count))).ToList() });
                else if (packet is AllOptions options)
                {
                    if (++choices == 3 && kind == Kind.DropsForGood) return new Seen(false, rope, choices, ropes);
                    if (choices == 2 && kind == Kind.Floods)
                    {
                        for (int i = 0; i < PvpGame.MostWasted + 20; i++) await Write(s, new ChooseOption { Id = options.Id + 1000, Index = 99, Target = 0, SubOption = -1, Position = 0 });
                        continue;
                    }
                    if (choices == 3 && kind is Kind.DropsAndReturns or Kind.ReturnsBeforeDropping)
                    {
                        // these options go unanswered: the game sends them again to the new connection
                        var old = tcp;
                        if (kind == Kind.DropsAndReturns) { old.Dispose(); await Task.Delay(300, ct); }
                        tcp = new TcpClient();
                        s = await ConnectAsync(tcp, game, port, ct);
                        old.Dispose();
                        await Write(s, new GetGameState());
                        continue;
                    }
                    await Write(s, new ChooseOption { Id = options.Id, Index = 0, Target = 0, SubOption = -1, Position = 0 });
                }
            }
            return new Seen(over, rope, choices, ropes) { Mulligan = mulligan };
        }
        finally { tcp.Dispose(); }
    }
}
