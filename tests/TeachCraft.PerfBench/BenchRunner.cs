using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TeachCraft.PerfBench;

public sealed class BenchCliOptions
{
    public string? JsonPath { get; init; }
    public string? MarkdownPath { get; init; }
    public string? Filter { get; init; }
    public int? WarmupOverride { get; init; }
    public int? IterationsOverride { get; init; }
    public bool VerifyOnly { get; init; }

    public static BenchCliOptions Parse(string[] args)
    {
        string? jsonPath = null;
        string? mdPath = null;
        string? filter = null;
        int? warmup = null;
        int? iterations = null;
        var verifyOnly = false;

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--json" when i + 1 < args.Length:
                    jsonPath = args[++i];
                    break;
                case "--md" when i + 1 < args.Length:
                    mdPath = args[++i];
                    break;
                case "--filter" when i + 1 < args.Length:
                    filter = args[++i];
                    break;
                case "--warmup" when i + 1 < args.Length:
                    if (!int.TryParse(args[++i], CultureInfo.InvariantCulture, out var w) || w < 0)
                        throw new ArgumentException("Invalid --warmup value.");
                    warmup = w;
                    break;
                case "--iterations" when i + 1 < args.Length:
                    if (!int.TryParse(args[++i], CultureInfo.InvariantCulture, out var it) || it < 1)
                        throw new ArgumentException("Invalid --iterations value.");
                    iterations = it;
                    break;
                case "--verify-only":
                    verifyOnly = true;
                    break;
                default:
                    throw new ArgumentException($"Unknown or incomplete CLI argument: {args[i]}");
            }
        }

        return new BenchCliOptions
        {
            JsonPath = jsonPath,
            MarkdownPath = mdPath,
            Filter = filter,
            WarmupOverride = warmup,
            IterationsOverride = iterations,
            VerifyOnly = verifyOnly,
        };
    }
}

public sealed record BenchRunOutcome(
    string VerificationNote,
    IReadOnlyDictionary<string, double>? Counters = null);

public sealed record BenchmarkResult(
    string Id,
    string Group,
    string Name,
    string Unit,
    int ItemsPerIteration,
    int WarmupCount,
    int Iterations,
    double P50Ms,
    double P95Ms,
    double MinMs,
    double MaxMs,
    double MeanMs,
    double ItemsPerSec,
    long AllocatedBytesP50,
    double AllocatedBytesMean,
    long PeakWorkingSetBytes,
    Dictionary<string, double> Counters,
    bool Verified,
    string VerificationNote);

public sealed record BenchmarkSuiteReport(
    DateTimeOffset TimestampUtc,
    string MachineName,
    string OsDescription,
    string DotNetVersion,
    string BuildConfiguration,
    double TotalWallMs,
    bool AllPassed,
    IReadOnlyList<BenchmarkResult> Results);

public sealed class BenchRunner
{
    private readonly BenchCliOptions _options;
    private readonly List<BenchmarkResult> _results = [];

    public BenchRunner(BenchCliOptions options)
    {
        _options = options;
        ScratchRoot = Path.Combine(Path.GetTempPath(), $"TeachCraft.PerfBench_{Guid.NewGuid():N}");
        Directory.CreateDirectory(ScratchRoot);
    }

    public string ScratchRoot { get; }

    public IReadOnlyList<BenchmarkResult> Results => _results;

    public bool ShouldRun(string id, string group, string name)
    {
        if (string.IsNullOrWhiteSpace(_options.Filter)) return true;
        return id.Contains(_options.Filter, StringComparison.OrdinalIgnoreCase)
            || group.Contains(_options.Filter, StringComparison.OrdinalIgnoreCase)
            || name.Contains(_options.Filter, StringComparison.OrdinalIgnoreCase);
    }

