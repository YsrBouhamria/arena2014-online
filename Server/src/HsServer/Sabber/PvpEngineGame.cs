using HsServer.Engine;
using HsServer.Game;
using PegasusGame;
using SabberStoneCore.Config;
using SabberStoneCore.Enums;
using SabberStoneCore.Kettle;
using SabberStoneCore.Model;
using SabberStoneCore.Model.Entities;
using SabberStoneCore.Tasks.PlayerTasks;
using SGame = SabberStoneCore.Model.Game;

namespace HsServer.Sabber;

/// <summary>
/// Local addition (not upstream OpenHS): one rules-engine game with a human in both seats. Each seat has its own client
/// view (<see cref="ClientStream"/> as that player), its own options and its own open choice. Seat 1 is
/// <see cref="EngineSetup.Human"/>, seat 2 <see cref="EngineSetup.Opponent"/>.
/// Not in this version: Rewind cards' "Rewind Timeline", AI-controlled turns.
/// </summary>
internal sealed class PvpEngineGame(EngineSetup setup)
{
    private sealed class Seat
    {
        public int Id;
        public Controller Me;
        public ClientStream Stream;
        public int Cursor;
        public readonly List<IProtoBuf> Outbox = new();
        public int OptionsId;
        public PowerAllOptions Sent;
        public (int Id, Choice Choice)? Open;
        public Choice Seen;
        public List<int> Mulligan; // the mulligan answer, dealt when both players have answered
    }

    private SGame game;
    private Seat[] seats;
    private int nextChoiceId = 1;

    public bool Started => game != null;
    public bool Over => game != null && game.State == State.COMPLETE;
    public bool Won(int seat) => seats[seat - 1].Me.PlayState == PlayState.WON;
    public int Turn => game?.Turn ?? 0;
    public string Describe => $"{setup.Human.HeroCardId} vs {setup.Opponent.HeroCardId} (two players, rules engine)";

    private Seat Other(Seat s) => seats[2 - s.Id];

    // The Coin (or the player's coin skin) is in the second player's hand before the mulligan, and the engine counts it among
    // the mulligan's cards: not kept, it would be shuffled into the deck (seen 2026-12-27: the second player never had it).
    // Live: the Coin is not a mulligan card. So it is never offered to the client and always kept.
    private bool IsCoin(Seat s, int entityId) =>
        game.IdEntityDic.TryGetValue(entityId, out IPlayable e) && (e.Card.Id == "GAME_005" || e.Card.Id == s.Me.CoinCard?.Id);

    private EntityChoices ChoicesFor(Seat s, int id, Choice choice)
    {
        EntityChoices packet = SabberEngineGame.Choices(id, choice);
        if (choice.ChoiceType == ChoiceType.MULLIGAN)
        {
            packet.Entities.RemoveAll(e => IsCoin(s, e));
            packet.CountMax = packet.Entities.Count;
        }
        return packet;
    }

    private void Start()
    {
        SabberEngineGame.EnsureCards(CardDb.FindDefaultDir(Program.ProjectRoot()));
        Card hero1 = SabberEngineGame.HeroCard(setup.Human.HeroCardId), hero2 = SabberEngineGame.HeroCard(setup.Opponent.HeroCardId);
        game = new SGame(new GameConfig
        {
            StartPlayer = 1, // who sits in seat 1 is random (Matchmaker)
            Player1Name = "Player 1", Player2Name = "Player 2",
            Player1HeroCard = hero1, Player1HeroClass = hero1.Class,
            Player2HeroCard = hero2, Player2HeroClass = hero2.Class,
            Player1Deck = SabberEngineGame.Deck(setup.Human.Deck), Player2Deck = SabberEngineGame.Deck(setup.Opponent.Deck),
            Player1Sideboard = SabberEngineGame.Sideboard(setup.Human.Sideboard), Player2Sideboard = SabberEngineGame.Sideboard(setup.Opponent.Sideboard),
            Player1CoinCard = setup.Human.CoinCardId, Player2CoinCard = setup.Opponent.CoinCardId,
            FormatType = FormatType.FT_WILD,
            Board = SabberEngineGame.BoardOf(setup.GameSetupBody),
            FillDecks = false, Shuffle = true, SkipMulligan = false,
            History = true, Logging = false,
            RandomSeed = setup.Seed,
            TurnTimer = setup.TurnTimer, // each player's TIMEOUT seconds (45, 55, then 75); PvpGame runs the clock
        });
        Func<int, (ulong Hi, ulong Lo, int CardBack)> accounts = playerId => playerId == 1
            ? (setup.Human.AccountHi, setup.Human.AccountLo, setup.Human.CardBack)
            : (setup.Opponent.AccountHi, setup.Opponent.AccountLo, setup.Opponent.CardBack);
        seats = new[]
        {
            new Seat { Id = 1, Me = game.Player1, Stream = new ClientStream(1, accounts) },
            new Seat { Id = 2, Me = game.Player2, Stream = new ClientStream(2, accounts) },
        };
        game.StartGame();
        Flush();
    }

