using AbpPlugin.Packaging;
using Volo.Abp.Domain.Entities;

// The host's entity, in the platform's namespace until the host becomes a module of its own.
namespace AbpPlugin.Hosting;

public enum PluginState
{
    Installed,
    Enabled,
    Disabled,
    Failed,
}

public class PluginInstallation : Entity<Guid>
{
    protected PluginInstallation()
    {
    }

    public PluginInstallation(Guid id, string key, string name, string version, bool isSystem, string installPath)
        : base(id)
    {
        Key = key;
        Name = name;
        Version = version;
        IsSystem = isSystem;
        InstallPath = installPath;
        InstalledAt = UpdatedAt = DateTime.UtcNow;
        State = PluginState.Installed;
    }

    public string Key { get; private set; } = null!;
    public string Name { get; set; } = null!;
    public string Version { get; set; } = null!;
    public bool IsSystem { get; set; }
    public PluginState State { get; set; }
    /// <summary>Where it's loaded from on the node that last wrote the row; each node keeps its own copy.</summary>
    public string InstallPath { get; set; } = null!;

    /// <summary>The SHA-256 of its package in storage; null for a system plugin, which comes from the image.</summary>
    public string? PackageHash { get; set; }

    /// <summary>Its package's name in the "plugins" store.</summary>
    public string? PackageBlob { get; set; }

    public DateTime InstalledAt { get; private set; }
    public DateTime UpdatedAt { get; set; }
    public string? LastError { get; set; }

    /// <summary>
    /// What its package's signature showed when it went in: a release key, a trusted publisher, a key the site
    /// didn't know, or none; null for one installed before plugins were signed.
    /// </summary>
    public string? SignatureKind { get; set; }

    /// <summary>Who signed it, as the site knew the key then.</summary>
    public string? Signer { get; set; }

    public string? SignerKeyId { get; set; }

    /// <summary>For a countersigned one, the id of the root that countersigned it, so dropping that root shows it untrusted.</summary>
    public string? CountersignerKeyId { get; set; }

    /// <summary>
    /// The version it was upgraded from, kept until the next upgrade succeeds, so an admin can go back to it
    /// (<see cref="PluginManager.GoBackAsync"/>); null when there's none to go back to.
    /// </summary>
    public string? PreviousVersion { get; set; }

    public string? PreviousPackageHash { get; set; }

    /// <summary>The previous version's package in the "plugins" store, kept beside the installed one's.</summary>
    public string? PreviousPackageBlob { get; set; }

    /// <summary>
    /// True when the upgrade to the installed version applied migrations of its own: going back leaves the plugin's
    /// tables as this version made them, which the previous one may not run on.
    /// </summary>
    public bool UpgradeMigrated { get; set; }

    /// <summary>
    /// A version that didn't stay: one a server couldn't load, so every server went back, or one an admin went back
    /// from. It isn't taken by itself again; an admin may still install it, which clears this.
    /// </summary>
    public string? HeldVersion { get; set; }

    /// <summary>Why <see cref="HeldVersion"/> didn't stay, for people: the server and what it said, or the admin's going back.</summary>
    public string? HeldReason { get; set; }

    public DateTime? HeldAt { get; set; }

    /// <summary>Whether a previous version's package is kept to go back to.</summary>
    public bool CanGoBack => PreviousPackageBlob is not null && PreviousVersion is not null;

    public void Signed(PluginSignatureCheck check) =>
        (SignatureKind, Signer, SignerKeyId, CountersignerKeyId) = (check.Kind, check.Signer, check.KeyId, check.RootKeyId);

    /// <summary>Marks a version as one that didn't stay (<see cref="HeldVersion"/>).</summary>
    public void Hold(string version, string reason) =>
        (HeldVersion, HeldReason, HeldAt) = (version, Truncate(reason, 2000), DateTime.UtcNow);

    /// <summary>Clears the hold once a version at or past the held one is installed.</summary>
    public void ClearHoldUpTo(string version)
    {
        if (HeldVersion is not null && SemanticVersion.Parse(HeldVersion) <= SemanticVersion.Parse(version))
        {
            (HeldVersion, HeldReason, HeldAt) = (null, null, null);
        }
    }

    /// <summary>The row's fields as they are, to put back when a version doesn't stay.</summary>
    internal PluginRowState Remember() =>
        new(Name, Version, State, InstallPath, PackageHash, PackageBlob, LastError, SignatureKind, Signer, SignerKeyId, CountersignerKeyId,
            PreviousVersion, PreviousPackageHash, PreviousPackageBlob, UpgradeMigrated, HeldVersion, HeldReason, HeldAt);

    internal void Restore(PluginRowState s) =>
        (Name, Version, State, InstallPath, PackageHash, PackageBlob, LastError, SignatureKind, Signer, SignerKeyId, CountersignerKeyId,
            PreviousVersion, PreviousPackageHash, PreviousPackageBlob, UpgradeMigrated, HeldVersion, HeldReason, HeldAt) =
        (s.Name, s.Version, s.State, s.InstallPath, s.PackageHash, s.PackageBlob, s.LastError, s.SignatureKind, s.Signer, s.SignerKeyId,
            s.CountersignerKeyId, s.PreviousVersion, s.PreviousPackageHash, s.PreviousPackageBlob, s.UpgradeMigrated, s.HeldVersion, s.HeldReason, s.HeldAt);

    private static string Truncate(string text, int max) => text.Length <= max ? text : text[..(max - 1)] + "…";
}

/// <summary>A plugin row's fields at one moment (<see cref="PluginInstallation.Remember"/>).</summary>
internal sealed record PluginRowState(
    string Name, string Version, PluginState State, string InstallPath, string? PackageHash, string? PackageBlob, string? LastError,
    string? SignatureKind, string? Signer, string? SignerKeyId, string? CountersignerKeyId,
    string? PreviousVersion, string? PreviousPackageHash, string? PreviousPackageBlob, bool UpgradeMigrated,
    string? HeldVersion, string? HeldReason, DateTime? HeldAt);
