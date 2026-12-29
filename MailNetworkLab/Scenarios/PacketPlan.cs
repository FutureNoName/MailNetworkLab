using MailNetworkLab.Network;

namespace MailNetworkLab.Scenarios;

internal static class PacketPlan
{
    public static (bool Down, WirePlan[] Directions) Compile(Scenario scenario, int port)
    {
        _ = Topology.Get(Mode.Packet, Direction.Ab, false, port);
        var rules = scenario.Active.Where(rule => ScenarioFile.IsPacket(rule.Kind)).ToArray();
        return (rules.Any(rule => rule.Kind == Fault.LinkDown), Enum.GetValues<Direction>().Select(DirectionPlan).ToArray());

        WirePlan DirectionPlan(Direction route)
        {
            var onPath = rules.Where(rule => rule.Route == route).ToArray();
            var drop = SelectPorts(Fault.SynDrop);
            var reject = SelectPorts(Fault.SynReject).Except(drop).ToArray();
            var delay = Math.Min(30000, onPath.Where(rule => rule.Kind == Fault.PacketDelay).Sum(rule => rule.Value));
            var survive = onPath.Where(rule => rule.Kind == Fault.PacketLoss).Aggregate(1.0, (factor, rule) => factor * (1 - rule.Value / 100.0));
            var loss = (int)Math.Round((1.0 - survive) * 10000.0);
            var rate = onPath.Where(rule => rule.Kind == Fault.PacketRate).Select(rule => rule.Value).DefaultIfEmpty(0).Min();
            var jitter = Math.Min(10000, onPath.Where(rule => rule.Kind == Fault.PacketJitter).Sum(rule => rule.Value));
            var networkPolicy = onPath.Any(rule => rule.Kind == Fault.IpDrop) ? "drop"
                : onPath.Any(rule => rule.Kind == Fault.IcmpReject) ? "reject" : "none";
            return new(route, delay, loss, rate, jitter, networkPolicy, onPath.Any(rule => rule.Kind == Fault.UdpDrop),
                onPath.Any(rule => rule.Kind == Fault.RouteWithdraw), drop, reject);

            int[] SelectPorts(Fault fault) => onPath.Where(rule => rule.Kind == fault)
                .SelectMany(rule => rule.Service == Service.All
                    ? Enum.GetValues<Service>().Where(service => service is not (Service.All or Service.Dns))
                    : [rule.Service])
                .Select(service => port + (int)service).Distinct().Order().ToArray();
        }
    }
}
