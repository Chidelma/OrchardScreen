using System.Globalization;
using System.Net.Sockets;
using System.Security.Authentication;
using OrchardScreen.Desktop.Hosts;
using OrchardScreen.Desktop.Resources;

namespace OrchardScreen.Desktop;

/// <summary>Connection failures in the user's terms. System messages are localized by the operating system,
/// so they are never spliced into these sentences.</summary>
internal static class Errors
{
    public static string Describe(Exception error, SavedHost host) => error switch
    {
        AuthenticationException => Strings.ErrorCredentials,
        OperationCanceledException => string.Format(CultureInfo.CurrentCulture, Strings.ErrorTimeout, host.Address),
        SocketException => string.Format(CultureInfo.CurrentCulture, Strings.ErrorUnreachable, host.Address),
        NotSupportedException => string.Format(CultureInfo.CurrentCulture, Strings.ErrorSignInUnavailable, host.Address),
        EndOfStreamException or IOException => string.Format(CultureInfo.CurrentCulture, Strings.ErrorConnectionEnded, host.Address),
        _ => string.Format(CultureInfo.CurrentCulture, Strings.ErrorConnect, host.Address, error.GetType().Name, error.Message),
    };

    /// <summary>An open session ended. The address and sharing settings worked moments ago.</summary>
    public static string DescribeEnded(Exception error, SavedHost host) => error switch
    {
        SocketException or EndOfStreamException or IOException =>
            string.Format(CultureInfo.CurrentCulture, Strings.ErrorDisconnected, host.Address),
        _ => string.Format(CultureInfo.CurrentCulture, Strings.ErrorUnexpectedEnd, host.Address, error.GetType().Name, error.Message),
    };
}
