using Microsoft.Win32;
using NetScope.Maintenance;

namespace NetScope.Maintenance.Tests;

/// <summary>
/// Behaviour tests for the real maintenance subsystem. These use fake probe/executor so no test
/// ever reads or writes the machine; the machine path is verified separately by the CLI smoke run.
/// </summary>
public sealed class MaintenanceTests
{
    private static readonly DateTimeOffset FixedTime = DateTimeOffset.Parse("2026-11-15T14:00:00+08:00");

    private static MaintenanceSnapshot Snapshot(
        bool elevated = true,
        int activeEgress = 21,
        int? working = null,
        int[]? listening = null,
        ProxyLayerSnapshot[]? layers = null,
        bool systemEnabled = false,
        string systemServer = "",
        int systemPort = 0,
        InterfaceSnapshot[]? interfaces = null,
        GhostDeviceSnapshot[]? ghosts = null)
        => new(
            FixedTime, elevated, activeEgress, "WLAN", working,
            listening ?? Array.Empty<int>(),
            layers ?? Array.Empty<ProxyLayerSnapshot>(),
            systemEnabled, systemServer, systemPort,
            false, 0,
            interfaces ?? Array.Empty<InterfaceSnapshot>(),
            ghosts ?? Array.Empty<GhostDeviceSnapshot>(),
            Array.Empty<string>());

    private static InterfaceSnapshot Iface(int index, string alias, bool hasRoute,
        string connectivity, int metric, bool staleDns = false)
        => new(index, alias, hasRoute, "192.168.38.1", metric, "Enabled", "Enabled", connectivity,
            new[] { "192.168.38.238" },
            staleDns ? new[] { "119.29.29.29", "223.5.5.5" } : Array.Empty<string>());

    private static ProxyLayerSnapshot DeadEnv(string name = "HTTP_PROXY", string scope = "User", int port = 7890)
        => new(scope, name, "http://127.0.0.1:" + port, port, false);

    [Fact]
    public void Non_tun_adapter_ignoring_default_routes_is_reported_without_an_action()
    {
        // The real incident signature: PPPoE broadband adapter with IgnoreDefaultRoutes=Enabled.
        // Active egress = the same adapter so the stale-egress rule stays quiet and only the new
        // report-only finding is exercised.
        var snapshot = Snapshot(activeEgress: 39, interfaces: new[]
        {
            Iface(39, "宽带连接", true, "NoTraffic", 35) with { IgnoreDefaultRoutes = "Enabled" },
        });

        var plan = MaintenancePlanner.Build(snapshot);

        var finding = Assert.Single(plan.Findings, f => f.Code == "NON_TUN_IGNORE_ROUTES");
        Assert.Equal(FindingSeverity.Critical, finding.Severity);
        Assert.Contains("IgnoreDefaultRoutes Disabled", finding.Detail);
        Assert.DoesNotContain(plan.Actions, a => a.Target == "if=39");
    }

    [Fact]
    public void Normal_adapters_do_not_raise_the_ignore_routes_finding()
    {
        var plan = MaintenancePlanner.Build(Snapshot(interfaces: new[]
        {
            Iface(39, "宽带连接", true, "Internet", 35),
        }));

        Assert.DoesNotContain(plan.Findings, f => f.Code == "NON_TUN_IGNORE_ROUTES");
    }

    [Fact]
    public void Dead_proxy_with_no_working_port_clears_env_and_disables_system_proxy()
    {
        var snapshot = Snapshot(
            layers: new[] { DeadEnv() },
            systemEnabled: true, systemServer: "127.0.0.1:7890", systemPort: 7890);

        var plan = MaintenancePlanner.Build(snapshot);

        Assert.Contains(plan.Findings, finding => finding.Code == "DEAD_PROXY");
        Assert.Contains(plan.Findings, finding => finding.Code == "SYSTEM_PROXY_DEAD");
        Assert.Contains(plan.Actions, action => action.Kind == "ClearProxyEnv");
        Assert.Contains(plan.Actions, action => action.Kind == "DisableSystemProxy");
        Assert.Contains(plan.Actions, action => action.Kind == "FlushDnsCache");
        Assert.All(plan.Actions.Where(action => action.Kind != "FlushDnsCache"),
            action => Assert.Equal(ActionRisk.Safe, action.Risk));
    }

    [Fact]
    public void A_working_port_aligns_stale_layers_instead_of_clearing_them()
    {
        var snapshot = Snapshot(
            working: 7892, listening: new[] { 7892 },
            layers: new[] { DeadEnv() });

        var plan = MaintenancePlanner.Build(snapshot);

        var align = Assert.Single(plan.Actions, action => action.Kind == "AlignProxyEnv");
        Assert.Equal("http://127.0.0.1:7892", align.Desired);
        Assert.DoesNotContain(plan.Actions, action => action.Kind == "ClearProxyEnv");
    }

    [Fact]
    public void Stale_egress_is_raised_once_and_the_change_is_idempotent()
    {
        var first = MaintenancePlanner.Build(Snapshot(
            interfaces: new[] { Iface(18, "以太网", true, "LocalNetwork", 35) }));
        Assert.Contains(first.Findings, finding => finding.Code == "STALE_EGRESS");
        Assert.Contains(first.Actions, action => action.Kind == "RaiseInterfaceMetric");

        var second = MaintenancePlanner.Build(Snapshot(
            interfaces: new[] { Iface(18, "以太网", true, "LocalNetwork", MaintenancePlanner.HighInterfaceMetric) }));
        Assert.DoesNotContain(second.Findings, finding => finding.Code == "STALE_EGRESS");
        Assert.DoesNotContain(second.Actions, action => action.Kind == "RaiseInterfaceMetric");
    }

    [Fact]
    public void Yielded_stale_routes_suppress_route_warnings_but_still_report_static_dns()
    {
        var snapshotWithStaticDns = Snapshot(
            activeEgress: 39,
            interfaces: new[]
            {
                Iface(39, "宽带连接", true, "Internet", 25),
                Iface(21, "WLAN", true, "Unknown", 4255, staleDns: false),
                Iface(19, "以太网", true, "LocalNetwork", 4725, staleDns: true),
            });

        var planWithStaticDns = MaintenancePlanner.Build(snapshotWithStaticDns, deep: true);
        Assert.DoesNotContain(planWithStaticDns.Findings, f => f.Code == "MULTIPLE_DEFAULT_ROUTES");
        Assert.DoesNotContain(planWithStaticDns.Findings, f => f.Code == "STALE_EGRESS");
        var dnsFinding = Assert.Single(planWithStaticDns.Findings, f => f.Code == "STALE_DNS");
        Assert.Contains("以太网", dnsFinding.Title);
        Assert.Contains(planWithStaticDns.Actions, a => a.Id == "reset-dns:19" && a.Kind == "ResetInterfaceDns");

        var snapshotAfterDnsReset = Snapshot(
            activeEgress: 39,
            interfaces: new[]
            {
                Iface(39, "宽带连接", true, "Internet", 25),
                Iface(21, "WLAN", true, "Unknown", 4255, staleDns: false),
                Iface(19, "以太网", true, "LocalNetwork", 4725, staleDns: false),
            });

        var cleanPlan = MaintenancePlanner.Build(snapshotAfterDnsReset, deep: true);
        Assert.Empty(cleanPlan.Findings);
        Assert.Empty(cleanPlan.Actions);
    }

