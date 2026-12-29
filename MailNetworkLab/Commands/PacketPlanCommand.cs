using System.CommandLine;
using MailNetworkLab.Scenarios;
using static MailNetworkLab.Commands.CommandOptions;

namespace MailNetworkLab.Commands;

/// <summary>Prints the compiled plan for the Linux packet router.</summary>
internal static class PacketPlanCommand
{
    public static Command Create()
    {
        var port = Port();
        var state = State(required: true);
        var command = new Command("packet-plan", "Compile a validated scenario for the isolated Linux router.") { port, state };
        command.SetAction(parse =>
        {
            var plan = PacketPlan.Compile(new ScenarioSource(parse.GetValue(state)!.FullName).Read(), parse.GetValue(port));
            Console.WriteLine(plan.Down ? "down" : "up");
            foreach (var wire in plan.Directions)
            {
                Console.WriteLine(FormattableString.Invariant(
                    $"{wire.Route} {wire.Delay} {wire.Loss / 100m:0.00} {wire.Rate} {Ports(wire.Drop)} {Ports(wire.Reject)} {wire.Jitter} {wire.NetworkPolicy} {(wire.DropDns ? 1 : 0)} {(wire.Withdraw ? 1 : 0)}"));
            }
        });
        return command;

        static string Ports(int[] ports) => ports.Length == 0 ? "-" : string.Join(',', ports);
    }
}
