using Arena2014;

namespace HsServer.Tests;

/// <summary>Local addition: the launcher's private copy of the installed game (Launcher/GameCopy.cs).</summary>
public class GameCopyTests
{
    [Fact]
    public void A_copy_cut_short_goes_on_and_a_changed_game_is_brought_over()
    {
        string root = Path.Combine(Path.GetTempPath(), "hs-copy-" + Guid.NewGuid().ToString("N")), live = Path.Combine(root, "live"), game = Path.Combine(root, "game");
        try
        {
            void Put(string name, string text, int daysOld = 30)
            {
                string file = Path.Combine(live, name);
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllText(file, text);
                File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-daysOld));
            }
            string[] Names(List<(FileInfo From, FileInfo To)> plan) => plan.Select(f => Path.GetRelativePath(live, f.From.FullName)).Order().ToArray();
            Put("Hearthstone.exe", "the game");
            Put(@"Data\Win\cards", "card data");
            foreach (string other in new[] { @"BepInEx\plugins\Other.dll", "winhttp.dll", "doorstop_config.ini", @"Logs\Power.log", "crash.log", "HsMod.dll" }) Put(other, "someone's mod");

            // the first copy: the game, not the mods and logs of the real install
            var plan = GameCopy.Plan(live, game);
            Assert.Equal(new[] { @"Data\Win\cards", "Hearthstone.exe" }, Names(plan));
            Assert.Null(GameCopy.NoRoom(plan, game));
            GameCopy.Copy(plan, game);
            Assert.True(File.Exists(Path.Combine(game, GameCopy.Done)));
            Assert.False(File.Exists(Path.Combine(game, "winhttp.dll")));
            Assert.Empty(GameCopy.Plan(live, game));

            // cut short in the middle of a file: something of the right size with today's time, and a half-written part
            string cards = Path.Combine(game, @"Data\Win\cards");
            File.WriteAllText(cards, "card dat?");
            File.WriteAllText(cards + ".part", "car");
            File.SetAttributes(cards, FileAttributes.ReadOnly);
            plan = GameCopy.Plan(live, game);
            Assert.Equal(new[] { @"Data\Win\cards" }, Names(plan));
            GameCopy.Copy(plan, game);
            Assert.Equal("card data", File.ReadAllText(cards));
            Assert.False(File.Exists(cards + ".part"));

            // Battle.net updated the game: only what changed
            Put("Hearthstone.exe", "the game, patched", daysOld: 1);
            plan = GameCopy.Plan(live, game);
            Assert.Equal(new[] { "Hearthstone.exe" }, Names(plan));
            GameCopy.Copy(plan, game);
            Assert.Equal("the game, patched", File.ReadAllText(Path.Combine(game, "Hearthstone.exe")));
            Assert.Empty(GameCopy.Plan(live, game));
        }
        finally
        {
            foreach (string f in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
            Directory.Delete(root, recursive: true);
        }
    }
}
