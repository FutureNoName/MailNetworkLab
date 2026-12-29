namespace MailNetworkLab.Servers;

internal sealed record LabMail(Guid Id, int Bytes, bool Marked = false)
{
    public const int MaxPayload = 32768;
    public const string Marker = "LAB-BLOCK-TEST";
}
