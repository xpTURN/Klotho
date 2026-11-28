using xpTURN.Klotho.Core;
using xpTURN.Klotho.Logging;

using xpTURN.Klotho.Deterministic.Math;
using xpTURN.Klotho.Deterministic.Navigation;
using xpTURN.Klotho.Deterministic.Physics;
using xpTURN.Klotho.Deterministic.Random;
using xpTURN.Klotho.ECS;
using xpTURN.Klotho.ECS.FSM;

namespace Brawler
{
    public class BotFSMSystem : ISystem, IInitSystem, INavAgentSnapshotProvider, INavFingerprintSource, IGameFingerprintSource
    {
        readonly FPNavAgentSystem _navSystem;

        FPNavMeshQuery            _query;
        PlatformerCommandSystem   _commandSystem;
        IPhysicsRayCaster         _rayCaster;

        BotBehaviorAsset          _behavior;
        BotDifficultyAsset[]      _diffAssets;  // index = (int)BotDifficulty (0~2)
        SkillConfigAsset[][]      _skills;      // [classIdx][slot]

        EntityRef[]  _navEntities    = new EntityRef[16];
        int          _navEntityCount;

        Frame        _lastFrame;

        HFSMRoot     _root;

        /// <summary>The bot HFSM root this simulation's bots run on — built in <see cref="OnInit"/> from this
        /// simulation's data assets. Spawning and resetting a bot initializes it with this root.</summary>
        public HFSMRoot Root => _root;

        // Single reused unified input command (bot bypasses the buffer/network — direct OnCommand).
        readonly PlayerInputCommand _inputCmd = new PlayerInputCommand();

        // Same pattern, same reason: RunBuildingDemo also calls OnCommand directly, which
        // dispatches synchronously and keeps no reference, so one instance can serve every beat.
        // Every field the command DECLARES is assigned at each use — a reused instance still
        // holds the last one's values, which is the trap the CommandPool.Get docs call out.
        //
        // All three, not just the removal. The two place branches used to `new` a command per
        // beat while this comment claimed otherwise two hundred lines above them, which left a
        // reader to pick which one to believe. The reasoning was always the same for all three.
        //
        // CommandBase.Tick is the one exception, and deliberately: nothing on this path sets or
        // reads it, because a directly dispatched command never passes through the input buffer
        // that would. _inputCmd above leaves it alone for the same reason. If a handler ever
        // starts reading it, all three of these sites become wrong at once.
        readonly RemoveBuildingCommand _removeCmd = new RemoveBuildingCommand();
        readonly PlaceBuildingCommand _placeCmd = new PlaceBuildingCommand();
        readonly PlaceHexBuildingCommand _placeHexCmd = new PlaceHexBuildingCommand();

        public BotFSMSystem(FPNavAgentSystem navSystem)
        {
            _navSystem = navSystem;
        }

        public void SetCommandSystem(PlatformerCommandSystem commandSystem)
        {
            _commandSystem = commandSystem;
        }

        public void SetRayCaster(IPhysicsRayCaster rayCaster)
        {
            _rayCaster = rayCaster;
        }

        public void SetQuery(FPNavMeshQuery query)
        {
            _query = query;
        }

        // ── IInitSystem ───────────────────────────────────────────────────────

        public void OnInit(ref Frame frame)
        {
            _behavior = frame.AssetRegistry.Get<BotBehaviorAsset>();

            _diffAssets = new BotDifficultyAsset[3];
            for (int i = 0; i < 3; i++)
                _diffAssets[i] = frame.AssetRegistry.Get<BotDifficultyAsset>(1700 + i);

            _skills = new SkillConfigAsset[4][];
            for (int c = 0; c < 4; c++)
            {
                var stats = frame.AssetRegistry.Get<CharacterStatsAsset>(1100 + c);
                _skills[c] = new SkillConfigAsset[2];
                _skills[c][0] = frame.AssetRegistry.Get<SkillConfigAsset>(stats.Skill0Id);
                _skills[c][1] = frame.AssetRegistry.Get<SkillConfigAsset>(stats.Skill1Id);
            }

            var attack = frame.AssetRegistry.Get<BasicAttackConfigAsset>();
            _root = BotHFSMRoot.Create(_behavior, _diffAssets, attack, _skills);

            // The editor's HFSM window finds a root by RootId in the registry. Every simulation builds the
            // same graph, so one registered root shows any bot's states; the bots themselves run on _root.
            if (!HFSMRoot.Has(BotHFSMRoot.Id))
                HFSMRoot.Register(_root);

            var filter = frame.Filter<BotComponent>();
            while (filter.Next(out var entity))
                HFSMManager.Init(ref frame, entity, _root);
        }

