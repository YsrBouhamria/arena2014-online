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

    [Fact]
    public void The_change_quotes_the_path()
    {
        string script = Script(@"C:\Users\O'Neil; calc\HsServer.exe", 1125, Private);
        Assert.Equal(2, script.Split(@"'C:\Users\O''Neil; calc\HsServer.exe'").Length - 1);
        Assert.Contains("-LocalPort 1125 -Profile Private", script);
    }
}
