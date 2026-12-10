using System.Net.Sockets;
using System.Security.Authentication;
using OrchardScreen.Viewer.Hosts;

namespace OrchardScreen.Viewer;

/// <summary>Connection failures in the user's terms. System messages are localized by the operating system,
/// so they are never spliced into these sentences.</summary>
internal static class Errors
{
    /// <summary>A connection attempt failed.</summary>
    public static string Describe(Exception error, SavedHost host) => error switch
    {
        AuthenticationException => "Incorrect username or password. Use your Mac login name, not your Apple Account.",
        OperationCanceledException => $"{host.Address} didn't respond. Check that the Mac is awake and on your network or Tailscale.",
        SocketException => $"Couldn't reach {host.Address}. Check the address, and that Screen Sharing is on in System Settings > General > Sharing.",
        NotSupportedException => $"{host.Address} doesn't offer macOS Screen Sharing sign-in. Check that Screen Sharing is on, and that no other VNC server uses this port.",
        EndOfStreamException or IOException => $"The connection to {host.Address} ended.",
        _ => $"Couldn't connect to {host.Address}. ({error.GetType().Name}: {error.Message})",
    };

    /// <summary>An open session ended. The address and sharing settings worked moments ago.</summary>
    public static string DescribeEnded(Exception error, SavedHost host) => error switch
    {
        SocketException or EndOfStreamException or IOException =>
            $"The connection to {host.Address} ended. The Mac may have gone to sleep, lost its network, or stopped Screen Sharing.",
        _ => $"The session with {host.Address} ended unexpectedly. ({error.GetType().Name}: {error.Message})",
    };
}
