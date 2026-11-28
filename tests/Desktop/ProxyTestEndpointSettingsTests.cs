using NetScope.Desktop.Services;
using NetScope.Desktop.ViewModels;

namespace NetScope.Desktop.Tests;

/// <summary>
/// The repair page's proxy-port test endpoint is a local preference: empty keeps the built-in
/// domestic default, a custom URL must be http(s) without credentials, and saving never probes.
/// </summary>
public sealed class ProxyTestEndpointSettingsTests
{
    [Fact]
    public void Empty_endpoint_keeps_the_builtin_default_and_the_caption_names_it()
    {
        using var temp = new TempAppPaths();
        var viewModel = new SettingsViewModel(new SettingsStore(temp.Paths), new AppSettings(), _ => { });

        Assert.True(viewModel.TryBuild(out var settings, out var error));
        Assert.Null(error);
        Assert.Equal(string.Empty, settings.ProxyTestEndpoint);
        Assert.Contains(NetScope.Maintenance.ProxyPortTester.DefaultEndpoint, viewModel.ProxyTestCaption);
    }

    [Fact]
    public void A_custom_endpoint_roundtrips_through_the_settings_file()
    {
        using var temp = new TempAppPaths();
        var store = new SettingsStore(temp.Paths);
        var viewModel = new SettingsViewModel(store, new AppSettings(), _ => { });
        viewModel.ProxyTestEndpoint = "https://example.invalid/generate_204";

        viewModel.Save();

        var saved = store.Load();
        Assert.Equal("https://example.invalid/generate_204", saved.ProxyTestEndpoint);
        var reopened = new SettingsViewModel(store, saved, _ => { });
        Assert.Equal("https://example.invalid/generate_204", reopened.ProxyTestEndpoint);
    }

    [Theory]
    [InlineData("ftp://example.invalid/204")]
    [InlineData("https://user:pass@example.invalid/204")]
    [InlineData("not a url")]
    public void An_invalid_endpoint_is_rejected_without_saving(string endpoint)
    {
        using var temp = new TempAppPaths();
        var viewModel = new SettingsViewModel(new SettingsStore(temp.Paths), new AppSettings(), _ => { });
        viewModel.ProxyTestEndpoint = endpoint;

        viewModel.Save();

        Assert.Contains("代理测试端点", viewModel.StatusMessage);
        Assert.Equal(string.Empty, new SettingsStore(temp.Paths).Load().ProxyTestEndpoint);
    }
}