        // Headless demo: bots inject building commands
        // through the same OnCommand entry as networked ones. Injection is part of tick
        // execution, so the flag MUST be identical on every peer — enable only on headless
        // server runs (no clients) or via a shared match config. 0 = off.
        int _buildingDemoInterval;

        public void SetBuildingDemo(int intervalTicks) => _buildingDemoInterval = intervalTicks;

        /// <summary>The stage's expanded shape table, needed to snap a hexagon onto its own tiling
        /// lattice. Null leaves the demo placing at the plain quantised position.</summary>
        public void SetShapeExpansion(FPBuildingShapeExpansion expansion) => _rebakeExpansion = expansion;

        FPBuildingShapeExpansion _rebakeExpansion;

        void RunBuildingDemo(ref Frame frame)
        {
            if (_buildingDemoInterval <= 0 || _commandSystem == null)
                return;
            if (frame.Tick <= 0 || frame.Tick % _buildingDemoInterval != 0)
                return;

            // Which beat this is, DERIVED FROM THE FRAME rather than counted in a field. The gate
            // above means frame.Tick is a multiple of the interval, so this is 1, 2, 3, … on
            // successive beats — the same sequence the old `_buildingDemoCounter++` produced on a
            // forward run, and unlike it, the same value when a tick is re-executed.
            //
            // A plain field is not frame state and so is not rolled back: the same tick coming
            // round again would read a different beat number and issue a DIFFERENT command from an
            // identical input stream, and a replay starting the field at 0 would reproduce neither.
            // The orientation RNG below is already drawn from RandomSeedComponent + frame.Tick for
            // exactly this reason — the branch selector was the one place that was not.
            //
            // Today the demo only runs on the dedicated server (BrawlerServerCallbacks, env-gated),
            // which never rolls back, so nothing was actually diverging. That is a property of
            // where it is wired, not of this code; this is the tool used to demonstrate
            // determinism, so it should not depend on that.
            int beat = frame.Tick / _buildingDemoInterval;
            if ((beat % 3) == 0)
            {
                // Every 3rd beat: remove the oldest building (exercises Remove + stale-id safety).
                var bFilter = frame.Filter<BuildingComponent>();
                if (bFilter.Next(out var oldest))
                {
                    _removeCmd.TargetEntityId = oldest.ToId();
                    _removeCmd.SequenceNumber = 0;   // reused instance — assign, do not inherit
                    _removeCmd.PlayerId = 0;
                    _commandSystem.OnCommand(ref frame, _removeCmd);
                }
                return;
            }

            // Place a building two cells ahead of the first bot; with no bot in the match
            // (headless lifecycle suites), fall back to a fixed 8-spot cycle around the origin —
            // the cycle wrap makes later beats overlap earlier buildings, exercising the reject
            // path without any participant. Spacing is 4 rather than 2 because the box footprint
            // is 2x1 and expands to 3x2, so at 2 the cycle would reject every beat.
            FP64 wx, wz, y = FP64.Zero;
            var filter = frame.Filter<TransformComponent, BotComponent>();
            if (filter.Next(out var entity))
            {
                ref readonly var tr = ref frame.GetReadOnly<TransformComponent>(entity);
                wx = tr.Position.x + FP64.FromInt(2);
                wz = tr.Position.z;
                y = tr.Position.y;
            }
            else
            {
                int k = beat % 8;
                wx = FP64.FromInt((k % 4) * 4 - 8);
                wz = FP64.FromInt((k / 4) * 4 - 4);
            }
            // Alternate the two place commands so the headless demo exercises BOTH — it is the only
            // automated run of this path, and a demo that only ever sent boxes would leave the
            // hexagon command untried until someone pressed a button.
            //
            // Random orientation, drawn from the match seed keyed by tick: this runs INSIDE the
            // simulation, so it is re-executed on rollback and every peer must draw the same value.
            // UnityEngine.Random or System.Random here would be a desync.
            ref readonly var seedComp = ref frame.GetReadOnlySingleton<RandomSeedComponent>();
            var rng = DeterministicRandom.FromSeed(
                seedComp.Seed, BrawlerBuildingShapes.OrientationFeatureKey, (ulong)frame.Tick);
            // Same key as the UI sender's, different index — the streams stay apart because the
            // indices do, which only holds while both sides read the key from one declaration.

            // Quantised to the 1/1024 placement grid, never rounded to whole units — and the
            // hexagon additionally snapped to its own tiling lattice, so the headless demo
            // exercises flush packing and not just "two buildings near each other". Both are
            // integer arithmetic, so this stays identical on every peer and across rollback.
            // Reused instances — so every DECLARED field is assigned, not just the interesting
            // ones. An object initializer on a fresh command could lean on the zeroes; these have
            // last beat's values in them, and SequenceNumber is the one that would carry over
            // unnoticed.
            CommandBase place;
            if ((beat % 3) == 1)
            {
                _placeCmd.ShapeId = BrawlerBuildingShapes.BoxShape;
                _placeCmd.Orientation = rng.NextInt(0, BrawlerBuildingShapes.Directions);
                // Snapped to the box's tiling lattice like the hexagon branch below, so the demo
                // packs flush instead of leaving a few millimetres of walkable ground between
                // footprints. Integer arithmetic, so it stays identical on every peer.
                BrawlerBuildingShapes.SnapPlacement(
                    _rebakeExpansion, BrawlerBuildingShapes.BoxShape, _placeCmd.Orientation,
                    wx, wz, out FP64 bx, out FP64 bz);
                _placeCmd.Centre = new FPVector3(bx, y, bz);
                // Every other box RETAINS its footprint instead of carving it, so the headless demo
                // exercises both modes. A function of the beat — frame-derived, like everything
                // else here — and assigned on every beat, because the reused instance would
                // otherwise carry the previous box's mode.
                _placeCmd.Retain = ((beat / 3) & 1) == 1;
                _placeCmd.SequenceNumber = 0;
                place = _placeCmd;
            }
            else
            {
                BrawlerBuildingShapes.SnapPlacement(
                    _rebakeExpansion, BrawlerBuildingShapes.HexShape, 0,
                    wx, wz, out FP64 hx, out FP64 hz);
                _placeHexCmd.Centre = new FPVector3(hx, y, hz);
                // Alternates like the box above, for the same two reasons (frame-derived, reused
                // instance) — so the demo builds retained hexagons too.
                _placeHexCmd.Retain = ((beat / 3) & 1) == 1;
                _placeHexCmd.SequenceNumber = 0;
                place = _placeHexCmd;
            }
            place.PlayerId = 0;
            _commandSystem.OnCommand(ref frame, place);
        }

