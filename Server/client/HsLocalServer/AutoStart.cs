using System;
using System.Collections;
using System.Linq;
using HarmonyLib;
using PegasusShared;
using UnityEngine;

namespace HsLocalServer;

/// <summary>
/// The launcher's PLAY goes straight to the starting hand: HS_LOCAL_AUTOPLAY=1 makes the first main menu after the login
/// search for a match with the drafted deck, as Casual, "Arena 2014", Play would. Once per game start. A login that rejoins an
/// unfinished match never shows that menu, so it never searches; Cancel leaves the player in the normal menu.
/// The checks are the client's own for starting a game from anywhere (Cheats.GetQuickLaunchAvailability).
/// </summary>
internal static class AutoStart
{
    public const string Variable = "HS_LOCAL_AUTOPLAY";
    private const string DeckName = "Arena 2014"; // the server's Lobby/ArenaDrafts.QueueDeck
    private static bool done;

    public static void Install(Harmony harmony)
    {
        harmony.Patch(AccessTools.Method(typeof(DialogManager), "ShowRankedIntroPopUp"), prefix: new HarmonyMethod(typeof(AutoStart), nameof(NoRankedIntro)));
        if (Environment.GetEnvironmentVariable(Variable) != "1") return; // (a game that Reconnect opened)
        harmony.Patch(AccessTools.Method(typeof(Hub), "ShowHubStartNotifications"), prefix: new HarmonyMethod(typeof(AutoStart), nameof(HubPrefix)));
    }

    // "Win matches to gain Stars": this Arena has no ranks, and the pages cover the Play button after the first match.
    private static bool NoRankedIntro(Action onHiddenCallback)
    {
        onHiddenCallback?.Invoke();
        return false;
    }

    private static bool HubPrefix(Hub __instance)
    {
        if (done) return true;
        done = true;
        if (SceneMgr.Get().GetPrevMode() != SceneMgr.Mode.LOGIN) return true;
        __instance.StartCoroutine(Search());
        return false; // the menu's welcome messages would lie on top of the search
    }

    private static IEnumerator Search()
    {
        float until = Time.realtimeSinceStartup + 20;
        while (!Ready())
        {
            if (Time.realtimeSinceStartup > until) { Plugin.Note("auto start: the menu never became ready"); yield break; }
            yield return null;
        }
        CollectionDeck deck = CollectionManager.Get().GetDecks(DeckType.NORMAL_DECK).FirstOrDefault(d => d.Name == DeckName);
        if (deck == null) { Plugin.Note("auto start: no drafted deck"); yield break; }
        Plugin.Note("auto start: searching for a match");
        // The Play screen the match returns to: Casual with this deck picked, ready for the next one (not Ranked and its intro).
        Options.SetInRankedPlayMode(false);
        Options.SetFormatType(FormatType.FT_WILD);
        Options.Get().SetLong(Option.LAST_CUSTOM_DECK_CHOSEN, deck.ID);
        // what the Play screen sends for a Wild deck in Casual (DeckPickerTrayDisplay.PlayGame; mission 2)
        GameMgr.Get().FindGame(GameType.GT_CASUAL, FormatType.FT_WILD, 2, 0, deck.ID);
    }

    private static bool Ready() =>
        SceneMgr.Get().GetMode() == SceneMgr.Mode.HUB && SceneMgr.Get().GetNextMode() == SceneMgr.Mode.INVALID && SceneMgr.Get().IsSceneLoaded() &&
        !GameMgr.Get().IsFindingGame() && !LoadingScreen.Get().IsTransitioning() &&
        CollectionManager.Get() != null && CollectionManager.Get().IsFullyLoaded();
}
