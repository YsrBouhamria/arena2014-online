using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using HsServer.Lobby;

namespace HsServer.Net;

/// <summary>
/// Local addition (online version): the one port other PCs can reach. TLS, then one line "arena1 SERVICE [ADDRESS]" that says
/// which of the server's ports the connection is for (<see cref="Services"/>); the rest is that port's own protocol. ADDRESS
/// is the loopback address on the player's PC where their end of the tunnel listens: the game client is sent there.
/// The certificate is made here once and kept with the accounts. Nobody vouches for it: the invite carries the SHA-256 of its
/// public key (<see cref="Pin"/>), and the player's side takes no other key. So nobody in between can read or change
/// anything, as long as the invite itself came from the host.
/// "GET /mac" and "GET /files" are answered as HTTPS: a Mac has no launcher yet when it asks for those.
/// </summary>
internal sealed class SecureDoor
{
    public const int DefaultPort = 1125;
    public const int PerAddress = 40, AtOnce = 1000; // open connections; a player has about four
    private static readonly TimeSpan HelloTime = TimeSpan.FromSeconds(10);

    public readonly Dictionary<string, Func<Stream, IPAddress, string, Task>> Services = new();
    public Func<Stream, string, Task> Setup;
    public int Port { get; }
    public bool Listening { get; private set; }
    /// <summary>SHA-256 of the certificate's public key, base64 (what curl --pinnedpubkey takes).</summary>
    public string Pin { get; }
    /// <summary>The same as an invite has it.</summary>
    public string Key => Pin.TrimEnd('=').Replace('+', '-').Replace('/', '_');
    private readonly X509Certificate2 certificate;
    private readonly ConcurrentDictionary<IPAddress, int> open = new();
    private int total, turnedAway;
    /// <summary>Open connections now, and how many were over a limit since the start (the dashboard shows both).</summary>
    public int Connections => total;
    public int TurnedAway => turnedAway;

    public SecureDoor(string keyFile, int port)
    {
        Port = port;
        if (!File.Exists(keyFile))
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            using var made = new CertificateRequest("CN=Arena 2014", key, HashAlgorithmName.SHA256)
                .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(30));
            Directory.CreateDirectory(Path.GetDirectoryName(keyFile)!);
            StateFiles.WriteAtomic(keyFile, made.Export(X509ContentType.Pfx));
        }
        // (from the file, not as made: Windows' TLS can't use a key that only lives in memory)
        certificate = X509CertificateLoader.LoadPkcs12(File.ReadAllBytes(keyFile), null);
        Pin = PinOf(certificate);
    }

    public static string PinOf(X509Certificate2 c) => Convert.ToBase64String(SHA256.HashData(c.PublicKey.ExportSubjectPublicKeyInfo()));

    public async Task RunAsync(IPAddress address, CancellationToken ct)
    {
        var listener = new TcpListener(address, Port);
        try { listener.Start(); }
        catch (SocketException e)
        {
            Log.Error("door", $"port {Port} unavailable ({e.Message}): nobody else can join this server");
            return;
        }
        Listening = true;
        Log.Info("door", $"encrypted port {address}:{Port}");
        try
        {
            while (true)
            {
                TcpClient client = await listener.NextAsync(ct);
                _ = Task.Run(() => ServeAsync(client, ct), ct);
            }
        }
        catch (OperationCanceledException) { }
        finally { Listening = false; listener.Stop(); }
    }

    private async Task ServeAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            if (client.Client.RemoteEndPoint is not IPEndPoint { Address: var from }) return;
            if (from.IsIPv4MappedToIPv6) from = from.MapToIPv4();
            int mine = open.AddOrUpdate(from, 1, (_, n) => n + 1), all = Interlocked.Increment(ref total);
            try
            {
                if (mine > PerAddress || all > AtOnce) { Interlocked.Increment(ref turnedAway); Log.Debug("door", $"too many connections from {from}"); return; }
                client.NoDelay = true;
                await using var tls = new SslStream(client.GetStream());
                string hello;
                using (var patience = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    patience.CancelAfter(HelloTime);
                    await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                    {
                        ServerCertificate = certificate, EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    }, patience.Token);
                    hello = await HelloAsync(tls, patience.Token);
                }
                if (hello.StartsWith("GET ") && Setup != null) { await Setup(tls, hello); return; }
                string[] words = hello.Split(' ');
                string host = words.Length > 2 && IPAddress.TryParse(words[2], out IPAddress a) && IPAddress.IsLoopback(a) ? a.ToString() : "127.0.0.1";
                if (words.Length < 2 || words[0] != "arena1" || !Services.TryGetValue(words[1], out var service)) return;
                // From this PC's own address: a forwarding program here (a tunnel service, where the router opens no port), so
                // everyone it passes on. They share one address for the sign-in limits, which this PC's own ports are free of.
                await service(tls, IPAddress.IsLoopback(from) ? IPAddress.None : from, host);
            }
            // (anyone can knock: a scanner, a browser, a wrong key. Not worth a line each)
            catch (Exception e) when (e is IOException or OperationCanceledException or AuthenticationException or InvalidDataException or SocketException)
            {
                Log.Debug("door", $"{from}: {e.Message}");
            }
            catch (Exception e) { Log.Error("door", e.ToString()); }
            finally
            {
                Interlocked.Decrement(ref total);
                open.AddOrUpdate(from, 0, (_, n) => n - 1);
                open.TryRemove(new KeyValuePair<IPAddress, int>(from, 0));
            }
        }
    }

    // Byte by byte: what follows the line belongs to the service.
    private static async Task<string> HelloAsync(Stream stream, CancellationToken ct)
    {
        var line = new StringBuilder();
        var one = new byte[1];
        while (line.Length < 300)
        {
            if (await stream.ReadAsync(one, ct) == 0) throw new EndOfStreamException("closed before the first line");
            if (one[0] == '\n') return line.ToString().TrimEnd('\r');
            line.Append((char)one[0]);
        }
        throw new InvalidDataException("first line too long");
    }
}

internal static class LimitedLines
{
    /// <summary>The next connection. A socket error on one of them (a caller that reset before it was taken, no buffers left)
    /// is not the end of the listener: it used to be, for good, with the server still up.</summary>
    public static async Task<TcpClient> NextAsync(this TcpListener listener, CancellationToken ct)
    {
        while (true)
            try { return await listener.AcceptTcpClientAsync(ct); }
            catch (SocketException e)
            {
                Log.Warn("net", $"accepting on {listener.LocalEndpoint} failed, going on: {e.Message}");
                await Task.Delay(200, ct); // (not in a spin, if it lasts)
            }
    }

    /// <summary>One line, or null at the end; a longer one than <paramref name="most"/> ends the connection (whoever sends it
    /// has not signed in yet, and would otherwise fill the memory).</summary>
    public static async Task<string> ReadLineAsync(this StreamReader reader, int most, CancellationToken ct)
    {
        var line = new StringBuilder();
        var one = new char[1];
        while (await reader.ReadAsync(one, ct) == 1)
        {
            if (one[0] == '\n') return line.ToString().TrimEnd('\r');
            if (line.Length >= most) throw new InvalidDataException("line too long");
            line.Append(one[0]);
        }
        return line.Length == 0 ? null : line.ToString();
    }
}
