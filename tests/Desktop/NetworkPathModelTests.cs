// tests/Desktop/NetworkPathModelTests.cs
using NetScope.Maintenance;
using NetScope.Desktop.ViewModels;

namespace NetScope.Desktop.Tests;

public sealed class NetworkPathModelTests
{
    private static MaintenanceSnapshot Snap(int? workingPort, bool sysProxyEnabled, int sysPort,
        int egressIndex = 21, string egressAlias = "WLAN") => new(
        DateTimeOffset.Now, true, egressIndex, egressAlias, workingPort, Array.Empty<int>(),
        Array.Empty<ProxyLayerSnapshot>(), sysProxyEnabled, "127.0.0.1:" + sysPort, sysPort,
        false, 0, Array.Empty<InterfaceSnapshot>(), Array.Empty<GhostDeviceSnapshot>(), Array.Empty<string>());

    [Fact]
    public void Dead_configured_port_is_fault()
    {
        var model = NetworkPathModel.FromSnapshot(Snap(null, true, 7890), null);
        Assert.Equal(PathStationState.Fault, model.Proxy.State);
        Assert.Equal("7890", model.Proxy.ValueText);
        Assert.Equal("无监听", model.Proxy.Note);
        Assert.Equal("7890", model.PortReadout);
    }

    [Fact]
    public void Aligned_live_port_is_ok()
    {
        var model = NetworkPathModel.FromSnapshot(Snap(7897, true, 7897), null);
        Assert.Equal(PathStationState.Ok, model.Proxy.State);
        Assert.Equal("7897", model.Proxy.ValueText);
    }

    [Fact]
    public void No_proxy_configured_is_unknown()
    {
        var model = NetworkPathModel.FromSnapshot(Snap(null, false, 0), null);
        Assert.Equal(PathStationState.Unknown, model.Proxy.State);
        Assert.Equal("—", model.PortReadout);
    }

    [Fact]
    public void Internet_unknown_without_postcheck()
    {
        var model = NetworkPathModel.FromSnapshot(Snap(7897, true, 7897), null);
        Assert.Equal(PathStationState.Unknown, model.Internet.State);
        Assert.Equal("—", model.LatencyReadout);
    }

    [Fact]
    public void Internet_reflects_postcheck_physical_internet()
    {
        var post = new PostCheckResult(true, "None", Array.Empty<string>(),
            new PostCheckObservation(21, true, true, true, true, true));
        var model = NetworkPathModel.FromSnapshot(Snap(7897, true, 7897), post);
        Assert.Equal(PathStationState.Ok, model.Internet.State);
    }

    [Fact]
    public void Missing_egress_is_unknown()
    {
        var model = NetworkPathModel.FromSnapshot(Snap(7897, true, 7897, egressIndex: 0, egressAlias: ""), null);
        Assert.Equal(PathStationState.Unknown, model.Egress.State);
    }

    [Fact]
    public void Unmeasured_is_all_unknown()
    {
        var model = NetworkPathModel.Unmeasured;
        Assert.Equal(PathStationState.Unknown, model.Local.State);
        Assert.Equal(PathStationState.Unknown, model.Proxy.State);
        Assert.Equal(PathStationState.Unknown, model.Egress.State);
        Assert.Equal(PathStationState.Unknown, model.Internet.State);
        Assert.Equal("—", model.PortReadout);
    }

    [Fact]
    public void Internet_fault_when_physical_internet_unreachable()
    {
        var post = new PostCheckResult(true, "None", Array.Empty<string>(),
            new PostCheckObservation(21, false, true, true, true, true));
        var model = NetworkPathModel.FromSnapshot(Snap(7897, true, 7897), post);
        Assert.Equal(PathStationState.Fault, model.Internet.State);
        Assert.Equal("不可达", model.Internet.ValueText);
        Assert.Equal("实测", model.Internet.Note);
    }

    [Fact]
    public void Egress_ok_shows_alias_and_interface_note()
    {
        var model = NetworkPathModel.FromSnapshot(Snap(7897, true, 7897), null);
        Assert.Equal(PathStationState.Ok, model.Egress.State);
        Assert.Equal("WLAN", model.Egress.ValueText);
        Assert.Equal("if=21", model.Egress.Note);
        // Local is always Ok once a real snapshot exists (it is the machine itself).
        Assert.Equal(PathStationState.Ok, model.Local.State);
    }

    [Fact]
    public void Misaligned_but_live_port_is_fault()
    {
        // Safety-critical: a live listener exists (7897) but config points at 7890 — must show Fault,
        // never imply health just because some port is listening.
        var model = NetworkPathModel.FromSnapshot(Snap(7897, true, 7890), null);
        Assert.Equal(PathStationState.Fault, model.Proxy.State);
        Assert.Equal("7890", model.Proxy.ValueText);
        Assert.Equal("无监听", model.Proxy.Note);
        Assert.Equal("7890", model.PortReadout);
    }

