using Arena2014;
using static Arena2014.Firewall;

namespace HsServer.Tests;

/// <summary>Local addition: the launcher's reading of Windows Firewall's rules. Nothing here changes a rule.</summary>
public class FirewallTests
{
    private const string Exe = @"C:\Games\Arena\Server\run\HsServer.exe";

    [Fact]
    public void A_block_wins_and_without_an_allow_nobody_gets_in()
    {
        bool In(params Rule[] rules) => LetsIn(rules, Exe, Private, 1125);
        var allow = new Rule(Exe.ToLower(), true, Private, 6, "*");
        var block = allow with { Allow = false };
        Assert.False(In());
        Assert.True(In(allow));
        Assert.False(In(allow, block)); // in any order
        Assert.False(In(block, allow));
        Assert.True(In(allow, block with { Networks = Public }, block with { Protocol = 17 }, block with { Program = @"C:\other.exe" }));
        Assert.False(In(allow with { Networks = Public })); // allowed, but not on this kind of network
        Assert.False(In(allow with { Protocol = 17 }));
        Assert.True(In(allow with { Ports = "1125" }));
        Assert.True(In(allow with { Ports = "80,1000-2000" }));
        Assert.False(In(allow with { Ports = "80,2000-3000,RPC" }));
        Assert.True(In(new Rule(null!, true, Private | Public, 6, "1125"))); // someone opened the port by hand
        Assert.False(In(new Rule(null!, true, Private, 256, null!)));        // a store app's rule says nothing about us
    }

    // Asked of PowerShell itself: the script has no syntax error, and the path arrives whole whatever quotes are in it.
    [Fact]
    public void The_change_cannot_be_broken_by_the_path()
    {
        string path = "C:\\Users\\O\u2019Brien 'x'; calc \u201Cy\u201D $(calc)\\HsServer.exe", script = Script(path, 1125, Private);
        Assert.Contains("-Program $exe -Protocol TCP -LocalPort 1125 -Profile Private", script);
        Assert.DoesNotContain("Brien", script);
        string check = "$s = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('" + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(script)) + "')); $e = $null; "
            + "[void][System.Management.Automation.Language.Parser]::ParseInput($s, [ref]$null, [ref]$e); "
            + "Invoke-Expression $s.Substring($s.IndexOf('$exe ='), $s.IndexOf('; Get-Net') - $s.IndexOf('$exe =')); " // (only the line that sets the path)
            + "[Console]::Out.Write(\"$($e.Count) \" + [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($exe)))";
        var info = new System.Diagnostics.ProcessStartInfo("powershell.exe", "-NoProfile -NonInteractive -EncodedCommand " + Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(check)))
            { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
        using var p = System.Diagnostics.Process.Start(info)!;
        string[] said = p.StandardOutput.ReadToEnd().Trim().Split(' ');
        Assert.Equal("0", said[0]);
        Assert.Equal(path, System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(said[1])));
    }

    // The server is put in a job by the launcher: when the launcher's handle goes (it ended, however), so does the server.
    [Fact]
    public void What_is_in_the_job_ends_with_it()
    {
        var info = new System.Diagnostics.ProcessStartInfo("ping.exe", "-n 60 127.0.0.1") { UseShellExecute = false, CreateNoWindow = true };
        using var p = System.Diagnostics.Process.Start(info)!;
        try
        {
            IntPtr job = Job.Create();
            Assert.True(Job.Add(job, p));
            Assert.False(p.WaitForExit(300));
            Job.Close(job);
            Assert.True(p.WaitForExit(5000));
        }
        finally { if (!p.HasExited) p.Kill(); }
    }

    // The launcher's "Over the internet": one address service being down, slow or answering something else is not the end.
    [Fact]
    public async Task The_public_address_comes_from_the_first_service_that_gives_one()
    {
        static string Serve(string body) // answers one request with this (null: with nothing, ever)
        {
            var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            listener.Start();
            _ = Task.Run(async () =>
            {
                using var client = await listener.AcceptTcpClientAsync();
                await client.GetStream().ReadAsync(new byte[2048]);
                if (body == null) await Task.Delay(8000);
                else await client.GetStream().WriteAsync(System.Text.Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}"));
                listener.Stop();
            });
            return $"http://127.0.0.1:{((System.Net.IPEndPoint)listener.LocalEndpoint).Port}/";
        }
        var closed = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        closed.Start();
        string gone = $"http://127.0.0.1:{((System.Net.IPEndPoint)closed.LocalEndpoint).Port}/";
        closed.Stop();

        using var web = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        Assert.Equal("203.0.113.7", await Invite.PublicAddressAsync(web, gone, Serve(null), Serve("<html>Sign in to this Wi-Fi</html>"), Serve("2001:db8::1\n"), Serve("203.0.113.7\n")));
        Assert.Null(await Invite.PublicAddressAsync(web, gone, Serve("not an address")));
        Assert.Null(await Invite.PublicAddressAsync(web));
    }
}
