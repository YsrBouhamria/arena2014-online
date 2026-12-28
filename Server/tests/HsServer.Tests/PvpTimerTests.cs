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
    private enum Kind { Plays, Idle, DropsAndReturns, ReturnsBeforeDropping, DropsForGood }
    private sealed record Seen(bool Over, bool Rope, int Choices);

    [Fact]
    public async Task A_player_who_never_answers_is_timed_out_turn_after_turn()
    {
        var (won, seen, _) = await PlayAsync(Kind.Plays, Kind.Idle, fastClock: true);
        Assert.All(seen, s => Assert.True(s.Over, "the game must end without the idle player ever answering"));
        Assert.True(seen[1].Rope, "the idle player is shown the rope");
        Assert.True(seen[0].Rope, "and so is the opponent");
        Assert.NotEqual(won[0], won[1]);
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

    [Fact]
    public async Task A_game_both_players_left_ends_without_a_result()
    {
        var (won, _, ratings) = await PlayAsync(Kind.DropsForGood, Kind.DropsForGood, fastClock: true);
        Assert.Equal((null, null), (won[0], won[1]));
        Assert.Equal((0, 0), (ratings.Of("Ann").Games, ratings.Of("Bob").Games));
    }

    private async Task<(bool?[] Won, Seen[] Seen, HsServer.Lobby.Ratings Ratings)> PlayAsync(Kind first, Kind second, bool fastClock)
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
            pvp.Now = () => start + watch.Elapsed * 400;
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
        pvp.Result = ratings.Rated("Ann", "Bob", rated: true);
        var reported = new TaskCompletionSource();
        pvp.Release = () => reported.TrySetResult();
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
        var tcp = new TcpClient();
        try
        {
            NetworkStream s = await ConnectAsync(tcp, game, port, ct);
            await Write(s, new GetGameState());
            int choices = 0;
            bool over = false, rope = false;
            while (!over)
            {
                IProtoBuf packet = await Read(s, ct);
                if (packet is PowerHistory history)
                    over = history.List.Any(d => d.TagChange is { } t && t.Tag == (int)GAME_TAG.STATE && t.Value == (int)TAG_STATE.COMPLETE);
                else if (packet is TurnTimer { Show: true }) rope = true;
                else if (kind == Kind.Idle) { }
                else if (packet is EntityChoices ec && ec.PlayerId == seat)
                    await Write(s, new ChooseEntities { Id = ec.Id, Entities = ec.Entities.Take(Math.Max(ec.CountMin, Math.Min(ec.CountMax, ec.Entities.Count))).ToList() });
                else if (packet is AllOptions options)
                {
                    if (++choices == 3 && kind == Kind.DropsForGood) return new Seen(false, rope, choices);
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
            return new Seen(over, rope, choices);
        }
        finally { tcp.Dispose(); }
    }
}
