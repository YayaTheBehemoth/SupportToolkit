using SupportToolkit.Core.ErrorHandling;
using SupportToolkit.Providers.BusinessCentral.Auth;
using SupportToolkit.Providers.BusinessCentral.Transport;
using static SupportToolkit.Tests.Providers.BusinessCentral.BusinessCentralTestSupport;

namespace SupportToolkit.Tests.Providers.BusinessCentral;

/// <summary>
/// The request limit is for Business Central, not for the operator: an
/// interactive sign-in happens inside the first request and must not use
/// up the time Business Central has to answer.
/// </summary>
public class BusinessCentralRequestTimeoutTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromMilliseconds(200);

    [Fact]
    public async Task ASignInLongerThanTheLimit_DoesNotTimeTheRequestOut()
    {
        // Regression: the first request timed out while the operator was
        // still signing in, because the sign-in ran inside its 60 seconds.
        var network =
            new StubNetwork()
                .Enqueue(() => Json("{}"));

        using var client =
            BusinessCentralHttpPipeline.Create(
                Options(),
                new SlowSignIn(Limit * 3),
                [CollectionPath],
                network,
                Limit);

        using var response =
            await client.GetAsync(CollectionPath);

        Assert.True(response.IsSuccessStatusCode);
        Assert.Single(network.Requests);
    }

    [Fact]
    public async Task ABusinessCentralThatDoesNotAnswer_StillTimesOut()
    {
        using var client =
            BusinessCentralHttpPipeline.Create(
                Options(),
                new FakeTokenProvider(),
                [CollectionPath],
                new NeverAnswers(),
                Limit);

        var exception =
            await Assert.ThrowsAsync<TaskCanceledException>(
                () => client.GetAsync(CollectionPath));

        // Reported exactly as an HttpClient timeout, so the operator is
        // told it timed out, not that it was cancelled.
        Assert.IsType<TimeoutException>(exception.InnerException);
        Assert.Equal(
            "The request timed out before it could complete.",
            ConsoleErrorFormatter.Format(exception));
    }

    [Fact]
    public async Task ACallersCancel_IsACancel_NotATimeout()
    {
        using var client =
            BusinessCentralHttpPipeline.Create(
                Options(),
                new FakeTokenProvider(),
                [CollectionPath],
                new NeverAnswers(),
                TimeSpan.FromMinutes(1));

        using var cancel = new CancellationTokenSource(Limit);

        var exception =
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => client.GetAsync(CollectionPath, cancel.Token));

        Assert.IsNotType<TimeoutException>(exception.InnerException);
        Assert.True(cancel.IsCancellationRequested);
    }

    private sealed class SlowSignIn(TimeSpan delay)
        : IBusinessCentralTokenProvider
    {
        public async Task<string> GetAccessTokenAsync(
            CancellationToken cancellationToken = default)
        {
            await Task.Delay(delay, cancellationToken);

            return Token;
        }
    }

    private sealed class NeverAnswers : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);

            throw new InvalidOperationException("Unreachable.");
        }
    }
}
