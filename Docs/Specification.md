# xpTURN.Klotho Engine Specification

> The deterministic Klotho simulation framework.
> Includes prediction/rollback-based multiplayer synchronization, fixed-point math, a replay system, and ECS.

---

## Core Philosophy

### Deterministic Simulation

All clients are guaranteed **same input → same result**.
Floating-point (`float`) is excluded; the simulation is built solely on 32.32 fixed-point (`FP64`) and a deterministic RNG (`Xorshift128+`), ensuring full reproducibility across platforms and compilers.

### Speculative Execution

The same principle as CPU pipeline branch prediction is applied to networked games.

| Concept | CPU Pipeline | Klotho |
| ---- | ---- | ---- |
| Prediction target | Conditional branch outcome | Remote player input |
| Prediction strategy | Branch history statistics | Repeat last input |
| Predicted execution | Pipeline advances on the predicted result | Simulation advances on predicted input |
| Prediction hit | Result is committed as-is | No rollback needed |
| Prediction miss | Pipeline flush + re-execution | Snapshot restore + re-simulation (rollback) |

The simulation **advances immediately** with predicted input rather than waiting for remote input to arrive; on misprediction, accuracy is recovered via snapshot restore + re-simulation.

### Distributed Authority

In a server-less P2P topology, **every client holds equal simulation authority**.
Each client only generates its own input and independently simulates the entire world state.
State consistency is verified by periodic hash comparison (`SyncCheck`); on mismatch (desync), an event is raised.

### Minimal Bandwidth

Only **inputs (commands)** are transmitted over the network.
World state is never fully synchronized, so bandwidth is independent of entity count.
Input delay (`InputDelayTicks`) absorbs network round-trip time, minimizing prediction/rollback frequency.

### Zero GC Allocation

Runtime GC allocation is minimized to prevent frame spikes.
Strategies applied: object pooling (`DictionaryPoolHelper`, `ListPoolHelper`, `PooledMemoryStream`), cached fields, no LINQ, avoidance of closure captures, etc.

### Engine Independence

The Klotho engine layer is designed to be **fully engine-independent** (no Unity or Godot API).
Direct dependencies on any engine API (`MonoBehaviour` / `UnityEngine.*`, `Node` / `Godot.*`) are excluded, so that the same simulation core can be **executed unchanged under the Unity and Godot (.NET) adapters and on the server side (.NET console / ASP.NET)**.

| Use Case | Description |
| ---- | ---- |
| Authoritative Server | Run the same simulation on the server for cheat prevention and result verification |
| Replay Verification Server | Re-execute replay data on the server to verify result integrity |
| Headless Testing | Run simulation tests in CI/CD pipelines without the Unity Editor |
| Matchmaking Simulation | Drive AI matches or perform balance tests on the server |

**Implementation Principles**:

- The engine core (`KlothoEngine`, `ISimulation`, `InputBuffer`, `FP64`, `Frame`, etc.) is pure C# — references to the `UnityEngine` namespace are forbidden
- Engine integration (rendering, input collection, MonoBehaviour / Node lifecycle) is handled in separate **adapter/bridge layers** — `Unity/` for Unity, `Godot~/Adapters/` for Godot
- External dependencies such as `INetworkTransport` and `ILogger` are isolated behind interface abstractions

### Network Layer Separation

"Network" (netcode) here means not just socket I/O but the **entire infrastructure** involved in multiplayer synchronization.

```text
┌───────────────────────────────────────────┐
│         Game Service Layer                │  ← gRPC RPC
│  Lobby · Matchmaking · Auth · Chat        │     TCP-based, reliability-focused
├───────────────────────────────────────────┤
│         Simulation Transport Layer        │  ← LiteNetLib (UDP)
│  Input · InputAck · SyncCheck · Handshake │     low latency, per-channel delivery
├───────────────────────────────────────────┤
│         Klotho Engine Layer               │  ← xpTURN.Klotho (pure C#)
│  Prediction · Rollback · Snapshots · Det. │     engine-independent, server-shared
└───────────────────────────────────────────┘
```

Simulation transport (UDP) and game services (RPC) are separated so each layer uses the optimal protocol and delivery method.
The Klotho engine layer is pure C#, so the same binary can be shared by client and server.
The lobby→session credential handoff that crosses this boundary (ticket carriage, validation hooks, identity propagation) is specified in Player Identity Handoff (§9.6).

---

## 1. Architecture Overview

```
┌─────────────────────────────────────────────────────────────┐
│                    Game Application                         │
│   (ISimulation impl: EcsSimulation or custom Simulation)    │
└───────────────────────────┬─────────────────────────────────┘
                            │
         ┌──────────────────┼──────────────────┐
         ▼                  ▼                  ▼
  ┌──────────────┐   ┌──────────────┐   ┌─────────────────┐
  │ KlothoEngine │   │ReplaySystem  │   │KlothoNetwork    │
  │(orchestrator)│◄  │(record/play) │   │   Service       │
  └──────┬───────┘   └──────────────┘   └────────┬────────┘
         │                                       │
    ┌────┴────┐                            ┌─────┴──────┐
    ▼         ▼                            ▼            ▼
┌────────┐ ┌──────────┐            ┌────────────┐ ┌──────────┐
│ISimula-│ │InputBuf- │            │INetwork    │ │Network   │
│tion    │ │fer       │            │Transport   │ │Messages  │
└───┬────┘ └──────────┘            └────────────┘ └──────────┘
    │
    ├──── (ECS) Frame ──── EntityManager + one byte[] heap of ComponentStorageFlat views
    ├──── SystemRunner ──── ISystem[]
    ├──── FrameRingBuffer (ECS snapshots)
    └──── RingSnapshotManager (IStateSnapshot)

  ┌──────────────────────────────────┐
  │       Math (Deterministic)       │
  │  FP64 · FPVector2 · FPVector3    │
  └──────────────────────────────────┘
```

### Directory Layout

```
<repo root>/                            ← this repo
├── com.xpturn.klotho/                 ← ★ framework package (UPM `?path=`)
│   ├── package.json
│   ├── Runtime/
│   │   ├── Core/           KlothoEngine, KlothoSession, KlothoSessionSetup,
│   │   │                   IKlothoEngine, IKlothoSession,
│   │   │                   ISimulationCallbacks, IViewCallbacks,
│   │   │                   ISimulationConfig, ISessionConfig, SimulationConfig, SessionConfig,
│   │   │                   NetworkMode, ICommand, CommandFactory, CommandRegistry,
│   │   │                   ICommandSender, WarmupRegistry, DedicatedServerLoop,
│   │   │                   Pool(CommandPool, EventPool, ListPool, DictionaryPool, StreamPool),
│   │   │                   SimulationEvent, EventBuffer, EventCollector, EventDispatcher,
│   │   │                   ModuleInitializerHelper
│   │   ├── Logging/        xpTURN.Klotho.Logging (IKLogger, KLoggerFactory, KLogBuilder,
│   │   │                   KLogHandlers — interpolated handlers, Sinks)
│   │   ├── Gameplay/       built-in component / system / command / event reference implementations
│   │   │                   (xpTURN.Klotho.Gameplay, noEngineReferences)
│   │   ├── Diagnostics/    FaultInjection, FaultInjectionLoader, RttSpikeMetricsCollector
│   │   ├── LowLevel/       KUnsafe (unsafe span/pointer helpers)
│   │   ├── Input/          IInputBuffer, IInputPredictor, IInputHandler, InputBuffer
│   │   ├── Network/        IKlothoNetworkService, IServerDrivenNetworkService, INetworkTransport,
│   │   │                   KlothoNetworkService, ServerDrivenClientService, ServerNetworkService,
│   │   │                   ISpectatorService, SpectatorService,
│   │   │                   Room, RoomManager, RoomRouter, RoomScopedTransport, ServerLoop,
│   │   │                   ServerInputCollector, NetworkMessages, MessageRegistry, SharedTimeClock
│   │   ├── State/          IStateSnapshot, IStateSnapshotManager, RingSnapshotManager
│   │   ├── Serialization/  SpanWriter, SpanReader, SerializationBuffer, ISpanSerializable
│   │   ├── Replay/         IReplaySystem, ReplayRecorder, ReplayPlayer, ReplayData
│   │   ├── ECS/            Core/ (Frame, EntityManager, EntityRef, ComponentStorageFlat,
│   │   │                          ComponentStorageRegistry, StorageLayout, EntityPrototypeRegistry,
│   │   │                          IEntityPrototype, FixedString32/64, StateHashBreakdown,
│   │   │                          StateHashRing, IStorageReflector)
│   │   │                   Attributes/ ([KlothoComponent], [KlothoSingletonComponent],
│   │   │                                [KlothoCleanup]+CleanupMode, [KlothoCoreComponent])
│   │   │                   System/ (ISystem/IInitSystem/IDestroySystem/ICommandSystem/
│   │   │                            ISyncEventSystem/IEntityCreated·DestroyedSystem,
│   │   │                            ISignal family, ISnapshotParticipant, Filter, SystemRunner)
│   │   │                   Snapshot/ (FrameRingBuffer) · Components/ · Systems/ (EventSystem)
│   │   │                   Diagnostics/ (ComponentMemoryReport, ComponentMemoryPeakSampler,
│   │   │                                 SystemPerfMonitor) · FSM/ (HFSM) · EcsSimulation
│   │   │                   DataAsset/ (IDataAsset, DataAssetRegistry, DataAssetRef,
│   │   │                               DataAssetReader/Writer, [KlothoDataAsset(typeId)],
│   │   │                               Json/ — xpTURN.Klotho.DataAsset.Json assembly)
│   │   ├── Deterministic/  Math/ (FP64, FPVector2/3/4, FPQuaternion, FPMatrix)
│   │   │                   Geometry/ (FPBounds, FPRay, FPPlane, FPCapsule, FPSphere)
│   │   │                   Physics/ (FPPhysicsWorld, FPStaticCollider, FPStaticBVH,
│   │   │                             FPStaticColliderSerializer, solver / narrowphase / sweep)
│   │   │                   Navigation/ (FPNavMesh, FPNavMeshSerializer, FPNavMeshBuildPipeline,
│   │   │                                NavAgentComponent, FPNavAgentSystem, FPNavAvoidance,
│   │   │                                FPNavMeshObstacleExtractor, and the runtime rebaker —
│   │   │                                FPNavMeshRebaker, FPNavMeshRebakeDriver,
│   │   │                                FPNavMeshPlacementValidator, FPNavAgentInstaller,
│   │   │                                FPBuildingShapeCatalog, FPConstrainedDelaunay)
│   │   │                   Random/ (DeterministicRandom) · Curve/ (FPAnimationCurve)
│   │   ├── LiteNetLib/     LiteNetLibTransport — INetworkTransport implementation
│   │   │                   (xpTURN.Klotho.LiteNetLib, noEngineReferences)
│   │   └── ThirdParty/     vendored: LiteNetLib.v2.1.5 (UDP networking)
│   ├── Unity/              Unity adapter — USimulationConfig, USessionConfig, EcsDebugBridge,
│   │                       KlothoSessionDriver, KlothoSessionFlowAsync, KlothoConnectionAsync,
│   │                       KlothoAutoReconnect, PlayerPrefsReconnectCredentialsStore,
│   │                       UnityDeviceIdProvider, KlothoLogger,
│   │                       KlothoFlowSetupBuilderUnityExtensions (WithUnityDefaults)
│   │                       View/ (EntityView, EntityViewComponent, EntityViewFactory,
│   │                              EntityViewUpdater, IEntityViewPool, DefaultEntityViewPool,
│   │                              BindBehaviour, ViewFlags, VerifiedFrameInterpolator,
│   │                              UpdatePositionParameter, ErrorVisualState)
│   │                       Physics/ (FPStaticColliderOverride, FPStaticColliderVisualizer)
│   │                       Deterministic/ · Diagnostics/ · Prefabs/
│   │                       Logging/ (UnityDebugSink, KLogBuilderUnityExtensions)
│   │   └── Editor/         NavMesh/ (FPNavMeshExporter, Visualizer Window/Overlay/Simulator/Interaction)
│   │                       Physics/ (FPStaticColliderExporterWindow, FPStaticColliderConverter,
│   │                                 FPPhysicsWorldVisualizerEditor)
│   │                       ECS/ (EntityComponentVisualizerWindow, ComponentReflectionCache)
│   │                       FSM/ (HFSMVisualizerWindow, HFSMStateTreeRenderer, HFSMReflectionCache)
│   │                       DataAsset/ (JsonToBytesConverter)
│   ├── Godot~/             Godot (.NET) adapter — Adapters/ (EntityViewNode, EntityViewUpdaterNode,
│   │                       GodotSessionDriver, GodotConnectionAsync, GodotSessionFlowAsync,
│   │                       GodotFlowSetupBuilderExtensions (WithGodotDefaults),
│   │                       GodotSimulationConfig/GodotSessionConfig (Resource), GodotDebugSink/GodotLogSink,
│   │                       GodotKlothoLogger (CreateDefault), GodotDeviceIdProvider,
│   │                       GodotReconnectCredentialsStore,
│   │                       Deterministic/ FPRay3·FPPlane·FPBounds3 Godot conversion helpers)
│   │                       · Packaging/ · plugin.cfg/plugin.gd
│   │   └── Adapters/Editor/  Godot editor tools — NavMesh (GodotFPNavMeshExporter, Visualizer/Dock/Overlay/Simulator/Interaction),
│   │                       StaticCollider (GodotFPStaticColliderExporter/Converter/Viewer),
│   │                       DataAsset (KlothoDataAssetConvertTool, KlothoJsonContextMenu) · plugin.gd EditorPlugin
│   │   └── Adapters/Physics/ GodotFPPhysicsWorldVisualizer, GodotFPPhysicsDebugPanel,
│   │                       GodotFPPhysicsImmediateDrawer
│   ├── Plugins/Analyzers/  KlothoGenerator.dll (Roslyn source generator, RoslynAnalyzer label)
│   ├── Plugins~/Logging.Mel/  opt-in MEL interop adapter (UPM "Import Sample" → MEL Logging Plugin)
│   └── Server~/            dedicated-server build assets (per-assembly csproj mirroring client
│                           asmdefs + KlothoServer/: KlothoServerBootstrap, ConfigPathResolver,
│                           Session/SimulationConfigLoader)
│
├── Samples/                ← standalone sample projects (each consumes the package via `file:`)
│   ├── Brawler/            4-player fighting-game sample (+ dedicated server, NavMesh, EditMode tests)
│   ├── P2pSample/          minimal P2P sample (Unity)
│   ├── SdSample/           minimal ServerDriven sample (Unity client + .NET 8 dedicated server)
│   ├── GodotP2pSample/     minimal P2P sample (Godot .NET)
│   ├── GodotSdSample/      minimal ServerDriven sample (Godot client) + GodotSdSampleServer/
│   ├── GodotPolySample/    Godot sample exercising the runtime NavMesh rebake / placement path
│   ├── GodotNetCheck/ · GodotDeterminismCheck/   Godot cross-runtime harnesses
│   ├── DevLobbyServer/     reference lobby stack (+ DevLobbyServer.Tests)
│   ├── IdentityP2pRef/ · IdentitySdRef/          player-identity reference services
│   ├── Klotho.Runtime.Tests/  the main engine-agnostic NUnit suite (net8.0, plain `dotnet test`)
│   ├── Unity2022.Tests/    Unity 2022.3 compile/EditMode compatibility project
│   └── LoggingMelConsole/  .NET console sample (IKLogger → Microsoft.Extensions.Logging)
│
├── Docs/                   ← documentation
├── dist/                   ← packed Godot addon output
└── Tools/                  ← .NET tooling (not redistributed)
    ├── KlothoGenerator/         Roslyn source generator + analyzers (built by gen.sh)
    ├── KlothoGenerator.Tests/   generator / analyzer unit tests
    ├── DeterminismVerification/ determinism verification (.NET console)
    ├── PhysicsDeterminismProbe/ cross-platform FP determinism probe
    ├── RtsNavBench/             headless navigation crowd benchmark (tick timings + state hashes)
    ├── gen.sh                   generator build script
    ├── pack-godot-addon.sh      packs com.xpturn.klotho into dist/addons/klotho
    │                            ([OUT_DIR] [CONFIG]; CONFIG = Release (default) | Debug — a Release
    │                             addon compiles the dev-only diagnostics out)
    ├── deploy-addon-to-samples.sh  syncs the packed addon into the Godot samples ([CONFIG], forwarded)
    └── run-all-tests.sh         full-suite runner (dotnet Debug + Release by default — `--debug`
                                 restores Debug-only; a suite that produced no result file is
                                 reported as missing and fails the run)
```

---

## 2. Core Engine

### 2.1 State Machine

```
         Initialize()
            │
            ▼
  ┌──── [ Idle ] ◄──── Stop()
  │         │
  │     Start()
  │         │
  │         ▼
  │  [WaitingForPlayers]
  │         │
  │     AllPlayersReady
  │         │
  │         ▼
  │    [ Running ] ◄──── Resume()
  │      │      │
  │  Pause()  Stop()
  │      │      │
  │      ▼      ▼
  │  [Paused] [Finished]
  │      │
  │   Resume()
  │      │
  └──────┘
```

| State | Description |
| ---- | ---- |
| Idle | Initial state. Engine not started |
| WaitingForPlayers | Waiting for all players to connect / be ready |
| BootstrapPending | (SD server only) Awaiting all players' bootstrap-ready acks (or timeout) before the first tick. Blocks `UpdateServerTick` via the existing `State == Running` gate |
| Running | Simulation in progress |
| Paused | Paused (waiting for input or manual) |
| Ending | Transient: tick advance frozen while transport keepalives continue. Reached when `EndGracePolicy.Pause` is selected at match end — `ExecuteTick` is blocked, input is buffered but not processed |
| Finished | Game over or manually stopped |
| Aborted | Match aborted before completion (chain stall timeout, catastrophic divergence, etc.). Distinct from `Finished` so replay-save / score-aggregation / normal-end UI can branch. Pair with `AbortReason` via `OnMatchAborted`. Use `KlothoStateExtensions.IsEnded()` for terminal-state check (covers both `Finished` and `Aborted`) |

### 2.2 Default Configuration Values

Configuration is split into two layers.
- **`SimulationConfig` / `ISimulationConfig`** — Simulation parameters (affect determinism, identical across all peers). Injected via `KlothoSessionSetup.SimulationConfig`. Editor-authorable via `USimulationConfig` ScriptableObject (Unity) or `GodotSimulationConfig` Resource (Godot, `[Export]` fields) — both implement `ISimulationConfig`.
- **`SessionConfig` / `ISessionConfig`** — Session operation parameters (decided by the host, propagated via GameStart / LateJoinAccept / SpectatorAccept messages). Injected via `KlothoSessionSetup.SessionConfig` — replaces the previous per-field mirror set (RandomSeed/MaxPlayers/MinPlayers/AllowLateJoin/LateJoinDelayTicks/ReconnectTimeoutMs/ReconnectMaxRetries/LateJoinDelaySafety/RttSanityMaxMs/MinStallAbortTicks/CountdownDurationMs). Editor-authorable via `USessionConfig` ScriptableObject (Unity) or `GodotSessionConfig` Resource (Godot); `Create()` copies the values into the engine-owned `SessionConfig` (assets are never mutated).

#### SimulationConfig Defaults

