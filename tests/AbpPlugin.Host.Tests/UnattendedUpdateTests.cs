using System.Text.Json;
using AbpPlugin.Hosting;
using AbpPlugin.SampleHost;
using Microsoft.Extensions.DependencyInjection;

namespace AbpPlugin.Host.Tests;

/// <summary>
/// Updates a site takes by itself (<see cref="PluginUpgradeOptions.Unattended"/>): a countersigned version, or one signed
/// with one of the server's release keys, that asks for nothing more is taken as an admin's upgrade is; one that is
/// neither (its publisher's key alone, even one that is a release key elsewhere), adds to its manifest, registers a job
/// or a migration, or is held waits for an admin, before any rollout starts, the plugin stays on its version, and the
/// version isn't held for it. A package of another version than the one decided on is refused.
/// </summary>
[Collection(HostCollection.Name)]
public sealed class UnattendedUpdateTests(SamplePackages packages)
{
    private static readonly string Unattended = $"/admin/plugins/{SamplePackages.Key}/upgrade?unattended=true";

    [Fact]
    public async Task A_countersigned_version_that_asks_for_nothing_more_is_taken()
    {
        await using SampleHost host = new(packages.RootKey);
        await host.InstalledAsync("/admin/plugins", packages.Countersigned010);

        SampleAdmin.PluginRow updated = await host.InstalledAsync(Unattended, packages.NewKey020);

        Assert.Equal(("0.2.0", "Enabled", PluginSignatureKinds.Marketplace, "0.1.0", null), (updated.Version, updated.State, updated.SignatureKind, updated.PreviousVersion, updated.HeldVersion));
        Assert.Equal("0.2.0", host.Running(SamplePackages.Key));
    }

    [Fact]
    public async Task A_version_signed_with_one_of_the_servers_release_keys_is_taken()
    {
        await using SampleHost host = new(packages.RootKey, releaseKey: packages.ReleaseKey);
        await host.InstalledAsync("/admin/plugins", packages.Release010);

        SampleAdmin.PluginRow updated = await host.InstalledAsync($"{Unattended}&expected=0.2.0", packages.Release020);

        Assert.Equal(("0.2.0", "Enabled", PluginSignatureKinds.Release, "0.1.0", null), (updated.Version, updated.State, updated.SignatureKind, updated.PreviousVersion, updated.HeldVersion));
        Assert.Equal("0.2.0", host.Running(SamplePackages.Key));
    }

    [Fact]
    public async Task The_same_key_trusted_only_as_a_publisher_waits_for_an_admin()
    {
        // The server names its release keys; the key itself doesn't make it one.
        await using SampleHost host = new(packages.RootKey);
        await host.TrustAsync(packages.ReleaseKey);
        await host.InstalledAsync("/admin/plugins", packages.Release010);

        string waits = await host.RefusedAsync(Unattended, packages.Release020);

        Assert.Contains("waits for an admin: it isn't countersigned by an authority the site trusts, nor signed with one of the server's release keys", waits);
        await AssertStaysAsync(host);
    }

    [Fact]
    public async Task A_version_only_its_publisher_signed_waits_for_an_admin()
    {
        await using SampleHost host = new(packages.RootKey);
        await host.TrustAsync(packages.PublicKey);
        await host.InstalledAsync("/admin/plugins", packages.V010);

        string waits = await host.RefusedAsync(Unattended, packages.V020);

        Assert.Contains("waits for an admin: it isn't countersigned", waits);
        await AssertStaysAsync(host);

        // An admin takes it.
        SampleAdmin.PluginRow upgraded = await host.InstalledAsync($"/admin/plugins/{SamplePackages.Key}/upgrade", packages.V020);
        Assert.Equal("0.2.0", upgraded.Version);
    }

