using MailNetworkLab.Network;

namespace MailNetworkLab.Scenarios;

internal sealed class EffectiveFaults
{
    private readonly Rule[] _rules;

    /// <param name="emulateConnect">The proxy emulates <see cref="Fault.SynDrop"/> and <see cref="Fault.SynReject"/> at its connect step.</param>
    public EffectiveFaults(Scenario scenario, Route route, Service service, bool emulateConnect = false)
    {
        _rules = route.Control ? [] : scenario.Active.Where(rule =>
            (!ScenarioFile.IsPacket(rule.Kind) || emulateConnect && rule.Kind is Fault.SynDrop or Fault.SynReject) &&
            rule.Route == route.Direction && (rule.Service == Service.All || rule.Service == service)).ToArray();
    }

    public IEnumerable<string> Ids => _rules.Select(rule => rule.Id);
    public bool Has(Fault kind) => _rules.Any(rule => rule.Kind == kind);
    public int Longest(Fault kind) => _rules.Where(rule => rule.Kind == kind).Select(rule => rule.Value).DefaultIfEmpty(0).Max();
    public bool Reset(long sequence) => Has(Fault.Reset) ||
        _rules.Any(rule => rule.Kind == Fault.Intermittent && sequence % rule.Value == 0);

    public Shape For(Flow flow)
    {
        var rules = _rules.Where(rule => rule.Flow == Flow.Both || rule.Flow == flow).ToArray();
        return new(
            Math.Min(30000, rules.Where(rule => rule.Kind == Fault.Delay).Sum(rule => rule.Value)),
            rules.Where(rule => rule.Kind == Fault.Throttle).Select(rule => rule.Value).DefaultIfEmpty(0).Min(),
            rules.Where(rule => rule.Kind == Fault.Stall).Select(rule => (int?)rule.Value).Min());
    }
}
