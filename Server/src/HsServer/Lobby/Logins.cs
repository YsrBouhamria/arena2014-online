using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace HsServer.Lobby;

/// <summary>
/// Local addition (online version): accounts with a password. A player registers a name with a password, logs in, and gets
/// a credential "Name.expiry.signature" that every door of the server asks for (lobby logon, draft port, web page, shop).
/// Only a salted PBKDF2 hash is stored (auth.json in the account's folder: rename / delete / restore carry it along).
/// The credential is signed with a key kept in the accounts folder, so it survives a server restart and works on several
/// devices; changing the password makes the old ones invalid (the hash is part of what is signed).
/// A server that only listens on this PC asks for no login (<see cref="Required"/>).
/// Other PCs only get here through the encrypted port (Net/SecureDoor.cs).
/// </summary>
internal sealed class Logins(AccountStore accounts)
{
    /// <summary>Open to the network = every door needs a credential. Loopback (this PC only, tests) = a bare name is enough.</summary>
    public static bool Required => Program.DoorAddress != null;

    public const int MinPassword = 8, MaxPassword = 100;
    private const int Iterations = 100_000;
    private static readonly TimeSpan Lifetime = TimeSpan.FromDays(30);
    public const string Refused = "error: sign in first";

    // Failed logins are counted per name (5 wrong = 1 minute locked) and per address, new accounts per address. In memory: a
    // restart forgets them. This PC (loopback) has no address limit.
    // ponytail: an IPv4 address is one player; a household or a provider's shared address shares its limit
    public const int AccountsPerHour = 5, WrongPerTenMinutes = 30;
    private readonly Dictionary<string, (int Fails, DateTime LockedUntil)> failures = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<DateTime>> registered = new(), wrong = new();
    internal Func<DateTime> Now = () => DateTime.UtcNow; // (tests)

    // Too many entries for this address in the window? Old ones are dropped, for every address.
    private bool TooMany(Dictionary<string, List<DateTime>> seen, System.Net.IPAddress from, int most, TimeSpan window)
    {
        foreach (string key in seen.Keys.ToList())
        {
            seen[key].RemoveAll(t => Now() - t > window);
            if (seen[key].Count == 0) seen.Remove(key);
        }
        return KeyOf(from) is string me && seen.TryGetValue(me, out var mine) && mine.Count >= most;
    }

    private void Count(Dictionary<string, List<DateTime>> seen, System.Net.IPAddress from)
    {
        if (KeyOf(from) is not string me) return;
        if (!seen.TryGetValue(me, out var mine)) seen[me] = mine = new();
        mine.Add(Now());
    }

    private static string KeyOf(System.Net.IPAddress from) =>
        from == null || System.Net.IPAddress.IsLoopback(from) ? null : (from.IsIPv4MappedToIPv6 ? from.MapToIPv4() : from).ToString();
    private byte[] key;

    private sealed record Auth(string Salt, string Hash);

    public AccountStore Accounts => accounts;
    private string AuthFile(string name) => Path.Combine(accounts.Root, name.ToLowerInvariant(), "auth.json");

    private Auth Load(string name)
    {
        try { return File.Exists(AuthFile(name)) ? JsonSerializer.Deserialize<Auth>(File.ReadAllText(AuthFile(name))) : null; }
        catch (Exception e) when (e is IOException or JsonException) { return null; }
    }

    /// <summary>Names a player may register: ASCII letters, digits, '-' and '_', up to 24 (they become folder names); not "default".</summary>
    public static bool NameAllowed(string name) =>
        !string.IsNullOrEmpty(name) && name.Length <= 24 && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') &&
        !name.Equals(AccountStore.DefaultName, StringComparison.OrdinalIgnoreCase);

