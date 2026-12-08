# Changelog

All notable changes to AbpPlugin are written here. The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and the packages follow
[Semantic Versioning](https://semver.org/spec/v2.0.0.html): before 1.0, a minor version may change the API.

## [Unreleased]

## [0.6.0] - 2026-12-08

Unattended upgrades take the server's release keys too (ADR 0003, amendment). No migration, and nothing changes
for an admin's upgrade. `@abpjs/plugin-web` moves to 0.6.0 with the packages, unchanged.

### Changed

- **Unattended upgrades take the server's release keys too** (ADR 0003, amendment). A version signed with one of the
  server's release keys (the host application's built in, and `PluginHost:ReleaseKeys`) is taken unattended as a
  countersigned one is, when it asks for nothing more; before, it waited for an admin as "not countersigned", so a
  host's own extensions never updated by themselves. A publisher's key alone still waits. `PluginAsks.NotCountersigned`
  keeps its value and now says both.

### Added

- **`PluginTrust.MayTakeUnattended(check)`**: whether a signature lets an update in unattended.
- The returned row's `SignatureKind` (`release` or `marketplace`) says which let it in, for the host's audit, and
  AbpPlugin logs it.

## [0.5.0] - 2026-11-30

Updates a host takes by itself (ADR 0003). Nothing changes for an upgrade as before, and there's no migration.
`@abpjs/plugin-web` moves to 0.5.0 with the packages, unchanged.

### Added

- **Unattended upgrades.** `PluginManager.UpgradeAsync(key, path, PluginUpgradeOptions)` with `Unattended = true`
  takes a version only when it's newer, not held, countersigned, and asks for nothing the installed version didn't:
  nothing new, changed or gone in its manifest but fewer entries and other words for people; no migration, endpoint,
  recurring job, event handled, seeder or extension point implemented, and no page check dropped, in its code. All of
  it is checked on the server running the upgrade before the package is stored or any rollout starts. Otherwise it
  throws `PluginUpdateWaitsException` with the `PluginAsk`s (kinds in `PluginAsks`), the plugin stays as it was, and the
  version isn't held.
- **`PluginUpgradeOptions.ExpectedVersion`**: the version the caller decided on; a package of another is refused.
- **`PluginManifestChanges.AsksMore(installed, next)`**: what a new manifest asks for beside the installed one, for a
  host to show its admins.
- The sample's upgrade route takes `?unattended=true` and `?expected=`; the sample plugin built with `-p:SampleMore=true` adds a job and
  a migration, for the tests.

## [0.4.0] - 2026-11-29

Upgrades on every server or none, and going back. A host's migration adds seven columns and three tables (Upgrading,
below). `@abpjs/plugin-web` moves to 0.4.0 with the packages, unchanged.

### Added

- **The version before is kept.** An upgrade keeps the version it replaced and its package
  (`PluginInstallation.PreviousVersion`, `PreviousPackageHash`, `PreviousPackageBlob`) until the next upgrade succeeds,
  and records whether it migrated the plugin's tables (`UpgradeMigrated`).
- **Going back.** `PluginManager.GoBackAsync(key, evenIfMigrated, reason)` goes back to that version, on every server
  or none, and holds the version gone back from. One that migrated as it came in is gone back from only with
  `evenIfMigrated` (`PluginMigratedException` otherwise). It works in safe mode, changing the table only.
- **Every server or none.** An upgrade takes the site's rollout lock and moves every server seen lately: each first
  loads the new version and lets it go again, then, once all could, the server running it migrates and switches, and
  the others switch at once. A server that can't load it refuses it before any switches; one that can't switch sends
  every server back to the version before. Either way the call throws `PluginRolloutException` (`WentBack` says which)
  and the row's `HeldVersion`, `HeldReason` and `HeldAt` name the version and why. Installing a held version again
  clears the hold.
- **Servers and rollouts on record.** `PluginServer` (each server says it's there every round, and goes as it stops),
  `PluginRollout` and `PluginRolloutAnswer`; `PluginManager.RolloutsAsync(key)` gives a plugin's history.
- **Settings:** `PluginHost:AnswerSeconds` (2), `PluginHost:RolloutSeconds` (120) and `PluginHost:ServerName`.
- **`PluginInstallChecks.ForAnotherServer`**, true while a host's `IPluginInstallCheck` runs on a server trying a
  version for another server's rollout: a check that's the site's decision (an advisory, a policy, an admin's consent)
  was made where the rollout started, and may let it through.