    [Fact]
    public void Machine_facts_only_treat_registry_nameserver_as_static_dns()
    {
        const string json = """
        {"Interfaces":[{"Index":39,"Alias":"宽带连接","State":"Connected","Metric":25,"Auto":"Enabled","Dhcp":"Disabled","Ignore":"Disabled","Mtu":1480},
                       {"Index":21,"Alias":"WLAN","State":"Connected","Metric":4255,"Auto":"Enabled","Dhcp":"Enabled","Ignore":"Disabled","Mtu":1500},
                       {"Index":19,"Alias":"以太网","State":"Connected","Metric":4725,"Auto":"Enabled","Dhcp":"Enabled","Ignore":"Disabled","Mtu":1500}],
         "Routes":[{"Index":39,"NextHop":"0.0.0.0"},{"Index":21,"NextHop":"10.217.6.165"},{"Index":19,"NextHop":"192.168.38.1"}],
         "Profiles":[{"Index":39,"Connectivity":"Internet"},{"Index":21,"Connectivity":"Unknown"},{"Index":19,"Connectivity":"LocalNetwork"}],
         "Addrs":[{"Index":39,"Address":"10.254.5.242"},{"Index":21,"Address":"10.217.6.242"},{"Index":19,"Address":"192.168.38.22"}],
         "Dns":[{"Index":21,"NameServer":"","Servers":["10.217.6.165"]},{"Index":19,"NameServer":"119.29.29.29, 223.5.5.5","Servers":["119.29.29.29","223.5.5.5"]}],
         "Ghosts":[],"BestRouteIndex":39,"Adapters":[],"Owners":[],"Src4":"10.254.5.242","Src5":""}
        """;
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var facts = WindowsMaintenanceProbe.MachineFacts.Parse(doc.RootElement);
        var interfaces = WindowsMaintenanceProbe.BuildInterfaces(facts, new List<string>());

        var wlan = Assert.Single(interfaces, i => i.Index == 21);
        Assert.Empty(wlan.DnsServers);

        var eth = Assert.Single(interfaces, i => i.Index == 19);
        Assert.Equal(new[] { "119.29.29.29", "223.5.5.5" }, eth.DnsServers);
    }

    [Fact]
    public void No_known_internet_egress_never_changes_any_interface_metric()
    {
        var plan = MaintenancePlanner.Build(Snapshot(
            activeEgress: 0,
            interfaces: new[] { Iface(18, "以太网", true, "LocalNetwork", 35) }));

        Assert.DoesNotContain(plan.Actions, action => action.Kind == "RaiseInterfaceMetric");
        Assert.Contains(plan.Findings, finding => finding.Code == "STALE_EGRESS");
    }

    [Fact]
    public void Risky_actions_only_appear_with_deep_and_are_never_selected_by_default()
    {
        var snapshot = Snapshot(
            ghosts: new[] { new GhostDeviceSnapshot("USB\\VID_1234", "Remote NDIS Device", "Unknown") },
            interfaces: new[] { Iface(18, "以太网", true, "LocalNetwork", 35, staleDns: true) });

        var shallow = MaintenancePlanner.Build(snapshot, deep: false);
        Assert.DoesNotContain(shallow.Actions, action => action.Risk == ActionRisk.Risky);
        Assert.Contains(shallow.Findings, finding => finding.Code == "STALE_DNS");
        Assert.Contains(shallow.Findings, finding => finding.Code == "GHOST_DEVICE");

        var deep = MaintenancePlanner.Build(snapshot, deep: true);
        var risky = deep.Actions.Where(action => action.Risk == ActionRisk.Risky).ToArray();
        Assert.Equal(2, risky.Length);
        Assert.All(risky, action => Assert.False(action.SelectedByDefault));
    }

    [Fact]
    public async Task Dry_run_never_invokes_the_executor()
    {
        var executor = new FakeExecutor();
        var service = Service(Snapshot(layers: new[] { DeadEnv() }), executor);
        var plan = await service.PlanAsync(false, CancellationToken.None);

        var report = await service.ApplyAsync(plan, null, true, CancellationToken.None);

        Assert.True(report.DryRun);
        Assert.Equal(0, report.Applied);
        Assert.Empty(executor.Applied);
        Assert.Null(report.JournalPath);
    }

    [Fact]
    public async Task Actions_requiring_elevation_are_skipped_not_faked_when_not_admin()
    {
        var executor = new FakeExecutor();
        var service = Service(Snapshot(
            elevated: false,
            interfaces: new[] { Iface(18, "以太网", true, "LocalNetwork", 35) }), executor);
        var plan = await service.PlanAsync(false, CancellationToken.None);

        var report = await service.ApplyAsync(plan, null, false, CancellationToken.None);

        Assert.DoesNotContain(executor.Applied, action => action.Kind == "RaiseInterfaceMetric");
        var skipped = Assert.Single(report.Results,
            result => result.ActionId.StartsWith("raise-metric", StringComparison.Ordinal));
        Assert.Contains("管理员", skipped.Error);
        Assert.Contains(report.Messages, message => message.Contains("管理员"));
    }

    [Fact]
    public async Task Applied_changes_are_journaled_and_restore_replays_the_oldest_values()
    {
        var executor = new FakeExecutor();
        using var temp = new TempJournal();
        var service = Service(Snapshot(
            layers: new[] { DeadEnv("HTTP_PROXY"), DeadEnv("HTTPS_PROXY") },
            systemEnabled: true, systemServer: "127.0.0.1:7890", systemPort: 7890), executor, temp.Store);
        var plan = await service.PlanAsync(false, CancellationToken.None);

        var report = await service.ApplyAsync(plan, null, false, CancellationToken.None);

        Assert.True(report.Applied > 0);
        Assert.Equal(0, report.Failed);
        Assert.NotNull(report.JournalPath);
        Assert.True(temp.Store.HasBackup);
        Assert.Equal(1, executor.Broadcasts);
        var journaled = temp.Store.Load()!.Entries.Count;

        var restore = await service.RestoreAsync(false, CancellationToken.None);
        Assert.Equal(0, restore.Failed);
        Assert.Equal(journaled, restore.Restored);
        Assert.Equal(journaled, executor.Restored.Count); // every journaled entry replayed once
        Assert.False(temp.Store.HasBackup);
    }

    [Fact]
    public void Journal_merge_keeps_the_earliest_old_value_for_the_same_target()
    {
        using var temp = new TempJournal();
        var now = FixedTime;
        temp.Store.Save(new[]
        {
            new JournalEntry("EnvVar|User|HTTP_PROXY", "ClearProxyEnv", "User", "HTTP_PROXY",
                "http://127.0.0.1:7890", null, "", now),
        });
        temp.Store.Save(new[]
        {
            new JournalEntry("EnvVar|User|HTTP_PROXY", "AlignProxyEnv", "User", "HTTP_PROXY",
                "http://127.0.0.1:7892", "http://127.0.0.1:7893", "", now.AddMinutes(1)),
        });

        var entry = Assert.Single(temp.Store.Load()!.Entries);
        Assert.Equal("http://127.0.0.1:7890", entry.Old);
    }

