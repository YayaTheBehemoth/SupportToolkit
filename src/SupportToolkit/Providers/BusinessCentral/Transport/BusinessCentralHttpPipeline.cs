using SupportToolkit.Providers.BusinessCentral.Auth;

namespace SupportToolkit.Providers.BusinessCentral.Transport;

/// <summary>
/// The only place the Business Central HTTP pipeline is assembled.
///
/// Order: read-only validation, then bearer token, then the request
/// timeout, then network. The timeout sits behind the bearer handler so
/// the operator's interactive sign-in does not count against the time
/// Business Central has to answer. Redirects are disabled so a token is
/// never replayed to another location.
/// </summary>
public static class BusinessCentralHttpPipeline
{
    private const int MaxResponseBytes =
        10 * 1024 * 1024;

    private static readonly TimeSpan DefaultRequestTimeout =
        TimeSpan.FromSeconds(60);

    /// <summary>
    /// Backstop for a whole request including sign-in, which has its own
    /// five-minute limit. Never the limit that normally applies.
    /// </summary>
    private static readonly TimeSpan OverallTimeout =
        TimeSpan.FromMinutes(10);

    public static HttpClient Create(
        BusinessCentralOptions options,
        IBusinessCentralTokenProvider tokenProvider,
        IEnumerable<string> approvedRelativePaths,
        HttpMessageHandler? networkHandler = null,
        TimeSpan? requestTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(tokenProvider);
        ArgumentNullException.ThrowIfNull(approvedRelativePaths);

        networkHandler ??=
            new HttpClientHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false
            };

        var timeout =
            new BusinessCentralRequestTimeoutHandler(
                requestTimeout ?? DefaultRequestTimeout,
                MaxResponseBytes,
                networkHandler
            );

        var bearer =
            new BusinessCentralBearerHandler(
                tokenProvider,
                timeout
            );

        var readOnly =
            new BusinessCentralReadOnlyHandler(
                options.ApiBaseUri.ToString(),
                bearer,
                approvedRelativePaths
            );

        var client =
            new HttpClient(readOnly)
            {
                BaseAddress =
                    options.ApiBaseUri,

                Timeout =
                    OverallTimeout,

                MaxResponseContentBufferSize =
                    MaxResponseBytes
            };

        client.DefaultRequestHeaders.AcceptLanguage.ParseAdd(
            BusinessCentralOptions.RequestLanguage
        );

        return client;
    }
}