    public string CreateScratchDirectory(string tag)
    {
        var dir = Path.Combine(ScratchRoot, $"{tag}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    public void Run<TState>(
        string id,
        string group,
        string name,
        string unit,
        int itemsPerIteration,
        int defaultWarmup,
        int defaultIterations,
        Func<string, TState> setupOnce,
        Func<TState, int, BenchRunOutcome> executeAndVerify,
        Action<TState>? cleanup = null)
    {
        if (!ShouldRun(id, group, name))
            return;

        var warmup = _options.VerifyOnly ? 0 : (_options.WarmupOverride ?? defaultWarmup);
        var iterations = _options.VerifyOnly ? 1 : (_options.IterationsOverride ?? defaultIterations);

        var workDir = CreateScratchDirectory(id);
        TState state = default!;
        try
        {
            state = setupOnce(workDir);

            for (var w = 0; w < warmup; w++)
            {
                _ = executeAndVerify(state, -w - 1);
                ForceGc();
            }

            var elapsedMs = new List<double>(iterations);
            var allocBytes = new List<long>(iterations);
            var mergedCounters = new Dictionary<string, double>(StringComparer.Ordinal);
            var lastNote = string.Empty;

            for (var i = 0; i < iterations; i++)
            {
                ForceGc();
                var allocBefore = GC.GetAllocatedBytesForCurrentThread();
                var sw = Stopwatch.StartNew();
                var outcome = executeAndVerify(state, i);
                sw.Stop();
                var allocAfter = GC.GetAllocatedBytesForCurrentThread();

                elapsedMs.Add(sw.Elapsed.TotalMilliseconds);
                allocBytes.Add(Math.Max(0, allocAfter - allocBefore));
                lastNote = outcome.VerificationNote;
                if (outcome.Counters is not null)
                {
                    foreach (var (k, v) in outcome.Counters)
                        mergedCounters[k] = v;
                }
            }

            elapsedMs.Sort();
            allocBytes.Sort();

            var p50Ms = Percentile(elapsedMs, 0.50);
            var p95Ms = Percentile(elapsedMs, 0.95);
            var minMs = elapsedMs[0];
            var maxMs = elapsedMs[^1];
            var meanMs = elapsedMs.Average();
            var itemsPerSec = itemsPerIteration > 0 && p50Ms > 0
                ? itemsPerIteration / (p50Ms / 1000.0)
                : 0.0;
            var allocP50 = (long)Math.Round(Percentile(allocBytes.Select(b => (double)b).ToList(), 0.50));
            var allocMean = allocBytes.Average();
            var peakWs = Process.GetCurrentProcess().PeakWorkingSet64;

            var result = new BenchmarkResult(
                id,
                group,
                name,
                unit,
                itemsPerIteration,
                warmup,
                iterations,
                Math.Round(p50Ms, 3),
                Math.Round(p95Ms, 3),
                Math.Round(minMs, 3),
                Math.Round(maxMs, 3),
                Math.Round(meanMs, 3),
                Math.Round(itemsPerSec, 2),
                allocP50,
                Math.Round(allocMean, 1),
                peakWs,
                mergedCounters,
                true,
                lastNote);

            _results.Add(result);
            Console.WriteLine(
                $"[PASS] {id,-30} p50={result.P50Ms,9:F2} ms | p95={result.P95Ms,9:F2} ms | alloc={result.AllocatedBytesP50 / (1024.0 * 1024.0),7:F2} MB | {lastNote}");
        }
        finally
        {
            if (state is not null && cleanup is not null)
            {
                try { cleanup(state); } catch { }
            }
            TryDeleteDirectory(workDir);
        }
    }

    public void RunTimed<TState, TIter>(
        string id,
        string group,
        string name,
        string unit,
        int itemsPerIteration,
        int defaultWarmup,
        int defaultIterations,
        Func<string, TState> setupOnce,
        Func<TState, int, TIter> prepareIter,
        Action<TState, TIter> timedAction,
        Func<TState, TIter, BenchRunOutcome> verifyAfterStop,
        Action<TState>? cleanup = null)
    {
        if (!ShouldRun(id, group, name))
            return;

        var warmup = _options.VerifyOnly ? 0 : (_options.WarmupOverride ?? defaultWarmup);
        var iterations = _options.VerifyOnly ? 1 : (_options.IterationsOverride ?? defaultIterations);

        var workDir = CreateScratchDirectory(id);
        TState state = default!;
        try
        {
            state = setupOnce(workDir);

            for (var w = 0; w < warmup; w++)
            {
                var iterState = prepareIter(state, -w - 1);
                timedAction(state, iterState);
                _ = verifyAfterStop(state, iterState);
                ForceGc();
            }

            var elapsedMs = new List<double>(iterations);
            var allocBytes = new List<long>(iterations);
            var mergedCounters = new Dictionary<string, double>(StringComparer.Ordinal);
            var lastNote = string.Empty;

            for (var i = 0; i < iterations; i++)
            {
                var iterState = prepareIter(state, i);
                ForceGc();
                var allocBefore = GC.GetAllocatedBytesForCurrentThread();
                var sw = Stopwatch.StartNew();
                timedAction(state, iterState);
                sw.Stop();
                var allocAfter = GC.GetAllocatedBytesForCurrentThread();

                var outcome = verifyAfterStop(state, iterState);
                elapsedMs.Add(sw.Elapsed.TotalMilliseconds);
                allocBytes.Add(Math.Max(0, allocAfter - allocBefore));
                lastNote = outcome.VerificationNote;
                if (outcome.Counters is not null)
                {
                    foreach (var (k, v) in outcome.Counters)
                        mergedCounters[k] = v;
                }
            }

            elapsedMs.Sort();
            allocBytes.Sort();

            var p50Ms = Percentile(elapsedMs, 0.50);
            var p95Ms = Percentile(elapsedMs, 0.95);
            var minMs = elapsedMs[0];
            var maxMs = elapsedMs[^1];
            var meanMs = elapsedMs.Average();
            var itemsPerSec = itemsPerIteration > 0 && p50Ms > 0
                ? itemsPerIteration / (p50Ms / 1000.0)
                : 0.0;
            var allocP50 = (long)Math.Round(Percentile(allocBytes.Select(b => (double)b).ToList(), 0.50));
            var allocMean = allocBytes.Average();
            var peakWs = Process.GetCurrentProcess().PeakWorkingSet64;

            var result = new BenchmarkResult(
                id,
                group,
                name,
                unit,
                itemsPerIteration,
                warmup,
                iterations,
                Math.Round(p50Ms, 3),
                Math.Round(p95Ms, 3),
                Math.Round(minMs, 3),
                Math.Round(maxMs, 3),
                Math.Round(meanMs, 3),
                Math.Round(itemsPerSec, 2),
                allocP50,
                Math.Round(allocMean, 1),
                peakWs,
                mergedCounters,
                true,
                lastNote);

            _results.Add(result);
            Console.WriteLine(
                $"[PASS] {id,-30} p50={result.P50Ms,9:F2} ms | p95={result.P95Ms,9:F2} ms | alloc={result.AllocatedBytesP50 / (1024.0 * 1024.0),7:F2} MB | {lastNote}");
        }
        finally
        {
            if (state is not null && cleanup is not null)
            {
                try { cleanup(state); } catch { }
            }
            TryDeleteDirectory(workDir);
        }
    }

    public BenchmarkSuiteReport BuildReport(double totalWallMs)
    {
#if DEBUG
        const string config = "Debug";
#else
        const string config = "Release";
#endif
        return new BenchmarkSuiteReport(
            DateTimeOffset.UtcNow,
            Environment.MachineName,
            RuntimeInformation.OSDescription,
            RuntimeInformation.FrameworkDescription,
            config,
            Math.Round(totalWallMs, 2),
            _results.Count > 0 && _results.All(r => r.Verified),
            _results);
    }

    public static void WriteJson(string path, BenchmarkSuiteReport report)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var json = JsonSerializer.Serialize(report, new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        });
        File.WriteAllText(path, json, new UTF8Encoding(false));
    }

    public static void WriteMarkdown(string path, BenchmarkSuiteReport report)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var sb = new StringBuilder();
        sb.AppendLine("# TeachCraft Performance Benchmark Baseline");
        sb.AppendLine();
        sb.AppendLine($"- **Timestamp (UTC)**: `{report.TimestampUtc:O}`");
        sb.AppendLine($"- **Configuration**: `{report.BuildConfiguration}`");
        sb.AppendLine($"- **Runtime**: `{report.DotNetVersion}` on `{report.OsDescription}`");
        sb.AppendLine($"- **Total Wall Time**: `{report.TotalWallMs:F1} ms` ({report.TotalWallMs / 1000.0:F2} s)");
        sb.AppendLine($"- **All Verified**: `{report.AllPassed}` ({report.Results.Count} benchmarks)");
        sb.AppendLine();
        sb.AppendLine("| ID | Group | Benchmark | Warmup / Iters | P50 (ms) | P95 (ms) | Min (ms) | Max (ms) | Throughput | Alloc P50 (MB) | Peak WS (MB) | Verification |");
        sb.AppendLine("|---|---|---|---|---:|---:|---:|---:|---:|---:|---:|---|");

        foreach (var r in report.Results)
        {
            var throughput = r.ItemsPerSec > 0 ? $"{r.ItemsPerSec:F1} {r.Unit}/s" : "—";
            var allocMb = r.AllocatedBytesP50 / (1024.0 * 1024.0);
            var peakMb = r.PeakWorkingSetBytes / (1024.0 * 1024.0);
            sb.AppendLine(
                $"| `{r.Id}` | {r.Group} | {r.Name} | {r.WarmupCount}/{r.Iterations} | {r.P50Ms:F2} | {r.P95Ms:F2} | {r.MinMs:F2} | {r.MaxMs:F2} | {throughput} | {allocMb:F2} | {peakMb:F1} | {(r.Verified ? "PASS" : "FAIL")}: {EscapeMd(r.VerificationNote)} |");
        }

        var withCounters = report.Results.Where(r => r.Counters.Count > 0).ToList();
        if (withCounters.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("## Custom Counters");
            sb.AppendLine();
            foreach (var r in withCounters)
            {
                var pairs = string.Join(", ", r.Counters.Select(kv => $"{kv.Key}={kv.Value:F0}"));
                sb.AppendLine($"- **`{r.Id}`**: {pairs}");
            }
        }

        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
    }

    public void CleanupRoot() => TryDeleteDirectory(ScratchRoot);

    private static string EscapeMd(string text) => text.Replace("|", "\\|").Replace("\r", "").Replace("\n", " ");

    private static void ForceGc()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    private static double Percentile(IReadOnlyList<double> sorted, double quantile)
    {
        if (sorted.Count == 0) return 0;
        if (sorted.Count == 1) return sorted[0];
        var pos = (sorted.Count - 1) * quantile;
        var lo = (int)Math.Floor(pos);
        var hi = (int)Math.Ceiling(pos);
        if (lo == hi) return sorted[lo];
        return sorted[lo] + (sorted[hi] - sorted[lo]) * (pos - lo);
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch
        {
        }
    }
}

public static class BenchAssert
{
    public static void True(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException($"Verification failed: {message}");
    }

    public static void Equal<T>(T expected, T actual, string context)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"Verification failed ({context}): expected={expected}, actual={actual}");
    }
}
