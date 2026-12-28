using System.Net;
using HsServer.Lobby;

namespace HsServer.Tests;

/// <summary>Accounts with a password (Lobby/Logins.cs): who gets in at the lobby logon, and who doesn't.</summary>
[Collection("bind address")] // changes Program.DoorAddress
public class LoginTests
{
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
            string Knock(string line, string from)
            {
                using var wire = new MemoryStream();
                wire.Write(System.Text.Encoding.UTF8.GetBytes(line + "\n"));
                long sent = wire.Position;
                wire.Position = 0;
                draft.ServeAsync(wire, IPAddress.Parse(from), CancellationToken.None).Wait();
                return System.Text.Encoding.UTF8.GetString(wire.ToArray()[(int)sent..]);
            }
            for (int i = 0; i < 42; i++)
            {
                if (i % 7 == 0) now += TimeSpan.FromSeconds(61); // (no name stays locked by itself)
                Knock($"far{i % 7}\tlogin wrong-guess", "203.0.113.99");
            }
            Assert.Contains("your address", Knock("Ann\tlogin ann-password-2", "203.0.113.99"));
            Assert.StartsWith("ok ", Knock("Ann\tlogin ann-password-2", "203.0.113.98"));

            Assert.DoesNotContain("ann-password", File.ReadAllText(Path.Combine(dir, "ann", "auth.json")));
        }
        finally
        {
            Program.DoorAddress = before!;
            Directory.Delete(dir, recursive: true);
        }
    }
}
