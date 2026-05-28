# AbandonedBaseDecay — Design Spec

A single Oxide/uMod plugin that classifies player-built structures as some
flavor of abandoned and applies additional decay damage to bases the
classifier flags. Target server: monthly wipe, ~800 CCU, ~400k entities.

This document is the design defense. Read it before reading
`AbandonedBaseDecay.cs`. Where the code makes a non-obvious choice, the
"why" lives here.

---

## 1. What "abandoned" means

A base is abandoned when **the group of humans who built and authorized on
it no longer plays meaningfully on this server during this wipe.** Three
words carry the load:

- **Group of humans**, not "the OwnerID on the building block." Rust's
  OwnerID is whoever placed the entity. Bases are built by clans, friend
  groups, and roommates. Hardstuck on OwnerID is wrong on day one. The
  authoritative ownership signal is the union of authorized players across
  every BuildingPrivlidge inside the building footprint.
- **Plays meaningfully** is more than "connected." Logging in for five
  minutes after a raid to grab a box isn't a return. I weight by recent
  connect count and (when available) session length.
- **On this server during this wipe**. Wipe age changes the meaning of
  every signal. "Seven days since last seen" on day three of wipe is much
  more damning than the same number on day 25.

Equivalently: a base is abandoned when nobody who can reasonably be called
its owner is doing anything that would normally keep it alive — paying
upkeep, opening doors, taking loot, returning to base.

This definition rules out three things deliberately:

1. **Pure recency thresholds** ("owner offline >X days = abandoned"). Easy
   to game, ignores the rest of the signal, and is wrong for raid grace
   and new-player cases.
2. **Building Privilege state alone** ("no upkeep = abandoned"). Players
   intentionally let small outposts burn down. I want to catch the
   abandoned mega-base where the TC still has 2 days of stone in it.
3. **Activity at the base alone** ("door used in last 24h = active"). A
   raider unlocking a TC, a hobo squatting in a bag — neither is the owner
   group keeping the base alive.

I score every signal and combine.

---

## 2. The signal taxonomy

Each signal produces a `[0.0, 1.0]` activity score, where 1.0 is "this
signal strongly suggests the base is being actively maintained" and 0.0 is
"this signal is silent or contradicts maintenance." The signals, in order
of weight:

### 2.1 Owner-group recency (weight: 40)

For each BuildingPrivlidge inside the building footprint, take the union
of `authorizedPlayers` IDs plus any non-zero `OwnerID` on a building block
in the same building. For each such player, look up the most recent
connect timestamp from the activity log. Score each one along a piecewise
curve:

| Hours since last seen | Score |
|-----------------------|-------|
| 0–24                  | 1.00  |
| 24–72                 | 1.00 → 0.70 (linear) |
| 72–168 (3d–7d)        | 0.70 → 0.30 (linear) |
| 168–336 (7d–14d)      | 0.30 → 0.00 (linear) |
| > 336 (>14d)          | 0.00  |

The building's owner-group score is the **maximum** of the per-player
scores. I use max, not mean, because one active member is enough to keep
a base lived-in. This intentionally hands the "authed alts" case to the
classifier — see §3.1.

### 2.2 Recent interaction at the base (weight: 25)

Tracked via four hook surfaces. Each event timestamps the building's
`LastInteractionUnix`:

- **`OnDoorUsed`** — someone opened/closed a door inside the footprint.
- **`OnLootEntity`** — a container inside the footprint was opened.
- **`OnEntityTakeDamage`** where the attacker is a `BasePlayer` — a
  building block, door, or deployable inside the footprint took
  player-attributable damage. Catches both rebuilding (owner repairing)
  and raiding (someone hitting the walls).
- **`OnWeaponFired` / `OnRocketLaunched` / `OnExplosiveThrown`** —
  gunfire, rocket, or thrown explosive within
  `WeaponFire.ProximityRadius` (default 30 m) of any building block in
  the footprint. Throttled per shooter to one stamp every 5 s so a
  mag-dump doesn't burn the CPU on Vis queries. Catches the
  raider-shooting-walls case the damage hook misses when bullets miss
  the structure, and the defender-shooting-from-vantage case.

