using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using HsServer.Engine;
using HsServer.Game;
using HsServer.Protocol;
using PegasusGame;
using Xunit.Abstractions;

namespace HsServer.Tests;

/// <summary>Local addition: friendly lobbies, the waiting queue, and a whole two-player game played by two bot clients.</summary>
[Collection("bind address")] // not at the same time as LoginTests, which changes Program.DoorAddress
public class ArenaLobbyTests(ITestOutputHelper output)
{
    [Fact]
    public void Lobby_holds_two_players_and_no_more()
    {
        var lobbies = new ArenaLobbies();
        string code = lobbies.Create("Ann");
        Assert.Equal(5, code.Length);
        Assert.Contains("waiting for a friend", lobbies.Status("Ann"));
        Assert.Null(lobbies.Join("Bob", code.ToLowerInvariant() + " "));   // codes are typed by people
        Assert.Null(lobbies.Join("bob", code));                            // joining twice is fine, names ignore case
        Assert.Equal(new[] { "Ann", "Bob" }, lobbies.Members(code).OrderBy(n => n));
        Assert.Equal("that lobby is full", lobbies.Join("Cid", code));
        Assert.Equal("no lobby has that code", lobbies.Join("Cid", "ZZZZZ"));
        Assert.Contains("matched with each other", lobbies.Status("Bob"));

        lobbies.Leave("Ann");
        Assert.Null(lobbies.CodeOf("Ann"));
        Assert.Null(lobbies.Join("Cid", code));                            // the free place can be taken
        Assert.NotEqual(code, lobbies.Create("Cid"));                      // creating a lobby leaves the old one
        var invited = new ArenaLobbies();                                  // an invite's code, after a restart
        Assert.Null(invited.Open("Bob", code));
        Assert.Null(invited.Open("Ann", code));
        Assert.Equal(2, invited.Members(code).Count);
        invited.Waits = who => who == "Bob";
        Assert.Contains("Bob has pressed PLAY and waits for you", invited.Status("Ann"));
        Assert.Contains("matched with each other", invited.Status("Bob"));
        Assert.Equal("that lobby is full", invited.Open("Cid", code));
        Assert.Equal("that is not a lobby code", invited.Open("Cid", "AB\t01"));
        Assert.Equal(new[] { "Bob" }, lobbies.Members(code));
    }

    [Fact]
    public void Queue_pairs_only_within_the_same_key()
    {
        var queue = new PairQueue<string>();
        Assert.Null(queue.Enqueue("", "open1", _ => 0));
        Assert.Null(queue.Enqueue("ABCDE", "ann", _ => 0));                // a lobby player is not paired with the open queue
        Assert.Equal("ann", queue.Enqueue("ABCDE", "bob", _ => 0));
        Assert.Null(queue.Enqueue("ABCDE", "cid", _ => 0));                // the pair left the queue
        Assert.Equal("open1", queue.Enqueue("", "open2", _ => 0));

        Assert.Null(queue.Enqueue("", "phone", _ => 0));
        Assert.Null(queue.Enqueue("", "pc", w => w == "phone" ? null : 0)); // the same account twice: both go on waiting
        Assert.True(queue.Remove("phone"));
        Assert.False(queue.Remove("phone"));
        queue.RemoveWhere(w => w is "cid" or "pc");
        Assert.Null(queue.Enqueue("ABCDE", "dan", _ => 0));
        Assert.Null(queue.Enqueue("", "eve", _ => 0));
    }

    [Fact]
    public void The_same_record_comes_first_then_close_ones_then_anyone()
    {
        double From(int wins, int losses, int rating = 1000) => Matchmaker.Apart(1000, (2, 0), rating, (wins, losses));
        Assert.Equal(0, From(2, 0));
        Assert.True(From(2, 0, 1090) <= Matchmaker.RatingReach(0));                                       // the same record: at once
        Assert.True(From(1, 0) > Matchmaker.RatingReach(0) && From(1, 0) <= Matchmaker.RatingReach(3));   // the next one: seconds later
        Assert.True(From(2, 0, 1100) < From(1, 0) && From(1, 0) < From(2, 0, 1400));                      // both count
        Assert.True(From(1, 0) < From(0, 0) && From(1, 0) < From(1, 1) && From(1, 1) < From(0, 2));
        Assert.True(From(11, 2, 2000) <= Matchmaker.RatingReach(30));                                     // rather than nobody
    }

