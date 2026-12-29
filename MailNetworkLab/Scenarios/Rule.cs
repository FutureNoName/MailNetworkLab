using MailNetworkLab.Network;

namespace MailNetworkLab.Scenarios;

internal sealed record Rule(string Id, Fault Kind, Direction Route, Service Service = Service.All,
    Flow Flow = Flow.Both, int Value = 0, bool Enabled = true);
