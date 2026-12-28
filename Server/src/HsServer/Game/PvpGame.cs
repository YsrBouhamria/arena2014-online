using HsServer.Protocol;
using PegasusGame;

namespace HsServer.Game;

/// <summary>
/// Local addition (not upstream OpenHS): a game between two connected players (see <see cref="Sabber.PvpEngineGame"/>).
/// The game starts when both clients have asked for it. Turns and the mulligan are timed (the rope: RopeClock, one per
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
    internal Func<DateTime> Now = () => DateTime.UtcNow; // tests run the clock fast
    internal TimeSpan TickEvery = TimeSpan.FromMilliseconds(250);
    private readonly RopeClock[] clocks = { new(), new() }; // per seat: an idle turn shortens that player's next one
    private readonly DateTime?[] leftAt = new DateTime?[2];
    private readonly List<TurnTimer> timers = new(); // rope packets to send, to both players
    private DateTime? mulliganEnds;

    /// <summary>Started and not over: a player who lost the connection can join it again (the login offers it).</summary>
    public bool Resumable => game.Started && !game.Over;

    /// <summary>Called once per seat when the game ends (index 0 = seat 1).</summary>
    public readonly Func<GameOutcome, Task>[] Finished = new Func<GameOutcome, Task>[2];
    /// <summary>Called once when the game ends: did seat 1 win, did seat 2 win (neither = a draw). Lobby/Ratings.cs.</summary>
    public Action<bool, bool> Result { get; set; }
    /// <summary>The game is over: nobody can join it any more.</summary>
    public Action Release { get; set; }

    public async Task RunAsync(GameConnection connection, int seat, string id, CancellationToken ct)
    {
        connections[seat - 1] = connection;
        leftAt[seat - 1] = null;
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
                    if (game.Started && !game.Over)
                    {
                        leftAt[seat - 1] = Now();
                        Log.Info(id, $"player {seat} lost the connection: {ReconnectWindow.TotalSeconds:0} s to come back");
                    }
                    if (!game.Started) Release?.Invoke(); // left before it began: the other player's client is left waiting
                }
                if (game.Over && !reported) await ReportAsync(id);
            }
            catch (Exception e) { Log.Error(id, "ending the two-player game failed: " + e); }
            finally { gate.Release(); }
        }
    }

    private void Handle(int seat, int type, byte[] body, string id)
    {
        if (type == GetGameState)
        {
            ready[seat - 1] = true;
            if (game.Started) game.Resume(seat);
            else if (ready[0] && ready[1])
            {
                started = DateTime.UtcNow;
                game.Start();
                _ = Task.Run(() => TickLoopAsync(id));
                Log.Info(id, $"two-player game started: {game.Describe}");
            }
            else Log.Info(id, $"player {seat} is ready; waiting for the other player");
        }
        else if (!game.Started) { }
        else if (type == ChooseEntities)
        {
            var choice = PegasusPackets.Deserialize<PegasusGame.ChooseEntities>(body);
            if (!game.Choose(seat, choice.Id, choice.Entities)) Log.Warn(id, $"player {seat}: entity choice {choice.Id} matches no open choice");
        }
        else if (type == ChooseOption)
        {
            var choice = PegasusPackets.Deserialize<PegasusGame.ChooseOption>(body);
            var before = game.Clock;
            if (!game.Option(seat, choice.Id, choice.Index, choice.Target, choice.Position, choice.SubOption))
            {
                Log.Warn(id, $"player {seat}: option rejected: id {choice.Id} index {choice.Index} target {choice.Target}");
                game.Resend(seat);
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
            Log.Info(id, $"player {seat} conceded");
            game.Concede(seat);
        }
    }

    // Each player's queued packets to their connection; a connection that is gone drops them.
    private async Task FlushAsync()
    {
        if (!game.Started) return;
        for (int i = 0; i < 2; i++)
            foreach (IProtoBuf packet in timers.Concat(game.Drain(i + 1)))
            {
                GameConnection to = connections[i];
                if (to == null) continue;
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
        for (int i = 0; i < 2; i++)
            if (leftAt[i] is { } left && now - left >= ReconnectWindow)
            {
                if (leftAt[1 - i] != null) // both gone (the server's own connection may have dropped): nobody loses
                {
                    Log.Info(id, "neither player came back: the game ends without a result");
                    reported = true;
                    Release?.Invoke();
                    return;
                }
                Log.Info(id, $"player {i + 1} did not come back: conceding");
                game.Concede(i + 1);
                return;
            }
        if (!setup.TurnTimer) return;
        if (game.InMulligan)
        {
            mulliganEnds ??= now + MulliganTime;
            if (now < mulliganEnds) return;
            Log.Info(id, "mulligan out of time: unanswered hands are kept");
            game.MulliganTimeOut();
            return;
        }
        if (game.Clock is not var (seat, turn)) return;
        RopeClock clock = clocks[seat - 1];
        if (clock.Next(turn, true, now) is not { } due || due > now) return;
        if (clock.RopeDue(now) is { } rope) timers.Add(rope);
        else if (clock.EndDue(now))
        {
            Log.Info(id, $"player {seat} out of time: turn ends");
            game.TimeOut(seat);
        }
    }

    private async Task ReportAsync(string id)
    {
        reported = true;
        Log.Info(id, $"two-player game over: {(game.Won(1) ? "player 1 won" : game.Won(2) ? "player 2 won" : "a draw")}");
        try { Result?.Invoke(game.Won(1), game.Won(2)); }
        catch (Exception e) { Log.Error(id, "rating the game failed: " + e); }
        for (int i = 0; i < 2; i++)
            if (Finished[i] != null)
            {
                try { await Finished[i](new GameOutcome(game.Won(i + 1), DateTime.UtcNow - started)); }
                catch (Exception e) { Log.Error(id, "game-over handling failed: " + e); }
            }
        Release?.Invoke();
    }
}