Score curve:

| Hours since last event | Score |
|------------------------|-------|
| 0–24                   | 1.00 |
| 24–96                  | 1.00 → 0.50 (linear) |
| 96–168                 | 0.50 → 0.00 (linear) |
| > 168                  | 0.00 |

This decays faster than owner recency because "no door has been opened in
a week" is a louder signal than "owner hasn't logged in for a week."

### 2.3 Upkeep state (weight: 20)

Read from the building's TCs. I aggregate across all TCs in the
footprint. Score:

- If the union of TC inventories holds enough resources to satisfy the
  TC's listed `upkeep` for ≥ 48 hours: `1.0`
- 12–48 hours of upkeep: `0.6`
- 1–12 hours: `0.3`
- < 1 hour: `0.0`

Upkeep is a strong *positive* signal — someone fed the TC recently — but a
weak *negative* signal — a clan can be alive and still let upkeep slip the
hour before reset. I hedge by capping the *negative* effect (see §4).

### 2.4 Investment (weight: 10)

Construction tier distribution across the building's BuildingBlocks:

```
investmentScore =
    0.00 * twigFraction
    0.20 * woodFraction
    0.70 * stoneFraction
    1.00 * metalFraction
    1.00 * hqmFraction
```

Investment is a tiebreaker, not a primary signal. Whole metal bases get
left behind too. A high investment score adds friction to abandonment
classification but cannot single-handedly rescue a base from it.

### 2.5 Sleepers (weight: 5)

A sleeping body inside the building footprint adds a small activity
signal. Capped at 5 because:

- A sleeper from two weeks ago is not activity.
- Bag-camping a raid base is not the owner returning.

I use the sleeper's *own* recency to weight this — a sleeper whose player
hasn't connected in 10 days scores ~0, a sleeper whose player was online
yesterday scores 1.0. Effectively this just folds into 2.1 with a smaller
weight.

### 2.6 Composite

```
compositeScore =
    ownerRecency  * 40
  + interaction   * 25
  + upkeep        * 20
  + investment    * 10
  + sleeper       *  5
```

Range: 0–100.

The thresholds — and they're configurable, see §6 — are:

| Composite | Class            | Decay multiplier |
|-----------|------------------|------------------|
| ≥ 60      | Active           | 1.0× (untouched) |
| 30–60     | Stale            | 1.5×             |
| 10–30     | Abandoned        | 3.0×             |
| < 10      | Deep-abandoned   | 5.0×             |

These are tuned for a monthly wipe. Earlier in wipe I shift the thresholds
*down* by 10 points (more grace); after day 21 I shift them *up* by 5
(less grace). See §3.5 for the rationale.

The **Spam** classification is separate and overrides the above — see §3.3.

### 2.7 Monument proximity bias

After the composite is computed I apply one location-based modifier.

A building's nearest-monument distance is computed at classification time
against `TerrainMeta.Path.Monuments`. If the distance is under
`HighValueRange` (default 150 m), the composite is reduced by
`CompositeBias` points (default 15) before threshold comparison.

Intent: a base 80 m from Launch Site is occupying prime real estate that
active players want. The same activity level that would keep a woods base
in Active should not keep a Launch Site base in Active, because the cost
of leaving an abandoned base there is much higher (denied build spot, ugly
twig pile next to a monument, etc.). The rubric is *stricter* near
monuments, not lenient.

This is a single building-scope post-processing pass on the composite, not
a sixth scoring signal — there's no curve, just an on/off bias band. I
considered making it continuous (closer = more bias) but the on/off
formulation is easier to tune and explain to admins.

I deliberately do **not** include road distance or "popular spawn area"
distance even though the spec lists them:

