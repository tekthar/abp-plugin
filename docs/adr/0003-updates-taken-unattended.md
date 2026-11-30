# 0003. Updates a host takes by itself ask for nothing more

- **Status:** Accepted
- **Date:** 2026-11-30
- **Revisit at:** AbpPlugin 1.0, or when a host wants an unattended update to take a migration

## Context

A host that follows a marketplace takes some updates by itself, on its admins' word given earlier rather than now: a
site whose admins chose "take fixes" updates a plugin at night with nobody watching. An admin who upgrades by hand sees
what the new version is before taking it. Nobody sees an unattended update. It must not bring in anything the admins
didn't agree to when they installed the version before: a migration that going back can't undo, new rights or reach,
a limit dropped, code that runs on a schedule, for anyone, or on events, more personal data.

What a version asks for is in two places: its manifest (the host's sections, the modules it requires, its parts), and
its code (what it registers as it loads). Only AbpPlugin reads both.

## Decision

**`PluginManager.UpgradeAsync(key, path, new PluginUpgradeOptions { Unattended = true, ExpectedVersion = v })` takes a
version only when it asks for nothing the installed version didn't. Otherwise it throws `PluginUpdateWaitsException`,
listing each thing as a `PluginAsk`, and the plugin stays as it was. All of it is checked on the server running the
upgrade, before the package is stored or any rollout starts, so no other server ever tries a version that waits.**

- **The version:** it must be the one the host decided on (`ExpectedVersion`, for any upgrade that gives it), newer
  (not a rebuild or a restore), and not held (a version a server couldn't take, or an admin went back from, or one
  before it).
- **The signature:** countersigned (`marketplace`), by an authority the site trusts, for the plugin's own publisher.
- **The manifest** (`PluginManifestChanges.AsksMore`), strictly: whatever isn't the same, fewer entries, or other
  words for people counts.
  - no `system` flag turning on, no new module required, no web or server part where it had none;
  - in every other section, an entry of a list is matched by its `key` (else `id`, `name` or `slot`, else whole): a new
    one counts, one gone doesn't, one kept is compared in turn;
  - a list of plain values that gained or lost any counts (a page's `can`, a phone's permissions);
  - a value that changed or went counts (an `audience`, an `admin` flag, a page's `area` or `when`), except the words
    people read and where things sit (`title`, `description`, `label`, `weight`, `order` and the like);
  - the personal-data map's entries are matched whole, so a changed purpose, kind or time kept counts, and so does one
    gone, or the map gone: what the plugin keeps would no longer be exported or erased;
  - names are compared ignoring case, as hosts read them, and a name given twice in two cases counts.
- **The code**, loaded from the package on this server and let go, beside the installed version's: no migration by
  name, no new endpoint (public or for signed-in callers), recurring job (by type and schedule), event handled, seeder
  or extension point implemented, and no page's own check on who sees it dropped.
- **A version that waits isn't held.** Held means a server couldn't take it; this one only needs an admin, who may
  upgrade to it as usual.
- **What waits is said in kinds a host can put in its own words** (`PluginAsks`), with the section or registration
  and the item; `ToString()` gives English.

## Consequences

- An unattended update never migrates, so going back from one never meets a moved schema.
- A host shows its admins exactly what an update asks for, in their language, before they take it.
- A feature version that adds a page, a menu entry or an endpoint waits for an admin, even when the host's policy takes
  features. That's deliberate: each is a new way in. Changing a value AbpPlugin can't tell is harmless waits too: a
  false alarm costs an admin's click, a missed widening costs the site.
- Checking a version that waits costs a load and an unload on one server, and its folder stays in the plugins' store
  until the next version of the plugin.
