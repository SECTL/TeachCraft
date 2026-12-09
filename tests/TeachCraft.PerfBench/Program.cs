using System.Diagnostics;
using System.Text;
using Avalonia;
using TeachCraft.PerfBench.Benchmarks;

namespace TeachCraft.PerfBench;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

        var options = BenchCliOptions.Parse(args);

        AppBuilder.Configure<Application>()
            .UsePlatformDetect()
            .SetupWithoutStarting();

        var runner = new BenchRunner(options);
        var totalSw = Stopwatch.StartNew();

        try
        {
            B1GradeWeaveSchedulerBench.Register(runner);
            B2GradeWeaveIoBench.Register(runner);
            B3GradeStripBench.Register(runner);
            B4WorkFolioThumbBench.Register(runner);
            B5WorkFolioExportFillInBench.Register(runner);
            B6SmallToolsBench.Register(runner);
            B7AppSuiteAndHostBench.Register(runner);
        }
        finally
        {
            totalSw.Stop();
            runner.CleanupRoot();
        }

        var report = runner.BuildReport(totalSw.Elapsed.TotalMilliseconds);
        if (!string.IsNullOrWhiteSpace(options.JsonPath))
        {
            BenchRunner.WriteJson(options.JsonPath, report);
            Console.WriteLine($"JSON report written to: {options.JsonPath}");
        }
        if (!string.IsNullOrWhiteSpace(options.MarkdownPath))
        {
            BenchRunner.WriteMarkdown(options.MarkdownPath, report);
            Console.WriteLine($"Markdown report written to: {options.MarkdownPath}");
        }

        Console.WriteLine($"Completed {report.Results.Count} benchmarks in {report.TotalWallMs / 1000.0:F2} s. AllPassed={report.AllPassed}");
        return report.AllPassed ? 0 : 1;
    }
}