    [Fact]
    public async Task Proxy_off_previews_clear_and_disable_without_writing()
    {
        var executor = new FakeExecutor();
        var service = Service(Snapshot(
            working: 7890, listening: new[] { 7890 },
            layers: new[] { new ProxyLayerSnapshot("User", "HTTP_PROXY", "http://127.0.0.1:7890", 7890, true) },
            systemEnabled: true, systemServer: "127.0.0.1:7890", systemPort: 7890), executor);

        var report = await service.ProxyOffAsync(true, CancellationToken.None);

        Assert.Empty(executor.Applied);
        Assert.Contains(report.Results, result => result.Title.Contains("关闭系统代理"));
        Assert.Contains(report.Results, result => result.Title.Contains("清除"));
        Assert.True(report.DryRun);
    }

    [Fact]
    public async Task Proxy_on_refuses_when_no_port_can_serve_as_a_proxy()
    {
        var executor = new FakeExecutor();
        var service = Service(Snapshot(), executor);

        var report = await service.ProxyOnAsync(7890, false, CancellationToken.None);

        Assert.Equal(1, report.Failed);
        Assert.Empty(executor.Applied);
        Assert.Contains(report.Messages, message => message.Contains("没有任何端口"));
    }

    [Fact]
    public async Task Failed_tun_postcheck_auto_restores_metric_and_removes_journal_entry()
    {
        var executor = new FakeExecutor();
        using var temp = new TempJournal();
        var snapshot = Snapshot() with { TunInterfaces = new[] { Tun() } };
        var service = new QuickRepairService(new FakeProbe(snapshot), executor, temp.Store,
            postCheck: new FakePostCheck(new PostCheckObservation(21, true, true, true, true, false)));
        var plan = await service.PlanAsync(false, CancellationToken.None);

        var report = await service.ApplyAsync(plan, null, false, CancellationToken.None);

        Assert.NotNull(report.PostCheck);
        Assert.Equal("A/B", report.PostCheck!.CauseClass);
        Assert.Contains(executor.Restored, e => e.Kind == "FixTunPriority");
        Assert.False(temp.Store.HasBackup);
        Assert.Contains(report.Messages, m => m.Contains("自动还原"));
    }

    [Fact]
    public async Task Postcheck_retries_up_to_three_times_then_succeeds()
    {
        var executor = new FakeExecutor();
        using var temp = new TempJournal();
        var postCheck = new FakePostCheck(
            new PostCheckObservation(21, true, false, true, true, false),
            new PostCheckObservation(21, true, false, true, true, false),
            GreenObs());
        var service = new QuickRepairService(new FakeProbe(Snapshot(layers: new[] { DeadEnv() })), executor, temp.Store, postCheck);
        var plan = await service.PlanAsync(false, CancellationToken.None);

        var report = await service.ApplyAsync(plan, null, false, CancellationToken.None);

        Assert.Equal(3, postCheck.Calls);
        Assert.True(report.PostCheck!.Success);
    }

    [Fact]
    public async Task Cause_c_never_rolls_back_the_tun_metric()
    {
        var executor = new FakeExecutor();
        using var temp = new TempJournal();
        var snapshot = Snapshot() with { TunInterfaces = new[] { Tun() } };
        var service = new QuickRepairService(new FakeProbe(snapshot), executor, temp.Store,
            postCheck: new FakePostCheck(new PostCheckObservation(7, false, true, false, false, false)));
        var plan = await service.PlanAsync(false, CancellationToken.None);

        var report = await service.ApplyAsync(plan, null, false, CancellationToken.None);

        Assert.Equal("C", report.PostCheck!.CauseClass);
        Assert.DoesNotContain(executor.Restored, e => e.Kind == "FixTunPriority");
        Assert.True(temp.Store.HasBackup);
    }

    [Theory]
    [InlineData("http://127.0.0.1:7890", 7890)]
    [InlineData("127.0.0.1:10809/", 10809)]
    [InlineData("socks5://127.0.0.1:1080", 1080)]
    [InlineData("direct", 0)]
    [InlineData("", 0)]
    public void Port_parsing_handles_the_shapes_seen_on_this_machine(string value, int expected)
        => Assert.Equal(expected, WindowsMaintenanceProbe.ParsePort(value));

    [Fact]
    public void Tun_interfaces_are_identified_by_alias_address_or_wintun_description()
    {
        // 直接测静态识别逻辑：别名命中 / 198.18 地址命中 / Wintun 描述命中；物理网卡不误判。
        Assert.True(WindowsMaintenanceProbe.IsTun("Mihomo", Array.Empty<string>(), ""));
        Assert.True(WindowsMaintenanceProbe.IsTun("以太网 2", new[] { "198.18.0.1" }, ""));
        Assert.True(WindowsMaintenanceProbe.IsTun("本地连接* 9", Array.Empty<string>(), "Wintun Userspace Tunnel"));
        Assert.False(WindowsMaintenanceProbe.IsTun("WLAN", new[] { "192.168.1.5" }, "Intel Wi-Fi 6"));
        Assert.False(WindowsMaintenanceProbe.IsTun("VMware Network Adapter", new[] { "198.18.0.9" }, ""));
    }

    [Fact]
    public void Machine_facts_parse_tun_fields_and_port_owners()
    {
        const string json = """
        {"Interfaces":[{"Index":7,"Alias":"Mihomo","State":"Connected","Metric":4225,"Auto":"Enabled","Dhcp":"Disabled","Ignore":"Enabled","Mtu":9000}],
         "Routes":[{"Index":7,"NextHop":"0.0.0.0"}],"Profiles":[],"Addrs":[{"Index":7,"Address":"198.18.0.1"}],
         "Dns":[],"Ghosts":[],"BestRouteIndex":7,
         "Adapters":[{"Index":7,"Desc":"Wintun Userspace Tunnel"}],
         "Owners":[{"Port":7890,"Pid":1234,"Name":"verge-mihomo"}],
         "Src4":"192.168.1.5","Src5":"192.168.1.5"}
        """;
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var facts = WindowsMaintenanceProbe.MachineFacts.Parse(doc.RootElement);
        var iface = Assert.Single(facts.Interfaces);
        Assert.Equal("Enabled", iface.IgnoreDefaultRoutes);
        Assert.Equal(9000, iface.NlMtu);
        var owner = Assert.Single(facts.Owners);
        Assert.Equal(7890, owner.Port);
        Assert.Equal("verge-mihomo", owner.ProcessName);
        Assert.Equal("192.168.1.5", facts.SourceAddress4);
    }

    private static TunInterfaceSnapshot Tun(int index = 7, int metric = 4225, string auto = "Enabled", string ignore = "Disabled")
        => new(index, "Mihomo", metric, auto, ignore, 9000, new[] { "198.18.0.1" });

