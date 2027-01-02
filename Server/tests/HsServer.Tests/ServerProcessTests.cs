using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using Arena2014;
using Blizzard.GameService.Protocol;
using Blizzard.GameService.Protocol.Authentication.V2.Client;
using Blizzard.GameService.Protocol.Connection.V1;
using Blizzard.GameService.Protocol.GameUtilities.V2.Client;
using Blizzard.GameService.Protocol.Matchmaking.V2;
using Blizzard.GameService.Protocol.Matchmaking.V2.Client;
using Google.Protobuf;
using HsServer.Engine;
using HsServer.Lobby;
using HsServer.Protocol;
using PegasusGame;
using Xunit.Abstractions;
using static HsServer.Tests.ArenaLobbyTests;
using BgsAttribute = Blizzard.GameService.Protocol.V2.Attribute;
using Variant = Blizzard.GameService.Protocol.V2.Variant;

namespace HsServer.Tests;

/// <summary>Local addition: the real server program, started as the launcher starts it (own state folder and ports), used by
/// two players the way their clients do: register, draft, log on, queue, play. The server is killed in the middle of the
/// game and started again. Bob is on another PC: everything of his goes through the encrypted port, by the launcher's Tunnel.</summary>
public class ServerProcessTests(ITestOutputHelper output)
{
    // ARENA2014_TEST_HOST=<this PC's network address>: the launcher's own copy of the server, open to the network on port
    // 1125 for as long as the test runs. Without it everything stays on this PC.
    private static readonly string? Network = Environment.GetEnvironmentVariable("ARENA2014_TEST_HOST");
    private static readonly string Host = Network ?? "127.0.0.1";

