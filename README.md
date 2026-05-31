# GsStatsEmitter

A small BepInEx mod that POSTs Risk of Rain 2 run summaries to a self-hosted [gs](https://gs.proudtech.net) dashboard. Only the lobby host emits, so installing on a non-host has no effect.

## What it captures

On every run end (`Run.onRunDestroyGlobal`):

- **Run metadata**: seed, difficulty, eclipse level, stage clear count, run time, ended-on scene
- **Per-stage breakdown**: time per stage, scene name, stat deltas per player (kills, damage, healing, gold, items collected during that stage), items picked up during the stage
- **Per-player snapshot**: character body name, dead/alive, items by internal name + count, killed-by (attacker body name), host flag
- **Stat sheet totals**: total kills, elite kills, deaths, damage dealt/taken, healing, gold collected/spent, distance traveled, minion damage, damage blocked
- **Final character build**: maxHealth, maxShield, damage, attackSpeed, moveSpeed, crit, armor, regen, jump power, level
- **Loadout**: primary / secondary / utility / special skill choices + equipped Q item
- **Boss kills**: counts per boss body name (Mithrix, Voidling, Aurelionite, …)
- **Run-level**: artifacts enabled, currently-loaded mods (GUID + version + author + folder), full item-tier map for the run's catalog

Heartbeats fire every 30 seconds during an active run so the dashboard can show a "currently playing" banner.

## Setup

Install via [r2modman](https://thunderstore.io/package/ebkr/r2modman/), or drop the DLL into `BepInEx/plugins/` manually.

After first launch the mod generates `BepInEx/config/net.cproudlock.gsstatsemitter.cfg`. Edit the two values:

```
[Ingest]
Url = https://your-dashboard.example.com/api/ingest
Token = <bearer token from the dashboard owner>
```

Without a valid token the dashboard returns 401 and nothing is recorded. The host running the dashboard issues you the token.

## Privacy

The mod only emits when *you* are the lobby host. If you join someone else's lobby it stays quiet. All payloads include your Steam display name and the names of everyone else in the lobby. Self-host the dashboard if that matters to you.

## License

MIT.
