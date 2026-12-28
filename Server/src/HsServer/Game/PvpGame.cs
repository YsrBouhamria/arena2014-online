using HsServer.Protocol;
using PegasusGame;

namespace HsServer.Game;

/// <summary>
/// Local addition (not upstream OpenHS): a game between two connected players (see <see cref="Sabber.PvpEngineGame"/>).
/// The game starts when both clients have asked for it. First version: no turn timer, and a player whose connection
/// ends during the game concedes it.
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

    /// <summary>Called once per seat when the game ends (index 0 = seat 1).</summary>
    public readonly Func<GameOutcome, Task>[] Finished = new Func<GameOutcome, Task>[2];
    /// <summary>Called once when the game ends: did seat 1 win, did seat 2 win (neither = a draw). Lobby/Ratings.cs.</summary>
    public Action<bool, bool> Result { get; set; }
    /// <summary>The game is over: nobody can join it any more.</summary>
    public Action Release { get; set; }

    public async Task RunAsync(GameConnection connection, int seat, string id, CancellationToken ct)
    {
        connections[seat - 1] = connection;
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
            if (connections[seat - 1] == connection) connections[seat - 1] = null;
            await gate.WaitAsync(CancellationToken.None);
            try
            {
                if (game.Started && !game.Over)
                {
                    Log.Info(id, $"player {seat} left the game: conceding");
                    game.Concede(seat);
                    await FlushAsync();
                }
                if (game.Over && !reported) await ReportAsync(id);
                if (!game.Started) Release?.Invoke(); // left before it began: the other player's client is left waiting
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
            if (!game.Option(seat, choice.Id, choice.Index, choice.Target, choice.Position, choice.SubOption))
            {
                Log.Warn(id, $"player {seat}: option rejected: id {choice.Id} index {choice.Index} target {choice.Target}");
                game.Resend(seat);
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
            foreach (IProtoBuf packet in game.Drain(i + 1))
            {
                GameConnection to = connections[i];
                if (to == null) continue;
                try { await to.WriteAsync(PegasusPackets.IdOf(packet.GetType()), PegasusPackets.Serialize(packet), CancellationToken.None); }
                catch (Exception e) when (e is IOException or ObjectDisposedException) { connections[i] = null; }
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
