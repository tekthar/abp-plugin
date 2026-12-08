# Hosting

How an ABP application hosts plugins: the module, the tables, starting, the endpoints, storage, settings, which
packages go in, administration, the seams, and what an application wires up itself. `samples/AbpPlugin.SampleHost` is
a complete host to read beside this.

## The module and the tables

Depend on `AbpPluginModule`, map the host's tables in your context, and say your context replaces the host's. The host
keeps packages and plugins' files in ABP blob storing, so configure a provider too. From the sample host:

```csharp
using AbpPlugin;
using AbpPlugin.Hosting;
using Microsoft.EntityFrameworkCore;
using Volo.Abp;
using Volo.Abp.Autofac;
using Volo.Abp.BlobStoring;
using Volo.Abp.BlobStoring.FileSystem;
using Volo.Abp.Data;
using Volo.Abp.EntityFrameworkCore;
using Volo.Abp.Modularity;

[DependsOn(typeof(AbpAutofacModule), typeof(AbpBlobStoringFileSystemModule), typeof(AbpPluginModule))]
public class MyHostModule : AbpModule
{
    public override void ConfigureServices(ServiceConfigurationContext context)
    {
        context.Services.AddAbpDbContext<MyDbContext>(options => options.ReplaceDbContext<IPluginsDbContext>());
        Configure<AbpDbContextOptions>(options => options.UseNpgsql());
        Configure<AbpBlobStoringOptions>(options => options.Containers.ConfigureDefault(container =>
            container.UseFileSystem(fileSystem => fileSystem.BasePath = "/var/lib/my-app/blobs")));
        Configure<PluginHostOptions>(options => options.PluginsRoot = "/var/lib/my-app/plugins");
    }

    public override void OnApplicationInitialization(ApplicationInitializationContext context)
    {
        IApplicationBuilder app = context.GetApplicationBuilder();
        app.UseRouting();
        app.UseAuthentication();   // your application's sign-in
        app.UseAuthorization();
        app.UseEndpoints(endpoints => endpoints.MapPluginEndpoints());
    }
}

[ConnectionStringName("Default")]
public class MyDbContext(DbContextOptions<MyDbContext> options) : AbpDbContext<MyDbContext>(options), IPluginsDbContext
{
    public DbSet<PluginInstallation> Plugins => Set<PluginInstallation>();
    public DbSet<PluginPublisher> PluginPublishers => Set<PluginPublisher>();
    public DbSet<PluginTrustSettings> PluginTrustSettings => Set<PluginTrustSettings>();
    public DbSet<PluginFileRecord> PluginFiles => Set<PluginFileRecord>();
    public DbSet<PluginManifestRecord> PluginManifests => Set<PluginManifestRecord>();
    public DbSet<PluginSettingRecord> PluginSettings => Set<PluginSettingRecord>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.HasDefaultSchema("plugins");
        PluginsModel.ConfigurePlugins(modelBuilder);
    }
}
```

`ConfigurePlugins` maps the tables in the context's default schema (the sample's is `plugins`):

| Table | Holds |
|---|---|
| `plugins` | one row per installed plugin: key, name, version, state, whether it's a system plugin, its folder, its package's hash and name in storage, what its signature showed, the last error; the version before its last upgrade and that version's package, whether the upgrade migrated; a version that didn't stay, and why |
| `plugin_publishers` | the publishers the site's admins trust: key ID, name, public key, who added it and when |
| `plugin_trust` | the admins' switch for unsigned plugins, one row |
| `plugin_files` | each plugin's files as last saved: name, size, SHA-256 |
| `plugin_manifests` | each plugin's manifest and texts as installed, kept after it's removed while its data stays |
| `plugin_settings` | plugins' settings by key, as `jsonb` |
| `plugin_servers` | the servers running the host: an ID for each one's life, its name, when it started and was last seen |
| `plugin_rollouts` | each upgrade and going back: the plugin, from and to which version, its package, the server that started it, where it got to and why it stopped |
| `plugin_rollout_answers` | each server's answer to each stage of a rollout: done, or what stopped it |

