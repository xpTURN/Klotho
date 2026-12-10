using System;
using System.Collections.Generic;
using System.Diagnostics;
using xpTURN.Klotho.Deterministic;
using xpTURN.Klotho.Deterministic.Math;
using xpTURN.Klotho.Deterministic.Navigation;
using xpTURN.Klotho.ECS;

namespace xpTURN.Klotho.RtsNavBench
{
    public sealed class BenchOptions
    {
        public int Ticks = 2000;
        public int DeltaTimeMs = 50;
        public int Warmup = 50;
        public int HashEvery = 100;
        public bool ResolveAll = true;   // FPNavTuning.MaxAgents = N (false: library default 64)
        public int ProbeEvery = 0;       // avoidance probe sampling period in ticks; 0 = off
        public int StuckWindow = 200;    // ticks
        public int StuckDistDm = 10;     // decimetres (10 = 1.0 m)
        public bool Progress = true;
    }

    public struct HashPoint
    {
        public int Tick;
        public ulong FrameHash; // Klotho Frame.CalculateHash (all component storage, incl. NavAgentComponent)
        public ulong NavHash;   // FNV-1a over RawValue of every agent's Position + Velocity (FPHash)
        public override string ToString() => $"{Tick} 0x{FrameHash:X16} 0x{NavHash:X16}";
    }

    public sealed class BenchResult
    {
        public int N;
        public int Triangles;
        public int Ticks;
        public double Tick1Ms;          // first tick: every agent plans its path here
        public double MeanMs, P50Ms, P95Ms, MaxMs;
        public double ProbeAgentAvoidMs = double.NaN;   // estimated agent-ORCA time per tick (see Run)
        public double ProbeTickMeanMs = double.NaN;     // mean Update time on the probed ticks
        public int Arrived, Moving, PathFailed, Blocked, Other, Stuck;
        public int ObstacleSegments;
        public int CollisionTruncated;
        public int ObstLineOverflow;
        public double WallSeconds;
        public List<HashPoint> Hashes = new List<HashPoint>();
        public HashPoint Final => Hashes[Hashes.Count - 1];
    }

