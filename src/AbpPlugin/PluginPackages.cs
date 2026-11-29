using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Volo.Abp.BlobStoring;
using Volo.Abp.DependencyInjection;
using AbpPlugin.Packaging;

namespace AbpPlugin.Hosting;

/// <summary>Plugin packages an admin installs, in storage: <c>plugins/{key}/{version}/{sha256}.zip</c>.</summary>
[BlobContainerName("plugins")]
public sealed class PluginPackagesContainer;

/// <summary>A package that can't be loaded: its bytes don't match the hash recorded at install, or it isn't in storage.</summary>
public sealed class PluginPackageException(string message, bool mismatch) : PluginException(message)
{
    /// <summary>True when the package was there but wasn't the one installed: it must not run, here or anywhere.</summary>
    public bool Mismatch { get; } = mismatch;
}

/// <summary>
/// Plugin packages in storage. Installing or upgrading stores the package and gives its hash to the plugin's
/// row; each node then keeps its own copy under the plugin cache (<c>{PluginsRoot}/{key}/{version}</c>, with the
/// hash it came from beside it), fetched when it's missing or not the one the row names, and checked before it's
/// unpacked: what runs is what was recorded at install. System plugins come from the image and never go to storage.
/// </summary>
public sealed class PluginPackages(IBlobContainer<PluginPackagesContainer> store, IOptions<PluginHostOptions> options) : ITransientDependency
{
    private static string Marker => PluginPackageFormat.Current.Marker;

    /// <summary>The names the mark had before, still read.</summary>
    private static IReadOnlyList<string> OldMarkers => PluginPackageFormat.Current.FormerMarkers;

    /// <summary>Packs a plugin's folder and stores it; returns the package's hash and its name in the store.</summary>
    public async Task<(string Hash, string Blob)> StoreAsync(string folder, PluginManifest manifest, CancellationToken cancellationToken)
    {
        string zip = Path.Combine(Path.GetTempPath(), $"abp-plugin-package-{Guid.NewGuid():N}.zip");
        try
        {
            await ZipFile.CreateFromDirectoryAsync(folder, zip, CompressionLevel.Optimal, includeBaseDirectory: false, cancellationToken);
            string hash;
            await using (FileStream read = File.OpenRead(zip))
            {
                hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(read, cancellationToken));
            }

            string blob = $"{manifest.Key}/{manifest.Version}/{hash}.zip";
            await using (FileStream upload = File.OpenRead(zip))
            {
                await store.SaveAsync(blob, upload, overrideExisting: true, cancellationToken);
            }

            return (hash, blob);
        }
        finally
        {
            File.Delete(zip);
        }
    }

    /// <summary>What a plugin whose package isn't in storage says, in the log and on the plugins page.</summary>
    public static string NotInStorage(string key, string version) =>
        $"The package of '{key}' {version} isn't in storage. Put the site's storage back, or upgrade the plugin with its package, this version or a newer one.";

    /// <summary>
    /// True when the row names a package in storage that isn't there, as when a site's database moved without its
    /// storage: an upgrade with that same version's package puts it back.
    /// </summary>
    public async Task<bool> MissingAsync(PluginInstallation row, CancellationToken cancellationToken) =>
        row.PackageBlob is not null && !await store.ExistsAsync(row.PackageBlob, cancellationToken);

    /// <summary>
    /// The plugin's folder on this node: the cached one when it came from the package the row names, else the package
    /// fetched from storage, checked against the row's hash, and unpacked in its place.
    /// </summary>
    public Task<string> FetchAsync(PluginInstallation row, CancellationToken cancellationToken) =>
        FetchAsync(row.Key, row.Version, row.PackageHash, row.PackageBlob!, cancellationToken);

    /// <summary>
    /// A version's folder on this node from its package in storage, by the package's name and hash: the installed one's,
    /// the previous one's (going back), or a rollout's (a new version every server tries before any switches).
    /// </summary>
    public async Task<string> FetchAsync(string key, string version, string? packageHash, string packageBlob, CancellationToken cancellationToken)
    {
        string folder = Path.Combine(options.Value.PluginsRoot, key, version);
        if (await MarkedAsync(folder, packageHash, cancellationToken))
        {
            return folder;
        }

        string zip = Path.Combine(Path.GetTempPath(), $"abp-plugin-package-{Guid.NewGuid():N}.zip");
        string unpacked = folder + ".incoming-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            await using (Stream? source = await store.GetOrNullAsync(packageBlob, cancellationToken))
            {
                if (source is null)
                {
                    throw new PluginPackageException(NotInStorage(key, version), mismatch: false);
                }

                await using FileStream write = File.Create(zip);
                await source.CopyToAsync(write, cancellationToken);
            }

            string hash;
            await using (FileStream read = File.OpenRead(zip))
            {
                hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(read, cancellationToken));
            }

            if (!string.Equals(hash, packageHash, StringComparison.OrdinalIgnoreCase))
            {
                throw new PluginPackageException(
                    $"The package of '{key}' {version} in storage isn't the one installed (its hash doesn't match), so it isn't loaded.", mismatch: true);
            }

            await ZipFile.ExtractToDirectoryAsync(zip, unpacked, cancellationToken);
            await File.WriteAllTextAsync(Path.Combine(unpacked, Marker), hash, cancellationToken);
            return Replace(folder, unpacked);
        }
        finally
        {
            File.Delete(zip);
            if (Directory.Exists(unpacked))
            {
                Directory.Delete(unpacked, recursive: true);
            }
        }
    }

    /// <summary>
    /// A plugin's manifest and messages from its stored package, which every node reaches, without
    /// unpacking the rest: from this node's folder when it was unpacked from that package, else from storage.
    /// </summary>
    public async Task<PluginManifestFiles> ReadManifestAsync(PluginInstallation row, CancellationToken cancellationToken)
    {
        string folder = Path.Combine(options.Value.PluginsRoot, row.Key, row.Version);
        if (await MarkedAsync(folder, row.PackageHash, cancellationToken))
        {
            return PluginManifestFiles.FromFolder(folder);
        }

        await using Stream source = await store.GetOrNullAsync(row.PackageBlob!, cancellationToken)
            ?? throw new PluginPackageException(NotInStorage(row.Key, row.Version), mismatch: false);
        await using MemoryStream zip = new();
        await source.CopyToAsync(zip, cancellationToken);
        zip.Position = 0;
        return PluginManifestFiles.FromZip(zip);
    }

    /// <summary>Marks a folder as unpacked from a package (when this node installed it, the folder is already there).</summary>
    public static Task MarkAsync(string folder, string hash, CancellationToken cancellationToken) =>
        File.WriteAllTextAsync(Path.Combine(folder, Marker), hash, cancellationToken);

    /// <summary>Whether the folder was unpacked from the package with this hash: its mark says so, under its name or a former one.</summary>
    private static async Task<bool> MarkedAsync(string folder, string? hash, CancellationToken cancellationToken)
    {
        foreach (string name in (string[])[Marker, .. OldMarkers])
        {
            string marker = Path.Combine(folder, name);
            if (File.Exists(marker))
            {
                return (await File.ReadAllTextAsync(marker, cancellationToken)).Trim() == hash;
            }
        }

        return false;
    }

    public async Task DeleteAsync(string? blob, CancellationToken cancellationToken)
    {
        if (blob is not null)
        {
            await store.DeleteAsync(blob, cancellationToken);
        }
    }

    /// <summary>
    /// The unpacked copy takes the folder's place, and its path is returned. A folder a loaded version still holds (an
    /// earlier load of the same version) can't go: the copy then goes beside it, as a fresh folder of its own.
    /// </summary>
    private static string Replace(string folder, string unpacked)
    {
        if (Directory.Exists(folder))
        {
            try
            {
                Directory.Delete(folder, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                folder += "-" + DateTime.UtcNow.Ticks;
            }
        }

        Directory.CreateDirectory(Path.GetDirectoryName(folder)!);
        Directory.Move(unpacked, folder);
        return folder;
    }
}

