# 0002. Upgrades on every server or none, and going back

- **Status:** Accepted
- **Date:** 2026-11-29
- **Revisit at:** AbpPlugin 1.0, or when a host runs servers that can't reach each other's database for a minute

## Context

An upgrade ran on the server that got the call: it loaded the new version, migrated, switched, and wrote the table.
The other servers followed at their next round. One that couldn't load the new version (an older server in a rolling
deploy, a module it hasn't got) logged it and kept the old one, so the site ran two versions until someone looked.
The upgrade deleted the old package, so there was nothing to go back to without its publisher's file.

A host that takes updates by itself (a site following a marketplace) needs both: an update that any server can't take
mustn't half happen, and an admin must be able to go back from one that went in.

## Decision

**An upgrade keeps the version before, and moves every server or none, in two stages under one lock for the site.**

- **The version before is kept** on the plugin's row with its package, until the next upgrade succeeds. Going back to
  it is a rollout of its own, and holds the version gone back from. Only one version is kept: going back drops it.
- **The servers are on record.** Each writes its row every round and removes it as it stops; one not seen for three
  rounds isn't waited for. Without this, the server running an upgrade can't know whom to wait for.
- **Trying first.** Every server fetches the new package, checks it as it would to run it, loads it and lets it go. Only
  when all can does the server running the upgrade migrate, so a version a server can't load never touches the data.
- **Then switching.** The table names the new version and every running server switches at once, answering. One that
  can't sends every server back, with the row as it was. Migrations aren't undone: going back runs the version before
  on the data as the newer one left it. Each upgrade records whether it migrated, and going back past one needs the
  admin's word.
- **A version that didn't stay is held** on the row, with why. A host doesn't take it by itself again; an admin may.
- **Answers come within seconds** (`PluginHost:AnswerSeconds`), and each stage waits at most
  `PluginHost:RolloutSeconds`. The call waits for both stages: it reports the outcome, not that one started.

## Consequences

- A site never runs two versions of a plugin for longer than a rollout, and a refusal names the server and its reason.
- An upgrade's call takes seconds longer on a site of several servers, and up to two waits when a server stops
  answering. A proxy with a short timeout needs a longer one on that route.
- Three small tables and seven columns for every host's migration.
- A system plugin from the image is upgraded as each server starts, as before: a rolling deploy is the operator's
  rollout, not this one.