    [Fact]
    public void Dashboard_keeps_peaks_and_sums_what_ended()
    {
        var m = new HsServer.Admin.Dashboard.Minute(1000, 3, 1, 2, 12.5, 400, 1);
        Assert.Equal(m, HsServer.Admin.Dashboard.Minute.Parse(m.Line));
        Assert.Null(HsServer.Admin.Dashboard.Minute.Parse("1000,3,1")); // a line cut off by a crash
        const long now = 10_000_000;
        var day = Enumerable.Range(0, 2000).Select(i => m with { At = now - i * 60L, Online = i == 700 ? 9 : 1, Finished = 1 });
        var (step, points) = HsServer.Admin.Dashboard.Shorten(day, now, 24);
        Assert.Equal((480, 180), (step, points.Count));
        Assert.Equal((9, 1440), (points.Max(p => p.Online), points.Sum(p => p.Finished)));
        Assert.Equal(now, points[^1].At);
    }

    [Fact]
    public void Queue_pairs_the_nearest_rating_and_reaches_further_with_time()
    {
        var rating = new Dictionary<string, int> { ["low"] = 900, ["mid"] = 1080, ["high"] = 1500, ["me"] = 1100 };
        double reach = 0;
        Func<string, double?> From(string me) => w => Math.Abs(rating[me] - rating[w]) is var d && d <= reach ? d : null;
        var queue = new PairQueue<string>();
        foreach (string p in new[] { "low", "mid", "high" }) Assert.Null(queue.Enqueue("", p, From(p))); // too far apart: three wait at once
        reach = Matchmaker.RatingReach(0);
        Assert.Equal("mid", queue.Enqueue("", "me", From("me")));          // not "low", who waited longer
        reach = Matchmaker.RatingReach(10);
        Assert.Null(queue.Retry("high", From("high")));                    // 600 apart, 300 allowed
        Assert.Null(queue.Retry("mid", From("mid")));                      // already playing
        reach = Matchmaker.RatingReach(30);
        Assert.Equal("low", queue.Retry("high", From("high")));            // at the end anyone is better than nobody
        Assert.False(queue.Remove("high"));
    }

