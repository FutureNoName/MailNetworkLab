using System.CommandLine;

namespace MailNetworkLab.Commands;

/// <summary>Options shared by several commands.</summary>
internal static class CommandOptions
{
    private const int DefaultPort = 25250;

    public static Option<FileInfo?> State(bool required = false) =>
        new("--state") { Description = "Path to a versioned JSON scenario. Edit via the control command.", Required = required };

    public static Option<int> Port() => Default("--base", DefaultPort, "Base port (1024–65490).");

    public static Option<T> Default<T>(string name, T value, string description) =>
        new(name) { Description = description, DefaultValueFactory = _ => value };
}
