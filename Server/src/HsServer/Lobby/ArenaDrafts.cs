using System.Text.Json;
using HsServer.Protocol;
using PegasusUtil;
using SabberStoneCore.Enums;
using SCard = SabberStoneCore.Model.Card;
using SCards = SabberStoneCore.Model.Cards;

namespace HsServer.Lobby;

/// <summary>
/// Local addition (not upstream OpenHS): the Arena with the 2014 card pool. A run is a hero pick (1 of 3 of the nine
/// original classes), 30 card picks (1 of 3, one rarity per pick) from the original-stats Basic + Classic set
/// (Vanilla, 1646), Curse of Naxxramas and Goblins vs Gnomes, then games until 12 wins or 3 losses.
/// The packet shapes are from the client's protocol assembly; their use is NOT yet checked against a live recording.
/// </summary>
internal sealed class ArenaDrafts(string stateDir)
{
    public const int MaxSlot = 30, MaxWins = 12, MaxLosses = 3;
    public const long BnetArena = 3, BnetArenaVsAi = 74; // BnetGameType BGT_ARENA, BGT_ARENA_PLAYER_VS_AI

    /// <summary>The running server's Arena (the admin console's `arena` commands use it).</summary>
    public static ArenaDrafts Shared { get; set; }

    /// <summary>Queues that play a drafted run's deck: the Arena itself, and - because the client's own Arena screen does
    /// not work against this server yet - Ranked and Casual (BnetGameType 2 / 30 and 10 / 31) while a drafted run is open.</summary>
    public static bool IsArenaQueue(long bnetGameType) => bnetGameType is BnetArena or BnetArenaVsAi or 2 or 30 or 10 or 31;

    private static readonly CardSet[] Sets = { (CardSet)1646, CardSet.NAXX, CardSet.GVG };
    private static readonly CardClass[] Classes =
    {
        CardClass.DRUID, CardClass.HUNTER, CardClass.MAGE, CardClass.PALADIN, CardClass.PRIEST,
        CardClass.ROGUE, CardClass.SHAMAN, CardClass.WARLOCK, CardClass.WARRIOR,
    };

    public sealed class Run
    {
        public long DeckId { get; set; }
        public int Hero { get; set; } // dbf id; 0 = not picked yet
        public List<int> Cards { get; set; } = new();
        public List<int> Choices { get; set; } = new();
        public int Wins { get; set; }
        public int Losses { get; set; }
        public bool Retired { get; set; }
    }

    private readonly object gate = new();
    private readonly Dictionary<string, Run> runs = new();
    private readonly Random rng = new();

    // ---------------------------------------------------------------- state

    private static string Key(PlayerAccount player) => player?.Name ?? "default";
    private string FileOf(string key) => Path.Combine(stateDir, key + ".json");

    private Run Get(string key)
    {
        if (runs.TryGetValue(key, out Run run)) return run;
        if (File.Exists(FileOf(key)))
        {
            try { run = JsonSerializer.Deserialize<Run>(File.ReadAllText(FileOf(key))); }
            catch (JsonException e) { Log.Warn("arena", $"unreadable run of {key}: {e.Message}"); }
        }
        if (run != null) runs[key] = run;
        return run;
    }

    private void Save(string key, Run run)
    {
        Directory.CreateDirectory(stateDir);
        if (run == null) { runs.Remove(key); File.Delete(FileOf(key)); return; }
        runs[key] = run;
        File.WriteAllText(FileOf(key), JsonSerializer.Serialize(run));
    }

    /// <summary>The account is gone, or its name is taken anew: so is its run.</summary>
    public void Forget(string name)
    {
        lock (gate)
        {
            if (!Directory.Exists(stateDir)) return;
            foreach (string file in Directory.GetFiles(stateDir, name + ".json", new EnumerationOptions { MatchCasing = MatchCasing.CaseInsensitive }))
                Save(Path.GetFileNameWithoutExtension(file), null);
        }
    }

    /// <summary>A new run: three heroes to choose from.</summary>
    private Run NewRun() => new()
    {
        DeckId = 9_000_000_000 + DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        Choices = Classes.OrderBy(_ => rng.Next()).Take(3).Select(HeroDbf).ToList(),
    };

    /// <summary>The choice at <paramref name="index"/> (0-based) becomes the hero or the next card; the next three are drawn.</summary>
    private int Take(Run run, int index)
    {
        int chosen = run.Choices[index];
        if (run.Hero == 0) run.Hero = chosen; else run.Cards.Add(chosen);
        run.Choices = Slot(run) <= MaxSlot ? CardChoices(ClassOfHero(run.Hero), run.Cards.Count + 1) : new List<int>();
        return chosen;
    }