| Field | Default | Unit | Description |
| ---- | ---- | ---- | ---- |
| TickIntervalMs | 25 | ms | Tick interval (= 40 ticks/sec). Range: 1 or greater (typically 16~50ms) |
| InputDelayTicks | 4 | ticks | Local-input delay shift. Effective input delay = TickIntervalMs × InputDelayTicks (= 100 ms). Range: 0 or greater (typically 2~6) |
| MaxRollbackTicks | 50 | ticks | Maximum rollback range. Determines snapshot ring buffer + input-buffer retention. Must be ≥ SyncCheckInterval (≥ 2× recommended). (P2P) At least twice the extra delay a link needs — its round trip in ticks plus `LateJoinDelaySafety` — or a resync on that link can leave the peers on different states (§9.4) |
| SyncCheckInterval | 20 | ticks | State-hash verification period. ≤ MaxRollbackTicks/2 recommended — values above are clamped to the effective interval at runtime so a desync rollback to the last matched anchor stays within the rollback window |
| UsePrediction | true | bool | Whether input prediction is enabled. False → engine waits for all inputs (Paused) |
| MaxEntities | 256 | entities | ECS entity capacity (EntityManager array size) |
| Mode | P2P | NetworkMode | Network topology (P2P / ServerDriven). Discriminator for SD-only fields |
| HardToleranceMs | 0 | ms | (SD) **Deprecated — no effect.** The effective server deadline is the tick's execution moment: inputs missing at execution are substituted with `EmptyCommand`, later arrivals are past-tick rejected, and chronic lateness self-corrects via client lead escalation. Property and wire fields retained for serialized-asset / message compatibility only |
| InputResendIntervalMs | 25 | ms | (SD) Interval at which the client resends unacknowledged inputs |
| MaxUnackedInputs | 30 | count | (SD) Cap on accumulated unacknowledged inputs (warning emitted on overflow) |
| ServerSnapshotRetentionTicks | 0 | ticks | (SD) Server snapshot ring-buffer slots. **0 = auto** (TickRate × 10). Independent of MaxRollbackTicks — used for FullStateRequest replies |
| SDInputLeadTicks | 0 | ticks | (SD) Initial client lead ticks at game start. **0 = auto (default 10)**. Reused on LateJoin/Reconnect. Additive with InputDelayTicks |
| EnableErrorCorrection | false | bool | Arms the view-side rollback smoother (default off). Enable selectively in high-latency / multiplayer scenarios. **The flag alone does nothing** — the engine produces deltas only for entities the game marks with `ErrorCorrectionTargetComponent`, and only views on the predicted (CSP) render path apply them. See SimulationConfigGuide §1.1 |
| InterpolationDelayTicks | 3 | ticks | View-layer snapshot interpolation delay. **Validated range [1, 4]** — `LastVerifiedTick - InterpolationDelayTicks` is the tick the render clock *converges on*, not a value it holds: the clock is additionally capped at `max(0, LastVerifiedTick - 1)` so both interpolation endpoints stay Verified, and a ±10-tick catch-up snap handles large hitches. A clamp-free render needs `frameMs ≤ (delay − 2) × TickIntervalMs`, which is why 1 and 2 clamp at any tick rate and a 16ms tick needs 4. Fixed value — no dynamic adjustment. See SimulationConfigGuide §1 |
| QuorumMissDropTicks | 20 | ticks | (P2P) Quorum-miss watchdog threshold. If a remote peer's input is missing at `_lastVerifiedTick + 1` for at least this many ticks (`InputDelayTicks` + extra delay + 12 where that is more), and no command of that peer has reached the host for max(this threshold, `MaxRollbackTicks` − 5) host ticks (45 with the default settings), the peer is presumed-dropped before the transport-level DisconnectTimeout: the host fills the ticks from the stall tick to its current tick with what every peer predicted there — the peer's newest continuous command, its one-shot part cleared, up to `MaxRollbackTicks` + 1 ticks past it, then empty commands — and reactive empty-fill activates. A peer whose commands still arrive runs on as a late one. A presumed-dropped peer's command on a tick the host stood in for with an unsealed empty command releases it, as one at or past the stall tick does. A late joiner is not presumed dropped at a tick before its join tick. The watchdog passes a guest by in the catch-up of a reconnect or a resync until its `CatchupComplete` has reached the host. A resync's catch-up whose `CatchupComplete` has not reached the host counts no longer once a stall at its join tick reaches the end of the rollback window, the host's verified tick `MaxRollbackTicks` behind its current tick; a guest whose first command after the resync reaches the host later than that, as one that takes that long to receive and apply the full state, falls out of sync with the other peers and is resynced again. Apart from the watchdog, and also with it off, a host with `UsePrediction` on presumes a late joiner or a reconnecting guest dropped when it has not finished its catch-up 5 seconds after its join tick, counted in ticks the host has run, and no command of its has reached the host for as long (the limit on stand-ins). 0 disables the watchdog. It acts only while this value and `InputDelayTicks` + extra delay + 12 are both below `MaxRollbackTicks`, and never with `UsePrediction` off. Safe range: 10 to `MaxRollbackTicks` − 1 |
| EventDispatchWarnMs | 5 | ms | Warning threshold for OnEvent* handler execution time (dev-diagnostic — see note below). 0 or less = disabled |
| TickDriftWarnMultiplier | 2 | × | Tick-loop drift warning multiplier (warns if actual interval > TickIntervalMs × multiplier). 0 or less = disabled |
| StageId | 0 | int | Match stage/content selector, set per-match by the authority and propagated to all peers. 0 = default single stage. The game maps it to stage assets; the engine only carries it |
| MatchConfigData | null | byte[] | Opaque, game-defined per-match config (game mode / rules / difficulty), set per-match by the authority and propagated. null/empty = none. The engine carries only the bytes — the game owns the codec |
| ComponentMaxCountOverrides | empty | map | Per-typeId slot-cap overrides for the frame heap, for types whose source you cannot edit (the in-source form is `[KlothoComponent(id, MaxCount = n)]`). **Determinism input** — it changes the heap layout, so it is folded into the layout fingerprint and propagated authority → joining peers. See §7.6 / ECSMemoryOptimization.md |
| PrunedComponentTypeIds | empty | list | **Denylist** of component typeIds to skip reserving entirely — anything unlisted stays reserved, which is the fail-safe default. `[KlothoCoreComponent]` types are force-excluded, so listing one cannot drop it. Set via `SetRuntimePrunedComponentTypeIds`; authority-owned and wire-propagated. Also a determinism input |

##### Dynamic InputDelay (client-reactive policy)

These drive `DynamicInputDelayPolicy` (§9.6) and are server-authoritative.

| Field | Default | Unit | Description |
| ---- | ---- | ---- | ---- |
| ReactiveWindowTicks | 80 | ticks | Sliding window over which non-spawn `CommandRejected(PastTick)` events are counted |
| ReactiveEscalateThreshold | 3 | count | PastTick rejects within the window that trigger an escalation |
| ReactiveStep | 4 | ticks | Extra-delay increment applied per escalation |
| ReactiveMax | 40 | ticks | Ceiling for reactive extra delay. Clamped at `Validate()` to `MaxRollbackTicks / 2` with a warning |
| ServerPushGraceTicks | 40 | ticks | Both triggers ignore events within this many ticks of the last authoritative `RecommendedExtraDelayUpdate` push, so the reactive path never double-counts against it |
| ReactiveEscalateCooldownTicks | 80 | ticks | Minimum spacing between rollback-triggered escalations |
| ReactiveDeEscalateStableTicks | 160 | ticks | Quiet period required before reactive delay is walked back down |
| RollbackBurstCount | 3 | count | Rollbacks within `RollbackWindowTicks` that trigger an escalation. Primary trigger for P2P guests, which receive no `CommandRejected` |
| RollbackWindowTicks | 200 | ticks | Sliding window for the rollback-burst trigger |

##### Peer-local diagnostics (never wire-propagated, no effect on determinism)

| Field | Default | Unit | Description |
| ---- | ---- | ---- | ---- |
| DiagnosticHistoryTicks | 60 | ticks | Rolling per-tick / per-type state-hash history (`StateHashRing`) dumped on desync detection, so the *first* diverged tick is visible rather than the tick it was noticed. `0` disables — no subscription, zero cost |
| ComponentMemoryPeakSampling | false | bool | Samples per-component-type live peaks at tick boundaries for the `[Mem]` report, so `MaxCount` can be sized against measurement instead of a guess |
| SystemPerfMonitoring | false | bool | Arms the per-system elapsed-time / per-tick-allocation monitor. Hard-gated: when off, no `Stopwatch` or GC call runs at all |

> **Dev-diagnostic build symbols (cross-engine note)**: the core gates many diagnostics — including the `EventDispatchWarnMs` warning — behind `#if DEBUG || UNITY_EDITOR` (some behind `#if DEBUG` alone). On **Unity** they are active in the Editor and in development players automatically: every development build defines `DEBUG`. On **Godot (.NET)** the core ships as a prebuilt Release DLL, so these diagnostics are **compiled out in every configuration**; only `KDebug`/`KTrace` calls in your own game code follow your project's defines — `Debug` and `ExportDebug` already define `DEBUG`, so add it to `ExportRelease` only if you want them there. The **.NET dedicated server** builds the core through the `Server~` project references, which do not see your game project's `<DefineConstants>`: build with `-c Debug` to compile the diagnostics in. Avoid `-p:DefineConstants=…` on the command line — it **replaces** `DEBUG`, `TRACE` and each project's own defines instead of adding to them.

#### SessionConfig Defaults

| Field | Default | Unit | Description |
| ---- | ---- | ---- | ---- |
| RandomSeed | 0 | int | Authored request. If 0, the authority generates one **at match start**; any other value is used as-is (negatives included). Never overwritten with the effective seed — read `IKlothoEngine.RandomSeed` for that. |
| MaxPlayers | 4 | count | Max players in a room |
| MaxSpectators | 0 | count | Max spectators allowed in the session. Combined with MaxPlayers as the transport-level capacity (`MaxPlayersPerRoom + MaxSpectatorsPerRoom` on a server, `MaxPlayers + MaxSpectators` on a peer-to-peer host) for spectator admission. 0 means spectators are not admitted. |
| MinPlayers | 2 | count | Min players required to start. Range: 1 ≤ MinPlayers ≤ MaxPlayers (clamped at SessionConfigLoader.Load and KlothoSession.Create with a warning log; SD start gate also clamps to MaxPlayersPerRoom at runtime). |
| AllowLateJoin | true | bool | Whether a player can join once the countdown has started. Off, one who tries, or whose handshake is not over by then, gets `LateJoinDisabled` |
| ReconnectTimeoutMs | 60000 | ms | Reconnect timeout: how long a player that lost its link, or that a peer-to-peer host presumes dropped, keeps its place. An app that has joined a running peer-to-peer match, or was restarted to reconnect, and then does not run its session for longer than about 5 s plus this, while it loads for example, loses its place |
| ReconnectMaxRetries | 3 | tries | Max reconnect attempts |
| LateJoinDelaySafety | 2 | ticks | Safety margin added to RTT-based extra-delay computation on Sync / LateJoin / Reconnect. Also used as the standalone fallback when avgRtt is invalid (zero or below, no measurement); an avgRtt past `RttSanityMaxMs` is clamped to that bound instead |
| RttSanityMaxMs | 240 | ms | Upper bound for accepting avgRtt as a sane measurement. A longer round trip is clamped to this bound, so the extra delay stops at its ticks plus `LateJoinDelaySafety` (12 ticks at the defaults) and no longer covers the round trip: a peer-to-peer host warns of such a guest, three times at most while it stays connected, and a resync on that link can leave the peers on different states (§9.4). Raise it, with `MaxRollbackTicks`, for longer links |
| MinStallAbortTicks | 600 | ticks | (P2P) Chain-stall watchdog threshold (peer-local). Aborts the match via `AbortMatch(AbortReason.ChainStallTimeout)` when `CurrentTick - LastVerifiedTick` exceeds `max(SessionConfig.ReconnectTimeoutMs / TickIntervalMs + 100, MinStallAbortTicks)`. Default 600 = 30s @ 50ms TickInterval. Guards against `ReconnectTimeoutMs` misconfiguration shorter than recovery floor |
| LateJoinDelayTicks | 10 | ticks | Late-join activation delay. Peer-to-peer: the earliest join tick — a host whose own input already reaches that tick or past it places the join on the tick after its last input (§9.6) |
| ResyncMaxRetries | 3 | tries | Max resync attempts, 5 s apart. A guest that has no full state `ResyncMaxRetries` × 5 s after it first asked (15 s at the default) gives the resync up (`OnResyncFailed`) and drops a state that arrives after (§9.4). A peer-to-peer host then resets every peer to its own state. The state a guest asks for after it was held up while it reconnected within the session has the same limit, so raise this where a state takes longer than that to arrive over the slowest link, and `ReconnectTimeoutMs` where that state and the reconnect's together take longer than about 5 s plus it |
| DesyncThresholdForResync | 3 | count | Desync count that triggers resync |
| CorrectiveResetCooldownMs | 5000 | ms | (P2P, host-only) Minimum interval between consecutive corrective-reset broadcasts. Prevents broadcast storms when persistent hash divergence fires `OnHashMismatch` repeatedly |
| CorrectiveResetMaxAttempts | 2 | tries | (P2P, host-only) Corrective-reset attempts the host spends per divergence episode (recovery ladder rung 3), fed by guest `ResyncFailureReport` messages. Attempts decay to zero after a quiet period without failure reports: `CorrectiveResetCooldownMs × 2`, or `ResyncMaxRetries` × 5 s + `CorrectiveResetCooldownMs` when that is longer (20 s at the defaults). Host-local — not propagated via `SimulationConfigMessage` |
| AutoAbortOnRecoveryExhausted | true | bool | Whether the match ends when recovery has run out. `false` leaves the decision to the game layer. P2P: the host reads it when its corrective-reset attempts are exhausted (rung 4). It broadcasts `MatchAbort` and aborts locally with `AbortReason.StateDivergence`; with `false` it only logs an error and raises no event. SD: a client reads it when its resync fails for good (no answer after `ResyncMaxRetries` retries, a state that does not match its hash, or a reconnect that failed while a resync request was still unanswered). It raises `OnResyncFailed` and, unless this is `false`, aborts its own match with `AbortReason.StateDivergence`, or `ReconnectFailed` for the last. Not propagated via `SimulationConfigMessage`: the server's value does not reach its clients, and an SD client runs with `true` unless the game changes the config it received |
| CountdownDurationMs | 3000 | ms | Game-start countdown length. A player who joins during it comes in once the match runs (Late Join Protocol, §9.6) |
| CatchupMaxTicksPerFrame | 200 | ticks | Max ticks per frame during catchup |
| AbortGraceMs | 1500 | ms | Post-match grace duration on abort. Time between `OnMatchAborted` fire and `Room.State` transition to `Draining`, giving clients time to display the error dialog and the server side time for abort logging |
| EndGracePolicy | Continue | enum | Simulation behavior during the post-match grace window. `Continue` keeps the simulation running (input / heartbeat / replay continuity). `Pause` **also stays in `Running` and keeps advancing ticks** — it does *not* transition to `Ending`; instead the engine auto-injects a per-tick `StopCommand` on the deterministic input stream in place of game input, so characters halt while transport keepalives are preserved. Use it when post-result physics drift or stray events would clutter the result screen |
| EndGraceMs | 5000 | ms | Post-match grace duration on normal end. Time between `OnMatchEnded` fire and `Room.State` transition to `Draining`, giving clients time to display the result screen and the server side time for any post-processing hook. Range: 0 (immediate drain, debug/integration only) or greater |
| ClientShutdownGraceMs | 4500 | ms | Client-side grace duration on normal end. Time between `OnMatchEnded` on the client and the client's self-initiated session shutdown, so the result screen plays out before the chain-stall warning storm begins. Must stay below `EndGraceMs` — inversion risks chain-stall warnings |
| Old-data cleanup threshold | CurrentTick - MaxRollbackTicks - 10 | ticks | Threshold for discarding old data, applied after each tick a peer runs, on inputs or on predictions. (P2P) Sync hashes, and mismatches held for a report, are kept down to 4 × `MaxRollbackTicks` below it, so that a peer compares and reports the hashes of a peer on a link longer than `MaxRollbackTicks` covers |

### 2.3 Events

| Event | Signature | Fired |
| ---- | ---- | ---- |
| OnTickExecuted | `Action<int>` | After every tick is executed (passes tick number) |
| OnTickExecutedWithState | `Action<int, FrameState>` | After every tick (tick, Predicted/Verified) |
| OnFrameVerified | `Action<int>` | On Predicted → Verified transition |
| OnChainAdvanceBreak | `Action` | Verified-chain advance failed at the next tick (P2P: pending input for an active player). Drives reactive empty-fill / dynamic-delay escalation |
| OnDesyncDetected | `Action<long, long>` | State-hash mismatch detected (localHash, remoteHash). The network-service variant (§9.5) is the extended `Action<int,int,long,long>` |
| OnHashMismatch | `Action<int, long, long>` | Hash gate detected a mismatch after `ApplyFullState` (tick, localHash, remoteHash). Wired in P2P to trigger `TryCorrectiveReset` (host only). Fires from all 5 `ApplyFullState` entry points (LateJoin / InitialFullState / ResyncRequest / CorrectiveReset / Reconnect) |
| OnRollbackExecuted | `Action<int, int>` | Rollback completed (fromTick, toTick) |
| OnRollbackFailed | `Action<int, string>` | Rollback failed (requestedTick, reason) |
| OnPendingWipe | `Action<int, int, WipeKind>` | A pending input or Synced event was wiped during cleanup before the chain advanced past it (tick, playerId, kind). `playerId = -1` for `WipeKind.SyncedEvent` |
| OnCommandRejected | `Action<int, int, RejectionReason>` | (SD client) Server rejected a client input (tick, cmdTypeId, reason). For commands issued via `engine.IssueOnce(Func<ICommand>, ReliabilityPolicy)`, the framework `ReliableCommandTracker` intercepts this internally and applies the policy: `TreatDuplicateAsAck=true` resolves the handle on `Duplicate`; `TreatPastTickAsEscalation=true` advances `CurrentExtraDelay` by `ExtraDelayStep` (capped at `ExtraDelayMax`) and clears the retry cooldown for an immediate re-issue. Game-side `OnCommandRejected` subscribers still receive the event for non-handle commands (game-specific telemetry / response). A command marked `IReliableCommand` takes the ServerDriven authoritative-placement path instead (server assigns the execution tick via `ReliableCommandSubmit`, no PastTick/Duplicate reject loop) — the retry/escalation described here applies to the legacy path (plain `IssueOnce` commands, and P2P). |
| OnExtraDelayChanged | `Action<int>` | Recommended extra InputDelay (ticks) changed. Fired on `ApplyExtraDelay` (Sync / LateJoin / Reconnect / DynamicPush) and `EscalateExtraDelay` (reactive escalation) |
| OnEventPredicted | `Action<int, SimulationEvent>` | Event raised on a Predicted tick |
| OnEventConfirmed | `Action<int, SimulationEvent>` | First firing of a Regular event that was confirmed without prediction (verified-direct, replay, new on rollback) |
| OnEventCanceled | `Action<int, SimulationEvent>` | Predicted event canceled by rollback |
| OnSyncedEvent | `Action<int, SimulationEvent>` | Synced event — fired only on verified ticks |
| OnResyncCompleted | `Action<int>` | Full state resync completed (restoredTick). Peer-to-peer: a command sent from it is dropped unless it is a system command (Late Join Protocol, §9.6) |
| OnResyncFailed | `Action` | Failed after exceeding max resync retries. Not raised while the peer reconnects within the session — `OnReconnectFailed` reports a reconnect that fails |
| OnMatchAborted | `Action<AbortReason>` | Match terminated mid-play via `AbortMatch` (state transitions to `Aborted`). Reasons: `ChainStallTimeout` / `StateDivergence` / `ReconnectFailed` / `Unknown` |
| OnMatchReset | `Action<ResetReason>` | Corrective reset applied — state restored, match continues (`Running` preserved). Sibling to `OnMatchAborted` (terminal). Reasons: `StateDivergence` / `ManualResync` / `Unknown`. Peer-to-peer: a command sent from it is dropped, unless it is a system command, when the reset came in place of a full state the peer had asked for |
| OnMatchEnded | `Action<int, IMatchEndEvent>` | Normal match-end signaled by a verified `IMatchEndEvent` (Synced). Fires exactly once per match on first verification (tick, event). Drives the grace-driven `Room` drain (`EndGraceMs` / `ClientShutdownGraceMs`) and, when `EndGracePolicy.Pause` is set, the `Running → Ending` transition. The event may additionally implement `IMatchResultProvider`, exposing a game-authored opaque result payload (`MatchResultData : byte[]`, null = none) for the server authority to read here — the engine carries only the bytes, the game owns the codec |
| OnDisconnectedInputNeeded | `Action<int>` | Empty-input request for a disconnected player (playerId) |
| OnCatchupComplete | `Action` | Late-join catchup completed. Peer-to-peer: a command sent from it, or before it while the app catches up, is dropped unless it is a system command; a reliable one goes out right after it (Late Join Protocol, §9.6) |
| OnVerifiedInputBatchReady | `Action<int, int, byte[], int>` | Verified input batch ready for spectators (startTick, tickCount, data, length) |
| OnStateChanged | `Action<KlothoState>` | `KlothoEngine.State` transitioned (`Initial → Ready → Running → Ending → Finished` / `Aborted`). Surfaced to the game as `IKlothoSessionObserver.OnStateChanged` so game code does not poll the engine each frame |