        /// <summary>
        /// How many times agents have been reseeded. Peer-local and outside frame state.
        ///
        /// <para>Counted HERE rather than at the caller, and that placement is the whole point: the
        /// failure it exists for is reseeding twice for one swap, and a counter at the
        /// caller increments once either way. It is also the failure no hash can see — every peer
        /// doing it twice agrees perfectly, and is equally wrong.</para>
        /// </summary>
        public int ReseedCount { get; private set; }

        /// <summary>
        /// Reseeds the agents against the mesh ALREADY installed, without swapping.
        ///
        /// <para>Separate from the swap because the two halves answer to different masters.
        /// Installing a mesh is derived state — skippable when the right one is already in place.
        /// Reseeding WRITES HASHED FRAME STATE, so it has to run every time the tick that owns it
        /// executes, including every re-execution after a rollback.</para>
        ///
        /// <para>Fusing them made the write conditional on a peer-local comparison that does not
        /// roll back, and a boundary tick re-executed after its mesh was already installed skipped
        /// the reseed entirely. That is the divergence three live matches produced:
        /// the server reseeded once and kept the result, the client re-executed the boundary and
        /// the last pass left the agent with the triangle index it had before the swap. The core
        /// helper now carries that split as two names, so it cannot be fused by accident.</para>
        /// </summary>
        public void ReseedOnly(ref Frame frame)
        {
            ReseedCount++;
            _navEntityCount = FPNavAgentInstaller.Reseed(ref frame, _navSystem, ref _navEntities);
            frame.Logger?.KInformation(
                $"[BotFSMSystem] boundary reseed: {_navEntityCount} agent(s) (tick={frame.Tick})");
        }

