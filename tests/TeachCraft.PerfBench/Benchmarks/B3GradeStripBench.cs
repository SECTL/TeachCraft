using System.Reflection;
using GradeStrip.App.ViewModels;
using GradeStrip.Core.Export;
using GradeStrip.Core.Import;
using GradeStrip.Core.Model;
using TeachCraft.PerfBench.Corpus;

namespace TeachCraft.PerfBench.Benchmarks;

public static class B3GradeStripBench
{
    private sealed record B3VmState(MainViewModel Vm, ExamData Data);
    private sealed record B3ExportState(string WorkDir, ExamData Data);

    public static void Register(BenchRunner runner)
    {
        // 1. OverviewReportImporter.IsReportFile on 3,000-row grade sheet
        runner.RunTimed(
            id: "B3_GradeStrip_IsReportFile",
            group: "B3-GradeStrip",
            name: "OverviewReportImporter.IsReportFile (3,000-row .xlsx)",
            unit: "files",
            itemsPerIteration: 1,
            defaultWarmup: 1,
            defaultIterations: 4,
            setupOnce: dir => GradeStripCorpus.WriteGradeSheet(dir),
            prepareIter: (_, _) => false,
            timedAction: (path, _) =>
            {
                LastIsReport = OverviewReportImporter.IsReportFile(path);
            },
            verifyAfterStop: (_, _) =>
            {
                BenchAssert.True(!LastIsReport, "B3_IsReportFile: expected false for grade sheet");
                return new BenchRunOutcome("IsReportFile == false");
            });

        // 2. GradeSheetImporter.Load (3,000 students x 20 classes x 10 subjects)
        runner.RunTimed(
            id: "B3_GradeStrip_Import",
            group: "B3-GradeStrip",
            name: "GradeSheetImporter.Load (3,000 students x 20 classes x 10 subjects)",
            unit: "students",
            itemsPerIteration: 3000,
            defaultWarmup: 1,
            defaultIterations: 3,
            setupOnce: dir => GradeStripCorpus.WriteGradeSheet(dir),
            prepareIter: (_, _) => 0,
            timedAction: (path, _) =>
            {
                LastExamData = GradeSheetImporter.Load(path);
            },
            verifyAfterStop: (_, _) =>
            {
                var data = LastExamData!;
                LastExamData = null;
                BenchAssert.Equal(3000, data.Students.Count, "B3_Import: Students.Count");
                BenchAssert.Equal(10, data.Subjects.Count, "B3_Import: Subjects.Count");
                BenchAssert.Equal(20, data.AvailableClasses.Count, "B3_Import: AvailableClasses.Count");
                return new BenchRunOutcome("3,000 students, 10 subjects, 20 classes",
                    new Dictionary<string, double>
                    {
                        ["students"] = data.Students.Count,
                        ["subjects"] = data.Subjects.Count,
                        ["classes"] = data.AvailableClasses.Count,
                    });
            });

        // 3. MainViewModel BuildOverview + OpenStudent (BuildDetail)
        runner.RunTimed(
            id: "B3_GradeStrip_OverviewAndDetail",
            group: "B3-GradeStrip",
            name: "MainViewModel (BuildOverview via ExcludeAbsent + OpenStudent)",
            unit: "students",
            itemsPerIteration: 3000,
            defaultWarmup: 1,
            defaultIterations: 5,
            setupOnce: dir =>
            {
                var path = GradeStripCorpus.WriteGradeSheet(dir);
                var data = GradeSheetImporter.Load(path);
                var vm = new MainViewModel();
                var flags = BindingFlags.NonPublic | BindingFlags.Instance;
                typeof(MainViewModel).GetMethod("CreateSession", flags)!.Invoke(vm, [path, data]);
                typeof(MainViewModel).GetMethod("ApplyActiveExamAndComparison", flags)!.Invoke(vm, null);
                return new B3VmState(vm, data);
            },
            prepareIter: (state, _) =>
            {
                if (state.Vm.Section != 0)
                    state.Vm.CloseDetail();
                return state.Vm.Students[0];
            },
            timedAction: (state, firstStudent) =>
            {
                state.Vm.ExcludeAbsent = !state.Vm.ExcludeAbsent;
                state.Vm.OpenStudent(firstStudent);
            },
            verifyAfterStop: (state, _) =>
            {
                BenchAssert.Equal(4, state.Vm.Kpis.Count, "B3_Overview: Kpis.Count");
                BenchAssert.Equal(10, state.Vm.SubjectStats.Count, "B3_Overview: SubjectStats.Count");
                BenchAssert.True(state.Vm.Detail is not null, "B3_Overview: Detail != null");
                state.Vm.CloseDetail();
                BenchAssert.Equal(3000, state.Vm.Students.Count, "B3_Overview: Students.Count");
                BenchAssert.Equal(50, state.Vm.VisibleStudents.Count, "B3_Overview: VisibleStudents.Count");
                return new BenchRunOutcome("Kpis=4, SubjectStats=10, Students=3000, Visible=50, Detail!=null");
            });

        // 4. ScoreStripExporter.Export (3,000 students -> 376 sheets)
        runner.RunTimed(
            id: "B3_GradeStrip_Export",
            group: "B3-GradeStrip",
            name: "ScoreStripExporter.Export (3,000 students -> 376 sheets)",
            unit: "sheets",
            itemsPerIteration: 376,
            defaultWarmup: 1,
            defaultIterations: 2,
            setupOnce: dir =>
            {
                var path = GradeStripCorpus.WriteGradeSheet(dir);
                var data = GradeSheetImporter.Load(path);
                return new B3ExportState(dir, data);
            },
            prepareIter: (state, iter) => Path.Combine(state.WorkDir, $"strips_{iter}.xlsx"),
            timedAction: (state, outPath) =>
            {
                LastExportResult = ScoreStripExporter.Export(state.Data, outPath);
            },
            verifyAfterStop: (_, outPath) =>
            {
                var res = LastExportResult!;
                LastExportResult = null;
                BenchAssert.Equal(3000, res.StudentCount, "B3_Export: StudentCount");
                BenchAssert.Equal(376, res.Sheets.Count, "B3_Export: Sheets.Count");
                var (sheetCount, _) = VerifyHelpers.VerifyXlsxFile(outPath, 376, "B3_Export");
                try { File.Delete(outPath); } catch { }
                return new BenchRunOutcome($"3,000 students, {sheetCount} verified sheets",
                    new Dictionary<string, double> { ["sheetCount"] = sheetCount });
            });
    }

    private static bool LastIsReport;
    private static ExamData? LastExamData;
    private static StripExportResult? LastExportResult;
}