### Changed

- **Enabling, disabling and removing a plugin, and a server's start, take the rollout lock**, so no whole-row write of
  theirs undoes a rollout's. A server starting while a rollout runs waits for it to end.
- **The reconciler can't stop on a storage call's own timeout**: any failure of a round but the server stopping is
  logged and tried again.
- **A server's notes about the version it loads** (its folder, why it isn't running, that it failed) are written only
  while the row still names that version, so they can't undo a rollout another server made meanwhile.
- **A system plugin upgraded from the image** drops a version kept from an upgrade by package: it isn't the one before.

### Upgrading

- **The host's migration:** seven nullable or defaulted columns on the plugins table (`PreviousVersion`,
  `PreviousPackageHash`, `PreviousPackageBlob`, `UpgradeMigrated`, `HeldVersion`, `HeldReason`, `HeldAt`) and the tables
  `plugin_servers`, `plugin_rollouts` and `plugin_rollout_answers`, from `ConfigurePlugins`. The context needn't declare
  their sets. Add a migration as for any change to the model.
- **Keep every server's package where the others reach it**, as before: the others fetch a new version from storage to
  try it. A server that can't reach it refuses the upgrade.
- **An upgrade's call now waits** for the other servers' answers: seconds, and at most `PluginHost:RolloutSeconds` for
  each stage. Behind a proxy with a shorter timeout, raise it for the upgrade's route.
- **Storage copies and backups** that list the packages in storage from the plugins table should list
  `PreviousPackageBlob` too.

## [0.3.0] - 2026-11-27

Countersigned packages: a site that trusts a countersigning authority's root (a marketplace) takes the packages it
countersigned as their certified publisher's, without the publisher's key added by hand. One column for the host's
migration (Upgrading, below). `@abpjs/plugin-web` moves to 0.3.0 with the packages, unchanged.

### Added

- **Countersigned packages.** `AbpPlugin.Packaging`'s `PluginCountersignature` certifies a publisher's key
  (`PluginKeyCertificate`), countersigns a signed package (`PluginCountersignatureFile`, the format's `Countersignature`
  file, left out of the digest) and checks the whole chain against a site's roots. The format names the file and the
  labels its texts start with (`Countersignature`, `CertificatePrefix`, `CountersignaturePrefix`).
- **A fourth kind of signature, `marketplace`.** `PluginTrust` trusts the roots in `PluginHost:CountersignerRoots` (the
  setting the profile names, `CountersignerRootsSetting`) and the profile's `CountersignerRoots`. A package whose chain
  holds goes in as its certified publisher's (the signer is the publisher's slug), when the countersignature names its
  own app ID and version and the app ID is that publisher's. One whose countersignature names a trusted root but doesn't
  hold is refused; one by an authority the site doesn't trust is checked as before.
- **Upgrades keep the certified publisher:** a plugin installed countersigned takes a later version countersigned for
  the same publisher, whatever key signed it, or one signed by the same key; never another publisher's.
- **The countersigning root is recorded** with each plugin installed countersigned (`PluginInstallation.CountersignerKeyId`),
  so `PluginTrust.TrustedAsync` shows it untrusted once the operator drops that root.
