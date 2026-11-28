// src/NetScope.Desktop/ViewModels/NetworkPathModel.cs
using NetScope.Maintenance;

namespace NetScope.Desktop.ViewModels;

public enum PathStationState { Ok, Fault, Unknown }

public sealed record PathStation(string Label, string ValueText, PathStationState State, string Note);

public sealed record NetworkPathModel(
    PathStation Local, PathStation Proxy, PathStation Egress, PathStation Internet,
    string PortReadout, string LatencyReadout, string LatencyLabel = "出口延迟 ms（未测得）")
{
    public static NetworkPathModel Unmeasured { get; } = new(
        new PathStation("本机", "本机", PathStationState.Unknown, ""),
        new PathStation("代理端口", "—", PathStationState.Unknown, "未测得"),
        new PathStation("出口", "—", PathStationState.Unknown, "未测得"),
        new PathStation("互联网", "—", PathStationState.Unknown, "未测得"),
        "—", "—");

    public static NetworkPathModel FromSnapshot(MaintenanceSnapshot snapshot, PostCheckResult? postCheck)
    {
        var local = new PathStation("本机", "本机", PathStationState.Ok, "");

        PathStation proxy;
        if (snapshot.WorkingProxyPort is int live && (!snapshot.SystemProxyEnabled || snapshot.SystemProxyPort == live))
            proxy = new PathStation("代理端口", live.ToString(), PathStationState.Ok, "监听中");
        else if (snapshot.SystemProxyEnabled && snapshot.SystemProxyPort > 0)
            proxy = new PathStation("代理端口", snapshot.SystemProxyPort.ToString(), PathStationState.Fault, "无监听");
        else
            proxy = new PathStation("代理端口", "—", PathStationState.Unknown, "未配置代理");

        var egress = snapshot.ActiveEgressIndex > 0 && !string.IsNullOrWhiteSpace(snapshot.ActiveEgressAlias)
            ? new PathStation("出口", snapshot.ActiveEgressAlias, PathStationState.Ok, "if=" + snapshot.ActiveEgressIndex)
            : new PathStation("出口", "—", PathStationState.Unknown, "未测得");

        PathStation internet;
        if (postCheck is not null)
            internet = postCheck.Observation.PhysicalInternet
                ? new PathStation("互联网", "可达", PathStationState.Ok, "实测")
                : new PathStation("互联网", "不可达", PathStationState.Fault, "实测");
        else if (snapshot.ProxyLatencyMs is not null)
            // A successful real request through the proxy already proved Internet reachability.
            internet = new PathStation("互联网", "可达", PathStationState.Ok, "经代理实测");
        else if (snapshot.Interfaces.Any(item => item.Connectivity == "Internet"))
            // Same NLA signal the post-check uses for PhysicalInternet; labelled as its source.
            internet = new PathStation("互联网", "可达", PathStationState.Ok, "系统连接剖面");
        else
            internet = new PathStation("互联网", "—", PathStationState.Unknown, "未测得");

        // Real request durations only: the post-check re-test wins over the inspection snapshot;
        // a measured proxy path wins over direct. Nothing measured stays an honest "—".
        var proxyMs = postCheck?.Observation.ProxyLatencyMs ?? snapshot.ProxyLatencyMs;
        var (latencyReadout, latencyLabel) = proxyMs is double viaProxy
            ? (viaProxy.ToString("0"), "经代理延迟 ms（实测）")
            : postCheck?.Observation.DirectLatencyMs is double direct
                ? (direct.ToString("0"), "直连延迟 ms（实测）")
                : ("—", "出口延迟 ms（未测得）");

        return new NetworkPathModel(local, proxy, egress, internet, proxy.ValueText, latencyReadout, latencyLabel);
    }
}
