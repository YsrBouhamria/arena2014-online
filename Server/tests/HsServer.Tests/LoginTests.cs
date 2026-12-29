using System.Net;
using HsServer.Lobby;

namespace HsServer.Tests;

// Program.DoorAddress is one for the process (it turns sign-in on for every server): the classes that change it or need it unset
// run after all the others, not beside them (LobbyReplayTests logs in with a bare name).
[CollectionDefinition("bind address", DisableParallelization = true)]
public class BindAddressCollection;

/// <summary>Accounts with a password (Lobby/Logins.cs): who gets in at the lobby logon, and who doesn't.</summary>
[Collection("bind address")] // changes Program.DoorAddress
public class LoginTests
{
    // Anyone who reaches the encrypted port can cause log lines: the file starts over when full, and keeps one older one.
    [Fact]
    public void The_log_file_has_an_end()
    {
        string file = Path.Combine(Path.GetTempPath(), "hsserver-log-" + Guid.NewGuid().ToString("N"), "server.log");
        long before = Log.MaxFileBytes;
        try
        {
            Log.MaxFileBytes = 4000;
            Log.ToFile(file);
            for (int i = 0; i < 300; i++) Log.Info("test", new string('x', 100)); // 40 KB (and whatever other tests log meanwhile)
            Log.Info("test", "the last line");
            Log.ToFile(null!);
            Assert.InRange(new FileInfo(file).Length, 0, 4200); // (0: the last line filled it)
            Assert.InRange(new FileInfo(file + ".old").Length, 4000, 4200 + 4000); // (a line of another test may be long)
            Assert.Equal(2, Directory.GetFiles(Path.GetDirectoryName(file)!).Length);
            Assert.Contains("the last line", File.ReadAllText(file) + File.ReadAllText(file + ".old"));
        }
        finally
        {
            Log.ToFile(null!);
            Log.MaxFileBytes = before;
            Directory.Delete(Path.GetDirectoryName(file)!, recursive: true);
        }
    }

    // The encrypted port listens where the host said: on that address of this PC, or everywhere for the router's public one.
    [Fact]
    public void The_door_listens_on_the_address_the_host_chose()
    {
        Assert.Equal(IPAddress.Any, Program.DoorFor(IPAddress.Parse("203.0.113.7")));
        var mine = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces().SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Select(a => a.Address).Where(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork).ToList();
        Assert.NotEmpty(mine);
        foreach (IPAddress address in mine) Assert.Equal(address, Program.DoorFor(address));
    }

    // Until the logon nobody knows who a lobby connection is: it gets a short time and a few messages, then it is closed.
    [Fact]
    public async Task A_lobby_connection_that_does_not_log_on_is_closed()
    {
        var context = new LobbyContext { Account = new RecordedAccount(), SaveData = new SaveDataStore(), Matchmaker = new NoMatchmaker() };
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        Task server = new LobbyServer(context, port) { LogonTime = TimeSpan.FromMilliseconds(400) }.RunAsync(cts.Token);
        async Task<System.Net.WebSockets.ClientWebSocket> ConnectAsync()
        {
            var ws = new System.Net.WebSockets.ClientWebSocket();
            ws.Options.AddSubProtocol(HsServer.Protocol.BgsFrame.SubProtocol);
            await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/"), cts.Token);
            return ws;
        }
        async Task<bool> ClosedAsync(System.Net.WebSockets.ClientWebSocket ws)
        {
            try { return (await ws.ReceiveAsync(new byte[1000], cts.Token)).MessageType == System.Net.WebSockets.WebSocketMessageType.Close; }
            catch (System.Net.WebSockets.WebSocketException) { return true; }
        }
        var watch = System.Diagnostics.Stopwatch.StartNew();
        using (var silent = await ConnectAsync()) Assert.True(await ClosedAsync(silent));
        Assert.InRange(watch.ElapsedMilliseconds, 300, 5000);
        // and one that sends many messages, none of them a logon (here: not even a call)
        using (var noisy = await ConnectAsync())
        {
            watch.Restart();
            try { for (int i = 0; i < 30; i++) await noisy.SendAsync(new byte[] { 0, 0 }, System.Net.WebSockets.WebSocketMessageType.Binary, true, cts.Token); }
            catch (System.Net.WebSockets.WebSocketException) { }
            Assert.True(await ClosedAsync(noisy));
        }
        cts.Cancel();
        try { await server; } catch (OperationCanceledException) { }
    }

