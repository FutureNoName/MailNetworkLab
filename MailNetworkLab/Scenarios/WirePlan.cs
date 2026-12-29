using MailNetworkLab.Network;

namespace MailNetworkLab.Scenarios;

internal sealed record WirePlan(Direction Route, int Delay, int Loss, int Rate, int Jitter,
    string NetworkPolicy, bool DropDns, bool Withdraw, int[] Drop, int[] Reject);
