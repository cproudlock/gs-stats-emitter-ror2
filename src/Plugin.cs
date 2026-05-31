using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using RoR2;
using RoR2.Stats;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net.Http;
using System.Text;
using UnityEngine;
using UnityEngine.Networking;

namespace GsStatsEmitter
{
    [BepInPlugin(GUID, NAME, VERSION)]
    public class Plugin : BaseUnityPlugin
    {
        public const string GUID = "net.cproudlock.gsstatsemitter";
        public const string NAME = "GS Stats Emitter";
        public const string VERSION = "0.10.0";

        // Final per-player snapshot captured from the RunReport on game over.
        // The RunReport is what RoR2's own end-screen reads, so its statSheets
        // contain the canonical totals (totalKills/Damage/etc) that the live
        // playerStatsComponent.currentStats does not surface at this point.
        private readonly Dictionary<string, Dictionary<string, double>> finalReportStatsByName = new Dictionary<string, Dictionary<string, double>>();
        private readonly Dictionary<string, Dictionary<string, ulong>> finalReportBossKillsByName = new Dictionary<string, Dictionary<string, ulong>>();

        // Last successful CharacterBody snapshot per player. Captured during
        // stage transitions and at run end (whichever is later). Lets us
        // serialize a final build even when GetBody() returns null at the
        // moment Run.onRunDestroyGlobal fires.
        private readonly Dictionary<string, Dictionary<string, double>> lastBodySnapshot = new Dictionary<string, Dictionary<string, double>>();

        private const float HeartbeatIntervalSec = 30f;
        private float lastHeartbeatTime = 0f;

        // Stats we pull from each player's StatSheet at run end.
        private static readonly string[] StatNames = new[]
        {
            "totalKills", "totalEliteKills", "totalDeaths", "totalDamageDealt",
            "totalDamageTaken", "totalHealthHealed", "totalGoldCollected",
            "totalItemsCollected", "highestLevel", "totalDistanceTraveled",
            "totalTimeAlive", "totalStagesCompleted", "totalPurchases",
            "totalMinionDamageDealt", "totalMinionKills", "totalDamageBlocked",
            "totalGoldPurchases", "totalTeleporterBossKillsWitnessed",
            // Peak / "highest" stats — biggest single-instance values RoR2 tracks.
            "highestDamageDealt", "highestCollected", "highestPurchases",
            "highestGoldPurchases", "highestLunarPurchases", "highestBloodPurchases",
            "highestStagesCompleted", "highestItemsCollected",
            "highestTier1Purchases", "highestTier2Purchases", "highestTier3Purchases"
        };

        // Stats tracked per-stage (deltas). Subset of StatNames that meaningfully accumulate during a stage.
        private static readonly string[] StagedStatNames = new[]
        {
            "totalKills", "totalEliteKills", "totalDeaths",
            "totalDamageDealt", "totalDamageTaken", "totalHealthHealed",
            "totalGoldCollected", "totalItemsCollected"
        };

        // Vanilla + DLC1/DLC2 boss bodies whose kill counts we surface in `bossKills`.
        private static readonly string[] BossBodies = new[]
        {
            "TitanGoldBody", "TitanBlackBody", "TitanBody",
            "BeetleQueen2Body", "ClayBossBody", "VagrantBody",
            "GravekeeperBody", "RoboBallBossBody", "MagmaWormBody",
            "ElectricWormBody", "ImpBossBody", "GrandparentBody",
            "MithrixBody", "BrotherBody", "BrotherHurtBody",
            "VoidRaidCrabBody", "VoidRaidCrabJointBody",
            "ScavLunar1Body", "ScavLunar2Body", "ScavLunar3Body", "ScavLunar4Body",
            "ArtifactShellBody",
            "FalseSonBoss1Body", "FalseSonBoss2Body", "FalseSonBossLightningBody",
            "HalcyoniteBody"
        };

        internal static ManualLogSource Log;
        private static readonly HttpClient http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };

        private ConfigEntry<string> ingestUrlCfg;
        private ConfigEntry<string> ingestTokenCfg;
        private DateTime runStartUtc;
        private string runIdLocal;

        // Per-stage tracking state.
        private class StageEntry
        {
            public int index;
            public string scene;
            public double startedAtSec;
            public double endedAtSec;
            public Dictionary<string, Dictionary<string, double>> playerDeltas = new Dictionary<string, Dictionary<string, double>>();
            // Items picked up DURING this stage, per player: { playerName: { itemName: countPickedUpThisStage } }
            public Dictionary<string, Dictionary<string, int>> playerItemPicks = new Dictionary<string, Dictionary<string, int>>();
        }
        private readonly List<StageEntry> stages = new List<StageEntry>();
        private StageEntry currentStage;
        private readonly Dictionary<string, Dictionary<string, double>> lastSnapshot = new Dictionary<string, Dictionary<string, double>>();
        private readonly Dictionary<string, Dictionary<string, int>> lastItemSnapshot = new Dictionary<string, Dictionary<string, int>>();
        // Per-player attacker body name, updated as the player takes damage so we know who landed the killing blow.
        private readonly Dictionary<string, string> lastAttackerByPlayer = new Dictionary<string, string>();

