using Microsoft.Identity.Client;
using SupportToolkit.Providers.BusinessCentral.Auth;

namespace SupportToolkit.Tests.Providers.BusinessCentral;

public class BusinessCentralSignInFailureTests
{
    [Fact]
    public void ANetworkTimeout_IsReportedAsANetworkProblem()
    {
        // Regression: the chain seen when IPv6 did not route was reported
        // as "sign-in failed or was cancelled".
        var exception =
            new MsalServiceException(
                "request_timeout",
                "Request timed out.",
                new TaskCanceledException(
                    "The request was canceled.",
                    new TimeoutException(
                        "timed out",
                        new TaskCanceledException())));

        var message =
            BusinessCentralSignInFailure.Describe(exception, "sign-in");

        Assert.Contains("could not reach the Microsoft sign-in service", message);
        Assert.Contains("network connection", message);
        Assert.DoesNotContain("cancelled", message);
    }

    [Fact]
    public void AConnectionFailure_IsReportedAsANetworkProblem()
    {
        var exception =
            new MsalServiceException(
                "service_not_available",
                "Could not connect.",
                new HttpRequestException("connection refused"));

        Assert.Contains(
            "could not reach",
            BusinessCentralSignInFailure.Describe(exception, "sign-in"));
    }

    [Fact]
    public void ACancelledSignIn_SaysCancelled()
    {
        var exception =
            new MsalClientException(
                MsalError.AuthenticationCanceledError,
                "User canceled authentication.");

        Assert.Equal(
            "Business Central sign-in was cancelled.",
            BusinessCentralSignInFailure.Describe(exception, "sign-in"));
    }

    [Fact]
    public void ARefusal_NamesOnlyTheErrorCode()
    {
        var exception =
            new MsalServiceException(
                "invalid_client",
                "AADSTS7000000: details with trace id 1234 and correlation id 5678.");

        var message =
            BusinessCentralSignInFailure.Describe(exception, "sign-in");

        Assert.Equal(
            "Microsoft refused the Business Central sign-in (error: invalid_client).",
            message);
        Assert.DoesNotContain("trace", message);
    }

    [Fact]
    public void AnythingElse_SaysItFailed_WithoutGuessingWhy()
    {
        var exception =
            new MsalClientException("some_client_error", "Something.");

        Assert.Equal(
            "Business Central sign-in failed.",
            BusinessCentralSignInFailure.Describe(exception, "sign-in"));
    }
}
