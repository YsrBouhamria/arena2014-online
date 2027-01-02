using Blizzard.GameService.Protocol;
using Blizzard.GameService.Protocol.Account.V2;
using Blizzard.GameService.Protocol.Matchmaking.V2;
using Blizzard.GameService.Protocol.Matchmaking.V2.Client;
using HsServer.Lobby;
using HsServer.Protocol;

namespace HsServer.Game;

/// <summary>What the client queued for: game-level "scenario"/"type" plus its player attributes "deck"/"hero_card_id".</summary>
internal sealed record QueueRequest(long Scenario, long GameType, long DeckId, long HeroCardDbId, PlayerAccount Player = null);

/// <summary>
/// QueueMatchmaking → allocate a game → QueueEntry + QueueMatchmakingResponse + MatchmakingResult (connect info),
/// mirroring the live server's sequence. The game is served by <see cref="GameServer"/> on loopback.
/// </summary>
internal sealed class Matchmaker(
    GameAllocations allocations, IReadOnlyList<RecordedMatch> matches, int gamePort,
    Func<QueueRequest, EngineSetup> engineFactory = null, Func<QueueRequest, GameOutcome, Task> gameOver = null, Ratings ratings = null,
    string gamesDir = null) : IMatchmaker
{
    private long nextRequestId = DateTime.UtcNow.Ticks;

    public async Task HandleAsync(LobbySession session, Header header, BgsFrame frame, CancellationToken ct)
    {
        if (header.MethodId == 3) // local addition: Cancel
        {
            // Without the QueueExit the client counts itself as queued for good: its next PLAY cancels again instead of searching
            // (GamesMatchmakingApi.IsQueuedForMatchmaking). Already paired: nothing is removed, the MatchmakingResult ends the search.
            Waiting left = waiting.Items().Select(w => w.Item).FirstOrDefault(w => w.Session == session);
            bool gone = left != null && waiting.Remove(left);
            await session.ReplyAsync(header, new NoData());
            if (gone) await session.NotifyAsync(Lobby.BgsRoutes.MatchmakingListener, 2, new QueueExitNotification { RequestId = left.RequestId });
            Log.Info("matchmaking", $"{session.Player?.Name ?? "?"} cancelled the search{(gone ? "" : ", but was not waiting any more")}");
            return;
        }
        if (header.MethodId != 1)
        {
            Log.Warn("matchmaking", $"method {header.MethodId} not implemented");
            await session.ReplyAsync(header, new NoData());
            return;
        }
        var request = frame.Decode<QueueMatchmakingRequest>();
        long scenario = request.Options?.CreationProperties?.Attributes.FirstOrDefault(a => a.Name == "scenario")?.Value?.IntValue ?? 0;
        long gameType = request.Options?.CreationProperties?.Attributes.FirstOrDefault(a => a.Name == "type")?.Value?.IntValue ?? 0;

        var playerAttributes = request.Options?.Players.FirstOrDefault()?.Attributes;
        long PlayerInt(string name) => playerAttributes?.FirstOrDefault(a => a.Name == name)?.Value?.IntValue ?? 0;
        var queued = new QueueRequest(scenario, gameType, PlayerInt("deck"), PlayerInt("hero_card_id"), session.Player);

        EngineSetup engine = engineFactory?.Invoke(queued);
        RecordedMatch match = engine != null ? null : matches.LastOrDefault(m => m.Scenario == scenario) ?? matches.LastOrDefault();
        if (engine == null && match == null)
        {
            Log.Warn("matchmaking", $"no recorded match to replay (scenario {scenario}) and engine disabled");
            await session.ReplyAsync(header, new NoData(), status: 3);
            return;
        }
        var requestId = new RequestId { Id = (ulong)Interlocked.Increment(ref nextRequestId) };
        GameAccountHandle player = request.Options?.Players.FirstOrDefault()?.GameAccount;

        var entry = new QueueEntryNotification { RequestId = requestId, WaitTimes = new QueueWaitTimes { MinWaitS = 0, MaxWaitS = 1 } };
        if (player != null) { entry.Members.Add(player); entry.RequestInitiator = player; }
        await session.NotifyAsync(Lobby.BgsRoutes.MatchmakingListener, 1, entry);
        await session.ReplyAsync(header, new QueueMatchmakingResponse { RequestId = requestId });

        // local addition (friend play): with the server open to the network (run-local.bat host <address>), two players who
        // queue for the Arena are matched against each other, the nearest record and rating first (Apart; the allowed distance
        // grows while they wait: RatingReach). Who is alone goes on waiting: no computer opponent.
        // Players who share a lobby (ArenaLobbies) are only matched with each other and wait for each other without a limit, also
        // when the friend has yet to join it (the launcher's PLAY searches as soon as the game is open).
        if (engine != null && engine.Rules == RulesEngine.Sabber && engine.Arena &&
            (ArenaLobbies.Shared.CodeOf(queued.Player?.Name) != null || Program.TwoPlayers || Program.OnlinePlayers() >= 2))
        {
            waiting.RemoveWhere(w => !w.Session.Open || w.Session == session);
            await QueueAsync(new Waiting(session, requestId, queued, engine, ratings?.Of(queued.Player?.Name ?? "").Rating ?? 0,
                ArenaDrafts.Shared?.Record(queued.Player?.Name) ?? default, DateTime.UtcNow));
            return;
        }
        await StartAsync(session, requestId, queued, engine, match);
    }

    private async Task QueueAsync(Waiting me)
    {
        string name = me.Queued.Player?.Name, lobby = ArenaLobbies.Shared.CodeOf(name);
        Waiting other = waiting.Enqueue(lobby ?? "", me, w => Distance(me, w, lobby != null));
        if (other != null) { await StartTwoPlayersAsync(other, me, rated: lobby == null); return; }
        Log.Info("matchmaking", lobby != null ? $"{name ?? "?"} waits for the other player of lobby {lobby}"
            : $"{name ?? "?"} waits for another Arena player");
        _ = Task.Run(() => WaitAsync(me, lobby));
    }

    /// <summary>A two-player game ended (Admin/Dashboard.cs listens).</summary>
    internal Action<Admin.FinishedGame> GameEnded;

    internal sealed record Searcher(string Name, int Wins, int Losses, int Rating, double Seconds, bool Lobby);
    internal List<Searcher> Searching() => waiting.Items().Where(w => w.Item.Session.Open).Select(w => new Searcher(w.Item.Queued.Player?.Name ?? "?",
        w.Item.Record.Wins, w.Item.Record.Losses, w.Item.Rating, (DateTime.UtcNow - w.Item.Since).TotalSeconds, w.Key.Length > 0)).ToList();

    internal sealed record Match(string One, string Two, string HeroOne, string HeroTwo, string StateOne, string StateTwo, int Turn, int? ToAct, double Seconds, string Kind);
    private IEnumerable<GameAllocation> Going => allocations.All.Where(a => a.Seat == 1 && a.Pvp is { Resumable: true } || a.Pvp == null && a.Game is { Resumable: true });
    internal int RunningCount => Going.Count();
    internal List<Match> Running() => Going.OrderBy(a => a.GameHandle)
        .Select(a =>
        {
            if (a.Pvp == null) return new Match(a.Player, "Computer", a.Engine?.Human.HeroCardId, a.Engine?.Opponent.HeroCardId, "playing", "playing", 0, null, 0, "Computer");
            string other = allocations.All.FirstOrDefault(b => b.Pvp == a.Pvp && b.Seat == 2)?.Player;
            return a.Pvp.Look() is not { } v ? new Match(a.Player, other, null, null, "no answer from the game", "no answer from the game", 0, null, 0, "")
                : new Match(a.Player, other, v.HeroOne, v.HeroTwo, v.StateOne, v.StateTwo, v.Turn, v.ToAct, v.Seconds, a.Pvp.Result != null ? "Rated" : "Friendly");
        }).ToList();

    internal bool Waits(string player) => waiting.Has(w => w.Session.Open && player.Equals(w.Queued.Player?.Name, StringComparison.OrdinalIgnoreCase));

    private sealed record Waiting(LobbySession Session, RequestId RequestId, QueueRequest Queued, EngineSetup Engine, int Rating, (int Wins, int Losses) Record, DateTime Since);
    private readonly PairQueue<Waiting> waiting = new();

    /// <summary>How far apart two players are, in rating points: each win and each loss their runs differ by counts as 150. So the
    /// same record comes first, then a neighbouring one (2-0 and 1-0, some seconds later) over a rating far away.</summary>
    internal static double Apart(int rating, (int Wins, int Losses) record, int otherRating, (int Wins, int Losses) other) =>
        Math.Abs(rating - otherRating) + 150 * (Math.Abs(record.Wins - other.Wins) + Math.Abs(record.Losses - other.Losses));

    /// <summary>How far apart two players may be after the longer of the two waits: 100, 20 more each second, and anyone
    /// after 29 s (a player far away is a better opponent than none).</summary>
    internal static double RatingReach(double waitedSeconds) =>
        waitedSeconds >= 29 ? double.PositiveInfinity : 100 + 20 * Math.Max(0, waitedSeconds);

    private static double? Distance(Waiting me, Waiting other, bool lobby)
    {
        if (other.Session == me.Session || !other.Session.Open) return null;
        if (me.Queued.Player != null && me.Queued.Player == other.Queued.Player) return null; // one account on two devices
        double apart = lobby ? 0 : Apart(me.Rating, me.Record, other.Rating, other.Record);
        double waited = (DateTime.UtcNow - (me.Since < other.Since ? me.Since : other.Since)).TotalSeconds;
        return apart <= RatingReach(waited) ? apart : null;
    }

    // Each second: a player who went into or out of a lobby meanwhile waits there instead. In the open queue: look again, as the
    // allowed distance grows, until someone comes or the player leaves.
    private async Task WaitAsync(Waiting me, string lobby)
    {
        try
        {
            while (true)
            {
                await Task.Delay(1000);
                if (ArenaLobbies.Shared.CodeOf(me.Queued.Player?.Name) != lobby)
                {
                    if (waiting.Remove(me) && me.Session.Open) await QueueAsync(me with { Since = DateTime.UtcNow });
                    return;
                }
                if (!me.Session.Open) { waiting.Remove(me); return; }
                if (!waiting.Has(w => w == me)) return; // paired by the other one, or left the queue
                if (lobby == null && waiting.Retry(me, w => Distance(me, w, false)) is { } other) { await StartTwoPlayersAsync(other, me, rated: true); return; }
            }
        }
        catch (Exception e) { Log.Error("matchmaking", "starting the game failed: " + e); }
    }

    // One player's game against the engine (or a replay): allocate it and tell the client where to connect.
    private async Task StartAsync(LobbySession session, RequestId requestId, QueueRequest queued, EngineSetup engine, RecordedMatch match)
    {
        allocations.DropUnclaimed(session.Player?.Name);
        GameAllocation game = allocations.Allocate(queued.Scenario, match, engine);
        game.Player = session.Player?.Name;
        game.GameType = queued.GameType;
        if (engine != null && gameOver != null) game.Finished = outcome => gameOver(queued, outcome);
        await SendResultAsync(session, requestId, game);
        Log.Info("matchmaking", $"type {queued.GameType} scenario {queued.Scenario} deck {queued.DeckId} -> game {game.GameHandle} " +
                                (engine != null ? $"(engine: {engine.Human.HeroCardId} [{engine.Human.Deck.Count} cards] vs {engine.Opponent.HeroCardId})" : $"(replay {match})"));
    }

    // local addition (friend play): one game for both players; who sits in seat 1 (and goes first) is random.
    private async Task StartTwoPlayersAsync(Waiting first, Waiting second, bool rated)
    {
        var (a, b) = Random.Shared.Next(2) == 0 ? (first, second) : (second, first);
        var setup = new EngineSetup
        {
            Cards = a.Engine.Cards, Scenario = a.Engine.Scenario, Rules = RulesEngine.Sabber, GameSetupBody = a.Engine.GameSetupBody,
            Human = a.Engine.Human, Opponent = b.Engine.Human, TurnTimer = true, Arena = true,
        };
        GameAllocation ga = allocations.Allocate(a.Queued.Scenario, null), gb = allocations.Allocate(b.Queued.Scenario, null);
        PvpGame pvp = Wire(new PvpGame(setup), ga, gb, a.Queued, b.Queued, rated);
        if (gamesDir != null)
            pvp.Journal = GameJournal.Create(gamesDir, new GameJournal.Header(DateTime.UtcNow, setup.Seed, setup.Scenario, setup.GameSetupBody, rated,
                GameJournal.SeatOf(ga, a.Queued, setup.Human), GameJournal.SeatOf(gb, b.Queued, setup.Opponent)));
        pvp.Open($"g{ga.GameHandle}/{gb.GameHandle}"); // from now on someone who never comes loses (PvpGame.StartWindow)
        foreach (var (w, game) in new[] { (a, ga), (b, gb) })
            try { await SendResultAsync(w.Session, w.RequestId, game); }
            catch (Exception e) { Log.Warn("matchmaking", $"{w.Queued.Player?.Name ?? "?"} left the lobby before the game: {e.Message}"); } // the other one still plays
        Log.Info("matchmaking", $"two players: {a.Queued.Player?.Name ?? "?"} ({setup.Human.HeroCardId}, {a.Record.Wins}-{a.Record.Losses}, {a.Rating}) vs " +
                                $"{b.Queued.Player?.Name ?? "?"} ({setup.Opponent.HeroCardId}, {b.Record.Wins}-{b.Record.Losses}, {b.Rating}) " +
                                $"-> games {ga.GameHandle} / {gb.GameHandle}{(pvp.Result != null ? " (rated)" : "")}");
    }

    // What both a new and a restored game need: who sits where, and what happens when it ends.
    private PvpGame Wire(PvpGame pvp, GameAllocation ga, GameAllocation gb, QueueRequest a, QueueRequest b, bool rated)
    {
        ga.Pvp = gb.Pvp = pvp;
        ga.Seat = 1; gb.Seat = 2;
        ga.GameType = a.GameType; gb.GameType = b.GameType;
        ga.Player = a.Player?.Name; gb.Player = b.Player?.Name; // the login offers the game back after a lost connection
        if (gameOver != null)
        {
            pvp.Finished[0] = outcome => gameOver(a, outcome);
            pvp.Finished[1] = outcome => gameOver(b, outcome);
        }
        pvp.Result = ratings?.Rated(ga.Player, gb.Player, rated);
        pvp.Ended = (winner, v) => GameEnded?.Invoke(new(DateTime.UtcNow, ga.Player, v.HeroOne, gb.Player, v.HeroTwo, winner, v.Turn, v.Seconds / 60, pvp.Result != null));
        pvp.Release = () => { allocations.Remove(ga); allocations.Remove(gb); };
        return pvp;
    }

    /// <summary>The two-player games a stopped server left behind, played again from their journals up to where they were. Both
    /// players then have the reconnect window to come back. A game that can't be restored ends without a result.</summary>
    public void Restore(Engine.CardDb cards, AccountStore accounts)
    {
        foreach (GameJournal journal in GameJournal.Left(gamesDir))
        {
            try
            {
                var h = journal.Start;
                if (DateTime.UtcNow - journal.LastWrite > GameJournal.KeepFor) throw new InvalidDataException("too long ago");
                var setup = new EngineSetup
                {
                    Cards = cards, Scenario = h.Scenario, Rules = RulesEngine.Sabber, GameSetupBody = h.GameSetupBody, Seed = h.Seed,
                    Human = h.One.Setup, Opponent = h.Two.Setup, TurnTimer = true, Arena = true,
                };
                GameAllocation ga = h.One.Allocation(), gb = h.Two.Allocation();
                PvpGame pvp = Wire(new PvpGame(setup), ga, gb, h.One.Queued(accounts), h.Two.Queued(accounts), h.Rated);
                pvp.Replay(journal, $"g{ga.GameHandle}/{gb.GameHandle}");
                allocations.Restore(ga);
                allocations.Restore(gb);
                Log.Info("matchmaking", $"game restored: {ga.Player ?? "?"} vs {gb.Player ?? "?"} -> games {ga.GameHandle} / {gb.GameHandle}, {journal.Moves.Count} moves");
            }
            catch (Exception e)
            {
                Log.Warn("matchmaking", $"a two-player game from before the restart ends without a result: {e.Message}");
                journal.Delete();
            }
        }
    }

    private async Task SendResultAsync(LobbySession session, RequestId requestId, GameAllocation game)
    {
        var connect = new ConnectInfo { Address = new Blizzard.GameService.Protocol.Address { Address_ = session.GameHost, Port = (uint)(session.GamePort ?? gamePort) } };
        connect.Attributes.Add(Attr("token", game.Password));
        connect.Attributes.Add(Attr("version", "hsserver"));
        connect.Attributes.Add(Attr("game", game.GameHandle));
        connect.Attributes.Add(Attr("player", 0));
        connect.Attributes.Add(Attr("id", game.ClientHandle));
        await session.NotifyAsync(Lobby.BgsRoutes.MatchmakingListener, 5, new MatchmakingResultNotification
        {
            RequestId = requestId, Result = 0, ConnectInfo = connect,
            GameHandle = new GameHandle { GameInstanceId = (ulong)game.GameHandle, MatchmakerGuid = 1, GameServerGuid = 1 },
        });
    }

    /// <summary>The matchmaking BnetGameType as the PegasusShared.GameType of the player records and the rejoin offer
    /// (practice = GT_VS_AI). The two number differently: casual wild, 31, offered as it is was a Mercenaries type to the
    /// client, which then waited for Mercenaries data instead of rejoining (real client, 2026-12-28).</summary>
    internal static int ClientGameType(long bnetGameType) => bnetGameType switch
    {
        2 or 30 => (int)PegasusShared.GameType.GT_RANKED,
        10 or 31 => (int)PegasusShared.GameType.GT_CASUAL,
        16 => (int)PegasusShared.GameType.GT_TAVERNBRAWL,
        17 => (int)PegasusShared.GameType.GT_TB_1P_VS_AI,
        18 => (int)PegasusShared.GameType.GT_TB_2P_COOP,
        _ => (int)PegasusShared.GameType.GT_VS_AI,
    };

    /// <summary>
    /// A4: the login's DisconnectedGame for the player's unfinished engine game. The client builds its game-server info
    /// from it (NetCache.OnDisconnectedGame: address, port, game handle, client handle, password, scenario, game type,
    /// format) and rejoins it from login (ReconnectMgr.ReconnectToGameFromLogin).
    /// </summary>
    public PegasusShared.GameConnectionInfo Unfinished(PlayerAccount player)
    {
        GameAllocation game = allocations.Unfinished(player?.Name);
        if (game == null) return null;
        return new PegasusShared.GameConnectionInfo
        {
            Address = "127.0.0.1", /* (LobbySession fills in this client's) */ Port = gamePort, GameHandle = game.GameHandle, ClientHandle = game.ClientHandle,
            AuroraPassword = game.Password, Scenario = (int)game.Scenario, GameType = (PegasusShared.GameType)ClientGameType(game.GameType),
            FormatType = PegasusShared.FormatType.FT_WILD, Version = "hsserver",
        };
    }

    private static Blizzard.GameService.Protocol.V2.Attribute Attr(string name, string value) =>
        new() { Name = name, Value = new Blizzard.GameService.Protocol.V2.Variant { StringValue = value } };

    private static Blizzard.GameService.Protocol.V2.Attribute Attr(string name, long value) =>
        new() { Name = name, Value = new Blizzard.GameService.Protocol.V2.Variant { IntValue = value } };
}
