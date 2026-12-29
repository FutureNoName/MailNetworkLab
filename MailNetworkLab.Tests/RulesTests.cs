using System.Net;
using MailNetworkLab.Network;
using MailNetworkLab.Scenarios;

namespace MailNetworkLab.Tests;

public sealed class RulesTests
{
    [Fact]
    public void StackCombinesDelayAndChoosesTightestBudgetsWithoutAffectingControls()
    {
        var route = new Route(Direction.Ab, false, IPAddress.Loopback, 25000);
        var scenario = new Scenario(1, [
            new("base", Fault.Delay, Direction.Ab, Value: 30),
            new("extra", Fault.Delay, Direction.Ab, Service.Http, Flow.Download, 20),
            new("a", Fault.Throttle, Direction.Ab, Service.Http, Flow.Download, 2048),
            new("b", Fault.Throttle, Direction.Ab, Service.Http, Flow.Download, 1024),
            new("stall", Fault.Stall, Direction.Ab, Service.Http, Flow.Download, 120),
            new("other", Fault.Delay, Direction.Ba, Value: 800),
        ]);
        var faults = new EffectiveFaults(scenario, route, Service.Http);
        Assert.Equal(new Shape(50, 1024, 120), faults.For(Flow.Download));
        Assert.Equal(new Shape(30, 0, null), faults.For(Flow.Upload));
        Assert.Equal(Shape.Clean, new EffectiveFaults(scenario, route with { Control = true }, Service.Http).For(Flow.Download));
        Assert.Equal(Shape.Clean, new EffectiveFaults(scenario with { Paused = true }, route, Service.Http).For(Flow.Download));
    }

    [Fact]
    public void PacketStackGivesDropPriorityAndCombinesIndependentLoss()
    {
        var scenario = new Scenario(1, [
            new("drop", Fault.SynDrop, Direction.Ab, Service.Smtp),
            new("reject", Fault.SynReject, Direction.Ab),
            new("loss1", Fault.PacketLoss, Direction.Ab, Value: 10),
            new("loss2", Fault.PacketLoss, Direction.Ab, Value: 20),
            new("link", Fault.LinkDown, Direction.Ab, Enabled: false),
        ]);
        var plan = PacketPlan.Compile(scenario, 25250);
        Assert.False(plan.Down);
        Assert.Equal(2800, plan.Directions[0].Loss);
        Assert.Equal([25250], plan.Directions[0].Drop);
        Assert.Equal([25251, 25252, 25253, 25255], plan.Directions[0].Reject);
        Assert.Empty(plan.Directions[1].Drop);
        Assert.True(PacketPlan.Compile(scenario.Set("link", true), 25250).Down);
    }

    [Fact]
    public void CompilesStackedIpDnsJitterAndRouteEffectsIndependently()
    {
        var scenario = new Scenario(1, [
            new("drop", Fault.IpDrop, Direction.Ab),
            new("reject", Fault.IcmpReject, Direction.Ab),
            new("jitter", Fault.PacketJitter, Direction.Ab, Value: 15),
            new("other-jitter", Fault.PacketJitter, Direction.Ab, Value: 8),
            new("udp", Fault.UdpDrop, Direction.Ba, Service.Dns),
            new("withdraw", Fault.RouteWithdraw, Direction.Ba),
        ]);
        var plan = PacketPlan.Compile(scenario, 25250);
        Assert.Equal("drop", plan.Directions[0].NetworkPolicy);
        Assert.Equal(23, plan.Directions[0].Jitter);
        Assert.False(plan.Directions[0].DropDns);
        Assert.Equal("none", plan.Directions[1].NetworkPolicy);
        Assert.True(plan.Directions[1].DropDns);
        Assert.True(plan.Directions[1].Withdraw);
        Assert.Equal("reject", PacketPlan.Compile(scenario.Set("drop", false), 25250).Directions[0].NetworkPolicy);
    }

    [Theory]
    [InlineData("""{"version":2,"rules":[]}""")]
    [InlineData("""{"version":1,"rules":[{"id":"abc","kind":"packetLoss","route":"ab","value":101}]}""")]
    [InlineData("""{"version":1,"rules":[{"id":"abc","kind":"reset","route":"ab","flow":"download"}]}""")]
    [InlineData("""{"version":1,"rules":[{"id":"abc","kind":"dnsNxdomain","route":"ab","service":"smtp"}]}""")]
    [InlineData("""{"version":1,"rules":[],"timeline":[{"atMs":10,"id":"missing"}]}""")]
    public void RejectsInvalidScenario(string json) => Assert.Throws<ArgumentException>(() => ScenarioFile.Parse(json));

    [Fact]
    public void PreservesRuleStateWhenPausedAndRoundTripped()
    {
        var initial = new Scenario(1, [new("r", Fault.Reset, Direction.Ab)]);
        var read = ScenarioFile.Parse(ScenarioFile.Serialize(initial with { Paused = true }));
        Assert.True(read.Paused);
        Assert.True(Assert.Single(read.Rules).Enabled);
        Assert.Empty(read.Active);
        Assert.False(Assert.Single(read.Set("r", false).Rules).Enabled);
    }

    [Fact]
    public void InvalidLiveValueDoesNotReplaceCurrentState()
    {
        var file = Path.GetTempFileName();
        try
        {
            var scenario = new Scenario(1, [new("delay", Fault.Delay, Direction.Ab, Value: 100, Enabled: false)]);
            ScenarioFile.Save(file, scenario);
            ScenarioFile.Save(file, scenario.SetValue("delay", 200));
            Assert.Throws<ArgumentException>(() => ScenarioFile.Save(file, scenario.SetValue("delay", -1)));
            var saved = Assert.Single(new ScenarioSource(file).Read().Rules);
            Assert.Equal(200, saved.Value);
            Assert.False(saved.Enabled);
        }
        finally
        {
            File.Delete(file);
        }
    }
}