    [Fact]
    public void Only_a_signed_in_credential_opens_a_server_that_is_open_to_the_network()
    {
        string dir = Path.Combine(Path.GetTempPath(), "hsserver-logins-" + Guid.NewGuid().ToString("N"));
        IPAddress? before = Program.DoorAddress;
        try
        {
            var store = new AccountStore(dir, new RecordedAccount(), null, null);
            Logins logins = store.Logins;

            // this PC only: names are enough, as before
            Assert.False(Logins.Required);
            Assert.Equal("Bob", store.NameForLogon("LOCAL:Bob"));
            Assert.Equal("default", store.NameForLogon(LobbySession.LocalAuthToken));
            foreach (string? not in new[] { "LOCAL:bad name", "LOCAL:", "something-else", null }) Assert.Null(store.NameForLogon(not!)); // (not a name, not a token)

            Program.DoorAddress = IPAddress.Loopback; // (any door at all, the one for tests too)
            Assert.True(Logins.Required);

            Assert.NotNull(logins.Register("Ann", "short"));
            Assert.NotNull(logins.Register("default", "long-enough-1"));
            Assert.NotNull(logins.Register("Ünn", "long-enough-1"));
            Assert.Null(logins.Register("Ann", "ann-password"));
            Assert.Equal("that name is taken", logins.Register("ANN", "other-password"));
            Assert.Null(logins.Register("Bob", "bob-password"));

            Assert.Null(logins.Login("Ann", "wrong-password", out string problem));
            Assert.Equal("wrong name or password", problem);
            Assert.Null(logins.Login("Nobody", "ann-password", out problem));
            Assert.False(Directory.Exists(Path.Combine(dir, "nobody"))); // an unknown name makes no account

            string ann = logins.Login("ann", "ann-password", out problem)!;
            Assert.Null(problem);
            Assert.StartsWith("Ann.", ann); // the account's own spelling
            string bob = logins.Login("Bob", "bob-password", out _)!;

            // the doors: lobby logon (the draft ports and the shop call the same Resolve)
            Assert.Equal("Ann", store.NameForLogon("LOCAL:" + ann));
            Assert.Null(store.NameForLogon("LOCAL:Ann"));                       // a bare name
            Assert.Null(store.NameForLogon(LobbySession.LocalAuthToken));       // the bootstrap token
            Assert.Null(logins.Resolve("Bob." + ann[(ann.IndexOf('.') + 1)..])); // Ann's signature with Bob's name
            string[] parts = ann.Split('.');
            Assert.Null(logins.Resolve($"{parts[0]}.{long.Parse(parts[1]) + 1}.{parts[2]}")); // a changed expiry
            Assert.Null(logins.Resolve($"{parts[0]}.1.{parts[2]}"));
            Assert.Equal("Bob", logins.Resolve(bob));

            // a restart: a new store, the same files
            Assert.Equal("Ann", new AccountStore(dir, new RecordedAccount(), null, null).Logins.Resolve(ann));

            // five wrong passwords lock the name for a minute, the right one too
            for (int i = 0; i < 5; i++) logins.Login("Bob", "guess-" + i, out _);
            Assert.Null(logins.Login("Bob", "bob-password", out problem));
            Assert.StartsWith("too many", problem);

            // a changed password: the old one and its credentials stop working, other players' stay
            Assert.Null(logins.Change("Ann", "not-it-at-all", "ann-password-2", out problem));
            Assert.Null(logins.Change("Ann", "ann-password", "short", out problem));
            Assert.StartsWith("the password needs", problem);
            Assert.Null(logins.Change("Ann", "ann-password", "tab\tinside-it", out problem));
            Assert.Equal("Ann", logins.Resolve(ann));
            string changed = logins.Change("ann", "ann-password", "ann-password-2", out problem)!;
            Assert.Null(problem);
            Assert.Equal("Ann", logins.Resolve(changed));
            Assert.Null(logins.Resolve(ann));
            Assert.Null(logins.Login("Ann", "ann-password", out _));
            Assert.Equal("Bob", logins.Resolve(bob));

            // the admin's reset; it also ends Bob's lock
            Assert.Null(logins.Reset("Nobody"));
            string given = logins.Reset("Bob")!;
            Assert.Null(logins.Resolve(bob));
            Assert.NotNull(logins.Login("Bob", given, out _));

            // banned: not even the right password or an earlier sign-in gets in; the others stay; undone, all is as before
            Assert.False(logins.Ban("Nobody", true));
            Assert.True(logins.Ban("ann", true));
            Assert.Null(logins.Resolve(changed));
            Assert.Null(logins.Login("Ann", "ann-password-2", out problem));
            Assert.Equal("this account is banned", problem);
            Assert.NotNull(logins.Login("Bob", given, out _));
            Assert.True(logins.Ban("Ann", false));
            Assert.Equal("Ann", logins.Resolve(changed));

            // limits per address: five new accounts an hour, thirty wrong passwords in ten minutes; not for this PC
            DateTime now = DateTime.UtcNow;
            logins.Now = () => now;
            IPAddress far = IPAddress.Parse("203.0.113.7"), other = IPAddress.Parse("203.0.113.8");
            for (int i = 0; i < 5; i++) Assert.Null(logins.Register("far" + i, "long-enough-1", far));
            Assert.StartsWith("too many new accounts", logins.Register("far5", "long-enough-1", far.MapToIPv6()));
            Assert.Null(logins.Register("far5", "long-enough-1", other));
            Assert.Null(logins.Register("far6", "long-enough-1", IPAddress.Loopback));
            for (int i = 0; i < 30; i++) logins.Login("far" + i % 7, "wrong-guess", out _, far); // (spread over names: none is locked by itself)
            Assert.Null(logins.Login("Ann", "ann-password-2", out problem, far));
            Assert.Contains("your address", problem);
            Assert.NotNull(logins.Login("Ann", "ann-password-2", out _, other));
            now += TimeSpan.FromMinutes(11);
            Assert.NotNull(logins.Login("Ann", "ann-password-2", out _, far));
            Assert.NotNull(logins.Register("far7", "long-enough-1", far));
            now += TimeSpan.FromMinutes(50);
            Assert.Null(logins.Register("far7", "long-enough-1", far));

            // the same limit for someone on another PC, who comes in through the encrypted port with their real address
            now += TimeSpan.FromMinutes(11);
            var draft = new Admin.ArenaServer(null!, logins, 0);
            string Knock(string line, string from, bool here = false)
            {
                using var wire = new MemoryStream();
                wire.Write(System.Text.Encoding.UTF8.GetBytes(line + "\n"));
                long sent = wire.Position;
                wire.Position = 0;
                draft.ServeAsync(wire, IPAddress.Parse(from), CancellationToken.None, here).Wait();
                return System.Text.Encoding.UTF8.GetString(wire.ToArray()[(int)sent..]);
            }
            for (int i = 0; i < 42; i++)
            {
                if (i % 7 == 0) now += TimeSpan.FromSeconds(61); // (no name stays locked by itself)
                Knock($"far{i % 7}\tlogin wrong-guess", "203.0.113.99");
            }
            Assert.Contains("your address", Knock("Ann\tlogin ann-password-2", "203.0.113.99"));
            Assert.StartsWith("ok ", Knock("Ann\tlogin ann-password-2", "203.0.113.98"));

            // an account from before passwords: its first password only from this PC's draft port (whoever runs the server), or by
            // the admin's reset. Not from another PC and not from the web page, where it would go to whoever asks first.
            store.Get("Oldie");
            store.Get("Oldie2");
            Assert.Equal("that name is taken", logins.Register("Oldie", "long-enough-1", IPAddress.Parse("203.0.113.50")));
            Assert.Equal("that name is taken", logins.Register("Oldie", "long-enough-1", IPAddress.Loopback)); // (as the web page asks)
            Assert.Equal("error: that name is taken", Knock("Oldie\tregister long-enough-1", "203.0.113.50"));
            // (nor through the encrypted port from this PC's own address: a forwarding program here would look like that)
            Assert.Equal("error: that name is taken", Knock("Oldie\tregister long-enough-1", "127.0.0.1"));
            Assert.Equal("error: no account has that name", Knock("Oldie\tlogin long-enough-1", "127.0.0.1", here: true));
            Assert.StartsWith("ok Oldie.", Knock("Oldie\tregister long-enough-1", "127.0.0.1", here: true));
            Assert.NotNull(logins.Login("Oldie2", logins.Reset("Oldie2")!, out _));

            Assert.DoesNotContain("ann-password", File.ReadAllText(Path.Combine(dir, "ann", "auth.json")));
        }
        finally
        {
            Program.DoorAddress = before!;
            Directory.Delete(dir, recursive: true);
        }
    }

