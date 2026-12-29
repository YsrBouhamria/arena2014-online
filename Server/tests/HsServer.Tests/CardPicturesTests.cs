using HsServer.Admin;

namespace HsServer.Tests;

/// <summary>The web draft page's card pictures (Admin/CardPictures.cs), with a stand-in for the picture service.</summary>
public class CardPicturesTests
{
    private sealed class Service(Func<HttpResponseMessage> answer) : HttpMessageHandler
    {
        public int Asked;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) { Asked++; return Task.FromResult(answer()); }
    }

    [Fact]
    public async Task A_picture_is_fetched_once_and_only_for_the_drafts_own_cards()
    {
        string folder = Path.Combine(Path.GetTempPath(), "hsserver-cards-" + Guid.NewGuid().ToString("N"));
        byte[] png = [0x89, (byte)'P', (byte)'N', (byte)'G', 1, 2, 3], now = png;
        var service = new Service(() => now == null ? new(System.Net.HttpStatusCode.Forbidden) : new(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent(now) });
        var pictures = new CardPictures(folder, service);
        try
        {
            // not a card, a way out of the folder, a card from after 2014: nobody is asked
            foreach (string? no in new[] { null, "", "NOT_A_CARD", @"..\door.pfx", "../GVG_096", "gvg_096", "CORE_GVG_096" }) Assert.Null(await pictures.GetAsync(no!, default));
            Assert.Equal(0, service.Asked);
            now = null; // refused, then something that is no picture: nothing is kept
            Assert.Null(await pictures.GetAsync("GVG_096", default));
            now = "<html>"u8.ToArray();
            Assert.Null(await pictures.GetAsync("GVG_096", default));
            Assert.False(Directory.Exists(folder));
            now = png;
            Assert.Equal(png, await pictures.GetAsync("GVG_096", default));
            Assert.Equal(3, service.Asked);
            now = null; // the service is gone: the kept one is served
            Assert.Equal(png, await pictures.GetAsync("GVG_096", default));
            Assert.Equal(3, service.Asked);
            Assert.Equal("GVG_096.png", Path.GetFileName(Assert.Single(Directory.GetFiles(folder))));
            now = png; // a hero, and a card of Naxxramas (the 2014 Classic set is only there with a game's card data)
            foreach (string id in new[] { "HERO_08", "FP1_030" }) Assert.NotNull(await pictures.GetAsync(id, default));
        }
        finally { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
    }
}