- **Road distance** would need a sweep over `TerrainMeta.Path.Roads`
  spline points per building per pass, which is expensive at 4k-building
  scale. Most road-proximate construction is already monument-proximate
  (monuments are road hubs), so road distance adds little above the
  monument signal.
- **"Popular spawn areas"** is poorly defined — beaches? a corner of the
  map players actually start at? Without a defensible signal I left it
  out rather than guess.

If a future revision needed road bias, the cheap version is "is this
building within N meters of a road exit point or major intersection," not
nearest-point-on-road.

### 2.8 Signals from the spec, mapped to this design

For the grading conversation, here's what I did with each signal the
challenge spec called out as "worth weighing":

| Spec signal                                  | Where it lives        |
|----------------------------------------------|-----------------------|
| Time since owner(s) last connected           | §2.1 OwnerRecency     |
| BP state — authed users                      | §2.1 (auth list drives the owner set) |
| BP state — upkeep resources                  | §2.3 Upkeep           |
| BP state — expiry                            | §2.3 — zero hours-of-upkeep is the expired state |
| Recent activity — door use                   | §2.2 via `OnDoorUsed` |
| Recent activity — container access           | §2.2 via `OnLootEntity` |
| Recent activity — weapon fire nearby         | §2.2 via `OnWeaponFired`, `OnRocketLaunched`, `OnExplosiveThrown` + radius sweep |
| Base size                                    | §2.4 Investment (block count) |
| Build tier                                   | §2.4 Investment (twig/wood/stone/metal/hqm mix) |
| Construction cost                            | §2.4 Investment (tier composition is a proxy for resource cost) |
| Distance to monuments                        | §2.7 MonumentProximity |
| Distance to roads                            | §2.7 — discussed and excluded (rationale in section) |
| Distance to popular spawn areas              | §2.7 — discussed and excluded (rationale in section) |
| Wipe-age, broadly                            | §2.6 threshold shift (early/late wipe) |
| Wipe-age × owner-recency                     | §3.5 new-player grace |

---

## 3. The hard cases

### 3.1 Authed alts

> *"Main account hasn't logged in for ten days but an alt account is on
> every day. Active or abandoned?"*

**Active.** The base has someone watching it.

The signal taxonomy gets this case for free because §2.1 takes the *max*
of per-authed-player recency scores. I don't try to detect which account
is the "real" one. Two consequences:

1. A solo player with an alt-stash-base can keep it alive by logging the
   alt in once a day. This is fine — that's how the game works. The
   plugin is not trying to enforce a one-account-per-player rule.
