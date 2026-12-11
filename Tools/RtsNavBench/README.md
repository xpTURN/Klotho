# RtsNavBench

Headless benchmark of Klotho navigation (`FPNavAgentSystem` + ORCA avoidance) for an RTS-style
crowd scenario. No rendering, no Unity: a console app on the `Server~` mirror of the runtime.

It answers two questions:

1. How does a navigation tick scale with hundreds/thousands of units (tick time, stuck units)?
2. Is the result deterministic (same scenario → same state hashes across runs, processes and,
   by diffing the hash files, machines/OSes)?

## Scenario

- Flat field of about 200 × 200 m, a grid of square cells (default 4 m, `--cell`), two triangles per
  cell, generated in code and built with `FPNavMeshBuildPipeline.Build`.
- A wall across the whole field in the middle (one cell column, x = 100…104 m), made as a **hole in
  the mesh**, so its outline is navmesh boundary → static ORCA obstacles via `LoadNavMeshObstacles()`.
  Three passages, one cell (4 m) wide, at z ≈ 50 / 100 / 150 m (`--passages`, `--gap-cells`).
- Two crowds of N/2 units, one on each side, in a 1.5 m lattice block (2:1, z:x), jittered ±0.25 m
  with `DeterministicRandom(seed)`. Each unit's destination is the mirror of its start through the
  wall — i.e. exactly the start slot of its counterpart — so the crowds swap sides and meet head-on
  inside the passages (worst case for avoidance).
- Units: `NavAgentComponent.Init` defaults (radius 0.5 m, speed 5 m/s, acceleration 10 m/s²,
  stopping distance 0.1 m). Avoidance: `new FPNavAvoidance(tuning)` defaults (NeighborDist 5,
  TimeHorizon 3, TimeHorizonObst 0.25, 16 neighbours). Tick 50 ms (as Brawler).
- Wiring follows `BrawlerSimulationCallbacks`: query → pathfinder → funnel → `FPNavAgentSystem`,
  `SetAvoidance(...)` **then** `LoadNavMeshObstacles()`. The same `FPNavTuning` is given to every
  navigation object (the system refuses mismatched tunings).
- `FPNavTuning.MaxAgents` is set to N by default (`--resolve all`). The library default is 64, and the
  position-correction pass skips every agent past that (one warning per system, and
  `DebugCollisionResolveTruncatedCount` counts them; see `FPNavAgentSystem.Update` docs);
  `--resolve default` runs with the library default for comparison.
- **For an RTS, build the navigation `FPNavTuning` with `MaxAgents` at least the largest number of
  units you pass to one `FPNavAgentSystem.Update`.** The correction pass finds pairs through a spatial
  grid, so a large `MaxAgents` does not cost n².
- Simulation state is FP64/int only; timing uses `Stopwatch` (measurement only, outside the state).

## Run

Always Release (Debug prints a warning; timings are meaningless):

```
cd Tools/RtsNavBench
dotnet build -c Release
dotnet bin/Release/net8.0/RtsNavBench.dll                                  # N = 100,250,500,1000,2000, 2000 ticks
dotnet bin/Release/net8.0/RtsNavBench.dll --n 500,1000 --ticks 1000
dotnet bin/Release/net8.0/RtsNavBench.dll --determinism --n 500            # determinism check
dotnet bin/Release/net8.0/RtsNavBench.dll --help                           # all options
```

(`dotnet run -c Release -- <args>` works too.) Outputs go to `./results` (`--out <dir>`).

| Option | Default | Meaning |
|---|---|---|
| `--n` | `100,250,500,1000,2000` | unit counts, one run each, every run from scratch |
| `--ticks` | 2000 | ticks per run |
| `--dt-ms` | 50 | tick length |
| `--warmup` | 50 | first ticks excluded from mean/p95/max (JIT, initial path planning) |
| `--hash-every` | 100 | hash checkpoint period (the last tick is always hashed too) |
| `--seed` | 12345 | spawn jitter seed |
| `--cell`, `--gap-cells`, `--passages` | 4, 1, 3 | map geometry |
| `--resolve` | `all` | `all`: MaxAgents = N; `default`: library default 64 |
| `--probe-every` | 0 | avoidance-cost probe period (0 = off), see below |
| `--stuck-window`, `--stuck-dist` | 200, 10 | stuck = `Moving` and moved < 10 dm (1 m) over the last 200 ticks |

## Output

Console table and `results-<machine>-<yyyyMMdd-HHmmss>.csv` (one row per N, rewritten after each N):