    /// <summary>Everything that changes the game goes through here, so that a journal of it plays the same game again
    /// (Game/GameJournal.cs). False: refused, nothing changed.</summary>
    public bool Apply(GameJournal.Move m)
    {
        switch (m.Do)
        {
            case "start": Start(); return true;
            case "resume": Resume(m.Seat); return true;
            case "resend": Resend(m.Seat); return true;
            case "choose": return Choose(m.Seat, m.Id, m.Entities);
            case "option": return Option(m.Seat, m.Id, m.Index, m.Target, m.Position, m.SubOption);
            case "timeout": TimeOut(m.Seat); return true;
            case "mulligan": MulliganTimeOut(); return true;
            case "concede": Concede(m.Seat); return true;
            default: return false;
        }
    }

    /// <summary>A number for the position: every entity's card, zone, place and main stats.</summary>
    public int Check()
    {
        unchecked
        {
            int h = full.Count;
            foreach (var (id, e) in game.IdEntityDic) // (a list by id: always the same order)
                foreach (int part in new[] { id, e.Card?.AssetId ?? 0, (int)(e.Zone?.Type ?? 0), e.ZonePosition, e[GameTag.DAMAGE], e[GameTag.ATK], e[GameTag.HEALTH], e[GameTag.COST] })
                    h = h * 31 + part;
            return h;
        }
    }
    private List<IPowerHistoryEntry> full => game.PowerHistory.Full;

    /// <summary>The player's answer to an entity choice (mulligan, Discover...). False if it matches no open choice of theirs.</summary>
    private bool Choose(int seat, int choiceId, List<int> entities)
    {
        Seat s = seats[seat - 1];
        if (s.Open is not var (id, choice) || id != choiceId) return false;
        s.Open = null;
        if (choice.ChoiceType == ChoiceType.MULLIGAN)
        {
            s.Mulligan = entities.Where(choice.Choices.Contains).Union(choice.Choices.Where(e => IsCoin(s, e))).ToList();
            foreach (Seat to in seats) to.Outbox.Add(SabberEngineGame.Chosen(id, s.Id, s.Mulligan, CHOICE_TYPE.MULLIGAN));
            // both hands are dealt together, once both players have answered
            if (seats.All(x => x.Mulligan != null || x.Me.Choice?.ChoiceType != ChoiceType.MULLIGAN))
                foreach (Seat x in seats)
                    if (x.Mulligan != null && x.Me.Choice?.ChoiceType == ChoiceType.MULLIGAN)
                        Run(ChooseTask.Mulligan(x.Me, x.Mulligan), $"player {x.Id} mulligan");
        }
        else
        {
            int pick = entities.FirstOrDefault(choice.Choices.Contains);
            if (pick == 0) pick = choice.Choices[0];
            Run(ChooseTask.Pick(s.Me, pick), $"player {s.Id} pick");
            s.Outbox.Add(SabberEngineGame.Chosen(id, s.Id, new List<int> { pick }, (CHOICE_TYPE)(int)choice.ChoiceType));
        }
        Flush();
        return true;
    }

    /// <summary>The player's ChooseOption. False if it matches none of their current options (call <see cref="Resend"/>).</summary>
    private bool Option(int seat, int id, int index, int target, int position, int subOption)
    {
        Seat s = seats[seat - 1];
        if (Over || id != s.OptionsId || s.Sent == null || index < 0 || index >= s.Sent.PowerOptionList.Count) return false;
        PowerOption option = s.Sent.PowerOptionList[index];
        PowerSubOption chosen = subOption >= 0 && subOption < option.SubOptions.Count ? option.SubOptions[subOption] : option.MainOption;
        if (option.MainOption?.PlayError > 0 || chosen != null && chosen != option.MainOption && chosen.PlayError > 0 ||
            chosen != null && chosen.TargetErrors.Any(t => t.Id == target))
            return false;
        PlayerTask task = SabberEngineGame.ToTask(s.Me, s.Sent.PlayerTaskList, option, target, position, subOption);
        if (task == null) return false;
        s.Sent = null;
        Run(task, $"player {s.Id} {task.PlayerTaskType} {task.Source?.Card.Id} -> {task.TargetEntity?.Card.Id}");
        Flush();
        return true;
    }

    private void Resend(int seat)
    {
        seats[seat - 1].Sent = null;
        Flush();
    }

    /// <summary>The seat whose turn it is and its turn clock (as SabberEngineGame.HumanClock), or null: the mulligan, game over.</summary>
    public (int Seat, TurnClock Clock)? Clock
    {
        get
        {
            if (!Started || Over || game.Step != Step.MAIN_ACTION) return null;
            Seat s = seats.First(x => x.Me == game.CurrentPlayer);
            return (s.Id, new TurnClock(game.Turn, s.Me.TimeOut, s.Me.TurnLimitSeconds));
        }
    }