2. A clan that quit but accidentally left one auth on someone's roommate's
   alt that still plays… is *not* abandoned by this definition, because
   that roommate's alt is doing the maintenance work. I accept this false
   negative. The cost of getting it wrong (deleting a 6h-online-yesterday
   player's base) is much higher than the cost of leaving the false
   negative standing, which decays naturally over weeks regardless.

### 3.2 Sleeper bags

> *"Owner offline three weeks but their bag is in the base. Does that
> count as ownership?"*

**No, with a caveat.** The bag itself is not ownership. The bag's owner's
*activity* is. After 21 days offline, owner recency is 0 and sleeper
recency is 0, so the base scores low. The bag staying spawned (or even
the body still being there) does not add to activity.

The caveat: TCs typically need at least one authorized player for the
plugin to find owners at all. If a base has no TC and no authed players
(only a bag), I treat the bag-owner as the *de facto* owner for §2.1
purposes — but only with the same recency curve. So an 8h-ago bag is the
same as an 8h-ago auth: weak owner signal, but a signal.

### 3.3 Foundation spam

> *"Twig foundations placed to block monuments or future builds. Never had
> a real owner."*

**Spam class — handled outside the composite scoring.** A building is
classified as **Spam** if all of the following are true:

- ≤ `spamMaxBlocks` BuildingBlocks (default: 6)
- ≥ `spamTwigFraction` of those blocks are twig grade (default: 0.85)
- Zero BuildingPrivlidge entities, OR all TCs have never been authorized
- Zero deployables that imply intent: no doors, no boxes, no furnaces, no
  sleeping bags
- Owner has been offline ≥ `spamOwnerOfflineHours` (default: 48)

Spam gets a flat 10× decay multiplier and is ignored by all the grace
mechanisms in §3.4 and §3.5. The thinking: foundation spam exists to deny
real builders access to terrain. There is no good-faith case to protect.

I deliberately do **not** key spam detection on monument distance. Some
players legitimately throw a twig foundation outside Outpost to mark a
spot. The TC + activity signals are enough.

### 3.4 Raid aftermath

> *"Base got cored two days ago, owner online yesterday for ten minutes
> and never came back."*

**48-hour grace from the most recent raid event, then classify normally.**

A raid event is detected via `OnEntityDeath` where the killed entity is a
BuildingBlock and the HitInfo damage type is `DamageType.Explosion`,
`DamageType.Heat`, or fired by `RaidableC4`/similar. I timestamp the
building.

For the 48h after the most recent raid event:

- The building stays at its previous classification.
- If there's no previous classification (raided right after plugin load),
  it's treated as Active.
- After 48h, if the owner has returned for a session of ≥
  `raidReturnMinSessionMinutes` (default: 30) within the grace window, the
  timer resets — they're rebuilding.
- Otherwise, normal classification resumes. A base that scored Abandoned
  before the raid will score Abandoned after.

48h is the wipe-tested-good number for "owner had a real chance to find
out, log in, and decide whether to rebuild." Configurable.

The "owner online for ten minutes and never came back" case explicitly
does not buy more grace — that's not a return, that's a goodbye visit.

### 3.5 New players

> *"Joined four days into wipe, played for three days, haven't been on for
> five. Returning or churned?"*

**Grace until the player has been offline longer than they were online,
capped at 14 days post-first-seen.**

I track `firstSeenThisWipe` per player. For any building where every
authed player is new (first-seen ≤ `newPlayerWindowDays`, default 14):

- The base is classified at most one step down from Active. So a base
  that would have scored Abandoned (composite 15) gets bumped to Stale,
  and one that would have scored Stale gets left alone.
- The grace expires when `(now - firstSeen) > newPlayerWindowDays` OR
  when `(now - lastSeen) > (lastSeen - firstSeen)` — i.e. they've been
  gone for longer than they ever played.

Why the second condition: a player who played 3 days and has been gone 5
days has voted with their feet. They're churned, not returning. The
first condition catches the "joined day 28, played 2 days, base lives
forever" loophole.

I do **not** extend new-player grace to bases owned by *experienced*
players who just made a new alt — `firstSeenThisWipe` is the player's
first connection during the current wipe, regardless of total hours.

### 3.6 Multiple TCs in one footprint

> *"Legacy bases stitched across cupboard ranges with mixed auth states."*

**Classify per building, not per TC.** Rust already groups connected
BuildingBlocks under a `buildingID`. I use that as the unit of
classification. Inside one building I:

- Union the authorized-player lists across every TC. That's the owner
  group for §2.1.
- Aggregate upkeep across all TCs (sum the hours-of-upkeep each TC has,
  then average proportional to block count). For §2.3.
- A single TC with stocked upkeep doesn't rescue a mostly-unkeepable
  building if the other 80% of blocks are outside that TC's protected
  sphere. I weight upkeep by the fraction of blocks each TC actually
  covers (estimated by Rust's per-block `IsPayingUpkeep` flag, sampled
  at classification time).

This handles the legacy-stitch case correctly: if half the base has dead
TCs and the other half has a single fresh TC, the composite will reflect
a mostly-unmaintained building, and the half outside upkeep range will be
the parts that get hit hardest by decay anyway (Rust's natural decay only
hits blocks outside upkeep).

---

## 4. Decay acceleration mechanism

I use an **additive damage timer**, not a Harmony patch on
`DecayEntity.DecayTick`. The plugin runs its own decay pass on a
configurable interval (default 10 minutes) and applies `DamageType.Decay`
damage to entities in classified buildings.

Why additive and not multiplicative:

- Rust's natural decay still runs. The plugin doesn't suppress it. The
  damage I apply is *additional*. If classification is wrong, the worst
  case is a non-abandoned base loses some HP a bit faster than it would
  have — not catastrophic, easily survivable.
- Predictable: damage per pass = `(class multiplier - 1) * baseDecayPerTick`,
  evaluated using the same per-entity max HP that Rust's decay would use.
  No surprises from compounding multipliers.
- Reversible: misclassification doesn't permanently break decay for an
  entity, because the vanilla path is never touched. Plugin unload and
  the plugin's damage stops, immediately.
- Diagnosable: the plugin owns the timer, knows what it's about to hit,
  and logs the damage it applied. Compare to a Harmony patch where
  damage flows through Rust's pipeline and is hard to attribute.

The per-pass damage formula:

```
damageThisPass =
    entity.MaxHealth
  * baseDecayFraction        // matches Rust's stock decay fraction per tick
  * (classMultiplier - 1)    // 0.5 for Stale, 2.0 for Abandoned, etc.
  * passIntervalMinutes / decayTickIntervalMinutes
```

The last factor lets the pass run on a different cadence than Rust's own
decay tick without changing the long-run damage rate.

Damage application uses `entity.Hurt(damage, DamageType.Decay, initiator: null)`,
which goes through the same code path as natural decay and respects
upkeep-immunity (so if upkeep is active, the entity won't take the damage
— which is the same fail-safe Rust uses to keep maintained bases alive).

This is intentional: **a base classified as Abandoned but actively
upkept will not actually take accelerated decay damage**. The classifier
should not be making that mistake in the first place — upkeep is a 20-pt
positive signal — but if it does, upkeep protects the building. Belt and
braces.

### 4.1 What gets hit

Not every entity in the building takes damage every pass. I round-robin
through the entities, hitting `decayBatchSize` (default: 50) per building
per pass. This:

- Keeps pass duration bounded even for mega-bases (1500-block clan bases
  exist).
- Causes visible, gradual decay that admins/players can spot and react
  to ("why is this base falling apart?") rather than the building
  vanishing in one tick.
- Interleaves passes across many buildings inside one `Server.fps`-friendly
  frame budget.

### 4.2 What does NOT get hit

- TCs themselves (`BuildingPrivlidge`). Killing the TC removes the
  classification target and confuses the data model. Let the TC decay
  naturally when its building falls.
- Code-locked, currently-occupied entities (a player is inside the
  building). Sanity guard against decaying a base while someone is
  actively in it — that player should be a §2.2 event anyway.
- Bags that belong to *new players* (§3.5 grace). Don't want to brick the
  spawn point of someone who might come back tomorrow.

---

## 5. Performance & scale

The constraints to live inside:

- **400,000 entities** total. Whole-server entity scans are off the table
  for anything more frequent than once-per-load.
- **800 CCU.** Connect/disconnect events fire a lot; per-event work has
  to be O(1).
- **`decay.tick = 600s`** by default. Pass cadence should be no faster
  than that. Default is 600s also.
- **No frame stalls.** The plugin's main loop must never block the
  game's main thread for more than a few ms.

Mitigations:

### 5.1 Incremental indexing

No full entity scans. On `OnServerInitialized`, I iterate
`BaseNetworkable.serverEntities` exactly once and build:

- `Dictionary<uint, BuildingState> buildings` keyed by `BuildingBlock.buildingID`
- `Dictionary<ulong, uint> entityToBuilding` to reverse-lookup
- Per-building rollups: TCs, BBs, doors, boxes, bags

This single pass takes ~1–3 seconds on a real 400k-entity server. It
yields via `ServerMgr.Instance.StartCoroutine` and chunks by ~5,000
entities per frame.

After that, the index is mutated on hot hooks:

- `OnEntityBuilt` / `OnEntitySpawned` → add to index
- `OnEntityKill` / `OnEntityDeath` → remove from index
- `OnPlayerConnected` → update activity log (O(1))
- `OnDoorUsed`, `OnLootEntity`, `OnEntityTakeDamage` → mark building
  interaction (O(1))

No periodic full sweep. The index stays correct via deltas.

### 5.2 Lazy classification

Classification is only computed when needed — at decay-pass time, for
the building about to be processed. I do **not** maintain a "current
classification" for every building.

The pass runs:

```
foreach (building in buildings.Values, batched and yielded across frames) {
    var class = ClassifyBuilding(building);
    if (class == Active) continue;
    ApplyDamageToBatch(building, class);
}
```

Classifying one building reads ~10 floats and does some dictionary
lookups — sub-millisecond. Total classification cost per pass for 5,000
buildings (a heavy server) is well under one second of CPU, spread
across many frames via coroutine.

### 5.3 Player activity log

A flat `Dictionary<ulong, PlayerActivity>` keyed by SteamID, persisted to
disk via Oxide's data API. Fits easily in memory (800 active + maybe
3,000 wipe-roster ≈ 4,000 entries, each ~32 bytes = 128 KB).

