using GradeWeave.Core.Export;
using GradeWeave.Core.Import;
using GradeWeave.Core.Models;
using GradeWeave.Core.Scheduling;
using GradeWeave.Core.Timetable;
using TeachCraft.PerfBench.Corpus;

namespace TeachCraft.PerfBench.Benchmarks;

public static class B2GradeWeaveIoBench
{
    private sealed record B2State(string WorkDir, string WorkbookPath, WeaveProject ScheduledProject, List<WeaveConflict> Conflicts);

    public static void Register(BenchRunner runner)
    {
        runner.RunTimed(
            id: "B2_GradeWeave_Import",
            group: "B2-GradeWeave-IO",
            name: "WeaveWorkbookImporter.Import (20 classes / 62 teachers / 694 lessons)",
            unit: "lessons",
            itemsPerIteration: 694,
            defaultWarmup: 1,
            defaultIterations: 4,
            setupOnce: dir =>
            {
                var path = GradeWeaveCorpus.WriteWeaveWorkbook(dir);
                return path;
            },
            prepareIter: (_, _) => (WeaveImportResult?)null,
            timedAction: (path, _) =>
            {
                var res = new WeaveWorkbookImporter().Import(path);
                LastImportResult = res;
            },
            verifyAfterStop: (_, _) =>
            {
                var res = LastImportResult!;
                LastImportResult = null;
                BenchAssert.Equal(20, res.Project.Classes.Count, "B2_Import: Classes");
                BenchAssert.Equal(62, res.Project.Teachers.Count, "B2_Import: Teachers");
                BenchAssert.Equal(694, res.Project.Assignments.Sum(a => a.WeeklyHours), "B2_Import: WeeklyHours");
                return new BenchRunOutcome(
                    $"20 classes, 62 teachers, {res.Project.Lessons.Count} baseline lessons");
            });

        runner.RunTimed(
            id: "B2_GradeWeave_ConflictAnalyze",
            group: "B2-GradeWeave-IO",
            name: "ConflictAnalyzer.Analyze (20 classes / 694 lessons)",
            unit: "lessons",
            itemsPerIteration: 694,
            defaultWarmup: 1,
            defaultIterations: 10,
            setupOnce: dir =>
            {
                var path = GradeWeaveCorpus.WriteWeaveWorkbook(dir);
                var imported = new WeaveWorkbookImporter().Import(path);
                imported.Project.Timetable ??= WeaveTimetables.CreateDefault();
                TimetableService.Confirm(imported.Project);
                var sched = new WeaveScheduler().Generate(imported.Project, new ScheduleOptions { RandomSeed = 20261026 });
                BenchAssert.True(sched.Success, "B2 setup schedule failed");
                return imported.Project;
            },
            prepareIter: (_, _) => 0,
            timedAction: (proj, _) =>
            {
                LastConflicts = new ConflictAnalyzer().Analyze(proj);
            },
            verifyAfterStop: (_, _) =>
            {
                var conflicts = LastConflicts!;
                LastConflicts = null;
                var hard = conflicts.Count(c => c.Kind is ConflictKind.TeacherClash
                    or ConflictKind.ClassClash
                    or ConflictKind.TeacherUnavailable
                    or ConflictKind.LayeredClash
                    or ConflictKind.HourMismatch
                    or ConflictKind.Unplaced);
                BenchAssert.Equal(0, hard, "B2_ConflictAnalyze: hard conflicts");
                return new BenchRunOutcome($"total={conflicts.Count}, hard={hard}",
                    new Dictionary<string, double> { ["totalConflicts"] = conflicts.Count, ["hardConflicts"] = hard });
            });

        RegisterExport(runner, "B2_GradeWeave_Export_Software", WeaveExportStyle.Software, expectedSheets: 88);
        RegisterExport(runner, "B2_GradeWeave_Export_Reference", WeaveExportStyle.Reference, expectedSheets: 88);
    }

    private static WeaveImportResult? LastImportResult;
    private static List<WeaveConflict>? LastConflicts;

    private static void RegisterExport(BenchRunner runner, string id, WeaveExportStyle style, int? expectedSheets)
    {
        runner.RunTimed(
            id: id,
            group: "B2-GradeWeave-IO",
            name: $"WeaveExcelExporter.Export ({style})",
            unit: "sheets",
            itemsPerIteration: expectedSheets ?? 85,
            defaultWarmup: 1,
            defaultIterations: 3,
            setupOnce: dir =>
            {
                var path = GradeWeaveCorpus.WriteWeaveWorkbook(dir);
                var imported = new WeaveWorkbookImporter().Import(path);
                imported.Project.Timetable ??= WeaveTimetables.CreateDefault();
                TimetableService.Confirm(imported.Project);
                var sched = new WeaveScheduler().Generate(imported.Project, new ScheduleOptions { RandomSeed = 20261026 });
                BenchAssert.True(sched.Success, $"{id} setup schedule failed");
                var conflicts = new ConflictAnalyzer().Analyze(imported.Project);
                return new B2State(dir, path, imported.Project, conflicts);
            },
            prepareIter: (state, iter) => Path.Combine(state.WorkDir, $"export_{style}_{iter}.xlsx"),
            timedAction: (state, outPath) =>
            {
                new WeaveExcelExporter().Export(state.ScheduledProject, state.Conflicts, outPath, new ExportOptions
                {
                    Style = style,
                });
            },
            verifyAfterStop: (_, outPath) =>
            {
                var (sheetCount, _) = VerifyHelpers.VerifyXlsxFile(outPath, expectedSheets, id);
                try { File.Delete(outPath); } catch { }
                return new BenchRunOutcome($"{sheetCount} non-empty sheets ({style})",
                    new Dictionary<string, double> { ["sheetCount"] = sheetCount });
            });
    }
}