        /// <summary>
        /// Swaps the rebaked mesh in after a FullState apply — WITHOUT reseeding.
        ///
        /// <para>The reseed is not just unnecessary here, it manufactures a divergence. Only the
        /// applying peer runs this hook, so whatever it writes to hashed NavAgent state is written
        /// on that peer alone — right after its state hash was verified against the authority's.
        /// And <c>ReseedAgents</c> does write: it clears the corridor and path flags for EVERY
        /// agent (idle ones included) and RE-QUERIES CurrentTriangleIndex through
        /// <c>FPNavMeshQuery.FindTriangle</c>, a spatial-grid scan. The value it overwrites came
        /// from <c>MoveAlongSurface</c>, a topological walk. Those two agree on a point strictly
        /// inside a triangle and may disagree on a shared edge — both answers valid, not the same
        /// answer. So the reseed can move this peer off the authority's value even on a
        /// byte-identical mesh.</para>
        ///
        /// <para>Skipping it is sound because the restored state already matches the mesh being
        /// installed: the joiner's from-scratch rebake reproduces the incumbents' patched mesh
        /// byte for byte (pinned by FPNavMeshIncrementalPatchTests), so the restored triangle
        /// index and corridor are valid on it. If the rebake did NOT reproduce it — a build or
        /// asset mismatch — reseeding would not repair anything either; it would just pick a
        /// different wrong answer, and the engine's nav fingerprint is what surfaces that.</para>
        ///
        /// <para>The re-collection inside the helper is load-bearing: Pass 3 and Pass 4 of
        /// <see cref="Update"/> run on the post-swap set, and both paths have to agree on the
        /// COUNT — a peer reseeding fewer agents than another is a desync, not a glitch.</para>
        /// </summary>
        public void SwapForRestoredState(ref Frame frame, FPNavMesh newMesh)
        {
            _navEntityCount = FPNavAgentInstaller.Swap(
                ref frame, _navSystem, newMesh, ref _navEntities);
            frame.Logger?.KInformation(
                $"[BotFSMSystem] navmesh installed, {_navEntityCount} agent(s) left as restored — no reseed here (tick={frame.Tick})");
        }

        // Brawler registers the agent system only through this wrapper, so the
        // engine's FullState fingerprint fold (KlothoEngine.FullStateResync) discovers the
        // nav fingerprint here (GetSystem<INavFingerprintSource> scans AddSystem entries).
        long INavFingerprintSource.GetNavFingerprint()
        {
            return ((INavFingerprintSource)_navSystem).GetNavFingerprint();
        }

        // The SHAPE CATALOG, in the game's own slot of the same fold. This is the one determinism
        // hazard the rebake design cannot detect by itself: a placement is a reference INTO the
        // catalog, so two builds that disagree about the table carve different navmeshes from
        // identical commands — and until a building is actually placed the meshes are identical
        // and nothing is wrong yet. Folding the table's hash makes the disagreement itself
        // comparable, before any of that. The guide asks games to carry catalog.Hash for exactly
        // this; this is where a game with no separate match-config channel can put it.
        //
        // Its OWN slot, not folded into the nav term above, so that a mismatch report names the
        // right thing. The engine prints the fold broken down by source, and a table difference
        // showing up as "nav differs" would send the reader to look at the mesh.
        //
        // What it does and does not reach. The engine compares this only when a FullState arrives
        // (CheckStaticGeometryFingerprint has two callers, both receive handlers), so: a
        // dedicated-server client is covered at JOIN, which is as close to load time as this
        // sample gets; two P2P peers that start together and never resync are NOT — for those a
        // match-config check at load is still the right instrument.
        long IGameFingerprintSource.GetGameFingerprint()
        {
            // The shape catalog and the build delay: two inputs that decide the navmesh (what is
            // carved, and on which tick) while no state hash covers either. A build-to-build
            // mismatch in either one produces peers that agree on every component and disagree on
            // the mesh — so they are folded here, where a joiner's FullState surfaces it.
            unchecked
            {
                long h = (long)BrawlerBuildingShapes.Catalog.Hash;
                h = (h * 0x100000001B3L) ^ PlatformerCommandSystem.BuildDelayTicks;
                return h;
            }
        }

