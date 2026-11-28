using System.Globalization;
using Microsoft.Win32;

namespace NetScope.Maintenance;

public interface IMaintenanceExecutor
{
    Task<ActionResult> ApplyAsync(RepairAction action, CancellationToken cancellationToken);

    Task<(bool Ok, string Message)> RestoreAsync(JournalEntry entry, CancellationToken cancellationToken);

    Task BroadcastEnvironmentAsync(CancellationToken cancellationToken);
}

/// <summary>
/// The only orchestrator of machine writes in this assembly. Each action is a fixed command;
/// values are passed through quoted literals, never concatenated into an executable string.
/// Registry writes go through <see cref="IMachineSettingsWriter"/> (no per-write broadcast).
/// </summary>
public sealed class WindowsMaintenanceExecutor : IMaintenanceExecutor
{
    private readonly ICommandRunner _runner;
    private readonly IMachineSettingsWriter _writer;

    public WindowsMaintenanceExecutor(ICommandRunner? runner = null, IMachineSettingsWriter? writer = null)
    {
        _runner = runner ?? new WindowsCommandRunner();
        _writer = writer ?? new WindowsMachineSettingsWriter();
    }

    public async Task<ActionResult> ApplyAsync(RepairAction action, CancellationToken cancellationToken)
    {
        try
        {
            return action.Kind switch
            {
                "ClearProxyEnv" or "AlignProxyEnv" => SetEnvironmentVariable(action),
                "DisableSystemProxy" => DisableSystemProxy(action),
                "SetSystemProxyServer" => SetSystemProxyValue(action, "ProxyServer", action.Desired ?? ""),
                "EnableSystemProxy" => SetSystemProxyValue(action, "ProxyEnable", "1"),
                "ResetWinHttpProxy" or "SetWinHttpProxy" => await SetWinHttpAsync(action, cancellationToken).ConfigureAwait(false),
                "RaiseInterfaceMetric" => await RaiseMetricAsync(action, cancellationToken).ConfigureAwait(false),
                "FixTunPriority" => await FixTunPriorityAsync(action, cancellationToken).ConfigureAwait(false),
                "ResetInterfaceDns" => await ResetDnsAsync(action, cancellationToken).ConfigureAwait(false),
                "RemoveGhostDevice" => await RemoveDeviceAsync(action, cancellationToken).ConfigureAwait(false),
                "FlushDnsCache" => await FlushDnsAsync(action, cancellationToken).ConfigureAwait(false),
                _ => new ActionResult(action.Id, action.Title, false, action.Current, null, "未知动作类型 " + action.Kind),
            };
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or InvalidOperationException or ArgumentException or System.ComponentModel.Win32Exception)
        {
            return new ActionResult(action.Id, action.Title, false, action.Current, null,
                exception.GetType().Name + ": " + exception.Message);
        }
    }

    private ActionResult SetEnvironmentVariable(RepairAction action)
    {
        var scope = action.Parameters.TryGetValue("Scope", out var value) && value == "Machine"
            ? EnvironmentVariableTarget.Machine : EnvironmentVariableTarget.User;
        var name = action.Parameters["Name"];
        var before = _writer.ReadEnvironmentVariable(name, scope);
        var after = action.Parameters.TryGetValue("Value", out var desired) && desired.Length > 0 ? desired : null;
        _writer.WriteEnvironmentVariable(name, after, scope);
        return new ActionResult(action.Id, action.Title, true, before, after, null);
    }

    private ActionResult DisableSystemProxy(RepairAction action)
    {
        var before = Convert.ToInt32(_writer.ReadInternetSettingsValue("ProxyEnable") ?? "0",
            CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);
        _writer.WriteInternetSettingsValue("ProxyEnable", "0", RegistryValueKind.DWord);
        return new ActionResult(action.Id, action.Title, true, before, "0", null);
    }

    private ActionResult SetSystemProxyValue(RepairAction action, string name, string desired)
    {
        var before = _writer.ReadInternetSettingsValue(name) ?? "";
        _writer.WriteInternetSettingsValue(name, desired,
            name == "ProxyEnable" ? RegistryValueKind.DWord : RegistryValueKind.String);
        return new ActionResult(action.Id, action.Title, true, before, desired, null);
    }