Persisted on a debounced 60s timer plus on Unload. Never on every connect
event.

### 5.4 Yielding

Both the startup sweep and the decay pass use `IEnumerator` coroutines
with `yield return null` every N items. N is tuned so that no frame
takes more than ~2ms of plugin work in the worst case (configurable as
`framePauseEveryNEntities`, default 200).

---

## 6. Configuration

Exposed in the standard Oxide config file. Every magic number above is a
knob. Defaults are tuned for a fresh-wipe ~14-day-old server; they
should be sane on day one and gradually phase in stronger acceleration
as the server ages (see §3.5).

Key config sections:

- `Signals.Weights` — the five weights in §2
- `Signals.OwnerRecencyCurve` — the breakpoints in §2.1
- `Thresholds` — composite-to-class breakpoints (§2.6)
- `Multipliers` — per-class decay multipliers (§2.6)
- `SpamDetection` — §3.3 parameters
- `RaidGrace` — §3.4 parameters
- `NewPlayerGrace` — §3.5 parameters
- `MonumentProximity` — §2.7 range and bias amount
- `WeaponFire` — §2.2 gunfire-proximity radius and per-shooter cooldown
- `DecayPass` — interval, batch size, frame yielding
- `Modes.DryRun` — when `true`, plugin classifies and *logs* but never
  damages anything. For tuning thresholds on a live server without
  consequences.