        void INavAgentSnapshotProvider.CollectSnapshots(NavAgentSnapshot[] buffer, out int count)
        {
            count = 0;
            for (int i = 0; i < _navEntityCount && i < buffer.Length; i++)
            {
                if (!_lastFrame.Has<NavAgentComponent>(_navEntities[i]))
                    continue;
                ref readonly var nav = ref _lastFrame.GetReadOnly<NavAgentComponent>(_navEntities[i]);
                buffer[count++] = new NavAgentSnapshot
                {
                    Entity               = _navEntities[i],
                    Position             = nav.Position,
                    Destination          = nav.Destination,
                    HasDestination       = nav.HasNavDestination,
                    HasPath              = nav.HasPath,
                    CurrentTriangleIndex = nav.CurrentTriangleIndex,
                };
            }
        }

        // ── ISystem ───────────────────────────────────────────────────────────

        public void Update(ref Frame frame)
        {
            if (_commandSystem == null) return;

            _navEntityCount = 0;
            FP64 dt = FP64.FromInt(frame.DeltaTimeMs) / FP64.FromInt(1000);

            // ── Pass 1: FSM decision ─────────────────────────────────────────
            var filter = frame.Filter<TransformComponent, CharacterComponent, BotComponent,
                                       PhysicsBodyComponent, HFSMComponent>();
            while (filter.Next(out var entity))
            {
                ref readonly var character = ref frame.GetReadOnly<CharacterComponent>(entity);
                ref var          bot       = ref frame.Get<BotComponent>(entity);

                if (character.IsDead)
                {
                    ResetBotState(ref frame, entity, ref bot);
                    continue;
                }

                bot.StateTimer++;
                BotFSMHelper.ValidateTarget(ref frame, ref bot);
                if (bot.EvadeCooldown > 0) bot.EvadeCooldown--;

                if (bot.DecisionCooldown > 0)
                {
                    bot.DecisionCooldown--;
                    BotFSMHelper.UpdateDestination(ref frame, entity, ref bot, in character, _query, in _behavior, frame.Logger);
                }
                else
                {
                    var target = bot.Target;
                    if (!target.IsValid)
                    {
                        ref readonly var selfT = ref frame.GetReadOnly<TransformComponent>(entity);
                        target = BotFSMHelper.SelectTarget(ref frame, entity, in character,
                                                           selfT.Position, (BotDifficulty)bot.Difficulty,
                                                           in _behavior);
                        bot.Target = target;
                    }

                    var context = new AIContext
                    {
                        Frame         = frame,
                        Entity        = entity,
                        NavQuery      = _query,
                        CommandSystem = _commandSystem,
                        RayCaster     = _rayCaster,
                        Logger        = frame.Logger,
                    };
                    HFSMManager.Update(ref frame, entity, _root, ref context);

                    BotFSMHelper.UpdateDestination(ref frame, entity, ref bot, in character, _query, in _behavior, frame.Logger);

                    bot.DecisionCooldown = _diffAssets[bot.Difficulty].DecisionCooldown;
                }
            }

            // ── Pass 2: NavAgentComponent sync ───────────────────────────────
            filter = frame.Filter<TransformComponent, CharacterComponent, BotComponent,
                                   PhysicsBodyComponent, HFSMComponent>();
            while (filter.Next(out var entity))
            {
                ref readonly var character = ref frame.GetReadOnly<CharacterComponent>(entity);
                if (character.IsDead) continue;

                ref var bot = ref frame.Get<BotComponent>(entity);

                if (bot.HasDestination)
                {
                    if (!frame.Has<NavAgentComponent>(entity))
                    {
                        frame.Add(entity, default(NavAgentComponent));
                        ref var nav = ref frame.Get<NavAgentComponent>(entity);
                        ref readonly var transform = ref frame.GetReadOnly<TransformComponent>(entity);
                        // Ask the UNFILTERED lookup where the bot is, and only when that says
                        // nothing ask the filtered projection where it may go. Standing on a
                        // retained footprint the first question answers, so the bot is seated
                        // where it stands and the walk's escape clause carries it out — filtering
                        // both steps would project the position out while the triangle index still
                        // named the footprint, and the next move step feeds that pair to the walk.
                        FPVector2 posXZ = transform.Position.ToXZ();
                        int snapTri = _query.FindTriangle(posXZ);
                        FPVector2 snapXZ = snapTri >= 0
                            ? posXZ
                            : _query.ClosestPassablePoint(
                                posXZ, FPNavMeshAreas.DEFAULT_AGENT_MASK, out snapTri);
                        FPVector3 snapPos = snapTri >= 0
                            ? new FPVector3(snapXZ.x, transform.Position.y, snapXZ.y)
                            : transform.Position;
                        NavAgentComponent.Init(ref nav, snapPos);
                        nav.CurrentTriangleIndex = snapTri >= 0 ? snapTri : -1;
                        NavAgentComponent.SetDestination(ref nav, bot.Destination);
                    }
                    else
                    {
                        ref var nav = ref frame.Get<NavAgentComponent>(entity);

                        // Position sync — same two-question shape as the spawn snap above.
                        ref readonly var transform = ref frame.GetReadOnly<TransformComponent>(entity);
                        FPVector2 posXZ = transform.Position.ToXZ();
                        int snapTri = _query.FindTriangle(posXZ);
                        FPVector2 snapXZ = snapTri >= 0
                            ? posXZ
                            : _query.ClosestPassablePoint(
                                posXZ, FPNavMeshAreas.DEFAULT_AGENT_MASK, out snapTri);
                        nav.Position = snapTri >= 0
                            ? new FPVector3(snapXZ.x, transform.Position.y, snapXZ.y)
                            : transform.Position;

                        // Detect destination change
                        bool destChanged = bot.Destination.x != nav.Destination.x
                                        || bot.Destination.y != nav.Destination.y
                                        || bot.Destination.z != nav.Destination.z;
                        if (destChanged)
                            NavAgentComponent.SetDestination(ref nav, bot.Destination);
                    }

                    EnsureNavCapacity(_navEntityCount + 1);
                    _navEntities[_navEntityCount++] = entity;
                }
                else
                {
                    if (frame.Has<NavAgentComponent>(entity))
                    {
                        ref var nav = ref frame.Get<NavAgentComponent>(entity);
                        NavAgentComponent.Stop(ref nav);
                    }
                }
            }

            // ── Building demo (headless, env-gated) ──────────────────────────
            // Before the agents step, and OUTSIDE the agent-count guard. It used to sit after
            // _navSystem.Update inside `if (_navEntityCount > 0)`, which broke two things its own
            // comments promise:
            //   - the no-bot fallback was unreachable. NavAgentComponent is only ever added to
            //     BotComponent holders (Pass 2), so a non-zero count already means a bot exists,
            //     and the fallback's `else` branch could never be taken.
            //   - the rebake's swap landed mid-Update rather than before the agents move, which is
            //     the tick-boundary contract the swap path documents for itself.
            // The swap re-collects _navEntities, so Pass 3 and Pass 4 below run on the post-swap
            // set instead of one that indexes the mesh that was just replaced.
            RunBuildingDemo(ref frame);

            // ── Pass 3: Nav simulation ───────────────────────────────────────
            if (_navEntityCount > 0)
                _navSystem.Update(ref frame, _navEntities, _navEntityCount, frame.Tick, dt);

            // ── Pass 4: Result feedback ──────────────────────────────────────
            for (int i = 0; i < _navEntityCount; i++)
            {
                ref var nav = ref frame.Get<NavAgentComponent>(_navEntities[i]);
                if (nav.Status == (byte)FPNavAgentStatus.Arrived)
                {
                    ref var bot = ref frame.Get<BotComponent>(_navEntities[i]);
                    bot.HasDestination = false;
                }
            }

            // ── Pass 5: Command injection ────────────────────────────────────
            filter = frame.Filter<TransformComponent, CharacterComponent, BotComponent,
                                   PhysicsBodyComponent, HFSMComponent>();
            while (filter.Next(out var entity))
            {
                ref readonly var character = ref frame.GetReadOnly<CharacterComponent>(entity);
                if (character.IsDead) continue;

                ref var bot = ref frame.Get<BotComponent>(entity);

                FPVector2 desiredVelocity = FPVector2.Zero;
                if (frame.Has<NavAgentComponent>(entity))
                {
                    ref readonly var nav = ref frame.GetReadOnly<NavAgentComponent>(entity);
                    desiredVelocity = nav.Velocity;
                }

                // PathFailed fallback, narrowed to a bot standing INSIDE a retained building.
                //
                // It used to steer straight at the destination whenever the velocity was zero, which
                // made it the one thing a retained footprint could not stop: FindPath refuses a
                // destination inside one (the agents' mask excludes FPNavMeshAreas.BUILDING_AREA),
                // the velocity comes back zero, and the straight steer walked the bot through the
                // building the mask had just forbidden — there is no collider to say otherwise.
                // Now a bot on ordinary ground whose path FAILED drops the destination so the FSM
                // picks another, instead of holding still forever or walking into a wall; a bot the
                // building landed ON keeps the steer so it can walk out. PathPending is neither: the
                // request is simply not answered yet.
                //
                // What reaches this branch has narrowed since. FindPath now exempts a masked-out
                // START, so a bot a building lands on is given an ordinary route out and never sees
                // PathFailed at all — under the DEFAULT masks this fallback no longer fires for that
                // case, which was the case it was written for. It is kept because per-agent masks
                // reopened it from the other side: a bot whose PLAN mask a game narrowed still gets
                // PathFailed inside a footprint, and the straight steer is still the only thing that
                // gets it out. So the reachable condition moved from "the default setup" to "a
                // narrowed plan mask", and StandsInsideBuilding is still what keeps the steer away
                // from ordinary ground.
                if (desiredVelocity.x == FP64.Zero && desiredVelocity.y == FP64.Zero && bot.HasDestination
                    && frame.Has<NavAgentComponent>(entity))
                {
                    ref readonly var nav = ref frame.GetReadOnly<NavAgentComponent>(entity);
                    if (nav.Status == (byte)FPNavAgentStatus.PathFailed)
                    {
                        if (StandsInsideBuilding(nav.CurrentTriangleIndex))
                        {
                            ref readonly var t = ref frame.GetReadOnly<TransformComponent>(entity);
                            FPVector2 dir = new FPVector2(bot.Destination.x - t.Position.x,
                                                          bot.Destination.z - t.Position.z);
                            FP64 dirSqr = dir.x * dir.x + dir.y * dir.y;
                            if (dirSqr > FP64.Zero)
                            {
                                FP64 mag = FP64.Sqrt(dirSqr);
                                desiredVelocity = new FPVector2(dir.x / mag, dir.y / mag);
                            }
                        }
                        else
                        {
                            bot.HasDestination = false;
                        }
                    }
                }

                int leafStateId = HFSMManager.GetLeafStateId(ref frame, entity);
                EmitCommands(ref frame, entity, ref bot, in character, desiredVelocity, leafStateId);
            }

            _lastFrame = frame;
        }