    [Theory]
    [InlineData(false)] // both only end their turns: the game ends by fatigue
    [InlineData(true)]  // both play cards and attack
    public async Task Two_clients_play_a_game_to_the_end(bool active)
    {
        CardDb cards = CardDb.Load(CardDb.FindDefaultDir(TestEnvironment.ProjectRoot));
        var setup = new EngineSetup
        {
            Cards = cards, Scenario = 260, Seed = 21, Rules = RulesEngine.Sabber, TurnTimer = false, Arena = true,
            GameSetupBody = PegasusPackets.Serialize(new GameSetup { Board = 8, MaxFriendlyMinionsPerPlayer = 7 }),
            Human = new PlayerSetup { HeroCardId = "HERO_01", Deck = Decks.BasicDeck(cards), AccountHi = 1, AccountLo = 2 },
            Opponent = new PlayerSetup { HeroCardId = "HERO_08", Deck = Decks.BasicDeck(cards), AccountHi = 1, AccountLo = 3 },
        };
        var allocations = new GameAllocations();
        var pvp = new PvpGame(setup);
        GameAllocation a = allocations.Allocate(260, null), b = allocations.Allocate(260, null);
        a.Pvp = b.Pvp = pvp;
        a.Seat = 1; b.Seat = 2;
        var won = new bool?[2];
        pvp.Finished[0] = o => { won[0] = o.Won; return Task.CompletedTask; };
        pvp.Finished[1] = o => { won[1] = o.Won; return Task.CompletedTask; };
        // the rated hook the matchmaker sets for an open-queue game (Lobby/Ratings.cs)
        string root = Path.Combine(Path.GetTempPath(), "hs-ratings-" + Guid.NewGuid().ToString("N"));
        var ratings = new HsServer.Lobby.Ratings(new HsServer.Lobby.AccountStore(root, new HsServer.Lobby.RecordedAccount(), null, null));
        foreach (string name in new[] { "ann", "bob" }) Directory.CreateDirectory(Path.Combine(root, name)); // (only accounts are rated)
        pvp.Result = ratings.Rated("Ann", "Bob", rated: true);
        var reported = new TaskCompletionSource(); // the clients see the end before the server has finished reporting it
        pvp.Release = () => reported.TrySetResult();
        int port = FreePort();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        Task server = new GameServer(allocations, new GameOptions(), port).RunAsync(cts.Token);

        var results = await Task.WhenAll(Bot(a, 1, port, active, cts.Token), Bot(b, 2, port, active, cts.Token));
        await reported.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cts.Cancel();
        try { await server; } catch (OperationCanceledException) { }

        output.WriteLine($"seat 1: {results[0]}; seat 2: {results[1]}; won: {won[0]} / {won[1]}");
        Assert.All(results, r => Assert.True(r.Over, "both clients must see the game end"));
        Assert.All(results, r => Assert.True(r.Mulligan is 3 or 4, "3 cards for the first player, 4 for the second"));
        Assert.Equal(7, results[0].Mulligan + results[1].Mulligan);
        Assert.NotNull(won[0]);
        Assert.NotNull(won[1]);
        Assert.NotEqual(won[0], won[1]); // one winner, one loser

        // rated once: the winner gains what the loser loses (16 between two new players), and it is on disk
        string winner = won[0] == true ? "Ann" : "Bob", loser = won[0] == true ? "Bob" : "Ann";
        ratings = new HsServer.Lobby.Ratings(new HsServer.Lobby.AccountStore(root, new HsServer.Lobby.RecordedAccount(), null, null)); // as after a restart
        Assert.Equal(1016, ratings.Of(winner).Rating);
        Assert.Equal(984, ratings.Of(loser).Rating);
        Assert.Equal((1, 1, 1, 0), (ratings.Of(winner).Games, ratings.Of(winner).Wins, ratings.Of(loser).Games, ratings.Of(loser).Wins));
        Assert.StartsWith($"1. {winner} 1016", ratings.Ladder());
        Assert.Contains("place 2 of 2", ratings.Status(loser));
        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public void Rating_moves_only_for_rated_games_between_two_accounts()
    {
        string root = Path.Combine(Path.GetTempPath(), "hs-ratings-" + Guid.NewGuid().ToString("N"));
        var ratings = new HsServer.Lobby.Ratings(new HsServer.Lobby.AccountStore(root, new HsServer.Lobby.RecordedAccount(), null, null));
        foreach (string name in new[] { "ann", "bob", "cid" }) Directory.CreateDirectory(Path.Combine(root, name)); // (only accounts are rated)
        Assert.Null(ratings.Rated("Ann", "Bob", rated: false));  // a friendly lobby
        Assert.Null(ratings.Rated("Ann", "ann", rated: true));   // one account on two devices
        Assert.Null(ratings.Rated("Ann", null, rated: true));
        Assert.Equal(1000, ratings.Of("Nobody").Rating);
        Assert.False(Directory.Exists(Path.Combine(root, "nobody")));  // looking a name up creates nothing
        Assert.Equal("no rated games yet", ratings.Ladder());

        Assert.Equal(0, HsServer.Lobby.Ratings.Delta(1000, 1000, 0.5));
        Assert.Equal(-HsServer.Lobby.Ratings.Delta(1000, 1400, 1), HsServer.Lobby.Ratings.Delta(1400, 1000, 0)); // zero-sum
        Assert.True(HsServer.Lobby.Ratings.Delta(1000, 1400, 1) > HsServer.Lobby.Ratings.Delta(1400, 1000, 1)); // an upset pays more

        ratings.Rated("Ann", "Bob", rated: true)(false, false);  // both heroes died: a draw between equals changes no rating
        Assert.Equal((1000, 1, 0), (ratings.Of("Ann").Rating, ratings.Of("Ann").Games, ratings.Of("Ann").Wins));
        ratings.Rated("Ann", "Bob", rated: true)(false, true);
        ratings.Rated("Bob", "Cid", rated: true)(true, false);
        Assert.Equal(3000, ratings.Of("Ann").Rating + ratings.Of("Bob").Rating + ratings.Of("Cid").Rating);
        Assert.StartsWith("1. Bob ", ratings.Ladder());
        Directory.Delete(root, recursive: true);
    }

    private sealed record BotResult(bool Over, int Mulligan, int Choices);

    // A client that keeps its mulligan and, each time it is asked, either ends the turn or (active) takes the last playable option.
    private static async Task<BotResult> Bot(GameAllocation game, int seat, int port, bool active, CancellationToken ct)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, port);
        var s = tcp.GetStream();
        await Write(s, new Handshake { GameHandle = game.GameHandle, Password = game.Password, ClientHandle = game.ClientHandle, Version = "test", Platform = new PegasusShared.Platform { Name = "test", UniqueDeviceIdentifier = "test" } });
        Assert.IsType<GameSetup>(await Read(s, ct));
        await Write(s, new GetGameState());

