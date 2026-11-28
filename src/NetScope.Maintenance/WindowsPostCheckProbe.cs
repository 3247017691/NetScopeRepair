using System.Diagnostics;
using System.Net.Http;
using System.Net.Sockets;

namespace NetScope.Maintenance;

/// <summary>Real post-repair measurement: fresh snapshot + DNS + direct HTTP + proxy HTTP.
/// Request durations are kept as measured latencies (null when the path failed).</summary>
public sealed class WindowsPostCheckProbe : IPostCheckProbe
{
    private readonly IMaintenanceProbe _probe;
    private readonly Func<string?>? _proxyTestEndpoint;

    public WindowsPostCheckProbe(IMaintenanceProbe? probe = null, Func<string?>? proxyTestEndpoint = null)
    {
        _probe = probe ?? new WindowsMaintenanceProbe();
        _proxyTestEndpoint = proxyTestEndpoint;
    }

    public async Task<PostCheckObservation> ObserveAsync(CancellationToken cancellationToken)
    {
        var snapshot = await _probe.CaptureAsync(cancellationToken).ConfigureAwait(false);
        var dnsOk = await DnsResolvesAsync(cancellationToken).ConfigureAwait(false);
        var (directOk, directLatencyMs) = await DirectHttpAsync(cancellationToken).ConfigureAwait(false);
        var proxyAlive = snapshot.WorkingProxyPort is not null;
        var proxyOk = false;
        double? proxyLatencyMs = null;
        if (proxyAlive)
        {
            var test = await ProxyPortTester.TestAsync(snapshot.WorkingProxyPort!.Value, null,
                cancellationToken, _proxyTestEndpoint?.Invoke()).ConfigureAwait(false);
            proxyOk = test.Working;
            proxyLatencyMs = test.LatencyMs;
        }
        return new PostCheckObservation(
            snapshot.BestRouteIndex,
            snapshot.Interfaces.Any(item => item.Connectivity == "Internet"),
            dnsOk, directOk, proxyOk, proxyAlive,
            proxyLatencyMs, directLatencyMs);
    }

    private static async Task<bool> DnsResolvesAsync(CancellationToken cancellationToken)
    {
        try
        {
            var addresses = await System.Net.Dns.GetHostAddressesAsync("www.baidu.com", cancellationToken).ConfigureAwait(false);
            return addresses.Length > 0;
        }
        catch (Exception exception) when (exception is SocketException or OperationCanceledException)
        {
            return false;
        }
    }

    private static async Task<(bool Ok, double? LatencyMs)> DirectHttpAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var handler = new HttpClientHandler { UseProxy = false };
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(8) };
            var stopwatch = Stopwatch.StartNew();
            using var response = await client.GetAsync("http://www.baidu.com/", cancellationToken).ConfigureAwait(false);
            stopwatch.Stop();
            var ok = (int)response.StatusCode > 0;
            return (ok, ok ? stopwatch.Elapsed.TotalMilliseconds : null);
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or OperationCanceledException)
        {
            return (false, null);
        }
    }
}