    [Fact]
    public void Tun_with_automatic_metric_gets_a_fix_action_with_three_field_backup()
    {
        var snapshot = Snapshot() with { TunInterfaces = new[] { Tun() } };
        var plan = MaintenancePlanner.Build(snapshot);
        Assert.Contains(plan.Findings, f => f.Code == "TUN_PRIORITY");
        var action = Assert.Single(plan.Actions, a => a.Kind == "FixTunPriority");
        Assert.Equal("fix-tun-priority:7", action.Id);
        Assert.Equal("4225/Enabled/Disabled", action.Current);
        Assert.Equal("1/Disabled/Disabled", action.Desired);
        Assert.True(action.RequiresElevation);
        Assert.True(action.SelectedByDefault);
        Assert.Equal("Enabled", action.Parameters["PreAuto"]);
    }

    [Fact]
    public void Tun_already_at_metric_one_with_ignore_off_gets_no_action()
    {
        var snapshot = Snapshot() with { TunInterfaces = new[] { Tun(metric: 1, auto: "Disabled") } };
        var plan = MaintenancePlanner.Build(snapshot);
        Assert.DoesNotContain(plan.Actions, a => a.Kind == "FixTunPriority");
        Assert.DoesNotContain(plan.Findings, f => f.Code == "TUN_PRIORITY");
    }

    [Fact]
    public void Tun_with_ignore_default_routes_enabled_is_fixed_even_at_metric_one()
    {
        var snapshot = Snapshot() with { TunInterfaces = new[] { Tun(metric: 1, auto: "Disabled", ignore: "Enabled") } };
        var plan = MaintenancePlanner.Build(snapshot);
        var action = Assert.Single(plan.Actions, a => a.Kind == "FixTunPriority");
        Assert.Equal("Enabled", action.Parameters["PreIgnore"]);
    }

    [Fact]
    public void Two_tuns_are_reported_as_conflict()
    {
        var snapshot = Snapshot() with { TunInterfaces = new[] { Tun(7), Tun(9) } };
        var plan = MaintenancePlanner.Build(snapshot);
        Assert.Contains(plan.Findings, f => f.Code == "MULTIPLE_TUN");
    }

    private static WindowsMaintenanceProbe.MachineFacts TunBesideWlanFacts(
        string wlanConnectivity = "Internet", int tunMetric = 4225)
        => new()
        {
            Interfaces = new[]
            {
                new WindowsMaintenanceProbe.InterfaceFact(21, "WLAN", "Connected", 35, "Enabled", "Enabled", "Disabled", 1500),
                new WindowsMaintenanceProbe.InterfaceFact(7, "Mihomo", "Connected", tunMetric, "Enabled", "Disabled", "Enabled", 9000),
            },
            Routes = new[]
            {
                new WindowsMaintenanceProbe.RouteFact(21, "192.168.1.1"),
                new WindowsMaintenanceProbe.RouteFact(7, "0.0.0.0"),
            },
            Profiles = new[]
            {
                new WindowsMaintenanceProbe.ProfileFact(21, wlanConnectivity),
                new WindowsMaintenanceProbe.ProfileFact(7, "NoInternet"),
            },
            Addrs = new[]
            {
                new WindowsMaintenanceProbe.AddressFact(21, "192.168.1.5"),
                new WindowsMaintenanceProbe.AddressFact(7, "198.18.0.1"),
            },
            Adapters = new[] { new WindowsMaintenanceProbe.AdapterFact(7, "Wintun Userspace Tunnel") },
            BestRouteIndex = 21,
        };

    [Fact]
    public void Tun_with_default_route_never_enters_physical_interfaces_or_active_egress()
    {
        var facts = TunBesideWlanFacts();

        var interfaces = WindowsMaintenanceProbe.BuildInterfaces(facts, new List<string>());

        Assert.DoesNotContain(interfaces, item => item.Index == 7);
        Assert.Contains(interfaces, item => item.Index == 21);
        Assert.Equal(21, WindowsMaintenanceProbe.PickActiveEgress(facts.BestRouteIndex, interfaces));
    }

    [Fact]
    public void Active_egress_fallback_never_anchors_on_a_tun()
    {
        var facts = TunBesideWlanFacts(wlanConnectivity: "LocalNetwork", tunMetric: 5);

        var interfaces = WindowsMaintenanceProbe.BuildInterfaces(facts, new List<string>());

        Assert.Equal(21, WindowsMaintenanceProbe.PickActiveEgress(facts.BestRouteIndex, interfaces));
    }

    [Fact]
    public void Planner_never_raises_metric_on_a_tun_holding_a_default_route()
    {
        var facts = TunBesideWlanFacts();
        var interfaces = WindowsMaintenanceProbe.BuildInterfaces(facts, new List<string>());
        var snapshot = Snapshot(
            activeEgress: WindowsMaintenanceProbe.PickActiveEgress(facts.BestRouteIndex, interfaces),
            interfaces: interfaces.ToArray()) with { TunInterfaces = new[] { Tun() } };

        var plan = MaintenancePlanner.Build(snapshot);

        Assert.DoesNotContain(plan.Actions, action => action.Kind == "RaiseInterfaceMetric");
        Assert.DoesNotContain(plan.Findings, finding => finding.Code == "STALE_EGRESS");
        Assert.Contains(plan.Actions, action => action.Kind == "FixTunPriority" && action.Id == "fix-tun-priority:7");
    }

    [Fact]
    public void Candidate_port_owned_by_non_client_process_is_named()
    {
        var snapshot = Snapshot(listening: new[] { 7890 }) with
        {
            PortOwners = new[] { new PortOwnerSnapshot(7890, 4321, "SomeUpdater") },
        };
        var plan = MaintenancePlanner.Build(snapshot);
        var finding = Assert.Single(plan.Findings, f => f.Code == "PORT_CONFLICT");
        Assert.Contains("SomeUpdater", finding.Detail);
        Assert.DoesNotContain(plan.Actions, a => a.Id.Contains("port", StringComparison.OrdinalIgnoreCase));
        Assert.Empty(plan.Actions);
    }

    [Fact]
    public void Candidate_port_owned_by_SkyCore_is_not_a_conflict()
    {
        var snapshot = Snapshot(listening: new[] { 26800 }) with
        {
            PortOwners = new[] { new PortOwnerSnapshot(26800, 2680, "SkyCore") },
        };
        var plan = MaintenancePlanner.Build(snapshot);
        Assert.DoesNotContain(plan.Findings, f => f.Code == "PORT_CONFLICT");
        Assert.Empty(plan.Actions);
    }

    [Fact]
    public void Two_proxy_clients_listening_are_named_without_action()
    {
        var snapshot = Snapshot(listening: new[] { 7890, 7892 }) with
        {
            PortOwners = new[] { new PortOwnerSnapshot(7890, 1, "verge-mihomo"), new PortOwnerSnapshot(7892, 2, "Nice加速") },
        };
        var plan = MaintenancePlanner.Build(snapshot);
        Assert.Contains(plan.Findings, f => f.Code == "PORT_CONFLICT" && f.Detail.Contains("verge-mihomo") && f.Detail.Contains("Nice加速"));
        Assert.Empty(plan.Actions);
    }