        private void Awake()
        {
            Log = Logger;
            ingestUrlCfg = Config.Bind(
                "Ingest",
                "Url",
                "http://localhost:3001/api/ingest",
                "Endpoint to POST run summaries to. Set this if the gs dashboard runs on a different host/port."
            );
            ingestTokenCfg = Config.Bind(
                "Ingest",
                "Token",
                "",
                "Bearer token required by the gs dashboard. Get this from the dashboard owner."
            );
            Run.onRunStartGlobal += OnRunStart;
            Run.onRunDestroyGlobal += OnRunDestroy;
            Run.onClientGameOverGlobal += OnClientGameOver;
            Stage.onServerStageBegin += OnServerStageBegin;
            GlobalEventManager.onCharacterDeathGlobal += OnCharacterDeath;

            // Heartbeat tick — Unity's Update() gives us a per-frame hook.
            // We throttle to HeartbeatIntervalSec.
        }

        private void Update()
        {
            if (Time.unscaledTime - lastHeartbeatTime < HeartbeatIntervalSec) return;
            lastHeartbeatTime = Time.unscaledTime;
            try
            {
                if (!NetworkServer.active) return;
                var run = Run.instance;
                if (run == null) return;
                SendHeartbeat(run);
            }
            catch (Exception e) { Log.LogWarning($"[gs] heartbeat: {e.Message}"); }
        }

