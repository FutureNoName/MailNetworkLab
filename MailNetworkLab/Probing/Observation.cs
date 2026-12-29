namespace MailNetworkLab.Probing;

internal sealed record Observation(string Path, string Stage, string Status, long ElapsedMs, string? Detail = null, int Bytes = 0);