    /// <summary>One benchmark run from scratch: build mesh, spawn, tick, measure, hash.</summary>
    public static class BenchRun
    {
        public static BenchResult Run(Scenario sc, int n, BenchOptions o)
        {
            var wall = Stopwatch.StartNew();
            var res = new BenchResult { N = n, Ticks = o.Ticks };

            // ── Navigation stack (same order as BrawlerSimulationCallbacks.RegisterSystems) ──
            var nav = sc.BuildNavMesh(out res.Triangles);
            var tuning = new FPNavTuning(maxAgents: o.ResolveAll ? Math.Max(n, 1) : FPNavAgentSystem.MAX_AGENTS);
            var query = new FPNavMeshQuery(nav, null, tuning);
            var pathfinder = new FPNavMeshPathfinder(nav, query, null, tuning);
            var funnel = new FPNavMeshFunnel(nav, query, null, tuning);
            var sys = new FPNavAgentSystem(nav, query, pathfinder, funnel, null, tuning);
            var avoidance = new FPNavAvoidance(tuning);
            sys.SetAvoidance(avoidance);
            sys.LoadNavMeshObstacles();          // MUST come after SetAvoidance
            res.ObstacleSegments = sys.DebugObstacleCount;
            if (res.ObstacleSegments == 0)
                throw new InvalidOperationException("ORCA obstacles empty — navmesh boundary not loaded");

            // ── ECS world ──
            var sim = new EcsSimulation(n + 8, maxRollbackTicks: 1, deltaTimeMs: o.DeltaTimeMs);
            sim.Initialize();
            var frame = sim.Frame;

            sc.Spawn(n, out var starts, out var dests);
            var ents = new EntityRef[n];
            for (int i = 0; i < n; i++)
            {
                var e = frame.CreateEntity();
                var nc = default(NavAgentComponent);
                NavAgentComponent.Init(ref nc, starts[i]);   // defaults: speed 5, accel 10, radius 0.5
                nc.CurrentTriangleIndex = query.FindTriangle(starts[i].ToXZ(), starts[i].y);
                if (nc.CurrentTriangleIndex < 0)
                    throw new InvalidOperationException($"unit {i} spawned off the navmesh at {starts[i]}");
                NavAgentComponent.SetDestination(ref nc, dests[i]);
                frame.Add(e, nc);
                ents[i] = e;
            }

            FP64 dt = FP64.FromInt(o.DeltaTimeMs) / FP64.FromInt(1000);
            var probeSegs = Array.Empty<int>();
            var stuckRef = new FPVector2[n];
            int stuckRefTick = Math.Max(0, o.Ticks - o.StuckWindow);

            var samples = new double[Math.Max(0, o.Ticks - o.Warmup)];
            int sampleCount = 0;
            double probeAvoidSum = 0, probeTickSum = 0;
            int probeCount = 0;
            double tickToMs = 1000.0 / Stopwatch.Frequency;

            if (stuckRefTick == 0) Snapshot(frame, ents, stuckRef);

            var sw = new Stopwatch();
            for (int t = 1; t <= o.Ticks; t++)
            {
                sw.Restart();
                sys.Update(ref frame, ents, n, t, dt);
                sw.Stop();
                double ms = sw.ElapsedTicks * tickToMs;

                if (t == 1) res.Tick1Ms = ms;
                if (t > o.Warmup) samples[sampleCount++] = ms;

                // Avoidance probe. FPNavAgentSystem.Update does not expose its phases, and the
                // library is off-limits here, so the agent-vs-agent ORCA cost is ESTIMATED: re-run
                // FPNavAvoidance.ComputeNewVelocity (public, returns a value, writes only scratch
                // buffers and diagnostic counters) for every Moving agent on the post-tick state,
                // with an empty graph-local obstacle set → neighbour scan + agent ORCA lines + LP,
                // minus the obstacle lines. Result is discarded; the
                // determinism mode cross-checks that probe on/off produce the same hashes.
                if (o.ProbeEvery > 0 && t > o.Warmup && t % o.ProbeEvery == 0)
                {
                    sw.Restart();
                    // Called outside Update's neighbour-query bracket (internal to the library), so
                    // the neighbour scan here is the all-agents path, not the agent grid Update uses:
                    // this measures avoidance WITHOUT the grid. Off by default for that reason.
                    for (int i = 0; i < n; i++)
                    {
                        if (frame.GetReadOnly<NavAgentComponent>(ents[i]).Status != (byte)FPNavAgentStatus.Moving)
                            continue;
                        avoidance.ComputeNewVelocity(i, ref frame, ents, n, dt, probeSegs, 0, true);
                    }
                    sw.Stop();
                    probeAvoidSum += sw.ElapsedTicks * tickToMs;
                    probeTickSum += ms;
                    probeCount++;
                }

                if (t == stuckRefTick) Snapshot(frame, ents, stuckRef);

                if (o.HashEvery > 0 && t % o.HashEvery == 0 || t == o.Ticks)
                    res.Hashes.Add(Hash(frame, ents, n, t));

                if (o.Progress && t % 500 == 0)
                    Console.Error.Write($"\r  N={n}: tick {t}/{o.Ticks} ({wall.Elapsed.TotalSeconds:F0}s)   ");
            }
            if (o.Progress) Console.Error.Write("\r" + new string(' ', 60) + "\r");

            // ── Timing stats (measurement only — doubles are fine outside the tick) ──
            Array.Sort(samples, 0, sampleCount);
            if (sampleCount > 0)
            {
                double sum = 0;
                for (int i = 0; i < sampleCount; i++) sum += samples[i];
                res.MeanMs = sum / sampleCount;
                res.P50Ms = samples[Percentile(sampleCount, 0.50)];
                res.P95Ms = samples[Percentile(sampleCount, 0.95)];
                res.MaxMs = samples[sampleCount - 1];
            }
            if (probeCount > 0)
            {
                res.ProbeAgentAvoidMs = probeAvoidSum / probeCount;
                res.ProbeTickMeanMs = probeTickSum / probeCount;
            }

            // ── End-state census ──
            FP64 stuckDist = FP64.FromInt(o.StuckDistDm) / FP64.FromInt(10);
            FP64 stuckDistSq = stuckDist * stuckDist;
            for (int i = 0; i < n; i++)
            {
                ref readonly var a = ref frame.GetReadOnly<NavAgentComponent>(ents[i]);
                switch ((FPNavAgentStatus)a.Status)
                {
                    case FPNavAgentStatus.Arrived: res.Arrived++; break;
                    case FPNavAgentStatus.Moving:
                        res.Moving++;
                        if ((a.Position.ToXZ() - stuckRef[i]).sqrMagnitude < stuckDistSq) res.Stuck++;
                        break;
                    case FPNavAgentStatus.PathFailed: res.PathFailed++; break;
                    case FPNavAgentStatus.Blocked: res.Blocked++; break;
                    default: res.Other++; break;
                }
            }
            res.CollisionTruncated = sys.DebugCollisionResolveTruncatedCount;
            res.ObstLineOverflow = avoidance.DebugObstLineOverflowCount;
            res.WallSeconds = wall.Elapsed.TotalSeconds;
            return res;
        }

        private static int Percentile(int count, double p)
        {
            int i = (int)Math.Ceiling(p * count) - 1;
            return i < 0 ? 0 : (i >= count ? count - 1 : i);
        }

        private static void Snapshot(Frame frame, EntityRef[] ents, FPVector2[] into)
        {
            for (int i = 0; i < ents.Length; i++)
                into[i] = frame.GetReadOnly<NavAgentComponent>(ents[i]).Position.ToXZ();
        }

        private static HashPoint Hash(Frame frame, EntityRef[] ents, int n, int tick)
        {
            ulong h = FPHash.FNV_OFFSET;
            for (int i = 0; i < n; i++)
            {
                ref readonly var a = ref frame.GetReadOnly<NavAgentComponent>(ents[i]);
                h = FPHash.Hash(h, a.Position);
                h = FPHash.Hash(h, a.Velocity);
            }
            return new HashPoint { Tick = tick, FrameHash = frame.CalculateHash(), NavHash = h };
        }
    }
}
