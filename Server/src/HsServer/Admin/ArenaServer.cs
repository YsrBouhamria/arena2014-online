using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using HsServer.Lobby;
using HsServer.Net;

namespace HsServer.Admin;

/// <summary>
/// Local addition (not upstream OpenHS): the Arena draft for players on other PCs (the launcher's draft screen). One request
/// per connection, one line: "&lt;player name&gt; TAB &lt;status|start|pick N|auto|deck|retire&gt;"; the answer is the same text the
/// `arena` console command prints. Only these Arena commands, only for a valid player name: unlike the admin port, this one
/// also answers other PCs, through the encrypted port (Net/SecureDoor.cs).
/// </summary>
internal sealed class ArenaServer(AdminCommands commands, Logins logins, int port)
{
    /// <summary>"login" or "register" (which also logs in) with a password: "ok CREDENTIAL" or "error: ...". Never logged.</summary>
    /// <param name="here">asked on this PC's draft port: may give an account from before passwords its first one (Logins.Register)</param>
    internal string SignIn(string name, bool register, string password, System.Net.IPAddress from, bool here = false)
    {
        if (register && logins.Register(name, password, from, here) is string wrong) return "error: " + wrong;
        return logins.Login(name, password, out string problem, from) is string credential ? "ok " + credential : "error: " + problem;
    }

    /// <summary>"password OLD TAB NEW": a new credential, as a login gives it (the old ones stop working).</summary>
    internal string ChangePassword(string name, string old, string password, System.Net.IPAddress from) =>
        logins.Change(name, old, password, out string problem, from) is string credential ? "ok " + credential : "error: " + problem;

    /// <summary>The Hearthstone version of a game folder ("37.2.0.231234"), from the file Battle.net keeps there; null if unknown.</summary>
    internal static string GameVersion(string gameDir)
    {
        try
        {
            Match m = Regex.Match(Encoding.ASCII.GetString(File.ReadAllBytes(Path.Combine(gameDir, ".product.db"))), @"\d+\.\d+\.\d+\.\d{5,7}");
            return m.Success ? m.Value : null;
        }
        catch (IOException) { return null; }
    }

    /// <summary>The version the card data was exported from (data/dbf-37.2.0.0-20261227): a server without the game itself, on Linux, has only that.</summary>
    private static string CardDataVersion() =>
        Regex.Match(Path.GetFileName(Engine.CardDb.FindDefaultDir(Program.ProjectRoot())) ?? "", @"^dbf-(\d+(\.\d+)+)") is { Success: true } m ? m.Groups[1].Value : null;

    internal static System.Net.IPAddress AddressOf(TcpClient client) => (client.Client.RemoteEndPoint as System.Net.IPEndPoint)?.Address;

    public const int DefaultPort = 1123;
    private static readonly string[] Allowed = { "status", "start", "pick", "auto", "deck", "retire", "lobby", "rating", "ladder", "door", "renew" };
    /// <summary>The encrypted port, if this server has one.</summary>
    internal SecureDoor Door;