Your migrations make them, as they make your own tables: `dotnet ef migrations add AbpPlugin010` after adding the
mapping. The sample's `Migrations` folder holds just that. On each new version, add a migration the same way. The
context needn't declare `PluginServers`, `PluginRollouts` and `PluginRolloutAnswers`: `IPluginsDbContext` reaches them
through `Set<T>()`.

The host's tables, the plugins' schemas and the start and migration locks all use the database
`ConnectionStrings:Default` names. Plugins' tables must be on that database, so a plugin's call can commit with the
server's in one transaction.

## Starting

The module doesn't load plugins by itself. Once the application is initialized and its migrations have run, call
`PluginManager.StartAsync`, as the sample's `Program.cs` does:

```csharp
WebApplicationBuilder builder = WebApplication.CreateBuilder(args);
builder.Host.UseAutofac();
await builder.AddApplicationAsync<MyHostModule>();

WebApplication app = builder.Build();
await app.InitializeApplicationAsync();
await MigrateAsync(app.Services);   // your migrations, the host's tables among them
await app.Services.GetRequiredService<PluginManager>().StartAsync();
await app.RunAsync();
```

`StartAsync` installs or upgrades the system plugins in `PluginHostOptions.SystemPluginFolders`, records the manifest
of any plugin that has none recorded, and loads every enabled plugin (and retries system plugins that failed before).
Servers starting together take turns, under a lock they share. A plugin that can't load is logged and doesn't stop the
start.

The module also runs two hosted services: `PluginReconciler`, which brings this server in line with the plugins table
every `PluginHost:ReconcileSeconds`, and `PluginJobScheduler`, which runs plugins' recurring jobs.
`PluginManager.StopAllAsync` stops and unloads every plugin on this server, each given up to 10 seconds to finish what
it's doing.

## Endpoints

`MapPluginEndpoints(prefix = "/api/plugins")` maps `{prefix}/{key}/{**path}`, any method. Each request is matched
against the enabled plugin's own endpoints, by method and pattern, here rather than in ASP.NET Core's routing tables, so
nothing in MVC's caches holds a plugin's types after it unloads.

| Answer | When |
|---|---|
| 404 | the plugin isn't enabled, or none of its endpoints matches |
| 401 | the path isn't under `public/` and nobody is signed in |
| 413 | a public call's body is over 1 MB |
| 429 | a public call over its limits this minute, with `Retry-After: 60` |
| 503 | the plugin is stopping: being disabled or replaced by an upgrade |
| the endpoint's own | otherwise |

An exception from a plugin is answered as ABP answers one (its status code finder and error info), with no details or
stack trace; a 500 is logged with the plugin's key and the endpoint.

Endpoints under `public/` take anyone's call: a payment provider's webhook, a browser coming back from another site.
They run as no one. The host holds them to a body of 1 MB, to 120 calls a minute from one address and to 3000 a minute
for the plugin, counted through `IPluginCallLimits`; the plugin checks what a call says.

If your sign-in reads a request's form body (an access token posted in a form), call `PublicCalls.Prepare` before
`UseAuthentication`. A public call's body is then capped and kept readable, so the plugin gets the bytes exactly as
they were sent, as a signature over them needs:

```csharp
app.Use((http, next) =>
{
    PublicCalls.Prepare(http);
    return next(http);
});
```

`Prepare` recognizes public calls under `/api/plugins` only.

## Storage

