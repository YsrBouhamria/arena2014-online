#nullable disable
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;

namespace Arena2014;

/// <summary>What a player sends a friend: arena2014://ADDRESS:PORT/KEY/LOBBY. KEY is the SHA-256 of the host's public key: only
/// that server is talked to. LOBBY (optional) puts the two in one lobby.</summary>
internal sealed record Invite(string Host, int Port, string Key, string Lobby)
{
    /// <summary>An address that only answers on the host's own network: at home, or on a private one such as Tailscale.</summary>
    public static bool Private(string host) => IPAddress.TryParse(host, out IPAddress a) && a.GetAddressBytes() is { Length: 4 } b &&
        (b[0] == 10 || b[0] == 172 && b[1] is >= 16 and <= 31 || b[0] == 192 && b[1] == 168 || b[0] == 169 && b[1] == 254 || b[0] == 100 && b[1] is >= 64 and <= 127);

    /// <summary>The invite in a pasted text (a whole chat message will do), or null.</summary>
    public static Invite Parse(string text)
    {
        Match m = Regex.Match(text ?? "", @"arena2014://([A-Za-z0-9.\-]{1,100}):(\d{1,5})/([A-Za-z0-9_\-]{43})(?:/([A-Z0-9]{5})\b)?");
        return m.Success && int.Parse(m.Groups[2].Value) is > 0 and < 65536 and int port ? new Invite(m.Groups[1].Value, port, m.Groups[3].Value, m.Groups[4].Value) : null;
    }

    /// <summary>This PC's address as the internet sees it: the first service that answers with one (IPv4, as the invite and
    /// the router's port are), or null when none does.</summary>
    public static async Task<string> PublicAddressAsync(HttpClient web, params string[] services)
    {
        foreach (string service in services)
            try
            {
                if (IPAddress.TryParse((await web.GetStringAsync(service)).Trim(), out IPAddress a) && a.AddressFamily == AddressFamily.InterNetwork) return a.ToString();
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { } // down, or no answer in time: the next one
        return null;
    }

    public override string ToString() => $"arena2014://{Host}:{Port}/{Key}" + (Lobby is { Length: > 0 } ? "/" + Lobby : "");
    /// <summary>The key as curl --pinnedpubkey takes it.</summary>
    public string Pin => Key.Replace('-', '+').Replace('_', '/') + "=";
}

/// <summary>
/// The player's end of the server's encrypted port (Server: Net/SecureDoor.cs). The game client only speaks unencrypted, so it
/// talks to these ports on this PC, and each connection goes on to the host inside TLS. They listen on 127.0.0.2 (or the next
/// free one): 127.0.0.1 may have a server of its own.
/// </summary>
internal sealed class Tunnel : IDisposable
{
    public static readonly (int Port, string Service)[] Usual = { (1119, "lobby"), (3724, "game"), (1122, "shop"), (1123, "draft") };

    public string Address { get; private set; }
    private readonly Invite to;
    private readonly List<TcpListener> listeners = new();
    private readonly CancellationTokenSource stop = new();

    private Tunnel(Invite to) => this.to = to;

    /// <summary>Checks that the host answers with the invite's key, then listens. <paramref name="spare"/> (or null): another address
    /// of the same server, for a network that does not know its name, or blocks it.</summary>
    public static async Task<Tunnel> OpenAsync(Invite to, Invite spare, params (int Port, string Service)[] ports)
    {
        try { (await ConnectAsync(to, CancellationToken.None)).Dispose(); }
        catch (InvalidOperationException) when (spare != null && spare.Key == to.Key && spare.Host != to.Host)
        {
            to = spare;
            (await ConnectAsync(to, CancellationToken.None)).Dispose();
        }
        for (int last = 2; last < 30; last++)
        {
            var tunnel = new Tunnel(to) { Address = "127.0.0." + last };
            try
            {
                foreach (var (port, _) in ports)
                {
                    var l = new TcpListener(IPAddress.Parse(tunnel.Address), port) { ExclusiveAddressUse = true };
                    tunnel.listeners.Add(l);
                    l.Start();
                }
            }
            catch (SocketException) { tunnel.Dispose(); continue; }
            for (int i = 0; i < ports.Length; i++) _ = tunnel.ListenAsync(tunnel.listeners[i], ports[i].Service);
            return tunnel;
        }
        throw new InvalidOperationException("the game's ports on this PC are all in use");
    }

    private async Task ListenAsync(TcpListener listener, string service)
    {
        while (!stop.IsCancellationRequested)
            try { _ = CarryAsync(await listener.AcceptTcpClientAsync(stop.Token), service); }
            catch (SocketException) { await Task.Delay(200); } // (one caller that failed is not the end of listening)
            catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException) { return; }
    }

    private async Task CarryAsync(TcpClient near, string service)
    {
        using (near)
            try
            {
                near.NoDelay = true;
                await using Stream far = await ConnectAsync(to, stop.Token);
                await far.WriteAsync(Encoding.ASCII.GetBytes($"arena1 {service} {Address}\n"), stop.Token);
                NetworkStream here = near.GetStream();
                await await Task.WhenAny(here.CopyToAsync(far, stop.Token), far.CopyToAsync(here, stop.Token)); // one side closed: done
            }
            // (the game sees its connection end, and offers to reconnect)
            catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or InvalidOperationException) { }
    }

    private static async Task<Stream> ConnectAsync(Invite to, CancellationToken ct)
    {
        var tcp = new TcpClient { NoDelay = true };
        try
        {
            using var patience = CancellationTokenSource.CreateLinkedTokenSource(ct);
            patience.CancelAfter(TimeSpan.FromSeconds(10));
            await tcp.ConnectAsync(to.Host, to.Port, patience.Token);
            var tls = new SslStream(tcp.GetStream()); // (closes the socket with it)
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "arena2014", EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                RemoteCertificateValidationCallback = (_, certificate, _, _) => certificate is X509Certificate2 c && CryptographicOperations.FixedTimeEquals(
                    SHA256.HashData(c.PublicKey.ExportSubjectPublicKeyInfo()), Convert.FromBase64String(to.Pin)),
            }, patience.Token);
            return tls;
        }
        catch (Exception e)
        {
            tcp.Dispose();
            throw e switch
            {
                AuthenticationException => new InvalidOperationException("the server at that address is not the one that made this invite. Ask your friend for a new one"),
                OperationCanceledException when ct.IsCancellationRequested => e,
                SocketException or OperationCanceledException or IOException => new InvalidOperationException("nobody answers there. Is your friend hosting, and is the invite today's?"),
                _ => e,
            };
        }
    }

    public void Dispose()
    {
        stop.Cancel();
        foreach (TcpListener l in listeners) l.Stop();
    }
}
