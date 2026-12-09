using System;
using xpTURN.Klotho.Deterministic.Math;

namespace xpTURN.Klotho.Deterministic.Navigation
{
    /// <summary>
    /// Flat uniform grid over agent XZ positions: the broad phase behind the ORCA neighbour scan
    /// (<see cref="FPNavAvoidance"/>) and the position-correction pass
    /// (<see cref="FPNavAgentSystem"/>). Both used to test every agent against every agent.
    ///
    /// <para><b>It only narrows WHICH agents are looked at, never how they are judged.</b> The callers
    /// keep their exact distance gate (the same FP64 expression as the all-pairs loop) and run it on
    /// every agent the grid hands back; the grid's job is to hand back a superset of the agents that
    /// gate can accept. That is what makes the result bit-identical to the all-pairs loop, and the two
    /// properties below are what make the superset claim hold.</para>
    ///
    /// <para><b>Coverage.</b> The caller passes a reach: a bound such that every pair its gate can
    /// accept has |dx| ≤ reach and |dy| ≤ reach. Cells are at least that wide, so such a pair is
    /// always in the same or an adjacent cell (cell indices are integer divisions of raw offsets,
    /// monotonic and exact), and the 3×3 block around an agent covers its whole search square.</para>
    ///
    /// <para><b>No wrapped distances.</b> FP64 multiplication saturates and addition wraps, so in the
    /// all-pairs loop a pair ≥ ~46 km apart can get a NEGATIVE <c>dx² + dy²</c> and be accepted as a
    /// neighbour — a pair no grid would ever offer. <see cref="Build"/> refuses (returns false, the
    /// caller falls back to the all-pairs loop) whenever the agents' bounding box is
    /// <see cref="MAX_EXTENT_RAW"/> or wider on either axis: below that every |dx|, |dy| &lt; 2^15 m,
    /// each square &lt; 2^30 and the sum &lt; 2^31 — no saturation, no wrap, and the gate means what it
    /// says. Behaviour on a huge map is therefore unchanged, only not accelerated.</para>
    ///
    /// <para><b>Deterministic and GC-0.</b> Cell indices come from raw FP64 integers only (no float);
    /// agents are placed by a stable counting sort, so inside a cell they stay in ascending index
    /// order; nothing is hashed. Buffers grow only when a larger agent count is first seen
    /// (<see cref="EnsureCapacity"/>), never per tick at a steady count.</para>
    /// </summary>
    internal sealed class FPNavAgentGrid
    {
        /// <summary>Bounding-box width (per axis) at which <see cref="Build"/> refuses: 2^15 m.</summary>
        internal const long MAX_EXTENT_RAW = 1L << 47;

        /// <summary>Largest reach the grid accepts (2^14 m); past it the caller brute-forces.</summary>
        internal const long MAX_REACH_RAW = 1L << 46;

        /// <summary>
        /// Slack a caller adds to an analytic reach (2^-12 m) to absorb truncation in the FP64
        /// products of its gate. A superset is harmless, so this is deliberately generous.
        /// </summary>
        internal static readonly FP64 REACH_MARGIN = FP64.FromRaw(1L << 20);

        private const int MIN_CELLS = 4096;
        private const int CELLS_PER_AGENT = 16;
        private const int MAX_CELLS = 1 << 20;

        private int[] _cellOf = Array.Empty<int>();     // per agent: its cell index
        private int[] _sorted = Array.Empty<int>();     // agent indices, by cell, ascending inside a cell
        private int[] _cellStart = Array.Empty<int>();  // cells + 1 entries: _sorted range of each cell

        private int _count;
        private int _width;
        private int _height;
        private long _cellRaw;
        private bool _built;

        public bool IsBuilt => _built;
        public int Count => _count;
        public int Width => _width;
        public int Height => _height;
        public FP64 CellSize => FP64.FromRaw(_cellRaw);

        /// <summary>Agent indices grouped by cell (see <see cref="CellStart"/>).</summary>
        public int[] Sorted => _sorted;

        /// <summary><c>Sorted[CellStart[c] .. CellStart[c + 1])</c> are the agents in cell <c>c = y·Width + x</c>.</summary>
        public int[] CellStart => _cellStart;

        public void Invalidate() => _built = false;

        /// <summary>Cell budget for <paramref name="agentCount"/> agents.</summary>
        internal static int MaxCellsFor(int agentCount)
        {
            long cells = (long)agentCount * CELLS_PER_AGENT;
            if (cells < MIN_CELLS) return MIN_CELLS;
            return cells > MAX_CELLS ? MAX_CELLS : (int)cells;
        }

        /// <summary>
        /// Sizes the buffers for <paramref name="agentCount"/> agents. Allocates only when the count
        /// exceeds every count seen before; call it once up front to keep the tick allocation-free.
        /// </summary>
        public void EnsureCapacity(int agentCount)
        {
            if (_cellOf.Length < agentCount)
            {
                int doubled = _cellOf.Length * 2;
                int n = agentCount > doubled ? agentCount : doubled;
                _cellOf = new int[n];
                _sorted = new int[n];
            }
            int cells = MaxCellsFor(agentCount) + 1;
            if (_cellStart.Length < cells)
                _cellStart = new int[cells];
        }

