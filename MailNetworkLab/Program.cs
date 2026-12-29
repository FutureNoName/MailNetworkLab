using System.CommandLine;
using System.Net.Sockets;
using System.Text.Json;
using MailNetworkLab.Commands;

namespace MailNetworkLab;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        var root = new RootCommand("MailNetworkLab: local mail-network testing. Only the opt-in proxy command forwards to servers chosen by its client.")
        {
            ServeCommand.Create(), ControlCommand.Create(), CompareCommand.Create(), SendCommand.Create(),
            ProxyCommand.Create(), PacketPlanCommand.Create(),
        };
        try
        {
            return await root.Parse(args).InvokeAsync(new InvocationConfiguration
            {
                ProcessTerminationTimeout = TimeSpan.FromSeconds(4),
                EnableDefaultExceptionHandler = false,
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return 130;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or SocketException or UnauthorizedAccessException or JsonException or
            InvalidOperationException or MailKit.CommandException or MailKit.ProtocolException or System.Security.Cryptography.CryptographicException)
        {
            Console.Error.WriteLine($"MailNetworkLab: {ex.Message}");
            return 2;
        }
    }
}
