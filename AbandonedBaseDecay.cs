using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using Oxide.Core;
using Oxide.Core.Libraries.Covalence;
using Oxide.Core.Plugins;
using Rust;
using UnityEngine;

namespace Oxide.Plugins
{
    [Info("AbandonedBaseDecay", "candidate", "0.1.0")]
    [Description("Classifies player-built bases as abandoned and accelerates their decay.")]
    public class AbandonedBaseDecay : RustPlugin
    {
        const string PermAdmin = "abandonedbasedecay.admin";

        // stock decay.duration default in seconds (8 days)
        const float StockDecayDuration = 8f * 24f * 3600f;
        const float DeployableRadius = 3f;

        Configuration config;
        StoredData data;
        Coroutine indexCo;
        Coroutine decayCo;
        Timer decayTimer;
        Timer saveTimer;

        readonly Dictionary<ulong, uint> entityToBuilding = new Dictionary<ulong, uint>(8192);
        readonly Dictionary<uint, BuildingState> buildings = new Dictionary<uint, BuildingState>(2048);

        bool ready;
        bool dirty;

        void Init()
        {
            permission.RegisterPermission(PermAdmin, this);
            LoadStoredData();
        }

        void OnServerInitialized(bool initial)
        {
            DetectWipe();

            indexCo = ServerMgr.Instance.StartCoroutine(BuildInitialIndex());
            decayTimer = timer.Every(config.DecayPass.IntervalSeconds, OnDecayTick);
            saveTimer = timer.Every(60f, () => {
                if (dirty) { SaveStoredData(); dirty = false; }
            });

            foreach (var p in BasePlayer.activePlayerList)
            {
                if (p != null) RecordConnect(p);
            }
        }

        void Unload()
        {
            if (indexCo != null && ServerMgr.Instance != null)
            {
                ServerMgr.Instance.StopCoroutine(indexCo);
                indexCo = null;
            }
            if (decayCo != null && ServerMgr.Instance != null)
            {
                ServerMgr.Instance.StopCoroutine(decayCo);
                decayCo = null;
            }
            decayTimer?.Destroy();
            saveTimer?.Destroy();

            if (data != null) SaveStoredData();
        }

        void OnNewSave(string filename)
        {
            Puts("Wipe detected, clearing per-wipe state");
            data.WipeStartUnix = NowUnix();
            data.WipeSeed = World.Seed;
            data.ExemptBuildings.Clear();
            foreach (var kv in data.Players)
            {
                kv.Value.FirstSeenThisWipeUnix = 0;
                kv.Value.SessionsThisWipe = 0;
            }
            dirty = true;
        }

        // initial index sweep — one pass over BaseNetworkable.serverEntities, yielding
        // every N to stay frame-friendly. After this the index is maintained by hooks.
        IEnumerator BuildInitialIndex()
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            int n = 0;
            int yieldEvery = Mathf.Max(50, config.DecayPass.FramePauseEveryNEntities);

            foreach (var net in BaseNetworkable.serverEntities)
            {
                var ent = net as BaseEntity;
                if (ent == null) { n++; continue; }
                IndexEntity(ent);
                n++;
                if (n % yieldEvery == 0) yield return null;
            }

            sw.Stop();
            Puts($"Index built: {entityToBuilding.Count} entities across {buildings.Count} buildings in {sw.ElapsedMilliseconds}ms.");

            ready = true;
            indexCo = null;
        }

        void IndexEntity(BaseEntity ent)
        {
            if (ent == null || ent.IsDestroyed || ent.net == null) return;
            var nid = ent.net.ID.Value;

            if (ent is BuildingBlock bb)
            {
                var bid = bb.buildingID;
                entityToBuilding[nid] = bid;
                GetOrCreateBuilding(bid).BuildingBlocks.Add(nid);
                return;
            }

            if (ent is BuildingPrivlidge priv)
            {
                var bid = priv.buildingID;
                entityToBuilding[nid] = bid;
                GetOrCreateBuilding(bid).ToolCupboards.Add(nid);
                return;
            }

            if (IsTrackedDeployable(ent))
            {
                var bid = ResolveBuildingForDeployable(ent);
                if (bid == 0) return;

                entityToBuilding[nid] = bid;
                var st = GetOrCreateBuilding(bid);
                if (ent is Door) st.Doors.Add(nid);
                else if (ent is StorageContainer) st.Containers.Add(nid);
                else if (ent is SleepingBag) st.SleepingBags.Add(nid);
                else st.OtherDeployables.Add(nid);
            }
        }

        bool IsTrackedDeployable(BaseEntity ent)
        {
            return ent is Door
                || ent is StorageContainer
                || ent is SleepingBag
                || ent is BaseOven
                || ent is ResearchTable
                || ent is RepairBench
                || ent is Workbench;
        }

        // closest BuildingBlock within DeployableRadius of the given entity, or 0
        uint ResolveBuildingForDeployable(BaseEntity ent)
        {
            var hits = new List<BuildingBlock>();
            Vis.Entities<BuildingBlock>(ent.transform.position, DeployableRadius, hits);
            if (hits.Count == 0) return 0;

            BuildingBlock best = null;
            float bestSqr = float.MaxValue;
            foreach (var b in hits)
            {
                if (b == null || b.IsDestroyed) continue;
                var d = (b.transform.position - ent.transform.position).sqrMagnitude;
                if (d < bestSqr) { bestSqr = d; best = b; }
            }
            return best != null ? best.buildingID : 0u;
        }

        BuildingState GetOrCreateBuilding(uint bid)
        {
            if (!buildings.TryGetValue(bid, out var s))
            {
                s = new BuildingState { BuildingId = bid, FirstSeenUnix = NowUnix() };
                buildings[bid] = s;
            }
            return s;
        }

        void OnEntitySpawned(BaseNetworkable net)
        {
            var ent = net as BaseEntity;
            if (ent != null) IndexEntity(ent);
        }

        void OnEntityBuilt(Planner planner, GameObject go)
        {
            if (go == null) return;
            var ent = go.GetComponent<BaseEntity>();
            if (ent == null) return;
            IndexEntity(ent);

            var owner = planner?.GetOwnerPlayer();
            if (owner != null && ent.net != null
                && entityToBuilding.TryGetValue(ent.net.ID.Value, out var bid))
            {
                StampInteraction(bid);
                TouchPlayer(owner.userID);
            }
        }