    public async Task RunAsync(CancellationToken ct)
    {
        var listener = new TcpListener(System.Net.IPAddress.Loopback, port);
        try { listener.Start(); }
        catch (SocketException e)
        {
            Log.Warn("arena", $"draft port {port} unavailable ({e.Message}): the launcher's draft screen won't reach this server");
            return;
        }
        Log.Info("arena", $"draft commands on 127.0.0.1:{port} (the launcher)");
        try
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient client = await listener.NextAsync(ct);
                _ = Task.Run(async () => { using (client) await ServeAsync(client.GetStream(), AddressOf(client), ct, here: true); }, ct);
            }
        }
        catch (OperationCanceledException) { }
        finally { listener.Stop(); }
    }

    /// <summary>One draft command for one player (the launcher's port and the web page, DraftWeb).</summary>
    /// <param name="credential">what SignIn gave; on a server for this PC only, a bare player name works too</param>
    /// <summary>A signed-in player's credential (or, on a server for this PC alone, a name).</summary>
    internal bool Knows(string credential) => logins.Resolve(credential) != null;

    internal async Task<string> AnswerAsync(string credential, string command)
    {
        string name = logins.Resolve(credential);
        string[] words = (command ?? "status").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        // (before sign-in: a launcher of another version should be able to say so)
        if (words.Length == 1 && words[0] == "version") return $"version {Program.Version} game {GameVersion(Program.GameDir()) ?? CardDataVersion() ?? "unknown"}";
        if (name == null) return Logins.Required ? Logins.Refused : "error: that player name can't be used (letters, digits, - and _, up to 24)";
        if (words.Length == 0 || !Allowed.Contains(words[0].ToLowerInvariant())) return "error: unknown draft command";
        if (words[0].Equals("lobby", StringComparison.OrdinalIgnoreCase)) return Lobby(name, words);
        if (words[0].Equals("rating", StringComparison.OrdinalIgnoreCase)) return logins.Accounts.Ratings.Status(name);
        if (words[0].Equals("ladder", StringComparison.OrdinalIgnoreCase)) return logins.Accounts.Ratings.Ladder();
        if (words[0].Equals("renew", StringComparison.OrdinalIgnoreCase)) return logins.Renew(name) is string fresh ? "ok " + fresh : "error: this server has no sign-in";
        // what an invite needs: the encrypted port and its key's fingerprint ('-' and '_' for '+' and '/')
        if (words[0].Equals("door", StringComparison.OrdinalIgnoreCase))
            return Door is not { Listening: true } ? "error: this server is for this PC only" : $"door {Door.Port} {Door.Key}";
        var args = new List<string> { "arena", words[0].ToLowerInvariant() };
        if (args[1] == "pick") args.Add(words.Length > 1 && int.TryParse(words[1], out int n) ? n.ToString() : "0");
        args.Add(name);
        string text = (await commands.RunAsync(args.ToArray())).Text;
        Log.Info("arena", $"{name}: {string.Join(' ', words)}");
        return text;
    }

    // lobby | lobby create | lobby join CODE | lobby open CODE | lobby leave (Game/ArenaLobbies.cs)
    private static string Lobby(string name, string[] words)
    {
        var lobbies = Game.ArenaLobbies.Shared;
        switch (words.Length > 1 ? words[1].ToLowerInvariant() : "status")
        {
            case "create": lobbies.Create(name); break;
            case "join":
                if (lobbies.Join(name, words.Length > 2 ? words[2] : "") is string problem) return "error: " + problem;
                break;
            case "open":
                if (lobbies.Open(name, words.Length > 2 ? words[2] : "") is string why) return "error: " + why;
                break;
            case "leave": lobbies.Leave(name); break;
            case "status": break;
            default: return "error: unknown lobby command";
        }
        if (words.Length > 1) Log.Info("arena", $"{name}: {string.Join(' ', words)} -> {lobbies.Status(name)}"); // (not every look)
        return lobbies.Status(name);
    }

    /// <param name="here">this PC's own draft port, not the encrypted one: by the address alone, a connection that some
    /// forwarding program on this PC passes on to the encrypted port would look local too</param>
    internal async Task ServeAsync(Stream stream, System.Net.IPAddress from, CancellationToken outer, bool here = false)
    {
        using (var patience = CancellationTokenSource.CreateLinkedTokenSource(outer))
        {
            patience.CancelAfter(TimeSpan.FromSeconds(30));
            CancellationToken ct = patience.Token;
            try
            {
                using var reader = new StreamReader(stream, new UTF8Encoding(false), leaveOpen: true);
                string line = await reader.ReadLineAsync(1000, ct) ?? "";
                string[] parts = line.Split('\t', 2);
                string command = parts.Length > 1 ? parts[1] : "status";
                // "name TAB login PASSWORD" / "name TAB register PASSWORD": the password is the rest of the line
                string[] passwords = command.StartsWith("password ") ? command[9..].Split('\t', 2) : Array.Empty<string>();
                string text = command.StartsWith("login ") ? SignIn(parts[0], false, command[6..], from)
                    : command.StartsWith("register ") ? SignIn(parts[0], true, command[9..], from, here)
                    : passwords.Length == 2 ? ChangePassword(parts[0], passwords[0], passwords[1], from)
                    : await AnswerAsync(parts[0], command);
                await stream.WriteAsync(new UTF8Encoding(false).GetBytes(text), ct);
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or InvalidDataException)
            {
                Log.Warn("arena", "bad draft connection: " + e.Message);
            }
        }
    }
}