    [Fact]
    public async Task Two_players_queue_play_and_are_rated_across_a_server_restart()
    {
        string state = Path.Combine(Path.GetTempPath(), "hs-server-" + Guid.NewGuid().ToString("N"));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(80));
        CancellationToken ct = cts.Token;
        var server = await Server.StartAsync(state, ct);
        if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(state, "door.pfx")));
        Tunnel? tunnel = null;
        try
        {
            Assert.Matches(@"^version \d+\.\d+\.\d+ game \S+$", await server.AskAsync("-", "version")); // before any sign-in
            Assert.True(Invite.Private("192.168.1.20") && Invite.Private("100.101.1.2") && Invite.Private("172.20.0.1") && Invite.Private("10.0.0.5"));
            Assert.False(Invite.Private("172.32.0.1") || Invite.Private("8.8.8.8") || Invite.Private("example.org") || Invite.Private("100.128.0.1"));
            string door = await server.AskAsync("Ann", "door");
            Assert.Equal("error: sign in first", door); // (an invite is for players to give)
            // accounts and decks, over the launcher's port
            Assert.Equal("error: sign in first", await server.AskAsync("Ann", "status"));
            string ann = await server.SignUpAsync("Ann");
            string[] key = (await server.AskAsync(ann, "door")).Trim().Split(' ');
            Invite invite = Invite.Parse($"come and play! arena2014://{Host}:{key[1]}/{key[2]}/ABCDE see you")!;
            Assert.Equal((server.DoorPort, "ABCDE"), (invite.Port, invite.Lobby));
            var ports = new[] { (server.LobbyPort, "lobby"), (server.GamePort, "game"), (server.DraftPort, "draft"), (server.WebPort, "web") };
            tunnel = await Tunnel.OpenAsync(invite, null, ports);
            string bob = await server.SignUpAsync("Bob", tunnel.Address);
            // another server's key: refused before anything is sent
            var wrong = await Assert.ThrowsAsync<InvalidOperationException>(() => Tunnel.OpenAsync(invite with { Key = new string('A', 43) }, invite, ports));
            Assert.Contains("not the one that made this invite", wrong.Message);
            // a network that does not know the server's name: its number, with the same key
            Invite unknown = invite with { Host = "arena.invalid" };
            using (Tunnel byNumber = await Tunnel.OpenAsync(unknown, invite, ports))
                Assert.StartsWith("version ", await server.AskAsync("-", "version", byNumber.Address));
            await Assert.ThrowsAsync<InvalidOperationException>(() => Tunnel.OpenAsync(unknown, null, ports));
            await RefusalsAsync(invite, ann, ct);
            if (Network != null)
                foreach (var (port, _) in ports) // only the encrypted port is there for others
                    await Assert.ThrowsAnyAsync<SocketException>(async () => { using var tcp = new TcpClient(); await tcp.ConnectAsync(Host, port, ct); });
            // Bob changes the password in the launcher, then on the web page: only the newest credential works
            // a signed-in player gets another 30 days without the password; a bare name gets nothing
            string renewed = await server.AskAsync(bob, "renew");
            Assert.StartsWith("ok Bob.", renewed);
            Assert.StartsWith("rating ", await server.AskAsync(renewed[3..].Trim(), "rating"));
            Assert.Equal("error: sign in first", await server.AskAsync("Bob", "renew"));
            string bob1 = bob, bob2 = await server.AskAsync("Bob", $"password {Server.Password}\ttest-password-2");
            Assert.StartsWith("ok ", bob2);
            using (var http = new HttpClient())
            {
                // the web page needs nothing from elsewhere; card pictures are for signed-in players, and only of the draft's cards
                string web = $"http://{tunnel.Address}:{server.WebPort}/";
                Assert.DoesNotContain("https://", await http.GetStringAsync(web, ct));
                Assert.Equal(System.Net.HttpStatusCode.Forbidden, (await http.GetAsync(web + "card?id=GVG_096", ct)).StatusCode);
                using var known = new HttpRequestMessage(HttpMethod.Get, web + "card?id=../door.pfx") { Headers = { { "Authorization", "Bearer " + ann } } };
                Assert.Equal(System.Net.HttpStatusCode.NotFound, (await http.SendAsync(known, ct)).StatusCode);
                var form = new FormUrlEncodedContent(new Dictionary<string, string> { ["name"] = "Bob", ["password"] = "test-password-2", ["change"] = "test-password-3" });
                bob = await (await http.PostAsync($"http://{tunnel.Address}:{server.WebPort}/login", form, ct)).Content.ReadAsStringAsync(ct);
            }
            Assert.StartsWith("ok ", bob);
            bob = bob[3..].Trim();
            foreach (string dead in new[] { "Bob", bob1, renewed[3..].Trim(), bob2[3..].Trim() }) Assert.Equal("error: sign in first", await server.AskAsync(dead, "status", tunnel.Address));
            // (the first draft makes a connected game sign in again: one that says nothing any more does not hold it up)
            using (await LobbyClient.LogOnAsync(server.LobbyPort, ann, ct))
                foreach (string who in new[] { ann, bob }) Assert.Contains("deck ready", await server.AskAsync(who, "auto").WaitAsync(TimeSpan.FromSeconds(20)));

            // the lobby: a bare name is refused, a credential gets in
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => LobbyClient.LogOnAsync(server.LobbyPort, "Ann", ct));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => LobbyClient.LogOnAsync(server.LobbyPort, "Ann", ct, tunnel.Address));
            using LobbyClient annLobby = await LobbyClient.LogOnAsync(server.LobbyPort, ann, ct), bobLobby = await LobbyClient.LogOnAsync(server.LobbyPort, bob, ct, tunnel.Address);
            Assert.Null(await annLobby.UnfinishedAsync(ct));

            await annLobby.QueueAsync(ct);
            await bobLobby.QueueAsync(ct);
            Ticket a = await annLobby.MatchedAsync(ct), b = await bobLobby.MatchedAsync(ct);
            Assert.Contains(" (rated)", server.Log);
            Assert.Equal(("127.0.0.1", server.GamePort), (a.Host, a.Port));
            Assert.Equal((tunnel.Address, 3724), (b.Host, b.Port)); // his own end of the tunnel: the launcher's is always on 3724
            b = b with { Port = server.GamePort }; // (this test's is not)
            int seatA = a.Handle < b.Handle ? 1 : 2; // (seat 1 gets the first handle)

            // both leave the first turn alone until its rope is there, then play some turns, then the server dies
            using (var half = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                int moves = 0;
                Action count = () => { if (Interlocked.Increment(ref moves) == 14) half.Cancel(); };
                try { await Task.WhenAll(PlayAsync(a, seatA, half.Token, waitForRope: true, count), PlayAsync(b, 3 - seatA, half.Token, waitForRope: true, count)); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
                Assert.Equal(14, moves);
            }
            Assert.Single(Directory.GetFiles(Path.Combine(state, "games")));
            server.Kill();
            server = await Server.StartAsync(state, ct, server);
            output.WriteLine(string.Join("\n", server.Log.Split('\n').Where(l => l.Contains("matchmaking"))));
            Assert.Contains("game restored: ", server.Log);

            // Ann's client logs in again and is offered the game; Bob's just retries its game connection
            using LobbyClient again = await LobbyClient.LogOnAsync(server.LobbyPort, ann, ct);
            var offered = await again.UnfinishedAsync(ct);
            Assert.NotNull(offered);
            using (LobbyClient bobAgain = await LobbyClient.LogOnAsync(server.LobbyPort, bob, ct, tunnel.Address))
                Assert.True(await bobAgain.UnfinishedAsync(ct) is { Port: 3724 } his && his.Address == tunnel.Address);
            Assert.Equal((a.Handle, a.Password, server.GamePort), (offered.GameHandle, offered.AuroraPassword, offered.Port));
            Assert.Equal(PegasusShared.GameType.GT_RANKED, offered.GameType); // the queue's 30, in the client's own numbering

            bool[] won = await Task.WhenAll(PlayAsync(a, seatA, ct), PlayAsync(b, 3 - seatA, ct));
            Assert.NotEqual(won[0], won[1]);
            using (LobbyClient bobAgain = await LobbyClient.LogOnAsync(server.LobbyPort, bob, ct, tunnel.Address)) Assert.Null(await bobAgain.UnfinishedAsync(ct));
            (string winner, string loser) = won[0] ? (ann, bob) : (bob, ann);
            await server.WaitForLogAsync("two-player game over", ct);
            foreach (var (who, record) in new[] { (loser, "record 0-1"), (winner, "record 1-0") }) // (written one after the other)
                while (!(await server.AskAsync(who, "status")).Contains(record)) await Task.Delay(100, ct);
            Assert.Empty(Directory.GetFiles(Path.Combine(state, "games")));
            Assert.StartsWith("rating 1016: 1 won of 1", await server.AskAsync(winner, "rating"));
            Assert.StartsWith("rating 984: 0 won of 1", await server.AskAsync(loser, "rating"));
            Assert.Null(await again.UnfinishedAsync(ct));
            if (Network != null)
            {
                // someone on another PC guessing passwords: 30 wrong ones close the door for that address, and for no other
                for (int i = 0; i < 7; i++) await server.SignUpAsync("Guess" + i);
                for (int i = 0; i < 30; i++) Assert.StartsWith("error: wrong name or password", await server.AskAsync("Guess" + i / 5, "login wrong-guess", tunnel.Address));
                Assert.Contains("your address", await server.AskAsync("Guess6", "login " + Server.Password, tunnel.Address));
                Assert.StartsWith("ok ", await server.AskAsync("Guess6", "login " + Server.Password));
            }
            foreach (string secret in new[] { ann, bob, bob1, Server.Password, "test-password-2", "test-password-3" }) Assert.DoesNotContain(secret, server.AllLogs);
            Assert.DoesNotContain("\n   at ", server.AllLogs); // nothing a stranger tried above left a stack trace in the log
        }
        catch (Exception) { output.WriteLine(server.Log); throw; }
        finally
        {
            tunnel?.Dispose();
            server.Kill();
            Directory.Delete(state, recursive: true);
        }
    }

    // What a stranger can try on the encrypted port. Each ends quickly, and the server goes on.
    private static async Task RefusalsAsync(Invite to, string signedIn, CancellationToken ct)
    {
        async Task<string> Say(string text, bool tls = true)
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(to.Host, to.Port, ct);
            Stream s = tcp.GetStream();
            if (tls)
            {
                var secure = new System.Net.Security.SslStream(s, false, (_, _, _, _) => true);
                await secure.AuthenticateAsClientAsync("x");
                s = secure;
            }
            try
            {
                await s.WriteAsync(Encoding.ASCII.GetBytes(text), ct);
                return await new StreamReader(s).ReadToEndAsync(ct);
            }
            catch (IOException) { return ""; }
        }
        Assert.Equal("", await Say("GET / HTTP/1.1\r\n\r\n", tls: false)); // not encrypted
        Assert.Equal("", await Say("arena1 admin\nhelp\n"));               // the admin console is not one of the services
        Assert.Equal("", await Say(new string('x', 5000)));
        Assert.Equal("", await Say("arena1 draft\n" + new string('x', 5000)));
        Assert.Equal("error: sign in first", await Say("arena1 draft\nAnn\tstatus\n"));
        Assert.Contains("404", await Say("GET /mac?$(id) HTTP/1.1\r\nHost: 127.0.0.1\r\n\r\n"));
        Assert.Contains("404", await Say("GET /mac HTTP/1.1\r\nHost: \"$(id)\"\r\n\r\n"));
        Assert.Contains("404", await Say("GET /draft?cmd=status HTTP/1.1\r\nHost: x\r\n\r\n"));
        // the shop tells a stranger nothing and hangs up after the first line; the lobby and the game hang up too
        string shop = await Say("arena1 shop\n{\"op\":\"pages\"}\n{\"op\":\"pages\"}\n");
        Assert.Contains("BAD_REQUEST", shop);
        Assert.Single(shop.Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.Single((await Say("arena1 shop\nnot json at all\n{\"op\":\"pages\"}\n")).Split('\n', StringSplitOptions.RemoveEmptyEntries));
        // a signed-in player is answered, until a line without the sign-in
        string[] answers = (await Say("arena1 shop\n{\"op\":\"balance\",\"player\":\"" + signedIn + "\",\"request\":\"{}\"}\n{\"op\":\"pages\",\"player\":\"" + signedIn + "\"}\n{\"op\":\"pages\"}\n{\"op\":\"pages\"}\n"))
            .Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(3, answers.Length);
        Assert.DoesNotContain(answers.Take(2), a => a.Contains("BAD_REQUEST"));
        Assert.Contains("BAD_REQUEST", answers[2]);
        Assert.StartsWith("HTTP/1.1 400", await Say("arena1 lobby\nGET / HTTP/1.1\r\n\r\n"));
        Assert.Equal("", await Say("arena1 game\n" + new string('\0', 8)));       // a frame that is no handshake
        Assert.Equal("", await Say("arena1 game\n\u0001\0\0\0\u0002\0\0\0xx")); // nor this: two bytes that are no message
        // another web site open in a player's browser may not post to the page's login
        string post(string origin) => "arena1 web\nPOST /login HTTP/1.1\r\nHost: 127.0.0.1:1124\r\n" + origin + "Content-Length: 37\r\n\r\nname=Eve&password=long-enough-1&new=1";
        Assert.Contains("403", await Say(post("Origin: http://evil.example\r\n")));
        Assert.Contains("\r\n\r\nok Eve.", await Say(post("Origin: http://127.0.0.1:1124\r\n")));
        // new accounts are limited per address on this port, also from this PC's own (Bob and Eve were the first two of five)
        for (int i = 0; i < 3; i++) Assert.StartsWith("ok Fw", await Say($"arena1 draft\nFw{i}\tregister long-enough-1\n"));
        Assert.StartsWith("error: too many new accounts", await Say("arena1 draft\nFw3\tregister long-enough-1\n"));
        string script = await Say("GET /mac?ABCDE HTTP/1.1\r\nHost: 192.168.1.20:1125\r\n\r\n");
        Assert.Contains("HOST=\"192.168.1.20\"", script);
        Assert.Contains($"PIN=\"{to.Pin}\"", script);
        Assert.Contains("LOBBY=\"ABCDE\"", script);
        Assert.DoesNotContain("\"__", script);
    }

    [Fact]
    public async Task Players_with_the_same_record_are_matched_first()
    {
        string state = Path.Combine(Path.GetTempPath(), "hs-server-" + Guid.NewGuid().ToString("N"));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        CancellationToken ct = cts.Token;
        var server = await Server.StartAsync(state, ct);
        var players = new List<LobbyClient>();
        try
        {
            var runs = new[] { ("Ann", 2, 0), ("Bob", 0, 0), ("Cid", 2, 0), ("Dan", 1, 0) };
            var who = new List<string>();
            foreach (var (name, _, _) in runs)
            {
                who.Add(await server.SignUpAsync(name));
                Assert.Contains("deck ready", await server.AskAsync(who[^1], "auto"));
            }
            server.Kill();
            foreach (var (name, wins, losses) in runs)
            {
                string file = Path.Combine(state, "arena", name + ".json");
                var run = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file))!;
                (run["Wins"], run["Losses"]) = (wins, losses);
                File.WriteAllText(file, run.ToJsonString());
            }
            server = await Server.StartAsync(state, ct, server);
            foreach (string w in who) players.Add(await LobbyClient.LogOnAsync(server.LobbyPort, w, ct));
            foreach (LobbyClient p in players) await p.QueueAsync(ct); // Ann and Bob wait for someone nearer; Cid is Ann's
            foreach (LobbyClient p in players) await p.MatchedAsync(ct);
            string[] pairs = server.Log.Split('\n').Where(l => l.Contains("two players: ")).ToArray();
            Assert.Equal(2, pairs.Length);
            Assert.True(pairs[0].Contains("Ann (") && pairs[0].Contains("Cid ("), pairs[0]);
            Assert.True(pairs[1].Contains("0-0, 1000)") && pairs[1].Contains("1-0, 1000)"), pairs[1]);
            // nobody there: no computer opponent after 30 s; who comes later is the match
            string eve = await server.SignUpAsync("Eve"), fay = await server.SignUpAsync("Fay");
            foreach (string w in new[] { eve, fay }) { Assert.Contains("deck ready", await server.AskAsync(w, "auto")); players.Add(await LobbyClient.LogOnAsync(server.LobbyPort, w, ct)); }
            await players[4].QueueAsync(ct);
            await players[4].CancelAsync(ct); // the real client only searches again once it was told that it left
            await players[4].QueueAsync(ct);
            Task<Ticket> alone = players[4].MatchedAsync(ct);
            await Task.Delay(TimeSpan.FromSeconds(33), ct);
            Assert.False(alone.IsCompleted);
            // the dashboard: two matches, Eve searches, all are online; for this PC's own browser page only
            using (var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{server.DashboardPort}") })
            {
                var now = System.Text.Json.Nodes.JsonNode.Parse(await http.GetStringAsync("/data", ct))!;
                Assert.Equal(6, now["online"]!.AsArray().Count);
                Assert.Equal(2, now["games"]!.AsArray().Count);
                Assert.Equal("Ann,Cid", string.Join(',', new[] { "one", "two" }.Select(k => (string)now["games"]![0]![k]!).Order()));
                Assert.Equal("Eve", (string)now["searching"]![0]!["name"]!);
                Assert.Contains("Arena 2014 server", await http.GetStringAsync("/", ct));
                Assert.NotNull(System.Text.Json.Nodes.JsonNode.Parse(await http.GetStringAsync("/history?hours=1", ct))!["points"]);
                using var foreign = new HttpRequestMessage(HttpMethod.Get, "/data") { Headers = { Host = "evil.example" } };
                Assert.Equal(System.Net.HttpStatusCode.Forbidden, (await http.SendAsync(foreign, ct)).StatusCode);
            }
            await players[5].QueueAsync(ct);
            await players[5].MatchedAsync(ct);
            await alone;
            Assert.Equal(3, server.Log.Split('\n').Count(l => l.Contains("two players: ")));
        }
        finally
        {
            foreach (LobbyClient p in players) p.Dispose();
            server.Kill();
            Directory.Delete(state, true);
        }
    }

    /// <summary>ARENA2014_TEST_INVITE=arena2014://...: two new players on that running server (a rented machine, say), both through
    /// its encrypted port, in a lobby of their own (nobody else is matched with them, nothing is rated). Their accounts, named
    /// test-..., stay there. Without it this does nothing.</summary>
    [Fact]
    public async Task Two_players_play_a_whole_match_on_the_server_of_an_invite()
    {
        if (Environment.GetEnvironmentVariable("ARENA2014_TEST_INVITE") is not { Length: > 0 } text) return;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(100));
        CancellationToken ct = cts.Token;
        var at = new Server { LobbyPort = FreePort(), GamePort = FreePort(), DraftPort = FreePort() };
        using Tunnel tunnel = await Tunnel.OpenAsync(Invite.Parse(text)!, null, (at.LobbyPort, "lobby"), (at.GamePort, "game"), (at.DraftPort, "draft"));
        output.WriteLine(await at.AskAsync("-", "version", tunnel.Address));
        string id = Guid.NewGuid().ToString("N")[..8], one = await at.SignUpAsync($"test-{id}-1", tunnel.Address), two = await at.SignUpAsync($"test-{id}-2", tunnel.Address);
        foreach (string who in new[] { one, two }) Assert.Contains("deck ready", await at.AskAsync(who, "auto", tunnel.Address));
        string code = (await at.AskAsync(one, "lobby create", tunnel.Address)).Split(' ', ':')[1];
        Assert.Contains(" and ", await at.AskAsync(two, "lobby join " + code, tunnel.Address));
        using LobbyClient a = await LobbyClient.LogOnAsync(at.LobbyPort, one, ct, tunnel.Address), b = await LobbyClient.LogOnAsync(at.LobbyPort, two, ct, tunnel.Address);
        await a.QueueAsync(ct);
        await a.CancelAsync(ct);
        await a.QueueAsync(ct);
        await b.QueueAsync(ct);
        Ticket first = await a.MatchedAsync(ct), second = await b.MatchedAsync(ct);
        Assert.Equal((tunnel.Address, 3724), (first.Host, first.Port)); // where the launcher's end of the tunnel listens
        (first, second) = (first with { Port = at.GamePort }, second with { Port = at.GamePort }); // (this test's end is elsewhere)
        int seat = first.Handle < second.Handle ? 1 : 2;
        bool[] won = await Task.WhenAll(PlayAsync(first, seat, ct), PlayAsync(second, 3 - seat, ct));
        Assert.NotEqual(won[0], won[1]);
        while (!(await at.AskAsync(won[0] ? one : two, "status", tunnel.Address)).Contains("record 1-0")) await Task.Delay(100, ct);
        Assert.Contains("no rated games", await at.AskAsync(one, "rating", tunnel.Address));
    }

    /// <summary>ARENA2014_STRESS=lobbyport,gameport,draftport,players,think,seconds: that many players at once on a running server's inner
    /// ports (ssh -L brings them here; the encrypted port allows 40 connections an address), in pairs, one match after the other,
    /// with "think" ms before each move. Leaves its accounts there: back the server up before, restore after. Without it: nothing.</summary>
    [Fact]
    public async Task Many_players_at_once()
    {
        if (Environment.GetEnvironmentVariable("ARENA2014_STRESS") is not { Length: > 0 } text) return;
        int[] n = text.Split(',').Select(int.Parse).ToArray();
        var at = new Server { LobbyPort = n[0], GamePort = n[1], DraftPort = n[2] };
        var lag = new System.Collections.Concurrent.ConcurrentBag<double>();
        var errors = new System.Collections.Concurrent.ConcurrentBag<string>();
        int ended = 0, ready = 0;
        string run = Guid.NewGuid().ToString("N")[..6];
        using var end = new CancellationTokenSource(TimeSpan.FromSeconds(110));
        CancellationToken ct = end.Token;
        async Task DeckAsync(string who)
        {
            for (int i = 0; i < 3; i++) if ((await at.AskAsync(who, i == 1 ? "start" : "auto")).Contains("deck ready")) return;
            throw new InvalidOperationException("no deck");
        }
        async Task PairAsync(int pair)
        {
            try
            {
                string one = await at.SignUpAsync($"test-{run}-{pair}a"), two = await at.SignUpAsync($"test-{run}-{pair}b");
                string code = (await at.AskAsync(one, "lobby create")).Split(' ', ':')[1];
                await at.AskAsync(two, "lobby join " + code);
                if (Interlocked.Increment(ref ready) == n[3] / 2) end.CancelAfter(TimeSpan.FromSeconds(n[5]));
                while (true)
                {
                    await DeckAsync(one);
                    await DeckAsync(two);
                    using LobbyClient a = await LobbyClient.LogOnAsync(at.LobbyPort, one, ct), b = await LobbyClient.LogOnAsync(at.LobbyPort, two, ct);
                    await a.QueueAsync(ct);
                    await b.QueueAsync(ct);
                    Ticket first = await a.MatchedAsync(ct) with { Host = "127.0.0.1", Port = n[1] }, second = await b.MatchedAsync(ct) with { Host = "127.0.0.1", Port = n[1] };
                    int seat = first.Handle < second.Handle ? 1 : 2;
                    await Task.WhenAll(PlayAsync(first, seat, ct, think: n[4], lag: lag), PlayAsync(second, 3 - seat, ct, think: n[4], lag: lag));
                    Interlocked.Increment(ref ended);
                    await Task.Delay(500, ct); // (the result is written)
                }
            }
            catch (Exception) when (ct.IsCancellationRequested) { }
            catch (Exception e) { errors.Add(e.GetType().Name + ": " + e.Message.Split('\n')[0]); }
        }
        await Task.WhenAll(Enumerable.Range(0, n[3] / 2).Select(async i => { await Task.Delay(i * 40); await PairAsync(i); }));
        double[] ms = lag.Order().ToArray();
        string Part(double p) => ms.Length == 0 ? "-" : $"{ms[(int)((ms.Length - 1) * p)]:0} ms";
        output.WriteLine($"{n[3]} players ({ready * 2} in): {ended} matches ended, {ms.Length} moves, answer half {Part(.5)}, 95% {Part(.95)}, 99% {Part(.99)}, worst {Part(1)}, errors {errors.Count}");
        foreach (var g in errors.GroupBy(e => e)) output.WriteLine($"{g.Count()} x {g.Key}");
        Assert.Empty(errors);
        Assert.Equal(n[3] / 2, ready);
    }

    /// <summary>What the matchmaker tells a client about its game.</summary>
    private sealed record Ticket(string Host, int Port, int Handle, int ClientHandle, string Password);

    // A game client that plays the last thing it can each time it is asked. True = won.
    private static async Task<bool> PlayAsync(Ticket game, int me, CancellationToken ct, bool waitForRope = false, Action? asked = null, int think = 0, System.Collections.Concurrent.ConcurrentBag<double>? lag = null)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(game.Host, game.Port, ct);
        NetworkStream s = tcp.GetStream();
        await Write(s, new Handshake { GameHandle = game.Handle, Password = game.Password, ClientHandle = game.ClientHandle, Version = "test", Platform = new PegasusShared.Platform { Name = "test", UniqueDeviceIdentifier = "test" } });
        Assert.IsType<GameSetup>(await Read(s, ct));
        await Write(s, new GetGameState());
        bool moved = true, rope = !waitForRope;
        AllOptions? held = null;
        long sent = 0;
        while (true)
        {
            IProtoBuf packet = await Read(s, ct);
            if (sent != 0) lag?.Add(System.Diagnostics.Stopwatch.GetElapsedTime(sent).TotalMilliseconds);
            sent = 0;
            if (packet is PowerHistory history)
            {
                moved = true;
                var tags = history.List.Where(d => d.TagChange != null).Select(d => d.TagChange).ToList();
                if (tags.Any(t => t.Tag == (int)GAME_TAG.STATE && t.Value == (int)TAG_STATE.COMPLETE))
                    return tags.Any(t => t.Entity == me + 1 && t.Tag == (int)GAME_TAG.PLAYSTATE && t.Value == (int)TAG_PLAYSTATE.WON);
            }
            else if (packet is EntityChoices choice && choice.PlayerId == me)
            {
                await Write(s, new ChooseEntities { Id = choice.Id, Entities = choice.Entities.Take(Math.Max(choice.CountMin, Math.Min(choice.CountMax, choice.Entities.Count))).ToList() });
            }
            else if (packet is TurnTimer { Show: true })
            {
                rope = true;
                if (held == null) continue;
                await ActAsync(held);
                held = null;
            }
            else if (packet is AllOptions options)
            {
                asked?.Invoke();
                ct.ThrowIfCancellationRequested();
                if (rope) await ActAsync(options); else held = options;
            }
        }

        async Task ActAsync(AllOptions options)
        {
            int index = moved ? Math.Max(0, options.Options.FindLastIndex(o => o.Type_ == Option.Type.POWER && o.MainOption.PlayError == 0)) : 0, target = 0;
            if (index > 0 && options.Options[index].MainOption.Targets is { Count: > 0 } targets) target = (targets.LastOrDefault(t => t.PlayError == 0) ?? targets.Last()).Id;
            moved = false;
            if (think > 0) await Task.Delay(Random.Shared.Next(think / 2, think * 3 / 2), ct);
            sent = System.Diagnostics.Stopwatch.GetTimestamp();
            await Write(s, new ChooseOption { Id = options.Id, Index = index, Target = target, SubOption = -1, Position = 0 });
        }
    }

    /// <summary>The server program with its own state folder and free ports.</summary>
    private sealed class Server
    {
        public const string Password = "test-password-1";
        private static string Installed => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../run/HsServer.exe"));
        public int LobbyPort, GamePort, DraftPort, WebPort, DoorPort, DashboardPort;
        private Process process = null!;
        private readonly StringBuilder log = new();
        private string before = "";
        public string Log { get { lock (log) return log.ToString(); } }
        public string AllLogs => before + Log;

        public static async Task<Server> StartAsync(string state, CancellationToken ct, Server? after = null)
        {
            var s = new Server { LobbyPort = after?.LobbyPort ?? FreePort(), GamePort = after?.GamePort ?? FreePort(), DraftPort = after?.DraftPort ?? FreePort(), WebPort = after?.WebPort ?? FreePort(), DoorPort = after?.DoorPort ?? FreePort(), before = after?.AllLogs ?? "" };
            s.DashboardPort = after?.DashboardPort ?? FreePort();
            if (Network != null) s.DoorPort = 1125;
            var info = new ProcessStartInfo(Network == null ? "dotnet" : Installed) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardInput = true };
            if (Network == null) info.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "HsServer.dll"));
            foreach (string a in new[]
            {
                "serve", "--engine", "--rules", "sabber", "--no-recording", "--verbose",
                "--host", Host, "--door", "--door-port", s.DoorPort.ToString(), "--state", state, "--lobby-port", s.LobbyPort.ToString(), "--game-port", s.GamePort.ToString(),
                "--draft-port", s.DraftPort.ToString(), "--web-port", s.WebPort.ToString(), "--shop-port", FreePort().ToString(), "--admin-port", FreePort().ToString(),
                "--dashboard-port", s.DashboardPort.ToString(),
            }) info.ArgumentList.Add(a);
            s.process = Process.Start(info)!;
            s.process.OutputDataReceived += (_, e) => { lock (s.log) s.log.Append(e.Data).Append('\n'); };
            s.process.BeginOutputReadLine();
            await s.WaitForLogAsync("draft commands on", ct);
            await s.WaitForLogAsync("encrypted port", ct);
            await s.WaitForLogAsync("[game] listening", ct);
            return s;
        }

        public async Task WaitForLogAsync(string text, CancellationToken ct)
        {
            while (!Log.Contains(text))
            {
                if (process.HasExited) throw new InvalidOperationException("the server stopped:\n" + Log);
                await Task.Delay(100, ct);
            }
        }

        public async Task<string> AskAsync(string who, string command, string host = "127.0.0.1")
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(host, DraftPort);
            await tcp.GetStream().WriteAsync(Encoding.UTF8.GetBytes($"{who}\t{command}\n"));
            return await new StreamReader(tcp.GetStream()).ReadToEndAsync();
        }

        public async Task<string> SignUpAsync(string name, string host = "127.0.0.1")
        {
            string answer = await AskAsync(name, "register " + Password, host);
            Assert.StartsWith("ok ", answer);
            return answer[3..];
        }

        public void Kill() { if (!process.HasExited) { process.Kill(); process.WaitForExit(); } }
    }

    /// <summary>The lobby part of a game client.</summary>
    private sealed class LobbyClient : IDisposable
    {
        private readonly ClientWebSocket ws = new();
        private uint token;
        private readonly List<BgsFrame> pushed = new();
        public void Dispose() => ws.Dispose();

        public static async Task<LobbyClient> LogOnAsync(int port, string credential, CancellationToken ct, string host = "127.0.0.1")
        {
            var c = new LobbyClient();
            c.ws.Options.AddSubProtocol(BgsFrame.SubProtocol);
            await c.ws.ConnectAsync(new Uri($"ws://{host}:{port}/"), ct);
            await c.CallAsync(BgsRoutes.Connection, 1, new ConnectRequest { UseBindlessRpc = true }, ct);
            var reply = await c.CallAsync(BgsRoutes.Authentication, 1, new LogonRequest { LogonOptions = new LogonOptions { AuthToken = ByteString.CopyFromUtf8("LOCAL:" + credential) } }, ct);
            return reply.Header.Status == 0 ? c : throw new UnauthorizedAccessException();
        }

        // What the real client sends for Casual in Wild (server log 2026-12-27: "type 30 scenario 2").
        public Task QueueAsync(CancellationToken ct)
        {
            var player = new Blizzard.GameService.Protocol.Matchmaking.V2.Player { GameAccount = new Blizzard.GameService.Protocol.Account.V2.GameAccountHandle { Id = 1, TitleId = BgsRoutes.TitleId, Region = 1 } };
            player.Attributes.Add(new BgsAttribute { Name = "deck", Value = new Variant { IntValue = 1000001 } });
            var request = new QueueMatchmakingRequest { Options = new GameMatchmakingOptions { CreationProperties = new GameCreationProperties() } };
            request.Options.CreationProperties.Attributes.Add(new BgsAttribute { Name = "scenario", Value = new Variant { IntValue = 2 } });
            request.Options.CreationProperties.Attributes.Add(new BgsAttribute { Name = "type", Value = new Variant { IntValue = 30 } });
            request.Options.Players.Add(player);
            return CallAsync(BgsRoutes.Matchmaking, 1, request, ct);
        }

        // The Cancel button: the answer, then the QueueExit for the search that was entered.
        public async Task CancelAsync(CancellationToken ct)
        {
            async Task<ulong> Told(uint method) => (await PushedAsync(f => f.Header.ServiceHash == BgsRoutes.MatchmakingListener && f.Header.MethodId == method, ct))
                is var f && method == 1 ? f.Decode<QueueEntryNotification>().RequestId.Id : f.Decode<QueueExitNotification>().RequestId.Id;
            ulong entered = await Told(1);
            await CallAsync(BgsRoutes.Matchmaking, 3, new CancelMatchmakingRequest { RequestId = new RequestId { Id = entered } }, ct);
            Assert.Equal(entered, await Told(2));
        }

        public async Task<Ticket> MatchedAsync(CancellationToken ct)
        {
            var frame = await PushedAsync(f => f.Header.ServiceHash == BgsRoutes.MatchmakingListener && f.Header.MethodId == 5, ct);
            ConnectInfo info = frame.Decode<MatchmakingResultNotification>().ConnectInfo;
            Variant Of(string name) => info.Attributes.Single(a => a.Name == name).Value;
            return new Ticket(info.Address.Address_, (int)info.Address.Port, (int)Of("game").IntValue, (int)Of("id").IntValue, Of("token").StringValue);
        }

        // The login's account state (712 -> 714): the unfinished game it offers, or null.
        public async Task<PegasusShared.GameConnectionInfo?> UnfinishedAsync(CancellationToken ct)
        {
            byte[] rpc = PegasusPackets.Serialize(new PegasusUtil.RpcMessage { RpcHeader = new PegasusUtil.RpcHeader { Type = 712 }, MessageBody = Array.Empty<byte>() });
            var task = new ProcessTaskRequest();
            task.Attribute.Add(new BgsAttribute { Name = "p", Value = new Variant { BlobValue = ByteString.CopyFrom(rpc, 0, rpc.Length) } });
            task.Attribute.Add(new BgsAttribute { Name = "system", Value = new Variant { StringValue = "c" } });
            await CallAsync(BgsRoutes.GameUtilities, 1, task, ct);
            PegasusUtil.SecondaryClientStateResponse? state = null;
            await PushedAsync(f =>
            {
                if (f.Header.ServiceHash != BgsRoutes.NotificationListener) return false;
                foreach (var n in f.Decode<Blizzard.GameService.Protocol.Notification.V2.Client.NotificationReceivedNotification>().Notifications)
                    if (n.Attribute.Any(x => x.Name == "message_type" && x.Value.IntValue == 714))
                        state = PegasusPackets.Deserialize<PegasusUtil.SecondaryClientStateResponse>(n.Attribute.Single(x => x.Name == "fragment_000").Value.BlobValue.ToByteArray());
                return state != null;
            }, ct);
            return state!.SecondaryState.DisconnectedGame;
        }

        private async Task<BgsFrame> PushedAsync(Func<BgsFrame, bool> which, CancellationToken ct)
        {
            for (int i = 0; ; i++)
            {
                if (i == pushed.Count) pushed.Add(await ReceiveAsync(ct));
                if (!which(pushed[i])) continue;
                BgsFrame found = pushed[i];
                pushed.RemoveAt(i);
                return found;
            }
        }

        private async Task<BgsFrame> CallAsync(uint service, uint method, IMessage body, CancellationToken ct)
        {
            uint t = ++token;
            await ws.SendAsync(BgsFrame.Encode(new Header { ServiceId = 0, ServiceHash = service, MethodId = method, Token = t }, body), WebSocketMessageType.Binary, true, ct);
            while (true)
            {
                BgsFrame frame = await ReceiveAsync(ct);
                if (frame.Header.ServiceId == BgsFrame.ResponseServiceId && frame.Header.Token == t) return frame;
                pushed.Add(frame);
            }
        }

        private async Task<BgsFrame> ReceiveAsync(CancellationToken ct)
        {
            var buffer = new byte[64 * 1024];
            using var ms = new MemoryStream();
            while (true)
            {
                var r = await ws.ReceiveAsync(buffer, ct);
                ms.Write(buffer, 0, r.Count);
                if (r.EndOfMessage) return BgsFrame.Parse(ms.ToArray());
            }
        }
    }
}
