using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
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
/// game and started again.</summary>
public class ServerProcessTests(ITestOutputHelper output)
{
    [Fact]
    public async Task Two_players_queue_play_and_are_rated_across_a_server_restart()
    {
        string state = Path.Combine(Path.GetTempPath(), "hs-server-" + Guid.NewGuid().ToString("N"));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(80));
        CancellationToken ct = cts.Token;
        var server = await Server.StartAsync(state, ct);
        try
        {
            // accounts and decks, over the launcher's port
            Assert.Equal("error: sign in first", await server.AskAsync("Ann", "status"));
            string ann = await server.SignUpAsync("Ann"), bob = await server.SignUpAsync("Bob");
            // Bob changes the password in the launcher, then on the web page: only the newest credential works
            string bob1 = bob, bob2 = await server.AskAsync("Bob", $"password {Server.Password}\ttest-password-2");
            Assert.StartsWith("ok ", bob2);
            using (var http = new HttpClient())
            {
                var form = new FormUrlEncodedContent(new Dictionary<string, string> { ["name"] = "Bob", ["password"] = "test-password-2", ["change"] = "test-password-3" });
                bob = await (await http.PostAsync($"http://127.0.0.1:{server.WebPort}/login", form, ct)).Content.ReadAsStringAsync(ct);
            }
            Assert.StartsWith("ok ", bob);
            bob = bob[3..].Trim();
            foreach (string dead in new[] { "Bob", bob1, bob2[3..].Trim() }) Assert.Equal("error: sign in first", await server.AskAsync(dead, "status"));
            foreach (string who in new[] { ann, bob }) Assert.Contains("deck ready", await server.AskAsync(who, "auto"));

            // the lobby: a bare name is refused, a credential gets in
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => LobbyClient.LogOnAsync(server.LobbyPort, "Ann", ct));
            using LobbyClient annLobby = await LobbyClient.LogOnAsync(server.LobbyPort, ann, ct), bobLobby = await LobbyClient.LogOnAsync(server.LobbyPort, bob, ct);
            Assert.Null(await annLobby.UnfinishedAsync(ct));

            await annLobby.QueueAsync(ct);
            await bobLobby.QueueAsync(ct);
            Ticket a = await annLobby.MatchedAsync(ct), b = await bobLobby.MatchedAsync(ct);
            Assert.Contains(" (rated)", server.Log);
            Assert.Equal(server.GamePort, a.Port);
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
            Assert.Equal((a.Handle, a.Password, server.GamePort), (offered.GameHandle, offered.AuroraPassword, offered.Port));
            Assert.Equal(PegasusShared.GameType.GT_RANKED, offered.GameType); // the queue's 30, in the client's own numbering

            bool[] won = await Task.WhenAll(PlayAsync(a, seatA, ct), PlayAsync(b, 3 - seatA, ct));
            Assert.NotEqual(won[0], won[1]);
            (string winner, string loser) = won[0] ? (ann, bob) : (bob, ann);
            await server.WaitForLogAsync("two-player game over", ct);
            foreach (var (who, record) in new[] { (loser, "record 0-1"), (winner, "record 1-0") }) // (written one after the other)
                while (!(await server.AskAsync(who, "status")).Contains(record)) await Task.Delay(100, ct);
            Assert.Empty(Directory.GetFiles(Path.Combine(state, "games")));
            Assert.StartsWith("rating 1016: 1 won of 1", await server.AskAsync(winner, "rating"));
            Assert.StartsWith("rating 984: 0 won of 1", await server.AskAsync(loser, "rating"));
            Assert.Null(await again.UnfinishedAsync(ct));
            foreach (string secret in new[] { ann, bob, bob1, Server.Password, "test-password-2", "test-password-3" }) Assert.DoesNotContain(secret, server.AllLogs);
        }
        catch (Exception) { output.WriteLine(server.Log); throw; }
        finally
        {
            server.Kill();
            Directory.Delete(state, recursive: true);
        }
    }

    /// <summary>What the matchmaker tells a client about its game.</summary>
    private sealed record Ticket(string Host, int Port, int Handle, int ClientHandle, string Password);

    // A game client that plays the last thing it can each time it is asked. True = won.
    private static async Task<bool> PlayAsync(Ticket game, int me, CancellationToken ct, bool waitForRope = false, Action? asked = null)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(game.Host, game.Port, ct);
        NetworkStream s = tcp.GetStream();
        await Write(s, new Handshake { GameHandle = game.Handle, Password = game.Password, ClientHandle = game.ClientHandle, Version = "test", Platform = new PegasusShared.Platform { Name = "test", UniqueDeviceIdentifier = "test" } });
        Assert.IsType<GameSetup>(await Read(s, ct));
        await Write(s, new GetGameState());
        bool moved = true, rope = !waitForRope;
        AllOptions? held = null;
        while (true)
        {
            IProtoBuf packet = await Read(s, ct);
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
            await Write(s, new ChooseOption { Id = options.Id, Index = index, Target = target, SubOption = -1, Position = 0 });
        }
    }

    /// <summary>The server program with its own state folder and free ports.</summary>
    private sealed class Server
    {
        public const string Password = "test-password-1";
        public int LobbyPort, GamePort, DraftPort, WebPort;
        private Process process = null!;
        private readonly StringBuilder log = new();
        private string before = "";
        public string Log { get { lock (log) return log.ToString(); } }
        public string AllLogs => before + Log;

        public static async Task<Server> StartAsync(string state, CancellationToken ct, Server? after = null)
        {
            var s = new Server { LobbyPort = after?.LobbyPort ?? FreePort(), GamePort = after?.GamePort ?? FreePort(), DraftPort = after?.DraftPort ?? FreePort(), WebPort = after?.WebPort ?? FreePort(), before = after?.AllLogs ?? "" };
            var info = new ProcessStartInfo("dotnet") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardInput = true };
            foreach (string a in new[]
            {
                Path.Combine(AppContext.BaseDirectory, "HsServer.dll"), "serve", "--engine", "--rules", "sabber", "--no-recording", "--verbose",
                "--host", "127.0.0.1", "--login", "--state", state, "--lobby-port", s.LobbyPort.ToString(), "--game-port", s.GamePort.ToString(),
                "--draft-port", s.DraftPort.ToString(), "--web-port", s.WebPort.ToString(), "--shop-port", FreePort().ToString(), "--admin-port", FreePort().ToString(),
            }) info.ArgumentList.Add(a);
            s.process = Process.Start(info)!;
            s.process.OutputDataReceived += (_, e) => { lock (s.log) s.log.Append(e.Data).Append('\n'); };
            s.process.BeginOutputReadLine();
            await s.WaitForLogAsync("draft commands on", ct);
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

        public async Task<string> AskAsync(string who, string command)
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, DraftPort);
            await tcp.GetStream().WriteAsync(Encoding.UTF8.GetBytes($"{who}\t{command}\n"));
            return await new StreamReader(tcp.GetStream()).ReadToEndAsync();
        }

        public async Task<string> SignUpAsync(string name)
        {
            string answer = await AskAsync(name, "register " + Password);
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

        public static async Task<LobbyClient> LogOnAsync(int port, string credential, CancellationToken ct)
        {
            var c = new LobbyClient();
            c.ws.Options.AddSubProtocol(BgsFrame.SubProtocol);
            await c.ws.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/"), ct);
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
