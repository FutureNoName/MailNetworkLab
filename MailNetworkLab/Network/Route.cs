using System.Net;

namespace MailNetworkLab.Network;

internal sealed record Route(Direction Direction, bool Control, IPAddress Address, int BasePort)
{
    public int Port(Service service) => BasePort + (int)service;
    public string Label => $"{Direction.ToString().ToUpperInvariant()}/{(Control ? "control" : "test")}";
}
