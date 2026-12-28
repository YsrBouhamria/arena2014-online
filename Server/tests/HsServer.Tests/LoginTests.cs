using System.Net;
using HsServer.Lobby;

namespace HsServer.Tests;

/// <summary>Accounts with a password (Lobby/Logins.cs): who gets in at the lobby logon, and who doesn't.</summary>
[Collection("bind address")] // changes Program.BindAddress
public class LoginTests
{
    [Fact]
    public void Only_a_signed_in_credential_opens_a_server_that_is_open_to_the_network()
    {
        string dir = Path.Combine(Path.GetTempPath(), "hsserver-logins-" + Guid.NewGuid().ToString("N"));
        IPAddress before = Program.BindAddress;
        try
        {
            var store = new AccountStore(dir, new RecordedAccount(), null, null);
            Logins logins = store.Logins;

            // this PC only: names are enough, as before
            Assert.False(Logins.Required);
            Assert.Equal("Bob", store.NameForLogon("LOCAL:Bob"));
            Assert.Equal("default", store.NameForLogon(LobbySession.LocalAuthToken));

            Program.BindAddress = IPAddress.Any;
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

            Assert.DoesNotContain("ann-password", File.ReadAllText(Path.Combine(dir, "ann", "auth.json")));
        }
        finally
        {
            Program.BindAddress = before;
            Directory.Delete(dir, recursive: true);
        }
    }
}
