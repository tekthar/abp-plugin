using System.Text.Json;
using AbpPlugin.SampleHost;

namespace AbpPlugin.Host.Tests;

/// <summary>
/// Upgrades on every server or none, and going back: the version upgraded from is kept and can be gone back to; a new
/// version one server can't load is refused before any server switches; one a server doesn't take once others have is
/// gone back from on every server; and either way the version is held.
/// </summary>
[Collection(HostCollection.Name)]
public sealed class RolloutTests(SamplePackages packages)
{
    private const string Key = SamplePackages.Key;

    [Fact]
    public async Task An_upgrade_keeps_the_version_before_and_an_admin_goes_back_to_it()
    {
        await using SampleHost host = new(name: "web-1");
        await host.TrustAsync(packages.PublicKey);
        await host.InstalledAsync("/admin/plugins", packages.V010);
        HttpResponseMessage visit = await host.Client.PostAsync($"/api/plugins/{Key}/visit?note=kept", null);
        Assert.True(visit.IsSuccessStatusCode, await visit.Content.ReadAsStringAsync());

        SampleAdmin.PluginRow upgraded = await host.InstalledAsync($"/admin/plugins/{Key}/upgrade", packages.V020);
        Assert.Equal(("0.2.0", "0.1.0", (string?)null), (upgraded.Version, upgraded.PreviousVersion, upgraded.HeldVersion));
        Assert.Equal(["0.1.0", "0.2.0"], Packages(host));

        // Gone back: 0.1.0 runs on the same data, 0.2.0 is held, and its package goes.
        SampleAdmin.PluginRow back = await GoBackAsync(host);
        Assert.Equal(("0.1.0", (string?)null, "0.2.0", "An admin went back to 0.1.0."), (back.Version, back.PreviousVersion, back.HeldVersion, back.HeldReason));
        Assert.Equal("0.1.0", host.Running(Key));
        Assert.Equal(2, (await PingAsync(host)).GetProperty("visits").GetInt32());
        Assert.Equal(["0.1.0"], Packages(host));

        // Nothing older is kept to go back to again.
        HttpResponseMessage again = await host.Client.PostAsync($"/admin/plugins/{Key}/go-back", null);
        Assert.Equal(400, (int)again.StatusCode);
        Assert.Contains("no earlier version kept", await again.Content.ReadAsStringAsync());

        // An admin may still install the held version, which then stays.
        SampleAdmin.PluginRow retried = await host.InstalledAsync($"/admin/plugins/{Key}/upgrade", packages.V020);
        Assert.Equal(("0.2.0", "0.1.0", (string?)null), (retried.Version, retried.PreviousVersion, retried.HeldVersion));
        Assert.Equal([("0.1.0", "0.2.0", false, "done"), ("0.2.0", "0.1.0", true, "done"), ("0.1.0", "0.2.0", false, "done")],
            (await RolloutsAsync(host)).Select(r => (r.FromVersion, r.Version, r.GoingBack, r.Stage)).Reverse());
    }

    [Fact]
    public async Task A_version_one_server_cant_load_is_refused_before_any_server_switches()
    {
        await using SampleHost first = new(name: "web-1");
        await first.TrustAsync(packages.PublicKey);
        await first.InstalledAsync("/admin/plugins", packages.V010);
        await using SampleHost second = new(sameSiteAs: first, cantLoad: $"{Key}@0.2.0", name: "web-2");
        await UntilAsync(() => second.Running(Key) == "0.1.0", "the second server runs 0.1.0");

        string refused = await first.RefusedAsync($"/admin/plugins/{Key}/upgrade", packages.V020);
        Assert.Contains("0.2.0 wasn't installed, and every server stays on 0.1.0", refused);
        Assert.Contains("server 'web-2' couldn't load it: This server can't take", refused);
        Assert.Equal(("0.1.0", "0.1.0"), (first.Running(Key), second.Running(Key)));

        SampleAdmin.PluginRow row = await RowAsync(first);
        Assert.Equal(("0.1.0", "0.2.0"), (row.Version, row.HeldVersion));
        Assert.Contains("web-2", row.HeldReason);
        Assert.Equal(["0.1.0"], Packages(first));
        Assert.Equal("refused", (await RolloutsAsync(first))[0].Stage);
    }

