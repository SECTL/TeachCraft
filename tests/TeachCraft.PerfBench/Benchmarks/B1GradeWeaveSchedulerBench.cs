using GradeWeave.Core.Models;
using GradeWeave.Core.Scheduling;
using TeachCraft.PerfBench.Corpus;

namespace TeachCraft.PerfBench.Benchmarks;

public static class B1GradeWeaveSchedulerBench
{
    private sealed record SchedulerIterState(WeaveProject Project, ScheduleResult? Result);

    public static void Register(BenchRunner runner)
    {
        RunCase(runner, id: "B1_GradeWeave_20Classes",
            name: "WeaveScheduler.Generate (20 classes / 62 teachers / 694 lessons)",
            classes: 20, expectedTotal: 694, timeLimitSec: 12,
            defaultWarmup: 1, defaultIterations: 3);

        RunCase(runner, id: "B1_GradeWeave_40Classes",
            name: "WeaveScheduler.Generate (40 classes / 120 teachers / 1394 lessons)",
            classes: 40, expectedTotal: 1394, timeLimitSec: 20,
            defaultWarmup: 1, defaultIterations: 2);
    }

    private static void RunCase(
        BenchRunner runner,
        string id,
        string name,
        int classes,
        int expectedTotal,
        int timeLimitSec,
        int defaultWarmup,
        int defaultIterations)
    {
        string[]? referenceSignature = null;

        runner.RunTimed(
            id: id,
            group: "B1-GradeWeave-Scheduler",
            name: name,
            unit: "lessons",
            itemsPerIteration: expectedTotal,
            defaultWarmup: defaultWarmup,
            defaultIterations: defaultIterations,
            setupOnce: _ =>
            {
                var template = GradeWeaveCorpus.BuildScaleProject(classes);
                // Pre-check determinism across two identical-seed runs outside timed iterations
                var runA = template.Snapshot();
                var runB = template.Snapshot();
                var opts = new ScheduleOptions { RandomSeed = 20261026, TimeLimit = TimeSpan.FromSeconds(timeLimitSec) };
                var resA = new WeaveScheduler().Generate(runA, opts);
                var resB = new WeaveScheduler().Generate(runB, opts);
                BenchAssert.True(resA.Success && resB.Success, $"{id}: determinism pre-check failed");
                var sigA = SignatureOf(runA);
                var sigB = SignatureOf(runB);
                BenchAssert.True(sigA.SequenceEqual(sigB), $"{id}: non-deterministic placement across identical RandomSeed runs");
                referenceSignature = sigA;
                return template;
            },
            prepareIter: (template, _) => new SchedulerIterState(template.Snapshot(), null),
            timedAction: (_, iter) =>
            {
                var res = new WeaveScheduler().Generate(iter.Project, new ScheduleOptions
                {
                    RandomSeed = 20261026,
                    TimeLimit = TimeSpan.FromSeconds(timeLimitSec),
                });
                // Store result via project inspection (result validated below)
                if (!res.Success || res.PlacedCount != res.TotalCount)
                    throw new InvalidOperationException($"{id}: placed {res.PlacedCount}/{res.TotalCount}, unplaced={res.Unplaced.Count}");
            },
            verifyAfterStop: (_, iter) =>
            {
                var placedCount = iter.Project.Lessons.Count;
                BenchAssert.Equal(expectedTotal, placedCount, $"{id}: placed lesson count");
                var conflicts = new ConflictAnalyzer().Analyze(iter.Project);
                var hard = conflicts.Count(c => c.Kind is ConflictKind.TeacherClash
                    or ConflictKind.ClassClash
                    or ConflictKind.TeacherUnavailable
                    or ConflictKind.LayeredClash
                    or ConflictKind.HourMismatch
                    or ConflictKind.Unplaced);
                BenchAssert.Equal(0, hard, $"{id}: hard conflicts");
                var sig = SignatureOf(iter.Project);
                BenchAssert.True(referenceSignature is not null && sig.SequenceEqual(referenceSignature),
                    $"{id}: placement diverged from deterministic reference");

                return new BenchRunOutcome(
                    $"{classes} classes, {placedCount}/{expectedTotal} placed, 0 hard conflicts, deterministic",
                    new Dictionary<string, double>
                    {
                        ["classes"] = classes,
                        ["lessons"] = placedCount,
                        ["hardConflicts"] = hard,
                    });
            });
    }

    private static string[] SignatureOf(WeaveProject project) =>
        project.Lessons
            .OrderBy(l => l.ClassId, StringComparer.Ordinal)
            .ThenBy(l => l.DayIndex)
            .ThenBy(l => l.Period)
            .ThenBy(l => l.SubjectId, StringComparer.Ordinal)
            .ThenBy(l => l.TeacherId, StringComparer.Ordinal)
            .Select(l => $"{l.ClassId}|{l.DayIndex}|{l.Period}|{l.SubjectId}|{l.TeacherId}")
            .ToArray();
}