    private static bool Over(Run run) => run.Retired || run.Wins >= MaxWins || run.Losses >= MaxLosses;
    private static int Slot(Run run) => run.Hero == 0 ? 0 : run.Cards.Count + 1; // 0 = the hero pick; 31 = the deck is done

    // ---------------------------------------------------------------- the pool

    private static IEnumerable<SCard> Pool(CardClass cardClass) => SCards.All.Where(c => InPool(c) && (c.HasClass(cardClass) || c.HasClass(CardClass.NEUTRAL)));

    private static bool InPool(SCard c) =>
        c.Collectible && c.Type != CardType.HERO && Sets.Contains(c.Set) && HsServer.Tools.CardCoverage.IsImplemented(c) &&
        !c.Id.StartsWith("CORE_"); // (today's Core reprints of Naxxramas / GvG cards: the originals are in the pool already)

    /// <summary>Is this the id of a card or a hero that a draft can offer? (For its picture: Admin/CardPictures.)</summary>
    public static bool Offers(string cardId) =>
        cardId != null && SCards.TryFromId(cardId) is { } c && c.Id == cardId && (InPool(c) || Classes.Any(k => HsServer.Sabber.RandomDecks.Hero(k) == cardId));

    private static int HeroDbf(CardClass cardClass) => SCards.FromId(HsServer.Sabber.RandomDecks.Hero(cardClass)).AssetId;

    private static CardClass ClassOfHero(int heroDbf) =>
        Classes.FirstOrDefault(c => HeroDbf(c) == heroDbf, CardClass.MAGE);

    /// <summary>Three different cards of one rarity (2014: picks 1, 10, 20 and 30 are rare or better).</summary>
    private List<int> CardChoices(CardClass cardClass, int pick)
    {
        var pool = Pool(cardClass).ToList();
        double roll = rng.NextDouble();
        bool atLeastRare = pick is 1 or 10 or 20 or 30;
        Rarity rarity = roll < 0.01 ? Rarity.LEGENDARY : roll < 0.05 ? Rarity.EPIC : roll < 0.25 || atLeastRare ? Rarity.RARE : Rarity.COMMON;
        bool Is(SCard c, Rarity r) => r == Rarity.COMMON ? c.Rarity is Rarity.COMMON or Rarity.FREE or Rarity.INVALID : c.Rarity == r;
        var ofRarity = pool.Where(c => Is(c, rarity)).ToList();
        if (ofRarity.Count < 3) ofRarity = pool.Where(c => Is(c, Rarity.COMMON)).ToList();
        if (ofRarity.Count < 3) ofRarity = pool;
        return ofRarity.OrderBy(_ => rng.Next()).Take(3).Select(c => c.AssetId).ToList();
    }

    /// <summary>A random 30-card Arena-style deck of the class from the same pool (the AI opponent's).</summary>
    public List<string> RandomDeck(CardClass cardClass, Random random)
    {
        var pool = Pool(cardClass).ToList();
        var deck = new List<string>();
        while (deck.Count < 30 && pool.Count > 0) deck.Add(pool[random.Next(pool.Count)].Id);
        return deck;
    }

    public static CardClass RandomClass(Random random) => Classes[random.Next(Classes.Length)];

    // ---------------------------------------------------------------- packets

    private static PegasusShared.CardDef Def(int dbf) => new() { Asset = dbf, Premium = 0 };
    private static List<PegasusShared.CardDef> Defs(IEnumerable<int> dbfs) => dbfs.Select(Def).ToList();
    private static List<DraftChoice> Packages(IEnumerable<int> dbfs) => dbfs.Select(d => new DraftChoice { Card = Def(d) }).ToList();
    private static PegasusShared.DraftSlotType SlotType(Run run) =>
        run.Hero == 0 ? PegasusShared.DraftSlotType.DRAFT_SLOT_HERO : PegasusShared.DraftSlotType.DRAFT_SLOT_CARD;
    private static List<PegasusShared.DraftSlotType> SlotTypes() =>
        new() { PegasusShared.DraftSlotType.DRAFT_SLOT_HERO, PegasusShared.DraftSlotType.DRAFT_SLOT_CARD };

    private static ArenaSeasonInfo Season() => new()
    {
        Season = new PegasusShared.ArenaSeasonSpec
        {
            GameContentSeason = new PegasusShared.GameContentSeasonSpec { SeasonId = 1, EndSecondsFromNow = 30UL * 24 * 3600 },
        },
        CurrentSeasonDisplayId = 1,
    };

