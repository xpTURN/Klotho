using System;
using System.Collections.Generic;

using NUnit.Framework;

using xpTURN.Klotho.Deterministic.Math;
using xpTURN.Klotho.ECS;

namespace xpTURN.Klotho.Deterministic.Navigation.Tests
{
    /// <summary>
    /// The agent grid behind the ORCA neighbour scan and the position-correction pass must change
    /// cost only. Every test here runs the grid path next to a reference and demands bit-identical
    /// output: for neighbour selection, both the library's all-agents scan and an independent
    /// re-statement of the old loop (stable sort by distance of the gate-passing agents in index
    /// order, first MaxNeighbors); for the whole tick, a second system with both grids switched off.
    /// </summary>
    [TestFixture]
    public class FPNavAgentGridTests
    {
        private static readonly FP64 DT = FP64.FromInt(1) / FP64.FromInt(20);

        #region Fixtures

        private static FP64 Raw(long raw) => FP64.FromRaw(raw);
        private static FP64 M(double metres) => FP64.FromDouble(metres);

        /// <summary>Uniform random XZ points in [x0, x0 + w) × [z0, z0 + h), raw-precision values.</summary>
        private static FPVector2[] RandomPoints(int seed, int n, double x0, double z0, double w, double h)
        {
            var rng = new System.Random(seed);
            var pts = new FPVector2[n];
            for (int i = 0; i < n; i++)
            {
                long rx = (long)(rng.NextDouble() * w * 4294967296.0);
                long rz = (long)(rng.NextDouble() * h * 4294967296.0);
                pts[i] = new FPVector2(M(x0) + Raw(rx), M(z0) + Raw(rz));
            }
            return pts;
        }

        private static Frame MakeFrame(FPVector2[] pts, out EntityRef[] entities, int seed = 1,
            FP64[] radii = null)
        {
            var rng = new System.Random(seed);
            var pos3 = new FPVector3[pts.Length];
            var vel = new FPVector2[pts.Length];
            for (int i = 0; i < pts.Length; i++)
            {
                pos3[i] = new FPVector3(pts[i].x, FP64.Zero, pts[i].y);
                vel[i] = new FPVector2(M(rng.NextDouble() * 4 - 2), M(rng.NextDouble() * 4 - 2));
            }
            var frame = NavAgentTestHelper.CreateFrameWithMovingAgents(pos3, vel, out entities,
                maxEntities: pts.Length + 8);
            if (radii != null)
                for (int i = 0; i < pts.Length; i++)
                    frame.Get<NavAgentComponent>(entities[i]).Radius = radii[i];
            return frame;
        }

        private struct Selection
        {
            public int[] Indices;
            public long[] DistSqrRaw;
            public FPVector2 Velocity;
        }

        private static Selection Capture(FPNavAvoidance av, FPVector2 velocity)
        {
            int n = av.DebugNeighborCount;
            var s = new Selection { Indices = new int[n], DistSqrRaw = new long[n], Velocity = velocity };
            for (int k = 0; k < n; k++)
            {
                s.Indices[k] = av.DebugNeighborIndices[k];
                s.DistSqrRaw[k] = av.DebugNeighborDistSqr[k].RawValue;
            }
            return s;
        }

        /// <summary>
        /// The pre-grid loop restated from its definition rather than its code: every other agent in
        /// index order, the same gate, then a stable sort by distSqr and the first MaxNeighbors.
        /// </summary>
        private static Selection Reference(Frame frame, EntityRef[] entities, int count, int agentIdx,
            FP64 neighborDist, int maxNeighbors)
        {
            FP64 max = neighborDist * neighborDist;
            FPVector2 p = frame.GetReadOnly<NavAgentComponent>(entities[agentIdx]).Position.ToXZ();
            var passing = new List<(long d, int i)>();
            for (int i = 0; i < count; i++)
            {
                if (i == agentIdx) continue;
                FP64 d = (frame.GetReadOnly<NavAgentComponent>(entities[i]).Position.ToXZ() - p).sqrMagnitude;
                if (d > max) continue;
                passing.Add((d.RawValue, i));
            }
            // (distance, arrival index) is a total order equal to a stable sort by distance.
            passing.Sort((a, b) => a.d != b.d ? a.d.CompareTo(b.d) : a.i.CompareTo(b.i));
            int n = System.Math.Min(maxNeighbors, passing.Count);
            var s = new Selection { Indices = new int[n], DistSqrRaw = new long[n] };
            for (int k = 0; k < n; k++)
            {
                s.Indices[k] = passing[k].i;
                s.DistSqrRaw[k] = passing[k].d;
            }
            return s;
        }