**FrameState**:

| Value | Description |
| ---- | ---- |
| Predicted | Tick executed with at least one predicted input |
| Verified | All player inputs confirmed and all prior ticks verified |

### 2.4 Main Game Loop

```
KlothoEngine.Update(float deltaTime):
│
├─ NetworkService.Update()               // network receive
├─ _accumulator += deltaTime * 1000f     // accumulate, converted to ms
│
└─ while _accumulator >= TickIntervalMs:
   │
   ├─ if InputBuffer.HasAllCommands(tick, playerCount):
   │     ExecuteTick()                    // execute with confirmed inputs
   │
   ├─ elif UsePrediction:
   │     ExecuteTickWithPrediction()      // execute with predicted inputs
   │
   └─ _accumulator -= TickIntervalMs
```

### 2.5 Tick Execution Flow

```
ExecuteTick():
├─ commands = InputBuffer.GetCommandList(CurrentTick)
├─ if ReplaySystem.IsRecording:
│     ReplaySystem.RecordTick(CurrentTick, commands)
├─ SaveSnapshot(CurrentTick)              // snapshot every tick
├─ EventCollector.BeginTick(CurrentTick)
├─ Simulation.Tick(commands)              // run simulation
├─ store collected events into EventBuffer
├─ if CurrentTick % SyncCheckInterval == 0:
│     hash = Simulation.GetStateHash()
│     _localHashes[CurrentTick] = hash
│     NetworkService.SendSyncHash(CurrentTick, hash)
├─ CurrentTick++
├─ OnTickExecuted(executedTick)
└─ OnTickExecutedWithState(executedTick, FrameState.Verified)
```

### 2.6 Simulation Tick Execution Order (EcsSimulation)

```
EcsSimulation.Tick(commands):
  1. for each command: SystemRunner.RunCommandSystems(frame, cmd)   — ICommandSystem
  2. SystemRunner.RunUpdateSystems(frame):
       a. SaveAllPreviousTransforms(frame)      — built-in, ahead of the first PreUpdate system
                                                  (TransformComponent.Previous* for view interpolation)
       b. ISystem.Update for every registered system
                                                  — PreUpdate → Update → PostUpdate → LateUpdate,
                                                    registration order within a phase
       c. frame.RunCleanupClear()               — built-in, [KlothoCleanup(RemoveComponent)] storages
       d. frame.RunCleanupDestroy(buffer)       — built-in, [KlothoCleanup(DestroyEntity)] carriers
                                                  (c/d skipped entirely when nothing declares the attribute)
  3. frame.Tick++
```

Both built-in passes live **inside** `RunUpdateSystems`, and the caller's `SaveSnapshot` / `GetStateHash`
run after `Tick` returns — so the state that is snapshotted and hashed is the **post-cleanup** state, and
rollback / re-simulation reproduce it exactly. When `SystemPerfMonitoring` is on, each built-in pass gets its
own report slot (`(builtin) SavePrevTransforms` / `CleanupClear` / `CleanupDestroy`) alongside the per-system rows.

### 2.7 KlothoSession & Callback Interfaces

The entry point connecting game code to the engine. Callbacks are split into deterministic-common and view-only.

```
ISimulationCallbacks (game-implemented — common to deterministic side)
  RegisterSystems(EcsSimulation)          ← register systems (before Initialize)
  OnInitializeWorld(IKlothoEngine)        ← create initial entities (before SaveSnapshot(0))
  OnPollInput(playerId, tick, sender)     ← per-tick input polling
  OnPlayerJoinedWorld(engine, frame, playerId) ← seed a late-joiner's world at its join tick (late-join analog of OnInitializeWorld)

IViewCallbacks (game-implemented — client view only, non-determinism allowed)
  OnGameStart(IKlothoEngine)              ← once at game start
  OnTickExecuted(tick)                    ← view update
  OnLateJoinActivated(IKlothoEngine)      ← once a late joiner, or an app restarted to reconnect, can send its first commands (Late Join Protocol, §9.6)

KlothoSession.Create(KlothoSessionSetup) → KlothoSession
  Engine          : KlothoEngine
  Simulation      : EcsSimulation
  NetworkService  : IKlothoNetworkService
  CommandFactory  : CommandFactory
  HostGame(roomName, maxPlayers)
  JoinGame(roomName)
  LeaveRoom()
  SendPlayerConfig(PlayerConfigBase)
  SetReady(bool)
  Update(float dt)                              ← pumped by the driver: Unity MonoBehaviour.Update / Godot Node._Process
  Stop(keepReconnectCredentials = false)        ← keep=true on process-exit paths to preserve cold-start credentials
  IsStopped                                     ← teardown completed
  PlayerCount        ← unified getter: NetworkService → SpectatorService → 0 fallback
  StateChanged           : event Action<KlothoState>
  PhaseChanged           : event Action<SessionPhase>
  PlayerCountChanged     : event Action<int>
  AllPlayersReadyChanged : event Action<bool>

KlothoSessionFlow (recommended construction layer)
  StartHost(simCfg, sessionCfg)                                              → P2P host (sync; calls simCfg.Validate() first — an out-of-range config throws here instead of logging and running)
  JoinP2PAsync(transport, host, port, sessionCfg, ct)                        → P2P guest
  JoinServerDrivenAsync(transport, host, port, roomId, sessionCfg, ct)       → SD client
  ReconnectAsync(transport, creds, sessionConfigSeed, ct)                    → cold-start reconnect (creds: PersistedReconnectCredentials)
  SpectateAsync(host, port, roomId, ct)                                      → spectator (factory transport)
  StartReplayFromFile(path)                                                  → file → KlothoSession (throws ReplayLoadException)
  (session creation is observed via IKlothoSessionObserver.OnSessionCreated(session, kind) — branch on kind)

KlothoSessionDriver (MonoBehaviour adapter — Runtime.Unity) / GodotSessionDriver (Node adapter — Godot~/Adapters)
  PreSessionUpdate / PostSessionUpdate / Stopping                            → lifecycle hooks
  BindTransport(transport, observer, flow)                                   → driver owns idle transport pumping + idle-disconnect routing → IKlothoSessionObserver.OnIdleDisconnected
  Attach(session) / DetachAndStop(keepReconnectCredentials = false)          → ownership transfer; OnDestroy passes keep=true; DetachAndStop is idempotent (internal re-entry guard)
  (Unity drives via MonoBehaviour.Update; Godot drives via Node._Process — same Session.Update underneath)

KlothoSessionSetup (Create input — direct path)
  Logger · SimulationCallbacks · ViewCallbacks
  Transport (host) / Connection (guest)
  SimulationConfig · AssetRegistry
  RandomSeed · MaxPlayers · AllowLateJoin · Reconnect/LateJoin/Resync/Countdown parameters

KlothoFlowSetup (Flow input — bundles long-lived dependencies)
  Logger · Transport · AssetRegistry · CredentialsStore · AppVersion · DeviceIdProvider
  LifecycleObserver (IKlothoSessionObserver) · CallbacksFactory(simCfg, sessionCfg)
  InitialPlayerConfigFactory : Func<PlayerConfigBase>   ← auto SendPlayerConfig on guest / reconnect
  SpectatorTransportFactory  : Func<INetworkTransport>  ← invoked from SpectateAsync(host,port,roomId,ct)
```

**Teardown invariant**: `IKlothoSessionObserver.OnSessionStopped` is invoked from both teardown entry paths (Driver.DetachAndStop → Session.Stop and direct Session.Stop). Re-entry is made idempotent by library-level guards (`KlothoSession._stopped`, `KlothoSessionDriver._stopping`), so game code routes all teardown through `KlothoSessionDriver.DetachAndStop` — a re-entrant call is a no-op — rather than carrying its own `_isStopping` flag.

**Reconnect-credentials teardown policy**: `KlothoSession.Stop` / `KlothoSessionDriver.DetachAndStop` / `IKlothoNetworkService.LeaveRoom` all accept `bool keepReconnectCredentials = false`. Default `false` matches a user-intent leave (graceful session end → persisted cold-start credentials are discarded). Process-exit paths (`KlothoSessionDriver.OnDestroy`, game-side `OnApplicationQuit` / `OnDestroy`) must pass `true` so the persisted credentials survive into the next launch — otherwise a normal app quit silently wipes them and the next cold start cannot Reconnect. Explicit cancel / reject paths still clear credentials directly via `IReconnectCredentialsStore.Clear()`. After `AlreadyConnected` neither a leave nor the reject discards them: the app that has the place now may have stored them.

**NetworkMode**:

| Value | Description |
| ---- | ---- |
| `P2P` | Peer-to-peer — all clients hold equal authority (default) |
| `ServerDriven` | Server-driven — the server collects/verifies inputs, clients only execute |

---

## 3. Prediction and Rollback

### 3.1 Input Prediction Algorithm

**Strategy**: repeat the last input (Temporal Coherence Prediction)

```
SimpleInputPredictor.PredictInput(playerId, tick, previousCommands):
│
├─ search previousCommands for the latest command
├─ if found:
│     → reuse the latest command (update tick field)
└─ else:
      → return EmptyCommand (cached)
```

**Accuracy tracking**:

- `_correctPredictions` / `_totalPredictions` counters
- When real input arrives, accuracy is judged by comparing `CommandTypeId`

### 3.2 Rollback Flow

```
Real input arrives (OnCommandReceived):
│
├─ P2P system command (join, reliable command) stored for the first time after its tick ran
│  (network arrival or catch-up batch) — it has no prediction to miss:
│     ├─ tick < last full state tick (a late joiner: the tick its catch-up ended)
│     │     → already in that full state → not run again
│     ├─ a late joiner still catching up → not run on this peer
│     ├─ a network arrival past the rollback window (tick < CurrentTick − MaxRollbackTicks)
│     │     → not run on this peer; a guest asks for a full state
│     └─ else → Rollback(its tick); Synced events of ticks already dispatched are
│           reported via OnSyncedEventDivergence (Added), not fired
│  A P2P spectator that stores one for a tick it ran re-runs from that tick when its
│  confirmed tick next rises, if a snapshot still restores that tick; a host rollback
│  over ticks already sent to a spectator resends them to it at once, and the spectator
│  drops a resent system command other than a join or a reliable one for a tick it
│  confirmed
│  A player's command resent to a P2P spectator takes the place of the empty one it holds
│  for that player's slot, and a tick it ran re-runs the same way; it is dropped when the
│  slot holds any other command
│  A P2P peer being caught up also gets the host's system commands as the host issues
│  them, so it drops a catch-up copy of one other than a join or a reliable one that
│  matches, one to one, a command it already holds for that tick: it holds as many of
│  each as the host, a command the host issued more than once in a tick included
│
├─ compare against the predicted input
├─ if CommandTypeId mismatch:
│     Rollback(targetTick)
│     ├─ look up snapshot via RingSnapshotManager.GetNearestSnapshot(targetTick)
│     │   (ECS: FrameRingBuffer.RestoreFrame)
│     ├─ Simulation.Rollback(snapshotTick)
│     ├─ InputBuffer.ClearAfter(snapshotTick)
│     ├─ re-simulate from snapshotTick → currentTick
│     └─ raise OnRollbackExecuted(fromTick, snapshotTick)
│
└─ else: prediction correct → no rollback needed
```

### 3.3 Snapshot Management

| Item | Value |
| ---- | ---- |
| Save period | Every tick (ExecuteTick, ExecuteTickWithPrediction, and each tick during re-simulation) |
| Data structure | `RingSnapshotManager` — ring buffer (fixed capacity = MaxRollbackTicks + 2; four more in a spectator session) |
| Insert / lookup | O(1) |
| GC | 0 (ring array preallocated) |
| ECS path | `FrameRingBuffer.SaveFrame(tick, frame)` — Frame.CopyFrom (BlockCopy) |
| Lookup | `GetNearestSnapshot(tick)` — finds the largest tick ≤ target |

---

## 4. Input System

### 4.1 InputBuffer

**Data structure**:

```
Dictionary<int, Dictionary<int, ICommand>>
           │              │         │
         tick         playerId   command
```

| Item | Detail |
| ---- | ---- |
| Pooling | Inner dictionaries reused via `DictionaryPoolHelper` |
| Caches | `_commandListCache` (List), `_ticksToRemoveCache` (List) |
| Range tracking | `_oldestTick`, `_newestTick` |

**Key methods**:

| Method | Complexity | Description |
| ---- | ---- | ---- |
| `AddCommand(cmd)` | O(1) | Insert by tick + playerId |
| `GetCommand(tick, playerId)` | O(1) | Lookup a specific input |
| `HasCommandForTick(tick)` | O(1) | Whether at least one command exists for the tick |
| `HasCommandForTick(tick, playerId)` | O(1) | Whether a specific player's command exists |
| `HasAllCommands(tick, playerCount)` | O(1) | Whether all players' inputs were received |
| `GetCommandList(tick)` | O(n) | All commands for the tick (cache reused) |
| `ClearBefore(tick)` | O(k) | Drop old inputs |
| `ClearAfter(tick)` | O(k) | Drop future inputs on rollback |

### 4.2 Input Delay Compensation

```
Player input occurs at tick T
├─ InputDelayTicks = 2
├─ Command.Tick = CurrentTick + 2
├─ broadcast over the network
└─ executed at tick T+2

Effect: gives other players' inputs time to arrive → reduces the need for prediction
```

---

## 5. Command System

### 5.1 Interface

```
ICommand:
  int PlayerId            // issuing player
  int Tick                // target execution tick
  int CommandTypeId       // command kind identifier
  void Serialize(ref SpanWriter writer)
  void Deserialize(ref SpanReader reader)
  int GetSerializedSize()
```

### 5.2 Built-in Command Types

| Type | Location | Purpose |
| ---- | ---- | ---- |
| EmptyCommand | Core | Fallback for prediction (cached) |
| StopCommand | Core | Explicit "no movement, no action" intent. Sent by clients during the `EndGracePolicy.Pause` grace window to deterministically halt all characters; concrete semantics decided by game-side `ICommandSystem` |
| PlayerJoinCommand | Core | Player-join system command (`ISystemCommand`) |
| MoveCommand | Gameplay | Move command (TargetX/Y/Z — FP64 raw) |
| ActionCommand | Gameplay (Sample) | Action command |
| SkillCommand | Gameplay (Sample) | Skill use |

### 5.3 Command Serialization / Deserialization

- `ICommandFactory.DeserializeCommand(ref SpanReader)` — CommandTypeId-based factory, includes length prefix
- `ICommandFactory.DeserializeCommandRaw(ref SpanReader)` — raw deserialization without length prefix
- `SpanWriter/SpanReader`-based — GC-free, ref struct

---

## 6. State Management

### 6.1 IStateSnapshot / IStateSnapshotManager

```csharp
IStateSnapshot:
  int    Tick
  byte[] Serialize()
  void   Deserialize(byte[])
  ulong  CalculateHash()

IStateSnapshotManager:
  void           SaveSnapshot(int tick, IStateSnapshot snapshot)
  IStateSnapshot GetSnapshot(int tick)
  bool           HasSnapshot(int tick)
  void           ClearSnapshotsAfter(int tick)
  void           ClearAll()
  IEnumerable<int> SavedTicks
```

### 6.2 RingSnapshotManager

- Ring-buffer based, fixed capacity = `MaxRollbackTicks + 2`
- O(1) insert / lookup, GC 0 (preallocated array)
- `GetNearestSnapshot(tick)` — finds the latest tick ≤ target

---

## 7. ECS

### 7.1 Frame — ECS World State

```csharp
Frame:
  int    Tick
  int    DeltaTimeMs
  ISimulationEventRaiser   EventRaiser      // injected by the engine each tick (EventCollector)
  EntityManager            Entities
  EntityPrototypeRegistry  Prototypes       // not part of CopyFrom — rollback-safe
  IDataAssetRegistry       AssetRegistry    // global DataAsset lookup (locked after Frame.Add internal layout fixed)
  Action<EntityRef>        OnEntityCreated / OnEntityDestroyed
  int    MaxEntities { get; }               // fixed capacity specified at creation
  ComponentStorageFlat<T> per registered type, all backed by ONE byte[] heap
                                            // layout computed at first use by ComponentStorageRegistry

  // entity lifecycle
  EntityRef  CreateEntity()
  EntityRef  CreateEntity(int prototypeId)          // delegates to Prototypes.Create
  EntityRef  CreateEntity<TProto>(in TProto proto)  // typed, registry-free (see §7.7)
  void       DestroyEntity(EntityRef)

  // component access
  ref T          Get<T>(EntityRef)          // UNCHECKED — absent component indexes sparse[-1]
  ref readonly T GetReadOnly<T>(EntityRef)
  bool           Has<T>(EntityRef)
  void           Add<T>(EntityRef, T)       // throws: duplicate / slot cap / singleton already carried
  void           Remove<T>(EntityRef)
  int            GetLiveCount(int typeId)   // carrier count by typeId, no generic parameter

  // singletons ([KlothoSingletonComponent])
  ref T          GetSingleton<T>()          // throws when absent
  ref readonly T GetReadOnlySingleton<T>()
  bool           TryGetSingleton<T>(out EntityRef carrier)

  // queries (ref struct, GC 0)
  Filter<T1..T5>             Filter<T1..T5>()
  FilterWithout<T1..T5, TEx> FilterWithout<T1..T5, TEx>()

  // built-in transform hook
  void   RefreshPreviousTransform(EntityRef)  // re-sync Previous* after a post-Add ref-set

  // hash / snapshot / full state
  ulong  CalculateHash()                      // FNV-1a (Tick + EntityCount + ComponentStorages)
  ulong  CalculateHash(StateHashBreakdown)    // same value, plus the per-typeId split
  void   CopyFrom(Frame)                      // restore the entire heap with a single Buffer.BlockCopy
  void   Clear()                              // zero the heap, reset entities, Tick = 0
  byte[] SerializeTo() / void DeserializeFrom(byte[])   // full state (resync / late-join / spectator / replay)
```

Not copied by `CopyFrom`: `EventRaiser`, `OnEntityCreated` / `OnEntityDestroyed`, the component-signal sink
and masks (only the executing frame ever has them, so ring slots and the sync-test buffer fire nothing),
`AssetRegistry` and `Prototypes` (session-wide shared read-only references).

### 7.2 EntityManager

- Generational index + free-list slot reuse
- Fixed capacity (specified at creation), runtime GC 0
- `IsAlive(EntityRef)` — verifies Index + Version together to prevent dangling references

### 7.3 ComponentStorageFlat\<T\>

A typed *view* over one slice of the frame's single `byte[]` heap — not an owner of arrays.

- Sparse-set implementation: `sparse[entityIndex] → denseIndex`, `dense[denseIndex] → entityIndex`
- Per-type heap slice: `[ count(4) ][ sparse(maxEntities×4) ][ dense(slotCapacity×4) ][ components(slotCapacity×memSize) ]`
- `slotCapacity` defaults to `maxEntities`, or the type's `MaxCount` when one is declared (§7.6)
- `unmanaged` constraint — value types only
- `Add/Remove/Has` O(1); `Remove` uses swap-with-last to keep the dense array contiguous. `Add` throws on a duplicate and on exceeding `slotCapacity`
- `DenseSpan` / `DenseToSparse` — ReadOnlySpan-based iteration, GC 0
- Because every storage lives in the same heap, snapshot / restore is one `Buffer.BlockCopy` and the hash is a fixed-order walk over the same bytes — no per-type allocation on any of the three paths