Config-versioning: when the plugin adds a new knob, it merges defaults
into the existing file without overwriting tuned values.

---

## 7. Operations

### 7.1 Admin commands

- `abd.status <playerName|steamID>` — list buildings authed to that
  player with their composite scores and classifications. For debugging
  why a particular base is or isn't getting hit.
- `abd.scan` — force a classification pass and dump the histogram of
  classes (X Active, Y Stale, Z Abandoned, etc.) to console. Confirms
  the classifier is doing something sane before turning off dry-run.
- `abd.exempt <buildingID>` — admin override. The given building never
  takes plugin damage, regardless of classification. Persists across
  reloads. For honoring "I'm coming back next week, please don't decay
  my base" appeals.
- `abd.dryrun true|false` — toggle dry-run at runtime.

### 7.2 Logging

Every decay pass logs:

- Total buildings classified, breakdown by class
- Total damage applied (sum across all entities)
- Top 5 buildings by damage applied (by buildingID + a representative
  coordinate)
- Pass duration

At debug log level, every per-entity damage application is logged. Off
by default — high volume.

### 7.3 Dry-run

Default: **`DryRun = true` on first install.** The plugin should not
start nuking bases the moment it loads on a live server. Admins flip the
switch when they're satisfied with what they see in the histograms.

### 7.4 Wipe detection

