using HsServer.Lobby;

namespace HsServer.Admin;

/// <summary>
/// Local addition (not upstream OpenHS): the draft cards' pictures for the web page. Each comes once from HearthstoneJSON's
/// public image service and is then kept in the state folder (`cards`): they are Blizzard's, so none are in this repository.
/// </summary>
internal sealed class CardPictures(string folder, HttpMessageHandler handler = null)
{
    private readonly HttpClient http = new(handler ?? new HttpClientHandler()) { Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = 2 << 20 };

    /// <summary>The picture as PNG; null when the draft has no such card, or the picture can't be had now.</summary>
    public async Task<byte[]> GetAsync(string id, CancellationToken ct)
    {
        if (!ArenaDrafts.Offers(id)) return null; // (also: only a real card's id becomes a file name and an address)
        string file = Path.Combine(folder, id + ".png");
        if (File.Exists(file)) return await File.ReadAllBytesAsync(file, ct);
        byte[] png;
        try { png = await http.GetByteArrayAsync($"https://art.hearthstonejson.com/v1/render/latest/enUS/256x/{id}.png", ct); }
        catch (Exception e) when (e is HttpRequestException || e is OperationCanceledException && !ct.IsCancellationRequested)
        {
            Log.Warn("arena", $"no picture of {id}: {e.Message}");
            return null;
        }
        if (!png.AsSpan().StartsWith((ReadOnlySpan<byte>)[0x89, (byte)'P', (byte)'N', (byte)'G'])) return null;
        try
        {
            Directory.CreateDirectory(folder);
            string part = file + "." + Guid.NewGuid().ToString("N"); // (whole or not at all, also when two ask at once)
            await File.WriteAllBytesAsync(part, png, ct);
            File.Move(part, file, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Warn("arena", $"picture of {id} not kept: {e.Message}"); }
        return png;
    }
}
