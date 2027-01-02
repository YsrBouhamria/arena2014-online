using HsServer.Protocol;
using PegasusGame;

namespace HsServer.Game;

/// <summary>
/// Local addition (not upstream OpenHS): a game between two connected players (see <see cref="Sabber.PvpEngineGame"/>).
/// The game starts when both clients have asked for it, or without the one who has not come after <see cref="StartWindow"/>
/// (who then has the reconnect window left, like someone who lost the connection). Turns and the mulligan are timed (the rope: RopeClock, one per
/// seat), and a player whose connection ends has <see cref="ReconnectWindow"/> to come back (the same handshake again)
/// before conceding; their turns keep running out meanwhile.
/// </summary>
internal sealed class PvpGame(EngineSetup setup)
{
    private static readonly int Ping = PegasusPackets.IdOf<PegasusGame.Ping>();
    private static readonly int Pong = PegasusPackets.IdOf<PegasusGame.Pong>();
    private static readonly int GetGameState = PegasusPackets.IdOf<PegasusGame.GetGameState>();
    private static readonly int ChooseEntities = PegasusPackets.IdOf<PegasusGame.ChooseEntities>();
    private static readonly int ChooseOption = PegasusPackets.IdOf<PegasusGame.ChooseOption>();
    private static readonly int Concede = PegasusPackets.IdOf<PegasusGame.Concede>();

    private readonly Sabber.PvpEngineGame game = new(setup);
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly GameConnection[] connections = new GameConnection[2];
    private readonly bool[] ready = new bool[2];
    private bool reported;
    private DateTime started;

    /// <summary>How long a player who lost the connection can come back before conceding (the client itself retries for
    /// 60 s from the game; after that it takes a client restart and a login). Our choice, not live's.</summary>
    internal TimeSpan ReconnectWindow = TimeSpan.FromSeconds(120);
    /// <summary>Both players' time for the mulligan. Our choice: live's is not recorded.</summary>
    internal static readonly TimeSpan MulliganTime = TimeSpan.FromSeconds(80);
    /// <summary>How long the first player waits for the other one's client before the game starts anyway. Below the client's own
    /// limit for a silent game (GameSetup.DisconnectWhenStuckSeconds, 120).</summary>
    internal static readonly TimeSpan StartWindow = TimeSpan.FromSeconds(60);
    internal Func<DateTime> Now = () => DateTime.UtcNow; // tests run the clock fast
    internal TimeSpan TickEvery = TimeSpan.FromMilliseconds(250);
    private readonly RopeClock[] clocks = { new(), new() }; // per seat: an idle turn shortens that player's next one
    private readonly DateTime?[] leftAt = new DateTime?[2];
    private readonly List<TurnTimer> timers = new(); // rope packets to send, to both players
    private DateTime? mulliganEnds;
    private bool mulliganRope;

    private DateTime startBy;
    private int open;

    /// <summary>Not over: a player who lost the connection can join it again (the login offers it).</summary>
    public bool Resumable => !reported && !game.Over;

    /// <summary>The game's record for a server restart; null = none (tests).</summary>
    public GameJournal Journal { get; set; }

    private bool Do(GameJournal.Move move)
    {
        if (!game.Apply(move)) return false;
        try { Journal?.Add(move with { Check = game.Check() }); }
        catch (Exception e) // (a full disk, say) the game goes on; it just would not survive a restart
        {
            Log.Error("game", "the game's journal failed: " + e);
            Journal = null;
        }
        return true;
    }

    /// <summary>Start the game's clock: from now on the players are expected. (Also done by the first connection.)</summary>
    public void Open(string id)
    {
        if (Interlocked.Exchange(ref open, 1) != 0) return;
        startBy = Now() + StartWindow;
        _ = Task.Run(() => TickLoopAsync(id));
    }

    /// <summary>After a server restart: play the journal's moves again; then both players are away, as after a lost connection.</summary>
    public void Replay(GameJournal journal, string id)
    {
        foreach (var move in journal.Moves)
            if (!game.Apply(move) || game.Check() != move.Check) throw new InvalidDataException($"it plays out differently at {move.Do}");
        if (game.Started)
        {
            game.Drain(1); // (a player who comes back gets the whole position)
            game.Drain(2);
            leftAt[0] = leftAt[1] = Now();
        }
        started = journal.Start.At;
        Journal = journal;
        Open(id);
    }

    /// <summary>Called once per seat when the game ends (index 0 = seat 1).</summary>
    public readonly Func<GameOutcome, Task>[] Finished = new Func<GameOutcome, Task>[2];
    /// <summary>Called once when the game ends: did seat 1 win, did seat 2 win (neither = a draw). Lobby/Ratings.cs.</summary>
    public Action<bool, bool> Result { get; set; }
    /// <summary>Called once when the game ends, with what there is to show of it: who won (1, 2, 0 = a draw, null = no result).</summary>
    public Action<int?, View> Ended { get; set; }

