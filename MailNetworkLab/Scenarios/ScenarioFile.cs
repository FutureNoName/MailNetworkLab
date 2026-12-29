using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using MailNetworkLab.Network;

namespace MailNetworkLab.Scenarios;

internal static partial class ScenarioFile
{
    private const int MaxLength = 65536;
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) },
    };

    public static string Serialize(Scenario scenario) => JsonSerializer.Serialize(scenario, Json) + "\n";

    public static string ReadText(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        var buffer = new char[MaxLength + 1];
        var length = reader.ReadBlock(buffer, 0, buffer.Length);
        return length > MaxLength
            ? throw new ArgumentException("Scenario exceeds 64 Ki characters.")
            : new string(buffer, 0, length);
    }

    public static Scenario Parse(string text)
    {
        var scenario = JsonSerializer.Deserialize<Scenario>(text, Json) ?? throw new ArgumentException("Missing scenario.");
        if (scenario.Version != 1 || scenario.Rules is null || scenario.Rules.Length > 64 || scenario.Timeline?.Length > 128)
        {
            throw new ArgumentException("Version must be 1, with at most 64 rules and 128 timeline entries.");
        }

        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rule in scenario.Rules)
        {
            if (rule is null || rule.Id is null || !IdPattern().IsMatch(rule.Id) || !ids.Add(rule.Id))
            {
                throw new ArgumentException("Rule IDs must be unique, 1 to 40 characters, and use lowercase letters, digits, or hyphens.");
            }

            var (min, max) = rule.Kind switch
            {
                Fault.Delay or Fault.PacketDelay or Fault.PacketJitter => (1, 10000),
                Fault.Throttle => (1, 10_000_000),
                Fault.PacketRate => (1, 100_000),
                Fault.Stall => (0, 1_000_000),
                Fault.Intermittent => (2, 100),
                Fault.ResidualHold => (100, 120000),
                Fault.PacketLoss => (1, 100),
                _ => (0, 0),
            };
            var compatible = rule.Kind switch
            {
                Fault.DnsNxdomain or Fault.DnsRedirect or Fault.DnsTimeout or Fault.DnsNoData => rule.Service is Service.Dns or Service.All,
                Fault.HttpBlock or Fault.HttpRedirect => rule.Service is Service.Http or Service.All,
                Fault.MailKeywordReject or Fault.MailAcceptedDiscard or Fault.ResidualHold => rule.Service is Service.Smtp or Service.SmtpTls or Service.All,
                Fault.TlsStall or Fault.TlsReset or Fault.TlsName or Fault.UnexpectedCertificate or Fault.ExpiredCertificate or
                    Fault.StartTlsUnavailable or Fault.MailReject or Fault.Tls12Only =>
                    rule.Service is Service.All or Service.Smtp or Service.SmtpTls or Service.Imap or Service.ImapTls,
                Fault.PacketDelay or Fault.PacketLoss or Fault.PacketRate or Fault.LinkDown or Fault.PacketJitter or
                    Fault.IpDrop or Fault.IcmpReject or Fault.RouteWithdraw => rule.Service == Service.All,
                Fault.UdpDrop => rule.Service is Service.All or Service.Dns,
                Fault.SynDrop or Fault.SynReject => rule.Service != Service.Dns,
                _ => rule.Service != Service.Dns,
            };
            var hasFlow = rule.Kind is Fault.Delay or Fault.Throttle or Fault.Stall;
            if (!compatible || rule.Value < min || rule.Value > max || (!hasFlow && rule.Flow != Flow.Both))
            {
                throw new ArgumentException($"Rule '{rule.Id}': incompatible service/flow or value outside {min}–{max}.");
            }
        }

        if (scenario.Timeline?.Any(entry => entry is null || entry.AtMs is < 0 or > 3_600_000 || !ids.Contains(entry.Id)) == true)
        {
            throw new ArgumentException("Timeline entries must reference existing IDs and use a time from 0 to 3600000 ms.");
        }

        return scenario;
    }

    public static bool IsPacket(Fault fault) => fault >= Fault.PacketDelay;

    public static void Save(string path, Scenario scenario)
    {
        var text = Serialize(scenario);
        _ = Parse(text);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, text);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    [GeneratedRegex("^[a-z0-9-]{1,40}$", RegexOptions.CultureInvariant)]
    private static partial Regex IdPattern();
}