    private async Task<ActionResult> SetWinHttpAsync(RepairAction action, CancellationToken cancellationToken)
    {
        var before = action.Current ?? "";
        var desired = action.Parameters.TryGetValue("Port", out var portText) ? portText : "0";
        var reset = action.Kind == "ResetWinHttpProxy" || desired == "0";
        var result = reset
            ? await _runner.RunAsync("netsh", new[] { "winhttp", "reset", "proxy" }, cancellationToken).ConfigureAwait(false)
            : await _runner.RunAsync("netsh", new[] { "winhttp", "set", "proxy", "127.0.0.1:" + desired }, cancellationToken).ConfigureAwait(false);
        return result.Ok
            ? new ActionResult(action.Id, action.Title, true, before, reset ? "direct" : "127.0.0.1:" + desired, null)
            : new ActionResult(action.Id, action.Title, false, before, null,
                "netsh 失败（可能需要管理员）：" + result.StandardError);
    }

    private async Task<ActionResult> RaiseMetricAsync(RepairAction action, CancellationToken cancellationToken)
    {
        var index = int.Parse(action.Parameters["Index"], CultureInfo.InvariantCulture);
        var script = "Set-NetIPInterface -InterfaceIndex " + index.ToString(CultureInfo.InvariantCulture)
            + " -AddressFamily IPv4 -InterfaceMetric " + MaintenancePlanner.HighInterfaceMetric.ToString(CultureInfo.InvariantCulture)
            + " -AutomaticMetric Disabled -ErrorAction Stop; 'OK'";
        var result = await _runner.RunPowerShellAsync(script, cancellationToken).ConfigureAwait(false);
        return result.Ok && result.StandardOutput.Contains("OK", StringComparison.Ordinal)
            ? new ActionResult(action.Id, action.Title, true, action.Current,
                MaintenancePlanner.HighInterfaceMetric.ToString(CultureInfo.InvariantCulture) + "/Disabled", null)
            : new ActionResult(action.Id, action.Title, false, action.Current, null,
                "Set-NetIPInterface 失败（通常需要管理员）：" + result.StandardError);
    }

    private async Task<ActionResult> FixTunPriorityAsync(RepairAction action, CancellationToken cancellationToken)
    {
        var index = int.Parse(action.Parameters["Index"], CultureInfo.InvariantCulture);
        var script = "Set-NetIPInterface -InterfaceIndex " + index.ToString(CultureInfo.InvariantCulture)
            + " -AddressFamily IPv4 -InterfaceMetric 1 -AutomaticMetric Disabled -ErrorAction Stop; 'OK'";
        var result = await _runner.RunPowerShellAsync(script, cancellationToken).ConfigureAwait(false);
        if (!result.Ok || !result.StandardOutput.Contains("OK", StringComparison.Ordinal))
            return new ActionResult(action.Id, action.Title, false, action.Current, null,
                "Set-NetIPInterface 失败（通常需要管理员）：" + result.StandardError);
        if (action.Parameters.TryGetValue("PreIgnore", out var preIgnore) && preIgnore == "Enabled")
        {
            var netsh = await _runner.RunAsync("netsh", new[] { "interface", "ipv4", "set", "interface",
                index.ToString(CultureInfo.InvariantCulture), "ignoredefaultroutes=disabled" }, cancellationToken).ConfigureAwait(false);
            if (!netsh.Ok)
            {
                // The metric write already landed; undo it so a failed apply never leaks an unjournaled change.
                var preMetric = int.Parse(action.Parameters["PreMetric"], CultureInfo.InvariantCulture);
                var rollback = action.Parameters["PreAuto"] == "Enabled"
                    ? "Set-NetIPInterface -InterfaceIndex " + index.ToString(CultureInfo.InvariantCulture)
                        + " -AddressFamily IPv4 -AutomaticMetric Enabled -ErrorAction Stop; 'OK'"
                    : "Set-NetIPInterface -InterfaceIndex " + index.ToString(CultureInfo.InvariantCulture)
                        + " -AddressFamily IPv4 -InterfaceMetric " + preMetric.ToString(CultureInfo.InvariantCulture)
                        + " -AutomaticMetric Disabled -ErrorAction Stop; 'OK'";
                var restored = await _runner.RunPowerShellAsync(rollback, cancellationToken).ConfigureAwait(false);
                var rollbackOk = restored.Ok && restored.StandardOutput.Contains("OK", StringComparison.Ordinal);
                return new ActionResult(action.Id, action.Title, false, action.Current, null,
                    "netsh ignoredefaultroutes 失败：" + netsh.StandardError
                    + (rollbackOk ? "；已还原度量" : "；度量还原也失败：" + restored.StandardError));
            }
        }
        return new ActionResult(action.Id, action.Title, true, action.Current, "1/Disabled/Disabled", null);
    }