    /// <summary>What the dashboard shows of a game. State: "playing", or why not.</summary>
    internal sealed record View(string HeroOne, string HeroTwo, string StateOne, string StateTwo, int Turn, int? ToAct, double Seconds);

    /// <summary>The game now, or null when it did not let anyone look for half a second (a long move, or it hangs).</summary>
    public View Look()
    {
        if (!gate.Wait(500)) return null;
        try { return Seen(); }
        finally { gate.Release(); }
    }

    private View Seen()
    {
        string State(int i) => leftAt[i] is { } left ? $"away, {Math.Max(0, (ReconnectWindow - (Now() - left)).TotalSeconds):0} s left to come back"
            : connections[i] == null || !ready[i] ? "still loading" : "playing";
        return new(setup.Human.HeroCardId, setup.Opponent.HeroCardId, State(0), State(1), game.Turn, game.Clock?.Seat,
            started == default ? 0 : (DateTime.UtcNow - started).TotalSeconds);
    }

    /// <summary>The game is over: nobody can join it any more.</summary>
    public Action Release { get; set; }

    public async Task RunAsync(GameConnection connection, int seat, string id, CancellationToken ct)
    {
        Open(id);
        await gate.WaitAsync(ct);
        connections[seat - 1] = connection;
        ready[seat - 1] = false; // until it asks for the game: a client that has not gets no game packets
        leftAt[seat - 1] = null;
        gate.Release();
        try
        {
            await connection.WriteAsync(PegasusPackets.IdOf<GameSetup>(), setup.GameSetupBody, ct);
            while (!ct.IsCancellationRequested)
            {
                var (type, body) = await connection.ReadAsync(ct);
                if (type == Ping) { await connection.WriteAsync(Pong, Array.Empty<byte>(), ct); continue; }
                await gate.WaitAsync(ct);
                try
                {
                    Handle(seat, type, body, id);
                    await FlushAsync();
                    if (game.Over && !reported) await ReportAsync(id);
                }
                finally { gate.Release(); }
            }
        }
        finally
        {
            await gate.WaitAsync(CancellationToken.None);
            try
            {
                if (connections[seat - 1] == connection) // not replaced by the same player's new connection
                {
                    connections[seat - 1] = null;
                    ready[seat - 1] = false;
                    if (game.Started && !game.Over)
                    {
                        leftAt[seat - 1] = Now();
                        Log.Info(id, $"player {seat} lost the connection: {ReconnectWindow.TotalSeconds:0} s to come back");
                    }
                }
                if (game.Over && !reported) await ReportAsync(id);
            }
            catch (Exception e) { Log.Error(id, "ending the two-player game failed: " + e); }
            finally { gate.Release(); }
        }
    }

    // Local addition: asking for the whole game again and moves the rules refuse each write a line to the journal or the log, so
    // a client that sends them in a loop would fill the disk. A real game has a handful; at MostWasted the player concedes, and
    // what they send after that is dropped unseen.
    internal const int MostWasted = 200;
    private readonly int[] wasted = new int[2];

    private bool Wasted(int seat, string id)
    {
        if (++wasted[seat - 1] < MostWasted) return false;
        if (wasted[seat - 1] == MostWasted)
        {
            Log.Warn(id, $"player {seat} floods the game: conceded");
            if (game.Started && !game.Over) Do(new("concede", seat));
        }
        return true;
    }

    private void Handle(int seat, int type, byte[] body, string id)
    {
        if (wasted[seat - 1] >= MostWasted) return;
        if (type == GetGameState)
        {
            if (Wasted(seat, id)) return;
            ready[seat - 1] = true;
            if (game.Started) Do(new("resume", seat));
            else if (ready[0] && ready[1]) Start(id);
            else Log.Info(id, $"player {seat} is ready; waiting for the other player");
        }
        else if (!game.Started) { }
        else if (type == ChooseEntities)
        {
            var choice = PegasusPackets.Deserialize<PegasusGame.ChooseEntities>(body);
            if (!Do(new("choose", seat, choice.Id, Entities: choice.Entities)) && !Wasted(seat, id)) Log.Warn(id, $"player {seat}: entity choice {choice.Id} matches no open choice");
        }
        else if (type == ChooseOption)
        {
            var choice = PegasusPackets.Deserialize<PegasusGame.ChooseOption>(body);
            var before = game.Clock;
            if (!Do(new("option", seat, choice.Id, choice.Index, choice.Target, choice.Position, choice.SubOption)))
            {
                if (Wasted(seat, id)) return;
                Log.Warn(id, $"player {seat}: option rejected: id {choice.Id} index {choice.Index} target {choice.Target}");
                Do(new("resend", seat));
            }
            else if (before is var (turnOf, was) && turnOf == seat)
            {
                // an action: a fast fuse (their last turn ran out idle) goes back to the whole turn; or they ended the turn
                if (game.Clock is var (nowOf, isNow) && nowOf == seat && isNow.Turn == was.Turn)
                {
                    if (clocks[seat - 1].Acted(Now()) is { } hide) timers.Add(hide);
                }
                else clocks[seat - 1].EndedByPlayer();
            }
        }
        else if (type == Concede)
        {
            if (game.Over) { Wasted(seat, id); return; } // (no journal or log line for each one sent after the end)
            Log.Info(id, $"player {seat} conceded");
            Do(new("concede", seat));
        }
    }