        private static void AssertSame(Selection expected, Selection actual, string what)
        {
            CollectionAssert.AreEqual(expected.Indices, actual.Indices, $"{what}: neighbour indices");
            CollectionAssert.AreEqual(expected.DistSqrRaw, actual.DistSqrRaw, $"{what}: neighbour distSqr");
        }

        /// <summary>
        /// For every agent: all-agents scan, then the grid path inside a Begin/End bracket, then the
        /// independent reference. Selections and resulting velocities must match bit for bit.
        /// Returns how many agents had more candidates in range than MaxNeighbors (dense coverage).
        /// </summary>
        private static int AssertGridMatchesScan(FPVector2[] pts, FP64 neighborDist, bool expectGrid,
            FP64[] radii = null, int seed = 1)
        {
            var frame = MakeFrame(pts, out var entities, seed, radii);
            int n = pts.Length;
            var av = new FPNavAvoidance { NeighborDist = neighborDist };
            int maxNeighbors = av.Tuning.MaxNeighbors;

            var scan = new Selection[n];
            for (int i = 0; i < n; i++)
            {
                var v = av.ComputeNewVelocity(i, ref frame, entities, n, DT);
                Assert.IsFalse(av.DebugLastNeighborPathWasGrid, "outside a bracket the scan runs");
                scan[i] = Capture(av, v);
            }

            int saturated = 0;
            av.BeginAgentNeighborQueries(ref frame, entities, n);
            for (int i = 0; i < n; i++)
            {
                var v = av.ComputeNewVelocity(i, ref frame, entities, n, DT);
                Assert.AreEqual(expectGrid, av.DebugLastNeighborPathWasGrid, $"agent {i}: path");
                var grid = Capture(av, v);
                AssertSame(scan[i], grid, $"agent {i} grid vs scan");
                Assert.AreEqual(scan[i].Velocity.x.RawValue, grid.Velocity.x.RawValue, $"agent {i}: velocity x");
                Assert.AreEqual(scan[i].Velocity.y.RawValue, grid.Velocity.y.RawValue, $"agent {i}: velocity y");

                var reference = Reference(frame, entities, n, i, neighborDist, maxNeighbors);
                AssertSame(reference, grid, $"agent {i} grid vs reference");

                if (CountInRange(frame, entities, n, i, neighborDist) > maxNeighbors)
                    saturated++;
            }
            av.EndAgentNeighborQueries();

            av.ComputeNewVelocity(0, ref frame, entities, n, DT);
            Assert.IsFalse(av.DebugLastNeighborPathWasGrid, "End closes the bracket");
            return saturated;
        }

        private static int CountInRange(Frame frame, EntityRef[] entities, int count, int agentIdx, FP64 nd)
        {
            FP64 max = nd * nd;
            FPVector2 p = frame.GetReadOnly<NavAgentComponent>(entities[agentIdx]).Position.ToXZ();
            int c = 0;
            for (int i = 0; i < count; i++)
                if (i != agentIdx &&
                    (frame.GetReadOnly<NavAgentComponent>(entities[i]).Position.ToXZ() - p).sqrMagnitude <= max)
                    c++;
            return c;
        }

        #endregion

        #region Neighbour selection: grid vs scan

        [Test]
        public void Neighbors_RandomField_MatchScan([Values(1, 2, 3)] int seed)
        {
            var pts = RandomPoints(seed, 400, 0, 0, 60, 60);
            AssertGridMatchesScan(pts, FP64.FromInt(5), expectGrid: true, seed: seed);
        }

