using System.CommandLine;
using MailNetworkLab.Scenarios;
using static MailNetworkLab.Commands.CommandOptions;

namespace MailNetworkLab.Commands;

/// <summary>Lists and changes the rules of a running lab.</summary>
internal static class ControlCommand
{
    public static Command Create()
    {
        var state = State(required: true);
        var id = new Option<string?>("--id") { Description = "Rule ID to change (without entering the interactive console)." };
        var enabled = new Option<bool?>("--enabled") { Description = "Enable or disable --id." };
        var value = new Option<int?>("--value") { Description = "Update an existing rule's integer value without changing its enabled state." };
        var timeline = new Option<bool>("--timeline") { Description = "Run the scenario timeline instead of opening the interactive console." };
        var command = new Command("control", "List and toggle rules, or run a timed sequence.") { state, id, enabled, value, timeline };
        command.SetAction(async (parse, ct) =>
        {
            var path = parse.GetValue(state)!.FullName;
            if (parse.GetValue(id) is { } rule)
            {
                if (parse.GetValue(timeline))
                {
                    throw new ArgumentException("Use either --id or --timeline.");
                }

                var next = new ScenarioSource(path).Read();
                if (parse.GetValue(value) is int updated)
                {
                    next = next.SetValue(rule, updated);
                    if (parse.GetValue(enabled) is bool active)
                    {
                        next = next.Set(rule, active);
                    }
                }
                else
                {
                    next = next.Set(rule, parse.GetValue(enabled) ?? true);
                }

                Operator.ChangeState(path, next);
            }
            else if (parse.GetValue(value) is not null || parse.GetValue(enabled) is not null)
            {
                throw new ArgumentException("--value and --enabled require --id.");
            }
            else if (parse.GetValue(timeline))
            {
                await Operator.TimelineAsync(path, ct).ConfigureAwait(false);
            }
            else
            {
                await Operator.RunAsync(path, ct).ConfigureAwait(false);
            }
        });
        return command;
    }
}