    [Fact]
    public async Task A_version_whose_manifest_asks_for_more_waits_before_any_server_tries_it()
    {
        await using SampleHost host = new(packages.RootKey);
        await host.InstalledAsync("/admin/plugins", packages.Countersigned010);

        string waits = await host.RefusedAsync(Unattended, packages.Asks020);

        Assert.Contains("waits for an admin: it adds acme.widgets@1.", waits);
        await AssertStaysAsync(host);
        Assert.Empty(await RolloutsAsync(host)); // refused before a rollout began
    }

    [Fact]
    public async Task A_version_that_adds_a_job_and_a_migration_waits_before_any_server_tries_it()
    {
        await using SampleHost host = new(packages.RootKey);
        await host.InstalledAsync("/admin/plugins", packages.Countersigned010);

        string waits = await host.RefusedAsync(Unattended, packages.More030);

        Assert.Contains("it changes its tables (adds migrations)", waits);
        Assert.Contains("it adds the recurring job AbpPlugin.Sample.SampleTidy (0 3 * * *)", waits);
        await AssertStaysAsync(host);
        Assert.Empty(await RolloutsAsync(host)); // read on this server before any rollout began
        // Its table wasn't changed: the column 0.3.0's migration adds isn't there.
        const string When = "select column_name from information_schema.columns where table_schema = 'plg_acme__abp_sample' and table_name = 'visits' and column_name = 'When'";
        Assert.Empty(await host.QueryAsync(When));

        // An admin takes it, migration and all.
        SampleAdmin.PluginRow upgraded = await host.InstalledAsync($"/admin/plugins/{SamplePackages.Key}/upgrade", packages.More030);
        Assert.Equal("0.3.0", upgraded.Version);
        Assert.Single(await host.QueryAsync(When));
    }

    [Fact]
    public async Task A_held_version_waits_for_an_admin()
    {
        await using SampleHost host = new(packages.RootKey);
        await host.InstalledAsync("/admin/plugins", packages.Countersigned010);
        await host.InstalledAsync($"/admin/plugins/{SamplePackages.Key}/upgrade", packages.NewKey020);
        HttpResponseMessage back = await host.Client.PostAsync($"/admin/plugins/{SamplePackages.Key}/go-back", null);
        Assert.True(back.IsSuccessStatusCode, await back.Content.ReadAsStringAsync());

        string waits = await host.RefusedAsync(Unattended, packages.NewKey020);

        Assert.Contains("waits for an admin: it's held:", waits);
        Assert.Equal("0.1.0", host.Running(SamplePackages.Key));
    }

    [Fact]
    public async Task A_package_of_another_version_than_expected_is_refused()
    {
        await using SampleHost host = new(packages.RootKey);
        await host.InstalledAsync("/admin/plugins", packages.Countersigned010);

        string refused = await host.RefusedAsync($"{Unattended}&expected=0.2.1", packages.NewKey020);

        Assert.Contains("is 'acme.abp-sample' 0.2.0, not 0.2.1", refused);
        await AssertStaysAsync(host);
    }

    /// <summary>Still on 0.1.0, running it, with nothing held.</summary>
    private static async Task AssertStaysAsync(SampleHost host)
    {
        HttpResponseMessage list = await host.Client.GetAsync("/admin/plugins");
        SampleAdmin.PluginRow row = Assert.Single(JsonSerializer.Deserialize<List<SampleAdmin.PluginRow>>(await list.Content.ReadAsStringAsync(), SampleHost.Json)!);
        Assert.Equal(("0.1.0", "Enabled", null), (row.Version, row.State, row.HeldVersion));
        Assert.Equal("0.1.0", host.Running(SamplePackages.Key));
    }

    private static async Task<List<JsonElement>> RolloutsAsync(SampleHost host)
    {
        HttpResponseMessage response = await host.Client.GetAsync($"/admin/plugins/{SamplePackages.Key}/rollouts");
        return JsonSerializer.Deserialize<List<JsonElement>>(await response.Content.ReadAsStringAsync(), SampleHost.Json)!;
    }
}