    private static RepairAction TunAction(string preIgnore = "Disabled")
        => new("fix-tun-priority:7", "修复 TUN 优先级（Mihomo）", "", ActionRisk.Elevated, "FixTunPriority",
            "if=7", "4225/Enabled/" + preIgnore, "1/Disabled/Disabled", true, true,
            new Dictionary<string, string> { ["Index"] = "7", ["PreMetric"] = "4225", ["PreAuto"] = "Enabled", ["PreIgnore"] = preIgnore });

    [Fact]
    public async Task Fix_tun_priority_sets_metric_one_and_disables_ignore_only_when_enabled()
    {
        var runner = new FakeCommandRunner();
        var executor = new WindowsMaintenanceExecutor(runner);

        var result = await executor.ApplyAsync(TunAction(preIgnore: "Enabled"), CancellationToken.None);

        Assert.True(result.Applied);
        Assert.Contains(runner.Scripts, s => s.Contains("-InterfaceMetric 1") && s.Contains("-AutomaticMetric Disabled"));
        Assert.Contains(runner.Commands, c => c.File == "netsh" && c.Args.Contains("ignoredefaultroutes=disabled"));
    }

    [Fact]
    public async Task Fix_tun_priority_skips_netsh_when_ignore_already_disabled()
    {
        var runner = new FakeCommandRunner();
        var executor = new WindowsMaintenanceExecutor(runner);

        var result = await executor.ApplyAsync(TunAction(), CancellationToken.None);

        Assert.True(result.Applied);
        Assert.DoesNotContain(runner.Commands, c => c.Args.Contains("ignoredefaultroutes=disabled"));
    }

    [Fact]
    public async Task Fix_tun_priority_rolls_back_metric_when_netsh_fails()
    {
        var runner = new FakeCommandRunner();
        runner.Results.Enqueue(new CommandResult(0, "OK", ""));
        runner.Results.Enqueue(new CommandResult(1, "", "需要管理员"));
        runner.Results.Enqueue(new CommandResult(0, "OK", ""));
        var executor = new WindowsMaintenanceExecutor(runner);

        var result = await executor.ApplyAsync(TunAction(preIgnore: "Enabled"), CancellationToken.None);

        Assert.False(result.Applied);
        Assert.Contains("netsh", result.Error);
        Assert.Contains("已还原度量", result.Error);
        Assert.Contains(runner.Scripts, s => s.Contains("-InterfaceIndex 7") && s.Contains("-AutomaticMetric Enabled"));
        Assert.Equal(2, runner.Scripts.Count);
    }

    [Fact]
    public async Task Fix_tun_priority_rolls_back_fixed_metric_when_pre_auto_was_disabled()
    {
        var runner = new FakeCommandRunner();
        runner.Results.Enqueue(new CommandResult(0, "OK", ""));
        runner.Results.Enqueue(new CommandResult(1, "", "拒绝访问"));
        runner.Results.Enqueue(new CommandResult(0, "OK", ""));
        var executor = new WindowsMaintenanceExecutor(runner);
        var action = TunAction(preIgnore: "Enabled") with
        {
            Parameters = new Dictionary<string, string>
            {
                ["Index"] = "7", ["PreMetric"] = "4225", ["PreAuto"] = "Disabled", ["PreIgnore"] = "Enabled",
            },
        };

        var result = await executor.ApplyAsync(action, CancellationToken.None);

        Assert.False(result.Applied);
        Assert.Contains(runner.Scripts, s => s.Contains("-InterfaceMetric 4225") && s.Contains("-AutomaticMetric Disabled"));
    }

    [Fact]
    public async Task Restore_tun_priority_replays_the_original_three_fields()
    {
        var runner = new FakeCommandRunner();
        runner.Results.Enqueue(new CommandResult(0, TunIdentityJson(7, "Mihomo", "Wintun Userspace Tunnel", "198.18.0.1"), ""));
        var executor = new WindowsMaintenanceExecutor(runner);
        var entry = new JournalEntry("TunPriority|7", "FixTunPriority", "", "if=7",
            "4225/Enabled/Enabled", "1/Disabled/Disabled", "7", DateTimeOffset.Now);

        var (ok, _) = await executor.RestoreAsync(entry, CancellationToken.None);

        Assert.True(ok);
        Assert.Contains(runner.Scripts, s => s.Contains("-AutomaticMetric Enabled"));
        Assert.Contains(runner.Commands, c => c.File == "netsh" && c.Args.Contains("ignoredefaultroutes=enabled"));
    }

    private static string TunIdentityJson(int index, string alias, string desc, string addr)
        => "{\"Alias\":\"" + alias + "\",\"Desc\":\"" + desc + "\",\"Addrs\":[\"" + addr + "\"]}";

    [Fact]
    public async Task Restore_tun_priority_skips_when_the_index_now_belongs_to_a_pppoe_adapter()
    {
        // The real incident: ifIndex 39 was TUN when journaled, later reused by the broadband
        // PPPoE adapter. Replaying IgnoreDefaultRoutes=Enabled onto it kills dial-up routing.
        var runner = new FakeCommandRunner();
        runner.Results.Enqueue(new CommandResult(0, TunIdentityJson(39, "宽带连接", "WAN Miniport (PPPOE)", "10.137.141.144"), ""));
        var executor = new WindowsMaintenanceExecutor(runner);
        var entry = new JournalEntry("TunPriority|39", "FixTunPriority", "", "if=39",
            "0/Disabled/Enabled", "1/Disabled/Disabled", "39", DateTimeOffset.Now);

        var (ok, message) = await executor.RestoreAsync(entry, CancellationToken.None);

        Assert.False(ok);
        Assert.Contains("不是 TUN 网卡", message);
        Assert.DoesNotContain(runner.Scripts, s => s.Contains("Set-NetIPInterface"));
        Assert.DoesNotContain(runner.Commands, c => c.File == "netsh");
    }

    [Fact]
    public async Task Restore_tun_priority_skips_when_the_interface_is_gone_or_unreadable()
    {
        var runner = new FakeCommandRunner();
        runner.Results.Enqueue(new CommandResult(0, "MISSING", ""));
        var executor = new WindowsMaintenanceExecutor(runner);
        var entry = new JournalEntry("TunPriority|40", "FixTunPriority", "", "if=40",
            "0/Disabled/Enabled", "1/Disabled/Disabled", "40", DateTimeOffset.Now);

        var (ok, message) = await executor.RestoreAsync(entry, CancellationToken.None);

        Assert.False(ok);
        Assert.Contains("跳过还原", message);
        Assert.DoesNotContain(runner.Scripts, s => s.Contains("Set-NetIPInterface"));
    }

    [Fact]
    public async Task Restore_metric_skips_when_the_recorded_alias_no_longer_matches()
    {
        var runner = new FakeCommandRunner();
        runner.Results.Enqueue(new CommandResult(0, TunIdentityJson(18, "宽带连接", "WAN Miniport (PPPOE)", "10.0.0.2"), ""));
        var executor = new WindowsMaintenanceExecutor(runner);
        var entry = new JournalEntry("InterfaceMetric|18", "RaiseInterfaceMetric", "", "if=18",
            "35/Enabled", "9000/Disabled", "18", DateTimeOffset.Now, Alias: "以太网");

        var (ok, message) = await executor.RestoreAsync(entry, CancellationToken.None);

        Assert.False(ok);
        Assert.Contains("编号已复用", message);
        Assert.DoesNotContain(runner.Scripts, s => s.Contains("Set-NetIPInterface"));
    }

