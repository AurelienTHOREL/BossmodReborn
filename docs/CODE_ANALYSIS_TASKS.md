# Code Analysis Task Board

Generated 2026-07-05 from a five-lens audit (dead code, duplication, complexity, performance, util/API) of `BossMod/` (excl. `FFXIVClientStructs/`). ~495k LOC total; ~297k in `Modules/`, ~85k core.

## Rules for agents working this board

1. **Claim before working**: put your agent name in the `Owner` column of a task and mark it `[WIP]`. One task (or one task cluster) per agent. Work in your own git worktree, never the main checkout.
2. **Verify with `dotnet build`** (SDK 10.0.301, arm64 — installed 2026-07-05, repo builds clean). Every task must end with a clean build and zero new warnings, plus `rg` reference checks for deletions.
3. **Deletion protocol**: before deleting any symbol, re-verify zero references with `rg -w '<SymbolName>' --type cs` across the whole repo (including `BossMod/Modules/`). Reflection-reachable code (ConfigNode subclasses, `[ConfigDisplay]`, module registration) is NOT dead even with zero textual call sites.
4. **Behavior preservation**: refactors must be byte-for-byte behavior-identical unless the task says otherwise. When in doubt, smaller diff wins.
5. **Tasks marked ⚠️ AUTHOR-GATE touch in-flight feature work (Coordination/Assignments, branch `feat/coordination-planner-b`) — do not start without explicit maintainer approval.**
6. `WorldStateGameSync.cs` has uncommitted local modifications — coordinate before touching (T20, T05).

## Anti-findings — do NOT "fix" these

Verified as intended patterns; touching them is scope creep:

- The ~2,956 one-liner `sealed class X(...) : Components.SimpleAOEs(...)` module subclasses — intended per-encounter AID bindings, not duplication.
- The 111 per-encounter `ArenaChanges` classes — bodies genuinely diverge on map-effect constants.
- The five parallel shape systems (`WPos.InX`, `Intersect`, `ShapeDistance`, `AOEShapeX`, `CurveApprox`) — containment vs pathfinding-distance-field vs rendering serve different callers.
- `ThetaStar.cs` / large data-table files (`TrapData.cs`, `LoadedFloors.cs`, `ServerIPC.cs`, Clipper2/Earcut vendored code) — leave structure alone.
- Encounter files like `Replication1/2.cs`, DMU `Phase1–4.cs` — large but correctly composed of many small component classes.
- `Utils.MinBy/MaxBy`, `RefSort`, `BitMask`/`BitMatrix`, `ActionManagerEx` one-line unsafe forwarders — deliberate.
- Autorotation job modules — long but flat; no cross-job duplication found at class level.

---

## P0 — Bug fix

### T01 — `AOEShapeCapsule` distance field drops `DirectionOffset` `[x]` Owner: claude (done 2026-07-05)
**Files**: `BossMod/BossModule/AOEShapes.cs:221-222` · **Effort**: S · **Risk**: none (latent bug)
`Check`/`Draw`/`Outline` (lines 216–220) use `rotation + DirectionOffset`; `Distance`/`InvertedDistance` pass bare `rotation`. Every other AOEShape threads the offset. Currently latent — all 3 in-tree usages pass default offset — but silently diverges (drawn AOE ≠ pathfinding field) the day a module passes a real offset.
**Fix**: add `+ DirectionOffset` to both lines, matching the pattern in `AOEShapeCone` etc.
**Accept**: both methods use the offset; `rg 'new AOEShapeCapsule'` call sites unchanged.

---

## P1 — Performance (hot per-frame paths)

