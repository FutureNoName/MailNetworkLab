using System.Net.NetworkInformation;
using MailNetworkLab.Network;

namespace MailNetworkLab.Commands;

/// <summary>Maps the sides of the lab to routes and checks that packet mode runs in the right namespace.</summary>
internal static class LabEndpoints
{
    public static Direction From(Side side) => side == Side.A ? Direction.Ab : Direction.Ba;
    public static Side Destination(Direction direction) => direction == Direction.Ab ? Side.B : Side.A;

    public static void EnsureNamespace(Mode mode, Side side, int port)
    {
        _ = Topology.Get(mode, From(side), false, port);
        if (mode != Mode.Packet)
        {
            return;
        }

        var ownAddress = Topology.Get(mode, From(side == Side.A ? Side.B : Side.A), false, port).Address;
        if (!OperatingSystem.IsLinux() || !NetworkInterface.GetAllNetworkInterfaces().Any(nic => nic.Name == "mltest" &&
                nic.GetIPProperties().UnicastAddresses.Any(addr => addr.Address.Equals(ownAddress))) ||
            NetworkInterface.GetAllNetworkInterfaces().Any(nic => nic.Name is not ("lo" or "mltest" or "mlcontrol")))
        {
            throw new ArgumentException("Packet mode must run inside the selected endpoint namespace created by scripts/packet-lab.sh.");
        }
    }
}