        void OnEntityKill(BaseNetworkable net)
        {
            var ent = net as BaseEntity;
            if (ent == null || ent.net == null) return;

            var nid = ent.net.ID.Value;
            if (!entityToBuilding.TryGetValue(nid, out var bid)) return;
            entityToBuilding.Remove(nid);

            if (buildings.TryGetValue(bid, out var st))
            {
                st.BuildingBlocks.Remove(nid);
                st.ToolCupboards.Remove(nid);
                st.Doors.Remove(nid);
                st.Containers.Remove(nid);
                st.SleepingBags.Remove(nid);
                st.OtherDeployables.Remove(nid);

                if (st.IsEmpty()) buildings.Remove(bid);
            }
        }

        // raid event detection — BuildingBlock killed by explosive/heat stamps the building
        void OnEntityDeath(BaseCombatEntity entity, HitInfo info)
        {
            if (entity == null || info == null) return;

            if (entity is BuildingBlock bb)
            {
                var dt = info.damageTypes;
                bool raid = dt.Get(DamageType.Explosion) > 0
                         || dt.Get(DamageType.Heat) > 0
                         || dt.Get(DamageType.AntiVehicle) > 0;
                if (raid && buildings.TryGetValue(bb.buildingID, out var st))
                {
                    st.LastRaidEventUnix = NowUnix();
                }
            }
        }

        void OnPlayerConnected(BasePlayer player)
        {
            if (player != null) RecordConnect(player);
        }

        void OnPlayerDisconnected(BasePlayer player, string reason)
        {
            if (player != null) RecordDisconnect(player);
        }

        void OnDoorUsed(Door door, BasePlayer player)
        {
            if (door == null || player == null || door.net == null) return;
            if (entityToBuilding.TryGetValue(door.net.ID.Value, out var bid))
                StampInteraction(bid);
        }

        void OnLootEntity(BasePlayer player, BaseEntity entity)
        {
            if (entity == null || player == null || entity.net == null) return;
            if (entityToBuilding.TryGetValue(entity.net.ID.Value, out var bid))
                StampInteraction(bid);
        }

        // Player-attributable damage counts as activity; decay damage is ignored.
        void OnEntityTakeDamage(BaseCombatEntity entity, HitInfo info)
        {
            if (entity == null || info == null) return;
            if (!(info.Initiator is BasePlayer)) return;
            if (entity.net == null) return;
            if (!entityToBuilding.TryGetValue(entity.net.ID.Value, out var bid)) return;
            StampInteraction(bid);
        }

        // per-player throttle so we don't run a Vis sphere query on every single trigger pull
        readonly Dictionary<ulong, int> lastFireStampUnix = new Dictionary<ulong, int>();

        // Gunfire within FireProximityRadius of a building stamps interaction. Catches the
        // raiders-shooting-the-walls case the door/loot/damage hooks miss. Throttled per
        // shooter so a player mag-dumping doesn't burn the CPU on sphere queries.
        void OnWeaponFired(BaseProjectile projectile, BasePlayer player)
        {
            if (player == null) return;
            var now = NowUnix();
            if (lastFireStampUnix.TryGetValue(player.userID, out var last)
                && now - last < config.WeaponFire.PerShooterCooldownSeconds) return;
            lastFireStampUnix[player.userID] = now;
            StampInteractionNearPosition(player.transform.position, config.WeaponFire.ProximityRadius);
        }

        // Same surface for rocket launches and thrown explosives — also "weapon fire."
        void OnRocketLaunched(BasePlayer player, BaseEntity entity)
        {
            if (player == null) return;
            StampInteractionNearPosition(player.transform.position, config.WeaponFire.ProximityRadius);
        }

        void OnExplosiveThrown(BasePlayer player, BaseEntity entity)
        {
            if (player == null) return;
            StampInteractionNearPosition(player.transform.position, config.WeaponFire.ProximityRadius);
        }

        // Finds the nearest BuildingBlock to a position and stamps its building. Used by
        // the weapon-fire hooks to attribute gunfire to a specific base.
        void StampInteractionNearPosition(Vector3 pos, float radius)
        {
            var hits = new List<BuildingBlock>();
            Vis.Entities<BuildingBlock>(pos, radius, hits);
            if (hits.Count == 0) return;

            BuildingBlock nearest = null;
            float bestSqr = float.MaxValue;
            foreach (var b in hits)
            {
                if (b == null || b.IsDestroyed) continue;
                var d = (b.transform.position - pos).sqrMagnitude;
                if (d < bestSqr) { bestSqr = d; nearest = b; }
            }
            if (nearest == null) return;
            StampInteraction(nearest.buildingID);
        }

        void StampInteraction(uint bid)
        {
            if (buildings.TryGetValue(bid, out var s)) s.LastInteractionUnix = NowUnix();
        }

        void RecordConnect(BasePlayer player)
        {
            var rec = GetOrCreatePlayer(player.userID);
            var now = NowUnix();
            rec.LastConnectUnix = now;
            rec.LastSeenUnix = now;
            rec.CurrentlyOnline = true;
            if (rec.FirstSeenThisWipeUnix == 0) rec.FirstSeenThisWipeUnix = now;
            if (rec.FirstSeenEverUnix == 0) rec.FirstSeenEverUnix = now;
            rec.SessionsThisWipe++;
            rec.DisplayName = player.displayName ?? rec.DisplayName;
            dirty = true;
        }

        void RecordDisconnect(BasePlayer player)
        {
            var rec = GetOrCreatePlayer(player.userID);
            var now = NowUnix();
            rec.LastDisconnectUnix = now;
            rec.LastSeenUnix = now;
            rec.CurrentlyOnline = false;
            dirty = true;
        }

        void TouchPlayer(ulong uid)
        {
            var rec = GetOrCreatePlayer(uid);
            rec.LastSeenUnix = NowUnix();
            dirty = true;
        }

        PlayerActivity GetOrCreatePlayer(ulong steamId)
        {
            if (!data.Players.TryGetValue(steamId, out var rec))
            {
                rec = new PlayerActivity { SteamId = steamId };
                data.Players[steamId] = rec;
            }
            return rec;
        }

        void OnDecayTick()
        {
            if (!ready) return;
            if (decayCo != null) return;
            decayCo = ServerMgr.Instance.StartCoroutine(DecayPass());
        }