| Where | What |
|---|---|
| Blob container `plugins` | the packages admins install, as `{key}/{version}/{sha256}.zip`; every server fetches a plugin from here |
| Blob container `plugin-files` | plugins' own files, as `{key}/{name}`, each recorded in `plugin_files` |
| `PluginHostOptions.PluginsRoot` | each server's own copy of installed versions, `{PluginsRoot}/{key}/{version}/`: fetched from the store when it's missing or isn't the package the table names, and checked against its hash before it's unpacked |
| The database | the host's tables in your context; each plugin's tables in its own schema |
| Data Protection | the keys plugins' secrets are protected with, under a purpose per plugin |

System plugins come from the server's own folders and never go to storage.

## Options

`PluginHostOptions`, set with `Configure<PluginHostOptions>`:

| Option | Default | What |
|---|---|---|
| `PluginsRoot` | `App_Data/plugins` beside the application | where this server keeps installed versions |
| `SystemPluginFolders` | none | folders, each one plugin's unpacked package, installed or upgraded at every start: the plugins that ship with the application |
| `ModuleVersions` | none | the application's modules and their versions, which plugins' manifests may require (`"requires": { "my-app": ">=2.0.0" }`) |
| `SafeMode` | false | only system plugins load, so a site a plugin breaks still starts and an admin can disable it |

The host reads no configuration key for `SafeMode`. Bind it to one your operators can set without a build, and name that
key in your profile's `SafeModeSetting`, so the host's refusal in safe mode tells admins which setting to turn off:

```csharp
Configure<PluginHostOptions>(options => options.SafeMode = context.Services.GetConfiguration().GetValue("App:SafeMode", false));
// with PluginHostProfile.Current = new() { SafeModeSetting = "App:SafeMode", ... }
```

## Settings

What operators set in configuration (`appsettings.json`, or the environment with `__` for `:`):

| Setting | Default | What |
|---|---|---|
| `ConnectionStrings:Default` | none, required | the database of the host's tables and plugins' schemas, and of the locks taken at start and while a plugin migrates |
| `PluginHost:ReleaseKeys` | none | release keys this server trusts beside the application's built-in ones: an array of public keys, PEM or base64 (`PluginHost__ReleaseKeys__0`). A private key here is ignored, with an error in the log |
| `PluginHost:AllowUnsignedSystem` | false | system plugins load, and packages under the application's own publishers go in, without a release key's signature: for a developer's machine, or an image its operator built |
| `PluginHost:AdminsMayAllowUnsigned` | false | whether the site's admins may allow unsigned plugins, and plugins signed by keys the site doesn't know. While it's off, their switch can't be turned on, and one turned on before counts as off |
| `PluginHost:ReconcileSeconds` | 15 | how often each server brings its plugins in line with the plugins table, and says it's there; at least 5. A server not seen for three rounds (at least 45 seconds) isn't waited for |
| `PluginHost:AnswerSeconds` | 2 | how often each server answers the rollouts other servers started; at least 1 |
| `PluginHost:RolloutSeconds` | 120 | how long the server running an upgrade or a going back waits for the others' answer to each stage; at least 10 |
| `PluginHost:ServerName` | the machine's name | the server's name in rollouts' messages: give each server of a site its own |
| `Plugins:{publisher}:{app}` | none | a plugin's own configuration, which it reads as `IConfiguration` (`Plugins__acme__ratings__ApiUrl` for `acme.ratings`) |