        [Test]
        public void Neighbors_DenseCrowd_MoreThanMaxNeighborsInRange_MatchScan()
        {
            // ~1 agent/m² in a 12 × 12 m square: dozens in range of everyone, the buffer is full and
            // the replace-the-farthest branch of InsertNeighbor decides the outcome.
            var pts = RandomPoints(7, 150, 10, 10, 12, 12);
            int saturated = AssertGridMatchesScan(pts, FP64.FromInt(5), expectGrid: true);
            Assert.Greater(saturated, 100, "the fixture must actually overflow MaxNeighbors");
        }

        [Test]
        public void Neighbors_LatticeTies_InShuffledIndexOrder_MatchScan()
        {
            // Integer lattice: many neighbours at exactly equal distances (1, √2, 2, √5 … and 5 on
            // the gate itself), in random index order — only the index tie-break separates them.
            var cellPts = new List<FPVector2>();
            for (int z = 0; z < 15; z++)
                for (int x = 0; x < 15; x++)
                    cellPts.Add(new FPVector2(FP64.FromInt(x), FP64.FromInt(z)));
            var rng = new System.Random(11);
            var pts = cellPts.ToArray();
            for (int i = pts.Length - 1; i > 0; i--)
            {
                int j = rng.Next(i + 1);
                (pts[i], pts[j]) = (pts[j], pts[i]);
            }
            int saturated = AssertGridMatchesScan(pts, FP64.FromInt(5), expectGrid: true);
            Assert.Greater(saturated, 0);
        }

        [Test]
        public void Neighbors_CoincidentAgents_MatchScan()
        {
            // 40 agents on one point (distSqr 0 — a 40-way tie), plus a ring around it.
            var pts = new FPVector2[60];
            for (int i = 0; i < 40; i++)
                pts[i] = new FPVector2(M(3.25), M(-7.5));
            var ring = RandomPoints(5, 20, 0, -11, 7, 7);
            Array.Copy(ring, 0, pts, 40, 20);
            AssertGridMatchesScan(pts, FP64.FromInt(5), expectGrid: true);
        }

        [Test]
        public void Neighbors_AgentsExactlyOnCellBoundaries_MatchScan()
        {
            // The grid's cell is NeighborDist + REACH_MARGIN measured from the leftmost/lowest agent.
            // Put agents exactly on those cell lines, one raw unit either side of them, and exactly
            // NeighborDist / NeighborDist ± 1 raw from each other (the gate's own boundary).
            FP64 nd = FP64.FromInt(5);
            long cell = (nd + FPNavAgentGrid.REACH_MARGIN).RawValue;
            long ndRaw = nd.RawValue;
            var pts = new List<FPVector2>();
            FP64 ox = M(-12.75), oz = M(31.5);
            for (int gz = 0; gz < 5; gz++)
                for (int gx = 0; gx < 5; gx++)
                    foreach (long dx in new[] { -1L, 0L, 1L })
                    {
                        pts.Add(new FPVector2(ox + Raw(gx * cell + dx), oz + Raw(gz * cell)));
                        pts.Add(new FPVector2(ox + Raw(gx * ndRaw + dx), oz + Raw(gz * ndRaw + 1)));
                    }
            // The min corner itself, so cell lines are where this test thinks they are.
            pts.Add(new FPVector2(ox - Raw(1), oz));
            AssertGridMatchesScan(pts.ToArray(), nd, expectGrid: true);
        }

