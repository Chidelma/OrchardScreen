using System.Net.Sockets;
using System.Security.Authentication;

namespace RfbDesk.Windows;

/// <summary>Connection failures in the user's terms. System messages are localized by Windows,
/// so they are never spliced into these sentences.</summary>
internal static class Errors
{
    public static string Describe(Exception error, SavedHost host) => error switch
    {
        AuthenticationException => "The Mac rejected the username or password.",
        OperationCanceledException => $"{host.Address} didn't respond within 30 seconds. Check that the Mac is awake and reachable.",
        SocketException => $"Couldn't reach {host.Address}. Check the address and make sure Screen Sharing is on in System Settings > General > Sharing.",
        NotSupportedException => $"{host.Address} isn't running macOS Screen Sharing with Mac account sign-in.",
        EndOfStreamException or IOException => $"The connection to {host.Address} ended.",
        _ => $"Couldn't connect to {host.Address}. ({error.GetType().Name}: {error.Message})",
    };
}