`AbpClusterOptions.KeyPrefix` (AbpCluster's) goes before the names of the locks the host takes. Keep it the same on
every server of a site.

In the Development environment, an upgrade may bring the version that's installed again: a rebuild of it, so a plugin's
author needn't bump the version for each try. Nowhere else.

## Which packages go in

`PluginTrust` checks every package before it's installed or upgraded, in this order:

1. **Files changed after signing.** A signed package whose files changed, were added or were removed since never goes
   in, whoever signed it and whatever the admins allow.
2. **The application's own publishers** (`PluginHostProfile.IsOwn`). A package under one needs a release key's
   signature, or no signature on a server with `PluginHost:AllowUnsignedSystem`. Anyone can name a plugin so, so a
   publisher's key or the admins' leave doesn't do.
3. **System plugins** (`"system": true` in the manifest, or from `SystemPluginFolders`) need a release key's signature,
   unless the server sets `PluginHost:AllowUnsignedSystem`.
4. **Upgrades keep their signer.** A plugin that went in signed by a release key or a trusted publisher takes only a
   version signed by that same key or by a release key, whether or not unsigned plugins are allowed.
5. **Signed by a release key or a trusted publisher:** in.
6. **Unsigned, or signed by a key the site doesn't know:** in only while `PluginHost:AdminsMayAllowUnsigned` is on and
   the admins allow unsigned plugins, and only when the installed version had no trusted signer. A plugin whose
   publisher's key was removed takes a new version again once the key is trusted again; the admins' leave doesn't do.

Release keys are the application's built-in ones (`PluginHostProfile.ReleaseKeys`) and those in
`PluginHost:ReleaseKeys`. Publishers are added by the site's admins, with the public key they got from the publisher
rather than from a package. Removing a publisher keeps their installed plugins running; no new version of theirs goes
in.

Each installed plugin's row says what its signature showed when it went in: `SignatureKind` (`release`, `publisher`,
`unknown`, `unsigned`), `Signer` and `SignerKeyId`. `PluginTrust.TrustedAsync(row)` says whether that signer is still
trusted.

## Administration

The host has no HTTP API of its own. Map these to your routes, for your admins only:

| Call | What |
|---|---|
| `PluginManager.ListAsync`, `FindAsync(key)` | the installed plugins' rows |
| `PluginManager.InstallAsync(path)` | installs a plugin from a folder or a zipped package |
| `PluginManager.UpgradeAsync(key, path)` | upgrades an installed plugin to a newer version, on every server or none (below); a disabled one stays disabled, its files and schema upgraded. The version before is kept, to go back to, until the next upgrade |
| `PluginManager.GoBackAsync(key, evenIfMigrated, reason)` | goes back to the version kept from the last upgrade, on every server or none, and holds the version gone back from. Refused when that version migrated the plugin's tables as it came in, unless `evenIfMigrated` |
| `PluginManager.RolloutsAsync(key)` | the plugin's upgrades and goings back, newest first: where each got to, and why it stopped |
| `PluginManager.DisableAsync(key)`, `EnableAsync(key)` | stops and unloads a plugin, or loads it again |
| `PluginManager.UninstallAsync(key)` | removes a plugin: its row and package go; its schema and data, its settings and files, and its recorded manifest (marked removed) stay. System plugins can be disabled, not removed |
| `PluginTrust.PublishersAsync`, `AddPublisherAsync(name, publicKey, by)`, `RemovePublisherAsync(keyId)` | the publishers the site trusts |
| `PluginTrust.AllowUnsignedAsync`, `SetAllowUnsignedAsync(allow)`, `AdminsMayAllowUnsigned` | the admins' switch, and whether the server lets them use it |

A refusal is a `PluginException` whose message says what to change: answer it as a 400 with that message. An install
whose plugin then fails to start isn't refused: its row comes back `Failed`, with the reason in `LastError`. An upgrade
whose new version a server can't load, or that fails to migrate or seed, throws `PluginRolloutException`, and the
installed version keeps running everywhere; one a server can't switch to once others have throws it too
(`WentBack`), with every server back on the version before. Either way the row's `HeldVersion` and `HeldReason` name
it. Going back past a migration throws `PluginMigratedException`: offer the admin to go back anyway.

### Upgrades: every server or none

An upgrade (and going back) takes the site's rollout lock, one at a time, and moves every server seen as each stage
starts. Enabling, disabling and removing a plugin, and a server's start, take the same lock, so none of them writes a
plugin's row while a rollout does: they wait for one under way. Each server says it's there on a loop of its own, so a
server busy loading or migrating is still waited for; one that stops (its row goes) or goes quiet isn't. Times are the
database's, not each server's.