- **Every field is signed**, the names people are shown among them (the certificate's publisher name, the
  countersignature's signer), and no field may hold a line break. The certificate is the countersigning root's own.

### Upgrading

- **One column for the host's migration:** `CountersignerKeyId` on the plugins table (nullable, 16 characters), from
  `ConfigurePlugins`. Add a migration as for any change to the model.
- **Countersigned packages and older sites.** A site's digest leaves the countersignature out only from this version, or
  where its host's format already named the file in `Unsigned`. An older one that didn't counts it, and refuses a
  countersigned package as changed since it was signed, even from a publisher whose key its admins trusted. An authority
  serves countersigned packages to sites on 0.3.0 or later, or keeps the plain package for the others.

## [0.2.1] - 2026-11-14

No change to the code: `@abpjs/plugin-web` is published from the release workflow now.

### Changed

- `@abpjs/plugin-web` goes to npm from the v-tag release, through npm's Trusted Publishing, with provenance, beside the
  NuGet packages. `scripts/check-release.sh` checks that its version is the packages' version.
- [docs/abp-layers.md](docs/abp-layers.md): where ABP's module layers are in AbpPlugin, for ABP developers.

## [0.2.0] - 2026-11-14

Plugins' screens of their own: a server package that serves their browser bundles and lists them, and an npm package
for the page. `AbpPlugin`, `AbpPlugin.Sdk`, `AbpPlugin.Packaging`, `AbpPlugin.Build` and `AbpPlugin.Sign` don't change.

### Added

- `AbpPlugin.Web`, plugins' web parts ([docs/web.md](docs/web.md)): `AbpPluginWebModule`, and `MapPluginWeb`, which
  serves each enabled plugin's browser bundle from the folder its version is installed in
  (`/plugins-web/{key}/{folder}/{**file}`, every installed version's, nothing outside `web/`, `Cache-Control:
  no-cache`) and lists the enabled plugins' Module Federation remotes (`/api/plugins-web/remotes`). An application adds
  its own sections to each plugin in the list, or leaves one out, with `IPluginWebSections`; `PluginWebRemotes` gives the
  remotes to an application that builds its own list; `MapPluginPartFiles` serves another folder of the plugins the
  same way; `PluginWebOptions` sets the prefix, the folder and the cache header.
- `@abpjs/plugin-web`, the browser package beside it (npm): `createPluginLoader` registers the listed remotes
  with Module Federation's runtime and loads what they expose, sharing the application's own modules;
  `fetchPluginRemotes` reads the list; `/react` gives each exposed component as a React lazy component, dropped when
  its remote changes.
- The sample plugin has a web part (`samples/AbpPlugin.Sample/web`, its page as `./Page`), and the sample host a page
  that shows the enabled plugins' pages; `/sample/sign-in` signs the page in. The sample's `ping` gives its version.

## [0.1.1] - 2026-11-14

### Added

- `PluginPackageFormat.Unsigned`: files at a package's root that the digest leaves out besides the signature and the
  marks, for ones added after the publisher signed, such as a marketplace's countersignature. Without it, a
  countersigned package never matched its signature once unpacked.

### Fixed

- The digest leaves out a format's former marks (`FormerMarkers`) as it leaves out the mark, so a folder a host
  unpacked under a former mark's name still matches its signature.

## [0.1.0] - 2026-11-14

The first release: the plugin host Toda had built in, as five packages with neutral names and AbpPlugin's own package
format by default. Toda moves onto them keeping its own names ([moving onto AbpPlugin](docs/moving-onto-abp-plugin.md)).

### Added

- `AbpPlugin`, the host:
  - `AbpPluginModule`, on ABP's ASP.NET Core, EF Core and blob storing modules and `AbpClusterModule`. It registers the
    seams' defaults, the plugins' reconciler and the recurring jobs' scheduler.
  - `PluginManager`: `StartAsync` (system plugins from `PluginHostOptions.SystemPluginFolders` installed or upgraded,
    then every enabled plugin loaded, under a lock servers share), `InstallAsync` (a folder or a zip), `UpgradeAsync`
    (the new version beside the old, migrated, then swapped in one step), `EnableAsync`, `DisableAsync` (the code
    unloaded), `UninstallAsync` (schema and data kept), `ReconcileAsync`, `ListAsync`, `FindAsync`, `StopAllAsync`.
  - `PluginTrust`: release keys (`PluginHost:ReleaseKeys` and the application's own), trusted publishers
    (`AddPublisherAsync`, `RemovePublisherAsync`, `PublishersAsync`), the admins' switch for unsigned plugins
    (`SetAllowUnsignedAsync`, only where `PluginHost:AdminsMayAllowUnsigned` lets them), and the rules: a package whose
    files changed after signing never goes in, system plugins and the application's own publishers need a release key,
    an upgrade keeps the plugin's signer.
  - `PluginRuntime`: the enabled plugins, `LeaseExtensions<T>` for extension points, `GetContributions` from
    manifests, `Generation`, and `GetUnloadReport`, which shows whether released versions were collected.
  - `MapPluginEndpoints`: `/api/plugins/{key}/{**path}`, matched against each plugin's own endpoints. Signed-in callers
    only, except under `public/`, where `PublicCalls` caps a body at 1 MB and calls at 120 a minute from an address and
    3000 a minute for the plugin.
  - Each plugin version in a collectible `PluginLoadContext` with its own DI container, sharing the host's assemblies.
    Plugin calls (endpoints, jobs, event handlers) in one unit of work with the server's (`PluginCalls`).
  - Plugins' settings (`PluginSettingsStore`), files (blob container `plugin-files`, recorded in `plugin_files`),
    secrets (Data Protection, a purpose per plugin), packages (blob container `plugins`), manifests and texts as
    installed (`plugin_manifests`), events (`PluginEventDelivery`) and recurring jobs (`PluginJobScheduler`, on Cronos).
  - The seams `IPluginCaller`, `IPluginCallLimits`, `IPluginInstallCheck`, `IPluginChanges` and `IPluginJobSlots`,
    with defaults for one server (`PluginHostDefaults`), and the services plugins get (`PluginHostServiceOptions`,
    with `IEventPublisher` and `IOutboundHttp` by default).
  - `IPluginsDbContext` and `PluginsModel.ConfigurePlugins`: the tables `plugins`, `plugin_publishers`,
    `plugin_trust`, `plugin_files`, `plugin_manifests` and `plugin_settings`, in the host application's context.
  - `PluginHostOptions` (`PluginsRoot`, `SystemPluginFolders`, `ModuleVersions`, `SafeMode`) and `PluginHostProfile`
    (the application's name in messages, secrets' purpose, manifest sections, entry runners, shared assemblies and
    their former names, former keys and modules, pinned schemas, built-in release keys, its own publishers).
- `AbpPlugin.Sdk`: `PluginEntry`, `PluginContext`, `IPluginServices` (`AddDbContext`, `AddSeeder`,
  `AddEventHandler`, `AddLocalEventHandler`, `AddRecurringJob`, `AddExtension`, `AddEndpoint`, `AddPublicEndpoint`,
  `AddHealthCheck`), `PluginDbContext` with `PluginSchemaNames` and `UsePluginSchema`, `IPluginEndpoint`,
  `PluginRequest`, `PluginResults`, `IPluginJson`, `IPluginSettings` with typed extensions, `IPluginFiles`,
  `ISecretProtector`, `IEventPublisher`, `IEventHandler<T>`, `ILocalEventHandler<T>`, `IRecurringJob`,
  `IPluginSeeder`, `IPluginHealthCheck`, `IPluginContributions`, `IPluginUnitsOfWork`, `PluginUnitOfWorkAttribute`,
  `IOutboundHttp`, `AppIds` and `ToleratesOlderHostsAttribute`.
- `AbpPlugin.Packaging`, on .NET's own assemblies only: `PluginPackageFormat` (AbpPlugin's names by default:
  `plugin.json`, `plugin-signature.json`, `.plugin-package`, `abp-plugin-signature/1`, `.zip`; an application sets its
  own), `PluginSignature` (keys, key IDs, the digest, signing and verifying), `PluginSignatureFile`,
  `PluginPackageManifest`, `SemanticVersion` with ranges, `PluginException`, and `PluginSigningTool`, the signing
  tool's commands for `abp-plugin-sign` and for an application's own tool in its own format.
- `AbpPlugin.Build`: targets that pack a plugin after its build into `artifacts/plugins/{key}-{version}/` and
  `artifacts/{key}-{version}.zip` (its assembly and symbols, its manifest with the version, its web and phone bundles,
  its texts and its docs, the host's assemblies left out), sign it when given a key, and build its web part when asked.
- `AbpPlugin.Sign`, the .NET tool `abp-plugin-sign`: `keygen`, `sign`, `verify` and `keyid`.
- A sample host (`samples/AbpPlugin.SampleHost`) with its migration `AbpPlugin010`, a sample plugin on the SDK alone
  (`samples/AbpPlugin.Sample`), unit tests, and host tests on PostgreSQL that install, upgrade, unload, enable and
  remove the sample plugin, and refuse unsigned, unknown and changed packages.

### Known gaps

What the host keeps but leaves to the application, for a later version or for each application:

- No HTTP API or pages for administration: an application maps `PluginManager` and `PluginTrust` to its own routes,
  as the sample's `SampleAdmin` does.
- Plugins' health checks, web bundles, manifest sections and texts are kept, not shown or served: the application reads
  them from `PluginRuntime` and `plugin_manifests`.
- No HTTP API for plugins' settings: the application maps `PluginSettingsStore`, letting anyone signed in read keys
  under `shared.` and only its admins the rest.
- No purge: a removed plugin's schema and data stay until someone drops them.
- The default `IOutboundHttp` is a plain client: it doesn't refuse private or loopback addresses. An application whose
  plugins call addresses people type exposes one of its own.