        IEnumerator DecayPass()
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var histo = new int[5];
            float totalDamage = 0f;
            int totalHit = 0;
            var topByDamage = new List<(uint, float)>();

            int yieldEvery = Mathf.Max(1, config.DecayPass.BuildingsPerFrame);
            int processed = 0;

            var keys = buildings.Keys.ToArray();
            foreach (var bid in keys)
            {
                if (!buildings.TryGetValue(bid, out var state)) { processed++; continue; }
                if (data.ExemptBuildings.Contains(bid)) { processed++; continue; }

                var signals = ExtractSignals(state);
                var cls = ClassifyFromSignals(signals, NowUnix() - data.WipeStartUnix);

                state.LastClassification = cls;
                histo[(int)cls]++;

                if (cls != Classification.Active)
                {
                    float dmg = 0f;
                    if (!config.Modes.DryRun) dmg = ApplyAcceleratedDecay(state, cls);
                    totalDamage += dmg;
                    if (dmg > 0f) { totalHit++; topByDamage.Add((bid, dmg)); }
                }

                processed++;
                if (processed % yieldEvery == 0) yield return null;
            }

            sw.Stop();
            topByDamage.Sort((a, b) => b.Item2.CompareTo(a.Item2));
            var top = string.Join(", ", topByDamage.Take(5).Select(t => $"#{t.Item1}({t.Item2:F2}hp)"));

            string mode = config.Modes.DryRun ? " [DRY-RUN]" : "";
            Puts($"Decay pass{mode}: Active={histo[0]} Stale={histo[1]} Abandoned={histo[2]} Deep={histo[3]} Spam={histo[4]}, " +
                 $"applied {totalDamage:F2}hp across {totalHit} buildings in {sw.ElapsedMilliseconds}ms. " +
                 (top.Length > 0 ? $"Top: {top}" : ""));

