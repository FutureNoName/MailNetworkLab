namespace MailNetworkLab.Scenarios;

internal enum Fault
{
    Delay, Throttle, Stall, Reset, Blackhole, Intermittent,
    DnsNxdomain, DnsRedirect, DnsTimeout, DnsNoData, TlsStall, TlsName,
    UnexpectedCertificate, ExpiredCertificate, StartTlsUnavailable, MailReject, HttpBlock,
    GracefulClose, MailKeywordReject, MailAcceptedDiscard, HttpRedirect, Tls12Only, ResidualHold, TlsReset,
    PacketDelay, PacketLoss, PacketRate, SynDrop, SynReject, LinkDown, PacketJitter, IpDrop, IcmpReject, UdpDrop, RouteWithdraw,
}