| Column | Meaning |
|---|---|
| `tick1_ms` | first tick — every unit plans its path here (A* + funnel for all N at once) |
| `mean_ms`, `p50_ms`, `p95_ms`, `max_ms` | `FPNavAgentSystem.Update` wall time per tick, ticks after warmup |
| `probe_avoid_agents_ms` | **estimate** of agent-vs-agent ORCA time per tick (see below) |
| `probe_tick_mean_ms` | mean Update time on the same probed ticks |
| `avoid_share` | `probe_avoid_agents_ms / probe_tick_mean_ms` |
| `arrived`, `moving`, `path_failed`, `blocked`, `other` | agent status census at the last tick (`other` = Idle/PathPending) |
| `stuck` | `Moving` agents that moved less than `--stuck-dist` over the last `--stuck-window` ticks |
| `collision_truncated` | `DebugCollisionResolveTruncatedCount`: agent-ticks skipped by the position-correction pass (non-zero with `--resolve default` past 64 units) |
| `obst_line_overflow` | ORCA obstacle lines dropped for lack of budget |
| `triangles`, `obstacle_segs` | navmesh size, number of ORCA obstacle segments |
| `final_frame_hash`, `final_nav_hash` | hashes at the last tick (see below) |

**Avoidance probe.** `FPNavAgentSystem.Update` does not expose its phases, so the avoidance cost is
estimated: every `--probe-every` ticks, after `Update`, the benchmark calls the public
`FPNavAvoidance.ComputeNewVelocity` for every `Moving` unit with an empty graph-local obstacle set
(neighbour selection + agent ORCA lines + LP — what `Update` does, minus obstacle lines) and
discards the result. This time is **not** included in the tick
times. The probe runs outside `Update`'s neighbour-query bracket (internal to the library), so its
neighbour scan is the all-agents path rather than the agent grid `Update` uses: it shows what agent
avoidance would cost without the grid, which is why it is off by default. Determinism mode runs the
child processes with the probe off, so a hash match with `--probe-every` set also proves the probe
does not perturb the simulation.

## Hashes and cross-machine comparison

Each run writes `hashes-N<N>.txt`: a header with the scenario parameters, then one line per
checkpoint:

```
<tick> <frame_hash> <nav_hash>
```

- `frame_hash` — Klotho's own `Frame.CalculateHash()` (the state-hash mechanism the lockstep layer
  uses; covers the whole `NavAgentComponent`: position, velocity, corridor, status, counters…).
- `nav_hash` — FNV-1a (`FPHash`) over `RawValue` of every agent's `Position` and `Velocity`, in
  entity order. Independent of the component layout, handy if `frame_hash` ever differs because of
  a registered-type-set mismatch rather than simulation.

The file contains nothing machine-specific, so comparing two machines is a plain diff of files
produced with the **same arguments** and the same build of the library:

```
# machine A
dotnet bin/Release/net8.0/RtsNavBench.dll --n 1000 --out resA
# machine B (copy resA over, or the other way round)
dotnet bin/Release/net8.0/RtsNavBench.dll --n 1000 --out resB
diff resA/hashes-N1000.txt resB/hashes-N1000.txt         # Windows: fc resA\hashes-N1000.txt resB\hashes-N1000.txt
```

The first differing line is the first checkpoint where the state diverged; narrow it with
`--hash-every 1` around that tick. `frame_hash` also folds in the set of registered component
types, so both sides must load the same assemblies (same build of this project).

## Reference results

Windows 11, .NET 8.0.34, Release, defaults (2000 ticks × 50 ms), 2026-12-09. Columns are
`--resolve all` except the last.

| N | tick1 ms | mean ms | p95 ms | max ms | mean ms (`--resolve default`) |
|---|---|---|---|---|---|
| 100 | 11.9 | 0.66 | 2.59 | 4.6 | 0.69 |
| 250 | 8.6 | 3.08 | 3.61 | 5.5 | 2.93 |
| 500 | 22.6 | 6.74 | 7.64 | 9.7 | 6.37 |
| 1000 | 56.8 | 15.3 | 16.7 | 22.2 | 13.2 |
| 2000 | 134.1 | 30.4 | 33.5 | 38.8 | 28.0 |
| 4000 | 270 | 66.1 | 73.1 | 79.8 | 60.9 |

The mean grows about linearly (≈ 15 ms per 1000 units); the first tick (every unit plans its path
at once) stays ~65 ms per 1000 units. Before the spatial grid (xpTURN/Klotho#22) the same runs gave
a mean of 60.9 / 214 / 807 ms for N = 1000 / 2000 / 4000 with byte-identical hash files.

p95 at N = 100 is dominated by JIT warm-up: a tick is ~1 ms, so the 50-tick warm-up is shorter than
the runtime's tier-up delay. For small N use a longer `--warmup` (e.g. `--warmup 1000`).

## Determinism mode

`--determinism --n <N>` (only the first N is used):

1. runs N twice in this process, each from scratch (new mesh, new systems, new `EcsSimulation`);
2. runs it twice more as separate child processes (`--hash-out`, probe off);
3. compares all four checkpoint lists against the first and prints `IDENTICAL` or the first
   diverging checkpoint; exit code 0 = PASS, 1 = FAIL. Child hash files are kept as
   `hashes-N<N>-proc1.txt` / `-proc2.txt`.
