using ClassBlock.Core.Import;
using ClassBlock.Core.Models;
using ClassBlock.Core.Rendering;
using ClassBlock.Core.Timetable;
using MeetRoster.Core.Export;
using MeetRoster.Core.Import;
using MeetRoster.Core.Models;
using SeatGrid.Core.Export;
using SeatGrid.Core.Models;
using SeatGrid.Core.Rendering;
using SeatGrid.Core.Seating;
using TeachCraft.App.Cloud;
using TeachCraft.App.ControlCenter;
using TeachCraft.App.ViewModels;
using TeachCraft.Core.Cloud;
using TeachCraft.Core.Integrations;
using TeachCraft.Core.Oobe;
using TeachCraft.Core.Updating;
using TeachCraft.PerfBench.Corpus;

namespace TeachCraft.PerfBench.Benchmarks;

public static class B7AppSuiteAndHostBench
{
    private sealed record ClassBlockRenderSetup(string WorkDir, MasterSchedule Master);
    private sealed record MeetBuildSetup(string WorkDir, MeetProject Project, MeetExportOptions Options);

    public static void Register(BenchRunner runner)
    {
        // 1. ClassBlock Import
        runner.RunTimed(
            id: "B7_ClassBlock_Import",
            group: "B7-AppsAndHost",
            name: "MasterScheduleImporter.Import (20-class master .xlsx)",
            unit: "classes",
            itemsPerIteration: 20,
            defaultWarmup: 1,
            defaultIterations: 4,
            setupOnce: dir => AppSuiteCorpus.WriteClassBlockMaster(dir, 20),
            prepareIter: (_, _) => 0,
            timedAction: (path, _) => LastMaster = MasterScheduleImporter.Import(path),
            verifyAfterStop: (_, _) =>
            {
                var m = LastMaster!;
                LastMaster = null;
                BenchAssert.Equal(20, m.Classes.Count, "B7_ClassBlock_Import: Classes.Count");
                return new BenchRunOutcome("20 classes imported");
            });

        // 2. ClassBlock Build + RenderPngBytes (x20) + RenderPdf (x1)
        runner.RunTimed(
            id: "B7_ClassBlock_BuildAndRender",
            group: "B7-AppsAndHost",
            name: "ClassBlock (20x TimetableBuilder.Build + RenderPngBytes + 1x RenderPdf)",
            unit: "classes",
            itemsPerIteration: 20,
            defaultWarmup: 1,
            defaultIterations: 2,
            setupOnce: dir =>
            {
                var xlsx = AppSuiteCorpus.WriteClassBlockMaster(dir, 20);
                var master = MasterScheduleImporter.Import(xlsx);
                return new ClassBlockRenderSetup(dir, master);
            },
            prepareIter: (s, iter) => (
                PdfPath: Path.Combine(s.WorkDir, $"cb_{iter}.pdf"),
                Pngs: new List<byte[]>(20)),
            timedAction: (s, iter) =>
            {
                ClassTimetable? first = null;
                foreach (var cls in s.Master.Classes)
                {
                    var tt = TimetableBuilder.Build(s.Master, cls.Key);
                    first ??= tt;
                    iter.Pngs.Add(TimetableRenderer.RenderPngBytes(tt, 2.2f));
                }
                TimetableRenderer.RenderPdf(first!, iter.PdfPath, string.Empty);
            },
            verifyAfterStop: (_, iter) =>
            {
                BenchAssert.Equal(20, iter.Pngs.Count, "B7_ClassBlock_Render: PNG count");
                foreach (var png in iter.Pngs) VerifyHelpers.VerifyPngBytes(png, "B7_ClassBlock_Render");
                VerifyHelpers.VerifyPdfFile(iter.PdfPath, 1, "B7_ClassBlock_RenderPdf");
                try { File.Delete(iter.PdfPath); } catch { }
                return new BenchRunOutcome("20 PNGs + 1-page PDF verified");
            });

        // 3. MeetRoster Import (60 classes x 30 athletes)
        runner.RunTimed(
            id: "B7_MeetRoster_Import",
            group: "B7-AppsAndHost",
            name: "OrderBookImporter.Import (60 classes x 30 athletes)",
            unit: "athletes",
            itemsPerIteration: 1800,
            defaultWarmup: 1,
            defaultIterations: 3,
            setupOnce: dir => AppSuiteCorpus.WriteMeetOrderBook(dir, 60),
            prepareIter: (_, _) => 0,
            timedAction: (path, _) => LastMeetImport = OrderBookImporter.Import(path),
            verifyAfterStop: (_, _) =>
            {
                var res = LastMeetImport!;
                LastMeetImport = null;
                BenchAssert.Equal(60, res.Project.Classes.Count, "B7_MeetRoster_Import: Classes");
                BenchAssert.Equal(1800, res.Project.Classes.Sum(c => c.Athletes.Count), "B7_MeetRoster_Import: Athletes");
                return new BenchRunOutcome("60 classes, 1,800 athletes imported");
            });

        // 4a. MeetRoster Build + RenderPreviewPages(1)
        runner.RunTimed(
            id: "B7_MeetRoster_BuildAndPreview",
            group: "B7-AppsAndHost",
            name: "MeetRoster (MeetExportBuilder.Build + RenderPreviewPages(1))",
            unit: "classes",
            itemsPerIteration: 60,
            defaultWarmup: 1,
            defaultIterations: 3,
            setupOnce: dir =>
            {
                var xlsx = AppSuiteCorpus.WriteMeetOrderBook(dir, 60);
                var imp = OrderBookImporter.Import(xlsx);
                return new MeetBuildSetup(dir, imp.Project, new MeetExportOptions());
            },
            prepareIter: (_, _) => 0,
            timedAction: (s, _) =>
            {
                var summaries = MeetExportBuilder.Build(s.Project, s.Options);
                var previews = MeetPdfExporter.RenderPreviewPages(s.Project, summaries, s.Options, 1);
                LastMeetPreviews = previews;
                LastMeetSummaryCount = summaries.Count;
            },
            verifyAfterStop: (_, _) =>
            {
                var previews = LastMeetPreviews!;
                var summaryCount = LastMeetSummaryCount;
                LastMeetPreviews = null;
                BenchAssert.Equal(60, summaryCount, "B7_MeetRoster_BuildAndPreview: summaries");
                BenchAssert.Equal(1, previews.Count, "B7_MeetRoster_BuildAndPreview: preview pages");
                VerifyHelpers.VerifyPngBytes(previews[0], "B7_MeetRoster_BuildAndPreview: preview");
                return new BenchRunOutcome("60 summaries, 1 preview PNG verified");
            });

        // 4b. MeetRoster Full PDF Export (60 classes -> 107-page handbook PDF)
        runner.RunTimed(
            id: "B7_MeetRoster_ExportPdf",
            group: "B7-AppsAndHost",
            name: "MeetPdfExporter.Export (60 classes -> multi-page handbook PDF)",
            unit: "classes",
            itemsPerIteration: 60,
            defaultWarmup: 0,
            defaultIterations: 1,
            setupOnce: dir =>
            {
                var xlsx = AppSuiteCorpus.WriteMeetOrderBook(dir, 60);
                var imp = OrderBookImporter.Import(xlsx);
                return new MeetBuildSetup(dir, imp.Project, new MeetExportOptions());
            },
            prepareIter: (s, iter) => Path.Combine(s.WorkDir, $"meet_{iter}.pdf"),
            timedAction: (s, pdfPath) =>
            {
                MeetPdfExporter.Export(s.Project, s.Options, pdfPath);
            },
            verifyAfterStop: (_, pdfPath) =>
            {
                var pages = VerifyHelpers.VerifyPdfFile(pdfPath, null, "B7_MeetRoster_ExportPdf");
                try { File.Delete(pdfPath); } catch { }
                return new BenchRunOutcome($"{pages}-page handbook PDF verified",
                    new Dictionary<string, double> { ["pdfPages"] = pages });
            });

        // 5. SeatGrid Arrange + Compose + RenderPngBytes + ExportSeatChart
        runner.RunTimed(
            id: "B7_SeatGrid_All",
            group: "B7-AppsAndHost",
            name: "SeatGrid (56 students: Arrange + Compose + RenderPngBytes + ExcelExport)",
            unit: "students",
            itemsPerIteration: 56,
            defaultWarmup: 1,
            defaultIterations: 5,
            setupOnce: dir => (
                Dir: dir,
                Students: AppSuiteCorpus.BuildSeatGridStudents(56),
                Settings: new SeatChartSettings { Groups = 4, Rows = 7, Columns = 2, MentorEnabled = true },
                Constraints: new ArrangeConstraints { Seed = 20261209, MentorEnabled = true }),
            prepareIter: (s, iter) => Path.Combine(s.Dir, $"seat_{iter}.xlsx"),
            timedAction: (s, outXlsx) =>
            {
                var layout = s.Settings.GetLayout();
                var res = SeatingEngine.Arrange(s.Students, layout, ArrangeMode.ScoreSnake, s.Constraints);
                var doc = SeatChartComposer.Compose(s.Settings, res.Assignments, s.Students.Count);
                var png = SeatChartRenderer.RenderPngBytes(doc, 2.0);
                SeatChartExcelExporter.ExportSeatChart(doc, res.Assignments, s.Students, outXlsx, string.Empty, s.Constraints);
                LastSeatResult = (res.Assignments.Count, png);
            },
            verifyAfterStop: (_, outXlsx) =>
            {
                var (placed, png) = LastSeatResult;
                BenchAssert.Equal(56, placed, "B7_SeatGrid: placed count");
                VerifyHelpers.VerifyPngBytes(png, "B7_SeatGrid: PNG");
                var (sheets, _) = VerifyHelpers.VerifyXlsxFile(outXlsx, null, "B7_SeatGrid: xlsx");
                try { File.Delete(outXlsx); } catch { }
                return new BenchRunOutcome($"56/56 seated, PNG + {sheets}-sheet xlsx verified");
            });

        // 6. Main Host Startup Settings Load + 50-keystroke SearchText Sweep + ResultBrush
        runner.RunTimed(
            id: "B7_MainHost_StartupAndSearch",
            group: "B7-AppsAndHost",
            name: "TeachCraft.App MainViewModel (isolated settings load + 50-keystroke SearchText + ResultBrush)",
            unit: "queries",
            itemsPerIteration: 50,
            defaultWarmup: 1,
            defaultIterations: 5,
            setupOnce: dir =>
            {
                var appDir = Path.Combine(dir, "host_appdata");
                Directory.CreateDirectory(appDir);
                return appDir;
            },
            prepareIter: (_, _) => (Vm: (TeachCraft.App.ViewModels.MainViewModel?)null, Counts: new List<int>(50), BrushOk: true),
            timedAction: (appDir, iter) =>
            {
                var updateStore = new UpdateStateStore(Path.Combine(appDir, "Update"));
                var cloud = CloudWiring.Create(false, SectlPlatformDefaults.ClientId, SectlPlatformDefaults.RedirectUri,
                    appDataRoot: Path.Combine(appDir, "Cloud"));
                var control = ControlWiring.Create(false, "1.48.0",
                    appDataRoot: Path.Combine(appDir, "Control"));
                var vm = new TeachCraft.App.ViewModels.MainViewModel(
                    identity: BuildIdentity.Parse("1.48.0.sc.win-x64"),
                    installInfo: new InstallInfo(InstallKind.PortableZip, AppContext.BaseDirectory, "sc", "win-x64"),
                    stateStore: updateStore,
                    oobeStateStore: new NoopOobeStateStore(),
                    showOobe: false,
                    cloudRuntime: cloud,
                    controlRuntime: control,
                    workBuddyIntegrator: new WorkBuddyIntegrator(launcher: new NoopWorkBuddyLauncher()));

                string[] queries = ["p", "pd", "pdf", "pdf ", "word", "", "图", "图片", "水", "水印",
                    "excel", "班", "奖", "奖状", "排版", "压缩", "合并", "拆分", "名单", "",
                    "grade", "seat", "weave", "meet", "work", "", "a", "b", "c", "d",
                    "p", "pd", "pdf", "", "分晓", "归位", "时序", "织序", "竞名", "辑册",
                    "1", "2", "3", "4", "5", "6", "7", "8", "9", ""];
                var counts = new List<int>(queries.Length);
                var brushOk = true;
                foreach (var q in queries)
                {
                    vm.SearchText = q;
                    counts.Add(vm.MatchCount);
                    foreach (var tool in vm.VisibleFileTools)
                    {
                        if (tool.ResultBrush is null) brushOk = false;
                    }
                }
                LastHostRun = (vm, counts, brushOk);
            },
            verifyAfterStop: (_, _) =>
            {
                var (vm, counts, brushOk) = LastHostRun;
                LastHostRun = default;
                BenchAssert.True(brushOk, "B7_MainHost: ResultBrush non-null");
                BenchAssert.Equal(50, counts.Count, "B7_MainHost: 50 queries");
                // 空查询必须恢复全部工具与常备卡。数量从目录取而不是写死：
                // 每新增一件工具或常备应用，写死的数字就会让整套基准自校验失败。
                var expectedAll = ToolDescriptionCatalog.ToolIds.Count + ToolDescriptionCatalog.AppKeys.Count;
                BenchAssert.Equal(expectedAll, counts[^1], "B7_MainHost: full MatchCount on empty query");
                BenchAssert.Equal(4, vm!.VisibleImageTools.Count, "B7_MainHost: VisibleImageTools");
                BenchAssert.Equal(6, vm.VisibleFileTools.Count, "B7_MainHost: VisibleFileTools");
                BenchAssert.Equal(4, vm.VisibleTeachTools.Count, "B7_MainHost: VisibleTeachTools");

                if (ReferenceHostCounts is null)
                    ReferenceHostCounts = counts;
                else
                    BenchAssert.True(counts.SequenceEqual(ReferenceHostCounts), "B7_MainHost: deterministic filter counts");

                return new BenchRunOutcome($"50 queries deterministic, MatchCount={counts[^1]}, tools=4/6/4");
            });
    }

    private static MasterSchedule? LastMaster;
    private static OrderBookImportResult? LastMeetImport;
    private static List<byte[]>? LastMeetPreviews;
    private static int LastMeetSummaryCount;
    private static (int Placed, byte[] Png) LastSeatResult;
    private static (TeachCraft.App.ViewModels.MainViewModel? Vm, List<int> Counts, bool BrushOk) LastHostRun;
    private static List<int>? ReferenceHostCounts;
}
