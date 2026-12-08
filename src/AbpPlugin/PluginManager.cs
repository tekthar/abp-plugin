using System.Collections.Concurrent;
using System.IO.Compression;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using AbpPlugin;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Uow;
using AbpPlugin.Packaging;

namespace AbpPlugin.Hosting;

/// <summary>
/// Moves plugins through their lifecycle: install, enable, disable, upgrade, go back, uninstall.
/// One operation at a time; state is persisted so every node (and every restart) agrees. An upgrade and going back
/// move every server or none (<see cref="PluginRollout"/>).
/// </summary>
public sealed class PluginManager(
    PluginRuntime runtime,
    PluginJobScheduler scheduler,
    PluginPackages packages,
    PluginTrust trust,
    IServiceProvider hostServices,
    IServiceScopeFactory scopes,
    IConfiguration configuration,
    IOptions<PluginHostOptions> options,
    IOptions<AbpCluster.AbpClusterOptions> cluster,
    IEnumerable<IPluginInstallCheck> installChecks,
    IOptions<PluginHostServiceOptions> hostServiceOptions,
    IPluginChanges changes,
    PluginDevelopment development,
    PluginRolloutStore rollouts,
    PluginServerIdentity self,
    ILogger<PluginManager> logger) : ISingletonDependency
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    private string ConnectionString => configuration.GetConnectionString("Default")
        ?? throw new InvalidOperationException("ConnectionStrings:Default is not configured.");

    public bool SafeMode => options.Value.SafeMode;

    /// <summary>A plugin safe mode keeps from loading: any but a system plugin.</summary>
    public bool HeldBack(bool isSystem) => options.Value.SafeMode && !isSystem;

    private static PluginException InSafeMode(string key, string what) =>
        new($"The site started in safe mode: only its system plugins load. '{key}' can be disabled or uninstalled; to {what} it, start the site without safe mode" +
            (PluginHostProfile.Current.SafeModeSetting is { } setting ? $" ({setting})." : "."));

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        // Servers starting together install the image's system plugins one at a time: the next finds them in
        // the table, rather than both finding none and both adding the row.
        await using IAsyncDisposable held = await AbpCluster.ClusterLocks.TakeAsync(ConnectionString, LockKey("system-plugins"), cancellationToken);
        // And the rollouts' turn: a rollout and this start don't write the plugins' rows at once. A server starting isn't
        // waited for by a rollout (it says it's there once it has started), so it waits for one under way to end.
        await using IAsyncDisposable turn = await TakeRolloutTurnAsync(cancellationToken);
        // A system plugin whose folder isn't signed with a release key isn't installed, upgraded or loaded.
        Dictionary<string, string> refused = new(StringComparer.Ordinal);
        foreach (string folder in options.Value.SystemPluginFolders.Where(Directory.Exists))
        {
            string? key = null;
            try
            {
                PluginManifest manifest = PluginManifest.Load(folder);
                key = manifest.Key;
                PluginSignatureCheck check = await trust.CheckAsync(folder, cancellationToken);
                if (!trust.MayLoadSystem(check))
                {
                    throw new PluginException(PluginTrust.NotRelease(manifest.Key));
                }

                PluginInstallation? existing = await FindAsync(manifest.Key, cancellationToken);
                if (existing is null)
                {
                    logger.LogInformation("Installing system plugin {Key} {Version}", manifest.Key, manifest.Version);
                    await InstallAsync(folder, fromImage: true, cancellationToken);
                }
                else if (SemanticVersion.Parse(manifest.Version) > SemanticVersion.Parse(existing.Version))
                {
                    logger.LogInformation("Upgrading system plugin {Key} {From} -> {To}", manifest.Key, existing.Version, manifest.Version);
                    await UpgradeAsync(manifest.Key, folder, fromImage: true, cancellationToken);
                }
                else if (manifest.Version == existing.Version && Fingerprint(folder) != Fingerprint(existing.InstallPath))
                {
                    // Same version, different package (a rebuild, or a fix shipped without a version bump): nothing of it is
                    // loaded yet at startup, so the stored copy is simply replaced before the plugin starts.
                    logger.LogInformation("Refreshing system plugin {Key} {Version}: its package changed", manifest.Key, manifest.Version);
                    existing.InstallPath = CopyToStore(folder, manifest);
                    existing.Name = manifest.Name;
                    existing.Signed(check);
                    await SaveAsync(existing, isNew: false, cancellationToken, installedFrom: existing.InstallPath);
                }
                else if (existing.SignerKeyId != check.KeyId || existing.SignatureKind != check.Kind)
                {
                    existing.Signed(check);
                    await SaveAsync(existing, isNew: false, cancellationToken);
                }
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "System plugin in {Folder} could not be installed", folder);
                if (key is not null)
                {
                    refused[key] = ex.Message;
                }
            }
        }

        await RecordManifestsAsync(cancellationToken);
        foreach (PluginInstallation row in await ListAsync(cancellationToken))
        {
            // A site's own plugin from before app IDs: only the application's own were renamed, so it keeps its key.
            if (!AppIds.IsAppId(row.Key))
            {
                logger.LogWarning("Plugin '{Key}' is known by a key that isn't an app ID: it loads and upgrades under that key as before. A version under an app ID would be another plugin.", row.Key);
            }

            if (HeldBack(row.IsSystem))
            {
                logger.LogWarning("Safe mode: plugin {Key} {Version} isn't loaded", row.Key, row.Version);
                continue;
            }

            if (row.IsSystem && refused.TryGetValue(row.Key, out string? why))
            {
                row.State = PluginState.Failed;
                row.LastError = why;
                await SaveAsync(row, isNew: false, cancellationToken);
                continue;
            }

            // System plugins that failed last time get another try on every start.
            if ((row.State == PluginState.Enabled || (row.IsSystem && row.State == PluginState.Failed)) && !runtime.IsEnabled(row.Key))
            {
                try
                {
                    await EnableHereAsync(row.Key, cancellationToken);
                }
                catch (PluginHeldException ex)
                {
                    logger.LogError("Plugin {Key} isn't loaded: {Why}", row.Key, ex.Message);
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Plugin {Key} failed to start", row.Key);
                }
            }
        }

        // Ready: from now on an upgrade waits for this server's answer too.
        await rollouts.BeatAsync(cancellationToken);
    }

    public async Task StopAllAsync()
    {
        foreach (LoadedPlugin plugin in runtime.Enabled)
        {
            runtime.Deactivate(plugin);
            await plugin.DisposeAsync();
        }
    }

    public async Task<List<PluginInstallation>> ListAsync(CancellationToken cancellationToken = default)
    {
        await using AsyncServiceScope scope = scopes.CreateAsyncScope();
        IPluginsDbContext db = scope.ServiceProvider.GetRequiredService<IPluginsDbContext>();
        return await db.Plugins.AsNoTracking().OrderBy(p => p.Key).ToListAsync(cancellationToken);
    }

    public async Task<PluginInstallation?> FindAsync(string key, CancellationToken cancellationToken = default)
    {
        await using AsyncServiceScope scope = scopes.CreateAsyncScope();
        IPluginsDbContext db = scope.ServiceProvider.GetRequiredService<IPluginsDbContext>();
        return await db.Plugins.AsNoTracking().FirstOrDefaultAsync(p => p.Key == key, cancellationToken);
    }

    /// <summary>
    /// Installs a plugin from a folder or package. One an admin installs is stored as a package, so every node
    /// can load it; a system plugin (<paramref name="fromImage"/>) comes from the image on each node instead.
    /// </summary>
    public async Task<PluginInstallation> InstallAsync(string sourcePath, bool fromImage = false, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        string? unpacked = null;
        try
        {
            string source = PrepareSource(sourcePath);
            unpacked = source == sourcePath ? null : source;
            PluginManifest manifest = PluginManifest.Load(source);
            if (PluginKeys.Former.TryGetValue(manifest.Key, out string? appId))
            {
                throw new PluginBuiltBeforeException(manifest.Key, appId);
            }

            if (!AppIds.IsAppId(manifest.Key))
            {
                throw new PluginException(PluginKeys.NotAnAppId(manifest.Key));
            }

            CheckRequirements(manifest);
            CheckSettings(manifest);
            EnsureFits(source, manifest);
            if (HeldBack(manifest.IsSystem))
            {
                throw InSafeMode(manifest.Key, "install");
            }

            if (await FindAsync(manifest.Key, cancellationToken) is not null)
            {
                throw new PluginException($"Plugin '{manifest.Key}' is already installed. Upgrade it instead.");
            }

            // Signed by a key the site trusts; a system plugin from the image was checked as the server started.
            PluginSignatureCheck check = await trust.CheckAsync(source, cancellationToken);
            if (!fromImage)
            {
                await trust.EnsureMayInstallAsync(manifest, check, null, cancellationToken);
            }

            string folder = CopyToStore(source, manifest);
            PluginInstallation row = new(Guid.NewGuid(), manifest.Key, manifest.Name, manifest.Version, manifest.IsSystem, folder);
            row.Signed(check);
            if (!fromImage)
            {
                (row.PackageHash, row.PackageBlob) = await packages.StoreAsync(folder, manifest, cancellationToken);
                await PluginPackages.MarkAsync(folder, row.PackageHash, cancellationToken);
            }

            await SaveAsync(row, isNew: true, cancellationToken, installedFrom: folder);

            LoadedPlugin? plugin = null;
            try
            {
                plugin = Load(manifest, folder);
                await PrepareAsync(plugin, runSeeders: true, cancellationToken);
                runtime.Activate(plugin);
                row.State = PluginState.Enabled;
                row.LastError = null;
            }
            catch (Exception ex)
            {
                if (plugin is not null)
                {
                    await ReleaseAsync(plugin);
                }

                row.State = PluginState.Failed;
                row.LastError = ex.Message;
                logger.LogError(ex, "Plugin {Key} failed to install", manifest.Key);
            }

            await SaveAsync(row, isNew: false, cancellationToken);
            changes.Notify();
            return row;
        }
        finally
        {
            // A zip given by path was unpacked to a temporary folder; the store has its own copy now.
            DeleteQuietly(unpacked);
            _gate.Release();
        }
    }

    /// <summary>Loads a plugin again and marks it enabled, in the rollouts' turn (no rollout runs meanwhile).</summary>
    public async Task<PluginInstallation> EnableAsync(string key, CancellationToken cancellationToken = default)
    {
        await using IAsyncDisposable turn = await TakeRolloutTurnAsync(cancellationToken);
        return await EnableHereAsync(key, cancellationToken);
    }

    /// <summary>Enables a plugin, its caller holding the rollouts' turn.</summary>
    private async Task<PluginInstallation> EnableHereAsync(string key, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            PluginInstallation row = await FindAsync(key, cancellationToken) ?? throw new PluginException($"Plugin '{key}' is not installed.");
            if (HeldBack(row.IsSystem))
            {
                throw InSafeMode(key, "enable");
            }

            if (!runtime.IsEnabled(key))
            {
                // Its settings' keys against the plugins enabled since it was turned off.
                CheckSettings(PluginManifest.Load(await LocalFolderAsync(row, cancellationToken)));
                runtime.Activate(await LoadPreparedAsync(row, cancellationToken));
            }

            row.State = PluginState.Enabled;
            row.LastError = null;
            await SaveAsync(row, isNew: false, cancellationToken);
            changes.Notify();
            return row;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Stops and unloads a plugin and marks it disabled, in the rollouts' turn (no rollout runs meanwhile).</summary>
    public async Task<PluginInstallation> DisableAsync(string key, CancellationToken cancellationToken = default)
    {
        await using IAsyncDisposable turn = await TakeRolloutTurnAsync(cancellationToken);
        return await DisableHereAsync(key, cancellationToken);
    }

    /// <summary>Disables a plugin, its caller holding the rollouts' turn.</summary>
    private async Task<PluginInstallation> DisableHereAsync(string key, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            PluginInstallation row = await FindAsync(key, cancellationToken) ?? throw new PluginException($"Plugin '{key}' is not installed.");
            if (runtime.Find(key) is { } plugin)
            {
                runtime.Deactivate(plugin);
                await ReleaseAsync(plugin);
            }

            row.State = PluginState.Disabled;
            await SaveAsync(row, isNew: false, cancellationToken);
            changes.Notify();
            return row;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Upgrades an installed plugin to a newer version, on every server or none: each server first loads the new version
    /// and lets it go again; once all can, this one migrates and switches, then the others switch; when one can't, every
    /// server stays on, or goes back to, the version before, and the new one is held (<see cref="PluginInstallation.HeldVersion"/>).
    /// The version upgraded from is kept, to go back to (<see cref="GoBackAsync"/>), until the next upgrade succeeds.
    /// Callers in flight finish on the old version; new calls go to the new one. A disabled plugin stays disabled, its
    /// files and schema upgraded.
    /// </summary>
    public Task<PluginInstallation> UpgradeAsync(string key, string sourcePath, bool fromImage = false, CancellationToken cancellationToken = default) =>
        UpgradeAsync(key, sourcePath, fromImage, PluginUpgradeOptions.ByAdmin, cancellationToken);

    /// <summary>
    /// Upgrades as <see cref="UpgradeAsync(string, string, bool, CancellationToken)"/> does, as <paramref name="options"/>
    /// say: a package of another version than <see cref="PluginUpgradeOptions.ExpectedVersion"/> is refused. An unattended
    /// upgrade (<see cref="PluginUpgradeOptions.Unattended"/>), an update the site takes by itself, throws
    /// <see cref="PluginUpdateWaitsException"/> when the version is held or asks for more than the installed one: what its
    /// signature and manifest show, then what its code registers, read on this server before the package is stored. No
    /// other server tries it then, and it isn't held.
    /// </summary>
    public Task<PluginInstallation> UpgradeAsync(string key, string sourcePath, PluginUpgradeOptions options, CancellationToken cancellationToken = default) =>
        UpgradeAsync(key, sourcePath, fromImage: false, options, cancellationToken);

    private async Task<PluginInstallation> UpgradeAsync(string key, string sourcePath, bool fromImage, PluginUpgradeOptions options, CancellationToken cancellationToken)
    {
        // One rollout at a time on the site, taken before this server's gate: a server waiting its turn still answers the
        // rollout under way. A system plugin from the image is upgraded as its server starts, under the start's lock.
        await using IAsyncDisposable? turn = fromImage ? null : await TakeRolloutTurnAsync(cancellationToken);
        await _gate.WaitAsync(cancellationToken);
        string? unpacked = null;
        try
        {
            PluginInstallation row = await FindAsync(key, cancellationToken) ?? throw new PluginException($"Plugin '{key}' is not installed.");
            if (HeldBack(row.IsSystem))
            {
                throw InSafeMode(key, "upgrade");
            }

            string source = PrepareSource(sourcePath);
            unpacked = source == sourcePath ? null : source;
            PluginManifest manifest = PluginManifest.Load(source);
            if (manifest.Key != key)
            {
                throw PluginKeys.Current(manifest.Key) == key ? new PluginBuiltBeforeException(manifest.Key, key)
                    : new PluginException($"Package is plugin '{manifest.Key}', not '{key}'.");
            }

            // A Development server takes the installed version again, a rebuild of it; otherwise it must be newer,
            // unless its package is gone from storage (a database moved without the site's storage): the same version's
            // package puts it back, checked as any upgrade is.
            int order = SemanticVersion.Parse(manifest.Version).CompareTo(SemanticVersion.Parse(row.Version));
            bool rebuild = order == 0 && !fromImage && development.SameVersionUpgrades;
            bool restore = order == 0 && !fromImage && !rebuild && await packages.MissingAsync(row, cancellationToken);
            rebuild |= restore;
            if (order < 0 || (order == 0 && !rebuild))
            {
                throw new PluginException($"Version {manifest.Version} is not newer than installed {row.Version}.");
            }

            CheckRequirements(manifest);
            CheckSettings(manifest);
            EnsureFits(source, manifest);
            PluginSignatureCheck check = await trust.CheckAsync(source, cancellationToken);
            if (!fromImage)
            {
                await trust.EnsureMayInstallAsync(manifest, check, row, cancellationToken);
            }

            if (options.ExpectedVersion is { } expected && SemanticVersion.Parse(expected).CompareTo(SemanticVersion.Parse(manifest.Version)) != 0)
            {
                throw new PluginException($"The package is '{key}' {manifest.Version}, not {expected}.");
            }

            if (options.Unattended)
            {
                await EnsureAsksNothingMoreAsync(row, manifest, check, rebuild, cancellationToken);
            }

            if (!fromImage && !rebuild)
            {
                string stored = CopyToStore(source, manifest);
                if (options.Unattended)
                {
                    await EnsureRegistersNothingMoreAsync(row, manifest, stored);
                    // Which rule let it in, for the host's audit too: the row it gets back keeps the signature's kind and keys.
                    logger.LogInformation("Plugin {Key}: {To} is taken by itself, {Rule}", key, manifest.Version,
                        check.Kind == PluginSignatureKinds.Release ? $"signed with release key {check.KeyId}" : $"countersigned by root {check.RootKeyId} for {check.Listing} {check.ListingVersion}");
                }

                (string hash, string blob) = await packages.StoreAsync(stored, manifest, cancellationToken);
                await PluginPackages.MarkAsync(stored, hash, cancellationToken);
                return await RollOutAsync(row, new RolloutTarget(manifest, stored, hash, blob, check), goingBack: false, reason: null);
            }

            string folder = CopyToStore(source, manifest, fresh: rebuild);
            (string? Hash, string? Blob) package = (null, null);
            if (!fromImage)
            {
                package = await packages.StoreAsync(folder, manifest, cancellationToken);
                await PluginPackages.MarkAsync(folder, package.Hash!, cancellationToken);
            }

            LoadedPlugin next = Load(manifest, folder);
            try
            {
                await PrepareAsync(next, runSeeders: true, cancellationToken);
            }
            catch
            {
                await ReleaseAsync(next);
                throw;
            }

            LoadedPlugin? previous = runtime.Find(key);
            if (previous is not null)
            {
                runtime.Activate(next); // replaces the previous version in one step
                await ReleaseAsync(previous);
            }
            else if (row.State == PluginState.Failed || (restore && row.State == PluginState.Enabled))
            {
                // Meant to run and couldn't (a package that didn't fit, wasn't the one installed, or was gone from
                // storage): the version that fits runs, here now and on the other servers as they reconcile.
                runtime.Activate(next);
                row.State = PluginState.Enabled;
            }
            else
            {
                await ReleaseAsync(next); // was disabled: files and schema upgraded, stays disabled
            }

            string? replaced = row.PackageBlob;
            // The image's version comes after any kept from an upgrade by package: that one is no longer the one before.
            string? dropped = fromImage ? row.PreviousPackageBlob : null;
            if (fromImage)
            {
                (row.PreviousVersion, row.PreviousPackageHash, row.PreviousPackageBlob, row.UpgradeMigrated) = (null, null, null, false);
            }

            row.Version = manifest.Version;
            row.Name = manifest.Name;
            row.InstallPath = folder;
            (row.PackageHash, row.PackageBlob) = package;
            row.Signed(check);
            row.LastError = null;
            await SaveAsync(row, isNew: false, cancellationToken, installedFrom: folder);
            changes.Notify();
            if (replaced is not null && replaced != row.PackageBlob)
            {
                await packages.DeleteAsync(replaced, cancellationToken);
            }

            await packages.DeleteAsync(dropped, cancellationToken);
            return row;
        }
        finally
        {
            // A zip given by path was unpacked to a temporary folder; the store has its own copy now.
            DeleteQuietly(unpacked);
            _gate.Release();
        }
    }

    /// <summary>
    /// Goes back to the version the plugin was upgraded from, on every server or none, and holds the version gone back
    /// from, so it isn't taken by itself again (an admin may still install it). The plugin's data stays as it is: when
    /// the installed version migrated its tables as it came in, going back is refused unless <paramref name="evenIfMigrated"/>,
    /// the admin's word, on the publisher's, that the version before runs on them. Allowed in safe mode, where it changes
    /// the table only, so a site a new version broke can go back before it starts normally.
    /// </summary>
    /// <param name="reason">Why, for people, recorded as the held version's reason; by default that an admin went back.</param>
    public async Task<PluginInstallation> GoBackAsync(string key, bool evenIfMigrated = false, string? reason = null, CancellationToken cancellationToken = default)
    {
        await using IAsyncDisposable turn = await TakeRolloutTurnAsync(cancellationToken);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            PluginInstallation row = await FindAsync(key, cancellationToken) ?? throw new PluginException($"Plugin '{key}' is not installed.");
            if (!row.CanGoBack)
            {
                throw new PluginException($"'{row.Name}' has no earlier version kept to go back to. The version before an upgrade is kept until the next upgrade, and not after going back.");
            }

            string to = row.PreviousVersion!;
            if (row.UpgradeMigrated && !evenIfMigrated)
            {
                throw new PluginMigratedException($"'{row.Name}' {row.Version} changed its tables when it was installed. Going back to {to} leaves them as {row.Version} made them, and {to} may not run on them. Go back anyway only if its publisher says {to} runs on them.");
            }

            string folder = await packages.FetchAsync(row.Key, to, row.PreviousPackageHash, row.PreviousPackageBlob!, cancellationToken);
            PluginManifest manifest = PluginManifest.Load(folder);
            if (manifest.Key != row.Key || manifest.Version != to)
            {
                throw new PluginException($"The package kept for '{row.Key}' {to} is '{manifest.Key}' {manifest.Version}, so it isn't gone back to.");
            }

            EnsureFits(folder, manifest);
            if (!HeldBack(row.IsSystem))
            {
                CheckRequirements(manifest);
                CheckSettings(manifest);
            }

            // Trusted as any version coming in: a key the admins removed since, or unsigned packages turned off, refuse it.
            PluginSignatureCheck check = await trust.CheckAsync(folder, cancellationToken);
            await trust.EnsureMayInstallAsync(manifest, check, row, cancellationToken);
            return await RollOutAsync(row, new RolloutTarget(manifest, folder, row.PreviousPackageHash, row.PreviousPackageBlob!, check), goingBack: true, reason);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The plugin's rollouts, newest first: versions taken, refused, gone back from, and why.</summary>
    public Task<List<PluginRollout>> RolloutsAsync(string key, int take = 20, CancellationToken cancellationToken = default) =>
        rollouts.HistoryAsync(key, Math.Clamp(take, 1, 200), cancellationToken);

    /// <summary>The site's turn for a rollout: one at a time, on every server.</summary>
    private Task<IAsyncDisposable> TakeRolloutTurnAsync(CancellationToken cancellationToken) =>
        AbpCluster.ClusterLocks.TakeAsync(ConnectionString, LockKey("plugin-rollout"), cancellationToken);

    /// <summary>A version a rollout moves to: its manifest, this server's folder of it, its package in storage, its signature.</summary>
    private sealed record RolloutTarget(PluginManifest Manifest, string Folder, string? Hash, string Blob, PluginSignatureCheck Check);

    /// <summary>
    /// Moves every server from the installed version to <paramref name="target"/>, or none, under the rollout's turn and
    /// this server's gate. Once its record is written it runs to the end, whatever the caller's cancellation: each wait
    /// lasts at most <c>PluginHost:RolloutSeconds</c>.
    /// <list type="number">
    /// <item>Trying: this server loads the version, keeping it; every other server seen as the stage starts loads it and
    /// lets it go, and answers. A server that can't, or doesn't answer in time, refuses it: no server switched.</item>
    /// <item>This server migrates and seeds it, switches, and writes the table, which keeps the version before (an
    /// upgrade) or drops it (going back).</item>
    /// <item>Switching: every other server that runs the plugin switches, and answers. One that can't, or a table that no
    /// longer names the version running, sends every server back to the version before, with the table as it was.</item>
    /// </list>
    /// </summary>
    private async Task<PluginInstallation> RollOutAsync(PluginInstallation row, RolloutTarget target, bool goingBack, string? reason)
    {
        CancellationToken none = CancellationToken.None;
        string from = row.Version, to = target.Manifest.Version;
        bool here = !HeldBack(row.IsSystem);
        PluginRollout rollout = new(Guid.NewGuid(), row.Key, from, to, target.Hash, target.Blob, goingBack, self.Id);
        try
        {
            await rollouts.SaveAsync(rollout, isNew: true, none);
        }
        catch
        {
            if (!goingBack)
            {
                await DeleteQuietlyAsync(target.Blob);
            }

            throw;
        }

        logger.LogInformation("Plugin {Key}: {What} {From} -> {To} on every server", row.Key, goingBack ? "going back" : "upgrading", from, to);

        LoadedPlugin? next = null;
        string? refusal = null;
        try
        {
            next = here ? Load(target.Manifest, target.Folder) : null;
        }
        catch (Exception ex)
        {
            refusal = $"this server ('{self.Name}') couldn't load it: {Sentence(ex.Message)}";
        }

        LoadedPlugin? running = runtime.Find(row.Key);
        bool migrated = false;
        if (refusal is null)
        {
            await AnswerQuietlyAsync(rollout.Id, PluginRolloutStages.Trying);
            refusal = await WaitForOthersAsync(rollout, PluginRolloutStages.Trying);
        }

        if (refusal is null && next is not null)
        {
            try
            {
                migrated = !goingBack && await AddsMigrationsAsync(row, next, running);
                await PrepareAsync(next, runSeeders: true, none);
            }
            catch (Exception ex)
            {
                refusal = $"it didn't migrate or seed: {Sentence(ex.Message)}";
            }
        }

        if (refusal is not null)
        {
            if (next is not null)
            {
                await ReleaseAsync(next);
            }

            rollout.End(PluginRolloutStages.Refused, refusal);
            await rollouts.SaveAsync(rollout, isNew: false, none);
            if (!goingBack)
            {
                row.Hold(to, refusal);
                await SaveAsync(row, isNew: false, none);
                await DeleteQuietlyAsync(target.Blob);
            }

            logger.LogWarning("Plugin {Key}: {To} not taken, every server stays on {From}: {Why}", row.Key, to, from, refusal);
            throw new PluginRolloutException(goingBack
                ? $"'{row.Name}' didn't go back to {to}, and every server stays on {from}: {refusal}"
                : $"'{row.Name}' {to} wasn't installed, and every server stays on {from}: {refusal}", wentBack: false);
        }

        // This server switches, then the table names the version, and the others follow. The version that ran here is
        // let go only once the table names the new one: until then this server can still go back to it by itself.
        PluginRowState before = row.Remember();
        string? fromBlob = row.PackageBlob;
        string? older = goingBack ? null : row.PreviousPackageBlob;
        // The version before as this server has it, to record its manifest again should every server go back.
        string? fromFolder = running?.Folder ?? (Directory.Exists(before.InstallPath) ? before.InstallPath : null);
        bool switched = SwitchHere(row, next, running);
        if (goingBack)
        {
            (row.PreviousVersion, row.PreviousPackageHash, row.PreviousPackageBlob, row.UpgradeMigrated) = (null, null, null, false);
            row.Hold(from, reason ?? $"An admin went back to {to}.");
        }
        else
        {
            (row.PreviousVersion, row.PreviousPackageHash, row.PreviousPackageBlob, row.UpgradeMigrated) = (from, row.PackageHash, row.PackageBlob, migrated);
            row.ClearHoldUpTo(to);
        }

        row.Version = to;
        row.Name = target.Manifest.Name;
        row.InstallPath = target.Folder;
        (row.PackageHash, row.PackageBlob) = (target.Hash, target.Blob);
        row.Signed(target.Check);
        row.LastError = null;
        rollout.Stage = PluginRolloutStages.Switching;
        try
        {
            await SaveAsync(row, isNew: false, none, installedFrom: target.Folder, rollout: rollout);
        }
        catch (Exception ex)
        {
            // The table still names the version before: so does this server, and no other switched.
            logger.LogError(ex, "Plugin {Key}: the table couldn't name {To}; every server stays on {From}", row.Key, to, from);
            if (switched)
            {
                if (running is not null)
                {
                    runtime.Activate(running);
                }
                else
                {
                    runtime.Deactivate(next!);
                }
            }

            if (next is not null)
            {
                await ReleaseAsync(next);
            }

            try
            {
                rollout.End(PluginRolloutStages.Refused, $"the table couldn't be written: {Sentence(ex.Message)}");
                await rollouts.SaveAsync(rollout, isNew: false, none);
            }
            catch (Exception again)
            {
                logger.LogWarning(again, "Plugin {Key}: the rollout's end couldn't be recorded", row.Key);
            }

            if (!goingBack)
            {
                await DeleteQuietlyAsync(target.Blob);
            }

            throw;
        }

        if (switched && running is not null)
        {
            await ReleaseAsync(running);
        }
        else if (next is not null && !switched)
        {
            await ReleaseAsync(next); // disabled: files and schema moved, stays disabled
        }

        changes.Notify();
        await AnswerQuietlyAsync(rollout.Id, PluginRolloutStages.Switching);

        string? failure = row.State == PluginState.Enabled ? await WaitForOthersAsync(rollout, PluginRolloutStages.Switching) : null;
        // The table as the others left it: one that couldn't load the version marks it failed there.
        failure ??= await StillNamesAsync(row, to);
        if (failure is null)
        {
            rollout.End(PluginRolloutStages.Done);
            await rollouts.SaveAsync(rollout, isNew: false, none);
            // What's no longer the installed version or the one before goes from storage.
            foreach (string? blob in (string?[])[older, goingBack ? fromBlob : null])
            {
                if (blob is not null && blob != row.PackageBlob && blob != row.PreviousPackageBlob)
                {
                    await DeleteQuietlyAsync(blob);
                }
            }

            logger.LogInformation("Plugin {Key}: every server is on {To}", row.Key, to);
            return row;
        }

        // A server couldn't switch: every server goes back to the version before, with the table as it was.
        logger.LogWarning("Plugin {Key}: {To} goes back to {From} on every server: {Why}", row.Key, to, from, failure);
        row.Restore(before);
        if (!goingBack)
        {
            row.Hold(to, failure);
        }

        rollout.End(PluginRolloutStages.WentBack, failure);
        await SaveAsync(row, isNew: false, none, installedFrom: fromFolder, rollout: rollout);
        if (switched && runtime.Find(row.Key) is { } taken)
        {
            LoadedPlugin? back = null;
            if (row.State == PluginState.Enabled)
            {
                try
                {
                    back = await LoadPreparedAsync(row, none);
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Plugin {Key}: this server couldn't go back to {From}; it's tried again shortly", row.Key, from);
                }
            }

            // The version gone back from stops here whatever: the table no longer names it.
            if (back is not null)
            {
                runtime.Activate(back);
            }
            else
            {
                runtime.Deactivate(taken);
            }

            await ReleaseAsync(taken);
        }

        changes.Notify();
        if (!goingBack)
        {
            await DeleteQuietlyAsync(target.Blob);
        }

        throw new PluginRolloutException(goingBack
            ? $"'{row.Name}' went back to {to} and returned to {from}, on every server: {failure}"
            : $"'{row.Name}' {to} was installed and went back to {from}, on every server: {failure}", wentBack: true);
    }

    /// <summary>
    /// Switches this server to the version it loaded: in place of the one running, or, for a plugin meant to run that
    /// isn't running here (failed, or not loaded yet), by itself. False when the plugin is disabled, or doesn't run here.
    /// The one that ran stays loaded for the caller to let go.
    /// </summary>
    private bool SwitchHere(PluginInstallation row, LoadedPlugin? next, LoadedPlugin? running)
    {
        if (next is null || (running is null && row.State is not (PluginState.Enabled or PluginState.Failed)))
        {
            return false;
        }

        runtime.Activate(next); // replaces the running version in one step
        row.State = PluginState.Enabled;
        return true;
    }

    /// <summary>Null while the table names <paramref name="version"/> as it was switched to; else what changed.</summary>
    private async Task<string?> StillNamesAsync(PluginInstallation switched, string version)
    {
        try
        {
            PluginInstallation? now = await FindAsync(switched.Key, CancellationToken.None);
            if (now is null || now.Version != version)
            {
                return $"the table no longer names {version}.";
            }

            return now.State != switched.State ? $"it's {now.State.ToString().ToLowerInvariant()} on a server: {Sentence(now.LastError ?? "no reason given")}" : null;
        }
        catch (Exception ex)
        {
            return $"the table couldn't be read: {Sentence(ex.Message)}";
        }
    }

    /// <summary>
    /// Whether the new version brings migrations the installed one doesn't have, by their names in each version's own
    /// code (not what the database lacks now, which an earlier try may have applied). The installed version is loaded to
    /// read them when it isn't running here; when it can't be, a new version with any migration counts as adding them.
    /// </summary>
    private async Task<bool> AddsMigrationsAsync(PluginInstallation row, LoadedPlugin next, LoadedPlugin? running)
    {
        HashSet<string> added = await MigrationsOfAsync(next);
        if (added.Count == 0)
        {
            return false;
        }

        try
        {
            if (running is not null)
            {
                added.ExceptWith(await MigrationsOfAsync(running));
                return added.Count > 0;
            }

            string folder = await LocalFolderAsync(row, CancellationToken.None);
            LoadedPlugin installed = Load(PluginManifest.Load(folder), folder);
            try
            {
                added.ExceptWith(await MigrationsOfAsync(installed));
            }
            finally
            {
                await ReleaseAsync(installed);
            }

            return added.Count > 0;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Plugin {Key}: the installed version's migrations couldn't be read; the new one's count as new", row.Key);
            return true;
        }
    }

    /// <summary>
    /// An unattended upgrade's first checks, before the package is stored: it must be newer than the installed version
    /// (not a rebuild or a restore), countersigned, and its manifest must ask for nothing more than the installed one's.
    /// </summary>
    private async Task EnsureAsksNothingMoreAsync(PluginInstallation row, PluginManifest manifest, PluginSignatureCheck check, bool rebuild, CancellationToken cancellationToken)
    {
        if (rebuild)
        {
            throw new PluginException($"Version {manifest.Version} is not newer than installed {row.Version}.");
        }

        PluginManifest installed = runtime.Find(row.Key)?.Manifest ?? PluginManifest.Load(await LocalFolderAsync(row, cancellationToken));
        List<PluginAsk> asks = [];
        // A version that didn't stay, or one before it, isn't taken by itself again (an admin may still take it).
        if (row.HeldVersion is { } held && SemanticVersion.Parse(held).CompareTo(SemanticVersion.Parse(manifest.Version)) >= 0)
        {
            asks.Add(new PluginAsk(PluginAsks.Held, "held", row.HeldReason ?? held));
        }

        if (!trust.MayTakeUnattended(check))
        {
            asks.Add(new PluginAsk(PluginAsks.NotCountersigned, "signature"));
        }

        asks.AddRange(PluginManifestChanges.AsksMore(installed, manifest));
        if (asks.Count > 0)
        {
            logger.LogInformation("Plugin {Key}: {To} not taken by itself, it waits for an admin: {Asks}", row.Key, manifest.Version, string.Join("; ", asks));
            throw new PluginUpdateWaitsException(row.Name, manifest.Version, asks);
        }
    }

    /// <summary>
    /// An unattended upgrade's check of what the version's code registers, on this server alone, before its package is
    /// stored or any rollout starts: it's loaded from <paramref name="folder"/>, read and let go. Asking for more throws
    /// <see cref="PluginUpdateWaitsException"/>; failing to load is refused as any upgrade that can't load is.
    /// </summary>
    private async Task EnsureRegistersNothingMoreAsync(PluginInstallation row, PluginManifest manifest, string folder)
    {
        LoadedPlugin next;
        try
        {
            next = Load(manifest, folder);
        }
        catch (Exception ex) when (ex is not PluginException)
        {
            throw new PluginException($"'{row.Name}' {manifest.Version} couldn't be loaded on this server: {Sentence(ex.Message)}");
        }

        List<PluginAsk> asks;
        try
        {
            asks = await RegistersMoreAsync(row, next, runtime.Find(row.Key));
        }
        finally
        {
            await ReleaseAsync(next);
        }

        if (asks.Count > 0)
        {
            logger.LogInformation("Plugin {Key}: {To} not taken by itself, it waits for an admin: {Asks}", row.Key, manifest.Version, string.Join("; ", asks));
            throw new PluginUpdateWaitsException(row.Name, manifest.Version, asks);
        }
    }

    /// <summary>
    /// What a version's code registers that the installed version's doesn't: migrations (by their names in each version's
    /// code), endpoints (public or not), recurring jobs (by type and schedule), events handled, seeders and the extension
    /// points it implements; and the pages' own checks on who sees them that it dropped. The installed version is loaded to
    /// read them when it isn't running here; when it can't be, everything the new one registers counts as new.
    /// </summary>
    private async Task<List<PluginAsk>> RegistersMoreAsync(PluginInstallation row, LoadedPlugin next, LoadedPlugin? running)
    {
        LoadedPlugin? installed = running;
        bool loadedHere = false;
        try
        {
            if (installed is null)
            {
                try
                {
                    string folder = await LocalFolderAsync(row, CancellationToken.None);
                    installed = Load(PluginManifest.Load(folder), folder);
                    loadedHere = true;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Plugin {Key}: the installed version couldn't be read; all the new one registers counts as new", row.Key);
                }
            }

            List<PluginAsk> asks = [];
            HashSet<string> migrations = await MigrationsOfAsync(next);
            if (installed is not null)
            {
                migrations.ExceptWith(await MigrationsOfAsync(installed));
            }

            if (migrations.Count > 0)
            {
                asks.Add(new PluginAsk(PluginAsks.Migrations, "migrations"));
            }

            PluginRegistrations now = next.Registrations;
            PluginRegistrations was = installed?.Registrations ?? new PluginRegistrations();
            void Add(string kind, string where, IEnumerable<string> found, IEnumerable<string> before)
            {
                foreach (string item in found.Distinct(StringComparer.Ordinal).Except(before, StringComparer.Ordinal).Order(StringComparer.Ordinal))
                {
                    asks.Add(new PluginAsk(kind, where, item));
                }
            }

            Add(PluginAsks.PublicEndpoints, "endpoints", now.Endpoints.Where(e => e.Public).Select(EndpointOf), was.Endpoints.Where(e => e.Public).Select(EndpointOf));
            Add(PluginAsks.Endpoints, "endpoints", now.Endpoints.Where(e => !e.Public).Select(EndpointOf), was.Endpoints.Select(EndpointOf));
            Add(PluginAsks.Jobs, "jobs", now.Jobs.Select(j => $"{NameOf(j.JobType)} ({j.Cron})"), was.Jobs.Select(j => $"{NameOf(j.JobType)} ({j.Cron})"));
            Add(PluginAsks.Events, "events", now.EventHandlers.Select(h => NameOf(h.EventType)), was.EventHandlers.Select(h => NameOf(h.EventType)));
            Add(PluginAsks.Seeders, "seeders", now.Seeders.Select(d => NameOf(d.SeederType)), was.Seeders.Select(d => NameOf(d.SeederType)));
            Add(PluginAsks.Extensions, "extensions", now.Extensions.Select(e => NameOf(e.ExtensionPointType)), was.Extensions.Select(e => NameOf(e.ExtensionPointType)));
            Add(PluginAsks.PageChecks, "pages", was.PageAccess.Select(a => a.PageKey), now.PageAccess.Select(a => a.PageKey));
            return asks;
        }
        finally
        {
            if (loadedHere && installed is not null)
            {
                await ReleaseAsync(installed);
            }
        }

        static string NameOf(Type type) => type.FullName ?? type.Name;
        static string EndpointOf(EndpointRegistration e) => $"{e.Method} {e.Pattern}";
    }

    /// <summary>Every migration a plugin's version carries, by context and name.</summary>
    private static async Task<HashSet<string>> MigrationsOfAsync(LoadedPlugin plugin)
    {
        HashSet<string> names = new(StringComparer.Ordinal);
        await using AsyncServiceScope scope = plugin.CreateScope();
        foreach (Type contextType in plugin.Registrations.DbContexts)
        {
            var db = (DbContext)scope.ServiceProvider.GetRequiredService(contextType);
            names.UnionWith(db.Database.GetMigrations().Select(m => $"{contextType.FullName}/{m}"));
        }

        return names;
    }

    /// <summary>This server's own answer, for the record; a failure to write it changes nothing.</summary>
    private async Task AnswerQuietlyAsync(Guid rolloutId, string stage)
    {
        try
        {
            await rollouts.AnswerAsync(rolloutId, stage, null, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "This server's answer to a rollout couldn't be recorded");
        }
    }

    private async Task DeleteQuietlyAsync(string? blob)
    {
        try
        {
            await packages.DeleteAsync(blob, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Package {Blob} couldn't be removed from storage", blob);
        }
    }

    /// <summary>
    /// Waits for the other servers seen as the stage starts to answer it: null when all did it, else why not (the first
    /// that couldn't, and what it said, or those that didn't answer in time). A server stops being waited for once its
    /// row is gone (it stopped) or it's gone quiet, its own heartbeat stopped (it's gone). The database is read again
    /// after a failed read, until the time's up.
    /// </summary>
    private async Task<string?> WaitForOthersAsync(PluginRollout rollout, string stage)
    {
        TimeSpan patience = rollouts.Patience;
        DateTime until = DateTime.UtcNow + patience;
        string what = stage == PluginRolloutStages.Trying ? "load" : "switch to";
        HashSet<Guid>? expected = null;
        string? unread = null;
        while (true)
        {
            try
            {
                List<PluginServer> seen = await rollouts.OthersAsync(CancellationToken.None);
                expected ??= seen.Select(s => s.Id).ToHashSet();
                List<PluginRolloutAnswer> answers = await rollouts.AnswersAsync(rollout.Id, stage, CancellationToken.None);
                if (answers.FirstOrDefault(a => a.Error is not null && a.ServerId != self.Id) is { } refused)
                {
                    return $"server '{refused.ServerName}' couldn't {what} it: {Sentence(refused.Error!)}";
                }

                List<PluginServer> waiting = seen.Where(s => expected.Contains(s.Id) && answers.All(a => a.ServerId != s.Id)).ToList();
                if (waiting.Count == 0)
                {
                    return null;
                }

                unread = null;
                if (DateTime.UtcNow >= until)
                {
                    string names = string.Join(", ", waiting.Select(s => $"'{s.Name}'"));
                    return $"{(waiting.Count == 1 ? "server" : "servers")} {names} didn't answer within {patience.TotalSeconds:0} seconds.";
                }
            }
            catch (Exception ex)
            {
                unread = ex.Message;
                if (DateTime.UtcNow >= until)
                {
                    return $"the servers' answers couldn't be read: {Sentence(unread)}";
                }
            }

            await Task.Delay(TimeSpan.FromMilliseconds(500));
        }
    }

    /// <summary>Ended rollouts this server has brought itself in line with: once each, then its regular round does it.</summary>
    private readonly ConcurrentDictionary<Guid, bool> _caughtUp = new();

    /// <summary>
    /// Answers the rollouts other servers started: tries the version they're moving to (loads it and lets it go), or
    /// switches to it once the table names it, and says whether it could; and once a rollout ends, brings this server in
    /// line with the table at once (one that went back). Run by the reconciler every few seconds.
    /// </summary>
    public async Task AnswerRolloutsAsync(CancellationToken cancellationToken = default)
    {
        (List<PluginRollout> open, List<PluginRollout> ended) = await rollouts.ForThisServerAsync(cancellationToken);
        foreach (PluginRollout rollout in open)
        {
            string? error = null;
            try
            {
                if (rollout.Stage == PluginRolloutStages.Trying)
                {
                    await TryHereAsync(rollout, cancellationToken);
                }
                else
                {
                    await SwitchHereAsync(rollout.PluginKey, rollout, cancellationToken);
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                error = ex.Message;
                logger.LogWarning(ex, "Plugin {Key} {Version}: this server couldn't {What} it", rollout.PluginKey, rollout.Version,
                    rollout.Stage == PluginRolloutStages.Trying ? "load" : "switch to");
            }

            await rollouts.AnswerAsync(rollout.Id, rollout.Stage, error, cancellationToken);
        }

        foreach (PluginRollout rollout in ended.Where(r => !_caughtUp.ContainsKey(r.Id)).DistinctBy(r => r.PluginKey))
        {
            try
            {
                await SwitchHereAsync(rollout.PluginKey, null, cancellationToken);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogDebug(ex, "Plugin {Key} couldn't be brought in line here yet; its round tries again", rollout.PluginKey);
            }

            foreach (PluginRollout same in ended.Where(r => r.PluginKey == rollout.PluginKey))
            {
                _caughtUp.TryAdd(same.Id, true);
            }
        }
    }

    /// <summary>
    /// Loads a rollout's version here and lets it go again, without running it: from its package, checked against its
    /// hash, against this server's assemblies, modules, enabled plugins and the host's checks. Nothing to try when the
    /// plugin is gone, or this server is in safe mode.
    /// </summary>
    private async Task TryHereAsync(PluginRollout rollout, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (await FindAsync(rollout.PluginKey, cancellationToken) is not { } row || HeldBack(row.IsSystem) || rollout.PackageBlob is null)
            {
                return;
            }

            string folder = await packages.FetchAsync(rollout.PluginKey, rollout.Version, rollout.PackageHash, rollout.PackageBlob, cancellationToken);
            PluginManifest manifest = PluginManifest.Load(folder);
            if (manifest.Key != rollout.PluginKey || manifest.Version != rollout.Version)
            {
                throw new PluginException($"Its package is '{manifest.Key}' {manifest.Version}, not '{rollout.PluginKey}' {rollout.Version}.");
            }

            EnsureFits(folder, manifest);
            CheckRequirements(manifest);
            PluginInstallChecks.AsAnotherServers(() => CheckSettings(manifest));
            await ReleaseAsync(Load(manifest, folder));
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Brings one plugin here in line with the table: the version it names, loaded and prepared, in place of the one
    /// running, when it's enabled; stopped when it isn't. Nothing in safe mode, for a plugin safe mode holds back. For
    /// a rollout's switch, a table that marks its version failed (this server or another couldn't load it) is a failure
    /// to switch, not a plugin to stop.
    /// </summary>
    private async Task SwitchHereAsync(string key, PluginRollout? switching, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            PluginInstallation? row = await FindAsync(key, cancellationToken);
            LoadedPlugin? running = runtime.Find(key);
            if (row is not null && HeldBack(row.IsSystem))
            {
                return;
            }

            if (switching is not null && row is { State: PluginState.Failed } && row.Version == switching.Version)
            {
                throw new PluginException(row.LastError ?? $"{key} {row.Version} failed.");
            }

            if (row is not { State: PluginState.Enabled })
            {
                if (running is not null)
                {
                    runtime.Deactivate(running);
                    await ReleaseAsync(running);
                }

                return;
            }

            if (running?.Manifest.Version == row.Version)
            {
                return;
            }

            LoadedPlugin next = await LoadPreparedAsync(row, cancellationToken);
            runtime.Activate(next);
            if (running is not null)
            {
                await ReleaseAsync(running);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>A message as the end of a sentence: with its full stop.</summary>
    private static string Sentence(string text)
    {
        string trimmed = text.Trim();
        return trimmed.Length == 0 ? "no reason given." : trimmed[^1] is '.' or '!' or '?' ? trimmed : trimmed + ".";
    }

    public async Task UninstallAsync(string key, CancellationToken cancellationToken = default)
    {
        await using IAsyncDisposable turn = await TakeRolloutTurnAsync(cancellationToken);
        PluginInstallation row = await FindAsync(key, cancellationToken) ?? throw new PluginException($"Plugin '{key}' is not installed.");
        if (row.IsSystem)
        {
            throw new PluginException($"'{row.Name}' is a system plugin. It can be disabled but not uninstalled.");
        }

        await DisableHereAsync(key, cancellationToken);

        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using AsyncServiceScope scope = scopes.CreateAsyncScope();
            IPluginsDbContext db = scope.ServiceProvider.GetRequiredService<IPluginsDbContext>();
            // Its manifest stays, marked removed, in the same transaction: what it declared is still known while its data is.
            await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken))
            {
                await db.Plugins.Where(p => p.Key == key).ExecuteDeleteAsync(cancellationToken);
                DateTime now = DateTime.UtcNow;
                await db.PluginManifests.Where(m => m.Key == key)
                    .ExecuteUpdateAsync(m => m.SetProperty(x => x.RemovedAt, now).SetProperty(x => x.UpdatedAt, now), cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            }

            changes.Notify();
            await packages.DeleteAsync(row.PackageBlob, cancellationToken);
            await packages.DeleteAsync(row.PreviousPackageBlob, cancellationToken);
            // The plugin's schema and data are kept for the retention period; purge is a separate step.
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Brings this node in line with the plugins table, for what another node changed, or what couldn't load at
    /// start (storage out of reach): an enabled plugin not running here is loaded; one running another version is swapped
    /// for the one in the table; one disabled or uninstalled stops here too.
    /// </summary>
    public async Task ReconcileAsync(CancellationToken cancellationToken = default)
    {
        List<PluginInstallation> rows = await ListAsync(cancellationToken);
        foreach (PluginInstallation row in rows)
        {
            try
            {
                LoadedPlugin? running = runtime.Find(row.Key);
                if (HeldBack(row.IsSystem))
                {
                    continue;
                }

                if (row.State == PluginState.Enabled && running is null)
                {
                    await LoadHereAsync(row.Key, cancellationToken);
                }
                else if (row.State == PluginState.Enabled && running is not null && running.Manifest.Version != row.Version)
                {
                    logger.LogInformation("Swapping plugin {Key} {From} for {To}, upgraded elsewhere", row.Key, running.Manifest.Version, row.Version);
                    await ReloadAsync(row.Key, cancellationToken);
                }
                else if (row.State != PluginState.Enabled && running is not null)
                {
                    await StopHereAsync(row.Key);
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Plugin {Key} couldn't be brought in line here; it's tried again shortly", row.Key);
            }
        }

        foreach (LoadedPlugin gone in runtime.Enabled.Where(p => rows.All(r => r.Key != p.Key)).ToList())
        {
            await StopHereAsync(gone.Key);
        }
    }

    /// <summary>
    /// Loads a plugin the table has enabled that isn't running here, without changing the table. The reconcile read the
    /// table before it got the gate, so the row is read again: when a disable got there first, nothing is loaded.
    /// </summary>
    private async Task LoadHereAsync(string key, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (await FindAsync(key, cancellationToken) is not { State: PluginState.Enabled } row || runtime.Find(key) is not null)
            {
                return;
            }

            logger.LogInformation("Loading plugin {Key} {Version}, enabled but not running here", row.Key, row.Version);
            runtime.Activate(await LoadPreparedAsync(row, cancellationToken));
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Loads the version the table names in place of the one running here, without changing the table (and only while it's enabled there).</summary>
    private async Task ReloadAsync(string key, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (await FindAsync(key, cancellationToken) is not { State: PluginState.Enabled } row || runtime.Find(key)?.Manifest.Version == row.Version)
            {
                return;
            }

            LoadedPlugin next = await LoadPreparedAsync(row, cancellationToken);
            LoadedPlugin? previous = runtime.Find(key);
            runtime.Activate(next);
            if (previous is not null)
            {
                await ReleaseAsync(previous);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Stops a plugin on this node only (it was disabled or uninstalled elsewhere, and still is under the gate).</summary>
    private async Task StopHereAsync(string key)
    {
        await _gate.WaitAsync();
        try
        {
            if (await FindAsync(key, CancellationToken.None) is not { State: PluginState.Enabled } && runtime.Find(key) is { } plugin)
            {
                logger.LogInformation("Stopping plugin {Key} here: it's disabled or uninstalled", key);
                runtime.Deactivate(plugin);
                await ReleaseAsync(plugin);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Loads the row's plugin and prepares it (migrations, then seeders, which are idempotent by contract, so running
    /// them on enable also repairs a failed install); released again when preparing fails. The caller activates it.
    /// </summary>
    private async Task<LoadedPlugin> LoadPreparedAsync(PluginInstallation row, CancellationToken cancellationToken)
    {
        string folder = await LocalFolderAsync(row, cancellationToken);
        PluginManifest manifest = PluginManifest.Load(folder);
        try
        {
            // A package made with the plugin's former key, under its row renamed to the app ID: its code names
            // itself by the former key, so it's installed again in its version made with the app ID.
            if (manifest.Key != row.Key && PluginKeys.Current(manifest.Key) == row.Key)
            {
                throw new PluginBuiltBeforeException(manifest.Key, row.Key);
            }

            // Checked as at install: a package installed before the server's upgrade may use what it hasn't
            // got now, such as contracts renamed since; loaded, it would take private copies of them and fail later.
            EnsureFits(folder, manifest);
        }
        catch (PluginException refused)
        {
            // Held everywhere, as a package that isn't the one installed is: Failed, with why, so it isn't tried again
            // until a version that fits is installed, and the plugins page says what to do.
            row.State = PluginState.Failed;
            row.LastError = refused.Message;
            await NoteAsync(row, cancellationToken, state: true);
            throw new PluginHeldException(refused.Message);
        }

        CheckRequirements(manifest);
        LoadedPlugin plugin = Load(manifest, folder);
        try
        {
            await PrepareAsync(plugin, runSeeders: true, cancellationToken);
        }
        catch
        {
            await ReleaseAsync(plugin);
            throw;
        }

        return plugin;
    }

    /// <summary>
    /// The plugin's folder on this node: a system plugin's copy from the image; an installed one's package, fetched from
    /// storage and checked against its hash (a package that isn't the one installed fails the plugin, everywhere). One
    /// installed before packages were kept in storage is stored now, from the folder this node has.
    /// </summary>
    private async Task<string> LocalFolderAsync(PluginInstallation row, CancellationToken cancellationToken)
    {
        if (row.PackageHash is not null)
        {
            try
            {
                string folder = await packages.FetchAsync(row, cancellationToken);
                bool storageBack = row.LastError == PluginPackages.NotInStorage(row.Key, row.Version);
                if (row.InstallPath != folder || storageBack)
                {
                    row.InstallPath = folder;
                    row.LastError = storageBack ? null : row.LastError;
                    await NoteAsync(row, cancellationToken);
                }

                return folder;
            }
            catch (PluginPackageException ex) when (ex.Mismatch)
            {
                row.State = PluginState.Failed;
                row.LastError = ex.Message;
                await NoteAsync(row, cancellationToken, state: true);
                throw;
            }
            catch (PluginPackageException ex)
            {
                // Not in storage (a database moved without the site's storage): it stays enabled, so it loads by itself
                // once the storage is back, and the plugins page says meanwhile why it isn't running.
                if (row.LastError != ex.Message)
                {
                    row.LastError = ex.Message;
                    await NoteAsync(row, cancellationToken);
                }

                throw;
            }
        }

        if (row.IsSystem)
        {
            return row.InstallPath;
        }

        if (!Directory.Exists(row.InstallPath))
        {
            throw new PluginException($"'{row.Key}' was installed before plugins were kept in storage, and its files aren't on this server: install it again.");
        }

        (row.PackageHash, row.PackageBlob) = await packages.StoreAsync(row.InstallPath, PluginManifest.Load(row.InstallPath), cancellationToken);
        await PluginPackages.MarkAsync(row.InstallPath, row.PackageHash, cancellationToken);
        await SaveAsync(row, isNew: false, cancellationToken);
        logger.LogInformation("Plugin {Key} {Version} is now kept in storage", row.Key, row.Version);
        return row.InstallPath;
    }

    private LoadedPlugin Load(PluginManifest manifest, string folder) =>
        LoadedPlugin.Load(manifest, folder, ConnectionString, hostServices, hostServiceOptions.Value);

    private async Task PrepareAsync(LoadedPlugin plugin, bool runSeeders, CancellationToken cancellationToken)
    {
        // One server at a time migrates and seeds a plugin; the others wait, then find it done.
        await using IAsyncDisposable held = await AbpCluster.ClusterLocks.TakeAsync(ConnectionString, LockKey($"plugin-prepare:{plugin.Manifest.Key}"), cancellationToken);
        // Outside the caller's transaction (an install's request): the plugin's contexts then have connections of their
        // own, as migrations need, and each seed commits by itself.
        using IUnitOfWork apart = hostServices.GetRequiredService<IUnitOfWorkManager>().Begin(requiresNew: true, isTransactional: false);
        await using AsyncServiceScope scope = plugin.CreateScope();
        foreach (Type contextType in plugin.Registrations.DbContexts)
        {
            var db = (DbContext)scope.ServiceProvider.GetRequiredService(contextType);
            await plugin.MeasureAsync($"migrate:{contextType.Name}", () => db.Database.MigrateAsync(cancellationToken));
        }

        foreach (SeederRegistration registration in runSeeders ? plugin.Registrations.Seeders : [])
        {
            object seeder = scope.ServiceProvider.GetRequiredService(registration.SeederType);
            await plugin.MeasureAsync($"seed:{registration.SeederType.Name}", () => registration.Seed(seeder, cancellationToken));
        }

        await apart.CompleteAsync(cancellationToken);
    }

    private async Task ReleaseAsync(LoadedPlugin plugin)
    {
        await plugin.StopAsync(TimeSpan.FromSeconds(10));
        scheduler.Forget(plugin);
        runtime.TrackReleased(plugin);
        await plugin.DisposeAsync();
    }

    /// <summary>The host application's checks on a plugin coming in, against the enabled plugins.</summary>
    private void CheckSettings(PluginManifest manifest)
    {
        foreach (IPluginInstallCheck check in installChecks)
        {
            check.Check(manifest, runtime.Enabled.Select(p => p.Manifest));
        }
    }

    /// <summary>A cluster lock's key, under the application's prefix (AbpCluster's options), as servers of every release take it.</summary>
    private string LockKey(string name) => cluster.Value.KeyPrefix + name;

    private void CheckRequirements(PluginManifest manifest)
    {
        foreach ((string named, string range) in manifest.Requires)
        {
            // A module or a plugin under a name it had before (the profile's former modules and keys) is still found, for one release.
            string dependency = PluginKeys.CurrentRequirement(named);
            string? installed = options.Value.ModuleVersions.GetValueOrDefault(dependency)
                ?? runtime.Find(dependency)?.Manifest.Version;
            if (installed is null)
            {
                throw new PluginException($"'{manifest.Key}' requires '{dependency}', which is not installed or not enabled.");
            }

            if (!SemanticVersion.Parse(installed).Satisfies(range))
            {
                throw new PluginException($"'{manifest.Key}' requires {dependency} {range}, but {installed} is installed.");
            }
        }
    }

    /// <summary>
    /// Refuses a plugin that uses types or members of the application's shared assemblies this server hasn't got, unless it
    /// says it falls back on older servers, when what it lacks is only logged.
    /// </summary>
    private void EnsureFits(string folder, PluginManifest manifest)
    {
        if (manifest.Server is null)
        {
            return;
        }

        List<string> missing = PluginCompatibility.Missing(folder, RunningHost.Instance);
        if (missing.Count == 0)
        {
            return;
        }

        // A plugin that falls back on older servers can't fall back on a newer one: what it lacks was renamed since.
        if (!PluginCompatibility.BuiltBeforeARename(missing) && PluginCompatibility.Tolerates(Path.Combine(folder, manifest.Server.Assembly)))
        {
            logger.LogWarning("Plugin {Key} {Version} uses what this server hasn't got and falls back without it: {Missing}", manifest.Key, manifest.Version,
                string.Join(", ", missing));
            return;
        }

        throw new PluginException(PluginCompatibility.Refusal(manifest.Key, manifest.Version, missing));
    }

    private static void DeleteQuietly(string? folder)
    {
        if (folder is null)
        {
            return;
        }

        try
        {
            Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A file still open (an antivirus scan) leaves it to the system's temporary-file cleanup.
        }
    }

    private static string PrepareSource(string sourcePath)
    {
        if (File.Exists(sourcePath) && PluginPackageFormat.Current.PackageExtensions.Contains(Path.GetExtension(sourcePath), StringComparer.OrdinalIgnoreCase))
        {
            string extracted = Path.Combine(Path.GetTempPath(), "abp-plugin-" + Guid.NewGuid().ToString("N"));
            ZipFile.ExtractToDirectory(sourcePath, extracted);
            return extracted;
        }

        if (!Directory.Exists(sourcePath))
        {
            throw new PluginException($"'{sourcePath}' is not a plugin folder or package.");
        }

        return sourcePath;
    }

    /// <summary>A hash of every file's relative path and bytes; empty when the folder is gone.</summary>
    internal static string Fingerprint(string folder)
    {
        if (!Directory.Exists(folder))
        {
            return string.Empty;
        }

        using System.Security.Cryptography.IncrementalHash hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        foreach (string file in Directory.GetFiles(folder, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            hash.AppendData(System.Text.Encoding.UTF8.GetBytes(Path.GetRelativePath(folder, file).Replace(Path.DirectorySeparatorChar, '/')));
            hash.AppendData(File.ReadAllBytes(file));
        }

        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private string CopyToStore(string source, PluginManifest manifest, bool fresh = false)
    {
        string target = Path.Combine(options.Value.PluginsRoot, manifest.Key, manifest.Version);
        if (fresh)
        {
            // A rebuild of the running version: its own folder, so the one in use keeps every file until it's released.
            target += "-" + DateTime.UtcNow.Ticks;
        }

        if (Directory.Exists(target))
        {
            try
            {
                Directory.Delete(target, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A previous load of this exact version may still hold files; reuse a fresh folder.
                target += "-" + DateTime.UtcNow.Ticks;
            }
        }

        foreach (string directory in Directory.GetDirectories(source, "*", SearchOption.AllDirectories))
        {
            Directory.CreateDirectory(Path.Combine(target, Path.GetRelativePath(source, directory)));
        }

        Directory.CreateDirectory(target);
        foreach (string file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
        {
            File.Copy(file, Path.Combine(target, Path.GetRelativePath(source, file)), overwrite: true);
        }

        return target;
    }

    /// <summary>
    /// Saves a plugin's row; given the folder it was installed from, its manifest and messages too, and given a rollout,
    /// its stage, in the same save (<see cref="PluginManifestRecord"/>).
    /// </summary>
    private async Task SaveAsync(PluginInstallation row, bool isNew, CancellationToken cancellationToken, string? installedFrom = null,
        PluginRollout? rollout = null)
    {
        row.UpdatedAt = DateTime.UtcNow;
        await using AsyncServiceScope scope = scopes.CreateAsyncScope();
        IPluginsDbContext db = scope.ServiceProvider.GetRequiredService<IPluginsDbContext>();
        if (isNew)
        {
            db.Plugins.Add(row);
        }
        else
        {
            db.Plugins.Update(row);
        }

        if (installedFrom is not null)
        {
            await RecordAsync(db, PluginManifestFiles.FromFolder(installedFrom), cancellationToken);
        }

        if (rollout is not null)
        {
            db.PluginRollouts.Update(rollout);
        }

        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>
    /// Writes what this server found about the version it loads (its folder, its last error, and with
    /// <paramref name="state"/> that it failed) only while the row still names that version: a rollout another server
    /// runs may have moved the row on meanwhile, and a whole row written from an older read would undo it.
    /// </summary>
    private async Task NoteAsync(PluginInstallation row, CancellationToken cancellationToken, bool state = false)
    {
        row.UpdatedAt = DateTime.UtcNow;
        await using AsyncServiceScope scope = scopes.CreateAsyncScope();
        IPluginsDbContext db = scope.ServiceProvider.GetRequiredService<IPluginsDbContext>();
        IQueryable<PluginInstallation> same = db.Plugins.Where(p => p.Key == row.Key && p.Version == row.Version);
        if (state)
        {
            await same.ExecuteUpdateAsync(p => p.SetProperty(x => x.InstallPath, row.InstallPath).SetProperty(x => x.LastError, row.LastError)
                .SetProperty(x => x.State, row.State).SetProperty(x => x.UpdatedAt, row.UpdatedAt), cancellationToken);
        }
        else
        {
            await same.ExecuteUpdateAsync(p => p.SetProperty(x => x.InstallPath, row.InstallPath).SetProperty(x => x.LastError, row.LastError)
                .SetProperty(x => x.UpdatedAt, row.UpdatedAt), cancellationToken);
        }
    }

    private static async Task RecordAsync(IPluginsDbContext db, PluginManifestFiles files, CancellationToken cancellationToken)
    {
        PluginManifestRecord? record = await db.PluginManifests.FirstOrDefaultAsync(m => m.Key == files.Key, cancellationToken);
        if (record is null)
        {
            db.PluginManifests.Add(record = new PluginManifestRecord(files.Key));
        }

        record.Take(files);
    }

    /// <summary>
    /// Records the manifest of every installed plugin that has none of its version yet (one installed before manifests
    /// were kept, or upgraded by a server that didn't keep them): from its stored package, which every server reaches,
    /// else its folder. Run at start, inside the start's cluster lock, so servers starting together don't both write it.
    /// </summary>
    private async Task RecordManifestsAsync(CancellationToken cancellationToken)
    {
        await using AsyncServiceScope scope = scopes.CreateAsyncScope();
        IPluginsDbContext db = scope.ServiceProvider.GetRequiredService<IPluginsDbContext>();
        Dictionary<string, PluginManifestRecord> recorded = await db.PluginManifests.ToDictionaryAsync(m => m.Key, cancellationToken);
        foreach (PluginInstallation row in await db.Plugins.AsNoTracking().ToListAsync(cancellationToken))
        {
            if (recorded.TryGetValue(row.Key, out PluginManifestRecord? record) && record.Version == row.Version && record.RemovedAt is null)
            {
                continue;
            }

            try
            {
                PluginManifestFiles files = row.PackageBlob is not null ? await packages.ReadManifestAsync(row, cancellationToken)
                    : Directory.Exists(row.InstallPath) ? PluginManifestFiles.FromFolder(row.InstallPath)
                    : throw new PluginException($"Neither a package nor the folder {row.InstallPath} is here.");
                await RecordAsync(db, files, cancellationToken);
                await db.SaveChangesAsync(cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Plugin {Key} {Version}: its manifest couldn't be recorded", row.Key, row.Version);
                db.ChangeTracker.Clear();
            }
        }
    }
}
