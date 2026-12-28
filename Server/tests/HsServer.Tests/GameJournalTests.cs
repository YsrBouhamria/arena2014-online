using HsServer.Engine;
using HsServer.Game;
using HsServer.Lobby;
using HsServer.Protocol;
using HsServer.Sabber;
using PegasusGame;
using Xunit.Abstractions;

namespace HsServer.Tests;

/// <summary>Local addition: a two-player game played again from its journal (Game/GameJournal.cs) comes out the same.
/// HS_JOURNALS=folder: the games are kept there, and a second run replays the first run's (another process).</summary>
public class GameJournalTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(1)] [InlineData(2)] [InlineData(3)] [InlineData(4)]
    public void Random_arena_games_replay_to_the_same_position(int part)
    {
        CardDb cards = CardDb.Load(CardDb.FindDefaultDir(TestEnvironment.ProjectRoot));
        SabberEngineGame.EnsureCards(CardDb.FindDefaultDir(TestEnvironment.ProjectRoot));
        string? kept = Environment.GetEnvironmentVariable("HS_JOURNALS");
        string dir = Path.Combine(kept ?? Path.Combine(Path.GetTempPath(), "hs-journals-" + Guid.NewGuid().ToString("N")), part.ToString());
        bool played = !Directory.Exists(dir);
        if (played) for (int i = 0; i < 12; i++) Play(cards, dir, part * 1000 + i);

        int games = 0, moves = 0;
        foreach (GameJournal journal in GameJournal.Left(dir))
        {
            var h = journal.Start;
            var game = new PvpEngineGame(new EngineSetup
            {
                Cards = cards, Scenario = h.Scenario, Rules = RulesEngine.Sabber, GameSetupBody = h.GameSetupBody, Seed = h.Seed,
                Human = h.One.Setup, Opponent = h.Two.Setup, TurnTimer = true, Arena = true,
            });
            foreach (var move in journal.Moves)
            {
                Assert.True(game.Apply(move), $"game {h.One.GameHandle}: {move} refused");
                Assert.True(game.Check() == move.Check, $"game {h.One.GameHandle}: another position after {move}");
                moves++;
            }
            games++;
        }
        output.WriteLine($"{games} games, {moves} moves replayed{(played ? "" : " (played by another process)")}");
        Assert.Equal(12, games);
        Assert.True(moves > 500);
        if (kept == null) Directory.Delete(dir, recursive: true);
    }

    private static void Play(CardDb cards, string dir, int seed)
    {
        var rng = new Random(seed);
        var arena = new ArenaDrafts(Path.Combine(dir, "unused"));
        PlayerSetup Someone()
        {
            var c = ArenaDrafts.RandomClass(rng);
            return new PlayerSetup { HeroCardId = RandomDecks.Hero(c), Deck = arena.RandomDeck(c, rng) };
        }
        var setup = new EngineSetup
        {
            Cards = cards, Scenario = 2, Seed = seed, Rules = RulesEngine.Sabber, TurnTimer = true, Arena = true,
            GameSetupBody = PegasusPackets.Serialize(new GameSetup { Board = 8, MaxFriendlyMinionsPerPlayer = 7 }), Human = Someone(), Opponent = Someone(),
        };
        GameJournal.Seat Seat(int handle, PlayerSetup s) => new(null, 2, 30, 1, 0, handle, 1, "", s);
        GameJournal journal = GameJournal.Create(dir, new GameJournal.Header(DateTime.UtcNow, seed, 2, setup.GameSetupBody, false, Seat(seed * 2, setup.Human), Seat(seed * 2 + 1, setup.Opponent)));
        var game = new PvpEngineGame(setup);
        bool Do(GameJournal.Move move)
        {
            if (!game.Apply(move)) return false;
            journal.Add(move with { Check = game.Check() });
            return true;
        }
        Do(new("start"));
        for (int n = 0; n < 400 && !game.Over; n++)
        {
            bool did = false;
            for (int seat = 1; seat <= 2 && !did; seat++)
                foreach (IProtoBuf packet in game.Drain(seat))
                    if (packet is EntityChoices c && c.PlayerId == seat)
                        did |= Do(new("choose", seat, c.Id, Entities: c.Entities.OrderBy(_ => rng.Next()).Take(rng.Next(c.CountMin, Math.Min(c.CountMax, c.Entities.Count) + 1)).ToList()));
                    else if (packet is AllOptions o)
                    {
                        var able = Enumerable.Range(0, o.Options.Count).Where(i => o.Options[i].Type_ == Option.Type.POWER && o.Options[i].MainOption.PlayError == 0).ToList();
                        int index = able.Count > 0 && rng.Next(8) > 0 ? able[rng.Next(able.Count)] : 0, target = 0, sub = -1;
                        if (index > 0)
                        {
                            var main = o.Options[index].MainOption;
                            if (o.Options[index].SubOptions.Count > 0) { sub = rng.Next(o.Options[index].SubOptions.Count); main = o.Options[index].SubOptions[sub]; }
                            var targets = main.Targets.Where(t => t.PlayError == 0).ToList();
                            if (targets.Count > 0) target = targets[rng.Next(targets.Count)].Id;
                        }
                        did |= Do(new("option", seat, o.Id, index, target, 0, sub)) || Do(new("option", seat, o.Id, 0));
                    }
            if (did) continue;
            // nobody was asked anything new: what the server's clock, a reconnect or a player giving up would do
            Do(rng.Next(3) == 0 ? new("resume", rng.Next(1, 3)) : game.InMulligan ? new("mulligan") : game.Clock is var (turnOf, _) ? new("timeout", turnOf) : new("concede", 1));
        }
    }
}
