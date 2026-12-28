namespace SupportToolkit.Providers.BusinessCentral.Transport;

/// <summary>
/// Limits how long Business Central itself may take: sending the request
/// and reading the whole response.
///
/// It sits behind BusinessCentralBearerHandler, so an interactive sign-in
/// does not count against it; the sign-in has its own limit. A timeout is
/// reported as HttpClient reports one: a TaskCanceledException wrapping a
/// TimeoutException. A cancel by the caller stays a cancel.
/// </summary>
public sealed class BusinessCentralRequestTimeoutHandler
    : DelegatingHandler
{
    private readonly TimeSpan _timeout;
    private readonly long _maxResponseBytes;

    public BusinessCentralRequestTimeoutHandler(
        TimeSpan timeout,
        long maxResponseBytes,
        HttpMessageHandler innerHandler)
        : base(innerHandler)
    {
        if (timeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout));
        }

        _timeout = timeout;
        _maxResponseBytes = maxResponseBytes;
    }

    protected override async Task<HttpResponseMessage>
        SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
    {
        using var timeout =
            CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken);

        timeout.CancelAfter(_timeout);

        HttpResponseMessage? response = null;

        try
        {
            response =
                await base.SendAsync(
                    request,
                    timeout.Token);

            // Read the body here, under the same limit; HttpClient's own
            // limit is only a backstop that also covers the sign-in.
            await response.Content.LoadIntoBufferAsync(
                _maxResponseBytes,
                timeout.Token);

            return response;
        }
        catch (OperationCanceledException exception)
            when (!cancellationToken.IsCancellationRequested
                  && timeout.IsCancellationRequested)
        {
            response?.Dispose();

            throw new TaskCanceledException(
                $"Business Central did not respond within " +
                $"{_timeout.TotalSeconds:0} seconds.",
                new TimeoutException(
                    exception.Message,
                    exception));
        }
        catch
        {
            response?.Dispose();
            throw;
        }
    }
}
