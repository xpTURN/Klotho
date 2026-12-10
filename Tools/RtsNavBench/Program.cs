using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace xpTURN.Klotho.RtsNavBench
{
    public static class Program
    {
        private const string Usage = @"RtsNavBench — headless Klotho navigation benchmark (RTS crowd through wall passages)

  --n <list>            unit counts, comma separated           (default 100,250,500,1000,2000)
  --ticks <int>         ticks per run                          (default 2000)
  --dt-ms <int>         tick length in ms                      (default 50)
  --warmup <int>        ticks excluded from timing stats       (default 50)
  --hash-every <int>    hash checkpoint period in ticks        (default 100)
  --seed <int>          spawn jitter seed                      (default 12345)
  --cell <int>          grid cell size, metres                 (default 4)
  --gap-cells <int>     passage width in cells                 (default 1)
  --passages <int>      number of passages                     (default 3)
  --resolve all|default collision-resolve pass over all N agents, or the library default 64
                                                               (default all)
  --probe-every <int>   avoidance-cost probe period, 0 = off   (default 0)
  --stuck-window <int>  ticks for the stuck check              (default 200)
  --stuck-dist <dm>     stuck if moved less than this, in decimetres (default 10 = 1 m)
  --out <dir>           output directory                       (default ./results)
  --determinism         determinism check for the first N: 2 runs in-process + 2 child processes
  --hash-out <file>     (internal) run the first N only, write its hash file, no CSV
  --quiet               no progress output";

        public static int Main(string[] args)
        {
            CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

            var sc = new Scenario();
            var o = new BenchOptions();
            var ns = new List<int> { 100, 250, 500, 1000, 2000 };
            string outDir = "results";
            bool determinism = false;
            string hashOut = null;

            try
            {
                for (int i = 0; i < args.Length; i++)
                {
                    string a = args[i];
                    string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{a} needs a value");
                    int NextInt() => int.Parse(Next(), CultureInfo.InvariantCulture);
                    switch (a)
                    {
                        case "--n": ns = Next().Split(',', StringSplitOptions.RemoveEmptyEntries).Select(s => int.Parse(s.Trim())).ToList(); break;
                        case "--ticks": o.Ticks = NextInt(); break;
                        case "--dt-ms": o.DeltaTimeMs = NextInt(); break;
                        case "--warmup": o.Warmup = NextInt(); break;
                        case "--hash-every": o.HashEvery = NextInt(); break;
                        case "--seed": sc.Seed = NextInt(); break;
                        case "--cell": sc.CellSize = NextInt(); break;
                        case "--gap-cells": sc.GapCells = NextInt(); break;
                        case "--passages": sc.Passages = NextInt(); break;
                        case "--resolve":
                            string r = Next();
                            if (r == "all") o.ResolveAll = true;
                            else if (r == "default") o.ResolveAll = false;
                            else throw new ArgumentException("--resolve all|default");
                            break;
                        case "--probe-every": o.ProbeEvery = NextInt(); break;
                        case "--stuck-window": o.StuckWindow = NextInt(); break;
                        case "--stuck-dist": o.StuckDistDm = NextInt(); break;
                        case "--out": outDir = Next(); break;
                        case "--determinism": determinism = true; break;
                        case "--hash-out": hashOut = Next(); break;
                        case "--quiet": o.Progress = false; break;
                        case "-h": case "--help": Console.WriteLine(Usage); return 0;
                        default: throw new ArgumentException($"unknown argument {a}");
                    }
                }
                // Keep the field ~200 m whatever the cell size; the wall column stays in the middle.
                sc.Cols = 200 / sc.CellSize | 1;
                sc.Rows = 200 / sc.CellSize;
                if (ns.Count == 0 || ns.Any(x => x < 2)) throw new ArgumentException("--n must list counts >= 2");
            }
            catch (Exception e) when (e is ArgumentException || e is FormatException)
            {
                Console.Error.WriteLine(e.Message);
                Console.Error.WriteLine(Usage);
                return 2;
            }

            if (hashOut != null)
            {
                o.Progress = false;
                var res = BenchRun.Run(sc, ns[0], o);
                WriteHashFile(hashOut, sc, o, res);
                return 0;
            }

#if DEBUG
            Console.Error.WriteLine("WARNING: Debug build — timings are not representative. Use -c Release.");
#endif
            Directory.CreateDirectory(outDir);
            PrintHeader(sc, o);
            return determinism ? Determinism(sc, o, ns[0], outDir, args) : Bench(sc, o, ns, outDir);
        }

        // ───────────────────────────── benchmark mode ─────────────────────────────

        private static int Bench(Scenario sc, BenchOptions o, List<int> ns, string outDir)
        {
            string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            string csvPath = Path.Combine(outDir, $"results-{Environment.MachineName}-{stamp}.csv");
            var csv = new StringBuilder();
            csv.AppendLine("machine,os,n,ticks,dt_ms,triangles,obstacle_segs,resolve_max_agents,tick1_ms,mean_ms,p50_ms,p95_ms,max_ms," +
                           "probe_avoid_agents_ms,probe_tick_mean_ms,avoid_share,arrived,moving,path_failed,blocked,other,stuck," +
                           "collision_truncated,obst_line_overflow,wall_s,final_frame_hash,final_nav_hash");

            Console.WriteLine();
            Console.WriteLine("     N | tick1 ms |  mean ms |   p95 ms |   max ms | avoid~ms  share | arrived  moving  failed blocked  stuck | final frame hash");
            Console.WriteLine("-------+----------+----------+----------+----------+----------------+---------------------------------------+-----------------");

            foreach (int n in ns)
            {
                var r = BenchRun.Run(sc, n, o);
                double share = double.IsNaN(r.ProbeAgentAvoidMs) ? double.NaN : r.ProbeAgentAvoidMs / r.ProbeTickMeanMs;
                Console.WriteLine($"{n,6} | {r.Tick1Ms,8:F2} | {r.MeanMs,8:F3} | {r.P95Ms,8:F3} | {r.MaxMs,8:F3} | {Fmt(r.ProbeAgentAvoidMs, "F3"),8} {Fmt(share * 100, "F0"),4}% |" +
                                  $" {r.Arrived,7} {r.Moving,7} {r.PathFailed,7} {r.Blocked,7} {r.Stuck,6} | {r.Final.FrameHash:X16}");

                csv.Append(string.Join(",",
                    Environment.MachineName, Quote(System.Runtime.InteropServices.RuntimeInformation.OSDescription),
                    n, o.Ticks, o.DeltaTimeMs, r.Triangles, r.ObstacleSegments, o.ResolveAll ? n : 64,
                    F(r.Tick1Ms), F(r.MeanMs), F(r.P50Ms), F(r.P95Ms), F(r.MaxMs),
                    F(r.ProbeAgentAvoidMs), F(r.ProbeTickMeanMs), F(share),
                    r.Arrived, r.Moving, r.PathFailed, r.Blocked, r.Other, r.Stuck,
                    r.CollisionTruncated, r.ObstLineOverflow, F(r.WallSeconds),
                    $"0x{r.Final.FrameHash:X16}", $"0x{r.Final.NavHash:X16}"));
                csv.AppendLine();
                File.WriteAllText(csvPath, csv.ToString()); // rewrite after every N: partial results survive Ctrl+C

                WriteHashFile(Path.Combine(outDir, $"hashes-N{n}.txt"), sc, o, r);
                if (r.CollisionTruncated > 0 || r.ObstLineOverflow > 0)
                    Console.WriteLine($"       note: collision-resolve truncated {r.CollisionTruncated} agent-ticks, obstacle-line overflow {r.ObstLineOverflow}");
            }

            Console.WriteLine();
            Console.WriteLine($"CSV:    {Path.GetFullPath(csvPath)}");
            Console.WriteLine($"Hashes: {Path.GetFullPath(outDir)}{Path.DirectorySeparatorChar}hashes-N<N>.txt");
            return 0;
        }

        // ───────────────────────────── determinism mode ─────────────────────────────

        private static int Determinism(Scenario sc, BenchOptions o, int n, string outDir, string[] originalArgs)
        {
            Console.WriteLine($"Determinism check, N={n}");
            var runs = new List<(string name, List<HashPoint> hashes)>();

            for (int k = 1; k <= 2; k++)
            {
                var r = BenchRun.Run(sc, n, o);
                runs.Add(($"in-process #{k}", r.Hashes));
                Console.WriteLine($"  in-process #{k}: final frame 0x{r.Final.FrameHash:X16} nav 0x{r.Final.NavHash:X16}  ({r.WallSeconds:F1}s)");
            }

            // Child processes: same options, but the avoidance probe OFF — so a match also proves the
            // probe (which calls into FPNavAvoidance outside Update) does not perturb the simulation.
            var childArgs = new List<string>();
            for (int i = 0; i < originalArgs.Length; i++)
            {
                string a = originalArgs[i];
                if (a == "--determinism" || a == "--quiet") continue;
                if (a == "--n" || a == "--out" || a == "--probe-every" || a == "--hash-out") { i++; continue; }
                childArgs.Add(a);
            }
            childArgs.Add("--n"); childArgs.Add(n.ToString());
            childArgs.Add("--probe-every"); childArgs.Add("0");

            for (int k = 1; k <= 2; k++)
            {
                string file = Path.Combine(outDir, $"hashes-N{n}-proc{k}.txt");
                var sw = Stopwatch.StartNew();
                int code = RunChild(childArgs.Concat(new[] { "--hash-out", file }).ToList());
                if (code != 0)
                {
                    Console.WriteLine($"  child process #{k} failed with exit code {code}");
                    return 1;
                }
                var hashes = ReadHashFile(file);
                runs.Add(($"process #{k}", hashes));
                var f = hashes[hashes.Count - 1];
                Console.WriteLine($"  process #{k}:    final frame 0x{f.FrameHash:X16} nav 0x{f.NavHash:X16}  ({sw.Elapsed.TotalSeconds:F1}s)  {file}");
            }

            bool ok = true;
            var baseline = runs[0];
            for (int k = 1; k < runs.Count; k++)
            {
                string diff = FirstDivergence(baseline.hashes, runs[k].hashes);
                if (diff == null)
                    Console.WriteLine($"  {baseline.name} vs {runs[k].name}: IDENTICAL ({baseline.hashes.Count} checkpoints)");
                else
                {
                    ok = false;
                    Console.WriteLine($"  {baseline.name} vs {runs[k].name}: DIVERGED — {diff}");
                }
            }
            Console.WriteLine(ok ? "DETERMINISM: PASS" : "DETERMINISM: FAIL");
            return ok ? 0 : 1;
        }

        private static string FirstDivergence(List<HashPoint> a, List<HashPoint> b)
        {
            int m = Math.Min(a.Count, b.Count);
            for (int i = 0; i < m; i++)
            {
                if (a[i].Tick != b[i].Tick)
                    return $"checkpoint #{i} tick mismatch ({a[i].Tick} vs {b[i].Tick})";
                if (a[i].FrameHash != b[i].FrameHash || a[i].NavHash != b[i].NavHash)
                    return $"first diverging checkpoint tick {a[i].Tick} (previous checkpoint " +
                           $"{(i > 0 ? a[i - 1].Tick.ToString() : "none")} matched): {a[i]} vs {b[i]}";
            }
            return a.Count == b.Count ? null : $"checkpoint count differs ({a.Count} vs {b.Count})";
        }

        private static int RunChild(List<string> args)
        {
            // Under `dotnet run` / `dotnet RtsNavBench.dll` the process is the dotnet host: re-launch
            // through it with our dll; for the apphost (RtsNavBench.exe) launch it directly.
            string self = Environment.ProcessPath;
            var psi = new ProcessStartInfo { UseShellExecute = false };
            if (Path.GetFileNameWithoutExtension(self).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            {
                psi.FileName = self;
                psi.ArgumentList.Add(typeof(Program).Assembly.Location);
            }
            else psi.FileName = self;
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            p.WaitForExit();
            return p.ExitCode;
        }

        // ───────────────────────────── hash files ─────────────────────────────

        // Machine-independent content only (no host name / timestamp / timings), so two machines'
        // files compare with a plain `diff` / `fc`.
        private static void WriteHashFile(string path, Scenario sc, BenchOptions o, BenchResult r)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"# RtsNavBench N={r.N} ticks={o.Ticks} dt_ms={o.DeltaTimeMs} seed={sc.Seed} cell={sc.CellSize} " +
                          $"gap_cells={sc.GapCells} passages={sc.Passages} resolve={(o.ResolveAll ? "all" : "default")} triangles={r.Triangles}");
            sb.AppendLine("# tick frame_hash nav_hash");
            foreach (var h in r.Hashes) sb.AppendLine(h.ToString());
            File.WriteAllText(path, sb.ToString());
        }

        private static List<HashPoint> ReadHashFile(string path)
        {
            var list = new List<HashPoint>();
            foreach (var line in File.ReadAllLines(path))
            {
                if (line.Length == 0 || line[0] == '#') continue;
                var p = line.Split(' ');
                list.Add(new HashPoint
                {
                    Tick = int.Parse(p[0], CultureInfo.InvariantCulture),
                    FrameHash = Convert.ToUInt64(p[1], 16),
                    NavHash = Convert.ToUInt64(p[2], 16),
                });
            }
            return list;
        }

        // ───────────────────────────── misc ─────────────────────────────

        private static void PrintHeader(Scenario sc, BenchOptions o)
        {
            Console.WriteLine($"RtsNavBench | {Environment.MachineName} | {System.Runtime.InteropServices.RuntimeInformation.OSDescription} | " +
                              $".NET {Environment.Version} | {Environment.ProcessorCount} logical CPUs");
            Console.WriteLine($"map: {sc.Describe()}");
            Console.WriteLine($"ticks {o.Ticks} x {o.DeltaTimeMs} ms, warmup {o.Warmup}, seed {sc.Seed}, collision resolve over " +
                              $"{(o.ResolveAll ? "all N agents" : "first 64 agents (library default)")}, " +
                              $"stuck = Moving and moved < {o.StuckDistDm / 10.0:F1} m in last {o.StuckWindow} ticks");
        }

        private static string F(double v) => double.IsNaN(v) ? "" : v.ToString("0.####", CultureInfo.InvariantCulture);
        private static string Fmt(double v, string f) => double.IsNaN(v) ? "-" : v.ToString(f, CultureInfo.InvariantCulture);
        private static string Quote(string s) => "\"" + s.Replace("\"", "\"\"") + "\"";
    }
}
