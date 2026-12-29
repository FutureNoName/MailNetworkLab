using System.Text.Json;

namespace MailNetworkLab.Logging;

internal sealed class Journal(TextWriter writer)
{
    private readonly TextWriter _writer = TextWriter.Synchronized(writer);

    public void Record(string route, string service, string stage, string? detail = null) =>
        _writer.WriteLine(JsonSerializer.Serialize(new { utc = DateTimeOffset.UtcNow, route, service, stage, detail }));
}
