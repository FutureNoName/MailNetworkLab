namespace MailNetworkLab.Network;

internal sealed record Shape(int DelayMs, int BytesPerSecond, int? StallAfter)
{
    public static Shape Clean { get; } = new(0, 0, null);
}