    [Fact]
    public async Task Every_server_switches_and_goes_back_together()
    {
        await using SampleHost first = new(name: "web-1");
        await first.TrustAsync(packages.PublicKey);
        await first.InstalledAsync("/admin/plugins", packages.V010);
        await using SampleHost second = new(sameSiteAs: first, name: "web-2");
        await UntilAsync(() => second.Running(Key) == "0.1.0", "the second server runs 0.1.0");

        // When the upgrade answers, the second server has switched already: it answered the switch.
        await first.InstalledAsync($"/admin/plugins/{Key}/upgrade", packages.V020);
        Assert.Equal(("0.2.0", "0.2.0"), (first.Running(Key), second.Running(Key)));

        await GoBackAsync(first);
        Assert.Equal(("0.1.0", "0.1.0"), (first.Running(Key), second.Running(Key)));
    }

    [Fact]
    public async Task A_server_that_doesnt_switch_sends_every_server_back()
    {
        await using SampleHost host = new(name: "web-1");
        await host.TrustAsync(packages.PublicKey);
        await host.InstalledAsync("/admin/plugins", packages.V010);

        // Another server, seen lately, that loads the new version but never switches to it.
        Guid ghost = Guid.NewGuid();
        await host.ExecuteAsync("insert into plugins.plugin_servers (\"Id\", \"Name\", \"StartedAt\", \"SeenAt\") values (@id, 'web-9', now(), now())", ("id", ghost));
        using CancellationTokenSource stop = new();
        Task stand = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                await host.ExecuteAsync("update plugins.plugin_servers set \"SeenAt\" = now() where \"Id\" = @id", ("id", ghost));
                await host.ExecuteAsync("""
                    insert into plugins.plugin_rollout_answers ("RolloutId", "ServerId", "ServerName", "Stage", "At")
                    select r."Id", @id, 'web-9', 'trying', now() from plugins.plugin_rollouts r
                    where r."Stage" = 'trying' on conflict do nothing
                    """, ("id", ghost));
                await Task.Delay(300);
            }
        });

        try
        {
            string wentBack = await host.RefusedAsync($"/admin/plugins/{Key}/upgrade", packages.V020);
            Assert.Contains("0.2.0 was installed and went back to 0.1.0, on every server", wentBack);
            Assert.Contains("server 'web-9' didn't answer within 20 seconds", wentBack);
        }
        finally
        {
            await stop.CancelAsync();
            await stand;
        }

        Assert.Equal("0.1.0", host.Running(Key));
        SampleAdmin.PluginRow row = await RowAsync(host);
        Assert.Equal(("0.1.0", "0.2.0", (string?)null), (row.Version, row.HeldVersion, row.PreviousVersion));
        Assert.Equal(["0.1.0"], Packages(host));
        Assert.Equal("went-back", (await RolloutsAsync(host))[0].Stage);
        // Its manifest as recorded is the version it's back on.
        Assert.Equal(["0.1.0"], await host.QueryAsync($"select \"Version\" from plugins.plugin_manifests where \"Key\" = '{Key}'"));
    }

    private static async Task<SampleAdmin.PluginRow> GoBackAsync(SampleHost host)
    {
        HttpResponseMessage response = await host.Client.PostAsync($"/admin/plugins/{Key}/go-back", null);
        string text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"go-back answered {(int)response.StatusCode}: {text}");
        return JsonSerializer.Deserialize<SampleAdmin.PluginRow>(text, SampleHost.Json)!;
    }

    private static async Task<SampleAdmin.PluginRow> RowAsync(SampleHost host) =>
        JsonSerializer.Deserialize<List<SampleAdmin.PluginRow>>(await host.Client.GetStringAsync("/admin/plugins"), SampleHost.Json)!.Single(r => r.Key == Key);

    private static async Task<List<SampleAdmin.RolloutRow>> RolloutsAsync(SampleHost host) =>
        JsonSerializer.Deserialize<List<SampleAdmin.RolloutRow>>(await host.Client.GetStringAsync($"/admin/plugins/{Key}/rollouts"), SampleHost.Json)!;

    /// <summary>The versions whose packages the site's storage holds.</summary>
    private static List<string> Packages(SampleHost host) =>
        Directory.GetFiles(host.BlobRoot, "*.zip", SearchOption.AllDirectories)
            .Select(f => Path.GetFileName(Path.GetDirectoryName(f)!)).Order(StringComparer.Ordinal).ToList();

    private static async Task<JsonElement> PingAsync(SampleHost host)
    {
        HttpResponseMessage response = await host.Client.GetAsync($"/api/plugins/{Key}/ping");
        string text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"ping answered {(int)response.StatusCode}: {text}");
        return JsonDocument.Parse(text).RootElement;
    }

    private static async Task UntilAsync(Func<bool> condition, string what)
    {
        for (DateTime until = DateTime.UtcNow.AddSeconds(30); !condition(); await Task.Delay(250))
        {
            Assert.True(DateTime.UtcNow < until, $"Waited 30 seconds for {what}.");
        }
    }
}
