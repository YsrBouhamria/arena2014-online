using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using HsServer.Net;
using HsServer.Lobby;

namespace HsServer.Shop;

/// <summary>
/// The shop's local answer port (127.0.0.1 only), used by the client plugin's Commerce bridge in place of Blizzard's
/// Commerce service: one JSON request per line {"op", "player", "request"} → one line with the response JSON.
/// ops: pages (GetCurrentPagesRequest), products (GetProductsByStoreIdRequest), balance (GetBalanceDetailRequest).
/// </summary>
internal sealed class CommerceServer(ServerData data, ShopCatalog catalog, int port)
{
    public const int DefaultPort = 1122;

    public async Task RunAsync(CancellationToken ct)
    {
        var listener = new TcpListener(System.Net.IPAddress.Loopback, port);
        try { listener.Start(); }
        catch (SocketException e)
        {
            Log.Warn("shop", $"shop port {port} unavailable ({e.Message}): the in-game shop won't load");
            return;
        }
        Log.Info("shop", $"shop on 127.0.0.1:{port}: {catalog.ProductCount} products, {data.Orders?.Count ?? 0} priced, pages {(catalog.HasPages ? "recorded" : "empty")}");
        try
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient client = await listener.NextAsync(ct);
                _ = Task.Run(async () => { using (client) await ServeAsync(client.GetStream(), ct); }, ct);
            }
        }
        catch (OperationCanceledException) { }
        finally { listener.Stop(); }
    }

    internal async Task ServeAsync(Stream stream, CancellationToken ct)
    {
        {
            try
            {
                using var reader = new StreamReader(stream, new UTF8Encoding(false), leaveOpen: true);
                await using var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
                // Local addition: open to the network, a connection has 15 s to show a signed-in player and ends at the first
                // line that does not (the plugin sends the credential with every request, and connects again by itself).
                bool known = !Logins.Required;
                while (true) // the plugin keeps one connection open
                {
                    using var patience = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    if (!known) patience.CancelAfter(TimeSpan.FromSeconds(15));
                    string line = await reader.ReadLineAsync(256 * 1024, patience.Token);
                    if (line == null) break;
                    string reply = Handle(line, out bool signedIn);
                    await writer.WriteLineAsync(reply.AsMemory(), ct);
                    if (Logins.Required && !signedIn) break;
                    known = true;
                }
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or JsonException or InvalidDataException)
            {
                Log.Debug("shop", "shop connection ended: " + e.Message);
            }
        }
    }

    /// <summary>One request → the response JSON (never throws: errors come back as {"error": ...}).</summary>
    /// <summary>The shop's player: the plugin sends "default" (or nothing) when the game was started without a name — the active
    /// account then, the same one the login got (AccountStore.ActiveName).</summary>
    /// Open to the network, the plugin's "player" is the signed-in credential (the same HS_LOCAL_SERVER_ACCOUNT the lobby gets).
    private string ShopPlayer(string name)
    {
        if (!Logins.Required && (string.IsNullOrEmpty(name) || name.Equals(AccountStore.DefaultName, StringComparison.OrdinalIgnoreCase)))
            return data.Accounts.ActiveName;
        return data.Accounts.Logins.Resolve(name) ?? throw new UnauthorizedAccessException("shop request without a signed-in player");
    }

    internal string Handle(string line) => Handle(line, out _);

    private string Handle(string line, out bool signedIn)
    {
        signedIn = false;
        try
        {
            using var doc = JsonDocument.Parse(line);
            string op = doc.RootElement.GetProperty("op").GetString();
            string name = doc.RootElement.TryGetProperty("player", out var p) ? p.GetString() : null;
            string request = doc.RootElement.TryGetProperty("request", out var r) ? r.GetString() : null;
            if (Logins.Required) ShopPlayer(name); // (local addition: nothing for a stranger, not the pages either)
            signedIn = true;
            DateTime now = data.Calendar.Clock();
            switch (op)
            {
                case "pages":
                    Log.Info("shop", "shop pages");
                    return catalog.Pages(now);
                case "products":
                    return catalog.Products(request, now);
                case "balance":
                {
                    PlayerAccount player = data.Accounts.Get(ShopPlayer(name));
                    string code = JsonDocument.Parse(request ?? "{}").RootElement.TryGetProperty("currencyCode", out var c) ? c.GetString() : "";
                    long amount = player.Collection?.ShopBalance(code, catalog.RecordedBalances.GetValueOrDefault(code)) ?? 0;
                    Log.Info("shop", $"balance {code} for {player.Name}: {amount}");
                    return ShopCatalog.Balance(request, amount, player.AccountId);
                }
                case "order":
                {
                    PlayerAccount player = data.Accounts.Get(ShopPlayer(name));
                    if (data.Orders == null) return JsonSerializer.Serialize(new { error = new { code = "NO_SHOP_DATA" }, status = "FAILED" });
                    ShopOrders.Result result = data.Orders.Place(player, request);
                    Log.Info("shop", $"{player.Name}: {result.Log}");
                    // the grants reach the client as live's: the 333 change notice(s), then a 331
                    _ = Task.Run(async () =>
                    {
                        await Task.Delay(300); // after the order's SUCCESS has been delivered
                        foreach (var change in result.Changes) await player.NotifyAsync(change);
                        if (result.Changes.Count > 0)
                            await player.NotifyAsync(new PegasusUtil.UpdateAccountLicensesResponse { FixedLicenseSuccess = true, ConsumableLicenseSuccess = true });
                    });
                    return result.Json;
                }
                default:
                    return JsonSerializer.Serialize(new { error = new { code = "UNKNOWN_OP", message = op } });
            }
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or UnauthorizedAccessException)
        {
            Log.Warn("shop", "bad shop request: " + e.Message);
            return JsonSerializer.Serialize(new { error = new { code = "BAD_REQUEST", message = e.Message } });
        }
    }
}
