using System.Diagnostics;
using System.Net;
using System.Net.Http;

namespace NetScope.Maintenance;

/// <summary>One real request through a local proxy port. Latency is measured, never guessed;
/// a failed or timed-out test carries null (honestly unmeasured), not a fake zero.</summary>
public sealed record ProxyProbeResult(bool Working, double? LatencyMs);

/// <summary>
/// A port is a working proxy only if a real request through it returns 200/204. Listening alone
/// is not enough. The default endpoint is domestically reachable: the old gstatic generate_204
/// is unreachable in CN and burned the full 8s timeout on every candidate port (and again in each
/// post-check round). Callers may inject a user-configured endpoint.
/// </summary>
public static class ProxyPortTester
{
    public const string DefaultEndpoint = "http://www.baidu.com/";

    public static async Task<ProxyProbeResult> TestAsync(int port, HttpMessageHandler? handler,
        CancellationToken cancellationToken, string? endpoint = null)
    {
        var ownsHandler = handler is null;
        handler ??= new HttpClientHandler { Proxy = new WebProxy("http://127.0.0.1:" + port), UseProxy = true };
        try
        {
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(8) };
            var stopwatch = Stopwatch.StartNew();
            using var response = await client.GetAsync(endpoint ?? DefaultEndpoint, cancellationToken).ConfigureAwait(false);
            stopwatch.Stop();
            var working = response.StatusCode is HttpStatusCode.OK or HttpStatusCode.NoContent;
            return new ProxyProbeResult(working, working ? stopwatch.Elapsed.TotalMilliseconds : null);
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or OperationCanceledException)
        {
            return new ProxyProbeResult(false, null);
        }
        finally
        {
            if (ownsHandler) handler.Dispose();
        }
    }
}