    private static ArenaSession SessionOf(Run run, bool underground = false) => new()
    {
        Wins = run?.Wins ?? 0, Losses = run?.Losses ?? 0, IsActive = run != null, IsInRewards = run != null && Over(run),
        IsUnderground = underground, Info = Season(),
        State = run == null ? PegasusShared.ArenaSessionState.NO_RUN
            : Over(run) ? PegasusShared.ArenaSessionState.REWARDS
            : Slot(run) <= MaxSlot ? PegasusShared.ArenaSessionState.DRAFTING
            : PegasusShared.ArenaSessionState.MIDRUN,
    };

    /// <summary>346 ArenaSessionRequest → 351; also the login state's ArenaSession (the client reads the season from it:
    /// without one its Arena screen fails in DraftManager.GetArenaSeasonId, seen 2026-12-27) and, with
    /// <paramref name="underground"/>, its UndergroundArenaSession (never a run here).</summary>
    public ArenaSessionResponse Session(PlayerAccount player, bool underground = false)
    {
        lock (gate)
            return new ArenaSessionResponse
            {
                ErrorCode = PegasusShared.ErrorCode.ERROR_OK, CurrentSeason = Season(),
                Session = underground ? SessionOf(null, underground: true) : SessionOf(Get(Key(player))),
                UndergroundSession = SessionOf(null, underground: true),
            };
    }

    /// <summary>244 DraftGetChoicesAndContents → 248, or 251 "not in a draft, but could be" when there is no run.</summary>
    public IProtoBuf Contents(PlayerAccount player, int tickets)
    {
        lock (gate)
        {
            Run run = Get(Key(player));
            if (run == null)
                return new DraftError { ErrorCode_ = DraftError.ErrorCode.DE_NOT_IN_DRAFT_BUT_COULD_BE, NumTicketsOwned = tickets };
            var contents = new DraftChoicesAndContents
            {
                DeckId = run.DeckId, Slot = Slot(run), MaxSlot = MaxSlot, MaxWins = MaxWins, MaxLosses = MaxLosses,
                DeprecatedWins = run.Wins, DeprecatedLosses = run.Losses, CurrentSession = SessionOf(run), SlotType = SlotType(run),
                HeroDef = Def(run.Hero), IsUnderground = false, Chest = Over(run) ? new PegasusShared.RewardChest() : null,
            };
            contents.UniqueSlotTypes.AddRange(SlotTypes());
            contents.Cards.AddRange(run.Cards.GroupBy(c => c).Select(g => new PegasusShared.DeckCardData { Def = Def(g.Key), Qty = g.Count() }));
            contents.ChoiceList.AddRange(Defs(run.Choices));
            contents.ChoiceAndPackageList.AddRange(Packages(run.Choices));
            return contents;
        }
    }

    /// <summary>235 DraftBegin → 246: a new run, with its three heroes to pick from.</summary>
    public IProtoBuf Begin(PlayerAccount player)
    {
        lock (gate)
        {
            string key = Key(player);
            Run run = Get(key);
            if (run != null && !Over(run)) return new DraftError { ErrorCode_ = DraftError.ErrorCode.DE_RETIRE_FIRST };
            run = NewRun();
            Save(key, run);
            Log.Info("arena", $"{key}: new run {run.DeckId}, heroes {string.Join(",", run.Choices)}");
            var beginning = new DraftBeginning { DeckId = run.DeckId, MaxSlot = MaxSlot, CurrentSession = SessionOf(run), SlotType = SlotType(run) };
            beginning.ChoiceList.AddRange(Defs(run.Choices));
            beginning.UniqueSlotTypes.AddRange(SlotTypes());
            return beginning;
        }
    }

    /// <summary>245 DraftMakePick → 249: the pick (index 1..3; 0-based accepted too) and the next three choices.</summary>
    public IProtoBuf Pick(PlayerAccount player, DraftMakePick pick)
    {
        lock (gate)
        {
            string key = Key(player);
            Run run = Get(key);
            if (run == null || Over(run)) return new DraftError { ErrorCode_ = DraftError.ErrorCode.DE_NOT_IN_DRAFT };
            if (Slot(run) > MaxSlot || run.Choices.Count == 0) return new DraftError { ErrorCode_ = DraftError.ErrorCode.DE_BAD_SLOT };
            // the client's index: 1-based on live as far as known; a 0 can only be 0-based
            int index = pick.Index >= 1 && pick.Index <= run.Choices.Count ? pick.Index - 1 : pick.Index;
            if (index < 0 || index >= run.Choices.Count) return new DraftError { ErrorCode_ = DraftError.ErrorCode.DE_BAD_INDEX };
            int chosen = Take(run, index);
            Save(key, run);
            Log.Info("arena", $"{key}: slot {pick.Slot} index {pick.Index} -> {chosen}; next slot {Slot(run)} choices {string.Join(",", run.Choices)}");
            var reply = new DraftChosen { Chosen = Def(chosen), SlotType = SlotType(run), IsUnderground = false, ChoiceAndPackageList = new DraftChoice { Card = Def(chosen) } };
            reply.NextChoiceList.AddRange(Defs(run.Choices));
            reply.NextChoiceAndPackageList.AddRange(Packages(run.Choices));
            return reply;
        }
    }