        /// <summary>
        /// Indexes <paramref name="positions"/>[0..<paramref name="count"/>). Returns false — and
        /// leaves the grid unbuilt — when it cannot guarantee the superset property (bounding box
        /// <see cref="MAX_EXTENT_RAW"/> or wider, reach negative or past <see cref="MAX_REACH_RAW"/>);
        /// the caller must then use its all-pairs loop.
        /// </summary>
        public bool Build(FPVector2[] positions, int count, FP64 reach)
        {
            _built = false;
            _count = 0;
            if (count <= 0)
                return false;

            long reachRaw = reach.RawValue;
            if (reachRaw < 0 || reachRaw > MAX_REACH_RAW)
                return false;

            long minX = long.MaxValue, maxX = long.MinValue;
            long minY = long.MaxValue, maxY = long.MinValue;
            for (int i = 0; i < count; i++)
            {
                long x = positions[i].x.RawValue;
                long y = positions[i].y.RawValue;
                if (x < minX) minX = x;
                if (x > maxX) maxX = x;
                if (y < minY) minY = y;
                if (y > maxY) maxY = y;
            }

            // max >= min, so the difference is exact as an unsigned value even across the sign.
            ulong extentX = unchecked((ulong)(maxX - minX));
            ulong extentY = unchecked((ulong)(maxY - minY));
            if (extentX >= MAX_EXTENT_RAW || extentY >= MAX_EXTENT_RAW)
                return false;

            EnsureCapacity(count);

            // Cell = reach, doubled until the cell budget holds. A cell wider than the reach keeps
            // the 3x3 block a superset; it only costs more candidates.
            long cell = reachRaw > 0 ? reachRaw : 1;
            long maxCells = MaxCellsFor(count);
            long w, h;
            while (true)
            {
                w = (long)(extentX / (ulong)cell) + 1;
                h = (long)(extentY / (ulong)cell) + 1;
                // Each factor first: both can be ~2^47 at a 1-raw cell, and their product would wrap.
                if (w <= maxCells && h <= maxCells && w * h <= maxCells)
                    break;
                cell <<= 1;
            }

            _width = (int)w;
            _height = (int)h;
            _cellRaw = cell;
            int cells = _width * _height;

            // Stable counting sort by cell: counts at [c + 1], prefix sums, fill in ascending agent
            // index (so each cell lists its agents in index order), then shift the starts back.
            int[] start = _cellStart;
            Array.Clear(start, 0, cells + 1);
            for (int i = 0; i < count; i++)
            {
                int cx = (int)((positions[i].x.RawValue - minX) / cell);
                int cy = (int)((positions[i].y.RawValue - minY) / cell);
                int c = cy * _width + cx;
                _cellOf[i] = c;
                start[c + 1]++;
            }
            for (int c = 0; c < cells; c++)
                start[c + 1] += start[c];
            for (int i = 0; i < count; i++)
                _sorted[start[_cellOf[i]]++] = i;
            for (int c = cells; c > 0; c--)
                start[c] = start[c - 1];
            start[0] = 0;

            _count = count;
            _built = true;
            return true;
        }

        /// <summary>
        /// Sorts <paramref name="values"/>[0..<paramref name="count"/>) ascending, in place, with no
        /// allocation: insertion sort for short runs (the usual neighbour-candidate count), heap sort
        /// past that so a pathological crowd stays O(k log k). Written out rather than
        /// <c>Array.Sort</c> because whether the BCL sort allocates is a runtime detail that differs
        /// between .NET, Mono and IL2CPP (see the same choice in <c>FPSpatialGrid</c>). With distinct
        /// values the result is the one ascending order, whatever the algorithm.
        /// </summary>
        internal static void SortAscending(int[] values, int count)
        {
            if (count < 2)
                return;

            if (count <= INSERTION_SORT_MAX)
            {
                for (int i = 1; i < count; i++)
                {
                    int v = values[i];
                    int j = i - 1;
                    while (j >= 0 && values[j] > v)
                    {
                        values[j + 1] = values[j];
                        j--;
                    }
                    values[j + 1] = v;
                }
                return;
            }

            for (int i = count / 2 - 1; i >= 0; i--)
                SiftDown(values, i, count);
            for (int end = count - 1; end > 0; end--)
            {
                int t = values[0];
                values[0] = values[end];
                values[end] = t;
                SiftDown(values, 0, end);
            }
        }

        private const int INSERTION_SORT_MAX = 32;

        private static void SiftDown(int[] values, int root, int count)
        {
            while (true)
            {
                int child = 2 * root + 1;
                if (child >= count)
                    return;
                if (child + 1 < count && values[child + 1] > values[child])
                    child++;
                if (values[root] >= values[child])
                    return;
                int t = values[root];
                values[root] = values[child];
                values[child] = t;
                root = child;
            }
        }

        /// <summary>
        /// The 3×3 block of cells around agent <paramref name="agentIdx"/>, clamped to the grid:
        /// columns [<paramref name="x0"/>, <paramref name="x1"/>], rows [<paramref name="y0"/>,
        /// <paramref name="y1"/>]. Cells of one row are contiguous in <see cref="Sorted"/>, so a row
        /// is the single range <c>CellStart[y·W + x0] .. CellStart[y·W + x1 + 1]</c>.
        /// </summary>
        public void GetBlock(int agentIdx, out int x0, out int x1, out int y0, out int y1)
        {
            int c = _cellOf[agentIdx];
            int cy = c / _width;
            int cx = c - cy * _width;
            x0 = cx > 0 ? cx - 1 : 0;
            x1 = cx + 1 < _width ? cx + 1 : _width - 1;
            y0 = cy > 0 ? cy - 1 : 0;
            y1 = cy + 1 < _height ? cy + 1 : _height - 1;
        }
    }
}