### 7.4 System Interfaces

| Interface | Method | Description |
| ---- | ---- | ---- |
| `ISystem` | `Update(ref Frame)` | Per-tick update |
| `IInitSystem` | `OnInit(ref Frame)` | Initialization |
| `IDestroySystem` | `OnDestroy(ref Frame)` | Teardown |
| `ICommandSystem` | `OnCommand(ref Frame, ICommand)` | Command handling |
| `ISyncEventSystem` | `EmitSyncEvents(ref Frame)` | Emit sync events when a verified tick is finalized |
| `IEntityCreatedSystem` | `OnEntityCreated(ref Frame, EntityRef)` | Fires from bare `CreateEntity()`, **before** any component is added (both the registry and typed prototype paths) |
| `IEntityDestroyedSystem` | `OnEntityDestroyed(ref Frame, EntityRef)` | Fires during `DestroyEntity`, **after every component has been removed**. `IsAlive` is still true; `Has<T>` is false and `Get<T>` throws |
| `ISignalOnComponentAdded<T>` | `OnAdded(ref Frame, EntityRef, ref T)` | Fires **after** the insert, with a `ref` into the storage slot — a listener may adjust what was just added |
| `ISignalOnComponentRemoved<T>` | `OnRemoved(ref Frame, EntityRef, T)` | Fires **before** the removal, **by value**. Also fires per component on `DestroyEntity` (ascending typeId) and per carrying entity on a `[KlothoCleanup]` clear |
| `ISnapshotParticipant` | `GetSnapshotSize` / `SaveSnapshot` / `RestoreSnapshot` | For deterministic state a system owns *outside* components; captured and restored alongside the frame by the ring buffer |

**SystemPhase**: `PreUpdate → Update → PostUpdate → LateUpdate` (phase specified at AddSystem; auto-sorted).
`AddSystem(system, phase, group)` takes an optional group label — a **perf-report** label only: never a sort
key, never written to the frame or the wire, and deliberately not folded into the layout fingerprint, so peers
that label their systems differently still play together.

#### Component signals — the invariants

1. **They are not events.** They fire on every *execution* of a tick, not once per tick — a re-simulating client
   may execute the same tick many times. A listener that only writes to the frame is reproduced exactly; one that
   accumulates *outside* the frame over-counts. Frame-external one-shots belong in `ISyncEventSystem`.
2. **A listener must not add or remove components.** `OnAdded` holds a `ref` into a storage slot, and a
   same-type removal swap-backs another entity into it.
3. **The destroy path interleaves.** Each component is removed immediately after its own `OnRemoved`, in
   ascending typeId order, so inside a listener only *higher* typeIds are still readable — and by the time
   `IEntityDestroyedSystem` runs the entity carries nothing.
4. **The `[KlothoCleanup]` clear fires them too**, per carrying entity in dense order, before the storage is
   emptied. This is the one place the cost is visible: a cleanup type nobody listens to is emptied with a single
   dispatch call (O(sparse)), one with a listener is walked entity by entity (O(n)).
5. **A throwing listener propagates** — nothing catches a tick exception, so it ends the match.

A per-typeId mask gates the dispatch, so a project that registers no listener pays one field read per
`Frame.Add`. Once a type *has* a listener, each `Add` of it walks the system list to find the implementers.

`ISignal` / `SignalInvoker<TSignal>` / `SystemRunner.Signal<TSignal>` is a **separate** mechanism — a general
broadcast to systems implementing a game-defined `ISignal`-derived interface. The two component-signal
interfaces deliberately do *not* derive from `ISignal`, so `Signal<TSignal>` cannot dispatch them; and its
invoker delegate allocates per call, which rules it out for per-tick paths.

### 7.5 EcsSimulation

`ISimulation` implementation.

```csharp
// constructor
new EcsSimulation(
    int maxEntities,
    int maxRollbackTicks = 10,
    int deltaTimeMs = 50,
    IKLogger logger = null,
    IDataAssetRegistryBuilder registryBuilder = null,   // mutually exclusive with assetRegistry
    IDataAssetRegistry assetRegistry = null,
    IReadOnlyDictionary<int, int> maxCountOverrides = null,      // per-typeId slot caps (§2.2)
    IReadOnlyCollection<int> prunedComponentTypeIds = null);     // denylist (§2.2)

// internal state
EcsSimulation:
  Frame           _frame
  SystemRunner    _systemRunner
  FrameRingBuffer _ringBuffer    // Frame ring buffer for rollback

  void   Initialize()
  void   Tick(List<ICommand>)
  void   Rollback(int targetTick)
  long   GetStateHash()
  void   SaveSnapshot()          // calls FrameRingBuffer.SaveFrame
  void   AddSystem(object system, SystemPhase phase, string group = null)
  void   LockAssetRegistry()     // freezes the DataAssets; called for you on every engine path

  // registered-system lookup (T : class) — lets a callback boundary reach a system's
  // secondary interface without a process-wide static
  T      GetSystem<T>()  /  bool TryGetSystem<T>(out T)  /  int GetSystems<T>(List<T>)

  // diagnostics (peer-local, opt-in — see §2.2)
  void   LogComponentHashes(...) / LogStateBreakdown(...) / LogStaticFingerprint(...)
  void   SetHashHistoryCapacity(int) / RecordHashHistory(int) / FlushHashHistory(logger, dumpTick)
  void   EnableSystemPerfMonitor(int warmupExecutions = 0)  /  string AppendSystemPerfLog()
```

When attached to the engine:

```csharp
KlothoEngine.Initialize(
    ISimulation simulation,
    IKlothoNetworkService networkService,
    IKLogger logger,
    ISimulationCallbacks simulationCallbacks,
    IViewCallbacks viewCallbacks = null);
```

### 7.6 Component Attributes

```csharp
[KlothoComponent(100)]                          // 1–99 framework-reserved; 100+ (UserMinId) for games
[StructLayout(LayoutKind.Sequential, Pack = 4)] // REQUIRED — omitting it is a compile error
public partial struct PlayerComponent : IComponent { ... }   // `partial` also required
```

| Attribute | Effect |
| ---- | ---- |
| `[KlothoComponent(typeId)]` | Registers the type. `typeId` is the discriminator `CalculateHash` walks in ascending order — **never renumber a shipped id**; it is a hash-and-wire break. The id plane is independent of `[KlothoSerializable]` and `[KlothoDataAsset]` |
| `MaxCount = n` *(named arg)* | Caps the type's reserved slots at `min(n, maxEntities)` instead of one per entity. Exceeding it throws rather than growing. Ignored on a singleton (`KLSG_ECS006`, warning) |
| `[KlothoSingletonComponent]` | At most one carrier per frame; `Frame.Add<T>` throws on a second. Read via `GetSingleton` / `GetReadOnlySingleton` / `TryGetSingleton` |
| `[KlothoCleanup(CleanupMode)]` | One-tick lifetime. `RemoveComponent` empties the storage via the type-erased clear dispatch (O(sparse), no iteration); `DestroyEntity` destroys the carrier (pre-allocated buffer, `IsAlive`-guarded, so two markers destroy once). Both passes run at §2.6 step 2c/2d |
| `[KlothoCoreComponent]` | Engine-essential: force-excluded from the pruning denylist. Orthogonal to lifetime — combining it with `[KlothoCleanup]` is `KLSG_ECS007` (warning) |

**Determinism inputs.** `maxEntities`, the sorted typeId set, type names, each type's slot capacity
(`MaxCount`) and each type's `CleanupMode` are folded into the **layout fingerprint** that peers exchange
before the first tick (§9.4). Two builds that disagree about any of them are refused at the ready exchange
rather than diverging from tick 0.

**What the generator emits.** One `{TypeName}.g.cs` per component, containing the type's
`Serialize` / `Deserialize` / `GetSerializedSize` / `GetHash` bodies and a `TYPE_ID` constant, plus a
`ComponentStorageRegistry.Register<T>(TYPE_ID, isSingleton:/maxCount:/core:/cleanup:)` call carrying the
attribute metadata. The heap layout itself is **not** generated — `ComponentStorageRegistry` computes it at
runtime from the registered set, which is why adding an assembly changes the layout fingerprint.

Analyzer rules on these attributes: `KLOTHO_STRUCT_LAYOUT_MISSING` (error) · `KLSG_ECS006` (MaxCount on a
singleton, warning) · `KLSG_ECS007` (cleanup on a core component, warning) · `KLSG_ECS008` (`DestroyEntity`
on a singleton, error) · `KLSG_ECS009` (undefined `CleanupMode` value, error).

### 7.7 Entity Prototype System

A pattern for registering an initial entity composition (a combination of components) in code and reusing it via a single ID.

#### Interface

```csharp
public interface IEntityPrototype
{
    void Apply(Frame frame, EntityRef entity);
}
```

#### Registry

```csharp
public class EntityPrototypeRegistry
{
    void Register(int prototypeId, IEntityPrototype prototype);  // duplicate ID → InvalidOperationException
    internal EntityRef Create(int prototypeId, Frame frame);
}
```

#### Frame Integration

```csharp
Frame:
  EntityPrototypeRegistry Prototypes            // registry (not part of CopyFrom — rollback-safe)
  EntityRef CreateEntity(int prototypeId)       // registry lookup; delegates to Prototypes.Create
  EntityRef CreateEntity<TProto>(in TProto p)   // typed: no registration, no dictionary lookup,
                                                // and the prototype instance carries per-spawn data
```

Both paths call bare `CreateEntity()` first and then `Apply`, so `OnEntityCreated` fires **before** any
component is added either way. Use the typed overload when the spawn needs parameters — it avoids the
"create, then `ref`-set, then `RefreshPreviousTransform`" sequence entirely (§7.1).

#### Usage

```csharp
// register (during game initialization)
frame.Prototypes.Register(1, new PlayerPrototype());

// create (from a system or command handler)
EntityRef player = frame.CreateEntity(1);
```

#### Design Principles

| Item | Description |
| ---- | ---- |
| Code-only | No editor / asset dependency |
| GC 0 | `Apply` allocates nothing, only `frame.Add<T>()` |
| Rollback-safe | `Prototypes` is not copied by `CopyFrom` (immutable registry) |
| ID collision detection | `Register` throws on duplicate ID |

---

## 8. Deterministic Math

### 8.1 FP64 — 32.32 Fixed-Point

| Item | Value |
| ---- | ---- |
| Format | Upper 32 bits: integer part; lower 32 bits: fractional part |
| Scaling factor (ONE) | `1L << 32` = 4,294,967,296 |
| Precision (Epsilon) | 2^-32 ≈ 2.33 × 10^-10 |
| Representable range | ±2,147,483,647.999... (int32 range) |
| Internal storage | `long _rawValue` (64-bit signed) |

**Constants**:

| Name | Value |
| ---- | ---- |
| Zero | 0 |
| One | 4294967296 |
| Half | 2147483648 |
| Pi | 3.14159265358979... (FP64) |
| TwoPi | 6.28318530717959... (FP64) |
| HalfPi | 1.57079632679490... (FP64) |
| Deg2Rad | 0.01745329251994... (FP64) |
| Rad2Deg | 57.2957795130823... (FP64) |
| Epsilon | 1 (raw) = 2^-32 |

**Arithmetic**:

| Operation | Implementation |
| ---- | ---- |
| Add / Sub | Direct `long` arithmetic |
| Multiply | Fast path `(a × b) >> 32`; on overflow, Hi/Lo 4-mul decomposition (zero GC) |
| Divide | Fast path `(a << 32) / b`; on overflow, shift-and-divide (zero GC) |
| Sqrt | 2-pass binary-restoring square root (64-bit arithmetic only, zero GC) |
| Compare | Direct `long` comparison |

**Trigonometry**:

| Function | Algorithm | Detail |
| ---- | ---- | ---- |
| Sin / Cos | LUT (default) | ~1572 entries, 0.001 rad spacing, linear interpolation, [0, π/2] → quadrant expansion |
| Sin / Cos | CORDIC (alternative) | 32 iterations, precomputed atan(2^-i) table, K ≈ 1.6467 |
| Atan2 | CORDIC vectoring | 32 iterations, quadrant handling, special cases (0,0)(0,±)(±,0) |
| Acos | Composition | `atan2(sqrt(1 - x²), x)` |
| Tan | Composition | `Sin(a) / Cos(a)` |

**Conversions**:

| Method | Direction |
| ---- | ---- |
| `FromInt(int)` | int → FP64 (left-shift 32) |
| `FromFloat(float)` | float → FP64 (× ONE) |
| `FromDouble(double)` | double → FP64 (× ONE) |
| `FromRaw(long)` | raw → FP64 (direct assignment) |
| `ToInt()` | FP64 → int (right-shift 32) |
| `ToFloat()` | FP64 → float (÷ ONE) |
| `ToDouble()` | FP64 → double (÷ ONE) |

### 8.2 FPVector2

```csharp
public struct FPVector2 : IFixedVector2, IEquatable<FPVector2>
{
    public FP64 x, y;
}
```

**Static constants**: Zero, One, Up, Down, Left, Right

**Operations**:

| Operation | Description |
| ---- | ---- |
| Magnitude | `max * sqrt((x/max)² + (y/max)²)` — scaled by max component to avoid overflow |
| SqrMagnitude | `x * x + y * y` (FP64 arithmetic) |
| Normalized | `this / Magnitude` (zero-vector check) |
| Dot | `(aX·bX + aY·bY) >> 32` |
| Cross (2D) | `aX·bY - aY·bX` |
| Distance / SqrDistance | Magnitude of the difference vector |
| Lerp / MoveTowards | Linear interpolation / max-distance-limited move |
| Reflect | Reflection vector |
| Angle / SignedAngle | Angle between two vectors |
| ClampMagnitude | Clamp magnitude |

### 8.3 FPVector3

```csharp
public struct FPVector3 : IFixedVector3, IEquatable<FPVector3>
{
    public FP64 x, y, z;
}
```

**Static constants**: Zero, One, Up, Down, Left, Right, Forward, Back

