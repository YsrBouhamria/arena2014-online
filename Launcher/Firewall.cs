#nullable disable
using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text;

namespace Arena2014;

/// <summary>Does Windows Firewall let other PCs reach the server here? Windows asks once when a program first listens; that
/// prompt dismissed is a lasting "block" that nothing tells the host about. Reading the rules needs no administrator.</summary>
internal static class Firewall
{
    public const int Domain = 1, Private = 2, Public = 4; // Windows' own numbers for the kinds of network

    /// <summary>An inbound rule that is switched on. Program null = every program; Ports as Windows writes them ("*", "80,1000-2000").</summary>
    internal sealed record Rule(string Program, bool Allow, int Networks, int Protocol, string Ports);

    /// <summary>What Windows does: a matching block wins, and without a matching allow nobody gets in.</summary>
    internal static bool LetsIn(IEnumerable<Rule> rules, string program, int network, int port)
    {
        bool allowed = false;
        foreach (Rule r in rules)
        {
            if ((r.Networks & network) == 0 || r.Protocol is not (6 or 256)) continue; // TCP, any
            // (a rule without a program counts only if it names the port: Windows has "any port" ones for its store apps)
            bool ours = r.Program == null ? Names(r.Ports, port)
                : Environment.ExpandEnvironmentVariables(r.Program).Equals(program, StringComparison.OrdinalIgnoreCase) && (r.Ports is null or "" or "*" || Names(r.Ports, port));
            if (!ours) continue;
            if (!r.Allow) return false;
            allowed = true;
        }
        return allowed;
    }

    private static bool Names(string ports, int port) => (ports ?? "").Split(',').Any(p =>
        p.Split('-') is var ends && int.TryParse(ends[0], out int from) && int.TryParse(ends[^1], out int to) && from <= port && port <= to);

    // (netlistmgr.h; declared, because its Guid can't be fetched through dynamic)
    [ComImport, Guid("DCB00005-570F-4A9B-8D69-199FDBA5723B"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface INetworkConnection
    {
        [return: MarshalAs(UnmanagedType.IDispatch)] object GetNetwork();
        bool IsConnectedToInternet { get; }
        bool IsConnected { get; }
        int GetConnectivity();
        Guid GetConnectionId();
        Guid GetAdapterId();
    }

    /// <summary>The kind of network this address of the PC is on.</summary>
    public static int NetworkOf(string address)
    {
        string adapter = NetworkInterface.GetAllNetworkInterfaces()
            .FirstOrDefault(n => n.GetIPProperties().UnicastAddresses.Any(a => a.Address.ToString() == address))?.Id;
        if (Guid.TryParse(adapter, out Guid id))
        {
            dynamic networks = Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("DCB00C01-570F-4A9B-8D69-199FDBA5723B")));
            foreach (object found in networks.GetNetworkConnections())
                if (found is INetworkConnection c && c.GetAdapterId() == id) return (int)((dynamic)c.GetNetwork()).GetCategory() switch { 1 => Private, 2 => Domain, _ => Public };
        }
        return Public; // (Windows treats a network it does not know as public)
    }

    /// <summary>True when Windows keeps others from this program's port. False too when it cannot be told: no false alarms.</summary>
    public static bool Blocks(string program, int port, string address)
    {
        try
        {
            int network = NetworkOf(address);
            dynamic policy = Activator.CreateInstance(Type.GetTypeFromProgID("HNetCfg.FwPolicy2"));
            if (!(bool)policy.FirewallEnabled(network)) return false;
            if ((bool)policy.BlockAllInboundTraffic(network)) return true;
            if ((int)policy.DefaultInboundAction(network) == 1) return false; // everything is let in
            var rules = new List<Rule>();
            foreach (dynamic r in policy.Rules)
                if ((bool)r.Enabled && (int)r.Direction == 1)
                {
                    int protocol = (int)r.Protocol;
                    rules.Add(new Rule((string)r.ApplicationName, (int)r.Action == 1, (int)r.Profiles, protocol, protocol == 6 ? (string)r.LocalPorts : null));
                }
            return !LetsIn(rules, program, network, port);
        }
        catch (Exception) { return false; }
    }

    /// <summary>The change: the program's own "block" rules that cover this kind of network go (without an allow it stays closed elsewhere), and its one port is let in there.</summary>
    internal static string Script(string program, int port, int network)
    {
        // the path travels as base64: no quote in it (PowerShell also ends a string at the curly ones, as in O’Brien) can end up as code
        string exe = "$exe", on = network switch { Domain => "Domain", Private => "Private", _ => "Public" };
        return $"$ErrorActionPreference = 'Stop'; $exe = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('{Convert.ToBase64String(Encoding.UTF8.GetBytes(program))}')); Get-NetFirewallApplicationFilter -Program {exe} -ErrorAction SilentlyContinue | Get-NetFirewallRule | "
            + $"Where-Object {{ $_.Direction -eq 'Inbound' -and $_.Action -eq 'Block' -and $_.Profile -match 'Any|{on}' }} | Remove-NetFirewallRule; "
            + $"New-NetFirewallRule -DisplayName 'Arena 2014' -Direction Inbound -Action Allow -Program {exe} -Protocol TCP -LocalPort {port} -Profile {on} | Out-Null";
    }

    /// <summary>Makes the change; Windows asks for an administrator first (declined: a Win32Exception).</summary>
    public static async Task LetInAsync(string program, int port, int network)
    {
        string code = Convert.ToBase64String(Encoding.Unicode.GetBytes(Script(program, port, network)));
        using Process p = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"), "-NoProfile -NonInteractive -EncodedCommand " + code)
            { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden });
        await p.WaitForExitAsync();
    }
}