        /// <summary>Is the agent's current triangle a retained building footprint? Frame-derived:
        /// the index is agent state and the mask is part of the installed mesh.</summary>
        bool StandsInsideBuilding(int triangleIndex)
        {
            FPNavMesh mesh = _navSystem.CurrentMesh;
            return mesh != null && triangleIndex >= 0 && triangleIndex < mesh.Triangles.Length
                && mesh.Triangles[triangleIndex].areaMask == FPNavMeshAreas.BUILDING_MASK;
        }

        void EmitCommands(ref Frame frame, EntityRef entity, ref BotComponent bot,
                          in CharacterComponent character, FPVector2 desiredVelocity,
                          int leafStateId)
        {
            // Build one unified input: movement (always) + attack (Attack state) folded into the same
            // command. Dispatched once at the end — HandleMove runs before HandleAttack (case order),
            // matching the old two-command behavior.
            FP64 h = FP64.Zero, v = FP64.Zero;
            FP64 sqrMag = desiredVelocity.x * desiredVelocity.x + desiredVelocity.y * desiredVelocity.y;
            if (sqrMag > FP64.Zero)
            {
                FP64 mag = FP64.Sqrt(sqrMag);
                h = desiredVelocity.x / mag;
                v = desiredVelocity.y / mag;
            }

            byte buttons = PlayerInputCommand.HAS_MOVE_BIT;   // bot move intent (no jump)

            if (bot.AttackCooldown > 0)
                bot.AttackCooldown--;

            // Attack (Attack state)
            if (leafStateId == BotStateId.Attack && bot.AttackCooldown <= 0)
            {
                if (character.ActionLockTicks <= 0)
                {
                    var target = bot.Target;
                    if (target.IsValid && frame.Has<CharacterComponent>(target))
                    {
                        ref readonly var selfT   = ref frame.GetReadOnly<TransformComponent>(entity);
                        ref readonly var targetT = ref frame.GetReadOnly<TransformComponent>(target);
                        FPVector3 dir3 = targetT.Position - selfT.Position;
                        FP64 len = FP64.Sqrt(dir3.x * dir3.x + dir3.z * dir3.z);
                        FPVector2 aimDir = len > FP64.Zero
                                        ? new FPVector2(dir3.x / len, dir3.z / len)
                                        : new FPVector2(FP64.Sin(selfT.Rotation), FP64.Cos(selfT.Rotation));

                        buttons |= PlayerInputCommand.ATTACK_BIT;
                        _inputCmd.AimDirection = aimDir;
                        bot.AttackCooldown = _diffAssets[bot.Difficulty].AttackCooldownBase;
                    }
                }
            }

            _inputCmd.PlayerId       = character.PlayerId;
            _inputCmd.HorizontalAxis = h;
            _inputCmd.VerticalAxis   = v;
            _inputCmd.Buttons        = buttons;
            _commandSystem.OnCommand(ref frame, _inputCmd);
        }