    /// <summary>Time ran out on the seat's turn: an open choice takes its first option, then the turn ends.</summary>
    private void TimeOut(int seat)
    {
        if (Over) return;
        Seat s = seats[seat - 1];
        if (s.Open is var (id, choice) && choice.ChoiceType != ChoiceType.MULLIGAN) Choose(seat, id, new List<int> { choice.Choices[0] });
        if (Over || game.CurrentPlayer != s.Me) return;
        s.Sent = null;
        Run(EndTurnTask.Any(s.Me), $"player {seat} out of time");
        Flush();
    }

    /// <summary>A player still has the mulligan to answer.</summary>
    public bool InMulligan => Started && !Over && seats.Any(s => s.Me.Choice?.ChoiceType == ChoiceType.MULLIGAN);

    /// <summary>Time ran out on the mulligan: whoever has not answered keeps all their cards.</summary>
    private void MulliganTimeOut()
    {
        foreach (Seat s in seats)
            if (s.Open is var (id, choice) && choice.ChoiceType == ChoiceType.MULLIGAN)
            {
                // 0 s, and before anything else: the client leaves the mulligan by itself only on this (MulliganManager.
                // OnMulliganTimerUpdate); without it both clients stayed on the starting hand (seen 2026-12-28). Turn 0: never kept for later
                s.Outbox.Add(new TurnTimer { Seconds = 0, Turn = 0, Show = true });
                Choose(s.Id, id, choice.Choices.ToList());
            }
    }

    private void Concede(int seat)
    {
        if (Over) return;
        Run(ConcedeTask.Any(seats[seat - 1].Me), $"player {seat} concedes");
        Flush();
    }

    /// <summary>The player's client asked for the game again (a reconnect): the game as it is now, then their choice or options.</summary>
    private void Resume(int seat)
    {
        Seat s = seats[seat - 1];
        s.Outbox.Clear();
        List<IPowerHistoryEntry> full = game.PowerHistory.Full;
        s.Stream.Convert(full.Skip(s.Cursor).ToList());
        s.Cursor = full.Count;
        s.Outbox.Add(new PegasusGame.PowerHistory { List = s.Stream.Snapshot() });
        if (Over) return;
        if (s.Open is var (id, choice)) s.Outbox.Add(ChoicesFor(s, id, choice));
        s.Sent = null;
        Flush();
    }

    public List<IProtoBuf> Drain(int seat)
    {
        Seat s = seats[seat - 1];
        var packets = new List<IProtoBuf>(s.Outbox);
        s.Outbox.Clear();
        return packets;
    }

    private void Run(PlayerTask task, string what)
    {
        try { game.Process(task); }
        catch (Exception e)
        {
            Exception root = e.InnerException ?? e;
            Log.Error("rules", $"engine error during {what}: {root.GetType().Name}: {root.Message}");
            if (game.Step == Step.MAIN_COMBAT && game.State == State.RUNNING) game.SetStepQuietly(Step.MAIN_ACTION);
            try { game.PublishDerived(); } catch (Exception) { /* the next move reports it */ }
        }
    }

    private void Flush()
    {
        List<IPowerHistoryEntry> full = game.PowerHistory.Full;
        foreach (Seat s in seats)
        {
            var converted = s.Stream.Convert(full.Skip(s.Cursor).ToList());
            s.Cursor = full.Count;
            int turn = SabberEngineGame.AfterMulliganTurnStart(converted);
            if (turn > 0)
            {
                s.Outbox.Add(new PegasusGame.PowerHistory { List = converted.GetRange(0, turn) });
                converted = converted.GetRange(turn, converted.Count - turn);
            }
            if (converted.Count > 0) s.Outbox.Add(new PegasusGame.PowerHistory { List = converted });
        }
        if (Over) return;

        // a new open choice: to its player (who answers it); a mulligan is shown to the opponent too, as live
        foreach (Seat s in seats)
        {
            if (s.Me.Choice is not { } mine || s.Seen == mine) continue;
            s.Seen = mine;
            s.Open = (nextChoiceId++, mine);
            s.Outbox.Add(ChoicesFor(s, s.Open.Value.Id, mine));
            if (mine.ChoiceType == ChoiceType.MULLIGAN) Other(s).Outbox.Add(ChoicesFor(s, s.Open.Value.Id, mine));
        }

        foreach (Seat s in seats)
        {
            bool toAct = s.Open == null && s.Me.Choice == null && game.CurrentPlayer == s.Me && game.Step == Step.MAIN_ACTION;
            if (!toAct || s.Sent != null) continue;
            s.Sent = PowerOptionsBuilder.AllOptions(game, s.Me.Options(skipPrePhase: false));
            s.Outbox.Add(SabberEngineGame.AllOptions(++s.OptionsId, s.Sent));
        }
    }
}