    // The Mac setup cannot be run here. Asked of bash itself (Git's, where it is installed): the script a Mac gets, and the
    // launcher it writes there, have no syntax error, and the launcher starts the Perl that the setup found.
    [Fact]
    public void The_Mac_script_and_the_launcher_it_writes_are_valid_bash()
    {
        const string bash = @"C:\Program Files\Git\bin\bash.exe";
        if (!File.Exists(bash)) return;
        string dir = Directory.CreateTempSubdirectory("arena-mac").FullName;
        try
        {
            (int Code, string Out) Run(string file, bool check)
            {
                var info = new System.Diagnostics.ProcessStartInfo(bash) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
                if (check) info.ArgumentList.Add("-n");
                info.ArgumentList.Add(Path.Combine(dir, file).Replace('\\', '/'));
                using var p = System.Diagnostics.Process.Start(info)!;
                string said = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
                p.WaitForExit();
                return (p.ExitCode, said);
            }
            string script = HsServer.Admin.DraftWeb.MacScript.Replace("\r\n", "\n");
            File.WriteAllText(Path.Combine(dir, "setup.sh"), script);
            Assert.Equal((0, ""), Run("setup.sh", check: true));

            // the launcher: the text between its two marks, filled in as the setup does
            const string from = "cat > \"$DIR/Arena 2014.command\" <<EOF\n";
            int start = script.IndexOf(from, StringComparison.Ordinal) + from.Length, end = script.IndexOf("\nEOF\n", start, StringComparison.Ordinal);
            Assert.True(start > from.Length && end > start);
            File.WriteAllText(Path.Combine(dir, "fill.sh"), "DIR=/Users/ann/Arena2014 HOST=203.0.113.7 PORT=1125 PIN=abc= NAME=Ann LOBBY=ABCDE PERL=/usr/bin/perl\ncat <<EOF\n" + script[start..end] + "\nEOF\n");
            var (code, launcher) = Run("fill.sh", check: false);
            Assert.Equal(0, code);
            File.WriteAllText(Path.Combine(dir, "launcher.sh"), launcher);
            Assert.Equal((0, ""), Run("launcher.sh", check: true));
            Assert.Contains("\"/usr/bin/perl\" \"/Users/ann/Arena2014/tunnel.pl\" \"203.0.113.7\" \"1125\" \"abc=\" &", launcher);
            Assert.DoesNotContain("\\$", launcher); // (what the launcher works out itself arrived as "$...")
            Assert.Contains("if ! curl -sS -o /dev/null --max-time 20 \"$WEB/\"; then", launcher);
        }
        finally { Directory.Delete(dir, true); }
    }
}