        // The Deinit+Init pair at the end is remove-then-re-add of HFSMComponent on one entity, and the
        // caller iterates a filter that LISTS HFSMComponent (Pass 1). FilterMutationGuard cannot see
        // this shape — the count nets back to where it started — so the only thing keeping it safe is
        // the storage the filter picked: BotComponent and HFSMComponent are always 1:1 (Init adds the
        // host for every BotComponent holder), and the smallest-storage selection uses a strict `<`, so
        // a tie goes to the earlier type argument. BotComponent is listed first, so BotComponent is
        // walked and this storage is not.
        //
        // Reorder those type arguments and this silently starts skipping one bot and processing another
        // twice, with no exception and no hash mismatch. Docs/ECS.md §5 has the mechanism.
        void ResetBotState(ref Frame frame, EntityRef entity, ref BotComponent bot)
        {
            bot.HasDestination = false;
            bot.Target         = EntityRef.None;
            bot.AttackCooldown = 0;

            if (frame.Has<NavAgentComponent>(entity))
            {
                ref var nav = ref frame.Get<NavAgentComponent>(entity);
                NavAgentComponent.Stop(ref nav);
            }

            HFSMManager.Deinit(ref frame, entity, _root);
            HFSMManager.Init(ref frame, entity, _root);
        }

        void EnsureNavCapacity(int required)
        {
            if (required <= _navEntities.Length) return;
            // Double UNTIL it fits, not once: the callers that grow by one at a time were fine
            // with a single doubling, but a caller asking for a bulk count would silently get a
            // still-too-small array and write past it. FPNavAgentInstaller.Collect uses the same
            // policy for the same reason — the two grow this array and must not disagree.
            int newSize = _navEntities.Length;
            while (newSize < required)
                newSize *= 2;
            System.Array.Resize(ref _navEntities, newSize);
        }
    }
}