    [Fact]
    public async Task Restore_metric_proceeds_when_the_alias_matches_or_was_not_recorded()
    {
        var runner = new FakeCommandRunner();
        // Each restore consumes two runner results: the identity read, then the restore script.
        runner.Results.Enqueue(new CommandResult(0, TunIdentityJson(18, "以太网", "Realtek PCIe GbE", "192.168.38.238"), ""));
        runner.Results.Enqueue(new CommandResult(0, "OK", ""));
        runner.Results.Enqueue(new CommandResult(0, TunIdentityJson(19, "WLAN", "Intel Wi-Fi 6", "10.217.6.242"), ""));
        var executor = new WindowsMaintenanceExecutor(runner);
        var withAlias = new JournalEntry("InterfaceMetric|18", "RaiseInterfaceMetric", "", "if=18",
            "35/Enabled", "9000/Disabled", "18", DateTimeOffset.Now, Alias: "以太网");
        var legacy = new JournalEntry("InterfaceMetric|19", "RaiseInterfaceMetric", "", "if=19",
            "35/Enabled", "9000/Disabled", "19", DateTimeOffset.Now);

        var (okAliased, _) = await executor.RestoreAsync(withAlias, CancellationToken.None);
        var (okLegacy, _) = await executor.RestoreAsync(legacy, CancellationToken.None);

        Assert.True(okAliased);
        Assert.True(okLegacy);
        Assert.Equal(2, runner.Scripts.Count(s => s.Contains("Set-NetIPInterface")));
    }

    [Fact]
    public async Task Flush_dns_also_clears_arp_cache()
    {
        var runner = new FakeCommandRunner();
        var executor = new WindowsMaintenanceExecutor(runner);
        var action = new RepairAction("flush-dns", "刷新 DNS / 邻居缓存", "", ActionRisk.Safe, "FlushDnsCache",
            "local", "", "", false, true, new Dictionary<string, string>());

        await executor.ApplyAsync(action, CancellationToken.None);

        Assert.Contains(runner.Commands, c => c.File == "netsh" && c.Args.SequenceEqual(new[] { "interface", "ip", "delete", "arpcache" }));
    }

    private sealed class StubHandler(System.Net.HttpStatusCode code) : HttpMessageHandler
    {
        public Uri? LastRequestUri { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            LastRequestUri = request.RequestUri;
            return Task.FromResult(new HttpResponseMessage(code));
        }
    }

    [Theory]
    [InlineData(System.Net.HttpStatusCode.OK, true)]
    [InlineData(System.Net.HttpStatusCode.NoContent, true)]
    [InlineData(System.Net.HttpStatusCode.BadGateway, false)]
    [InlineData(System.Net.HttpStatusCode.Forbidden, false)]
    public async Task Only_200_204_counts_as_a_working_proxy_and_latency_is_measured(System.Net.HttpStatusCode code, bool expected)
    {
        var result = await ProxyPortTester.TestAsync(7890, new StubHandler(code), CancellationToken.None);

        Assert.Equal(expected, result.Working);
        if (expected)
        {
            Assert.NotNull(result.LatencyMs);
            Assert.True(result.LatencyMs >= 0);
        }
        else Assert.Null(result.LatencyMs); // a failed path is honestly unmeasured, never a fake zero
    }

    [Fact]
    public async Task Proxy_test_uses_the_injected_endpoint_and_defaults_to_a_domestic_one()
    {
        var custom = new StubHandler(System.Net.HttpStatusCode.NoContent);
        await ProxyPortTester.TestAsync(7890, custom, CancellationToken.None, "https://example.test/generate_204");
        Assert.Equal(new Uri("https://example.test/generate_204"), custom.LastRequestUri);

        var fallback = new StubHandler(System.Net.HttpStatusCode.OK);
        await ProxyPortTester.TestAsync(7890, fallback, CancellationToken.None);
        Assert.Equal(new Uri(ProxyPortTester.DefaultEndpoint), fallback.LastRequestUri);
    }

    [Fact]
    public async Task Canned_machine_json_from_the_runner_wires_tun_owners_and_best_route()
    {
        // CaptureAsync 还会读注册表/环境变量并做真实 TCP/HTTP 探测，无法完全 fake；
        // 这里钉住 runner JSON → MachineFacts.Parse → TUN 识别投影这段纯接线，全链路留给 Task 10 smoke。
        const string json = """
        {"Interfaces":[{"Index":7,"Alias":"Mihomo","State":"Connected","Metric":4225,"Auto":"Enabled","Dhcp":"Disabled","Ignore":"Enabled","Mtu":9000},
                       {"Index":21,"Alias":"WLAN","State":"Connected","Metric":35,"Auto":"Enabled","Dhcp":"Enabled","Ignore":"Disabled","Mtu":1500}],
         "Routes":[{"Index":21,"NextHop":"192.168.1.1"}],
         "Profiles":[{"Index":21,"Connectivity":"Internet"}],
         "Addrs":[{"Index":7,"Address":"198.18.0.1"},{"Index":21,"Address":"192.168.1.5"}],
         "Dns":[],"Ghosts":[],"BestRouteIndex":21,
         "Adapters":[{"Index":7,"Desc":"Wintun Userspace Tunnel"}],
         "Owners":[{"Port":7890,"Pid":1234,"Name":"verge-mihomo"}],
         "Src4":"192.168.1.5","Src5":""}
        """;
        var runner = new FakeCommandRunner();
        runner.Results.Enqueue(new CommandResult(0, json, ""));

        var read = await runner.RunJsonAsync("capture", CancellationToken.None);
        using var doc = System.Text.Json.JsonDocument.Parse(read.StandardOutput);
        var facts = WindowsMaintenanceProbe.MachineFacts.Parse(doc.RootElement);

        Assert.Equal(21, facts.BestRouteIndex);
        var tun = Assert.Single(facts.Interfaces, i => i.Index == 7);
        Assert.Equal(4225, tun.Metric);
        Assert.Equal("Enabled", tun.Auto);
        Assert.Equal("Enabled", tun.IgnoreDefaultRoutes);
        Assert.Equal(9000, tun.NlMtu);
        Assert.True(WindowsMaintenanceProbe.IsTun(tun.Alias,
            facts.Addrs.Where(a => a.Index == tun.Index).Select(a => a.Address).ToArray(),
            facts.Adapters.First(a => a.Index == tun.Index).Desc));
        Assert.False(WindowsMaintenanceProbe.IsTun("WLAN",
            facts.Addrs.Where(a => a.Index == 21).Select(a => a.Address).ToArray(), ""));
        var owner = Assert.Single(facts.Owners);
        Assert.Equal(7890, owner.Port);
        Assert.Equal(1234, owner.Pid);
        Assert.Equal("verge-mihomo", owner.ProcessName);
        Assert.Equal("192.168.1.5", facts.SourceAddress4);
    }

