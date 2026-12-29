using System.Text.Json.Serialization;

namespace MailNetworkLab.Scenarios;

internal sealed record Scenario(int Version, Rule[] Rules, Change[]? Timeline = null, bool Paused = false)
{
    public static Scenario Clean { get; } = new(1, []);

    [JsonIgnore]
    public IEnumerable<Rule> Active => Paused ? [] : Rules.Where(rule => rule.Enabled);

    public Scenario Set(string id, bool enabled) => Update(id, rule => rule with { Enabled = enabled });

    public Scenario SetValue(string id, int value) => Update(id, rule => rule with { Value = value });

    private Scenario Update(string id, Func<Rule, Rule> change)
    {
        if (!Rules.Any(rule => rule.Id == id))
        {
            throw new ArgumentException($"Unknown rule '{id}'.");
        }

        return this with { Rules = Rules.Select(rule => rule.Id == id ? change(rule) : rule).ToArray() };
    }
}
