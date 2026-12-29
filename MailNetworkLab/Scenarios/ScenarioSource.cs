namespace MailNetworkLab.Scenarios;

internal sealed class ScenarioSource(string? path)
{
    private readonly object _gate = new();
    private string? _snapshot;
    private Scenario _current = Scenario.Clean;

    public Scenario Read()
    {
        if (path is null)
        {
            return Scenario.Clean;
        }

        lock (_gate)
        {
            var text = ScenarioFile.ReadText(path);
            if (!string.Equals(text, _snapshot, StringComparison.Ordinal))
            {
                _current = ScenarioFile.Parse(text);
                _snapshot = text;
            }

            return _current;
        }
    }
}