    [Theory]
    [InlineData("http://127.0.0.1:7890", RegistryValueKind.String)]
    [InlineData("%USERPROFILE%\\bin", RegistryValueKind.ExpandString)]
    public void Environment_value_kind_follows_the_dotnet_percent_rule(string value, RegistryValueKind expected)
        => Assert.Equal(expected, WindowsMachineSettingsWriter.EnvironmentValueKind(value));

    [Fact]
    public async Task Clear_proxy_env_deletes_via_the_writer_and_keeps_the_old_value()
    {
        var writer = new FakeMachineSettingsWriter();
        writer.SeedEnv("HTTP_PROXY", EnvironmentVariableTarget.User, "http://127.0.0.1:7890");
        var executor = new WindowsMaintenanceExecutor(new FakeCommandRunner(), writer);
        var action = EnvAction("ClearProxyEnv", "User", "HTTP_PROXY", "");

        var result = await executor.ApplyAsync(action, CancellationToken.None);

        Assert.True(result.Applied);
        Assert.Equal("http://127.0.0.1:7890", result.Before);
        Assert.Null(result.After);
        var write = Assert.Single(writer.EnvWrites);
        Assert.Equal(("HTTP_PROXY", (string?)null, EnvironmentVariableTarget.User), write);
    }

    [Fact]
    public async Task Align_proxy_env_writes_the_machine_scope_value()
    {
        var writer = new FakeMachineSettingsWriter();
        var executor = new WindowsMaintenanceExecutor(new FakeCommandRunner(), writer);
        var action = EnvAction("AlignProxyEnv", "Machine", "HTTPS_PROXY", "http://127.0.0.1:7892");

        var result = await executor.ApplyAsync(action, CancellationToken.None);

        Assert.True(result.Applied);
        var write = Assert.Single(writer.EnvWrites);
        Assert.Equal(("HTTPS_PROXY", (string?)"http://127.0.0.1:7892", EnvironmentVariableTarget.Machine), write);
    }

    [Fact]
    public async Task Disable_system_proxy_reads_the_dword_and_writes_zero()
    {
        var writer = new FakeMachineSettingsWriter();
        writer.SeedInternet("ProxyEnable", "1");
        var executor = new WindowsMaintenanceExecutor(new FakeCommandRunner(), writer);
        var action = new RepairAction("DisableSystemProxy:HKCU\\ProxyEnable", "关闭系统代理", "", ActionRisk.Safe,
            "DisableSystemProxy", "HKCU\\ProxyEnable", "1", "0", false, true, new Dictionary<string, string>());

        var result = await executor.ApplyAsync(action, CancellationToken.None);

        Assert.True(result.Applied);
        Assert.Equal("1", result.Before);
        var write = Assert.Single(writer.InternetWrites);
        Assert.Equal(("ProxyEnable", "0", RegistryValueKind.DWord), write);
    }

    [Fact]
    public async Task Set_system_proxy_server_writes_a_string_value()
    {
        var writer = new FakeMachineSettingsWriter();
        writer.SeedInternet("ProxyServer", "127.0.0.1:7890");
        var executor = new WindowsMaintenanceExecutor(new FakeCommandRunner(), writer);
        var action = new RepairAction("SetSystemProxyServer:HKCU\\ProxyServer", "设置系统代理端口", "", ActionRisk.Safe,
            "SetSystemProxyServer", "HKCU\\ProxyServer", "127.0.0.1:7890", "127.0.0.1:7892", false, true,
            new Dictionary<string, string>());

        var result = await executor.ApplyAsync(action, CancellationToken.None);

        Assert.True(result.Applied);
        Assert.Equal("127.0.0.1:7890", result.Before);
        var write = Assert.Single(writer.InternetWrites);
        Assert.Equal(("ProxyServer", "127.0.0.1:7892", RegistryValueKind.String), write);
    }

    [Fact]
    public async Task Restore_env_replays_the_old_value_and_deletes_when_old_was_empty()
    {
        var writer = new FakeMachineSettingsWriter();
        var executor = new WindowsMaintenanceExecutor(new FakeCommandRunner(), writer);
        var withOld = new JournalEntry("EnvVar|User|HTTP_PROXY", "ClearProxyEnv", "User", "HTTP_PROXY",
            "http://127.0.0.1:7890", null, "", FixedTime);
        var withoutOld = new JournalEntry("EnvVar|User|HTTPS_PROXY", "AlignProxyEnv", "User", "HTTPS_PROXY",
            null, "http://127.0.0.1:7892", "", FixedTime);

        var (okOld, _) = await executor.RestoreAsync(withOld, CancellationToken.None);
        var (okEmpty, _) = await executor.RestoreAsync(withoutOld, CancellationToken.None);

        Assert.True(okOld);
        Assert.True(okEmpty);
        Assert.Equal(2, writer.EnvWrites.Count);
        Assert.Equal(("HTTP_PROXY", (string?)"http://127.0.0.1:7890", EnvironmentVariableTarget.User), writer.EnvWrites[0]);
        Assert.Equal(("HTTPS_PROXY", (string?)null, EnvironmentVariableTarget.User), writer.EnvWrites[1]);
    }

    [Fact]
    public async Task Restore_system_proxy_enable_replays_the_old_dword()
    {
        var writer = new FakeMachineSettingsWriter();
        var executor = new WindowsMaintenanceExecutor(new FakeCommandRunner(), writer);
        var entry = new JournalEntry("Registry|HKCU\\ProxyEnable", "EnableSystemProxy", "", "ProxyEnable",
            "1", "0", "", FixedTime);

        var (ok, _) = await executor.RestoreAsync(entry, CancellationToken.None);

        Assert.True(ok);
        var write = Assert.Single(writer.InternetWrites);
        Assert.Equal(("ProxyEnable", "1", RegistryValueKind.DWord), write);
    }

    private static RepairAction EnvAction(string kind, string scope, string name, string value)
        => new(kind + ":" + scope + "\\" + name, kind + " " + scope + "\\" + name, "", ActionRisk.Safe,
            kind, scope + "\\" + name, null, value.Length > 0 ? value : null, scope == "Machine", true,
            new Dictionary<string, string> { ["Scope"] = scope, ["Name"] = name, ["Value"] = value });

    [Fact]
    public async Task An_env_batch_broadcasts_exactly_once_at_the_end()
    {
        var executor = new FakeExecutor();
        using var temp = new TempJournal();
        var snapshot = Snapshot(layers: new[] { DeadEnv() }, systemEnabled: true,
            systemServer: "127.0.0.1:7890", systemPort: 7890);
        var service = Service(snapshot, executor, temp.Store);
        var plan = MaintenancePlanner.Build(snapshot);

        await service.ApplyAsync(plan, null, false, CancellationToken.None);

        Assert.Equal(1, executor.Broadcasts);
    }

    [Fact]
    public async Task A_batch_without_env_changes_never_broadcasts()
    {
        var executor = new FakeExecutor();
        var snapshot = Snapshot(interfaces: new[] { Iface(18, "以太网", true, "LocalNetwork", 35) });
        var service = Service(snapshot, executor);
        var plan = MaintenancePlanner.Build(snapshot);

        await service.ApplyAsync(plan, null, false, CancellationToken.None);

        Assert.Equal(0, executor.Broadcasts);
    }