        private void SendHeartbeat(Run run)
        {
            var sb = new StringBuilder(512);
            sb.Append('{');
            J(sb, "schemaVersion", 1); C(sb);
            J(sb, "game", "ror2"); C(sb);
            J(sb, "runIdLocal", runIdLocal ?? ""); C(sb);

            string hostName = "";
            string character = "";
            try
            {
                foreach (var pcmc in PlayerCharacterMasterController.instances)
                {
                    if (pcmc?.networkUser == null) continue;
                    if (!pcmc.networkUser.isLocalPlayer) continue;
                    hostName = pcmc.GetDisplayName() ?? "";
                    var body = pcmc.master?.bodyPrefab?.GetComponent<CharacterBody>();
                    if (body != null) character = body.baseNameToken ?? "";
                    break;
                }
            }
            catch { }
            J(sb, "hostName", hostName); C(sb);
            J(sb, "character", character); C(sb);
            J(sb, "difficulty", run.selectedDifficulty.ToString()); C(sb);
            string sceneName = "unknown";
            try { sceneName = SceneCatalog.GetSceneDefForCurrentScene()?.cachedName ?? "unknown"; } catch { }
            J(sb, "scene", sceneName); C(sb);
            J(sb, "startedAtUtc", runStartUtc.ToString("O")); C(sb);
            J(sb, "elapsedSec", Mathf.RoundToInt((float)run.GetRunStopwatch())); C(sb);
            J(sb, "stageClearCount", run.stageClearCount); C(sb);
            J(sb, "eclipseLevel", GetEclipseLevel(run));
            sb.Append('}');

            try
            {
                var content = new StringContent(sb.ToString(), Encoding.UTF8, "application/json");
                var url = ingestUrlCfg.Value.Replace("/api/ingest", "/api/heartbeat");
                var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = content };
                if (!string.IsNullOrEmpty(ingestTokenCfg.Value))
                {
                    req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + ingestTokenCfg.Value);
                }
                http.SendAsync(req).ContinueWith(t =>
                {
                    if (t.IsFaulted) Log.LogWarning($"[gs] heartbeat send: {t.Exception?.GetBaseException().Message}");
                });
            }
            catch (Exception e) { Log.LogWarning($"[gs] heartbeat post: {e.Message}"); }
            Log.LogInfo($"{NAME} {VERSION} loaded, posting to {ingestUrlCfg.Value} (token {(string.IsNullOrEmpty(ingestTokenCfg.Value) ? "MISSING" : "set")})");
        }

        private void OnRunStart(Run run)
        {
            runStartUtc = DateTime.UtcNow;
            runIdLocal = Guid.NewGuid().ToString("N");
            stages.Clear();
            currentStage = null;
            lastSnapshot.Clear();
            lastItemSnapshot.Clear();
            lastAttackerByPlayer.Clear();
            lastBodySnapshot.Clear();
            finalReportStatsByName.Clear();
            finalReportBossKillsByName.Clear();
            Log.LogInfo($"[gs] run started, seed={run.seed}, host={NetworkServer.active}, runId={runIdLocal}");
        }

        // Fires when the game-over screen builds its summary. RunReport.playerInfos
        // contains the per-player statSheet that the end-screen displays —
        // canonical totals. We snapshot here so OnRunDestroy (which fires later,
        // after stats components may be cleared) can serialize them.
        private void OnClientGameOver(Run run, RunReport report)
        {
            if (report == null)
            {
                Log.LogInfo("[gs] game over: null report");
                return;
            }
            try
            {
                int count = report.playerInfoCount;
                Log.LogInfo($"[gs] game over, report has {count} player(s)");

                var all = StatDef.allStatDefs;
                for (int i = 0; i < count; i++)
                {
                    var pi = report.GetPlayerInfo(i);
                    if (pi == null) continue;
                    string name = SafeReportName(pi);
                    var sheet = TryGetStatSheet(pi);
                    if (sheet == null) { Log.LogInfo($"[gs]   '{name}': no statSheet"); continue; }

                    var stats = new Dictionary<string, double>();
                    foreach (var statName in StatNames)
                    {
                        StatDef def = null;
                        for (int j = 0; j < all.Count; j++)
                        {
                            if (all[j] != null && all[j].name == statName) { def = all[j]; break; }
                        }
                        if (def == null) continue;
                        double v = ReadStat(sheet, def);
                        if (v > 0) stats[statName] = v;
                    }
                    finalReportStatsByName[name] = stats;

                    var bosses = new Dictionary<string, ulong>();
                    foreach (var bossName in BossBodies)
                    {
                        string key = "killsAgainst." + bossName;
                        StatDef def = null;
                        for (int j = 0; j < all.Count; j++)
                        {
                            if (all[j] != null && all[j].name == key) { def = all[j]; break; }
                        }
                        if (def == null) continue;
                        ulong c = (ulong)ReadStat(sheet, def);
                        if (c > 0) bosses[bossName] = c;
                    }
                    finalReportBossKillsByName[name] = bosses;
                    Log.LogInfo($"[gs]   '{name}': {stats.Count} stats, {bosses.Count} boss-kill entries");
                }
            }
            catch (Exception e) { Log.LogError($"[gs] game over capture: {e}"); }
        }

        private static string SafeReportName(RunReport.PlayerInfo pi)
        {
            try { if (!string.IsNullOrEmpty(pi.name)) return pi.name; } catch { }
            try
            {
                var nu = pi.networkUser;
                if (nu != null)
                {
                    try { string un = nu.userName; if (!string.IsNullOrEmpty(un)) return un; } catch { }
                    try
                    {
                        var np = nu.GetNetworkPlayerName();
                        string n = np.GetResolvedName();
                        if (!string.IsNullOrEmpty(n)) return n;
                    }
                    catch { }
                }
            }
            catch { }
            return "unknown";
        }

        private static StatSheet TryGetStatSheet(RunReport.PlayerInfo pi)
        {
            try { return pi.statSheet; } catch { return null; }
        }

        // Read a stat with whichever getter actually returns a value. Distance
        // and time stats are stored as Double; kill/damage/gold counters are
        // stored as ULong. Calling GetStatValueDouble on a ULong stat silently
        // returns 0 in some builds — which was why `totalKills` etc. were all
        // missing from runs through v0.8. We try ULong first (covers integer
        // counters), then fall back to Double for float stats.
        private static double ReadStat(StatSheet sheet, StatDef def)
        {
            if (sheet == null || def == null) return 0.0;
            try
            {
                ulong u = sheet.GetStatValueULong(def);
                if (u != 0) return (double)u;
            }
            catch { }
            try { return sheet.GetStatValueDouble(def); }
            catch { return 0.0; }
        }

        // Snapshot live body stats so we can emit a final build even when the
        // body has been destroyed by the time we serialize the payload.
        private void SnapshotBody(string playerName, CharacterBody body)
        {
            if (body == null || string.IsNullOrEmpty(playerName)) return;
            var snap = new Dictionary<string, double>();
            void Try(string k, Func<double> read) { try { snap[k] = read(); } catch { } }
            Try("level", () => body.level);
            Try("maxHealth", () => body.maxHealth);
            Try("maxShield", () => body.maxShield);
            Try("regen", () => body.regen);
            Try("damage", () => body.damage);
            Try("baseDamage", () => body.baseDamage);
            Try("attackSpeed", () => body.attackSpeed);
            Try("moveSpeed", () => body.moveSpeed);
            Try("jumpPower", () => body.jumpPower);
            Try("crit", () => body.crit);
            Try("armor", () => body.armor);
            Try("maxJumpCount", () => body.maxJumpCount);
            lastBodySnapshot[playerName] = snap;
        }

        // Track who killed each player. Fires for every death (enemies too) so we
        // filter to player victims and just keep the last attacker body name.
        private void OnCharacterDeath(DamageReport report)
        {
            if (report == null || report.victim == null) return;
            try
            {
                var victimMaster = report.victimMaster;
                if (victimMaster == null) return;
                var pcmc = victimMaster.playerCharacterMasterController;
                if (pcmc == null) return;
                string name = SafePlayerName(pcmc);
                string attacker = "environment";
                try
                {
                    if (report.attackerBody != null)
                    {
                        attacker = report.attackerBody.baseNameToken ?? report.attackerBody.name ?? "unknown";
                    }
                    else if (report.damageInfo != null && report.damageInfo.attacker != null)
                    {
                        var body = report.damageInfo.attacker.GetComponent<CharacterBody>();
                        attacker = body?.baseNameToken ?? "unknown";
                    }
                }
                catch { }
                lastAttackerByPlayer[name] = attacker;
            }
            catch (Exception e) { Log.LogWarning($"[gs] death track: {e.Message}"); }
        }

        private void OnServerStageBegin(Stage stage)
        {
            if (!NetworkServer.active) return;
            var run = Run.instance;
            if (run == null) return;
            double now = 0;
            try { now = run.GetRunStopwatch(); } catch { }
            string sceneName = "unknown";
            try { sceneName = SceneCatalog.GetSceneDefForCurrentScene()?.cachedName ?? "unknown"; } catch { }

            if (currentStage != null)
            {
                currentStage.endedAtSec = now;
                FillStageDeltas(currentStage);
                stages.Add(currentStage);
            }

            currentStage = new StageEntry
            {
                index = stages.Count,
                scene = sceneName,
                startedAtSec = now,
            };
            SnapshotAllPlayers();
            Log.LogInfo($"[gs] stage {currentStage.index} ({sceneName}) at {now:0.0}s");
        }

        private void SnapshotAllPlayers()
        {
            lastSnapshot.Clear();
            lastItemSnapshot.Clear();
            var instances = PlayerCharacterMasterController.instances;
            if (instances == null) return;
            var all = StatDef.allStatDefs;
            foreach (var pcmc in instances)
            {
                if (pcmc?.master == null) continue;
                string name = SafePlayerName(pcmc);

                // Snapshot the live body too — useful even on the first stage
                // because the run's onRunDestroy hook may fire after the body
                // is gone.
                try { SnapshotBody(name, pcmc.master.GetBody()); } catch { }

                // StatSheet snapshot
                var sheet = pcmc.master.playerStatsComponent?.currentStats;
                if (sheet != null)
                {
                    var snap = new Dictionary<string, double>();
                    foreach (var statName in StagedStatNames)
                    {
                        StatDef def = null;
                        for (int i = 0; i < all.Count; i++)
                        {
                            if (all[i] != null && all[i].name == statName) { def = all[i]; break; }
                        }
                        if (def == null) continue;
                        snap[statName] = ReadStat(sheet, def);
                    }
                    lastSnapshot[name] = snap;
                }

                // Inventory snapshot
                var inv = pcmc.master.inventory;
                if (inv != null)
                {
                    var itemSnap = new Dictionary<string, int>();
                    try
                    {
                        foreach (var def in ItemCatalog.allItemDefs)
                        {
                            if (def == null) continue;
                            bool hidden = false; try { hidden = def.hidden; } catch { }
                            if (hidden) continue;
                            bool noTier = false; try { noTier = def.tier == ItemTier.NoTier; } catch { }
                            if (noTier) continue;
                            int count = inv.GetItemCountPermanent(def.itemIndex);
                            if (count > 0) itemSnap[def.name] = count;
                        }
                    }
                    catch { }
                    lastItemSnapshot[name] = itemSnap;
                }
            }
        }

        private void FillStageDeltas(StageEntry stage)
        {
            var instances = PlayerCharacterMasterController.instances;
            if (instances == null) return;
            var all = StatDef.allStatDefs;
            foreach (var pcmc in instances)
            {
                if (pcmc?.master == null) continue;
                string name = SafePlayerName(pcmc);

                // StatSheet deltas
                var sheet = pcmc.master.playerStatsComponent?.currentStats;
                if (sheet != null)
                {
                    lastSnapshot.TryGetValue(name, out var prev);
                    var deltas = new Dictionary<string, double>();
                    foreach (var statName in StagedStatNames)
                    {
                        StatDef def = null;
                        for (int i = 0; i < all.Count; i++)
                        {
                            if (all[i] != null && all[i].name == statName) { def = all[i]; break; }
                        }
                        if (def == null) continue;
                        double cur = ReadStat(sheet, def);
                        double prevVal = (prev != null && prev.TryGetValue(statName, out var pv)) ? pv : 0;
                        double d = cur - prevVal;
                        if (d > 0) deltas[statName] = d;
                    }
                    stage.playerDeltas[name] = deltas;
                }

                // Item-pick deltas: items picked up DURING this stage
                var inv = pcmc.master.inventory;
                if (inv != null)
                {
                    lastItemSnapshot.TryGetValue(name, out var prevItems);
                    var picks = new Dictionary<string, int>();
                    try
                    {
                        foreach (var def in ItemCatalog.allItemDefs)
                        {
                            if (def == null) continue;
                            bool hidden = false; try { hidden = def.hidden; } catch { }
                            if (hidden) continue;
                            bool noTier = false; try { noTier = def.tier == ItemTier.NoTier; } catch { }
                            if (noTier) continue;
                            int cur = inv.GetItemCountPermanent(def.itemIndex);
                            int prevCount = (prevItems != null && prevItems.TryGetValue(def.name, out var pc)) ? pc : 0;
                            int d = cur - prevCount;
                            if (d > 0) picks[def.name] = d;
                        }
                    }
                    catch { }
                    if (picks.Count > 0) stage.playerItemPicks[name] = picks;
                }
            }
        }

        private static string SafePlayerName(PlayerCharacterMasterController pcmc)
        {
            try
            {
                var n = pcmc.GetDisplayName();
                if (!string.IsNullOrEmpty(n)) return n;
            }
            catch { }
            try { return pcmc.master.name ?? "unknown"; } catch { }
            return "unknown";
        }

        private void OnRunDestroy(Run run)
        {
            if (run == null) return;

            if (!NetworkServer.active)
            {
                Log.LogInfo("[gs] not host, skipping emit");
                return;
            }

            try
            {
                if (currentStage != null)
                {
                    double now = 0;
                    try { now = run.GetRunStopwatch(); } catch { }
                    currentStage.endedAtSec = now;
                    FillStageDeltas(currentStage);
                    stages.Add(currentStage);
                    currentStage = null;
                }

                string json = BuildJson(run);
                Log.LogInfo($"[gs] emit ({json.Length} bytes, {stages.Count} stages)");
                var content = new StringContent(json, Encoding.UTF8, "application/json");
                var req = new HttpRequestMessage(HttpMethod.Post, ingestUrlCfg.Value) { Content = content };
                if (!string.IsNullOrEmpty(ingestTokenCfg.Value))
                {
                    req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + ingestTokenCfg.Value);
                }
                http.SendAsync(req).ContinueWith(t =>
                {
                    if (t.IsFaulted) Log.LogError($"[gs] ingest failed: {t.Exception?.GetBaseException().Message}");
                    else Log.LogInfo($"[gs] ingest status: {(int)t.Result.StatusCode}");
                });
            }
            catch (Exception ex)
            {
                Log.LogError($"[gs] emit error: {ex}");
            }
        }

        private string BuildJson(Run run)
        {
            var sb = new StringBuilder(2048);
            sb.Append('{');
            J(sb, "schemaVersion", 1); C(sb);
            J(sb, "game", "ror2"); C(sb);
            J(sb, "runIdLocal", runIdLocal); C(sb);
            J(sb, "seed", run.seed.ToString()); C(sb);
            J(sb, "difficulty", run.selectedDifficulty.ToString()); C(sb);
            J(sb, "stageClearCount", run.stageClearCount); C(sb);
            J(sb, "runTimeSeconds", Mathf.RoundToInt((float)run.GetRunStopwatch())); C(sb);
            J(sb, "startedAtUtc", runStartUtc.ToString("O")); C(sb);
            J(sb, "endedAtUtc", DateTime.UtcNow.ToString("O")); C(sb);

            string sceneName = "unknown";
            try { sceneName = SceneCatalog.GetSceneDefForCurrentScene()?.cachedName ?? "unknown"; } catch { }
            J(sb, "endedOnScene", sceneName); C(sb);

            J(sb, "eclipseLevel", GetEclipseLevel(run)); C(sb);

            sb.Append("\"artifacts\":[");
            AppendArtifacts(sb);
            sb.Append("],");

            sb.Append("\"itemTiers\":{");
            AppendItemTiers(sb);
            sb.Append("},");

            sb.Append("\"mods\":[");
            AppendMods(sb);
            sb.Append("],");

            sb.Append("\"stages\":[");
            AppendStages(sb);
            sb.Append("],");

            sb.Append("\"players\":[");
            bool firstPlayer = true;
            var instances = PlayerCharacterMasterController.instances;
            if (instances != null)
            {
                foreach (var pcmc in instances)
                {
                    if (pcmc == null || pcmc.master == null) continue;
                    if (!firstPlayer) sb.Append(',');
                    firstPlayer = false;
                    AppendPlayer(sb, pcmc);
                }
            }
            sb.Append(']');

            sb.Append('}');
            return sb.ToString();
        }

        private void AppendPlayer(StringBuilder sb, PlayerCharacterMasterController pcmc)
        {
            string name = "unknown";
            try { name = pcmc.GetDisplayName() ?? pcmc.master.name; } catch { try { name = pcmc.master.name; } catch { } }

            string character = "unknown";
            try
            {
                var bodyIdx = pcmc.master.bodyPrefab != null
                    ? pcmc.master.bodyPrefab.GetComponent<CharacterBody>()?.baseNameToken
                    : null;
                if (!string.IsNullOrEmpty(bodyIdx)) character = bodyIdx;
            }
            catch { }

            bool dead = false;
            try { dead = pcmc.master.IsDeadAndOutOfLivesServer(); } catch { }

            bool isHost = false;
            try { isHost = pcmc.networkUser != null && pcmc.networkUser.isLocalPlayer; } catch { }

            string killedBy = null;
            if (dead && lastAttackerByPlayer.TryGetValue(name, out var atk)) killedBy = atk;

            sb.Append('{');
            J(sb, "name", name); C(sb);
            J(sb, "character", character); C(sb);
            J(sb, "dead", dead); C(sb);
            J(sb, "isHost", isHost); C(sb);
            J(sb, "killedBy", killedBy); C(sb);
            sb.Append("\"items\":{");
            bool firstItem = true;
            try
            {
                var inv = pcmc.master.inventory;
                if (inv != null)
                {
                    var defs = ItemCatalog.allItemDefs;
                    foreach (var def in defs)
                    {
                        if (def == null) continue;
                        // Skip hidden internal helper items (e.g. MonsoonPlayerHelper)
                        // and untiered items the player never picks up.
                        bool isHidden = false;
                        try { isHidden = def.hidden; } catch { }
                        if (isHidden) continue;
                        bool noTier = false;
                        try { noTier = def.tier == ItemTier.NoTier; } catch { }
                        if (noTier) continue;
                        int count = inv.GetItemCountPermanent(def.itemIndex);
                        if (count <= 0) continue;
                        if (!firstItem) sb.Append(',');
                        firstItem = false;
                        sb.Append('"').Append(Escape(def.name)).Append("\":").Append(count);
                    }
                }
            }
            catch (Exception e) { Log.LogWarning($"[gs] item enum: {e.Message}"); }
            sb.Append('}');

            AppendPlayerStats(sb, pcmc);
            AppendBossKills(sb, pcmc);
            AppendBodySnapshot(sb, pcmc);
            AppendLoadout(sb, pcmc);

            sb.Append('}');
        }

        // Equipment + skill loadout snapshot.
        private void AppendLoadout(StringBuilder sb, PlayerCharacterMasterController pcmc)
        {
            CharacterBody body = null;
            try { body = pcmc.master?.GetBody(); } catch { }

            // Equipment
            string equipName = null;
            try
            {
                var inv = pcmc.master?.inventory;
                if (inv != null)
                {
                    var eqIdx = inv.GetEquipmentIndex();
                    if (eqIdx != EquipmentIndex.None)
                    {
                        var ed = EquipmentCatalog.GetEquipmentDef(eqIdx);
                        if (ed != null) equipName = ed.name;
                    }
                }
            }
            catch { }
            sb.Append(",\"equipment\":");
            if (equipName != null) sb.Append('"').Append(Escape(equipName)).Append('"');
            else sb.Append("null");

            // Skills
            sb.Append(",\"skills\":{");
            try
            {
                var sl = body?.skillLocator;
                if (sl != null)
                {
                    bool firstSlot = true;
                    void EmitSlot(string slot, GenericSkill gs)
                    {
                        if (gs == null) return;
                        string n = null;
                        try { n = gs.skillDef?.skillName ?? gs.skillDef?.skillNameToken; } catch { }
                        if (string.IsNullOrEmpty(n)) return;
                        if (!firstSlot) sb.Append(',');
                        firstSlot = false;
                        sb.Append('"').Append(slot).Append("\":\"").Append(Escape(n)).Append('"');
                    }
                    EmitSlot("primary", sl.primary);
                    EmitSlot("secondary", sl.secondary);
                    EmitSlot("utility", sl.utility);
                    EmitSlot("special", sl.special);
                }
            }
            catch (Exception e) { Log.LogWarning($"[gs] skill enum: {e.Message}"); }
            sb.Append('}');
        }

        // Final character-build snapshot: attackSpeed, damage, moveSpeed, etc.
        // These are dynamic body properties. If the body is gone by run-end
        // (common — gets destroyed on player death), fall back to the last
        // snapshot we took during a stage transition.
        private void AppendBodySnapshot(StringBuilder sb, PlayerCharacterMasterController pcmc)
        {
            sb.Append(",\"finalStats\":{");
            string playerName = SafePlayerName(pcmc);
            // Refresh from the live body if it still exists.
            try { SnapshotBody(playerName, pcmc.master?.GetBody()); } catch { }
            if (!lastBodySnapshot.TryGetValue(playerName, out var snap) || snap == null || snap.Count == 0)
            {
                sb.Append('}');
                return;
            }
            bool first = true;
            foreach (var kv in snap)
            {
                double v = kv.Value;
                if (double.IsNaN(v) || double.IsInfinity(v)) continue;
                if (!first) sb.Append(',');
                first = false;
                sb.Append('"').Append(kv.Key).Append("\":");
                if (Math.Floor(v) == v && Math.Abs(v) < 1e15) sb.Append((long)v);
                else sb.Append(v.ToString("0.##", CultureInfo.InvariantCulture));
            }
            sb.Append('}');
        }

        private void AppendStages(StringBuilder sb)
        {
            bool firstStage = true;
            foreach (var s in stages)
            {
                if (!firstStage) sb.Append(',');
                firstStage = false;
                sb.Append('{');
                J(sb, "index", s.index); C(sb);
                J(sb, "scene", s.scene ?? "unknown"); C(sb);
                sb.Append("\"startedAtSec\":").Append(s.startedAtSec.ToString("0.##", CultureInfo.InvariantCulture)); C(sb);
                sb.Append("\"endedAtSec\":").Append(s.endedAtSec.ToString("0.##", CultureInfo.InvariantCulture)); C(sb);
                sb.Append("\"playerDeltas\":{");
                bool firstPlayer = true;
                foreach (var kvp in s.playerDeltas)
                {
                    if (!firstPlayer) sb.Append(',');
                    firstPlayer = false;
                    sb.Append('"').Append(Escape(kvp.Key)).Append("\":{");
                    bool firstStat = true;
                    foreach (var kv in kvp.Value)
                    {
                        if (!firstStat) sb.Append(',');
                        firstStat = false;
                        sb.Append('"').Append(Escape(kv.Key)).Append("\":");
                        double v = kv.Value;
                        if (Math.Floor(v) == v && Math.Abs(v) < 1e15) sb.Append((long)v);
                        else sb.Append(v.ToString("0.##", CultureInfo.InvariantCulture));
                    }
                    sb.Append('}');
                }
                sb.Append('}');
                sb.Append(",\"playerItemPicks\":{");
                bool firstPicks = true;
                foreach (var kvp in s.playerItemPicks)
                {
                    if (!firstPicks) sb.Append(',');
                    firstPicks = false;
                    sb.Append('"').Append(Escape(kvp.Key)).Append("\":{");
                    bool firstItem = true;
                    foreach (var kv in kvp.Value)
                    {
                        if (!firstItem) sb.Append(',');
                        firstItem = false;
                        sb.Append('"').Append(Escape(kv.Key)).Append("\":").Append(kv.Value);
                    }
                    sb.Append('}');
                }
                sb.Append('}');
                sb.Append('}');
            }
        }

        private void AppendMods(StringBuilder sb)
        {
            bool first = true;
            try
            {
                var infos = BepInEx.Bootstrap.Chainloader.PluginInfos;
                if (infos == null) return;
                foreach (var kvp in infos)
                {
                    var info = kvp.Value;
                    if (info == null || info.Metadata == null) continue;

                    string folder = "";
                    string author = "";
                    try
                    {
                        var dir = System.IO.Path.GetDirectoryName(info.Location ?? "");
                        if (!string.IsNullOrEmpty(dir))
                        {
                            folder = System.IO.Path.GetFileName(dir);
                            int dash = folder.IndexOf('-');
                            if (dash > 0) author = folder.Substring(0, dash);
                        }
                    }
                    catch { }

                    if (!first) sb.Append(',');
                    first = false;
                    sb.Append('{');
                    J(sb, "guid", info.Metadata.GUID ?? ""); C(sb);
                    J(sb, "name", info.Metadata.Name ?? ""); C(sb);
                    J(sb, "version", info.Metadata.Version?.ToString() ?? ""); C(sb);
                    J(sb, "author", author); C(sb);
                    J(sb, "folder", folder);
                    sb.Append('}');
                }
            }
            catch (Exception e) { Log.LogWarning($"[gs] mods enum: {e.Message}"); }
        }

        // Per-run snapshot of every catalog item's tier so the dashboard can
        // color items canonically. The dashboard upserts (game, item_name)
        // rows so subsequent runs refresh the map.
        private void AppendItemTiers(StringBuilder sb)
        {
            bool first = true;
            try
            {
                foreach (var def in ItemCatalog.allItemDefs)
                {
                    if (def == null) continue;
                    bool hidden = false; try { hidden = def.hidden; } catch { }
                    if (hidden) continue;
                    string tier = null;
                    try { tier = def.tier.ToString(); } catch { }
                    if (string.IsNullOrEmpty(tier) || tier == "NoTier") continue;
                    if (!first) sb.Append(',');
                    first = false;
                    sb.Append('"').Append(Escape(def.name)).Append("\":\"").Append(Escape(tier)).Append('"');
                }
            }
            catch (Exception e) { Log.LogWarning($"[gs] item tiers: {e.Message}"); }
        }

        private void AppendArtifacts(StringBuilder sb)
        {
            bool first = true;
            try
            {
                if (RunArtifactManager.instance == null) return;
                int count = ArtifactCatalog.artifactCount;
                for (int i = 0; i < count; i++)
                {
                    var def = ArtifactCatalog.GetArtifactDef((ArtifactIndex)i);
                    if (def == null) continue;
                    if (!RunArtifactManager.instance.IsArtifactEnabled(def)) continue;
                    if (!first) sb.Append(',');
                    first = false;
                    sb.Append('"').Append(Escape(def.cachedName)).Append('"');
                }
            }
            catch (Exception e) { Log.LogWarning($"[gs] artifact enum: {e.Message}"); }
        }

        private int GetEclipseLevel(Run run)
        {
            try
            {
                var name = run.selectedDifficulty.ToString();
                if (name.StartsWith("Eclipse", StringComparison.OrdinalIgnoreCase))
                {
                    var digits = name.Substring("Eclipse".Length);
                    if (int.TryParse(digits, out int lvl)) return lvl;
                }
            }
            catch { }
            return 0;
        }

        private void AppendPlayerStats(StringBuilder sb, PlayerCharacterMasterController pcmc)
        {
            sb.Append(",\"stats\":{");
            bool first = true;
            string name = SafePlayerName(pcmc);

            // Prefer the canonical RunReport snapshot captured in OnClientGameOver.
            // Fall back to the live playerStatsComponent if the report didn't fire.
            if (finalReportStatsByName.TryGetValue(name, out var report) && report.Count > 0)
            {
                foreach (var kv in report)
                {
                    if (!first) sb.Append(',');
                    first = false;
                    double v = kv.Value;
                    sb.Append('"').Append(Escape(kv.Key)).Append("\":");
                    if (Math.Floor(v) == v && Math.Abs(v) < 1e15) sb.Append((long)v);
                    else sb.Append(v.ToString("0.##", CultureInfo.InvariantCulture));
                }
                sb.Append('}');
                return;
            }

            try
            {
                var sheet = pcmc.master?.playerStatsComponent?.currentStats;
                if (sheet == null) { sb.Append('}'); return; }
                var all = StatDef.allStatDefs;
                foreach (var statName in StatNames)
                {
                    StatDef def = null;
                    for (int i = 0; i < all.Count; i++)
                    {
                        if (all[i] != null && all[i].name == statName) { def = all[i]; break; }
                    }
                    if (def == null) continue;
                    double v = ReadStat(sheet, def);
                    if (v <= 0) continue;
                    if (!first) sb.Append(',');
                    first = false;
                    sb.Append('"').Append(Escape(statName)).Append("\":");
                    if (Math.Floor(v) == v && Math.Abs(v) < 1e15) sb.Append((long)v);
                    else sb.Append(v.ToString("0.##", CultureInfo.InvariantCulture));
                }
            }
            catch (Exception e) { Log.LogWarning($"[gs] stats enum: {e.Message}"); }
            sb.Append('}');
        }

        private void AppendBossKills(StringBuilder sb, PlayerCharacterMasterController pcmc)
        {
            sb.Append(",\"bossKills\":{");
            bool first = true;
            string name = SafePlayerName(pcmc);

            // Prefer RunReport-derived boss kills.
            if (finalReportBossKillsByName.TryGetValue(name, out var report) && report.Count > 0)
            {
                foreach (var kv in report)
                {
                    if (!first) sb.Append(',');
                    first = false;
                    sb.Append('"').Append(Escape(kv.Key)).Append("\":").Append(kv.Value);
                }
                sb.Append('}');
                return;
            }

            try
            {
                var sheet = pcmc.master?.playerStatsComponent?.currentStats;
                if (sheet == null) { sb.Append('}'); return; }
                var all = StatDef.allStatDefs;
                foreach (var bossName in BossBodies)
                {
                    string key = "killsAgainst." + bossName;
                    StatDef def = null;
                    for (int i = 0; i < all.Count; i++)
                    {
                        if (all[i] != null && all[i].name == key) { def = all[i]; break; }
                    }
                    if (def == null) continue;
                    ulong count = (ulong)ReadStat(sheet, def);
                    if (count == 0) continue;
                    if (!first) sb.Append(',');
                    first = false;
                    sb.Append('"').Append(Escape(bossName)).Append("\":").Append(count);
                }
            }
            catch (Exception e) { Log.LogWarning($"[gs] boss enum: {e.Message}"); }
            sb.Append('}');
        }

        private static void J(StringBuilder sb, string key, string val)
        {
            sb.Append('"').Append(Escape(key)).Append("\":");
            if (val == null) sb.Append("null");
            else sb.Append('"').Append(Escape(val)).Append('"');
        }
        private static void J(StringBuilder sb, string key, int val) { sb.Append('"').Append(Escape(key)).Append("\":").Append(val); }
        private static void J(StringBuilder sb, string key, bool val) { sb.Append('"').Append(Escape(key)).Append("\":").Append(val ? "true" : "false"); }
        private static void C(StringBuilder sb) { sb.Append(','); }

        private static string Escape(string s)
        {
            if (string.IsNullOrEmpty(s)) return s ?? "";
            var sb = new StringBuilder(s.Length + 8);
            foreach (var ch in s)
            {
                switch (ch)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (ch < 0x20) sb.Append("\\u").Append(((int)ch).ToString("x4"));
                        else sb.Append(ch);
                        break;
                }
            }
            return sb.ToString();
        }
    }
}