/// <summary>
/// Keeps each node's plugins in line with the plugins table: every <c>PluginHost:ReconcileSeconds</c> (15), this server
/// says it's there (<see cref="PluginServer"/>), and what another node installed, upgraded, disabled or uninstalled
/// happens here too, and what couldn't load at start (storage out of reach) is tried again. Every
/// <c>PluginHost:AnswerSeconds</c> (2) it answers the rollouts other servers started (<see cref="PluginManager.AnswerRolloutsAsync"/>).
/// Stopping, it says it's gone, so no rollout waits for it.
/// </summary>
public sealed class PluginReconciler(PluginManager manager, PluginRolloutStore servers, IConfiguration configuration, ILogger<PluginReconciler> logger) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        TimeSpan every = TimeSpan.FromSeconds(Math.Max(5, configuration.GetValue("PluginHost:ReconcileSeconds", 15)));
        TimeSpan answer = TimeSpan.FromSeconds(Math.Clamp(configuration.GetValue("PluginHost:AnswerSeconds", 2), 1, every.TotalSeconds));
        // The heartbeat runs apart from the work, so a server busy loading or migrating is still seen as there.
        return Task.WhenAll(
            LoopAsync(every, stoppingToken, servers.BeatAsync, "Saying this server is there failed"),
            LoopAsync(answer, stoppingToken, async token =>
            {
                await manager.AnswerRolloutsAsync(token);
                if (DateTime.UtcNow >= _due)
                {
                    _due = DateTime.UtcNow + every;
                    await manager.ReconcileAsync(token);
                }
            }, "Answering rollouts or bringing plugins in line with the table failed"));
    }

    private DateTime _due = DateTime.UtcNow;

    private async Task LoopAsync(TimeSpan every, CancellationToken stoppingToken, Func<CancellationToken, Task> round, string failed)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await Task.Delay(every, stoppingToken);
                try
                {
                    await round(stoppingToken);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    // Whatever it was (a storage call's own timeout included), the next round tries again.
                    logger.LogError(ex, "{What}; it runs again shortly.", failed);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        try
        {
            await servers.LeaveAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "This server's row couldn't be removed; the others stop waiting for it once it's quiet.");
        }
    }
}