    /// <summary>242 DraftRetire → 247: the run ends (an empty chest: rewards are not implemented).</summary>
    public IProtoBuf Retire(PlayerAccount player)
    {
        lock (gate)
        {
            string key = Key(player);
            Run run = Get(key);
            if (run == null) return new DraftError { ErrorCode_ = DraftError.ErrorCode.DE_NOT_IN_DRAFT };
            run.Retired = true;
            Save(key, run);
            Log.Info("arena", $"{key}: run {run.DeckId} retired at {run.Wins}-{run.Losses}");
            return new DraftRetired { DeckId = run.DeckId, Chest = new PegasusShared.RewardChest(), IsUnderground = false };
        }
    }

    /// <summary>287 DraftAckRewards → 288: the finished run is gone; a new one can begin.</summary>
    public IProtoBuf AckRewards(PlayerAccount player)
    {
        lock (gate)
        {
            string key = Key(player);
            long deck = Get(key)?.DeckId ?? 0;
            Save(key, null);
            return new DraftRewardsAcked { DeckId = deck };
        }
    }

    // ---------------------------------------------------------------- the draft from the server console (`arena ...`)

    private static string Line(int n, int dbf)
    {
        SCard c = SCards.All.FirstOrDefault(x => x.AssetId == dbf);
        if (c == null) return $"  {n}) card {dbf}";
        if (c.Type == CardType.HERO) return $"  {n}) {c.Class} @{c.Id}";
        // name, cost, rarity / class / type, stats, rules text (one line: the launcher draws the card from it)
        string stats = c.Type == CardType.MINION ? $" {{{c[GameTag.ATK]}/{c[GameTag.HEALTH]}}}"
            : c.Type == CardType.WEAPON ? $" {{{c[GameTag.ATK]}/{c[GameTag.DURABILITY]}}}" : "";
        string rules = System.Text.RegularExpressions.Regex.Replace(c.Text ?? "", "<[^>]+>|\\[x\\]|[$#]", "").Replace("\n", " ").Replace("\r", " ").Trim();
        return $"  {n}) [{c.Cost}] {c.Name}  ({c.Rarity}, {c.Class}, {c.Type}){stats}" + (rules.Length > 0 ? " :: " + rules : "") + $" @{c.Id}"; // (the id: the launcher's card picture)
    }

    private static string Describe(Run run)
    {
        if (run == null) return "no run. `arena start` begins one.";
        if (Over(run)) return $"the run is over at {run.Wins}-{run.Losses}. `arena start` begins a new one.";
        if (Slot(run) > MaxSlot)
            return $"deck ready ({ClassOfHero(run.Hero)}, 30 cards), record {run.Wins}-{run.Losses}. In the game press Play and start a Casual or Ranked game with any deck: it is played with this Arena deck. `arena retire` ends the run.";
        string what = run.Hero == 0 ? "pick your hero" : $"pick {run.Cards.Count + 1} of 30 ({ClassOfHero(run.Hero)})";
        return what + ": `arena pick 1`, `arena pick 2` or `arena pick 3`\n" + string.Join("\n", run.Choices.Select((d, i) => Line(i + 1, d)));
    }

    public string ConsoleStatus(string player) { lock (gate) return Describe(Get(player)); }

    /// <summary>The wins and losses of the player's run so far (0-0 without one).</summary>
    public (int Wins, int Losses) Record(string player)
    {
        lock (gate) return player != null && Get(player) is { } run ? (run.Wins, run.Losses) : default;
    }

    /// <summary>The hero (dbf id) and class of the player's drafted, unfinished run; null when there is none.</summary>
    public (int Hero, CardClass Class)? Ready(string player)
    {
        lock (gate)
        {
            Run run = Get(player);
            return run == null || Over(run) || Slot(run) <= MaxSlot ? null : (run.Hero, ClassOfHero(run.Hero));
        }
    }