1. **Trying.** The server running it loads the new version; every other server fetches its package, checks it against
   its own assemblies, modules, enabled plugins and the host's checks, loads it and lets it go again, and answers. A
   server that can't, or doesn't answer within `PluginHost:RolloutSeconds`, refuses it: no server switched, the new
   package goes from storage, and the version is held.
2. **Switching.** The server running it migrates and seeds the new version, switches to it, and writes the table,
   which keeps the version before. Every other server that runs the plugin switches at once and answers. One that
   can't, or a table that marks the version failed meanwhile, sends every server back to the version before, with the
   table as it was, and the version is held. Whether the upgrade migrated is told by the migrations' names in each
   version's code, not by what the database lacks, so a second try of a version that migrated still says so.

The version before stays in storage until the next upgrade succeeds. Going back to it holds the version gone back
from and drops the one before (there's nothing older to go back to). A held version isn't one a host takes by itself
(the host's own automatic updates); an admin may still install it, which clears the hold. Going back works in safe
mode, where it changes the table only, so a site a new version broke can go back before it starts normally. The data
stays as the newer version left it: no migration is undone. Going back is checked against the site's trust as a new
version is: a key the admins removed since, or unsigned packages turned off, refuse it.

### Updates the host takes by itself

A host that updates plugins by itself, on its admins' earlier word (a nightly job following a marketplace), upgrades
with `UpgradeAsync(key, path, new PluginUpgradeOptions { Unattended = true, ExpectedVersion = version })` (ADR 0003).
The version is taken only when it asks for nothing the installed one didn't; otherwise `PluginUpdateWaitsException`
lists what it asks for as `PluginAsk`s (`Kind` one of `PluginAsks`, with `Where` and `Item`), the plugin stays as it
was, and the version isn't held, so an admin can take it as usual. All of it is checked on the server running the
upgrade, before the package is stored or any rollout starts:

- **The version:** the one expected (`ExpectedVersion`, a package of another is refused), newer (not a rebuild or a
  restore), and not held.
- **The signature:** countersigned (`marketplace`) for that plugin and version, or signed with one of the server's
  release keys (`release`: the host application's built in, and `PluginHost:ReleaseKeys`), as a host signs its own
  extensions (`PluginTrust.MayTakeUnattended`). A publisher's key alone waits, even one that is a release key on
  another server. The row the upgrade returns says which let it in (`SignatureKind`, with `SignerKeyId` and
  `CountersignerKeyId`): put it in the host's audit, so its admins can tell the two apart.
- **The manifest,** strictly (`PluginManifestChanges.AsksMore`): no `system` flag turning on, no new module, no new web
  or server part; in other sections, no new entry (entries match by `key`, `id`, `name` or `slot`), no list of plain
  values gaining or losing any, no value changed or gone but the words people read and where things sit, no name given
  twice in two cases, and the personal-data map's entries matched whole (one gone counts). Fewer other entries,
  sections or modules ask for nothing.
- **The code,** loaded on this server and let go: no new migration, endpoint (public or not), recurring job (by type
  and schedule), event handled, seeder or extension point implemented, and no page's own check dropped.

Since it never migrates, going back from an unattended update never meets a moved schema. `PluginManifestChanges` is
public, for a host that shows admins what a version asks for before they take it. The sample's upgrade route takes
`?unattended=true` and `?expected=`.

The sample's `SampleAdmin.cs` maps them under `/admin`, with the package as the request's body, each call in a
unit of work of its own that isn't transactional (installing migrates the plugin, which needs connections of its own).
Its `GET /admin/plugins`, `POST /admin/plugins`, `POST /admin/plugins/{key}/upgrade`, `.../disable`, `.../enable`,
`DELETE /admin/plugins/{key}`, `POST /admin/publishers` and `PUT /admin/unsigned` show one way. It lets any signed-in
account call them; an application lets only its admins.

## The seams

The module registers a default for each; register your own in your module's `ConfigureServices`, which runs after
`AbpPluginModule`'s, and yours is the one used:

```csharp
context.Services.Replace(ServiceDescriptor.Singleton<IPluginCallLimits, MySiteLimits>());
context.Services.Replace(ServiceDescriptor.Singleton<IPluginJobSlots, MyJobSlots>());
```

| Seam | Give it when | Default |
|---|---|---|
| `IPluginCaller` | your accounts aren't ABP's current user | `CurrentUserPluginCaller`: ABP's current user, or nobody for the server itself |
| `IPluginCallLimits` | you run several servers, or count limits elsewhere | `InMemoryPluginCallLimits`: counted in this server's memory |
| `IPluginInstallCheck` | plugins declare things that must not clash (pages' keys, settings sections) | none: the host's own checks only |
| `IPluginChanges` | open pages should reload when plugins change | nobody is told |
| `IPluginJobSlots` | you run several servers | `OneServerPluginJobSlots`: claimed in this server's memory |

`IPluginInstallCheck.Check(manifest, enabled)` runs when a plugin is installed, upgraded or enabled, and on every
server as it tries a version another server is rolling out (then `PluginInstallChecks.ForAnotherServer` is true: a
check that's the site's decision, made where the rollout started, may let it through), against the
plugins enabled already, and throws a `PluginException` saying what to change. `IPluginChanges.Notify` runs after each
install, enable, disable, upgrade and removal.

## What plugins get from the host

A plugin's container holds its own services, the runtime's (its `PluginContext`, settings, files, secrets,
contributions, units of work, JSON, logging and its configuration section), and only the host services your
application exposes. Expose one in your module:

```csharp
Configure<PluginHostServiceOptions>(options =>
{
    options.Expose<IAccountLookup>();                                     // resolved from a host scope tied to the plugin's
    options.Expose<IReportCatalog>((hostScope, plugin) =>                 // or built per plugin
        new FilteredReports(hostScope.GetRequiredService<IReportCatalog>(), plugin.Key));
});
```

Each plugin scope has a host scope of its own, made with it and disposed with it.

Two services are exposed unless you expose your own of the same type:

| Service | Default |
|---|---|
| `IEventPublisher` | `PluginLocalEvents`: an event goes to every enabled plugin's handlers of its type, local and distributed alike, once the host's unit of work completes (at once when there's none) |
| `IOutboundHttp` | `PluginOutboundHttp`: the HTTP client factory's client named `AbpPlugin.Outbound`, with no rules. It doesn't refuse private or loopback addresses: if your plugins call addresses people type, expose one that does |

## Wiring plugins into the application

The host keeps what plugins register and declare. These are the application's to use:

- **Your events, to plugins.** Hand an event to the enabled plugins' handlers with `PluginEventDelivery.DeliverAsync`:
  the local handlers in the request after your change commits, the distributed ones from your outbox.

  ```csharp
  await delivery.DeliverAsync(typeof(OrderPlaced), order, local: true, alsoUncataloged: false, cancellationToken);
  ```

- **Extension points.** An interface in an assembly the host has (so host and plugin share its type) is an extension
  point. `PluginRuntime.LeaseExtensions<T>` gives your own implementations and every enabled plugin's; dispose the
  lease right after use, since it keeps those plugins in use.

  ```csharp
  await using ExtensionLease<IOrderTotals> lease = runtime.LeaseExtensions<IOrderTotals>(serviceProvider);
  foreach ((string? pluginKey, IOrderTotals totals) in lease.Items)
  {
      // pluginKey is null for your own
  }
  ```

- **Contributions in manifests.** `PluginRuntime.GetContributions("projects.feature@1")` gives every enabled plugin's
  items for that point, from their manifests, as JSON. Validate each against your own schema. `Generation` changes
  whenever a plugin is enabled or disabled: cache what you build from them per generation.
- **Health checks.** A plugin's checks are in its registrations; run them where you show health:

  ```csharp
  foreach (LoadedPlugin plugin in runtime.Enabled)
  {
      foreach (HealthCheckRegistration check in plugin.Registrations.HealthChecks)
      {
          using IDisposable? use = plugin.TryBeginUse();
          if (use is null)
          {
              continue;   // stopping
          }

          await using AsyncServiceScope scope = plugin.CreateScope();
          HealthCheckResult result = await check.Check(scope.ServiceProvider.GetRequiredService(check.CheckType), cancellationToken);
      }
  }
  ```

- **Plugins' settings over HTTP.** `PluginSettingsStore` reads and writes any installed plugin's settings, for a
  plugin's web part or an admin page. Let anyone signed in read keys under `shared.` (`PluginSettingKeys.IsShared`),
  and only your admins the rest. A write records `IPluginCaller.AccountId` as who changed it.
- **Manifests, texts and web bundles.** `plugin_manifests` holds each plugin's manifest and its texts by language, for
  plugins disabled or removed too. `PluginRuntime.EnabledPackages()` gives each enabled plugin's folder, where its
  `web/`, `mobile/`, `messages/` and `docs/` are. The host doesn't serve them.
- **Metrics.** Each `LoadedPlugin.Metrics` counts runs, failures and average time per endpoint, job, handler,
  migration and seeder.

## Several servers

Run as many servers as you like on one database and one blob store:

- Each server brings its plugins in line with the plugins table: what another server installed, upgraded, disabled or
  removed happens here too, and what couldn't load (storage out of reach) is tried again.
- An upgrade moves every server or none ([above](#upgrades-every-server-or-none)): each server says it's there every
  round, and answers rollouts within seconds. Give each server its own `PluginHost:ServerName`, so a refusal names
  the one that couldn't.
- One server at a time installs system plugins at start, and migrates and seeds a given plugin; the others wait, then
  find it done.
- A recurring job never overlaps itself, on any server, and each occurrence is claimed through `IPluginJobSlots`.
- Give the servers a shared `IPluginCallLimits` and `IPluginJobSlots`. With the defaults, each server counts limits
  and claims slots alone: the site allows more public calls than its limits say, and a job's occurrence may run on
  more than one server.
- Keep blob storage where every server reaches it, not on one server's disk.
- Keep Data Protection's keys where every server reads them, or a server can't read a secret another protected.

A package that's gone from storage (a database moved without the site's storage) leaves its plugin enabled, with the
reason in `LastError`: it loads by itself once the storage is back, or an upgrade with that same version's package
puts it back. A package in storage whose hash isn't the one recorded never runs: the plugin is `Failed` everywhere until
a version is installed again.

## Checking plugins against the host's assemblies

A plugin built against a newer SDK or contracts than the server has would fail when its code first reaches what's
missing. The host can refuse it at install instead, saying what it lacks: list the shared assemblies' name prefixes in
the profile. With the defaults, nothing is checked.

```csharp
PluginHostProfile.Current = new PluginHostProfile
{
    SharedAssemblyPrefixes = ["AbpPlugin.", "MyApp.Contracts"],
    FallsBackAttribute = ("AbpPlugin", "ToleratesOlderHostsAttribute"),
};
```

With `FallsBackAttribute` set, a plugin whose assembly has that attribute is installed anyway, with what it lacks
logged: it says it checks for what it uses and falls back. Set the profile once, before any plugin is read: a module
initializer, or the first lines of `Program.cs`.

## An application's own names

An application whose packages are already out keeps their names: it sets `PluginPackageFormat.Current` (its
manifest's, signature's and mark's names, its signed prefix, its package extensions) and its `PluginHostProfile`. See
[the package format](package-format.md) and [moving onto AbpPlugin](moving-onto-abp-plugin.md).