    private async Task<ActionResult> ResetDnsAsync(RepairAction action, CancellationToken cancellationToken)
    {
        var index = int.Parse(action.Parameters["Index"], CultureInfo.InvariantCulture);
        var script = "Set-DnsClientServerAddress -InterfaceIndex " + index.ToString(CultureInfo.InvariantCulture)
            + " -ResetServerAddresses -ErrorAction Stop; 'OK'";
        var result = await _runner.RunPowerShellAsync(script, cancellationToken).ConfigureAwait(false);
        return result.Ok && result.StandardOutput.Contains("OK", StringComparison.Ordinal)
            ? new ActionResult(action.Id, action.Title, true, action.Parameters["PreDns"], "auto", null)
            : new ActionResult(action.Id, action.Title, false, action.Parameters["PreDns"], null,
                "Set-DnsClientServerAddress 失败：" + result.StandardError);
    }

    private async Task<ActionResult> RemoveDeviceAsync(RepairAction action, CancellationToken cancellationToken)
    {
        var id = action.Parameters["InstanceId"];
        var result = await _runner.RunAsync("pnputil", new[] { "/remove-device", id }, cancellationToken)
            .ConfigureAwait(false);
        return result.Ok
            ? new ActionResult(action.Id, action.Title, true, id, "removed", null)
            : new ActionResult(action.Id, action.Title, false, id, null, "pnputil 失败：" + result.StandardError);
    }

    private async Task<ActionResult> FlushDnsAsync(RepairAction action, CancellationToken cancellationToken)
    {
        var cleared = await _runner.RunPowerShellAsync(
            "try { Clear-DnsClientCache -ErrorAction Stop } catch {}; 'OK'", cancellationToken).ConfigureAwait(false);
        await _runner.RunAsync("ipconfig", new[] { "/flushdns" }, cancellationToken).ConfigureAwait(false);
        await _runner.RunAsync("netsh", new[] { "interface", "ip", "delete", "arpcache" }, cancellationToken).ConfigureAwait(false);
        return new ActionResult(action.Id, action.Title, cleared.Ok, "", "flushed",
            cleared.Ok ? null : "Clear-DnsClientCache 不可用，已尝试 ipconfig /flushdns");
    }

