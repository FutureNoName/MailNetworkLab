using System.Diagnostics;
using System.Globalization;
using MailNetworkLab.Scenarios;
using Spectre.Console;

namespace MailNetworkLab.Commands;

internal static class Operator
{
    public static async Task RunAsync(string path, CancellationToken cancellation)
    {
        const string help = "Commands: list | on ID | off ID | set ID VALUE | pause | resume | reset | save PATH | quit";
        Console.WriteLine(help);
        var source = new ScenarioSource(path);
        List(source.Read());
        while (!cancellation.IsCancellationRequested)
        {
            Console.Write("lab> ");
            if (await Console.In.ReadLineAsync(cancellation).ConfigureAwait(false) is not { } line)
            {
                return;
            }

            var parts = line.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length == 0)
            {
                continue;
            }

            try
            {
                var scenario = source.Read();
                switch (parts[0].ToLowerInvariant())
                {
                    case "q" or "quit":
                        return;
                    case "list":
                        List(scenario);
                        break;
                    case "on" or "off" when parts.Length == 2:
                        ChangeState(path, scenario.Set(parts[1], parts[0].Equals("on", StringComparison.OrdinalIgnoreCase)));
                        break;
                    case "set" when parts.Length == 2:
                        var input = parts[1].Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                        if (input.Length != 2 || !int.TryParse(input[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
                        {
                            throw new ArgumentException("Expected: set ID VALUE (integer).");
                        }

                        ChangeState(path, scenario.SetValue(input[0], value));
                        break;
                    case "pause":
                        ChangeState(path, scenario with { Paused = true });
                        break;
                    case "resume":
                        ChangeState(path, scenario with { Paused = false });
                        break;
                    case "reset":
                        ChangeState(path, scenario with { Paused = false, Rules = scenario.Rules.Select(rule => rule with { Enabled = false }).ToArray() });
                        break;
                    case "save" when parts.Length == 2:
                        ScenarioFile.Save(Path.GetFullPath(parts[1]), scenario);
                        Console.WriteLine("Saved.");
                        break;
                    default:
                        Console.WriteLine(help);
                        break;
                }
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
            {
                Console.Error.WriteLine(ex.Message);
            }
        }
    }

    public static async Task TimelineAsync(string path, CancellationToken cancellation)
    {
        var source = new ScenarioSource(path);
        var entries = source.Read().Timeline ?? [];
        var clock = Stopwatch.StartNew();
        foreach (var entry in entries.OrderBy(change => change.AtMs))
        {
            var remaining = TimeSpan.FromMilliseconds(entry.AtMs) - clock.Elapsed;
            if (remaining > TimeSpan.Zero)
            {
                await Task.Delay(remaining, cancellation).ConfigureAwait(false);
            }

            ChangeState(path, source.Read().Set(entry.Id, entry.Enabled));
        }
    }

    public static void ChangeState(string path, Scenario next)
    {
        ScenarioFile.Save(path, next);
        Console.WriteLine(FormattableString.Invariant($"{DateTimeOffset.UtcNow:O} active: {string.Join(", ", next.Active.Select(rule => FormattableString.Invariant($"{rule.Id}={rule.Value}")))}"));
    }

    private static void List(Scenario scenario)
    {
        var table = new Table().AddColumns("ID", "State", "Fault", "Route", "Scope", "Flow", "Value");
        foreach (var rule in scenario.Rules)
        {
            table.AddRow(rule.Id, !rule.Enabled ? "off" : scenario.Paused ? "paused" : "on",
                rule.Kind.ToString(), rule.Route.ToString(), rule.Service.ToString(), rule.Flow.ToString(),
                rule.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        AnsiConsole.Write(table);
    }
}
