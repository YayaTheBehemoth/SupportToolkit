using Microsoft.Identity.Client;

namespace SupportToolkit.Providers.BusinessCentral.Auth;

/// <summary>
/// Says why a Business Central sign-in failed, in words an operator can act
/// on. A network failure is not reported as "failed or was cancelled": that
/// sent the operator looking at the account instead of the connection.
///
/// Only MSAL's short error code is shown, never its message, which can carry
/// trace and correlation identifiers.
/// </summary>
public static class BusinessCentralSignInFailure
{
    public static string Describe(
        MsalException exception,
        string action)
    {
        ArgumentNullException.ThrowIfNull(exception);
        ArgumentException.ThrowIfNullOrWhiteSpace(action);

        if (IsNetworkFailure(exception))
        {
            return
                $"Business Central {action} could not reach the Microsoft " +
                "sign-in service: the connection failed or timed out. " +
                "Check the network connection, then run the command again.";
        }

        if (string.Equals(
                exception.ErrorCode,
                MsalError.AuthenticationCanceledError,
                StringComparison.OrdinalIgnoreCase)
            || string.Equals(
                exception.ErrorCode,
                "access_denied",
                StringComparison.OrdinalIgnoreCase))
        {
            return $"Business Central {action} was cancelled.";
        }

        if (exception is MsalServiceException
            && !string.IsNullOrWhiteSpace(exception.ErrorCode))
        {
            return
                $"Microsoft refused the Business Central {action} " +
                $"(error: {exception.ErrorCode}).";
        }

        return $"Business Central {action} failed.";
    }

    private static bool IsNetworkFailure(
        Exception exception)
    {
        for (Exception? current = exception.InnerException;
             current is not null;
             current = current.InnerException)
        {
            if (current is HttpRequestException
                or TimeoutException
                or TaskCanceledException
                or System.Net.Sockets.SocketException)
            {
                return true;
            }
        }

        return false;
    }
}