### T02 — `AIHints.PriorityTargets`/`ForbiddenTargets`: kill alloc-per-access `[x]` Owner: claude (done 2026-07-05)
**Files**: `BossMod/BossModule/AIHints.cs:365-426` + ~27 call sites in `BossMod/Autorotation/` · **Effort**: M · **Risk**: Med (API change across many rotation modules)
Both getters `new List<Enemy>()` on **every access**; `NumPriorityTargetsInAOE` calls the getter in its loop condition → one list allocation per iteration. Highest-value perf fix in the audit.
**Fix**: the getters return contiguous prefix/suffix slices of the already-sorted `PotentialTargets` — expose as `ReadOnlySpan<Enemy>` via `CollectionsMarshal.AsSpan(PotentialTargets)[..k]` (same pattern as `SimpleAOEs.ActiveCasters`). Update all call sites (spans don't support LINQ — rewrite those loops; see also T04).
**Accept**: zero `new List` in these getters; all `rg -n 'PriorityTargets|ForbiddenTargets' BossMod/Autorotation BossMod/BossModule BossMod/AI` call sites compile-compatible with span semantics (no LINQ over the span, no storage of the span in fields).

### T03 — `Voidzone` component family: cache AOE lists `[x]` Owner: claude (done 2026-07-05)
**Files**: `BossMod/Components/Voidzone.cs:15-23` (base `ActiveAOEs` allocates per call, ~2×/frame), `:233,245` (`PersistentInvertibleVoidzone.AddAIHints` allocates a `List<ShapeDistance>` + `[.. shapes]` array copy per frame) · **Effort**: S · **Risk**: Low
The delayed/cast-target variants (`VoidzoneAtCastTarget:73,79`) already cache a reusable `_aoes` list and `Clear()` it — the base class and inverted variant were missed. Voidzones are among the most-used components.
**Fix**: apply the identical cached-field pattern to base `Voidzone` and `PersistentInvertibleVoidzone`.
**Accept**: no per-call `new List`/`[..]` copies in these paths; behavior identical (same AOE set order).

### T04 — xan/akechi autorotation: remove lazy-LINQ traps `[x]` Owner: claude (done 2026-07-05)
**Files**: `BossMod/Autorotation/Standard/xan/AI/AIBase.cs:15-22` (lazy `IEnumerable` props `EnemiesAutoingMe`/`Raidwides`/`Tankbusters` re-enumerate the whole chain per `.Any()`), `RotationModuleManager.cs:199,205-216` (`Aggregate` closure + lazy `Where` per frame), `AkechiTools.cs:288-290`, `Basexan.cs:250`, `Tank.cs:205`, `AkechiGNB.cs:270` (`PriorityTargets.Where().OrderBy().FirstOrDefault()`, full `World.Actors` scans per frame) · **Effort**: M · **Risk**: Low-Med
**Fix**: materialize once per frame or convert to plain loops; coordinate with T02 (span conversion forces these rewrites anyway — ideally same agent or sequenced after T02).
**Accept**: no LINQ chains re-evaluated per frame in listed sites.

### T05 — `WorldStateGameSync.UpdateClient`: stackalloc the diff buffers `[x]` Owner: claude (done 2026-07-05)
**Files**: `BossMod/Framework/WorldStateGameSync.cs:979` (`new ClientState.Hate[32]` per frame), `:963` (`new uint[6]` per frame) · **Effort**: S · **Risk**: Low — ⚠️ file has uncommitted local changes; rebase on those
Always-on per-frame path (runs regardless of active module).
**Fix**: `stackalloc` for the compare (both are structs/uints); heap-allocate only inside the "changed" branch.
**Accept**: no per-frame array allocation when values unchanged.

### T06 — Minor per-frame allocations `[x]` Owner: claude (done 2026-07-05)
**Files**: `BossMod/Components/ChasingAOEs.cs:53` (`new AOEInstance[count]` per frame → reusable buffer), `BossMod/BossModule/AIHintsBuilder.cs:205` (`new ArenaBoundsRect` per frame in obstacle-map branch → cache until inputs change), `BossMod/Modules/Shadowbringers/Trial/T04Ex4Sisters/P1MistralSong.cs:38,71-72` (only egregious per-frame LINQ found in all of Modules/ — `Zip().Select()` + `.Any()` per frame → plain loops) · **Effort**: S each · **Risk**: Low
**Accept**: listed allocations removed; behavior identical.

---

## P1 — Dead code removal (high-confidence, ~350 LOC, NOT author-gated)

### T07 — Dead ShapeDistance knockback classes `[ ]` Owner: —
**Files**: `BossMod/Util/ShapeDistance/KnockbackInCircle.cs:204` (`SDKnockbackInCircleAwayFromOriginMulti3`, 35 LOC), `:240` (`...Multi2`, 29 LOC), `KnockbackInAABBRect.cs:109` (`SDKnockbackInAABBRectFixedDirectionPlusAOECircle`, 23 LOC — note: the plural `...PlusAOECircles` IS live) · **Effort**: S · **Risk**: none — corroborated by two independent sweeps
**Accept**: `rg -w` shows zero refs before delete; classes removed.

### T08 — Dead core-framework symbols (batch) `[ ]` Owner: —
**Effort**: M · **Risk**: Low — each item independently re-verified before deletion (rule 3)
- `BossMod/Components/Knockback.cs:325` `SimpleKnockbackGroups` (47 LOC)
- `BossMod/Util/UIMisc.cs:100` `IconButtonWithText` (38), `:46` `TextUnderlined` (11)
- `BossMod/Network/ClientIPC.cs` whole file — `ActionRequest`/`ActionRequestGroundTargeted` structs (36); handler only hex-dumps
- `BossMod/ActionQueue/Melee/DRG.cs:174` `EffectApplicationDelay(AID)` (30)
- `BossMod/Data/WaymarkState.cs:30` `SignExtensions` (19)
- `BossMod/AI/Broadcast.cs:43,51` `BroadcastKeypress`+`SendKeypress` cluster (13); `BossMod/AI/AIController.cs:20,21` `CameraFacing`/`CameraAltitude` (only refs are commented-out code — delete those comment blocks too)
- `BossMod/Pathfinding/Map.cs:42-45` write-only `MinX/MinY/MaxX/MaxY`; `MapVisualizer.cs:23-25` unused instance tele-flags; `NavigationDecision.cs:24` `NextWaypoint` + its dead second/nextCell plumbing in `GetFirstWaypoints`
- `BossMod/BossModule/AIHints.cs:300` `AddForbiddenDirections`; `BossModule.cs:22` `PositionMarker(s)`
- `BossMod/Autorotation/`: `RotationModule.cs:94` `DefineFloat`, `Strategy.cs:349` `GetFloat`, `:237,253` parameterless `IsDefault` pair, `PlanExecution.cs:71,77` `EstimateTimeToNextPositioning/Vulnerable`, xan `AIBase.cs:37,42,45` `AbilityTrack`/`Enabled`/`HintEnabled`, `Eureka.cs:20` `PBIgnore`, `AkechiTools.cs:152` `ComboExpiringSoon(float)`
- `BossMod/ActionQueue/ActionDefinition.cs:120,121,464,472,556,560` unused `Action*` siblings of live `Spell*` variants
- `BossMod/Util/`: `SortHelpers.cs:13` `SortAOEsByActorIDDescending`+`ReverseComparer` (10), `Event.cs` `HaveSubscribers` ×4, `UIWindow.cs:75` `OpenAndBringToFront`, `New.cs:11-24` unused arities (keep `<A1>`/`<A1,A2>`), `Math.cs` whole file (inline `IsPrime`/`IsDivisible` into `CE32RiseOfTheRobots.cs:221`)
- `BossMod/Debug/DebugCollision.cs:1708` `TryParseHexU64`; `Timeline/Timeline.cs:96` `AddDummy`; `Multibox/TcpSyncServer.cs:32` `OnClientConnected`; `Replay/Replay.cs:66,67,72` `TargetableAt`/`AllyAt`/`WasAlly`
- ~15 verified 1-LOC singletons (see audit notes; delete opportunistically in same pass)
**Accept**: each deletion preceded by a fresh `rg -w` zero-ref check; one commit per bullet group.

### T09 — ⚠️ AUTHOR-GATE: Assignments/Coordination scaffolding (~300 LOC) `[ ]` Owner: —
**Files**: `BossMod/Assignments/FFLogs/` (3 files, 170 LOC incl. `IEncounterStrategyMapper` — 0 implementations), `Examples/FixedRoleSpotsResolver.cs` (54), `AssignmentValidator.cs` (41), `AssignmentManager.cs:52` `TryLoadFile`, `StrategyPresetDatabase.cs:43` `Save`/`Sanitize`, `Coordination/CoordinationValue.cs:60` `FacingDeg` · **Effort**: S · **Risk**: process, not technical
Textually dead, but this is the **in-flight `feat/coordination-planner-b` feature area** — likely WIP scaffolding for planned persistence/import/authoring UI, not abandonware. **Ask the maintainer per item: "building soon, or delete?"** Do not delete without answer.

---

## P2 — Duplication consolidation (~3,500 LOC across Modules)

### T10 — `Voidzone` OID-filter constructor overload `[ ]` Owner: —
**Files**: `BossMod/Components/Voidzone.cs` + 93 module files (99 hand-rolled `GetVoidzones` methods; 82 collapse to 3 near-identical shapes, ~1,350 LOC) · **Effort**: M (mechanical) · **Risk**: Low — bodies byte-identical modulo OID
**Fix**: add `Voidzone(module, radius, uint oid, ...)` overload that internally filters `module.Enemies(oid)` on `EventState != 7`; migrate the 82 identical sites; leave the ~17 structural variants (extra position/state filters) hand-written. Representative sites: `D091RoseGarden.cs:206`, `Ex6Byakko/AratamaPuddle.cs:19`, `P12S1Athena/Palladion.cs`. **Sequence after T03** (same file).
**Accept**: overload added; migrated sites produce identical actor sets; variant sites untouched.

### T11 — Shared treasure-hunt bonus-mob file per expansion `[ ]` Owner: —
**Files**: 53 files across `Modules/{Dawntrail(18),Shadowbringers(14),Endwalker(12),Stormblood(9)}/TreasureHunt/` each redefining the identical Mandragora AID enum + `MandragoraAOEs`/`Spin`/`Scoop`/`RottenSpores` block (~900 LOC) · **Effort**: M · **Risk**: Med — verify AID numeric equality per expansion before merging (confirmed for Dawntrail: 32301–32305)
**Fix**: one `<Expansion>TreasureHuntCommon.cs` per expansion; modules reference the shared classes. Examples: `CenoteJaJaGural/Room1.cs:53,71`, `VaultOneiron/VaultBat.cs:33,50`, `TheDungeonsOfLyheGhiah/Goliath.cs:72`.
**Accept**: per-expansion AID values verified identical (`rg` the enum values) before consolidating that expansion; one expansion per commit.

### T12 — Cross-floor mechanic copy-paste long tail `[ ]` Owner: —
**Files**: 90 ID-normalized duplicate clusters (26 at ≥3 copies), ~1,900 LOC net of T10 — e.g. `Fireball` (5×), `LockOn`/`ShockwaveStomp`/`Apitoxin`/`Tomewind`/`Boltloop` (3× each), `A23HeavyArtilleryUnit/Energy.cs` (3× ~64 LOC), `AltarMandragora.cs` (4×), MaskedCarnivale `SparksteelVoidzone`/`ColdStare` (3×) · **Effort**: L (opportunistic, cluster-by-cluster) · **Risk**: Med — some "identical" copies differ by a radius or an extra filter; diff each cluster before merging
**Fix**: per cluster, promote to a parameterized `Components/` class or a shared per-dungeon file. Not one big refactor — pick off clusters ≥3× first. One cluster per commit.

---

## P2 — Structural refactors

### T13 — Split `WorldStateGameSync.UpdateClient` + `UpdateActor` `[ ]` Owner: —
**Files**: `BossMod/Framework/WorldStateGameSync.cs:835-1052` (`UpdateClient`, ~217 lines), `:357-555` (`UpdateActor`, ~198 lines) · **Effort**: M · **Risk**: Med (per-frame, unsafe pointers) — ⚠️ uncommitted local changes in this file; also sequence with T05 (same method)
**Fix**: extract per-subsystem private helpers mirroring the existing `UpdateParty*` split (`SyncActorPosition/Casting/Statuses/Targeting`; cooldowns/gauge/duty-actions/bozja/blue-mage for client). Pure mechanical extraction, no logic changes.
**Accept**: helpers are verbatim code moves; diff reviewable as pure extraction.

### T14 — Break up `Plugin.cs` command dispatch `[ ]` Owner: —
**Files**: `BossMod/Framework/Plugin.cs` (1,248 LOC; `OnCommand` :229, `ParseAutorotationCommands` :555, `HandleMultiboxCommand` :630) · **Effort**: L · **Risk**: Med (central entry point)
**Fix**: extract a `PluginCommands` class with a verb dispatch table replacing nested string switches; collapse repeated `case "ON"/"OFF"` into a `ParseToggle(string) -> bool?` helper; keep lifecycle in `Plugin`.
**Accept**: all existing command strings behave identically (enumerate them from the switch before refactoring and re-verify each).

### T15 — Collapse redundant `SDInverted*` implementations (~200 LOC) `[ ]` Owner: —
**Files**: `BossMod/Util/ShapeDistance/GenericShapes.cs` — full collapse (Distance verified exact negation of base, `RowIntersectsShape => true`): `SDInvertedCone:520`, `SDInvertedDonutSector:857`, `SDInvertedTri:1040`, `SDInvertedCapsule:1507`; partial (delegate Distance/Contains, keep custom row cull): `SDInvertedCircle:101`, `SDInvertedDonut:236`, `SDInvertedRect:1271`, `SDInvertedCross:1704`. Template: `SDInvertedArcCapsule:2353` (already a thin wrapper) · **Effort**: M · **Risk**: Low for full-collapse four; Med for partials (pathfinding perf — the row cull matters, keep it)
**Accept**: numeric equivalence spot-checked (sample points per shape: inside/outside/boundary); row-cull behavior preserved on partials.

### T16 — Extract `TowerAssignmentSolver` from M12S `[ ]` Owner: —
**Files**: `BossMod/Modules/Dawntrail/Savage/M12SP2Lindwurm/IdyllicDreamTowers.cs:172` (`IdyllicDreamElementalMeteor`, ~770 lines; `AssignPlatformTowersFlexible` ~158 lines, `AssignTowers` ~109) · **Effort**: M · **Risk**: Med, offset by testability win
**Fix**: extract a standalone pure solver (positions/roles in → assignments out); component calls it. The only refactor in the audit that also buys unit-testability.

---

## P3 — Lower priority / maintainer's-call

### T17 — Trim dead vendored Clipper2 surface (~1,263 LOC) `[ ]` Owner: —
`ThirdParty/Clipper2/Clipper.RectClip.cs` (1,165 LOC, 0 callers) + `Clipper.Minkowski.cs` (98, 0 callers). Counter-argument: verbatim vendored files ease re-vendoring. Maintainer decides. Also note `Clipper2Lib` leaks past the `PolygonClipper` wrapper in `Debug/DebugCollision.cs` and `Replay/Analysis/ArenaBounds.cs`.

### T18 — API consistency batch `[ ]` Owner: —
`WPos.InCapsule(origin,dir,radius,length)` (`WPosDir.cs:199`) vs `SDCapsule(origin,dir,length,radius)` — reversed last two params, genuinely dangerous; unify (pick SDCapsule order, it has more sites). Perp half-extent named `HalfWidth`/`Radius`/`TubeRadius` across SD shapes. `New.cs:16-19` `Construct` vs `Constructor` naming split. Direction-arg position inconsistent across SD ctors. Effort M, mechanical; high review-noise — batch separately from behavior changes.

### T19 — Empty `MNKConfig` node `[ ]` Owner: —
`ActionTweaks/ClassActions/MNKConfig.cs` — reflection-instantiated but empty, never `Get<>`'d. Check config-serialization implications (stale saved sections) before removing.

### T20 — `NavigationDecision.RasterizeForbiddenZones` nesting `[ ]` Owner: —
`Pathfinding/NavigationDecision.cs:174` (~226-line method, deepest nesting in codebase). **Only with replay-based validation** — highest regression risk in the audit. Extract pixel inner-loop given precomputed `zonesFixed/gFixed`. Defer unless touching pathfinding anyway.

---

## Suggested working order

1. **T01** (bug, 1 line) → 2. **T07+T08** (pure deletions, frees noise) → 3. **T03 then T10** (same file, perf then dedup) → 4. **T02+T04 together** (span conversion + call-site rewrites) → 5. **T05** (after local WorldStateGameSync changes land) → 6. **T11**, **T15**, **T06** in parallel (independent) → 7. **T13, T14, T16** structural → 8. **T12** long tail opportunistically → 9. P3 items on maintainer's call. **T09 blocked on maintainer answers.**
