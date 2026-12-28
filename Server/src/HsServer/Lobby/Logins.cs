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
/// ponytail: nothing here is encrypted on the wire (plain TCP / HTTP / ws): TLS comes with hosting (a reverse proxy).
/// </summary>
internal sealed class Logins(AccountStore accounts)
{
    /// <summary>Open to the network = every door needs a credential. Loopback (this PC only, tests) = a bare name is enough.</summary>
    public static bool Required => Program.RequireLogin || !System.Net.IPAddress.IsLoopback(Program.BindAddress);

    public const int MinPassword = 8, MaxPassword = 100;
    private const int Iterations = 100_000;
    private static readonly TimeSpan Lifetime = TimeSpan.FromDays(30);
    public const string Refused = "error: sign in first";

    // ponytail: failed logins are counted per name, in memory (5 wrong = 1 minute locked). Per-address limits and a limit
    // on new registrations belong to the hosting phase.
    private readonly Dictionary<string, (int Fails, DateTime LockedUntil)> failures = new(StringComparer.OrdinalIgnoreCase);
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

    /// <summary>Set the password of a name that has none yet (a new account, or one made before passwords existed).
    /// Returns what is wrong, or null.</summary>
    public string Register(string name, string password)
    {
        name = (name ?? "").Trim();
        if (!NameAllowed(name)) return "that name can't be used (letters, digits, - and _, up to 24)";
        if (password == null || password.Length < MinPassword || password.Length > MaxPassword) return $"the password needs {MinPassword} to {MaxPassword} characters";
        lock (failures)
        {
            if (Load(name) != null) return "that name is taken";
            accounts.Get(name);
            byte[] salt = RandomNumberGenerator.GetBytes(16);
            StateFiles.WriteAtomic(AuthFile(name), JsonSerializer.SerializeToUtf8Bytes(new Auth(Convert.ToBase64String(salt), Convert.ToBase64String(HashOf(password, salt)))));
        }
        Log.Info("accounts", $"{name} registered");
        return null;
    }

    /// <summary>Name and password → a credential, or null with what is wrong.</summary>
    public string Login(string name, string password, out string problem)
    {
        name = (name ?? "").Trim();
        problem = "wrong name or password";
        if (!NameAllowed(name) || password == null || password.Length > MaxPassword) return null;
        lock (failures)
        {
            if (failures.TryGetValue(name, out var f) && f.LockedUntil > DateTime.UtcNow) { problem = "too many wrong passwords: wait a minute"; return null; }
            Auth auth = Load(name);
            if (auth == null) { problem = "no account has that name"; return null; }
            if (!CryptographicOperations.FixedTimeEquals(HashOf(password, Convert.FromBase64String(auth.Salt)), Convert.FromBase64String(auth.Hash)))
            {
                int fails = f.Fails + 1;
                failures[name] = fails >= 5 ? (0, DateTime.UtcNow.AddMinutes(1)) : (fails, default);
                Log.Warn("accounts", $"wrong password for {name}");
                return null;
            }
            failures.Remove(name);
            problem = null;
            string canonical = accounts.Get(name).Name;
            long expiry = DateTimeOffset.UtcNow.Add(Lifetime).ToUnixTimeSeconds();
            Log.Info("accounts", $"{canonical} signed in");
            return $"{canonical}.{expiry}.{Sign(canonical, expiry, auth)}";
        }
    }

    /// <summary>The account a credential stands for (in the account's own spelling), or null. While no login is required,
    /// a bare valid name is accepted as before.</summary>
    public string Resolve(string credential)
    {
        credential = (credential ?? "").Trim();
        string[] parts = credential.Split('.');
        if (parts.Length == 3 && NameAllowed(parts[0]) && long.TryParse(parts[1], out long expiry) && Load(parts[0]) is Auth auth &&
            expiry > DateTimeOffset.UtcNow.ToUnixTimeSeconds() &&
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
