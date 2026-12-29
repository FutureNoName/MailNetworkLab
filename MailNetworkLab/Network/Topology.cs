using System.Net;

namespace MailNetworkLab.Network;

internal static class Topology
{
    public static Route Get(Mode mode, Direction direction, bool control, int basePort)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(basePort, 1024);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(basePort, 65490);
        if (mode == Mode.Portable)
        {
            var offset = (direction == Direction.Ab ? 0 : 10) + (control ? 20 : 0);
            return new(direction, control, IPAddress.Loopback, basePort + offset);
        }

        var subnet = (direction, control) switch
        {
            (Direction.Ab, false) => 12,
            (Direction.Ba, false) => 11,
            (Direction.Ab, true) => 22,
            _ => 21,
        };
        return new(direction, control, new IPAddress([10, 231, (byte)subnet, 2]), basePort);
    }
}