**Additional operations** (in addition to FPVector2's):

| Operation | Description |
| ---- | ---- |
| Cross (3D) | Standard vector cross product |
| Project / ProjectOnPlane | Vector projection |
| Scale | Component-wise multiplication |
| ToXY() / ToXZ() | 2D conversion |

### 8.4 DeterministicRandom

**Algorithm**: Xorshift128+

**Seed initialization** (SplitMix64):

```
z = seed
z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9
z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL
_state0 = z ^ (z >> 31)

z = _state0 + 0x9E3779B97F4A7C15     // golden-ratio constant
(repeat the same process)
_state1 = z ^ (z >> 31)
```

**Xorshift128+ step**:

```
s1 = _state0;  s0 = _state1;  result = s0 + s1
_state0 = s0
s1 ^= s1 << 23
_state1 = s1 ^ s0 ^ (s1 >> 18) ^ (s0 >> 5)
return result
```

**Seeding / state**:

| Method | Purpose |
| ---- | ---- |
| `new DeterministicRandom(int seed)` / `SetSeed(int seed)` | Initialize / reseed from an int seed (`Seed` property reads it back). |
| `FromSeed(ulong worldSeed, ulong featureKey, ulong index = 0)` | Derive an independent stream per feature from a shared world seed. |
| `SetFullState(ulong state0, ulong state1)` | Restore exact internal state (snapshot / rollback / resync). |

**Distribution methods**:

| Method | Returns | Algorithm |
| ---- | ---- | ---- |
| `NextInt()` | 0 ~ 2^31-1 | `NextUInt64() & 0x7FFFFFFF` |
| `NextInt(min, max)` | [min, max) | Modular arithmetic |
| `NextIntInclusive(min, max)` | [min, max] | Modular arithmetic |
| `NextFixed()` | [0, 1) FP64 | `NextUInt64() & 0xFFFFFFFF` → fixed-point |
| `NextFixed(min, max)` | [min, max) FP64 | Scaled `NextFixed()` |
| `NextFixedInclusive()` / `NextFixedInclusive(min, max)` | [0, 1] / [min, max] FP64 | Inclusive-bound variants |
| `NextBool()` | true/false | LSB check |
| `NextChance(percent)` | bool | Percentage chance |
| `NextWeighted(int[] weights)` | int (index) | Weighted selection |
| `NextInsideUnitCircle()` | FPVector2 | [-1,1]² rejection sampling |
| `NextInsideUnitSphere()` | FPVector3 | [-1,1]³ rejection sampling |
| `NextDirection2D()` | FPVector2 | Uniform angle: `NextFixed() * TwoPi` |
| `NextDirection3D()` | FPVector3 | Uniform spherical distribution (θ, z parameters) |
| `NextRotation()` | FPQuaternion | Uniform random orientation |
| `Shuffle<T>(array)` | void | Fisher-Yates shuffle |

---

## 9. Network

### 9.1 Transport Abstraction

```
INetworkTransport:
  Connect(address, port)
  Disconnect()
  Send(peerId, data, deliveryMethod)
  Broadcast(data, deliveryMethod)
  PollEvents()

  OnDataReceived:       Action<int, byte[]>    (peerId, data)
  OnPeerConnected:      Action<int>            (peerId)
  OnPeerDisconnected:   Action<int>            (peerId)
  OnConnected:          Action
  OnDisconnected:       Action
```

**DeliveryMethod**:

| Mode | Ordered | Reliable |
| ---- | ---- | ---- |
| Unreliable | X | X |
| Reliable | X | O |
| ReliableOrdered | O | O |
| Sequenced | O | X (drops stale packets) |

The framework sends no message larger than 1,000 B over `Unreliable`, so a transport need not split one. A server-driven client's inputs go over it for as long as the unacknowledged ones fit in one such message together; an input past that goes once over `Reliable`.

**Largest message of a peer**: a peer-to-peer host and a server disconnect a peer that sends a message larger than `MaxPeerMessageBytes` (16,384 by default) of the network service. The message is not decoded, relayed or handed to the engine. The first message of a peer is held to 4,096 B, so a limit below that counts as 4,096; 0 or below is no limit. The value is not on the wire: set the same one on every peer (see API §5). A guest or client holds itself to its own value — a command or a player config past it is not sent, and an error is logged. What the host or the server sends, a full state above all, is not limited. A transport that also implements `IInboundSizeLimitedTransport` is given the limit and refuses the message before it puts it together: `LiteNetLibTransport` counts the parts a message says it has, drops the parts of one past the limit and disconnects the peer, one that has not joined yet too. A message less than about 1 KB past the limit can still get through it, and is then refused by the service. With any other transport the message is refused once it has arrived whole.

### 9.2 Message Types (`NetworkMessageType : byte`)

| Type | ID | Purpose |
| ---- | ---- | ---- |
| **Room** | | |
| RoomHandshake | 1 | Handshake for multi-room server routing |
| JoinRoom | 10 | Join a room |
| LeaveRoom | 11 | Leave a room |
| PlayerReady | 12 | Player ready state. Also carries the two **setup fingerprints** (`LayoutFingerprint`, `EnvironmentFingerprint`, appended after the original fields) — the host relays every ready it accepts with its fingerprints unchanged, so every peer ends up comparing against every other and a cold-start match that never delivers a FullState is still checked (§9.4.4). The authority — the server-driven server, and the peer-to-peer host for a ready it receives from a guest — takes the ready's `PlayerId` from the peer that sent it, not from the message; a ready from a peer bound to no player is dropped. Once the match has started, the authority checks a ready's fingerprints and drops it — it changes no player, is not relayed and does not start the match again |
| GameStart | 13 | Game start + config delivery. Host → guest only: a peer-to-peer host ignores one it receives |
| PlayerJoin | 14 | Player-join notification. Carries the optional lobby `Ticket` (opaque base64url credential) and an unverified `ClaimedDisplayName` (no-lobby nickname) — see Player Identity Handoff (§9.6) |
| JoinReject | 15 | Room-join rejection. `Reason` is a wire byte: room codes 1~5, identity codes 6~11 — distinct from the client-local `JoinFailReason` enum (mapped by `FromJoinReject`); see §9.6 |
| **Command** | | |
| Command | 20 | Player input command. One in a message larger than `MaxPeerMessageBytes` gets its sender disconnected (§9.1). A peer-to-peer host drops a guest's command for a tick more than `MaxRollbackTicks + MaxRollbackTicks/2 + InputDelayTicks + KlothoNetworkService.FutureInputSlackTicks` (256 by default) `+ SessionConfig.LateJoinDelayTicks` (10 by default) past its current tick — not stored, not relayed, the guest stays connected — and disconnects a guest that sends more than `KlothoNetworkService.MaxReliableCommandsPerTick` (64 by default) reliable commands for one tick (a sender moves a reliable command that finds its tick full to the next tick). It drops, without relaying, a reliable command whose sequence number it has already seen, and a reliable command for a tick below the highest tick of a command it already took from that guest — counted, logged once per guest, the guest stays connected. A guest the host disconnects for a command (malformed, in another player's name, authority-only, or past the reliable cap) is logged and disconnected once, and its later commands are ignored until the disconnect arrives. A peer whose command lands on a tick it already holds its own command for — piled there when its extra delay drops, by the late-join floor, or by a second call for the tick — sends the command it holds in its place, so every peer gets what it runs; a real command over its own unsealed empty one replaces it and goes out as it is. The host does not relay a guest's command for a tick where it holds another command of that guest with different content, other than a real command over an unsealed empty one; it drops it when storing, as before. To the guest whose command it does not take — for a tick it has stood in for the guest at, one where it holds another, or one past the rollback window (below) — it sends the command it holds there, with bit 1 of `TimingFlags` set, and the guest runs that in place of its own; a guest on a build without the bit drops it. Reliable commands are kept by sequence number and are not affected. A peer-to-peer host neither stores nor relays a guest's command for a tick `MaxRollbackTicks` or more behind its current tick: the rollback the command asks for runs on the next tick, past the rollback window, and would leave the host on what it ran there while the other guests ran the command. A tick above the host's verified tick at which it holds no command of that player is confirmed with the prediction the host ran there, sealed and sent to every peer, as below a served state; one at or below it, which the host has cleaned up, is not confirmed again. The command still counts as heard from the player for the quorum-miss watchdog; it does not feed the host's frame-advantage vote. A rollback a peer defers to the end of a frame runs before the frame's ticks when they would carry its tick past the rollback window — a frame that runs several ticks, as after a stall — so a command the host took inside the window is run by the host as by the guests it relayed it to. A guest's reliable command that reaches the host too late to run at its tick runs at a later one: the host moves one for a tick more than `MaxRollbackTicks` behind its current tick, or for one it has stood in for the guest at, to the tick a system command of its own would go to then. It moves none before the last one it moved of that guest, and one that finds its tick holding `MaxReliableCommandsPerTick` of the guest's goes to the next. It sends the command to every guest for that tick, with bit 1 of `TimingFlags` set; the guest that issued it takes its own back from the tick it ran it at. A guest whose late commands would reach more than `MaxRollbackTicks` past that tick is disconnected, as one past the cap. Until the `CatchupComplete` of a guest the host served a full state arrives, the host neither stores nor relays that guest's commands, reliable ones aside, for a tick before the one it served: the guest sent them before it took the state, which holds those ticks. The guest still counts as heard from |
| CommandAck | 21 | Command receipt ack |
| CommandRequest | 22 | Re-request a missing command |
| ReliableCommandSubmit | 23 | Reliable command submit (`IReliableCommand`) — client→authority, tick-less; the authority assigns the execution tick. ServerDriven path; P2P uses the legacy path (see API §3.4). The server holds at most `ServerNetworkService.MaxPendingReliableCommands` (64 by default) pending per player and disconnects a peer that sends past it; a player who leaves before the match runs leaves no pending command or sequence to the next player given its id. Only an `IReliableCommand` is accepted: a peer that submits any other kind of command is disconnected, and so is one whose message is larger than `MaxPeerMessageBytes` (§9.1). The server places a player's commands so that the ones sharing a tick sort in sequence order — a command that would sort before the one placed last waits for the next tick — so they run in the order the player issued them |
| **Sync** | | |
| SyncHash | 30 | State-hash sync verification. A peer-to-peer host keeps a guest's hash only for the sender's own player, and drops one for a tick past the future window of `Command` |
| SyncHashAck | 31 | SyncHash receipt ack |
| FullState | 32 | Full state transmission. It also carries `NewestHeldTick` (appended after the original fields). A peer-to-peer host's answer to a player — late join, reconnect or resync — carries the newest tick past the host's last verified tick at which it holds the receiving player's command, or that verified tick when it holds none; an unsealed empty command does not count, since a real input of that player replaces it. A reconnect, within the session or by an app restarted to reconnect, and a resync read it: the peer, whose inputs the full state clears, goes on after that tick — it puts no input where the host already holds one and sends again what never reached the host after that tick. An app restarted to reconnect has nothing to send again: the empty commands it sends as its catch-up ends start after that tick, and never below its current tick. A spectator's answer and the corrective-reset broadcast carry `Tick - 1`, the server-driven server sends 0, and nothing reads those. After it comes `NewestReliableSequence`: in a peer-to-peer host's answer to a player, the newest sequence number of that player's reliable commands the host has taken, or -1 when it has taken none. A resync and a reconnect within the session read it (see Reliable commands around a full state, Late Join Protocol), and so does an app restarted to reconnect, which numbers its reliable commands from the one after it: the peers drop a number the app used before it restarted. Every other full state carries -1, and nothing reads it |
| FullStateRequest | 33 | Request full state. The authority answers each peer, a spectator included, at most once every 2 seconds; a P2P host also holds a guest's request while its last answer is on its way (§9.4) |
| **Connection** | | |
| Ping | 40 | Latency measurement |
| Pong | 41 | Ping response |
| Disconnect | 42 | Disconnect |
| **Handshake** | | |
| SyncRequest | 50 | Sync request, one for each of the five samples (`Sequence` 0 to 4). One with `Sequence` 6 tells the app every 2 seconds that its join is held until the match runs; the app's connect time-out then starts over (Late Join Protocol, §9.6) |
| SyncReply | 51 | Sync reply |
| SyncComplete | 52 | Sync complete |
| **Spectator** | | |
| SpectatorJoin | 60 | Spectator join request |
| SpectatorAccept | 61 | Spectator join accept |
| SpectatorInput | 62 | Verified inputs delivered to spectator |
| SpectatorLeave | 63 | Spectator leave |
| **Reconnect / Late Join** | | |
| ReconnectRequest | 70 | Reconnect request |
| ReconnectAccept | 71 | Reconnect accept. It also carries `JoinTick` (appended after the original fields): a peer-to-peer host sends the join tick of a late joiner, and `int.MinValue` for a player that joined at the start; the server-driven server sends `int.MinValue`. An app restarted to reconnect reads it (Reconnect Protocol, Cold start) |
| ReconnectReject | 72 | Reconnect reject |
| LateJoinAccept | 73 | Late-join accept. Carries the roster and, in the same order, the `PlayerConfig`s its players have sent |
| RecommendedExtraDelayUpdate | 74 | Dynamic InputDelay push (server → client) when smoothed RTT change crosses the asymmetric UP/DOWN threshold. Seed value also carried inline on SyncComplete / LateJoinAccept / ReconnectAccept |
| LateJoinNotification | 75 | Host (P2P) / server (SD) → existing peers and spectators when a late-joiner is admitted. Recipients update their player list (`OnPlayerJoined` / `PlayerCount`) so mid-match joins propagate without a poll. Forged-sender guards: P2P rejects when `IsHost` is true; SD rejects when `peerId != 0`. Idempotent — duplicate notifications for the same player are dropped against the local roster |
| ResyncFailureReport | 76 | Guest → host: a resync attempt failed. Feeds the recovery ladder's rung-3 corrective-reset attempt budget (`CorrectiveResetMaxAttempts`). A peer-to-peer host drops a report naming a player other than the sender's |
| MatchAbort | 77 | Host → guests: corrective resets are exhausted (rung 4). Broadcast when `AutoAbortOnRecoveryExhausted` is true, paired with a local `AbortReason.StateDivergence` |
| PlayerStateNotification | 78 | In-game roster change — host (P2P) → existing guests on a confirmed disconnect / reconnect / leave, so guests exclude a departed peer from the timing vote |
| PlayerJoinNotification | 79 | Pre-game (lobby) roster add — host (P2P) / server (SD) → existing peers when a player completes the normal-join handshake, so every peer's roster is consistent before StartGame |
| **Server-Driven Mode** | | |
| ClientInput | 80 | Client → server input. A player who leaves before the match runs leaves no input to the next player given its id |
| VerifiedState | 81 | Server → client verified state |
| InputAck | 82 | Server's input-receipt ack |
| ClientInputBundle | 83 | Bundled input transmission |
| PlayerBootstrapReady | 84 | Client → server: bootstrap completed (player ready) — bootstrap handshake |
| BootstrapBegin | 85 | Server → client: open bootstrap window (FirstTick, TickStartTimeMs) |
| CommandRejected | 86 | Server → client unicast on input rejection (tick, cmdTypeId, RejectionReason). Surfaces as engine `OnCommandRejected` (§2.3) on the originating client |
| PlayerLeaveNotification | 87 | Pre-game (lobby) roster removal — the counterpart of `PlayerJoinNotification` for a player leaving before StartGame (in-game leave uses `PlayerStateNotification`) |
| **Config Layer** | | |
| SimulationConfig | 90 | Simulation-parameter payload |
| PlayerConfig | 91 | Per-player config payload |
| ReactiveExtraDelayReport | 92 | Client → authority report of the client's *effective* extra delay (baseline + reactive), so the authority folds the client's reactive correction into its authoritative baseline. SD: client → server; P2P: guest → host (star topology, peerId 0) |
| **Catch-up** | | |
| CatchupComplete | 96 | Peer-to-peer, both ways. Guest → host: the guest's catch-up has ended. Carries `PlayerId` and `FirstOwnTick`, the first tick of the guest's own commands. A late joiner and an app restarted to reconnect send it as their catch-up ends; a guest that reconnects within the session sends it once the update that applied the full state has taken in the messages that came with it — or, when it asks for a fresh state then, as it applies that one — and a guest that resyncs sends it when it applies the full state. The host keeps the guest's catch-up going until it arrives (Late Join Protocol). A peer-to-peer host drops one naming another player than the sender's. Host → guest: the answer to it. `FirstOwnTick` then is the last tick the host filled for the guest, or `int.MinValue` when it filled none; the guest's own commands start at the tick after |
| **User-Defined Reservation** | | |
| UserDefined_Start | 200 | Values beyond this can be cast and used freely by sample/game code (prevents inverting Runtime enum dependency direction) |

A peer-to-peer host drops any of the fourteen types only a host sends — `SyncRequest`, `SyncComplete`, `RecommendedExtraDelayUpdate`, `GameStart`, `MatchAbort`, `PlayerJoinNotification`, `PlayerLeaveNotification`, `PlayerStateNotification`, `LateJoinNotification`, `FullState`, `ReconnectAccept`, `ReconnectReject`, `LateJoinAccept` and `SpectatorInput` — when it receives one: it came from a guest, and the guest stays connected. A guest's `SyncHash` and `ResyncFailureReport` count only for the sender's own player; one naming another player, or from a peer that is not a player, is dropped. A guest's `CatchupComplete` counts only for the sender's own player; one naming another player is dropped, and one from a peer the host runs no catch-up for changes nothing and is still answered. A guest takes a host's `CatchupComplete` only for its own player, only as the answer to the newest one it sent, and only for a tick up to `MaxRollbackTicks` + 10 past its current tick. The host logs the first drop from each peer.

### 9.3 Message Serialization

All messages use `SpanWriter/SpanReader`-based GC-free serialization.
The first byte is the `NetworkMessageType` value.

**CommandMessage** (ID=20):

```text
[byte 20] [int Tick] [int PlayerId] [int SenderTick] [int DataLength] [byte[] CommandData]
```

**SyncHashMessage** (ID=30):

```text
[byte 30] [int Tick] [long Hash] [int PlayerId]
```

**GameStartMessage** (ID=13):

Carries the SessionConfig payload + StartTime + PlayerIds together (a separated SessionConfig propagation path).

```text
[byte 13]
  [long StartTime]                    // absolute game-start time, in SharedNow
  [int  RandomSeed]
  [int  MaxPlayers]
  [int  MaxSpectators]
  [int  MinPlayers]
  [bool AllowLateJoin]
  [int  ReconnectTimeoutMs]
  [int  ReconnectMaxRetries]
  [int  LateJoinDelayTicks]
  [int  ResyncMaxRetries]
  [int  DesyncThresholdForResync]
  [int  CorrectiveResetCooldownMs]
  [int  CountdownDurationMs]
  [int  CatchupMaxTicksPerFrame]
  [int  AbortGraceMs]
  [int  EndGracePolicy]               // EndGracePolicy enum (Continue/Pause)
  [int  EndGraceMs]
  [int  ClientShutdownGraceMs]
  [int  PlayerIdCount] [int[] PlayerIds]
```

The same SessionConfig payload is also propagated via `LateJoinAcceptMessage` and `ReconnectAcceptMessage` so a joiner ends up with byte-identical session parameters regardless of the join path.

**Ping/Pong** (ID=40/41):

```text
[byte 40|41] [long Timestamp] [int Sequence]
```

### 9.4 Desync Detection

```text
Every SyncCheckInterval (20 ticks):
├─ compute local state hash (ISimulation.GetStateHash → FNV-1a 64-bit)
├─ _localHashes[tick] = hash
├─ broadcast SyncHashMessage (Unreliable)
├─ on remote-hash receipt, compare
└─ on mismatch → veto the tick as a rollback anchor; 16 ticks later, compare the tick's hashes again
   └─ still different → raise OnDesyncDetected(localHash, remoteHash)
```

**Confirming a mismatch (P2P).** A rollback that crosses a check tick runs it again and sends its hash again: a peer
that took a late input or command for a tick before the check tick sends a hash that differs from the one it sent
first, and a peer that compares the older hash with its own sees a mismatch the newer one puts right. A mismatch is
therefore held for `SyncHashMismatchConfirmTicks` (16) ticks of the local clock and compared again against the latest
hashes both sides stored for the tick; only one that still differs is reported — the `[Desync][Diag]`
classification line, `OnDesyncDetected` and the recovery ladder. Another hash for the tick that differs too starts the
16 ticks anew, as late inputs that come one by one make the peers send the tick's hash again and again; no rollback
goes back past the rollback window, so a tick that stays different is reported at most `MaxRollbackTicks` ticks, the
one-way link and 16 ticks after it was first seen. The tick is vetoed as a rollback anchor when the
mismatch is first seen, so a held mismatch never lets a later match move the anchor past it. A full state that is
applied drops the mismatches held for the state it replaces. A host that serves a player a full state for tick T,
and a guest that applies a resync for tick T, no longer compare that player's, or the host's, hashes for ticks
before T: the state replaces them.

**A guest held up past the rollback window (P2P).** A guest whose loop stands still for longer than the rollback
window — before it applies the full state of a resync, or with no full state at all — sends commands for ticks the other
peers ran on their prediction of it and can no longer roll back to. The host sends it the commands it holds there
instead, and its late reliable commands run at a later tick, in the order the guest issued them as long as that takes no
more than half of `MaxRollbackTicks` ticks. A guest held up before it applies the state of a reconnect within the
session sends no commands for such ticks: it starts after the ticks the host filled in for it, and when those run more
than `MaxRollbackTicks` + 10 ticks past its current tick it asks for a fresh state first. A guest that is sent a command
it did
not run for a tick more than `MaxRollbackTicks` behind it — one of its own ticks, or another player's — can no longer
roll back to it either, and asks for a full state at once, without waiting for a desync. The promise is
recovery: a desync can still be reported and a second resync follow. A guest whose link was lost, or whose words reach
the host later than the host's reach it, can report one before its full state comes: it ran its own commands at ticks
the host had filled in for it, which only the state puts right.

The host holds a guest's resync request while one of three things lasts, and answers it in the frame none does: its
per-peer response cooldown (`ResyncPolicy.RESYNC_RESPONSE_COOLDOWN_MS`, 2 s); its last answer still on its way, until
the guest's `CatchupComplete` for that one comes; and, for a guest that runs ahead of the host, the end of the host's
verified ticks lying where the guest may have verified past it — the guest would skip that state and stand still for
its retry timeout. The host holds the newest request of each guest. It drops it with the guest, with the
`CatchupComplete` for the last answer, and every guest's when it sends a corrective reset. So a guest whose request
timed out, after 5 s, and that asks again gets no second state behind the first: a state that takes longer than that to
arrive is still the answer. It has to arrive before the guest gives the resync up, 15 s after it first asked at the
default `ResyncMaxRetries`; over a link too slow for that no resync ends, and neither does the corrective reset that
follows, which carries a state of the same size.

The guest applies the first answer that reaches it and then, once that is applied, a later answer for a later tick too
— one to a request the host took after a corrective reset, or one of a host on an earlier version, which answers every
request. The host registered its catch-up from the tick it served then, so the guest sends its `CatchupComplete` again.
An answer it does not apply registered a catch-up as well: the guest sends a `CatchupComplete` for that one too, unless
the host has yet to answer an earlier one, and goes on with its own commands without waiting. A guest that still waits
for the state it asked for sends one for an answer it skips too, so the host answers its next request, and waits on. A
guest whose link is lost asks for none until it has the reconnect's state: the reconnect brings one, and the retries
stop meanwhile. A
state that a transport still delivers before the host has accepted the reconnect answers a request from before the
loss, and the guest does not take it. Between the two answers the guest runs on the first and, awaiting the later one,
sends empty commands only until the host's answer to its newest `CatchupComplete` names the last tick filled for it
(Late Join Protocol), so it runs no command of its own where the host ran a fill. A guest more than
`MaxRollbackTicks` + 10 ticks behind the tick the host names — its answer took longer than about the rollback window to
reach it (1.25 s at the defaults), or it was held up that long before it applied one — has the inputs of a longer time
lost. It goes on sending empty commands as it catches up with the host, for the ticks its own would reach the host too
late for: up to half of `MaxRollbackTicks` behind the newest tick of the host's it knows. Its own commands start once
its inputs go to ticks past that, 15 s after the state at most. Over a real transport that lasts about as long again as
the state took to arrive, or up to 1.6 times that: a guest whose state took 3.7 s was heard again 6 s after it. The
host verifies on meanwhile. A later answer for a tick the guest has already verified past is skipped, and the guest is
left as it was
before the answer arrived: it asks again when it next desyncs. Once no other answer is awaited it sends a
`CatchupComplete` for a skipped one too, so the host ends the catch-up it registered with it. A guest that gives up after its last retry
(`OnResyncFailed`) no longer waits for the answers it asked for, and drops one that arrives after as unexpected. A
rollback that a command the host took in the frame of the request asks for runs before the host serves the state at
its current tick, so the state served holds that command, and before it serves the end of its verified ticks when the
rollback goes back to before that end, as one for a late reliable command does. A guest that trails the others by more than 20 ticks — the
median of the ticks their commands were sent at, as the throttle reads them, plus its own one-way link to the host once
it has a round trip to the host — opens the follow window it opens after a full state, so it makes up the time it lost
while the others keep pressing inputs. Once it has that round trip — a few seconds into the match — it opens the window
for a shorter lag too: when the host's lead, read from its newest tick at the last 40 ticks the guest ran within 4
ticks of hearing it, plus its own one-way link puts it 3 ticks or more behind the host. The lead is the larger of the
mean and the median of those 40, as a command held up on its way makes the host look less far ahead than it is, never
more. That covers a short stall, a clock that runs slow, and a late joiner or an app restarted to reconnect, whose
catch-up ends about its link behind the host. An open window then follows the same reading and runs no more ticks than
the lag it read first — unless a later reading exceeds what is left of that by more than the guest's one-way link, its
loop having stood still meanwhile, and then no more than that one — so the guest ends within about 2 ticks of the host
whatever the other guests' links are, and the throttle slows such a guest only when each of its last 40 readings of the
host puts it 3 ticks or more ahead, or when the host's loop seems to stand still: the guest has run more than half of
`MaxRollbackTicks` ticks since the host's newest tick reached it, and the host is late to answer its ping as well. On a
link that loses packets often a lag of 3 ticks or more comes back at times — over a real transport 100 ms one way with
3 % loss, 15 to 20 % of the time while the guest's player presses inputs, or about half of it with another 0 to 40 ms of
jitter, and about 40 % of it while they are idle, with the jitter or without: the host's ticks come on its commands, in
order, so a lost packet holds back the later ones until it is sent again, while the round trip, measured on unreliable
pings, does not grow with it, and the guest has nothing new to read in the meantime. Commands held back for longer than
the rollback window cost the guest a full state, as it cannot roll back to them. The one-way link is half the round
trip, so a guest whose link is slower on the way from the host than to it settles further behind, and one whose link is
slower on the way to the host further ahead. A lag of about 3 ticks or less can stay, as the window opens for none it
reads as less than 3, and before the guest has the round trip one of 20 ticks or less can. With no other peer still
connected whose last tick reached it within `MaxRollbackTicks` ticks, a guest opens none on its link alone.