    public async Task<(bool Ok, string Message)> RestoreAsync(JournalEntry entry, CancellationToken cancellationToken)
    {
        try
        {
            switch (entry.Kind)
            {
                case "ClearProxyEnv":
                case "AlignProxyEnv":
                {
                    var scope = entry.Scope == "Machine" ? EnvironmentVariableTarget.Machine : EnvironmentVariableTarget.User;
                    _writer.WriteEnvironmentVariable(entry.Name,
                        string.IsNullOrEmpty(entry.Old) ? null : entry.Old, scope);
                    return (true, "已还原 " + entry.Scope + "\\" + entry.Name);
                }
                case "DisableSystemProxy":
                case "EnableSystemProxy":
                case "SetSystemProxyServer":
                {
                    var name = entry.Kind == "SetSystemProxyServer" ? "ProxyServer" : "ProxyEnable";
                    if (name == "ProxyEnable")
                        _writer.WriteInternetSettingsValue(name,
                            int.TryParse(entry.Old, out var old) ? old.ToString(CultureInfo.InvariantCulture) : "0",
                            RegistryValueKind.DWord);
                    else
                        _writer.WriteInternetSettingsValue(name, entry.Old ?? "", RegistryValueKind.String);
                    return (true, "已还原 " + name + "=" + entry.Old);
                }
                case "RaiseInterfaceMetric":
                {
                    var parts = (entry.Old ?? "").Split('/');
                    var index = int.Parse(entry.Extra ?? entry.Name, CultureInfo.InvariantCulture);
                    if (await RejectReusedInterfaceAsync(index, entry.Alias, cancellationToken).ConfigureAwait(false) is { } reused)
                        return (false, reused);
                    var metric = parts.Length > 0 && int.TryParse(parts[0], out var m) ? m : 0;
                    var auto = parts.Length > 1 ? parts[1] : "Enabled";
                    var script = auto == "Enabled"
                        ? "Set-NetIPInterface -InterfaceIndex " + index + " -AddressFamily IPv4 -AutomaticMetric Enabled -ErrorAction Stop; 'OK'"
                        : "Set-NetIPInterface -InterfaceIndex " + index + " -AddressFamily IPv4 -InterfaceMetric " + metric
                            + " -AutomaticMetric Disabled -ErrorAction Stop; 'OK'";
                    var result = await _runner.RunPowerShellAsync(script, cancellationToken).ConfigureAwait(false);
                    return result.Ok && result.StandardOutput.Contains("OK", StringComparison.Ordinal)
                        ? (true, "已还原 if=" + index + " 接口度量")
                        : (false, "还原接口度量失败：" + result.StandardError);
                }
                case "FixTunPriority":
                {
                    var parts = (entry.Old ?? "").Split('/');
                    var index = int.Parse(entry.Extra ?? entry.Name, CultureInfo.InvariantCulture);
                    // ifIndex is reused by Windows: a stale journal entry must never replay TUN
                    // settings (especially IgnoreDefaultRoutes) onto a physical/PPPoE adapter.
                    var identity = await ReadInterfaceIdentityAsync(index, cancellationToken).ConfigureAwait(false);
                    if (identity is null || !WindowsMaintenanceProbe.IsTun(identity.Value.Alias, identity.Value.Addrs, identity.Value.Desc))
                        return (false, "if=" + index + " 当前不是 TUN 网卡（不存在或编号已被复用），跳过还原以免误伤物理/拨号网卡");
                    var metric = parts.Length > 0 && int.TryParse(parts[0], out var m) ? m : 0;
                    var auto = parts.Length > 1 ? parts[1] : "Enabled";
                    var ignore = parts.Length > 2 ? parts[2] : "Disabled";
                    var script = auto == "Enabled"
                        ? "Set-NetIPInterface -InterfaceIndex " + index + " -AddressFamily IPv4 -AutomaticMetric Enabled -ErrorAction Stop; 'OK'"
                        : "Set-NetIPInterface -InterfaceIndex " + index + " -AddressFamily IPv4 -InterfaceMetric " + metric
                            + " -AutomaticMetric Disabled -ErrorAction Stop; 'OK'";
                    var result = await _runner.RunPowerShellAsync(script, cancellationToken).ConfigureAwait(false);
                    if (!result.Ok || !result.StandardOutput.Contains("OK", StringComparison.Ordinal))
                        return (false, "还原 TUN 度量失败：" + result.StandardError);
                    if (ignore == "Enabled")
                    {
                        var netsh = await _runner.RunAsync("netsh", new[] { "interface", "ipv4", "set", "interface",
                            index.ToString(CultureInfo.InvariantCulture), "ignoredefaultroutes=enabled" }, cancellationToken).ConfigureAwait(false);
                        if (!netsh.Ok) return (false, "还原 IgnoreDefaultRoutes 失败：" + netsh.StandardError);
                    }
                    return (true, "已还原 if=" + index + " TUN 三字段");
                }
                case "ResetInterfaceDns":
                {
                    var index = int.Parse(entry.Extra ?? entry.Name, CultureInfo.InvariantCulture);
                    if (await RejectReusedInterfaceAsync(index, entry.Alias, cancellationToken).ConfigureAwait(false) is { } reused)
                        return (false, reused);
                    var servers = (entry.Old ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries);
                    if (servers.Length == 0) return (true, "无静态 DNS 需要还原");
                    var list = string.Join(",", servers.Select(value => WindowsCommandRunner.PsQuote(value.Trim())));
                    var script = "Set-DnsClientServerAddress -InterfaceIndex " + index
                        + " -ServerAddresses @(" + list + ") -ErrorAction Stop; 'OK'";
                    var result = await _runner.RunPowerShellAsync(script, cancellationToken).ConfigureAwait(false);
                    return result.Ok ? (true, "已还原 if=" + index + " DNS") : (false, "还原 DNS 失败：" + result.StandardError);
                }
                case "ResetWinHttpProxy":
                case "SetWinHttpProxy":
                {
                    var reset = string.IsNullOrWhiteSpace(entry.Old) || entry.Old == "direct";
                    var arguments = reset
                        ? new[] { "winhttp", "reset", "proxy" }
                        : new[] { "winhttp", "set", "proxy", entry.Old!.Replace("http://", "", StringComparison.Ordinal) };
                    var result = await _runner.RunAsync("netsh", arguments, cancellationToken).ConfigureAwait(false);
                    return result.Ok ? (true, "已还原 WinHTTP") : (false, "还原 WinHTTP 失败：" + result.StandardError);
                }
                case "RemoveGhostDevice":
                    return (true, "设备 " + entry.Name + " 曾被移除；插回设备或重启会自动重新枚举（不自动恢复驱动）");
                case "FlushDnsCache":
                    return (true, "缓存刷新无需还原");
                default:
                    return (false, "未知回滚类型 " + entry.Kind);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or InvalidOperationException or ArgumentException or FormatException)
        {
            return (false, "还原失败：" + exception.Message);
        }
    }

    /// <summary>
    /// Reads the current identity of an interface index. null means "cannot verify" (missing
    /// interface or failed read) — interface-targeted restores then skip instead of guessing.
    /// </summary>
    private async Task<(string Alias, string Desc, string[] Addrs)?> ReadInterfaceIdentityAsync(
        int index, CancellationToken cancellationToken)
    {
        var idx = index.ToString(CultureInfo.InvariantCulture);
        var script = "$ErrorActionPreference='SilentlyContinue';"
            + "$i=Get-NetIPInterface -InterfaceIndex " + idx + " -AddressFamily IPv4;"
            + "if(-not $i){'MISSING';exit};"
            + "$a=@(Get-NetIPAddress -InterfaceIndex " + idx + " -AddressFamily IPv4 | Select-Object -ExpandProperty IPAddress);"
            + "$d=[string](Get-NetAdapter -ifIndex " + idx + " -ErrorAction SilentlyContinue).InterfaceDescription;"
            + "[pscustomobject]@{Alias=[string]$i.InterfaceAlias;Desc=$d;Addrs=$a}|ConvertTo-Json -Compress";
        var result = await _runner.RunPowerShellAsync(script, cancellationToken).ConfigureAwait(false);
        if (!result.Ok || string.IsNullOrWhiteSpace(result.StandardOutput)
            || result.StandardOutput.Contains("MISSING", StringComparison.Ordinal))
            return null;
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(result.StandardOutput);
            var root = document.RootElement;
            var alias = root.TryGetProperty("Alias", out var a) ? a.GetString() ?? "" : "";
            var desc = root.TryGetProperty("Desc", out var d) ? d.GetString() ?? "" : "";
            var addrs = root.TryGetProperty("Addrs", out var arr) && arr.ValueKind == System.Text.Json.JsonValueKind.Array
                ? arr.EnumerateArray().Select(item => item.GetString() ?? "").ToArray()
                : Array.Empty<string>();
            return (alias, desc, addrs);
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    /// <summary>Physical-interface restores skip when the index now belongs to a different adapter.</summary>
    private async Task<string?> RejectReusedInterfaceAsync(int index, string? recordedAlias, CancellationToken cancellationToken)
    {
        var identity = await ReadInterfaceIdentityAsync(index, cancellationToken).ConfigureAwait(false);
        if (identity is null)
            return "if=" + index + " 当前不存在，跳过还原";
        if (recordedAlias is { Length: > 0 } && identity.Value.Alias != recordedAlias)
            return "if=" + index + " 现为 " + identity.Value.Alias + "（记录时是 " + recordedAlias + "），编号已复用，跳过还原";
        return null;
    }

    public async Task BroadcastEnvironmentAsync(CancellationToken cancellationToken)
    {
        const string script = @"
$sig = '[DllImport(""user32.dll"", SetLastError = true, CharSet = CharSet.Auto)] public static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint Msg, UIntPtr wParam, string lParam, uint fuFlags, uint uTimeout, out UIntPtr lpdwResult);'
try { $t = Add-Type -MemberDefinition $sig -Name 'Win32EnvMaintenance' -Namespace 'NetScope' -PassThru -ErrorAction Stop; $r = [UIntPtr]::Zero; [void]$t::SendMessageTimeout([IntPtr]0xffff, 0x1A, [UIntPtr]::Zero, 'Environment', 2, 3000, [ref]$r); 'OK' } catch { 'SKIP' }
";
        await _runner.RunPowerShellAsync(script, cancellationToken).ConfigureAwait(false);
    }
}