        [Test]
        public void Neighbors_PairExactlyNeighborDistApart_FromTheLastRawOfACell_MatchScan()
        {
            // A pair exactly NeighborDist apart (on the gate: accepted), the first one on the LAST raw
            // unit of a cell. If the cell were even a hair narrower than the reach, the second would
            // land two cells over and the 3x3 block would miss it. Cell widths around the right one
            // are tried, so the test does not depend on which exact width the grid picks.
            FP64 nd = FP64.FromInt(5);
            FP64 o = M(-3.125);
            var pts = new List<FPVector2> { new FPVector2(o, o) };    // the min corner
            foreach (long delta in new[] { -FPNavAgentGrid.REACH_MARGIN.RawValue, -1L, 0L, 1L,
                         FPNavAgentGrid.REACH_MARGIN.RawValue })
            {
                long c = nd.RawValue + delta;
                for (int k = 1; k <= 3; k++)
                {
                    FP64 a = o + Raw(k * c - 1);
                    FP64 lane = o + FP64.FromInt(40 + 8 * k) + Raw(delta);
                    pts.Add(new FPVector2(a, lane));               // along x
                    pts.Add(new FPVector2(a + nd, lane));
                    pts.Add(new FPVector2(lane, a));               // along z
                    pts.Add(new FPVector2(lane, a + nd));
                    pts.Add(new FPVector2(a, a));                  // (3, 4, 5) diagonal
                    pts.Add(new FPVector2(a + FP64.FromInt(3), a + FP64.FromInt(4)));
                }
            }
            AssertGridMatchesScan(pts.ToArray(), nd, expectGrid: true);
        }

        [Test]
        public void Neighbors_SmallNeighborDist_OneRawPastTheGate_FromTheLastRawOfACell_MatchScan()
        {
            // Below 0.5 m (raw < 2^31) NeighborDist and NeighborDist + 1 raw can square to the same
            // truncated value, so a pair one raw unit past NeighborDist still passes the gate. With
            // the first agent on the last raw unit of its cell, the second lies two cells over unless
            // the cell is wider than NeighborDist — which is what REACH_MARGIN is for.
            long ndRaw = 1288490188L;   // ≈ 0.3 m
            FP64 nd = Raw(ndRaw);
            var pts = new[]
            {
                new FPVector2(FP64.Zero, FP64.Zero),            // the min corner
                new FPVector2(Raw(2 * ndRaw - 1), FP64.Zero),
                new FPVector2(Raw(3 * ndRaw), FP64.Zero),       // NeighborDist + 1 raw from the one before
            };
            Assert.LessOrEqual((pts[2] - pts[1]).sqrMagnitude.RawValue, (nd * nd).RawValue,
                "the fixture's pair must pass the gate");
            AssertGridMatchesScan(pts, nd, expectGrid: true);
        }

        [Test]
        public void Neighbors_NegativeCoordinates_MatchScan()
        {
            var pts = RandomPoints(21, 300, -80, -45, 50, 50);
            AssertGridMatchesScan(pts, FP64.FromInt(5), expectGrid: true);
        }

        [Test]
        public void Neighbors_FarFromOrigin_MatchScan()
        {
            // Far outside any typical map, both signs, still a compact crowd: the grid runs.
            AssertGridMatchesScan(RandomPoints(31, 250, 30000, 30000, 40, 40), FP64.FromInt(5), expectGrid: true);
            AssertGridMatchesScan(RandomPoints(32, 250, -30000, 25000, 40, 40), FP64.FromInt(5), expectGrid: true);
        }

        [Test]
        public void Neighbors_SparseHugeSpread_CellsCoarsened_MatchScan()
        {
            // 30 km wide with a small radius: the cell budget forces cells far wider than the reach.
            var pts = new List<FPVector2>(RandomPoints(41, 100, -15000, -15000, 30000, 30000));
            pts.AddRange(RandomPoints(42, 120, 100, 100, 10, 10));        // and one tight cluster
            AssertGridMatchesScan(pts.ToArray(), M(1.5), expectGrid: true);
        }

        [Test]
        public void Neighbors_SpreadPastTheWrapGuard_FallsBackAndKeepsTheWrappedNeighbour()
        {
            // 40 km apart on both axes: dx² + dy² wraps negative in FP64, so the all-agents scan
            // ACCEPTS this pair as neighbours. No grid could offer it, which is why Build refuses
            // here — and the bracket must reproduce the scan, quirk included.
            var pts = new[]
            {
                new FPVector2(FP64.Zero, FP64.Zero),
                new FPVector2(FP64.FromInt(40000), FP64.FromInt(40000)),
                new FPVector2(FP64.FromInt(2), FP64.Zero),
            };
            AssertGridMatchesScan(pts, FP64.FromInt(5), expectGrid: false);

            var frame = MakeFrame(pts, out var entities);
            var av = new FPNavAvoidance();
            av.ComputeNewVelocity(0, ref frame, entities, 3, DT);
            Assert.AreEqual(2, av.DebugNeighborCount, "the wrapped pair is a neighbour in the scan");
        }

