using System;
using System.Collections.Generic;
using xpTURN.Klotho.Deterministic.Math;
using xpTURN.Klotho.Deterministic.Navigation;
using xpTURN.Klotho.Deterministic.Random;

namespace xpTURN.Klotho.RtsNavBench
{
    /// <summary>
    /// The benchmark map and spawn layout. Everything here is integer / FP64 only, so the same
    /// options produce bit-identical geometry and spawn points on every machine.
    ///
    /// Map: a flat grid of <c>Cols x Rows</c> square cells of <c>CellSize</c> metres, two triangles
    /// per cell. One column of cells in the middle is left out (a wall that is a HOLE in the mesh,
    /// so the navmesh boundary becomes ORCA static obstacles), except for <c>Passages</c> gaps of
    /// <c>GapCells</c> cells each.
    ///
    /// Crowds: N/2 units on each side of the wall in a 2:1 (z:x) lattice block, slightly jittered
    /// by DeterministicRandom. Every unit's destination is the mirror image of its own start
    /// through the wall's centre line, i.e. exactly the start slot of its counterpart on the other
    /// side — the two crowds swap places and have to meet head-on inside the passages.
    /// </summary>
    public sealed class Scenario
    {
        public int CellSize = 4;        // metres
        public int Cols = 51;           // odd → the wall column sits exactly in the middle
        public int Rows = 50;
        public int Passages = 3;
        public int GapCells = 1;        // passage width = GapCells * CellSize metres
        public int Seed = 12345;
        public int DistFromWall = 10;   // metres between the wall and the front rank of each crowd

        public int WallCol => Cols / 2;
        public int WidthM => Cols * CellSize;
        public int DepthM => Rows * CellSize;
        public int PassageWidthM => GapCells * CellSize;

        public bool IsWallCell(int col, int row)
        {
            if (col != WallCol)
                return false;
            for (int p = 1; p <= Passages; p++)
            {
                int start = Rows * p / (Passages + 1);
                if (row >= start && row < start + GapCells)
                    return false;
            }
            return true;
        }

        public string Describe()
        {
            var sb = new System.Text.StringBuilder();
            sb.Append($"field {WidthM}x{DepthM} m, cell {CellSize} m, wall x=[{WallCol * CellSize},{(WallCol + 1) * CellSize}] m, ");
            sb.Append($"{Passages} passages {PassageWidthM} m wide at z=");
            for (int p = 1; p <= Passages; p++)
            {
                int start = Rows * p / (Passages + 1);
                sb.Append($"[{start * CellSize},{(start + GapCells) * CellSize}]");
                if (p < Passages) sb.Append(',');
            }
            return sb.ToString();
        }

        /// <summary>Builds the navmesh through the same pipeline the tests use.</summary>
        public FPNavMesh BuildNavMesh(out int triangleCount)
        {
            int vCols = Cols + 1;
            var vertIndex = new int[vCols * (Rows + 1)];
            for (int i = 0; i < vertIndex.Length; i++) vertIndex[i] = -1;
            var verts = new List<FPVector3>();
            var idx = new List<int>();

            int V(int c, int r)
            {
                int k = r * vCols + c;
                if (vertIndex[k] < 0)
                {
                    vertIndex[k] = verts.Count;
                    verts.Add(new FPVector3(FP64.FromInt(c * CellSize), FP64.Zero, FP64.FromInt(r * CellSize)));
                }
                return vertIndex[k];
            }

            for (int r = 0; r < Rows; r++)
            {
                for (int c = 0; c < Cols; c++)
                {
                    if (IsWallCell(c, r))
                        continue; // hole → mesh boundary → static ORCA obstacle
                    int v00 = V(c, r), v10 = V(c + 1, r), v11 = V(c + 1, r + 1), v01 = V(c, r + 1);
                    // Same winding as the test fixtures (CCW in the XZ plane).
                    idx.Add(v00); idx.Add(v10); idx.Add(v11);
                    idx.Add(v00); idx.Add(v11); idx.Add(v01);
                }
            }

            triangleCount = idx.Count / 3;
            // Spatial grid cell for the pipeline's triangle lookup (same order of magnitude as the
            // fixtures' 5.0). bakeAgentRadius 0: the mesh is NOT eroded by the agent radius, so
            // obstacle clearance must stay the full agent radius (ObstacleRadiusInset = 0).
            return FPNavMeshBuildPipeline.Build(verts.ToArray(), idx.ToArray(), new int[triangleCount],
                CellSize * 2, null);
        }

        /// <summary>
        /// Start and destination for each of <paramref name="n"/> units. Index order is
        /// [left crowd..., right crowd...]; right unit i is the exact mirror of left unit i.
        /// </summary>
        public void Spawn(int n, out FPVector3[] starts, out FPVector3[] destinations)
        {
            int half = n / 2;
            int left = n - half; // odd N: one extra on the left, its mirror slot stays empty

            // 2:1 (z:x) lattice block.
            int k = 1;
            while (k * k * 2 < left) k++;
            int rows = (left + k - 1) / k;

            FP64 spacing = FP64.FromInt(3) / FP64.FromInt(2);   // 1.5 m centre-to-centre (radius 0.5)
            FP64 jitter = FP64.FromInt(1) / FP64.FromInt(4);    // ±0.25 m
            FP64 frontX = FP64.FromInt(WallCol * CellSize - DistFromWall);
            FP64 centerZ = FP64.FromInt(DepthM) / FP64.FromInt(2);
            FP64 mirrorSum = FP64.FromInt(WallCol * CellSize + (WallCol + 1) * CellSize); // x' = sum - x
            FP64 halfRowsSpan = spacing * FP64.FromInt(rows - 1) / FP64.FromInt(2);

            var rng = new DeterministicRandom(Seed);
            starts = new FPVector3[n];
            destinations = new FPVector3[n];

            for (int i = 0; i < left; i++)
            {
                int col = i % k, row = i / k;
                FP64 x = frontX - spacing * FP64.FromInt(col) + rng.NextFixed(-jitter, jitter);
                FP64 z = centerZ - halfRowsSpan + spacing * FP64.FromInt(row) + rng.NextFixed(-jitter, jitter);
                var p = new FPVector3(x, FP64.Zero, z);
                var m = new FPVector3(mirrorSum - x, FP64.Zero, z);
                starts[i] = p;
                destinations[i] = m;
                if (left + i < n)
                {
                    starts[left + i] = m;
                    destinations[left + i] = p;
                }
            }
        }
    }
}