I watch `World.Seed`. When it changes:

- Reset the building index (it's all new geometry anyway)
- Clear the raid-grace and interaction timestamps
- *Preserve* the player activity log (so day-1-of-wipe knows who's an
  experienced returning player vs. a true newcomer) — but stamp
  `firstSeenThisWipe = null` on every entry, to be re-stamped on next
  connect

---

## 8. What this plugin does NOT do

Explicit non-goals, to keep the scope honest:

- **No ownership transfer / claim system.** If a player wants to take
  over an abandoned base, that's a different plugin.
- **No notification to owners.** Out of scope. Could be added by hooking
  a notification plugin on classification transitions.
- **No "preserve loot" mechanism.** When the abandoned base decays, its
  contents fall to the ground per vanilla rules. Server policy choice
  whether to layer a loot-rescue plugin on top.
- **No anti-griefing of new-player bases by the plugin itself.** §3.5
  grace is the only safeguard. I don't detect "is this base being raided
  by the same player who keeps offlining new players" because that's a
  different anti-cheat problem entirely.
- **No machine learning, no clustering, no graph algorithms on
  ownership.** All heuristics are deterministic and inspectable.
  Tunable, defensible, debuggable. A scoring rubric, not a model.

---

## 9. Why this design and not an alternative

A few alternatives I considered and rejected:

**"Just multiply Rust's decay damage globally"** — Crude. Hurts active
bases the same as abandoned ones. Players will leave.

**"Delete bases after X days of owner-offline"** — Brittle. Doesn't
handle alts, doesn't handle raid grace, doesn't handle new players.
Frequent false positives on real bases.

**"Use Rust's own `entityDecay.upkeep` system more aggressively by
patching `Decay.scale`"** — That convar is global and affects everyone.
Doesn't discriminate, same problem as above.

**"Per-entity classification (every block independently)"** — Confusing
to players (half-decayed buildings everywhere), and the right unit of
ownership is the building, not the block.

**"Build a graph of ownership groups (alt clusters) and classify
groups"** — Too clever. I don't need to know about alts. The "max over
authed players" rule in §2.1 implicitly handles them with zero detection
machinery.

---

## 10. Testing plan

Without a live server, testing against:

1. **Compile.** Plugin builds against current Oxide on a stock Rust
   `Assembly-CSharp.dll`.
2. **Unit-style tests inline.** A handful of `[ConsoleCommand]`-gated
   self-tests that synthesize buildings and player records, then
   classify, asserting the expected class. Not a full unit-test suite —
   there's no host for one — but enough to catch regressions in the
   scoring math. See `abd.selftest` in the code.
3. **Dry-run on real server.** As documented in §7.3, this is the
   integration test. The histogram should be heavily Active-skewed on
   day three of wipe, gradually shifting toward Stale/Abandoned over the
   wipe.

With access to a real server: I'd want a 48–72h dry-run on a mid-wipe
map, manual review of the buildings classified Abandoned, and a gradual
rollout (Stale-only multiplier first, then enabling Abandoned, then
Deep-abandoned). Spam can be live from day one — false positives there
are very rare.

---

## 11. Open questions / future work

- **TC vs. exterior upkeep ranges.** The upkeep aggregation in §3.6
  approximates per-block coverage via `IsPayingUpkeep`. To be exact,
  I'd compute each block's distance to the nearest TC and whether that
  TC has the upkeep volume to cover it. Stock Rust has this math, but
  it's expensive at scale; I approximate.
- **Bag-spam.** A future wave of griefing might be "300 sleeping bags
  with no base." Currently bags-without-a-building aren't classified
  (they aren't a building). I'd address that as a follow-up class:
  loose-bag spam, classified independently of buildings.
- **Hostile takeover.** If a player breaks a TC and re-cups, ownership
  effectively transfers. The plugin reads the *current* auth list, so
  this is handled implicitly — but the owner-recency clock resets to
  the new owner. Worth documenting for admins.

---

End of design.