        [Test]
        public void Neighbors_JustUnderTheExtentGuard_UsesGrid()
        {
            double span = 32767.0;
            var pts = new[]
            {
                new FPVector2(M(-span / 2), M(-span / 2)),
                new FPVector2(M(span / 2), M(span / 2)),
                new FPVector2(M(span / 2 - 3), M(span / 2)),
            };
            AssertGridMatchesScan(pts, FP64.FromInt(5), expectGrid: true);
        }

        [Test]
        public void Neighbors_VariousNeighborDist_MatchScan(
            [Values(0.0, 0.3, 1.0, 2.5, 5.0, 12.0, -4.0)] double nd)
        {
            var pts = RandomPoints(51, 300, -20, 5, 40, 40);
            AssertGridMatchesScan(pts, M(nd), expectGrid: true);
        }

        [Test]
        public void Neighbors_DifferentRadii_MatchScan()
        {
            var pts = RandomPoints(61, 300, 0, 0, 30, 30);
            var rng = new System.Random(62);
            var radii = new FP64[pts.Length];
            for (int i = 0; i < radii.Length; i++)
                radii[i] = M(0.2 + rng.NextDouble() * 1.3);
            AssertGridMatchesScan(pts, FP64.FromInt(5), expectGrid: true, radii: radii);
        }

        [Test]
        public void Neighbors_OtherArrayOrCount_OrChangedNeighborDist_FallBackToScan()
        {
            var pts = RandomPoints(71, 50, 0, 0, 20, 20);
            var frame = MakeFrame(pts, out var entities);
            var av = new FPNavAvoidance();
            av.BeginAgentNeighborQueries(ref frame, entities, 50);

            av.ComputeNewVelocity(3, ref frame, entities, 50, DT);
            Assert.IsTrue(av.DebugLastNeighborPathWasGrid);

            av.ComputeNewVelocity(3, ref frame, entities, 49, DT);
            Assert.IsFalse(av.DebugLastNeighborPathWasGrid, "different count");

            var copy = (EntityRef[])entities.Clone();
            av.ComputeNewVelocity(3, ref frame, copy, 50, DT);
            Assert.IsFalse(av.DebugLastNeighborPathWasGrid, "different array");

            frame.Get<NavAgentComponent>(entities[3]).Position += new FPVector3(Raw(1), FP64.Zero, FP64.Zero);
            av.ComputeNewVelocity(3, ref frame, entities, 50, DT);
            Assert.IsFalse(av.DebugLastNeighborPathWasGrid, "the agent moved since Begin");

            av.NeighborDist = FP64.FromInt(6);
            av.ComputeNewVelocity(4, ref frame, entities, 50, DT);
            Assert.IsFalse(av.DebugLastNeighborPathWasGrid, "NeighborDist changed since Begin");
            av.EndAgentNeighborQueries();
        }

        #endregion

        #region Grid structure

        [Test]
        public void Grid_CellsListAgentsInAscendingIndex_AndCoverEveryone()
        {
            var pts = RandomPoints(81, 500, -10, -10, 40, 40);
            var grid = new FPNavAgentGrid();
            Assert.IsTrue(grid.Build(pts, pts.Length, FP64.FromInt(3)));

            var seen = new bool[pts.Length];
            int cells = grid.Width * grid.Height;
            Assert.AreEqual(pts.Length, grid.CellStart[cells]);
            for (int c = 0; c < cells; c++)
                for (int k = grid.CellStart[c]; k < grid.CellStart[c + 1]; k++)
                {
                    if (k > grid.CellStart[c])
                        Assert.Less(grid.Sorted[k - 1], grid.Sorted[k], "stable: ascending inside a cell");
                    Assert.IsFalse(seen[grid.Sorted[k]]);
                    seen[grid.Sorted[k]] = true;
                }
            CollectionAssert.DoesNotContain(seen, false);
        }