    public string ConsoleDeck(string player)
    {
        lock (gate)
        {
            Run run = Get(player);
            if (run == null || run.Cards.Count == 0) return "no cards drafted yet.";
            return string.Join("\n", run.Cards.GroupBy(d => d).Select(g => (Card: SCards.All.FirstOrDefault(x => x.AssetId == g.Key), Count: g.Count()))
                .Where(x => x.Card != null).OrderBy(x => x.Card.Cost).ThenBy(x => x.Card.Name).Select(x => $"  {x.Count}x [{x.Card.Cost}] {x.Card.Name}"));
        }
    }

    public string ConsoleStart(string player)
    {
        lock (gate)
        {
            Run run = Get(player);
            if (run != null && !Over(run)) return "a run is already open (`arena retire` ends it).\n" + Describe(run);
            run = NewRun();
            Save(player, run);
            return Describe(run);
        }
    }

    public string ConsolePick(string player, int number)
    {
        lock (gate)
        {
            Run run = Get(player);
            if (run == null || Over(run)) return "no open run. `arena start` begins one.";
            if (Slot(run) > MaxSlot) return Describe(run);
            if (number < 1 || number > run.Choices.Count) return "pick 1, 2 or 3.\n" + Describe(run);
            Take(run, number - 1);
            Save(player, run);
            return Describe(run);
        }
    }

    /// <summary>`arena auto`: a whole draft with random picks (a quick deck for a second player or a test).</summary>
    public string ConsoleAuto(string player)
    {
        string text = ConsoleStart(player);
        for (int i = 0; i < 40 && Ready(player) == null; i++) text = ConsolePick(player, 1 + rng.Next(3));
        return text;
    }

    public string ConsoleRetire(string player)
    {
        lock (gate)
        {
            Run run = Get(player);
            if (run == null) return "no run.";
            Save(player, null);
            return $"run ended at {run.Wins}-{run.Losses}.";
        }
    }

    // ---------------------------------------------------------------- games

    /// <summary>The run's deck and hero (card ids) when this queue request is an Arena game of a drafted run; else null.</summary>
    public (List<string> Deck, string Hero)? GameOf(PlayerAccount player, long bnetGameType, long deckId)
    {
        lock (gate)
        {
            Run run = Get(Key(player));
            if (run == null || Over(run) || Slot(run) <= MaxSlot) return null;
            if (!IsArenaQueue(bnetGameType) && deckId != run.DeckId) return null;
            var deck = run.Cards.Select(d => SCards.All.FirstOrDefault(c => c.AssetId == d)?.Id).Where(id => id != null).ToList();
            string hero = SCards.All.FirstOrDefault(c => c.AssetId == run.Hero)?.Id ?? "HERO_08";
            return (deck, hero);
        }
    }

    /// <summary>An Arena game ended: one more win or loss on the run. True when that ended the run (3 losses or 12 wins):
    /// the drafted deck is gone and the player drafts a new one to play again.</summary>
    public bool GameEnded(PlayerAccount player, long bnetGameType, long deckId, bool won)
    {
        lock (gate)
        {
            string key = Key(player);
            Run run = Get(key);
            if (run == null || Over(run) || Slot(run) <= MaxSlot) return false;
            if (!IsArenaQueue(bnetGameType) && deckId != run.DeckId) return false;
            if (won) run.Wins++; else run.Losses++;
            Save(key, run);
            Log.Info("arena", $"{key}: {(won ? "win" : "loss")} -> {run.Wins}-{run.Losses}{(Over(run) ? " (run over)" : "")}");
            return Over(run);
        }
    }

    /// <summary>The name of the deck a player queues with while a drafted run is open (made by the `arena` commands).</summary>
    public const string QueueDeck = "Arena 2014";

    /// <summary>The queue deck's cards, two of each: old neutral cards (Legacy set) that are always legal in Wild. Not today's
    /// Core set: the server's idea of it can include cards the client no longer accepts, and the client then takes them out of
    /// the deck (seen 2026-12-27: four 2021 Core cards, always "5 cards short"). Every player owns these (ServerData).</summary>
    public static readonly string[] QueueDeckCards =
    {
        "CS2_182", "CS2_200", "CS2_172", "CS2_119", "CS2_125", "CS2_120", "CS2_168", "CS2_171", "CS2_121", "CS2_124",
        "CS2_127", "CS2_131", "CS2_162", "CS2_186", "CS2_187", "CS2_213", "CS2_201", "CS2_155", "CS2_197",
    };
}