            decayCo = null;
        }

        // Reads building state into a BuildingSignals struct. The signals struct is
        // pure data; ClassifyFromSignals consumes it without re-reading game state.
        BuildingSignals ExtractSignals(BuildingState state)
        {
            var sig = new BuildingSignals();
            var now = NowUnix();

            var owners = new HashSet<ulong>();
            bool ownersAllOfflineForSpam;
            {
                bool anyTcEverAuthed = false;

                foreach (var tcId in state.ToolCupboards)
                {
                    var tc = BaseNetworkable.serverEntities.Find(new NetworkableId(tcId)) as BuildingPrivlidge;
                    if (tc == null || tc.IsDestroyed) continue;
                    if (tc.authorizedPlayers != null)
                    {
                        if (tc.authorizedPlayers.Count > 0) anyTcEverAuthed = true;
                        // authorizedPlayers is List<ulong> on current Rust builds
                        foreach (var p in tc.authorizedPlayers) owners.Add(p);
                    }
                }

                // no TC auth, fall back to BuildingBlock OwnerID and SleepingBag OwnerID
                if (owners.Count == 0)
                {
                    foreach (var bbId in state.BuildingBlocks)
                    {
                        var bb = BaseNetworkable.serverEntities.Find(new NetworkableId(bbId)) as BuildingBlock;
                        if (bb != null && bb.OwnerID != 0) owners.Add(bb.OwnerID);
                    }
                    foreach (var bagId in state.SleepingBags)
                    {
                        var bag = BaseNetworkable.serverEntities.Find(new NetworkableId(bagId)) as SleepingBag;
                        if (bag != null && bag.OwnerID != 0) owners.Add(bag.OwnerID);
                    }
                }

                float bestScore = 0f;
                int bestSeenUnix = 0;
                foreach (var oid in owners)
                {
                    int seen = 0;
                    if (data.Players.TryGetValue(oid, out var rec))
                        seen = rec.CurrentlyOnline ? now : rec.LastSeenUnix;

                    var s = OwnerRecencyScore(now - seen);
                    if (s > bestScore) { bestScore = s; bestSeenUnix = seen; }
                }
                sig.OwnerRecency = bestScore;
                sig.NewestOwnerSeenUnix = bestSeenUnix;
                sig.AnyTcEverAuthed = anyTcEverAuthed;
                sig.OwnerCount = owners.Count;

                bool allOwnersNew = owners.Count > 0;
                bool anyActiveEnough = false;
                foreach (var oid in owners)
                {
                    if (!data.Players.TryGetValue(oid, out var rec)) { allOwnersNew = false; break; }
                    var firstSeen = rec.FirstSeenThisWipeUnix;
                    if (firstSeen == 0 || (now - firstSeen) > config.NewPlayerGrace.WindowDays * 86400)
                    {
                        allOwnersNew = false;
                        break;
                    }
                    int played = rec.LastSeenUnix - firstSeen;
                    int gone = now - rec.LastSeenUnix;
                    if (played > 0 && gone <= played) anyActiveEnough = true;
                }
                sig.InNewPlayerGrace = allOwnersNew && anyActiveEnough;

                ownersAllOfflineForSpam = OwnerOfflineLongerThanHours(
                    owners, config.SpamDetection.OwnerOfflineHours, now);
            }

            sig.Interaction = state.LastInteractionUnix == 0
                ? 0f
                : InteractionRecencyScore(now - state.LastInteractionUnix);

            float upkeepHoursMax = 0f;
            int tcCount = 0;
            foreach (var tcId in state.ToolCupboards)
            {
                var tc = BaseNetworkable.serverEntities.Find(new NetworkableId(tcId)) as BuildingPrivlidge;
                if (tc == null || tc.IsDestroyed) continue;
                tcCount++;
                var hrs = EstimateUpkeepHours(tc);
                if (hrs > upkeepHoursMax) upkeepHoursMax = hrs;
            }
            sig.Upkeep = UpkeepScore(upkeepHoursMax);
            sig.UpkeepHoursMax = upkeepHoursMax;
            sig.TcCount = tcCount;

            float twigF = 0, woodF = 0, stoneF = 0, metalF = 0, hqmF = 0;
            int totalBb = 0;
            foreach (var bbId in state.BuildingBlocks)
            {
                var bb = BaseNetworkable.serverEntities.Find(new NetworkableId(bbId)) as BuildingBlock;
                if (bb == null || bb.IsDestroyed) continue;
                totalBb++;
                switch (bb.grade)
                {
                    case BuildingGrade.Enum.Twigs: twigF++; break;
                    case BuildingGrade.Enum.Wood: woodF++; break;
                    case BuildingGrade.Enum.Stone: stoneF++; break;
                    case BuildingGrade.Enum.Metal: metalF++; break;
                    case BuildingGrade.Enum.TopTier: hqmF++; break;
                }
            }
            sig.TotalBlocks = totalBb;
            if (totalBb > 0)
            {
                twigF /= totalBb; woodF /= totalBb; stoneF /= totalBb; metalF /= totalBb; hqmF /= totalBb;
                sig.Investment = 0.20f * woodF + 0.70f * stoneF + 1.00f * metalF + 1.00f * hqmF;
                sig.TwigFraction = twigF;
            }

            sig.SleeperRecency = ComputeSleeperRecency(state, now);

            sig.NearestMonumentDistance = ComputeNearestMonumentDistance(state);
            sig.NearMonument = sig.NearestMonumentDistance < config.MonumentProximity.HighValueRange;

            sig.MatchesSpamProfile =
                totalBb > 0
                && totalBb <= config.SpamDetection.MaxBlocks
                && twigF >= config.SpamDetection.TwigFraction
                && (tcCount == 0 || !sig.AnyTcEverAuthed)
                && state.Doors.Count == 0
                && state.Containers.Count == 0
                && state.OtherDeployables.Count == 0
                && state.SleepingBags.Count == 0
                && ownersAllOfflineForSpam;

            sig.InRaidGrace = state.LastRaidEventUnix > 0
                && (now - state.LastRaidEventUnix) < config.RaidGrace.WindowHours * 3600;

            return sig;
        }

        // returns true if every owner has been offline at least `hours`, or set is empty
        bool OwnerOfflineLongerThanHours(HashSet<ulong> owners, int hours, int now)
        {
            if (owners == null || owners.Count == 0) return true;
            foreach (var oid in owners)
            {
                if (!data.Players.TryGetValue(oid, out var rec)) continue;
                int seen = rec.CurrentlyOnline ? now : rec.LastSeenUnix;
                if ((now - seen) < hours * 3600) return false;
            }
            return true;
        }

        // Returns distance in meters from a representative block in the building to the
        // nearest monument. float.MaxValue if no blocks or no monuments loaded.
        float ComputeNearestMonumentDistance(BuildingState state)
        {
            if (state.BuildingBlocks.Count == 0) return float.MaxValue;
            if (TerrainMeta.Path == null || TerrainMeta.Path.Monuments == null) return float.MaxValue;

            Vector3 bbPos = Vector3.zero;
            bool found = false;
            foreach (var bbId in state.BuildingBlocks)
            {
                var bb = BaseNetworkable.serverEntities.Find(new NetworkableId(bbId)) as BuildingBlock;
                if (bb == null || bb.IsDestroyed) continue;
                bbPos = bb.transform.position;
                found = true;
                break;
            }
            if (!found) return float.MaxValue;

            float minDist = float.MaxValue;
            foreach (var mon in TerrainMeta.Path.Monuments)
            {
                if (mon == null) continue;
                float d = Vector3.Distance(bbPos, mon.transform.position);
                if (d < minDist) minDist = d;
            }
            return minDist;
        }

        float ComputeSleeperRecency(BuildingState state, int now)
        {
            float best = 0f;
            foreach (var bagId in state.SleepingBags)
            {
                var bag = BaseNetworkable.serverEntities.Find(new NetworkableId(bagId)) as SleepingBag;
                if (bag == null || bag.IsDestroyed || bag.OwnerID == 0) continue;
                if (!data.Players.TryGetValue(bag.OwnerID, out var rec)) continue;
                int seen = rec.CurrentlyOnline ? now : rec.LastSeenUnix;
                var s = OwnerRecencyScore(now - seen);
                if (s > best) best = s;
            }
            return best;
        }

        float OwnerRecencyScore(int secondsAgo)
        {
            float hours = secondsAgo / 3600f;
            var c = config.Signals.OwnerRecencyCurve;
            if (hours <= c.FullScoreUntilHours) return 1.0f;
            if (hours <= c.GentleDecayUntilHours)
                return Mathf.Lerp(1.0f, c.GentleDecayEndScore,
                    (hours - c.FullScoreUntilHours) / (c.GentleDecayUntilHours - c.FullScoreUntilHours));
            if (hours <= c.MidDecayUntilHours)
                return Mathf.Lerp(c.GentleDecayEndScore, c.MidDecayEndScore,
                    (hours - c.GentleDecayUntilHours) / (c.MidDecayUntilHours - c.GentleDecayUntilHours));
            if (hours <= c.ZeroAtHours)
                return Mathf.Lerp(c.MidDecayEndScore, 0f,
                    (hours - c.MidDecayUntilHours) / (c.ZeroAtHours - c.MidDecayUntilHours));
            return 0f;
        }

        float InteractionRecencyScore(int secondsAgo)
        {
            float hours = secondsAgo / 3600f;
            if (hours <= 24f) return 1.0f;
            if (hours <= 96f) return Mathf.Lerp(1.0f, 0.5f, (hours - 24f) / 72f);
            if (hours <= 168f) return Mathf.Lerp(0.5f, 0.0f, (hours - 96f) / 72f);
            return 0f;
        }

        float UpkeepScore(float hours)
        {
            if (hours >= 48f) return 1.0f;
            if (hours >= 12f) return Mathf.Lerp(0.6f, 1.0f, (hours - 12f) / 36f);
            if (hours >= 1f)  return Mathf.Lerp(0.3f, 0.6f, (hours - 1f) / 11f);
            if (hours > 0f)   return Mathf.Lerp(0.0f, 0.3f, hours);
            return 0f;
        }

        // Estimates hours of upkeep remaining from TC inventory vs CalculateUpkeepCostAmounts
        // output. Wrapped in try/catch because the upkeep API names occasionally drift between
        // Rust builds.
        float EstimateUpkeepHours(BuildingPrivlidge tc)
        {
            try
            {
                var cost = new List<ItemAmount>();
                tc.CalculateUpkeepCostAmounts(cost, 1f);
                float periodMin = ConVar.Decay.upkeep_period_minutes;
                if (periodMin <= 0) periodMin = 60f;

                if (cost.Count == 0 || tc.inventory == null) return 0f;

                float minHours = float.MaxValue;
                foreach (var ia in cost)
                {
                    if (ia.amount <= 0f) continue;
                    int have = tc.inventory.GetAmount(ia.itemDef.itemid, true);
                    float periods = have / ia.amount;
                    float h = periods * (periodMin / 60f);
                    if (h < minHours) minHours = h;
                }
                return minHours == float.MaxValue ? 0f : minHours;
            }
            catch (Exception ex)
            {
                PrintWarning($"EstimateUpkeepHours failed for TC {tc?.net?.ID}: {ex.Message}");
                return 0f;
            }
        }

        // Pure function on a BuildingSignals struct. The decay pass calls this and so does
        // abd.selftest. Ordering of the Classification enum matters — new-player grace bumps
        // a class one step toward Active by subtracting 1.
        public Classification ClassifyFromSignals(BuildingSignals s, int wipeAgeSeconds)
        {
            if (s.MatchesSpamProfile) return Classification.Spam;
            if (s.TotalBlocks == 0) return Classification.Active;
            if (s.InRaidGrace) return Classification.Active;

            var w = config.Signals.Weights;
            float composite =
                s.OwnerRecency  * w.OwnerRecency
              + s.Interaction   * w.Interaction
              + s.Upkeep        * w.Upkeep
              + s.Investment    * w.Investment
              + s.SleeperRecency* w.Sleeper;

            // Bases close to a monument get a stricter rubric — bias the composite down
            // so a building 100m from Launch Site needs more activity to stay Active than
            // one in the woods. See SPEC.md §2.7.
            if (s.NearMonument)
                composite -= config.MonumentProximity.CompositeBias;

            int wipeDays = wipeAgeSeconds / 86400;
            float shift = 0f;
            if (wipeDays < config.Thresholds.EarlyWipeDays) shift = -config.Thresholds.EarlyWipeShift;
            else if (wipeDays > config.Thresholds.LateWipeStartDay) shift = +config.Thresholds.LateWipeShift;

            float tActive  = config.Thresholds.ActiveMin  + shift;
            float tStale   = config.Thresholds.StaleMin   + shift;
            float tAbandon = config.Thresholds.AbandonMin + shift;

            Classification cls;
            if (composite >= tActive) cls = Classification.Active;
            else if (composite >= tStale) cls = Classification.Stale;
            else if (composite >= tAbandon) cls = Classification.Abandoned;
            else cls = Classification.DeepAbandoned;

            if (s.InNewPlayerGrace && cls != Classification.Active)
                cls = (Classification)((int)cls - 1);

            return cls;
        }

        float ApplyAcceleratedDecay(BuildingState state, Classification cls)
        {
            float mult = MultiplierFor(cls);
            if (mult <= 1.0f) return 0f;

            // upkeep-paying buildings are excluded — classification should never hit this,
            // but it's a cheap final guard
            if (BuildingHasUpkeepFloor(state)) return 0f;

            if (cls != Classification.Spam && BuildingHasNewPlayerBag(state)) return 0f;

            float passSeconds = config.DecayPass.IntervalSeconds;
            float stockFraction = passSeconds / StockDecayDuration;
            float ourFraction = stockFraction * (mult - 1.0f);

            float total = 0f;
            int hit = 0;
            int batch = config.DecayPass.DecayBatchSize;
            int started = state.NextDamageCursor;

            var ids = state.BuildingBlocks.ToList();
            if (ids.Count == 0) return 0f;

            for (int i = 0; i < ids.Count && hit < batch; i++)
            {
                int idx = (started + i) % ids.Count;
                var bb = BaseNetworkable.serverEntities.Find(new NetworkableId(ids[idx])) as BuildingBlock;
                if (bb == null || bb.IsDestroyed) continue;

                float dmg = bb.MaxHealth() * ourFraction;
                if (dmg <= 0f) continue;

                bb.Hurt(dmg, DamageType.Decay, null, useProtection: true);
                total += dmg;
                hit++;
            }

            state.NextDamageCursor = (started + hit) % Mathf.Max(1, ids.Count);
            return total;
        }

        float MultiplierFor(Classification cls)
        {
            switch (cls)
            {
                case Classification.Active: return 1.0f;
                case Classification.Stale: return config.Multipliers.Stale;
                case Classification.Abandoned: return config.Multipliers.Abandoned;
                case Classification.DeepAbandoned: return config.Multipliers.DeepAbandoned;
                case Classification.Spam: return config.Multipliers.Spam;
                default: return 1.0f;
            }
        }

        bool BuildingHasUpkeepFloor(BuildingState state)
        {
            foreach (var tcId in state.ToolCupboards)
            {
                var tc = BaseNetworkable.serverEntities.Find(new NetworkableId(tcId)) as BuildingPrivlidge;
                if (tc == null || tc.IsDestroyed) continue;
                if (EstimateUpkeepHours(tc) >= 1f) return true;
            }
            return false;
        }

        bool BuildingHasNewPlayerBag(BuildingState state)
        {
            int now = NowUnix();
            foreach (var bagId in state.SleepingBags)
            {
                var bag = BaseNetworkable.serverEntities.Find(new NetworkableId(bagId)) as SleepingBag;
                if (bag == null || bag.OwnerID == 0) continue;
                if (!data.Players.TryGetValue(bag.OwnerID, out var rec)) continue;
                if (rec.FirstSeenThisWipeUnix == 0) continue;
                if ((now - rec.FirstSeenThisWipeUnix) <= config.NewPlayerGrace.WindowDays * 86400)
                    return true;
            }
            return false;
        }

        [ConsoleCommand("abd.status")]
        void CmdStatus(ConsoleSystem.Arg arg)
        {
            if (!HasAdmin(arg)) return;

            if (arg.Args == null || arg.Args.Length == 0)
            {
                arg.ReplyWith(StatusHistogram());
                return;
            }

            string target = arg.Args[0];
            ulong steamId = ResolveSteamId(target);
            if (steamId == 0)
            {
                arg.ReplyWith($"Could not resolve '{target}' to a SteamID.");
                return;
            }

            var sb = new StringBuilder();
            sb.AppendLine($"Buildings touched by {steamId}:");
            int found = 0;
            foreach (var kv in buildings)
            {
                var state = kv.Value;
                if (!BuildingInvolvesPlayer(state, steamId)) continue;
                var signals = ExtractSignals(state);
                var cls = ClassifyFromSignals(signals, NowUnix() - data.WipeStartUnix);
                sb.AppendLine($"  building #{kv.Key}: blocks={state.BuildingBlocks.Count} TCs={state.ToolCupboards.Count} " +
                              $"score~{ComputeComposite(signals):F1} class={cls} " +
                              $"ownerRec={signals.OwnerRecency:F2} interact={signals.Interaction:F2} " +
                              $"upkeep={signals.Upkeep:F2}({signals.UpkeepHoursMax:F1}h) " +
                              $"invest={signals.Investment:F2} sleepers={signals.SleeperRecency:F2} " +
                              $"raidGrace={signals.InRaidGrace} newPlayerGrace={signals.InNewPlayerGrace}");
                found++;
            }
            if (found == 0) sb.AppendLine("  (none found)");
            arg.ReplyWith(sb.ToString());
        }

        [ConsoleCommand("abd.scan")]
        void CmdScan(ConsoleSystem.Arg arg)
        {
            if (!HasAdmin(arg)) return;
            if (decayCo != null) { arg.ReplyWith("Pass already running."); return; }
            arg.ReplyWith("Triggering decay pass...");
            decayCo = ServerMgr.Instance.StartCoroutine(DecayPass());
        }

        [ConsoleCommand("abd.exempt")]
        void CmdExempt(ConsoleSystem.Arg arg)
        {
            if (!HasAdmin(arg)) return;
            if (arg.Args == null || arg.Args.Length == 0)
            {
                arg.ReplyWith($"Usage: abd.exempt <buildingID> [on|off]. Current exempts: {data.ExemptBuildings.Count}");
                return;
            }
            if (!uint.TryParse(arg.Args[0], out var bid))
            {
                arg.ReplyWith($"Could not parse buildingID '{arg.Args[0]}'");
                return;
            }
            bool on = arg.Args.Length < 2 || arg.Args[1].ToLowerInvariant() == "on";
            if (on) data.ExemptBuildings.Add(bid);
            else data.ExemptBuildings.Remove(bid);
            dirty = true;
            arg.ReplyWith($"Building #{bid} exempt={on}.");
        }

        [ConsoleCommand("abd.dryrun")]
        void CmdDryrun(ConsoleSystem.Arg arg)
        {
            if (!HasAdmin(arg)) return;
            if (arg.Args == null || arg.Args.Length == 0)
            {
                arg.ReplyWith($"Dry-run is currently {config.Modes.DryRun}.");
                return;
            }
            bool on = arg.Args[0].ToLowerInvariant() == "true" || arg.Args[0] == "1";
            config.Modes.DryRun = on;
            SaveConfig();
            arg.ReplyWith($"Dry-run set to {on}.");
        }

        [ConsoleCommand("abd.selftest")]
        void CmdSelftest(ConsoleSystem.Arg arg)
        {
            if (!HasAdmin(arg)) return;
            arg.ReplyWith(RunSelfTests());
        }

        bool HasAdmin(ConsoleSystem.Arg arg)
        {
            if (arg.Connection == null) return true;   // RCON
            var player = arg.Player();
            if (player == null) return false;
            if (player.IsAdmin) return true;
            if (permission.UserHasPermission(player.UserIDString, PermAdmin)) return true;
            arg.ReplyWith("Permission denied.");
            return false;
        }

        string StatusHistogram()
        {
            var histo = new int[5];
            foreach (var kv in buildings) histo[(int)kv.Value.LastClassification]++;
            return $"Buildings: total={buildings.Count} " +
                   $"Active={histo[0]} Stale={histo[1]} Abandoned={histo[2]} Deep={histo[3]} Spam={histo[4]}. " +
                   $"DryRun={config.Modes.DryRun}. WipeAgeDays={(NowUnix() - data.WipeStartUnix)/86400}.";
        }

        float ComputeComposite(BuildingSignals s)
        {
            var w = config.Signals.Weights;
            float c = s.OwnerRecency * w.OwnerRecency
                    + s.Interaction  * w.Interaction
                    + s.Upkeep       * w.Upkeep
                    + s.Investment   * w.Investment
                    + s.SleeperRecency * w.Sleeper;
            if (s.NearMonument) c -= config.MonumentProximity.CompositeBias;
            return c;
        }

        ulong ResolveSteamId(string s)
        {
            if (ulong.TryParse(s, out var u)) return u;
            var match = covalence.Players.FindPlayer(s);
            if (match != null && ulong.TryParse(match.Id, out var mu)) return mu;
            return 0;
        }

        bool BuildingInvolvesPlayer(BuildingState state, ulong steamId)
        {
            foreach (var tcId in state.ToolCupboards)
            {
                var tc = BaseNetworkable.serverEntities.Find(new NetworkableId(tcId)) as BuildingPrivlidge;
                if (tc == null || tc.IsDestroyed || tc.authorizedPlayers == null) continue;
                foreach (var p in tc.authorizedPlayers)
                {
                    if (p == steamId) return true;
                }
            }
            foreach (var bbId in state.BuildingBlocks)
            {
                var bb = BaseNetworkable.serverEntities.Find(new NetworkableId(bbId)) as BuildingBlock;
                if (bb != null && bb.OwnerID == steamId) return true;
            }
            foreach (var bagId in state.SleepingBags)
            {
                var bag = BaseNetworkable.serverEntities.Find(new NetworkableId(bagId)) as SleepingBag;
                if (bag != null && bag.OwnerID == steamId) return true;
            }
            return false;
        }

        // Synthetic test cases for the classifier. Exercises each edge case from SPEC.md
        // without needing real entities. Invoked via abd.selftest in F1 console.
        string RunSelfTests()
        {
            int pass = 0, fail = 0;
            var sb = new StringBuilder();
            void Case(string name, BuildingSignals s, int wipeDays, Classification expected)
            {
                var got = ClassifyFromSignals(s, wipeDays * 86400);
                bool ok = got == expected;
                if (ok) pass++; else fail++;
                sb.AppendLine($"  [{(ok ? "PASS" : "FAIL")}] {name}: expected={expected} got={got}");
            }

            Case("active stone base, owner online",
                new BuildingSignals
                {
                    OwnerRecency = 1.0f, Interaction = 1.0f, Upkeep = 1.0f,
                    Investment = 0.7f, SleeperRecency = 1.0f, TotalBlocks = 200, OwnerCount = 1,
                }, 5, Classification.Active);

            Case("owner 4d offline, partial upkeep",
                new BuildingSignals
                {
                    OwnerRecency = 0.55f, Interaction = 0.3f, Upkeep = 0.6f,
                    Investment = 0.7f, SleeperRecency = 0.55f, TotalBlocks = 200, OwnerCount = 1,
                }, 10, Classification.Stale);

            Case("owner 9d offline, no upkeep",
                new BuildingSignals
                {
                    OwnerRecency = 0.20f, Interaction = 0.05f, Upkeep = 0.0f,
                    Investment = 0.7f, SleeperRecency = 0.20f, TotalBlocks = 200, OwnerCount = 1,
                }, 12, Classification.Abandoned);

            Case("owner 20d offline, dead",
                new BuildingSignals
                {
                    OwnerRecency = 0f, Interaction = 0f, Upkeep = 0f,
                    Investment = 0.7f, SleeperRecency = 0f, TotalBlocks = 200, OwnerCount = 1,
                }, 20, Classification.DeepAbandoned);

            Case("twig spam profile match",
                new BuildingSignals
                {
                    OwnerRecency = 0f, Interaction = 0f, Upkeep = 0f,
                    Investment = 0f, SleeperRecency = 0f, TotalBlocks = 3, TwigFraction = 1f,
                    MatchesSpamProfile = true,
                }, 4, Classification.Spam);

            Case("raid grace forces Active",
                new BuildingSignals
                {
                    OwnerRecency = 0.0f, Interaction = 0.05f, Upkeep = 0f,
                    Investment = 0.7f, SleeperRecency = 0f, TotalBlocks = 200, OwnerCount = 1,
                    InRaidGrace = true,
                }, 10, Classification.Active);

            Case("new player grace bumps Abandoned → Stale",
                new BuildingSignals
                {
                    OwnerRecency = 0.20f, Interaction = 0.05f, Upkeep = 0f,
                    Investment = 0.7f, SleeperRecency = 0.20f, TotalBlocks = 80, OwnerCount = 1,
                    InNewPlayerGrace = true,
                }, 5, Classification.Stale);

            Case("alt keeps base alive",
                new BuildingSignals
                {
                    OwnerRecency = 1.0f, Interaction = 0.8f, Upkeep = 1.0f,
                    Investment = 0.7f, SleeperRecency = 1.0f, TotalBlocks = 200, OwnerCount = 2,
                }, 12, Classification.Active);

            Case("empty building stays Active",
                new BuildingSignals
                {
                    OwnerRecency = 0f, Interaction = 0f, Upkeep = 0f,
                    Investment = 0f, SleeperRecency = 0f, TotalBlocks = 0,
                }, 20, Classification.Active);

            // borderline-active base near a monument should tip to Stale
            // composite without bias = 0.7*40 + 0.7*25 + 0.5*20 + 0.7*10 + 0.7*5 = 64
            // composite with bias = 64 - 15 = 49 → Stale (ActiveMin=60, StaleMin=30)
            Case("borderline base near monument tips to Stale",
                new BuildingSignals
                {
                    OwnerRecency = 0.7f, Interaction = 0.7f, Upkeep = 0.5f,
                    Investment = 0.7f, SleeperRecency = 0.7f, TotalBlocks = 50, OwnerCount = 1,
                    NearMonument = true, NearestMonumentDistance = 80f,
                }, 10, Classification.Stale);

            // same building far from a monument stays Active
            Case("same base far from monument stays Active",
                new BuildingSignals
                {
                    OwnerRecency = 0.7f, Interaction = 0.7f, Upkeep = 0.5f,
                    Investment = 0.7f, SleeperRecency = 0.7f, TotalBlocks = 50, OwnerCount = 1,
                    NearMonument = false, NearestMonumentDistance = 800f,
                }, 10, Classification.Active);

            sb.Insert(0, $"Self-tests: {pass} passed, {fail} failed\n");
            return sb.ToString();
        }

        void DetectWipe()
        {
            if (data.WipeSeed == 0 || data.WipeSeed != World.Seed)
            {
                if (data.WipeSeed != 0)
                    Puts($"Wipe detected (seed changed {data.WipeSeed} → {World.Seed}). Clearing per-wipe state.");

                data.WipeSeed = World.Seed;
                data.WipeStartUnix = NowUnix();
                data.ExemptBuildings.Clear();
                foreach (var kv in data.Players)
                {
                    kv.Value.FirstSeenThisWipeUnix = 0;
                    kv.Value.SessionsThisWipe = 0;
                }
                dirty = true;
            }
        }

        void LoadStoredData()
        {
            try
            {
                data = Interface.Oxide.DataFileSystem.ReadObject<StoredData>("AbandonedBaseDecay");
            }
            catch (Exception ex)
            {
                PrintWarning($"Failed to load data file: {ex.Message}. Starting fresh.");
                data = null;
            }
            if (data == null) data = new StoredData();
        }

        void SaveStoredData() => Interface.Oxide.DataFileSystem.WriteObject("AbandonedBaseDecay", data);

        int NowUnix() => (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        protected override void LoadConfig()
        {
            base.LoadConfig();
            try
            {
                config = Config.ReadObject<Configuration>();
                if (config == null) throw new Exception("null config");
            }
            catch
            {
                PrintWarning("Config invalid or missing. Writing defaults.");
                config = Configuration.Default();
            }
            config.EnsureDefaults();
            SaveConfig();
        }

        protected override void LoadDefaultConfig() => config = Configuration.Default();
        protected override void SaveConfig() => Config.WriteObject(config, true);

        // Ordering matters — ClassifyFromSignals does (Classification)((int)cls - 1) for the
        // new-player grace bump-up step.
        public enum Classification
        {
            Active = 0,
            Stale = 1,
            Abandoned = 2,
            DeepAbandoned = 3,
            Spam = 4,
        }

        public struct BuildingSignals
        {
            public float OwnerRecency;
            public float Interaction;
            public float Upkeep;
            public float Investment;
            public float SleeperRecency;

            public bool MatchesSpamProfile;
            public bool InRaidGrace;
            public bool InNewPlayerGrace;
            public bool NearMonument;

            public int TotalBlocks;
            public int OwnerCount;
            public int TcCount;
            public float UpkeepHoursMax;
            public float TwigFraction;
            public int NewestOwnerSeenUnix;
            public bool AnyTcEverAuthed;
            public float NearestMonumentDistance;
        }

        class BuildingState
        {
            public uint BuildingId;
            public int FirstSeenUnix;
            public int LastInteractionUnix;
            public int LastRaidEventUnix;
            public Classification LastClassification = Classification.Active;
            public int NextDamageCursor;

            public HashSet<ulong> BuildingBlocks = new HashSet<ulong>();
            public HashSet<ulong> ToolCupboards = new HashSet<ulong>();
            public HashSet<ulong> Doors = new HashSet<ulong>();
            public HashSet<ulong> Containers = new HashSet<ulong>();
            public HashSet<ulong> SleepingBags = new HashSet<ulong>();
            public HashSet<ulong> OtherDeployables = new HashSet<ulong>();

            public bool IsEmpty() =>
                BuildingBlocks.Count == 0 && ToolCupboards.Count == 0 &&
                Doors.Count == 0 && Containers.Count == 0 &&
                SleepingBags.Count == 0 && OtherDeployables.Count == 0;
        }

        public class StoredData
        {
            public int WipeStartUnix;
            public uint WipeSeed;
            public HashSet<uint> ExemptBuildings = new HashSet<uint>();
            public Dictionary<ulong, PlayerActivity> Players = new Dictionary<ulong, PlayerActivity>();
        }

        public class PlayerActivity
        {
            public ulong SteamId;
            public string DisplayName;
            public int FirstSeenEverUnix;
            public int FirstSeenThisWipeUnix;
            public int LastConnectUnix;
            public int LastDisconnectUnix;
            public int LastSeenUnix;
            public bool CurrentlyOnline;
            public int SessionsThisWipe;
        }

        public class Configuration
        {
            public SignalsConfig Signals = new SignalsConfig();
            public ThresholdsConfig Thresholds = new ThresholdsConfig();
            public MultipliersConfig Multipliers = new MultipliersConfig();
            public SpamDetectionConfig SpamDetection = new SpamDetectionConfig();
            public RaidGraceConfig RaidGrace = new RaidGraceConfig();
            public NewPlayerGraceConfig NewPlayerGrace = new NewPlayerGraceConfig();
            public MonumentProximityConfig MonumentProximity = new MonumentProximityConfig();
            public WeaponFireConfig WeaponFire = new WeaponFireConfig();
            public DecayPassConfig DecayPass = new DecayPassConfig();
            public ModesConfig Modes = new ModesConfig();

            public static Configuration Default()
            {
                var c = new Configuration();
                c.EnsureDefaults();
                return c;
            }

            public void EnsureDefaults()
            {
                if (Signals == null) Signals = new SignalsConfig();
                Signals.EnsureDefaults();
                if (Thresholds == null) Thresholds = new ThresholdsConfig();
                if (Multipliers == null) Multipliers = new MultipliersConfig();
                if (SpamDetection == null) SpamDetection = new SpamDetectionConfig();
                if (RaidGrace == null) RaidGrace = new RaidGraceConfig();
                if (NewPlayerGrace == null) NewPlayerGrace = new NewPlayerGraceConfig();
                if (MonumentProximity == null) MonumentProximity = new MonumentProximityConfig();
                if (WeaponFire == null) WeaponFire = new WeaponFireConfig();
                if (DecayPass == null) DecayPass = new DecayPassConfig();
                if (Modes == null) Modes = new ModesConfig();
            }
        }

        public class SignalsConfig
        {
            public WeightsConfig Weights = new WeightsConfig();
            public OwnerRecencyCurveConfig OwnerRecencyCurve = new OwnerRecencyCurveConfig();

            public void EnsureDefaults()
            {
                if (Weights == null) Weights = new WeightsConfig();
                if (OwnerRecencyCurve == null) OwnerRecencyCurve = new OwnerRecencyCurveConfig();
            }
        }

        public class WeightsConfig
        {
            public float OwnerRecency = 40f;
            public float Interaction = 25f;
            public float Upkeep = 20f;
            public float Investment = 10f;
            public float Sleeper = 5f;
        }

        public class OwnerRecencyCurveConfig
        {
            public float FullScoreUntilHours = 24f;
            public float GentleDecayUntilHours = 72f;
            public float GentleDecayEndScore = 0.7f;
            public float MidDecayUntilHours = 168f;
            public float MidDecayEndScore = 0.3f;
            public float ZeroAtHours = 336f;
        }

        public class ThresholdsConfig
        {
            public float ActiveMin = 60f;
            public float StaleMin = 30f;
            public float AbandonMin = 10f;
            public int EarlyWipeDays = 7;
            public float EarlyWipeShift = 10f;
            public int LateWipeStartDay = 21;
            public float LateWipeShift = 5f;
        }

        public class MultipliersConfig
        {
            public float Stale = 1.5f;
            public float Abandoned = 3.0f;
            public float DeepAbandoned = 5.0f;
            public float Spam = 10.0f;
        }

        public class SpamDetectionConfig
        {
            public int MaxBlocks = 6;
            public float TwigFraction = 0.85f;
            public int OwnerOfflineHours = 48;
        }

        public class RaidGraceConfig
        {
            public int WindowHours = 48;
            public int OwnerReturnMinSessionMinutes = 30;
        }

        public class NewPlayerGraceConfig
        {
            public int WindowDays = 14;
        }

        public class MonumentProximityConfig
        {
            // A building within HighValueRange meters of any monument is treated as
            // occupying valuable real estate. The classifier subtracts CompositeBias
            // from its score, making it tip toward Stale/Abandoned earlier than an
            // equivalent woods base.
            public float HighValueRange = 150f;
            public float CompositeBias = 15f;
        }

        public class WeaponFireConfig
        {
            // Radius around a gunshot in which we consider a building "engaged with."
            // 30m catches the raid-siege case without false-positives from hunters
            // a quarter-grid away.
            public float ProximityRadius = 30f;
            public int PerShooterCooldownSeconds = 5;
        }

        public class DecayPassConfig
        {
            public float IntervalSeconds = 600f;
            public int DecayBatchSize = 50;
            public int BuildingsPerFrame = 25;
            public int FramePauseEveryNEntities = 200;
        }

        public class ModesConfig
        {
            public bool DryRun = true;
        }
    }
}