A guest that has run ahead of the host — the host's loop stood still, its clock is slower, or the link carried the
guest's messages slower than the host's for a while — comes back on its own. The throttle holds a peer back only while
its inputs are idle, so while a player keeps pressing the guest runs its ticks at 19/20 of the speed instead, from when
each of its last 80 readings of the host puts it 3 ticks or more ahead until it reads less than 1. It makes up a tick
every 20 ticks that way, so 10 ticks take about 7 s at the defaults, with the 2 s of the readings. A guest level with
the host is not slowed when its link gets slower or shakes: the lead is read with the longer of the smoothed round trip
and the newest one. On a link that loses packets often it can be, for a few seconds at the most, when the host's
commands come that much later than the pings for all of the 80 readings. The host is never slowed this way. A guest
that presses inputs runs on while the host's loop stands still, and takes a full state once when that lasts more than
about 1.5 s at the defaults; one whose inputs are idle waits, and takes none up to about 2 s.

The host serves the state at the end of its verified ticks. When that end lies more than half of `MaxRollbackTicks`
back, it serves the one at its current tick if it holds the commands of every other player from that end on, the
requester's own being the ones it waits for. A command of another player still on its way would change that state after
it was served, and the guest would desync again; the host then serves the end of its verified ticks however far back it
is. Either way, where the end lies that far back every peer confirms the guest's ticks from its last command up to the
host's current tick with the commands the host ran there, sealed, and the full state's `NewestHeldTick` is that
tick − 1, so the guest sends nothing below it. The
desyncs end soon after the guest is back, the peers end on one state, the quorum-miss watchdog lets the guest go, and
the guest's own commands are the ones verified.

**A resync on a long link (P2P).** The guest that resyncs comes back a link late, and its first commands after the
state reach the host late and every other guest a relay later: the host relays a command that reaches it inside its
rollback window, and the relay can reach a guest on a long link past that guest's. While the extra delay covers the
round trip they arrive in time. Where it does not — right after the round trip grows, before the host's push of the
extra delay catches up; when the smoothed round trip is past `RttSanityMaxMs` (240 ms by default), which the push
clamps it to, so the extra delay stops at 12 ticks at 25 ms; or when the round trip in ticks plus
`LateJoinDelaySafety` is cut to half of `MaxRollbackTicks` — a resync can leave the peers on different states, which
the recovery ladder does not always mend. For such links raise `RttSanityMaxMs` above the round trip and
`MaxRollbackTicks` to at least twice the round trip in ticks plus `LateJoinDelaySafety` (84 ticks for a 1 s round
trip at 25 ms); a larger window narrows the split, it does not rule it out. A peer-to-peer host logs a warning
(`Extra delay limited`) for a guest whose extra delay stops covering its round trip in either of the last two ways,
once each time it starts, and an information line when the guest's round trip and extra delay are back under nine
tenths of both limits. It warns of a connected guest three times at most; the third warning says so, and the guest's
limit is not logged again until it reconnects.

**Localizing a mismatch.** The single 64-bit value says *that* peers diverged, not *what* or *when*.
Two peer-local aids narrow it down (both configured in §2.2, both off-by-default-free):

- **`StateHashBreakdown`** — the per-component-type split of the same fold, so a mismatch names the component
  type. `LogComponentHashes` dumps `count` + `hash` per typeId in ascending order; diffing a client log against
  the server's at the suspect tick identifies the type without a debugger.
- **`StateHashRing`** — a rolling window of per-tick, per-type hashes (`DiagnosticHistoryTicks`, default 60)
  recorded as the match runs and dumped by `FlushHashHistory(logger, dumpTick)` on detection, so the **first**
  diverged tick is visible rather than the tick the check happened to notice.

Read the two **fingerprints** (§9.4.4) before either of these: a component-registry difference diverges from
tick 0, which makes every per-component number a symptom rather than a cause.

### 9.4.1 Hash Gate (post-`ApplyFullState`)

```text
ApplyFullState(tick, data, hash, ApplyReason):
├─ restore from data
├─ localHash = ISimulation.GetStateHash()
├─ compare localHash vs advertised stateHash
└─ on mismatch → raise OnHashMismatch(tick, localHash, remoteHash)
```

The hash gate fires on every `ApplyFullState` entry point (`LateJoin` / `InitialFullState` / `ResyncRequest` / `CorrectiveReset` / `Reconnect`). In P2P, `OnHashMismatch` is wired to `HandleHashMismatchForCorrectiveReset` → `TryCorrectiveReset` (host-only). In SD the event still fires, but nothing in the engine is wired to it: a client whose resync state mismatches raises `OnResyncFailed` and, with `AutoAbortOnRecoveryExhausted` on, ends its match with `AbortReason.StateDivergence`. A spectator does not go through `ApplyFullState`: on a mismatch it logs an error and raises no event.

### 9.4.2 Corrective Reset (P2P, host-only)

```text
OnHashMismatch (host) ─► HandleHashMismatchForCorrectiveReset
                          └─► TryCorrectiveReset(divergenceTick):
                                ├─ if (!IsHost) return
                                ├─ if (now - _lastCorrectiveResetMs < CorrectiveResetCooldownMs) return
                                ├─ run the rollback a command of this update has asked for, if any
                                ├─ serialize current state (cached if same tick)
                                ├─ BroadcastFullState(CurrentTick, data, hash, FullStateKind.CorrectiveReset)
                                └─ host self-apply (host does not receive its own broadcast)

ApplyFullState (ApplyReason.CorrectiveReset):
└─ on successful hash match → raise OnMatchReset(ResetReason.StateDivergence)
```

The cooldown (`CorrectiveResetCooldownMs`, default 5000ms) prevents broadcast storms under persistent divergence. Guests receive `FullStateKind.CorrectiveReset` via `OnFullStateReceived` and apply with `ApplyReason.CorrectiveReset` (retreat allowed). `OnMatchReset` only fires when the post-restore hash matches the broadcast hash — on mismatch, the mid-match desync pipeline retries.

A corrective reset keeps every peer's inputs at the reset tick and later and drops only those before it — each is the peer's own or one the host holds and relays, so the peers keep agreeing — and a catch-up or a spectator the host is already serving resumes at the reset tick. A guest that had verified the reset tick before the reset reached it — its link was lost as the host reset, for example — may have dropped the commands of that tick since, and nobody sends them again: it then asks for a full state in the update after the reset. A request it had out before the reset is not given up with it, and the guest takes the answer. No peer runs a tick before the reset again: a guest's reliable command that reaches the host after the reset, for such a tick, runs at a later tick on every peer, the guest that issued it included; one that the reset left more than `MaxRollbackTicks` ticks behind that tick asks for a full state instead of taking the command alone. Every other full state clears the receiver's input buffer, and the catch-up that follows it brings back what the host holds.

A peer that applies a full state — a corrective reset, a resync (a guest that reconnects within a session applies one), a late join or a cold reconnect — rebuilds its roster, the players whose inputs it waits for and predicts, from the state it restored: the players that have an engine-owned `SessionParticipantComponent` slot in it and that the session still lists. A join the peer had not run is then in its roster and a player that left while it was away is not. A late joiner is in no roster before its join tick, its own included, and comes in when the join runs; so is another late joiner still waiting for its join tick. The roster for the join tick itself already holds it: every peer, a spectator too, waits for and predicts its command at that tick as at any later one. This reads an `EcsSimulation`; with any other `ISimulation` the roster stays as it was. With any `ISimulation`, no peer takes a late joiner's command for a tick before its join tick, whoever sent it and whenever it arrives, and no peer waits for or predicts the late joiner at such a tick: a peer goes by the join tick once it holds the join, and the late joiner itself, until then, by its command floor. The late joiner sends nothing for a tick before its join tick — its inputs go to the join tick at the earliest, and the empty commands it sends as its catch-up ends, and those it sends when nothing was pressed, start there. A rollback restores the roster the snapshot it goes back to holds, less a player the session no longer lists: a leave is not tied to a tick, and a rollback to a tick before it does not wait for that player again. Running a join leaves out a player the session no longer lists, so a late joiner that left before its join tick stays out of every roster, in a rollback too.

A peer-to-peer guest that applies a full state mid-match — a corrective reset, or a resync, a reconnect within the session included — restarts at the state's tick while the host has moved on by the guest's link and by the frames the guest took to apply it. Its inputs would then reach the others after they had run those ticks, and the host and every other peer would roll back every frame to the end of the match. For up to 160 tick intervals after the state (4 s at the default 25 ms) the guest runs one tick more per tick interval, at most one a frame, while time sync reads it as behind: after 40 intervals it estimates its lag from the advantage samples taken since, runs half of it, clears the samples and estimates again. A round that reads it three ticks or more ahead — the least lead time sync slows a peer for — closes the window and keeps the samples, so time sync slows a guest whose inputs are idle as it would outside the window. A round that reads it less than a tick behind and less than three ahead runs nothing and only clears the samples, so the window stays open to its cap and also follows a lag that comes back within it — after a frame of several intervals, or over a link that holds the messages of several intervals and lets them go together. Once the guest has a round trip to the host, the rounds of a window together run no more ticks than the lag it first read, and one that still reads it behind after that closes the window. The window counts the frames' delta time, not their number, so it lasts as long and catches up as fast at any frame rate; a frame of several intervals still runs one extra tick. The extra tick does not go through the frame accumulator, and the window counts the time before the accumulator's clamp, so a Debug build, which clamps the accumulator, runs it as a Release build does. The host's own reset, a late join and an app restarted to reconnect open no such window — their catch-up ends with its marker and its prefill; a guest that the last two leave behind opens one for its lag, once it has a round trip to the host (*A guest held up past the rollback window*, §9.4). With that round trip a guest estimates its lag from the host alone — the host's newest tick against its own, plus its own one-way link to the host — so it makes the lag up whatever the other guests' links are. With no tick of the host's to read, one with three or more other peers still connected whose last tick reached it within `MaxRollbackTicks` ticks estimates from its own channel plus that link. Before the guest has the round trip, in a match of three or more peers the estimate takes the median of the other peers' readings, which hides a single slow link: a guest whose link is longer than the others' reads part of it as lead. Until then it stays that part behind the host — among four peers with no full state 3, 7 and 11 ticks behind on a one-way link of 8, 12 and 15 ticks, among three, after a full state or with none, 3 ticks on a link of 12 or 15. Its inputs still reach the others in time while its extra delay covers the link's round trip; with a smaller one the other peers roll back for it.

After a corrective reset a peer ignores the remote sync hashes of the ticks a hash from before the reset can be for: on the host up to the tick before the reset tick or the last tick it had sent its own input for, whichever is later, and on a guest up to the tick before the reset tick. A guest the reset moved back sends its first non-empty input for the tick after the last one it had sent an input for, a tick no peer holds an input of that guest for yet.

### 9.4.3 Chain Stall Watchdog (peer-local)

```text
Every Update():
└─ CheckChainStallTimeout():
     ├─ if (Phase != Playing || engine ended) return
     ├─ lag = CurrentTick - LastVerifiedTick
     ├─ threshold = max(SessionConfig.ReconnectTimeoutMs / TickIntervalMs + 100, SessionConfig.MinStallAbortTicks)
     ├─ if (lag < threshold) return
     └─ AbortMatch(AbortReason.ChainStallTimeout) → state = Aborted, OnMatchAborted raised
```

Both host and guest peers run the watchdog locally — either can self-abort when its verified chain stalls past the threshold. Distinct from `Finished` so abort-handling UI (replay save / score aggregation) can branch via `KlothoStateExtensions.IsEnded()`.

### 9.4.4 Setup Fingerprints (pre-first-tick build check)

The desync pipeline above catches divergence *after* it happens. Two fingerprints catch the most common cause
*before* the first tick, on the one pre-game message every peer sends.

| Fingerprint | Folds | Severity |
| ---- | ---- | ---- |
| **Layout** | `maxEntities`, the sorted registered typeId set, type names, per-type slot capacity (`MaxCount`) and per-type `CleanupMode` | **Fatal.** The registered type set is state-hash input, so the peers would diverge from tick 0 |
| **Environment** | static colliders XOR navmesh XOR the game's own slot (`IGameFingerprintSource`); registry deliberately excluded so the two halves stay orthogonal | **Warning.** Outside the state hash, and runtime rebakes move it legitimately — compared only before the match runs |

```text
PlayerReady (own fields + LayoutFingerprint + EnvironmentFingerprint)
└─ receiver: KlothoEngine.CheckReadyFingerprints(playerId, remoteLayout, remoteEnv, compareEnvironment)
     └─ ReadyFingerprintVerdict.LayoutMismatch and !AllowLayoutMismatch:
          ├─ transport control (dedicated server / P2P host) → disconnect with
          │                                                    JoinFailReason.LayoutMismatch (wire code 12)
          └─ no transport control (guest / spectator)        → AbortMatch(AbortReason.LayoutMismatch)
```

- `0` is the "not provided" sentinel on both fields, and a difference counts only when **both** sides supplied
  a value — so an unwired or older peer is never refused on this path.
- The **server-driven client compares nothing**: the server relays other clients' readies, so this client holds
  *their* fingerprints and never the server's (the server has no local player and sends no ready). Comparing
  client-to-client would either stay silent when both differ from the server but agree with each other, or make
  both report without either knowing which matches the authority. The server is the judge; the client learns its
  verdict from the reject reason or the initial FullState comparison.
- A **spectator** sends no ready but receives every player's, so it gets the layout check for free.
- The refusal message names both sanctioned fixes: load the same assembly set on both sides (the usual cause is
  an Editor session registering Editor-only test-assembly components against a player / server build), or prune
  the difference via `SetRuntimePrunedComponentTypeIds` — an **authority-side** action, since the prune set is
  host/server authoritative. When the type *counts* agree the difference is component metadata rather than the
  type set, and the message says so by printing `cleanup=` next to `types=`.
- `KlothoSessionSetup.AllowLayoutMismatch` / `SpectatorSessionSetup.AllowLayoutMismatch` (default `false`)
  downgrade the refusal to a log for development. Deliberately on the setup and not in `ISimulationConfig`: a
  guest runs the config it received over the wire, so a config-borne flag would read its default on exactly the
  peer that needs it off.
- The combined value the FullState path has always carried is still `layout ^ environment`, bit for bit, with the
  `0 → 1` sentinel normalization in exactly one place — splitting the fold changed no wire value.

### 9.5 IKlothoNetworkService Events