        int mulligan = 0, choices = 0;
        bool moved = true; // something happened since the last choice (otherwise it was refused)
        bool over = false;
        while (!over && choices < 4000)
        {
            IProtoBuf packet = await Read(s, ct);
            if (packet is PowerHistory history)
            {
                moved = true;
                over = history.List.Any(d => d.TagChange is { } t && t.Tag == (int)GAME_TAG.STATE && t.Value == (int)TAG_STATE.COMPLETE);
            }
            else if (packet is EntityChoices ec && ec.PlayerId == seat)
            {
                if (mulligan == 0) mulligan = ec.Entities.Count;
                await Write(s, new ChooseEntities { Id = ec.Id, Entities = ec.Entities.Take(Math.Max(ec.CountMin, Math.Min(ec.CountMax, ec.Entities.Count))).ToList() });
            }
            else if (packet is AllOptions options)
            {
                choices++;
                int index = 0, target = 0;
                // options again with nothing in between means the last choice was refused: end the turn instead
                if (active && moved)
                {
                    index = options.Options.FindLastIndex(o => o.Type_ == Option.Type.POWER && o.MainOption.PlayError == 0);
                    if (index < 0) index = 0;
                    else if (options.Options[index].MainOption.Targets.Count > 0) target = (options.Options[index].MainOption.Targets.LastOrDefault(t => t.PlayError == 0) ?? options.Options[index].MainOption.Targets.Last()).Id;
                }
                moved = false;
                await Write(s, new ChooseOption { Id = options.Id, Index = index, Target = target, SubOption = -1, Position = 0 });
            }
        }
        return new BotResult(over, mulligan, choices);
    }

    internal static async Task Write(NetworkStream s, IProtoBuf message)
    {
        byte[] body = PegasusPackets.Serialize(message);
        var frame = new byte[8 + body.Length];
        BinaryPrimitives.WriteInt32LittleEndian(frame, PegasusPackets.IdOf(message.GetType()));
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(4), body.Length);
        body.CopyTo(frame, 8);
        await s.WriteAsync(frame);
    }

    internal static async Task<IProtoBuf> Read(NetworkStream s, CancellationToken ct)
    {
        var head = new byte[8];
        await s.ReadExactlyAsync(head, ct);
        int type = BinaryPrimitives.ReadInt32LittleEndian(head);
        var body = new byte[BinaryPrimitives.ReadInt32LittleEndian(head.AsSpan(4))];
        await s.ReadExactlyAsync(body, ct);
        return PegasusPackets.Deserialize(PegasusPackets.TypeFor(type, "PegasusGame"), body);
    }

    internal static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }
}