    [Fact]
    public async Task Restoring_env_entries_broadcasts_once()
    {
        var executor = new FakeExecutor();
        using var temp = new TempJournal();
        temp.Store.Save(new[]
        {
            new JournalEntry("EnvVar|User|HTTP_PROXY", "ClearProxyEnv", "User", "HTTP_PROXY",
                "http://127.0.0.1:7890", null, "", FixedTime),
        });
        var service = Service(Snapshot(), executor, temp.Store);

        var report = await service.RestoreAsync(false, CancellationToken.None);

        Assert.Equal(1, report.Restored);
        Assert.Equal(1, executor.Broadcasts);
    }

    [Fact]
    public async Task Restoring_only_non_env_entries_never_broadcasts()
    {
        var executor = new FakeExecutor();
        using var temp = new TempJournal();
        temp.Store.Save(new[]
        {
            new JournalEntry("TunPriority|7", "FixTunPriority", "", "if=7",
                "4225/Enabled/Enabled", "1/Disabled/Disabled", "7", FixedTime),
        });
        var service = Service(Snapshot(), executor, temp.Store);

        await service.RestoreAsync(false, CancellationToken.None);

        Assert.Equal(0, executor.Broadcasts);
    }

    [Fact]
    public async Task Concurrent_saves_on_the_same_journal_merge_without_loss_or_temp_leftovers()
    {
        var path = TempJournal.NewPath();
        var a = new MaintenanceJournalStore(path);
        var b = new MaintenanceJournalStore(path);
        try
        {
            var first = new JournalEntry("EnvVar|User|HTTP_PROXY", "ClearProxyEnv", "User", "HTTP_PROXY",
                "http://old-1", null, "", FixedTime);
            var second = new JournalEntry("EnvVar|User|HTTPS_PROXY", "ClearProxyEnv", "User", "HTTPS_PROXY",
                "http://old-2", null, "", FixedTime);

            var work = Task.WhenAll(Task.Run(() => a.Save(new[] { first })), Task.Run(() => b.Save(new[] { second })));
            // A lock regression must fail the test, not hang the host forever.
            var finished = await Task.WhenAny(work, Task.Delay(TimeSpan.FromSeconds(10)));
            Assert.Same(work, finished);
            await work;

            var document = a.Load();
            Assert.NotNull(document);
            Assert.Equal(2, document!.Entries.Count);
            Assert.Empty(Directory.GetFiles(Path.GetTempPath(), Path.GetFileName(path) + ".*.tmp"));
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    private static PostCheckObservation GreenObs(int route = 21) => new(route, true, true, true, true, false);

    private static QuickRepairService Service(MaintenanceSnapshot snapshot, FakeExecutor executor,
        MaintenanceJournalStore? store = null)
        => new(new FakeProbe(snapshot), executor, store ?? new MaintenanceJournalStore(TempJournal.NewPath()),
            postCheck: new FakePostCheck(GreenObs()));

    private sealed class FakeProbe(MaintenanceSnapshot snapshot) : IMaintenanceProbe
    {
        public Task<MaintenanceSnapshot> CaptureAsync(CancellationToken cancellationToken)
            => Task.FromResult(snapshot);
    }

    private sealed class FakePostCheck(params PostCheckObservation[] observations) : IPostCheckProbe
    {
        private readonly Queue<PostCheckObservation> _queue = new(observations);
        public int Calls { get; private set; }
        public Task<PostCheckObservation> ObserveAsync(CancellationToken ct)
        { Calls++; return Task.FromResult(_queue.Count > 1 ? _queue.Dequeue() : _queue.Peek()); }
    }

    private sealed class FakeExecutor : IMaintenanceExecutor
    {
        public List<RepairAction> Applied { get; } = new();
        public List<JournalEntry> Restored { get; } = new();
        public int Broadcasts { get; private set; }

        public Task<ActionResult> ApplyAsync(RepairAction action, CancellationToken cancellationToken)
        {
            Applied.Add(action);
            return Task.FromResult(new ActionResult(action.Id, action.Title, true,
                action.Current, action.Desired, null));
        }

        public Task<(bool Ok, string Message)> RestoreAsync(JournalEntry entry, CancellationToken cancellationToken)
        {
            Restored.Add(entry);
            return Task.FromResult((true, "ok"));
        }

        public Task BroadcastEnvironmentAsync(CancellationToken cancellationToken)
        {
            Broadcasts++;
            return Task.CompletedTask;
        }
    }

    private sealed class FakeCommandRunner : ICommandRunner
    {
        public List<string> Scripts { get; } = new();
        public List<(string File, string[] Args)> Commands { get; } = new();
        public Queue<CommandResult> Results { get; } = new();

        public Task<CommandResult> RunPowerShellAsync(string script, CancellationToken ct)
        { Scripts.Add(script); return Task.FromResult(Next()); }
        public Task<CommandResult> RunAsync(string fileName, string[] arguments, CancellationToken ct)
        { Commands.Add((fileName, arguments)); return Task.FromResult(Next()); }
        public Task<CommandResult> RunJsonAsync(string script, CancellationToken ct) => RunPowerShellAsync(script, ct);
        private CommandResult Next() => Results.Count > 0 ? Results.Dequeue() : new CommandResult(0, "OK", "");
    }

    private sealed class FakeMachineSettingsWriter : IMachineSettingsWriter
    {
        private readonly Dictionary<string, string?> _env = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string?> _internet = new(StringComparer.Ordinal);

        public List<(string Name, string? Value, EnvironmentVariableTarget Scope)> EnvWrites { get; } = new();
        public List<(string Name, string Value, RegistryValueKind Kind)> InternetWrites { get; } = new();

        public void SeedEnv(string name, EnvironmentVariableTarget scope, string? value) => _env[scope + "|" + name] = value;
        public void SeedInternet(string name, string? value) => _internet[name] = value;

        public string? ReadEnvironmentVariable(string name, EnvironmentVariableTarget scope)
            => _env.TryGetValue(scope + "|" + name, out var value) ? value : null;

        public void WriteEnvironmentVariable(string name, string? value, EnvironmentVariableTarget scope)
        {
            _env[scope + "|" + name] = value;
            EnvWrites.Add((name, value, scope));
        }

        public string? ReadInternetSettingsValue(string name)
            => _internet.TryGetValue(name, out var value) ? value : null;

        public void WriteInternetSettingsValue(string name, string value, RegistryValueKind kind)
        {
            _internet[name] = value;
            InternetWrites.Add((name, value, kind));
        }
    }

    private sealed class TempJournal : IDisposable
    {
        public TempJournal() => Store = new MaintenanceJournalStore(NewPath());

        public MaintenanceJournalStore Store { get; }

        public static string NewPath() => Path.Combine(Path.GetTempPath(),
            "netscope-maintenance-test-" + Guid.NewGuid().ToString("N") + ".json");

        public void Dispose()
        {
            if (File.Exists(Store.Path)) File.Delete(Store.Path);
        }
    }
}