    private static byte[] HashOf(string password, byte[] salt) =>
        Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, 32);

    /// <summary>Set the password of a name that has none yet: a new account, or (<paramref name="here"/>: asked on this PC's
    /// own draft port, so by whoever runs the server) one made before passwords existed. From anywhere else (the encrypted
    /// port, the web page) such an old account would go to whoever asks first. Returns what is wrong, or null.</summary>
    public string Register(string name, string password, System.Net.IPAddress from = null, bool here = false)
    {
        name = (name ?? "").Trim();
        if (!NameAllowed(name)) return "that name can't be used (letters, digits, - and _, up to 24)";
        if (Unfit(password) is string unfit) return unfit;
        lock (failures)
        {
            if (Load(name) != null || !here && accounts.Exists(name)) return "that name is taken"; // (Exists first: Get makes the folder)
            if (TooMany(registered, from, AccountsPerHour, TimeSpan.FromHours(1))) return "too many new accounts from your address: try again in an hour";
            if (!accounts.Exists(name)) ArenaDrafts.Shared?.Forget(name);
            accounts.Get(name);
            Store(name, password);
            Count(registered, from);
        }
        Log.Info("accounts", $"{name} registered");
        return null;
    }

    /// <summary>`account ban NAME`: out of every door until `account unban` (the mark is a file in the account's folder, so it
    /// goes along with rename, delete and restore). False: no such account.</summary>
    // ponytail: by name only. Someone banned can register another name; block their address in the machine's firewall
    public bool Ban(string name, bool banned)
    {
        if (!NameAllowed(name) || !accounts.Exists(name)) return false;
        if (banned) File.WriteAllText(BanFile(name), DateTime.UtcNow.ToString("u")); else File.Delete(BanFile(name));
        Log.Info("accounts", $"{name} {(banned ? "banned" : "no longer banned")}");
        return true;
    }

    public bool Banned(string name) => File.Exists(BanFile(name));
    private string BanFile(string name) => Path.Combine(accounts.Root, name.ToLowerInvariant(), "banned");

    private static string Unfit(string password) =>
        password == null || password.Length < MinPassword || password.Length > MaxPassword ? $"the password needs {MinPassword} to {MaxPassword} characters"
        : password.Any(char.IsControl) ? "the password can't have tabs or line breaks" : null;

    private void Store(string name, string password)
    {
        byte[] salt = RandomNumberGenerator.GetBytes(16);
        StateFiles.WriteAtomic(AuthFile(name), JsonSerializer.SerializeToUtf8Bytes(new Auth(Convert.ToBase64String(salt), Convert.ToBase64String(HashOf(password, salt)))));
    }

    /// <summary>A new password for someone who knows the old one: a new credential (every older one stops working), or null
    /// with what is wrong.</summary>
    public string Change(string name, string old, string password, out string problem, System.Net.IPAddress from = null)
    {
        lock (failures)
        {
            if (Login(name, old, out problem, from) == null) return null;
            if ((problem = Unfit(password)) != null) return null;
            Store(name.Trim(), password);
            Log.Info("accounts", $"{name.Trim()} changed the password");
            return Login(name, password, out problem, from);
        }
    }

    /// <summary>For a player who forgot it, by whoever runs the server (`account password NAME`): a new random password to pass
    /// on, or null when no such account signs in with a password.</summary>
    public string Reset(string name)
    {
        lock (failures)
        {
            if (!NameAllowed(name) || !accounts.Exists(name)) return null;
            string password = RandomNumberGenerator.GetString("abcdefghijkmnpqrstuvwxyz23456789", 12);
            Store(name, password);
            failures.Remove(name);
            Log.Info("accounts", $"{name}: password reset by the server's admin");
            return password;
        }
    }

    /// <summary>Name and password → a credential, or null with what is wrong.</summary>
    public string Login(string name, string password, out string problem, System.Net.IPAddress from = null)
    {
        name = (name ?? "").Trim();
        problem = "wrong name or password";
        if (!NameAllowed(name) || password == null || password.Length > MaxPassword) return null;
        lock (failures)
        {
            if (failures.TryGetValue(name, out var f) && f.LockedUntil > Now()) { problem = "too many wrong passwords: wait a minute"; return null; }
            if (TooMany(wrong, from, WrongPerTenMinutes, TimeSpan.FromMinutes(10))) { problem = "too many wrong passwords from your address: wait ten minutes"; return null; }
            Auth auth = Load(name);
            if (auth == null) { problem = "no account has that name"; return null; }
            if (!CryptographicOperations.FixedTimeEquals(HashOf(password, Convert.FromBase64String(auth.Salt)), Convert.FromBase64String(auth.Hash)))
            {
                int fails = f.Fails + 1;
                failures[name] = fails >= 5 ? (0, Now().AddMinutes(1)) : (fails, default);
                Count(wrong, from);
                Log.Warn("accounts", $"wrong password for {name}");
                return null;
            }
            failures.Remove(name);
            if (Banned(name)) { problem = "this account is banned"; return null; }
            problem = null;
            Log.Info("accounts", $"{accounts.Get(name).Name} signed in");
            return Issue(name, auth);
        }
    }

    private string Issue(string name, Auth auth)
    {
        string canonical = accounts.Get(name).Name;
        long expiry = DateTimeOffset.UtcNow.Add(Lifetime).ToUnixTimeSeconds();
        return $"{canonical}.{expiry}.{Sign(canonical, expiry, auth)}";
    }

    /// <summary>A credential for another 30 days, for a player who is signed in (the launcher asks at each connect, so playing
    /// keeps a player signed in). A stolen credential lasts as long too: until the password is changed or reset.</summary>
    public string Renew(string name)
    {
        lock (failures) return NameAllowed(name) && Load(name) is Auth auth ? Issue(name, auth) : null;
    }

    /// <summary>The account a credential stands for (in the account's own spelling), or null. While no login is required,
    /// a bare valid name is accepted as before.</summary>
    public string Resolve(string credential)
    {
        credential = (credential ?? "").Trim();
        string[] parts = credential.Split('.');
        if (parts.Length == 3 && NameAllowed(parts[0]) && long.TryParse(parts[1], out long expiry) && Load(parts[0]) is Auth auth &&
            expiry > DateTimeOffset.UtcNow.ToUnixTimeSeconds() && !Banned(parts[0]) &&
            CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Sign(parts[0], expiry, auth)), Encoding.UTF8.GetBytes(parts[2])))
            return accounts.Get(parts[0]).Name;
        return !Required && AccountStore.ValidName(credential) ? credential : null;
    }

    private string Sign(string name, long expiry, Auth auth)
    {
        lock (failures)
        {
            string file = Path.Combine(accounts.Root, "login.key");
            if (key == null && File.Exists(file)) key = File.ReadAllBytes(file);
            if (key == null || key.Length != 32) StateFiles.WriteAtomic(file, key = RandomNumberGenerator.GetBytes(32));
        }
        return Convert.ToHexString(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes($"{name.ToLowerInvariant()}.{expiry}.{auth.Hash}")));
    }
}