        [Test]
        public void SortAscending_MatchesReferenceSort_AcrossBothAlgorithms(
            [Values(0, 1, 2, 3, 31, 32, 33, 64, 257, 1000)] int count)
        {
            // Distinct values in random order: the case the neighbour scan sorts. Sizes straddle the
            // insertion/heap switch.
            var rng = new System.Random(count + 7);
            var values = new int[count + 5];
            for (int i = 0; i < values.Length; i++) values[i] = i * 3 - 40;
            for (int i = count - 1; i > 0; i--)
            {
                int j = rng.Next(i + 1);
                (values[i], values[j]) = (values[j], values[i]);
            }
            var expected = (int[])values.Clone();
            System.Array.Sort(expected, 0, count);

            FPNavAgentGrid.SortAscending(values, count);
            CollectionAssert.AreEqual(expected, values, "sorted prefix, untouched tail");
        }

        [Test]
        public void Grid_RefusesAtTheExtentGuard_AndOverlongReach()
        {
            var grid = new FPNavAgentGrid();
            var pts = new[] { new FPVector2(FP64.Zero, FP64.Zero), new FPVector2(Raw(FPNavAgentGrid.MAX_EXTENT_RAW - 1), FP64.Zero) };
            Assert.IsTrue(grid.Build(pts, 2, FP64.One));
            pts[1] = new FPVector2(FP64.Zero, Raw(FPNavAgentGrid.MAX_EXTENT_RAW));
            Assert.IsFalse(grid.Build(pts, 2, FP64.One));
            pts[1] = new FPVector2(FP64.One, FP64.One);
            Assert.IsFalse(grid.Build(pts, 2, Raw(FPNavAgentGrid.MAX_REACH_RAW + 1)));
            Assert.IsFalse(grid.Build(pts, 2, Raw(-1)));
            Assert.IsTrue(grid.Build(pts, 2, FP64.Zero), "zero reach: 1-raw cells, coarsened to budget");
        }

        #endregion

        #region Whole tick: grids on vs off

        /// <summary>
        /// Two identical worlds — open field of <paramref name="cells"/>² 2 m cells starting at
        /// (<paramref name="ox"/>, <paramref name="oz"/>), two crowds swapping sides — one stepped with
        /// both grids, one with both switched off. Every agent's state must match after every tick.
        /// </summary>
        private static void AssertTicksMatch(int count, int ticks, double ox, double oz, int cells,
            int maxAgents, bool variedRadii, int coincident = 0, int seed = 3)
        {
            var mesh = BuildField(ox, oz, cells);
            var tuning = new FPNavTuning(maxAgents: maxAgents);
            var worlds = new (FPNavAgentSystem sys, FPNavAvoidance av, Frame frame, EntityRef[] ents)[2];
            for (int w = 0; w < 2; w++)
            {
                var sys = NavAgentTestHelper.CreateSystem(mesh, null, tuning, out _);
                var av = new FPNavAvoidance(tuning);
                sys.SetAvoidance(av);
                sys.LoadNavMeshObstacles();
                av.DebugDisableAgentGrid = w == 1;
                sys.DebugDisableCollisionGrid = w == 1;
                var query = new FPNavMeshQuery(mesh, null, tuning);
                var frame = new Frame(count + 8, null);
                var ents = new EntityRef[count];
                var rng = new System.Random(seed);
                double size = cells * 2.0;
                for (int i = 0; i < count; i++)
                {
                    bool left = i % 2 == 0;
                    double x = i < coincident ? ox + size * 0.3
                        : ox + (left ? 0.1 : 0.6) * size + rng.NextDouble() * size * 0.3;
                    double z = i < coincident ? oz + size * 0.5 : oz + 0.1 * size + rng.NextDouble() * size * 0.8;
                    var start = new FPVector3(M(x), FP64.Zero, M(z));
                    var dest = new FPVector3(M(ox + size - (x - ox)), FP64.Zero, M(z));
                    ents[i] = frame.CreateEntity();
                    var nc = default(NavAgentComponent);
                    NavAgentComponent.Init(ref nc, start);
                    if (variedRadii)
                        nc.Radius = M(0.25 + rng.NextDouble());
                    nc.CurrentTriangleIndex = query.FindTriangle(start.ToXZ(), start.y);
                    Assert.GreaterOrEqual(nc.CurrentTriangleIndex, 0, $"agent {i} off mesh");
                    NavAgentComponent.SetDestination(ref nc, dest);
                    frame.Add(ents[i], nc);
                }
                worlds[w] = (sys, av, frame, ents);
            }

            for (int t = 1; t <= ticks; t++)
            {
                for (int w = 0; w < 2; w++)
                    worlds[w].sys.Update(ref worlds[w].frame, worlds[w].ents, count, t, DT);

                for (int i = 0; i < count; i++)
                {
                    ref readonly var a = ref worlds[0].frame.GetReadOnly<NavAgentComponent>(worlds[0].ents[i]);
                    ref readonly var b = ref worlds[1].frame.GetReadOnly<NavAgentComponent>(worlds[1].ents[i]);
                    if (a.Position != b.Position || a.Velocity != b.Velocity || a.DesiredVelocity != b.DesiredVelocity
                        || a.Status != b.Status || a.CurrentTriangleIndex != b.CurrentTriangleIndex)
                        Assert.Fail($"tick {t}, agent {i}: grid {a.Position}/{a.Velocity} vs all-pairs {b.Position}/{b.Velocity}");
                }
                Assert.AreEqual(worlds[1].frame.CalculateHash(), worlds[0].frame.CalculateHash(), $"tick {t}: frame hash");
            }

            Assert.Greater(worlds[0].sys.DebugCollisionGridPassCount, 0, "grid world used the collision grid");
            Assert.AreEqual(0, worlds[0].sys.DebugCollisionAllPairsPassCount);
            Assert.AreEqual(0, worlds[1].sys.DebugCollisionGridPassCount, "reference world never did");
        }

