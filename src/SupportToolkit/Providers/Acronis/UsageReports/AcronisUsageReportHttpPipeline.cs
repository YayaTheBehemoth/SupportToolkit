using SupportToolkit.Providers.Acronis.Transport;

namespace SupportToolkit.Providers.Acronis.UsageReports;

/// <summary>
/// The only place the temporary usage report transport is assembled. It is
/// separate from the read-only Acronis pipeline, which still cannot write.
/// </summary>
public static class AcronisUsageReportHttpPipeline
{
    public static HttpClient Create(AcronisOptions options, HttpMessageHandler? networkHandler = null)
    {
        ArgumentNullException.ThrowIfNull(options);

        networkHandler ??= new HttpClientHandler { AllowAutoRedirect = false };

        return new HttpClient(new AcronisUsageReportHandler(options.DatacenterUrl, networkHandler))
        {
            Timeout = TimeSpan.FromSeconds(60)
        };
    }
}