    [Fact]
    public void Enabled_but_port_zero_is_unknown()
    {
        var model = NetworkPathModel.FromSnapshot(Snap(null, true, 0), null);
        Assert.Equal(PathStationState.Unknown, model.Proxy.State);
        Assert.Equal("—", model.Proxy.ValueText);
        Assert.Equal("未配置代理", model.Proxy.Note);
        Assert.Equal("—", model.PortReadout);
    }

    [Fact]
    public void Proxy_off_but_listener_alive_is_ok()
    {
        var model = NetworkPathModel.FromSnapshot(Snap(7897, false, 0), null);
        Assert.Equal(PathStationState.Ok, model.Proxy.State);
        Assert.Equal("7897", model.Proxy.ValueText);
        Assert.Equal("监听中", model.Proxy.Note);
    }

    [Fact]
    public void Inspection_latency_lights_the_readout_without_any_repair()
    {
        var snapshot = Snap(7897, true, 7897) with { ProxyLatencyMs = 37.4 };
        var model = NetworkPathModel.FromSnapshot(snapshot, null);
        Assert.Equal("37", model.LatencyReadout);
        Assert.Equal("经代理延迟 ms（实测）", model.LatencyLabel);
    }

    [Fact]
    public void Postcheck_proxy_latency_wins_over_the_inspection_snapshot()
    {
        var snapshot = Snap(7897, true, 7897) with { ProxyLatencyMs = 37.4 };
        var post = new PostCheckResult(true, "None", Array.Empty<string>(),
            new PostCheckObservation(21, true, true, true, true, true, ProxyLatencyMs: 12.6));
        var model = NetworkPathModel.FromSnapshot(snapshot, post);
        Assert.Equal("13", model.LatencyReadout);
        Assert.Equal("经代理延迟 ms（实测）", model.LatencyLabel);
    }

    [Fact]
    public void Direct_only_latency_is_labelled_direct_not_proxy()
    {
        var post = new PostCheckResult(true, "None", Array.Empty<string>(),
            new PostCheckObservation(21, true, true, true, false, false, DirectLatencyMs: 58.0));
        var model = NetworkPathModel.FromSnapshot(Snap(null, false, 0), post);
        Assert.Equal("58", model.LatencyReadout);
        Assert.Equal("直连延迟 ms（实测）", model.LatencyLabel);
    }

    [Fact]
    public void Nothing_measured_stays_an_honest_dash()
    {
        var model = NetworkPathModel.FromSnapshot(Snap(7897, true, 7897), null);
        Assert.Equal("—", model.LatencyReadout);
        Assert.Equal("出口延迟 ms（未测得）", model.LatencyLabel);
        Assert.Equal("—", NetworkPathModel.Unmeasured.LatencyReadout);
    }

    [Fact]
    public void A_successful_proxy_request_lights_internet_before_any_repair()
    {
        var snapshot = Snap(7897, true, 7897) with { ProxyLatencyMs = 82.0 };
        var model = NetworkPathModel.FromSnapshot(snapshot, null);
        Assert.Equal(PathStationState.Ok, model.Internet.State);
        Assert.Equal("可达", model.Internet.ValueText);
        Assert.Equal("经代理实测", model.Internet.Note);
    }

    [Fact]
    public void Nla_internet_connectivity_lights_internet_with_its_source_labelled()
    {
        var snapshot = Snap(null, false, 0) with
        {
            Interfaces = new[]
            {
                new InterfaceSnapshot(39, "宽带连接", true, "0.0.0.0", 35, "Enabled", "Disabled",
                    "Internet", new[] { "10.137.141.144" }, Array.Empty<string>()),
            },
        };
        var model = NetworkPathModel.FromSnapshot(snapshot, null);
        Assert.Equal(PathStationState.Ok, model.Internet.State);
        Assert.Equal("系统连接剖面", model.Internet.Note);
    }

    [Fact]
    public void No_evidence_at_all_keeps_internet_unknown()
    {
        var snapshot = Snap(null, false, 0) with
        {
            Interfaces = new[]
            {
                new InterfaceSnapshot(21, "WLAN", true, "10.217.6.165", 30, "Enabled", "Enabled",
                    "LocalNetwork", new[] { "10.217.6.242" }, Array.Empty<string>()),
            },
        };
        var model = NetworkPathModel.FromSnapshot(snapshot, null);
        Assert.Equal(PathStationState.Unknown, model.Internet.State);
        Assert.Equal("未测得", model.Internet.Note);
    }

    [Fact]
    public void Postcheck_still_wins_over_snapshot_evidence()
    {
        var snapshot = Snap(7897, true, 7897) with { ProxyLatencyMs = 82.0 };
        var post = new PostCheckResult(false, "C", Array.Empty<string>(),
            new PostCheckObservation(0, false, false, false, false, false));
        var model = NetworkPathModel.FromSnapshot(snapshot, post);
        Assert.Equal(PathStationState.Fault, model.Internet.State);
        Assert.Equal("不可达", model.Internet.ValueText);
    }
}