        private static FPNavMesh BuildField(double ox, double oz, int cells)
        {
            var verts = new List<FPVector3>();
            var idx = new List<int>();
            for (int r = 0; r <= cells; r++)
                for (int c = 0; c <= cells; c++)
                    verts.Add(new FPVector3(M(ox + c * 2.0), FP64.Zero, M(oz + r * 2.0)));
            for (int r = 0; r < cells; r++)
                for (int c = 0; c < cells; c++)
                {
                    int v00 = r * (cells + 1) + c, v10 = v00 + 1, v01 = v00 + cells + 1, v11 = v01 + 1;
                    idx.Add(v00); idx.Add(v10); idx.Add(v11);
                    idx.Add(v00); idx.Add(v11); idx.Add(v01);
                }
            return FPNavMeshBuildPipeline.Build(verts.ToArray(), idx.ToArray(), new int[idx.Count / 3], 4.0, null);
        }

        [Test]
        public void Tick_CrowdsSwapping_GridMatchesAllPairs()
            => AssertTicksMatch(count: 160, ticks: 60, ox: 0, oz: 0, cells: 20, maxAgents: 160, variedRadii: false);

        [Test]
        public void Tick_DifferentRadii_GridMatchesAllPairs()
            => AssertTicksMatch(count: 160, ticks: 60, ox: 0, oz: 0, cells: 20, maxAgents: 160, variedRadii: true);

        [Test]
        public void Tick_CoincidentSpawns_GridMatchesAllPairs()
            => AssertTicksMatch(count: 120, ticks: 40, ox: 0, oz: 0, cells: 16, maxAgents: 120, variedRadii: false,
                coincident: 12);

        [Test]
        public void Tick_NegativeAndFarCoordinates_GridMatchesAllPairs()
        {
            AssertTicksMatch(count: 120, ticks: 40, ox: -70, oz: -55, cells: 16, maxAgents: 120, variedRadii: true);
            AssertTicksMatch(count: 120, ticks: 40, ox: 20000, oz: -21000, cells: 16, maxAgents: 120, variedRadii: true);
        }

        [Test]
        public void Tick_MaxAgentsBelowCount_TruncatedPassStillMatches()
            => AssertTicksMatch(count: 150, ticks: 40, ox: 0, oz: 0, cells: 16, maxAgents: 64, variedRadii: true);

        #endregion
    }
}
