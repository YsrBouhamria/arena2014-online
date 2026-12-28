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
    Func<QueueRequest, EngineSetup> engineFactory = null, Func<QueueRequest, GameOutcome, Task> gameOver = null, Ratings ratings = null) : IMatchmaker
{
    private long nextRequestId = DateTime.UtcNow.Ticks;

    public async Task HandleAsync(LobbySession session, Header header, BgsFrame frame, CancellationToken ct)
    {
        if (header.MethodId != 1)
        {
            waiting.RemoveWhere(w => w.Session == session); // local addition: left the queue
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
        // queue for the Arena are matched against each other; a player nobody joins within FriendWaitSeconds plays the AI.
        // Players who share a lobby (ArenaLobbies) are only matched with each other and wait for each other without a limit.
        string lobby = ArenaLobbies.Shared.CodeOf(queued.Player?.Name);
        if (lobby != null && ArenaLobbies.Shared.Members(lobby).Count < ArenaLobbies.Size) lobby = null; // alone in it: the open queue
        if (engine != null && engine.Rules == RulesEngine.Sabber && engine.Arena &&
            (lobby != null || Program.TwoPlayers || Program.OnlinePlayers() >= 2))
        {
            var me = new Waiting(session, requestId, queued, engine);
            // ponytail: the open queue pairs the first two players, whatever their ratings; pair by rating distance once
            // there are enough players that more than one waits at a time
            Waiting other = waiting.Enqueue(lobby ?? "", me, w => w.Session != session && w.Session.Open &&
                !string.Equals(w.Queued.Player?.Name, queued.Player?.Name, StringComparison.OrdinalIgnoreCase)); // one account on two devices
            if (other != null) { await StartTwoPlayersAsync(other, me, rated: lobby == null); return; }
            if (lobby != null)
            {
                Log.Info("matchmaking", $"{queued.Player?.Name ?? "?"} waits for the other player of lobby {lobby}");
                return;
            }
            Log.Info("matchmaking", $"{queued.Player?.Name ?? "?"} waits up to {FriendWaitSeconds} s for another Arena player");
            _ = Task.Run(async () =>
            {
                await Task.Delay(TimeSpan.FromSeconds(FriendWaitSeconds));
                if (!waiting.Remove(me)) return;
                try { await StartAsync(me.Session, me.RequestId, me.Queued, me.Engine, null); }
                catch (Exception e) { Log.Error("matchmaking", "starting the game against the AI failed: " + e); }
            });
            return;
        }
        await StartAsync(session, requestId, queued, engine, match);
    }

    private const int FriendWaitSeconds = 30;
    private sealed record Waiting(LobbySession Session, RequestId RequestId, QueueRequest Queued, EngineSetup Engine);
    private readonly PairQueue<Waiting> waiting = new();

    // One player's game against the engine (or a replay): allocate it and tell the client where to connect.
    private async Task StartAsync(LobbySession session, RequestId requestId, QueueRequest queued, EngineSetup engine, RecordedMatch match)
    {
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
            Human = a.Engine.Human, Opponent = b.Engine.Human, TurnTimer = false, Arena = true,
        };
        var pvp = new PvpGame(setup);
        GameAllocation ga = allocations.Allocate(a.Queued.Scenario, null), gb = allocations.Allocate(b.Queued.Scenario, null);
        ga.Pvp = gb.Pvp = pvp;
        ga.Seat = 1; gb.Seat = 2;
        ga.GameType = a.Queued.GameType; gb.GameType = b.Queued.GameType;
        if (gameOver != null)
        {
            pvp.Finished[0] = outcome => gameOver(a.Queued, outcome);
            pvp.Finished[1] = outcome => gameOver(b.Queued, outcome);
        }
        pvp.Result = ratings?.Rated(a.Queued.Player?.Name, b.Queued.Player?.Name, rated);
        pvp.Release = () => { allocations.Remove(ga); allocations.Remove(gb); };
        await SendResultAsync(a.Session, a.RequestId, ga);
        await SendResultAsync(b.Session, b.RequestId, gb);
        Log.Info("matchmaking", $"two players: {a.Queued.Player?.Name ?? "?"} ({setup.Human.HeroCardId}) vs {b.Queued.Player?.Name ?? "?"} ({setup.Opponent.HeroCardId}) " +
                                $"-> games {ga.GameHandle} / {gb.GameHandle}{(pvp.Result != null ? " (rated)" : "")}");
    }

    private async Task SendResultAsync(LobbySession session, RequestId requestId, GameAllocation game)
    {
        var connect = new ConnectInfo { Address = new Blizzard.GameService.Protocol.Address { Address_ = session.GameHost, Port = (uint)gamePort } };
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
            Address = Program.PublicHost, Port = gamePort, GameHandle = game.GameHandle, ClientHandle = game.ClientHandle,
            AuroraPassword = game.Password, Scenario = (int)game.Scenario, GameType = (PegasusShared.GameType)game.GameType,
            FormatType = PegasusShared.FormatType.FT_WILD, Version = "hsserver",
        };
    }

    private static Blizzard.GameService.Protocol.V2.Attribute Attr(string name, string value) =>
        new() { Name = name, Value = new Blizzard.GameService.Protocol.V2.Variant { StringValue = value } };

    private static Blizzard.GameService.Protocol.V2.Attribute Attr(string name, long value) =>
        new() { Name = name, Value = new Blizzard.GameService.Protocol.V2.Variant { IntValue = value } };
}
