using Microsoft.Win32;

namespace NetScope.Maintenance;

/// <summary>
/// The registry boundary for user-visible machine settings (proxy environment variables and the
/// HKCU Internet Settings proxy values). Injected so tests never touch the real machine.
/// <para>
/// Writes deliberately do NOT broadcast WM_SETTINGCHANGE: .NET's
/// <see cref="Environment.SetEnvironmentVariable(string, string?, EnvironmentVariableTarget)"/>
/// broadcasts synchronously on the calling thread (SendMessageTimeout, HWND_BROADCAST, no
/// abort-if-hung, 1s per slow window), which froze the WPF UI for every environment action.
/// The service sends ONE batch-end broadcast instead (<c>BroadcastEnvironmentAsync</c>).
/// </para>
/// </summary>
public interface IMachineSettingsWriter
{
    /// <summary>Reads a User/Machine environment variable from the registry (expanded, like .NET).</summary>
    string? ReadEnvironmentVariable(string name, EnvironmentVariableTarget scope);

    /// <summary>Writes (or deletes, when <paramref name="value"/> is null) without broadcasting.</summary>
    void WriteEnvironmentVariable(string name, string? value, EnvironmentVariableTarget scope);

    /// <summary>Reads a value under HKCU\Software\Microsoft\Windows\CurrentVersion\Internet Settings.</summary>
    string? ReadInternetSettingsValue(string name);

    /// <summary>Writes a value under HKCU Internet Settings; throws IOException when the key is not writable.</summary>
    void WriteInternetSettingsValue(string name, string value, RegistryValueKind kind);
}

/// <summary>
/// Real registry writes that mirror .NET's environment-variable semantics exactly:
/// REG_EXPAND_SZ when the value contains '%', REG_SZ otherwise, delete-on-null, and reads
/// expand REG_EXPAND_SZ just like <c>Environment.GetEnvironmentVariable(name, User/Machine)</c>.
/// </summary>
public sealed class WindowsMachineSettingsWriter : IMachineSettingsWriter
{
    private const string InternetSettingsPath = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";
    private const string MachineEnvironmentPath = @"SYSTEM\CurrentControlSet\Control\Session Manager\Environment";

    /// <summary>.NET's rule: values containing '%' become REG_EXPAND_SZ, everything else REG_SZ.</summary>
    public static RegistryValueKind EnvironmentValueKind(string value)
        => value.Contains('%') ? RegistryValueKind.ExpandString : RegistryValueKind.String;

    public string? ReadEnvironmentVariable(string name, EnvironmentVariableTarget scope)
    {
        using var key = OpenEnvironmentKey(scope, writable: false);
        // GetValue expands REG_EXPAND_SZ by default — same as Environment.GetEnvironmentVariable.
        return key?.GetValue(name) as string;
    }

    public void WriteEnvironmentVariable(string name, string? value, EnvironmentVariableTarget scope)
    {
        using var key = OpenEnvironmentKey(scope, writable: true)
            ?? throw new IOException("环境变量注册表键不可写：" + scope);
        if (value is null)
        {
            key.DeleteValue(name, throwOnMissingValue: false);
            return;
        }
        key.SetValue(name, value, EnvironmentValueKind(value));
    }

    public string? ReadInternetSettingsValue(string name)
    {
        using var key = Registry.CurrentUser.OpenSubKey(InternetSettingsPath);
        // ProxyEnable is REG_DWORD (boxed int), ProxyServer is REG_SZ — ToString covers both.
        return key?.GetValue(name)?.ToString();
    }

    public void WriteInternetSettingsValue(string name, string value, RegistryValueKind kind)
    {
        using var key = Registry.CurrentUser.OpenSubKey(InternetSettingsPath, writable: true)
            ?? throw new IOException("HKCU Internet Settings 不可写");
        object stored = kind == RegistryValueKind.DWord
            ? int.Parse(value, System.Globalization.CultureInfo.InvariantCulture)
            : value;
        key.SetValue(name, stored, kind);
    }

    private static RegistryKey? OpenEnvironmentKey(EnvironmentVariableTarget scope, bool writable) => scope switch
    {
        EnvironmentVariableTarget.Machine => Registry.LocalMachine.OpenSubKey(MachineEnvironmentPath, writable),
        _ => Registry.CurrentUser.OpenSubKey("Environment", writable),
    };
}