    private void Start(string id)
    {
        started = DateTime.UtcNow;
        Do(new("start"));
        Log.Info(id, $"two-player game started: {game.Describe}");
    }

    // Each player's queued packets to their connection; a connection that is gone drops them.
    private async Task FlushAsync()
    {
        if (!game.Started) return;
        for (int i = 0; i < 2; i++)
            foreach (IProtoBuf packet in timers.Concat(game.Drain(i + 1)))
            {
                GameConnection to = connections[i];
                if (to == null || !ready[i]) continue; // (gets the whole position when it asks)
                try { await to.WriteAsync(PegasusPackets.IdOf(packet.GetType()), PegasusPackets.Serialize(packet), CancellationToken.None); }
                catch (Exception e) when (e is IOException or ObjectDisposedException) { } // its read loop ends and starts the reconnect window
            }
        timers.Clear();
    }

    // The game's own clock: a stalling or disconnected player sends nothing, so nothing else would wake the game.
    // ponytail: one polling task per game; a shared timer wheel if thousands of games run at once
    private async Task TickLoopAsync(string id)
    {
        while (!reported)
        {
            await Task.Delay(TickEvery);
            await gate.WaitAsync();
            try
            {
                if (reported) return;
                Tick(id, Now());
                if (reported) return;
                await FlushAsync();
                if (game.Over) await ReportAsync(id);
            }
            catch (Exception e) { Log.Error(id, "the game clock failed: " + e); }
            finally { gate.Release(); }
        }
    }

    private void Tick(string id, DateTime now)
    {
        if (!game.Started)
        {
            if (now < startBy) return;
            if (connections[0] == null && connections[1] == null)
            {
                Log.Info(id, "neither player came: the game ends without a result");
                End();
                return;
            }
            for (int i = 0; i < 2; i++)
                if (connections[i] == null)
                {
                    leftAt[i] = now;
                    Log.Info(id, $"player {i + 1} has not come: starting without them, {ReconnectWindow.TotalSeconds:0} s to join");
                }
            Start(id);
            return;
        }
        for (int i = 0; i < 2; i++)
            if (leftAt[i] is { } left && now - left >= ReconnectWindow)
            {
                if (leftAt[1 - i] != null) // both gone (the server's own connection may have dropped): nobody loses
                {
                    Log.Info(id, "neither player came back: the game ends without a result");
                    End();
                    return;
                }
                Log.Info(id, $"player {i + 1} did not come back: conceding");
                Do(new("concede", i + 1));
                return;
            }
        if (!setup.TurnTimer) return;
        if (game.InMulligan)
        {
            mulliganEnds ??= now + MulliganTime;
            if (!mulliganRope && now >= mulliganEnds - TimeSpan.FromSeconds(RopeClock.RopeCapSeconds))
            {
                mulliganRope = true; // (the client shows it only to a player who is still choosing, and not during the intro)
                timers.Add(new TurnTimer { Seconds = RopeClock.RopeCapSeconds, Turn = 0, Show = true });
            }
            if (now < mulliganEnds) return;
            Log.Info(id, "mulligan out of time: unanswered hands are kept");
            Do(new("mulligan"));
            return;
        }
        if (game.Clock is not var (seat, turn)) return;
        RopeClock clock = clocks[seat - 1];
        if (clock.Next(turn, true, now) is not { } due || due > now) return;
        if (clock.RopeDue(now) is { } rope) timers.Add(rope);
        else if (clock.EndDue(now))
        {
            Log.Info(id, $"player {seat} out of time: turn ends");
            Do(new("timeout", seat));
        }
    }

    private void End()
    {
        reported = true;
        Journal?.Delete(); // first: a result is never counted twice
        if (started != default) Ended?.Invoke(null, Seen());
        Release?.Invoke();
    }

    private async Task ReportAsync(string id)
    {
        reported = true;
        Journal?.Delete(); // first: a server that stops here counts the result once or not at all, never twice
        Log.Info(id, $"two-player game over: {(game.Won(1) ? "player 1 won" : game.Won(2) ? "player 2 won" : "a draw")}");
        try { Result?.Invoke(game.Won(1), game.Won(2)); }
        catch (Exception e) { Log.Error(id, "rating the game failed: " + e); }
        try { Ended?.Invoke(game.Won(1) ? 1 : game.Won(2) ? 2 : 0, Seen()); }
        catch (Exception e) { Log.Error(id, "showing the game's end failed: " + e); }
        for (int i = 0; i < 2; i++)
            if (Finished[i] != null)
            {
                try { await Finished[i](new GameOutcome(game.Won(i + 1), DateTime.UtcNow - started)); }
                catch (Exception e) { Log.Error(id, "game-over handling failed: " + e); }
            }
        Release?.Invoke();
    }
}