| Event | Signature | Description |
| ---- | ---- | ---- |
| OnGameStart | `Action` | Game start |
| OnCountdownStarted | `Action<long>` | Countdown started (startTime) |
| OnPlayerJoined | `Action<IPlayerInfo>` | Player joined |
| OnPlayerLeft | `Action<IPlayerInfo>` | Player left |
| OnCommandReceived | `Action<ICommand>` | Command received |
| OnDesyncDetected | `Action<int, int, long, long>` | Desync detected (playerId, tick, localHash, remoteHash) |
| OnFrameAdvantageReceived | `Action<int, int>` | Remote frame-advantage received (peerId, advantageTicks) |
| OnLocalPlayerIdAssigned | `Action<int>` | Local player ID assignment completed |
| OnFullStateRequested | `Action<int, int>` | Full-state request received (peerId, requestTick) |
| OnFullStateReceived | `Action<int, byte[], long, FullStateKind>` | Full state received (tick, data, hash, kind). `kind` distinguishes `Unicast` (resync / late-join reply), `CorrectiveReset` (P2P host-broadcast on hash divergence), `InitialState` (the authority's tick-0 bootstrap broadcast — SD server or P2P host). A peer that was present at game start built the identical tick-0 state itself and drops the `InitialState` copy quietly, without counting it as an anomaly; the two hashes are compared on the way past, and a mismatch is reported as an error because it means the peers diverged before the first tick. Late joiners, which need the payload, are unaffected |
| OnPlayerDisconnected | `Action<IPlayerInfo>` | Player disconnected (awaiting reconnect) |
| OnPlayerReconnected | `Action<IPlayerInfo>` | Player reconnected (Host) |
| OnReconnecting | `Action` | Reconnect in progress (Guest) |
| OnReconnectFailed | `Action<byte>` | Reconnect failed (Guest). Raised once for each reconnect that fails. Peer-to-peer it is also raised, without `OnReconnecting` before it, in an app whose place the host has given up (`TimedOut`) or given to another app (`AlreadyConnected`) while its link was up (Reconnect Protocol, §9.6). The byte is a `ReconnectRejectReason` value (`InvalidMagic`, `InvalidPlayer`, `TimedOut`, `AlreadyConnected`, `DeviceMismatch`, `TransportStartFailed`, `MaxRetries`, `Unknown`). Use `ReconnectRejectReason.ToName(reason)` for a symbolic name, `ReconnectRejectReason.RequiresUserChoice(reason)` to detect `AlreadyConnected`. Cold-start paths surface the same reason via `ReconnectFailedException.Reason` |
| OnReconnected | `Action` | Reconnect completed (Guest). Peer-to-peer: a command sent from it is dropped unless it is a system command (Late Join Protocol, §9.6) |
| OnLateJoinPlayerAdded | `Action<int, int>` | Late-join player added (playerId, joinTick) |
| OnPhaseChanged | `Action<SessionPhase>` | Session phase transitioned (`Lobby → Syncing → Synchronized → Countdown → Playing → Disconnected`). A peer-to-peer host, and an app that joins before the start, begin at `Synchronized`; the host is at `Syncing` while another player connects, and at `Synchronized` again once one has joined or left. An app that joins during the countdown or the match, or is restarted to reconnect, begins at `Playing`. Surfaced to the game as `IKlothoSessionObserver.OnPhaseChanged` so game code does not poll the service each frame |
| OnPlayerCountChanged | `Action<int>` | Active player count changed (joins, leaves, late-joins). Surfaced to the game as `IKlothoSessionObserver.OnPlayerCountChanged`. `ISpectatorService.OnPlayerCountChanged` is the parallel surface for spectator sessions; the session forwards either source to the same observer callback |
| OnAllPlayersReadyChanged | `Action<bool>` | All-players-ready gate flipped (true when every active player has ready-signaled; false on subsequent join). It is not the start itself: a peer-to-peer host first waits for a player who is still connecting, up to 10 s from when that player connected and never past 10 s after everyone in the room is ready, unless the room is full. A player who is not in by then comes in as a late joiner, where `AllowLateJoin` is on. Surfaced to the game as `IKlothoSessionObserver.OnAllPlayersReadyChanged` |

`IPlayerInfo` (the argument to the player events above) exposes `PlayerId`, `DisplayName`, `Account`, `IsReady`, `Ping`, `ConnectionState`. `DisplayName` / `Account` are the authoritative identity — see Player Identity Handoff (§9.6).

### 9.6 Extended Network Subsystems

#### Spectator System

A spectator receives only verified state without input and reproduces the simulation without synchronization.

```
SpectatorJoin(60) ──► host
host ──► SpectatorAccept(61) [SimulationConfig + SessionConfig + SpectatorStartInfo (FullState + startTick + tickInterval)]
Every SPECTATOR_INPUT_INTERVAL ticks:
  host ──► SpectatorInput(62) [startTick, tickCount, verified input batch]
```

- `ISpectatorService / SpectatorService` — manages spectator-side connection and input receipt
- `SpectatorService.OnSimulationConfigReceived` / `OnSessionConfigReceived` — fired on Accept receipt. The spectator client creates Engine/Simulation with the server-authoritative values only after both events arrive (deferred-Engine-creation pattern).
- `SpectatorService.SetEngine(engine)` — deferred-Engine injection API used in the pattern above
- `engine.StartSpectator(SpectatorStartInfo)` — start the engine in spectator mode
- `engine.IsSpectatorMode` — whether spectator mode is active. A spectator sends no input. It predicts up to 4 ticks past the last tick confirmed to it, and rolls back over them when the next ticks are confirmed. The ticks confirmed past the ones it had run follow in the same frame and run as any verified tick does: their events are told once, and `OnTickExecuted` is raised for each.
- Capacity gate — spectator admission is bounded by `SessionConfig.MaxSpectators`, exposed at the network layer as `ServerNetworkService.MaxSpectatorsPerRoom`. The transport listen capacity is `MaxPlayersPerRoom + MaxSpectatorsPerRoom`, and `RoomRouter` keeps the player capacity gate independent of the spectator slots. A spectator past it is disconnected with `JoinFailReason.RoomFull`. A peer-to-peer host counts its spectators against the session config, and `StartHostAndListen` opens the transport for `MaxPlayers + MaxSpectators` connections; a game that calls `Listen` itself passes the sum.
- Ticks the host changes (peer-to-peer) — while the host does not hear a guest it verifies ticks with empty commands for that guest, and sends them to the spectators. A real command of the guest that arrives within the rollback window takes the place of the empty one on the host and the guests, and the host resends the spectators the ticks from there at once. A spectator replaces the empty commands it holds and, when the host's verified tick next rises, runs again from the first tick that changed: up to `MaxRollbackTicks` + 4 ticks in one frame, where a player rolls back up to `MaxRollbackTicks`. A spectator session keeps the snapshots and events of four more ticks than a player's for this. The events of the ticks it runs again follow the rules of any rollback: a Synced event of a tick whose Synced events were already dispatched is reported through `OnSyncedEventDivergence`, so a spectator that listens only to `OnSyncedEvent` misses it.
- Players that join while the match runs — a spectator runs a player's join at its tick as the players do: the player gets its participant slot, and the game's `OnPlayerJoinedWorld` is called. A spectator has no network service, so `GetPlayerEntitlement` answers there with the data the join carries. `RegisterSystems` and `OnFullStateApplied` are the only other `ISimulationCallbacks` methods called on a spectator: it starts from the host's state and sends no input.
- State a spectator starts from (peer-to-peer) — the state at the end of the host's verified ticks or, when the host holds an empty command within the rollback window that a late real one can still replace, the state at the first tick with one. The spectator runs the ticks from there as it starts, up to about `MaxRollbackTicks` of them. An idle player's empty commands count, and so do those the host fills in for a player that left. When the simulation holds no state for that tick, the spectator gets the state a player that asks for a resync gets.
- What follows a full state — a spectator finishes the state it starts from, and each one the host sends it later, as a player does: `OnMatchEnded` is raised once if the match has ended in it, the navmesh is matched to its buildings, and `OnFullStateApplied` is called. No `IViewCallbacks` method is called on a spectator. A peer-to-peer spectator that joins within about the rollback window after a building was placed can still log a static environment mismatch once: the host sends the fingerprint of its current navmesh with a state from before the building. The match is not affected.
- Batch order (peer-to-peer) — the same `SpectatorInput` batch also carries the catch-up of a late joiner, a reconnected player and a resynced player. Within a tick the host writes each player's reliable commands in sequence order, because a receiver drops a reliable command whose sequence number is not above the last one it took from that player. A player the batch catches up takes such a command all the same unless its input buffer holds it or has discarded its tick: a later command of the same player, relayed to it or its own, may have reached the buffer before the batch. The receiver sorts the tick's commands again before running them, so the order they run in is unchanged. A player the batch catches up verifies a tick only once it has taken every command the batch holds for it, so the tick's Synced events are those of a run with its reliable commands and joins.
- Catch-up range (peer-to-peer) — a peer that takes a full state holds none of the commands the host has already sent out for the ticks after it. A resynced player gets every tick the host holds a command for, verified or not, in one batch right behind the full state, and then the verified ticks up to the host's own input lead. A reconnected player and a late joiner get verified ticks only, through the newest tick the host held a command for when it served the full state — and never short of the join tick for a late joiner. Right behind the full state the host also sends these two, one by one, the system commands it holds from the tick of its own last slot on: the peer can verify those ticks from the slots sent to it, before a batch brings the commands. A player that resyncs while the host is still catching it up gets what these two get instead: verified ticks, with those commands ahead of them.
- System command tick (peer-to-peer) — a peer verifies a tick once it holds every player's slot there, and a system command has no slot. So a peer places its own system command on a tick after the last one it has filled its slot at, and the host places a late joiner's join after its own last slot. The command then goes out before the slot of the same sender for its tick, and on the ordered channel every peer holds it when it verifies the tick.

#### Reconnect Protocol

A player disconnected during Playing can reconnect.

```
Guest ──► ReconnectRequest(70) [SessionMagic, PlayerId, DeviceId, ReconnectToken]
Host  ──► ReconnectAccept(71) + FullState
       or ReconnectReject(72) (timeout / session expired)
```

While awaiting reconnect, the host fills that player's input with empty commands (`OnDisconnectedInputNeeded`). A peer-to-peer host also fills, in the frame it learns of the drop, the player's slots still empty below its current tick — commands sent before the link failed for ticks the host had passed on a prediction of the player — and seals them, so a late arrival does not replace one on a single peer. No peer knew of the drop before that frame, so each ran those slots on its prediction of the player; the host fills them with that prediction — the player's last continuous command with its one-shot parts cleared, up to `MaxRollbackTicks` + 1 ticks past it, then the empty command — and a fill past a peer's rollback window changes no tick that peer ran. Guests are told of the drop after that fill, so a guest holds the player's commands for those slots before it predicts the player with the empty command. A late joiner is filled from its join tick on.

- Reconnect token — the authority (the server-driven server or the peer-to-peer host) gives each player a random 64-bit token when the player joins, in `SyncComplete` (52) or `LateJoinAccept` (73), and sends it only to that player's connection; no roster, notification or relay carries it. The token stays the same for the rest of the match, across reconnects, and is dropped when the room closes. A player id given again before the match gets a new token.
- Checks, in order — the session magic (`InvalidMagic`), the named player's token, the disconnected slot, the reconnect window (`TimedOut`) and a bound device id (`DeviceMismatch`). A request without the named player's token is refused as `InvalidPlayer` whatever state that player is in, and changes nothing. The authority logs one warning for it, without the token value. A request past the window, refused as `TimedOut`, leaves the player to the authority's timeout check: the player leaves the room in that frame (`Left`), as a disconnected player past the window does when no request comes.
- Cold start — `PersistedReconnectCredentials.ReconnectToken` carries the token and `KlothoConnection.Reconnect` presents it. `ConnectionResult.ReconnectToken` holds it after a join, a late join or a reconnect. A late joiner's app restarted to reconnect takes its join tick from the accept (`ReconnectPayload.JoinTick`, peer-to-peer) and holds it as the late join does: as its command floor and as its own join tick, so before its join tick it sends nothing and takes none of its own commands.
- Waiting for the drop (peer-to-peer) — a guest can lose its link and ask again before the host has noticed. While the match runs, a request with the token of a player the host still counts as connected waits, and the host checks it again each frame. It is accepted once the host counts the player as disconnected, which the quorum-miss watchdog, the limit on stand-ins or the transport tells it, and dropped if its own connection closes first. It is refused as `InvalidPlayer` once a command of the player arrives more than a second after the request: up to then one can have been on its way when the link failed, and after that the player has its link and the request is another instance's. One request waits for a player: a later one, as from an app that started again, takes its place, and the connection of the earlier one is refused as `AlreadyConnected`. A command that arrives on a waiting connection is ignored. A server-driven server refuses such a request at once.
- Waiting for the fill (peer-to-peer) — a request that passes the checks before the host has filled the player's input even once, because the drop and the request reached the host in the same poll, waits until it has. The fill seals the slots the old link left empty, and the request is checked again before it is served: a request whose connection closed meanwhile is dropped, and one past the window is refused. The full state then carries the state those slots give.
- Waiting for the state — the authority sends the accept and the full state together, on one reliable ordered link, so a guest that has the accept waits until the state arrives, however long the link takes to carry it, and does not ask again.
- Losing the connection during a reconnect — a connection that is refused, as a full host refuses one while it still counts the lost link, and a link that closes before the answer or the state has come, are tried again, whatever the reason: the guest connects and asks anew. `ReconnectMaxRetries` counts the requests that get no answer on an open link, not the links that close. `Phase` stays `Playing` until the reconnect fails, and `ReconnectTimeoutMs` ends the reconnect as a whole (`TimedOut`).
- The end of a reconnect — a reconnect that has failed is over: a link that comes up afterwards sends nothing, and stays open until the game disconnects the transport, and a rejection that comes afterwards is not reported. The game can call `JoinRoom` and join again. `LeaveRoom` during a reconnect ends it without a failure and closes the connection, so that the authority does not take the player back. A `KlothoConnection` that is disposed or times out before it is done, in a join as in a reconnect, closes its connection too. On Unity, `StartHostAndListen` cancels a join or a reconnect of its flow that is still in flight, as the room takes the transport. The Godot helpers do not register theirs with the flow, so `StartHostAndListen` and `CancelConnect` leave it running there. One that times out after its transport became a room's, through `StartHostAndListen` or the game's own `Listen`, leaves the room open.
- Losing the place while the link is up (peer-to-peer) — a host that removes a player whose app still has its link, or takes in another app that asks with the player's token, closes that link with 128 + a `ReconnectRejectReason` in the disconnect packet. The app does not reconnect: its `Phase` goes to `Disconnected`, and right after that `OnReconnectFailed` comes, with `TimedOut` or `AlreadyConnected`. An app that stops its session at the phase does not get the event. One that makes its session after the cut gets both at its first `Update`, and one that is still in its handshake gets the failure of that: `ReconnectFailedException` with the reason, or `HostClosed` for a join. The stored credentials are cleared with `TimedOut` and stay with `AlreadyConnected`, as the other app may have stored them. Once the match has ended the host closes the link without a reason; the app then gets the phase alone, as when a host closes the link for any other reason.
- Messages before the session — `KlothoConnection` hands its `ConnectionResult` over as it completes, and the game may create the session later. The result keeps a copy of every message that arrives until then, and the session's service handles them, in order, ahead of its first `Update`'s poll and ahead of any newer message. A `Ping` is not kept: answered late, it would read as a long round trip. The result drops what it holds when the link is lost or the transport connects again. A link lost before the session is made is handled at its first `Update`, as a loss after that is.
- After the full state (peer-to-peer) — the reconnected guest starts from the state's tick, behind the host, and runs one tick more per tick interval for a while after it, until it reads as level with the host (see the full-state paragraphs in Corrective Reset, §9.4.2).

#### Late Join Protocol

When `AllowLateJoin = true`, a player can join an in-progress game. So can one who connects during the countdown, and one whose handshake is not over when the countdown begins. With `AllowLateJoin = false` each of them is refused with `LateJoinDisabled`, or with `RoomFull` by a dedicated server whose room is full.

```
Guest ──► JoinRoom(10) → after handshake completes
Host  ──► FullState(32) + the command stream so far   (once the match runs)
Guest: enters CatchingUp state, catches up at up to CatchupMaxTicksPerFrame ticks/frame
On catchup completion → OnCatchupComplete
Guest ──► CatchupComplete(96) [PlayerId, FirstOwnTick]   (peer-to-peer)
Host  ──► CatchupComplete(96) [PlayerId, last tick filled] → the guest's own commands start at the tick after
→ IViewCallbacks.OnLateJoinActivated   (server-driven: once the lead that follows the catchup has run)
```

- Joining before the match runs — there is no world to send before the match has built it, so the host or server holds a join whose handshake ends earlier: a host until its countdown is over, a server until the players of the start have acknowledged the first state too, or the wait for that, one second, is over. It then sends the app one more notice, and lets it in as the app answers, so an app that is gone by then takes no place; a host also waits until every guest that was there for the start has started, for a second at most. The player is not in the world the match begins with: when others leave during the countdown, the match begins with those who are left, even if they are fewer than `MinPlayers` or only one, and on a server even with nobody, so a rule that ends the match when one player is left has to wait until a second one has come in. The identity validator is asked before the hold. A server holds a player whose identity check ended later than its handshake in the same way, in the running match too. A held player counts toward the capacity of the room but is in no roster, and the others hear of it as the join completes. The app is told every 2 seconds that it is held (`SyncRequest`), and its connect time-out then starts over; an app of an earlier version does not start it over, and none is told anything while the host's or server's `OnInitializeWorld` or `OnGameStart` runs. A guest starts the match when the host's first state arrives, if its own clock has not started it yet.
- Catch-up end (peer-to-peer) — the host keeps a guest's catch-up going, sending it verified inputs and standing in for it with empty commands, until both the catch-up's end tick has gone out and the guest's `CatchupComplete` has arrived. A guest whose loop stopped after it took the full state thus finds the inputs the host verified meanwhile when it runs again, and catches up on them. The guest ends its catch-up when it is within 4 ticks of the newest tick it holds verified inputs for, or when that gap has not reached a new low for 3 frames in a row: a catch-up that cannot outrun the host (`CatchupMaxTicksPerFrame` 1) ends there with the lag it has. A late joiner and an app restarted to reconnect send `CatchupComplete` as their catch-up ends; a guest that reconnects within the session sends it once the update that applied the full state has taken in the messages that came with it — or, when it asks for a fresh state then, as it applies that one — and a guest that resyncs sends it when it applies the full state. The host stands in for a guest that resyncs below its join tick only: the guest sends its own commands from there. A guest that asks for a fresh state before its catch-up has ended has sent none, and is stood in for as before. Once the guest's `CatchupComplete` arrives the host stops standing in for it, also when the catch-up's end tick — the newest tick the host held a command for, another player's far ahead included — lies further on. A late joiner or a reconnecting guest that sends neither one nor a command of its own is presumed dropped 5 seconds after its join tick (the limit on stand-ins; `QuorumMissDropTicks`) and leaves `ReconnectTimeoutMs` later; an app whose link is still up is told so (Losing the place while the link is up, Reconnect Protocol). That time runs from then even when its link closes later, so `OnPlayerLeft` can follow `OnPlayerDisconnected` within seconds. One that resyncs is left to the quorum-miss watchdog. With `UsePrediction` off neither acts. A guest of a build without it that plays is caught up until its link drops.
- End of the stand-ins (peer-to-peer) — the host answers each `CatchupComplete` with the last tick it filled for the guest, on every path: the stand-ins, and the fills for a player gone or presumed dropped. A guest held presumed dropped, by the quorum-miss watchdog or by the limit on stand-ins, is let go first. From the marker on until that answer the guest fills its own slots with empty commands as far as its input delay and extra delay reach. `InputCommand` drops the game's inputs meanwhile, as it does before the marker while the guest catches up, awaits a full state it asked for or has lost its link — the command goes back to the pool and is not sent — while system commands go out as always, reliable ones too unless the guest holds them (below); they hold no slot, so the guest's empty command goes to their tick too. Once the answer is in, the guest fills its slots up to the last tick filled, and up to the newest one it had sent, and its own commands start at the tick after: no stand-in meets a command of the guest's own, and no peer rolls back below a tick it has verified for one. So a guest's inputs are lost for about one round trip after a late join, a reconnect or a resync, and for longer after a full state that leaves it far behind the host. A late joiner's `OnLateJoinActivated` comes once that wait has ended, on a live link: a command sent there runs on every peer, while one sent earlier, during the catch-up or from `OnCatchupComplete` on, is dropped unless it is a system command. Until the clock reaches the first slot after the guest's fills, about 0.2 seconds at the defaults, every command the game gives goes to that slot, which takes the first and drops the others: one given once in that time can be lost to those the game sends from `OnPollInput`. With several markers out, only the answer to the newest counts. A guest gives up waiting after 2.5 seconds, not counting the time in which it awaits the answer to a resync request or catches up with an answer more than `MaxRollbackTicks` + 10 ticks ahead of it, and after 15 seconds in all; a frame counts for one tick interval at most, so a hitch does not use up the wait. Its own commands then start after its empty ones; so does a guest of a host that sends no answer, a build without it, and a guest that drops the answer for lying more than `MaxRollbackTicks` + 10 ticks ahead of the newest tick of the host's it knows — the newest at which it holds another player's command, or its own current tick. Behind an answer that far ahead of its own current tick only, it takes the answer and goes on filling its slots, up to half of `MaxRollbackTicks` behind that newest tick, until its own commands would go past there (*A guest held up past the rollback window*, §9.4). After the answer a guest that stays silent is taken by the watchdog anew, and the fills that follow are not covered by it.
- Reliable commands around a full state (peer-to-peer) — a guest holds its own reliable commands, neither running nor sending them, from when it asks for a resync or loses its link until it goes on from the state it applied, right after its `CatchupComplete`. A late joiner and an app restarted to reconnect hold theirs from the state they come in with until their catch-up has ended, again right after their `CatchupComplete`. One the game issues meanwhile goes out then, for the target tick of that moment. As the guest applies the state it also takes back the reliable commands of its own its input buffer holds: those up to the state's `NewestReliableSequence` the host has taken — the state holds their effect, or the catch-up that follows brings them — so the guest drops its copies, and the later ones never reached the host, so the guest sends them again, in sequence order, under their first sequence numbers. Each command then runs once on every peer, at one tick, which can be a later one than the guest had run it at before the state. While a second answer to the resync may still come, the guest holds them on: the host leaves out of that state what reaches it after it served it. That lasts until the answer arrives, and 2.5 seconds after the state applied at most; a frame counts for one tick interval at most. A guest that applied a state more than half of `MaxRollbackTicks` behind the newest tick of the host's it knows holds them on as well, until it has the host's answer to its `CatchupComplete` or is no longer that far behind, for the same 2.5 seconds at most: the host would run them at a later tick than the guest. That is waited for once: a later resync does not hold them for an answer that did not come in that time, as the host answers the requests that reach it before the guest has its answer with one state. A guest a corrective reset reaches sends what it holds at once, or, when an answer it asked for may still come, as it does after a state. One that gives the resync up (`OnResyncFailed`) holds it on for the host's corrective reset, or for the state of its next resync, 5 seconds at most. A command is lost when the full state comes after the guest has dropped it from its input buffer, `MaxRollbackTicks` + 10 ticks behind its current tick, and the host never took it: a guest whose loop stopped for longer than about the rollback window, and two guests that take a full state at once with one of them held up that long, can still lose one, or desync and resync again.
- First own tick — `FirstOwnTick` is the latest of the guest's current tick, its join tick, and the tick after the newest of its own slots it holds from the host's catch-up. The empty commands it sends as its catch-up ends start there; when its held slots moved it past its current tick and join tick, they run on for its input delay and extra delay from there. A guest that reconnects within the session takes the latest of its current tick, the tick after the newest of its own slots it holds from the catch-up that came with the full state, and the tick after the last of its own slots it filled; when those held slots reach its join tick (its current tick plus its input delay and extra delay), the same run of empty commands follows. The host stops standing in for the guest when the marker arrives; a command that reaches it before the marker — one in flight before a resync, or one a guest of an earlier version sent while it caught up — leaves the stand-in on. From the marker on, the quorum-miss watchdog takes the guest as any other player (`QuorumMissDropTicks`): no peer fills the ticks below `FirstOwnTick`, so a guest that names a tick past the ones it sends commands for is presumed dropped once silent, and the other peers keep verifying. A guest that names a far `FirstOwnTick` and still sends commands for other ticks within the watchdog's silence, a guest that leaves out a single tick, and any guest with the watchdog disabled stop every peer's verified ticks until the chain-stall watchdog ends the match (`MinStallAbortTicks`). The stand-ins it sends after the catch-up batch never reach the guest, so before the host's answer the guest's empty commands also run up to the newest tick at which it holds another player's command plus a margin — 6 ticks after a late join or for an app restarted to reconnect, 2 after a reconnect within the session. Only commands that leave that end within `MaxRollbackTicks` + 10 ticks of the guest's current tick count — for each other player, the newest tick it holds one at up to there — so a command further ahead does not move it. While the extra delay covers the round trip, the host's stand-ins lie below that tick. A guest that reconnects within the session with no empty command to send sends its own commands from its current tick. One whose `FirstOwnTick` would lie more than `MaxRollbackTicks` + 10 ticks ahead of its current tick, as when its app stood still for about 1.6 s or more at the defaults, sends no `CatchupComplete`: it asks the host for a fresh full state and runs no tick until it has applied that one. A reliable command the game issues meanwhile is held until then (above); any other is dropped. The host goes on standing in for it until the `CatchupComplete` it sends then arrives.
- Stand-ins start at the join tick — the host stands in for a late joiner from its join tick on, also when the late joiner reconnects within the session before it.

#### Server-Driven Mode

Under `NetworkMode.ServerDriven`, the server holds input authority.

```
Client ──► ClientInput(80) / ClientInputBundle(83)
Server ──► InputAck(82) + VerifiedState(81) [confirmed state/hash included]
```

- `ServerNetworkService` — server side: input collection, frame verification, state broadcast
- `ServerDrivenClientService` — client side: input transmission, server-state receipt
- `Room / RoomManager / RoomRouter` — multi-room: a single server managing multiple independent game sessions

#### Dynamic InputDelay (client-reactive policy)

Non-host sessions attach `DynamicInputDelayPolicy` automatically. It escalates `engine.RecommendedExtraDelay`
when the authoritative push (`RecommendedExtraDelayUpdate`, 74) has not yet caught up with what the client is
actually experiencing. Thresholds are server-authoritative (§2.2). On a host — a peer-to-peer host or a
server-driven server, an engine that became the host after the policy attached included — it escalates nothing.

| Trigger | Signal | Notes |
| ---- | ---- | ---- |
| **A — PastTick reject window** | non-spawn `CommandRejected(PastTick)` count within `ReactiveWindowTicks` crosses `ReactiveEscalateThreshold` | SD only — a P2P guest receives no `CommandRejected` |
| **B — rollback burst** | rollback count within `RollbackWindowTicks` reaches `RollbackBurstCount` | the primary trigger for P2P guests |

- Escalation calls `engine.EscalateExtraDelay(ReactiveStep, ReactiveMax)`; `ReactiveMax` is clamped at
  `SimulationConfig.Validate()` to `MaxRollbackTicks / 2`.
- **Grace gate**: both triggers ignore events within `ServerPushGraceTicks` of the last authoritative push
  (tracked via `OnExtraDelayChanged`), so the reactive path never double-counts against it.
- **Cooldown / de-escalation**: rollback-triggered escalations are spaced by `ReactiveEscalateCooldownTicks`,
  and the reactive component walks back down after `ReactiveDeEscalateStableTicks` of quiet.
- The client reports its **effective** delay (baseline + reactive) back with `ReactiveExtraDelayReport` (92) so
  the authority folds the correction into its own baseline instead of fighting it. A peer-to-peer host uses a
  guest's report that rises at once; the value it uses for that guest falls to a lower report once 80 host ticks
  have passed since that value last changed, so at most once in 80 host ticks. A peer-to-peer host and a
  server-driven server log a report only when the value they use changes. A value no report has renewed for
  `ReactiveDeEscalateStableTicks` steps down by `ReactiveStep`, down to 0, so a delay a push raised comes down
  once the round trip no longer asks for it, even while the clients report back the delay they were pushed. When a
  client's first raise after a step down comes within 400 ticks of it, the interval to its next step doubles, up to
  eight times `ReactiveDeEscalateStableTicks`; a first raise later than that puts it back. A raise is a report
  above the delay last pushed to that client as well, so a client reporting back the delay it was pushed raises
  nothing.
- Games normally do not subscribe to `OnCommandRejected` / `OnRollbackExecuted` for delay control — only for
  game-specific responses such as shaping a spawn-command retry.
- Smoothing input for the authoritative push side: `PlayerRttSmoother` (a 5-sample sliding median per player,
  ≈5 s) feeds the asymmetric UP/DOWN threshold decision, rate-limited per peer. A peer-to-peer host and a
  server-driven server take a client's pong once, for one of the last eight pings they sent and not for one older
  than a ping that client answered, and only when it echoes the random nonce that ping carried as its timestamp.
  They measure the round trip from when they sent the ping, not from the timestamp the pong echoes. A peer-to-peer
  guest pings the host as well and takes the host's pongs the same way; half its round trip to the host in ticks,
  rounded down, and one more is its one-way link, which its follow window and far-behind reading use. That round trip
  is the smoothed one, or the newest sample when it is shorter, so a link that got faster is not read as long as it was,
  and a guest that reconnects within the session measures it anew. It does not ping while it reconnects within the
  session: the host takes only its reconnect request as the first message on the reconnected link.

#### Player Identity Handoff

Carries a lobby-issued credential into the session, validates it at the trust boundary, and propagates the authoritative identity to every peer. Fully **opt-in**: with no provider/validator configured the path is inert and behavior is unchanged (no-lobby / LAN / prototype). The core only **carries, hooks, and propagates** — ticket signing, lobby redeem, and crypto live in the Game Service Layer (reference implementations under `Samples/IdentityP2pRef` / `Samples/IdentitySdRef`), per the layer separation (§Network Layer Separation).

Identity surface on `IPlayerInfo`: `Account` (stable id, invariant across sessions) and `DisplayName` (authoritative display name) — both default to `""` when no lobby is present, and are distinct from `DeviceId` (reconnect fingerprint; never interchanged).

**Carriage** — `PlayerJoinMessage` (14):
- `Ticket` — opaque base64url credential (the core never parses it), presented to the host (P2P) / server (SD).
- `ClaimedDisplayName` — unverified client-claimed nickname; adopted **only when no validator is present** (LAN/dev). A validator always ignores it (spoof-proof); `Account` is never claimable.

**Validation hook** — `IPlayerIdentityValidator.BeginValidate(in IdentityValidationRequest)` is invoked at `CompletePeerSync`, **before** slot reservation (a reject consumes no slot). It returns an `IIdentityValidation` handle the core polls per tick (`IsComplete` → `Outcome`), so an online redeem runs off the network loop without blocking it.

- **SD (online)** — local first-pass (signature + expiry) rejects obvious forgeries, then a lobby `redeem` round-trip is the authority (nonce consume, real-time ban, match binding).
- **P2P (offline)** — the host verifies the lobby signature + expiry + `sessionId` + a session-scoped nonce; guests trust the host's verdict (**semi-trust**: the host is the single verifier and the original ticket is not propagated).
- **Host self** — the host validates its own ticket; a host-self reject downgrades to the `"Host"` fallback (the host cannot kick itself).

`IdentityValidationOutcome.Accept(account, displayName)` overlays the authoritative identity; `Reject(wireCode)` sends `JoinReject` then disconnects.

**Reject reason codes** — the disconnect-payload **wire byte** and the client-local `JoinFailReason` enum are **distinct numbering schemes**, mapped by `JoinFailReason.FromJoinReject`:

| Meaning | Wire byte | `JoinFailReason` enum |
| ---- | ---- | ---- |
| (room reasons) | 1~5 | 7~11 |
| IdentityInvalid (bad signature / format / empty-or-oversize account) | 6 | 12 |
| IdentityExpired | 7 | 13 |
| IdentitySessionMismatch (cross-match / wrong room) | 8 | 14 |
| IdentityRejected (redeem deny / ban / consumed nonce) | 9 | 15 |
| IdentityRequired (validator present, no ticket) | 10 | 16 |
| IdentityValidationFailed (transport fault / redeem timeout / the validator threw on a P2P host, or a handle that a server waited for threw) | 11 | 17 |
| unmapped | 0 / other | Unknown |

A byte above 128 is no join reject: it is 128 + a `ReconnectRejectReason`, from a peer-to-peer host that takes a player's place from an app (Reconnect Protocol).

A redeem-returned code outside 6~11 is clamped to 9 (`IdentityRejected`) — a trust boundary so a buggy lobby cannot make the client misread the disconnect as a retryable room reason.

**Propagation** — the authoritative `Account` / `DisplayName` ride the existing roster path as a unified `RosterEntry` (`PlayerId / ConnectionState / ReadyState / Account / DisplayName`), which **replaces** the former index-parallel lists on `SyncComplete` (52), `LateJoinAccept` (73), `ReconnectAccept` (71), `SpectatorAccept` (61) and the in-memory `ConnectionResult`. Per-join notifications `PlayerJoinNotification` / `LateJoinNotification` (75) carry scalar `Account` / `DisplayName`. The name fields are encoded as `FixedString64` (62 UTF-8 bytes); a longer value is truncated at a char boundary by `RosterEntry.ToFixedName` with a build warning + dev assert (not expected — the validators reject an empty or >62-byte account at the source).

**Reconnect** — identity is **not** re-validated on reconnect (the nonce is one-time and the ticket may have expired). The authority caches `{account, displayName}` keyed by session slot at first validation and restores it after the reconnect auth gate (`SessionMagic` and the player's reconnect token — see Reconnect Protocol) passes; the cache is evicted at session end.

**Lobby protocol (Game Service Layer, recommended)** — the core does not implement this; the reference validators follow it:

```
issueTicket  (lobby → client, on login / match):  req {authToken, matchId} → res {ticket, endpoint, roomId, mode}
redeemTicket (SD server → lobby):                 req {ticket, sessionId, serverId, roomId}
                                                  → res {ok, account, displayName} | {ok:false, reason}
```

- Ticket = signed payload `{account, displayName, sessionId, issuedAt, expiresAt, nonce}` + signature (Ed25519; the lobby public key is distributed to clients/servers). `issuedAt` is carried but not checked — the operative time bound is `expiresAt > now`.
- SD redeem is authoritative: the nonce is consumed with an **idempotency window** (a repeat within the window returns the cached result, so a player who passed validation but dropped before slot reservation recovers on rejoin; beyond the window it is a replay reject). Match binding uses the ticket's own `sessionId` as authority (the `sessionId` arg is a cross-check hint); the lobby rejects a match not assigned to the redeeming `serverId`.
- **roomId trust (SD multi-room)** — on a server hosting several rooms, `roomId` is a **client-asserted routing hint** (carried in `RoomHandshakeMessage`, sent pre-join with no access control — a client can route to any in-range room, and an unknown one is lazily created), **not** an authority. Trust comes from the signed `sessionId` being bound to a `(serverId, roomId)` in the lobby's assignment ledger: the validator carries the *routed* room (`IdentityValidationRequest.RoomId`) into the redeem, and the lobby cross-checks it against the bound room — a mismatch is `IdentitySessionMismatch` (wire 8), with **no slot consumed** (the hook runs before slot reservation). The binding is **per match** (`sessionId` = matchId; all players of a match share one room). Single-room SD binds to room `0`; P2P is not multi-room and passes a `-1` sentinel the validator ignores (the `roomId` field is append-only opt-in — a validator that does not read it is unaffected).
- P2P uses signature verification only (offline, no network) — no real-time ban, so a short `expiresAt` is recommended.

**Builder** — guest `WithLobbyIdentity(IPlayerIdentityProvider)` supplies the ticket via `GetTicket()`; host/server `WithIdentityValidator(IPlayerIdentityValidator)`. These are independent opt-in features (no hard inter-dependency); `Build()` emits an advisory when a validator has no host/server entry point or a provider has no guest entry point.

---

## 10. Replay System

### 10.1 States

```
Idle → Recording → (Stopped) → Idle
Idle → Playing → Paused → Playing
                         → Finished → Idle
```

| State | Description |
| ---- | ---- |
| Idle | Inactive |
| Recording | Recording in progress |
| Playing | Playback in progress |
| Paused | Playback paused |
| Finished | Playback finished |

### 10.2 ReplayData File Format

The file is stored uncompressed, self-framed by the leading 4 bytes `RPLY` magic; the loader
(`ReplaySystem`) requires it. `ReplayMetadata.CURRENT_VERSION` is **5**, and the loader demands equality —
any other version is rejected rather than parsed with the current layout ([Replay.md §7](Replay.md) rule 5).

Commands are **not** interleaved with tick headers. They live in one contiguous stream, and a trailing
offset table is the index into it — that is what makes seeking a lookup rather than a scan.

```
┌─ 4 ─────────────────────────────────────────────────────────────────────┐
│ uint  MagicNumber = 0x52504C59                 "RPLY"                   │
├─ variable ──────────────────────────────────────────────────────────────┤
│ Metadata:                                                               │
│   int    Version                               = CURRENT_VERSION (5)    │
│   string SessionId                             local GUID, per peer     │
│   long   RecordedAt (DateTime ticks) · long DurationMs                  │
│   int    TotalTicks · int PlayerCount · int TickIntervalMs              │
│   int    RandomSeed                                                     │
│   ── SimulationConfig — restored by ToSimulationConfig() ──────────────  │
│   int    InputDelayTicks · int MaxRollbackTicks · int SyncCheckInterval │
│   bool   UsePrediction                         one byte                 │
│   int    MaxEntities · int Mode (NetworkMode)                           │
│   int    HardToleranceMs · int InputResendIntervalMs                    │
│   int    MaxUnackedInputs · int ServerSnapshotRetentionTicks            │
│   int    EventDispatchWarnMs · int TickDriftWarnMultiplier              │
│   int    StageId · blob MatchConfigData        opaque, game-defined     │
│   ── game slot ───────────────────────────────────────────────────────  │
│   blob   GameCustomData                        e.g. the result claim    │
│   ── the tick-0 world ────────────────────────────────────────────────  │
│   blob   InitialStateSnapshot                  SerializeFullState(0)    │
│   ── reproduction anchors + completion marker ────────────────────────  │
│   long   LayoutFingerprint · long StaticColliderFingerprint             │
│   long   NavFingerprint · long GameFingerprint                          │
│   long   InitialStateHash · int InitialStateTick                        │
│   int    EndReason (ReplayEndReason)                                    │
│   ── tick-0 roster, and per-player verified data parallel to it ──────  │
│   int    n · int InitialRoster[n]              empty ⇒ built elsewhere  │
│   int    m · int InitialEntitlementLengths[m]                           │
│   blob   InitialEntitlementData                concatenated, sliced by  │
│                                                the lengths above       │
│   ── layout inputs: restored on playback ────────────────────────────   │
│   int    p · int PrunedComponentTypeIds[p]                              │
│   int    q · int ComponentMaxCountTypeIds[q]                            │
│           int ComponentMaxCountValues[q]                                │
├─ 4 ─────────────────────────────────────────────────────────────────────┤
│ int  TickCount            entries in the offset table                   │
├─ 4 ─────────────────────────────────────────────────────────────────────┤
│ int  StreamSize           bytes of command stream                       │
├─ StreamSize ────────────────────────────────────────────────────────────┤
│ command stream — one chunk per recorded tick:                           │
│   int    CommandCount                                                   │
│   for each command:                                                     │
│     int    Size                 bytes in the record below               │
│     int    CommandTypeId · int PlayerId · int Tick                      │
│     byte[] Payload              Size − 12, per command type             │
├─ TickCount × 12 ────────────────────────────────────────────────────────┤
│ offset table:  int Tick · int Offset · int Length      × TickCount       │
└─────────────────────────────────────────────────────────────────────────┘

blob   = int length + that many bytes (length 0 ⇒ nothing follows)
string = int UTF-8 byte count + those bytes
all integers little-endian; no padding, no per-section checksum
```

A tick's commands are `stream[Offset .. Offset + Length)`. The stream itself is not self-framed, which has
three consequences for any reader:

- **The table is the index; do not scan the stream.** Chunk order is *recording* order. It is ascending in
  a match that never corrected, but a rollback re-records ticks and breaks that.
- **The stream may hold dead bytes.** A re-record of the same serialized length overwrites in place (this
  is what stops a rollback-heavy match from inflating the buffer); a different length is appended and the
  superseded bytes stay. Only what the table points at is live, and `StreamSize` counts both.
- **Trailing bytes are ignored, not rejected.** The loader reads exactly what the header describes, so
  anything appended past the offset table is neither parsed nor refused; file length attests to nothing.

Measured shape (Brawler, 4,982 ticks, two players at tick 0 plus one late joiner): 783,682 bytes total —
~1.9 KB metadata of which 1,511 bytes is the tick-0 snapshot, a 721,962-byte stream at ~145 B/tick, and a
59,784-byte offset table. Nothing is compressed on the way out (gzip: 12×).

> See [Replay.md §3](Replay.md) for the same layout from a game developer's side, and §10 there for what a
> server-side verifier can and cannot conclude from these fields.

### 10.3 Playback Features

| Feature | Method |
| ---- | ---- |
| Play / pause / resume / stop | `Play()`, `Pause()`, `Resume()`, `Stop()` |
| Seek by tick | `SeekToTick(int tick)` |
| Seek by progress | `SeekToProgress(float 0~1)` |
| Step forward/backward by frame | `StepForward()`, `StepBackward()` |
| Progress query | `Progress` (0.0 ~ 1.0) |

**Playback speed** (`ReplaySpeed` enum, value = multiplier × 100):

| Speed | Multiplier | Enum Value |
| ---- | ---- | ---- |
| Quarter | 0.25x | 25 |
| Half | 0.5x | 50 |
| Normal | 1.0x | 100 |
| Double | 2.0x | 200 |
| Quadruple | 4.0x | 400 |

### 10.4 Events

| Event | Signature |
| ---- | ---- |
| OnTickPlayed | `Action<int, IReadOnlyList<ICommand>>` |
| OnPlaybackFinished | `Action` |
| OnSeekCompleted | `Action<int>` |
| OnRecordingStarted | `Action` |
| OnRecordingStopped | `Action<IReplayData>` |

---

## 11. GC Optimization Strategies

### 11.1 Object Pooling

| Pool | Target | Used By |
| ---- | ---- | ---- |
| `DictionaryPoolHelper` | `Dictionary<int, T>` | InputBuffer's inner dictionaries |
| `ListPool` | `List<T>` | Command lists, etc. |
| `StreamPool` | `MemoryStream` | Serialization (using pattern) |

### 11.2 Cached Fields

| Location | Field | Purpose |
| ---- | ---- | ---- |
| KlothoEngine | `_tickCommandsCache` | Per-tick command collection |
| KlothoEngine | `_previousCommandsCache` | Previous-command collection for prediction |
| KlothoEngine | `_hashKeysToRemoveCache` | Hash-cleanup key collection |
| InputBuffer | `_commandListCache` | GetCommandList return value |
| InputBuffer | `_ticksToRemoveCache` | Removal keys for ClearBefore/After |
| SimpleInputPredictor | `EmptyCommand` (cached) | Empty-command reuse |

### 11.3 Coding Rules

- No LINQ — manual `for` loops
- Avoid lambda / closure captures
- ECS Filter — `ref struct`-based, no heap allocation
- `SpanWriter/SpanReader` — ref-struct serialization minimizes array allocation

---

## 12. Precision and Range Summary

| Component | Type | Precision | Range |
| ---- | ---- | ---- | ---- |
| FP64 | 32.32 fixed-point | 2^-32 ≈ 2.33 × 10^-10 | ±2,147,483,647.999 |
| Position / velocity | FPVector3 (FP64 × 3) | same | same |
| Rotation | FP64 (degrees) | same | same |
| State hash | ulong (FNV-1a) | 64-bit | 0 ~ 2^64-1 |
| Timestamp | long | 1 DateTime tick | .NET DateTime range |
| Random seed | int | 32-bit | -2^31 ~ 2^31-1 |
| Tick interval | int (ms) | 1 ms | 1 ~ ∞ |

---

*Last updated: 2026-08-23 — setup fingerprints on the ready exchange (§9.4.4), `[KlothoCleanup]` tick-end passes (§2.6 / §7.6), component signals wired (§7.4), runtime NavMesh rebake + memory / perf diagnostics in the layout and config tables*
