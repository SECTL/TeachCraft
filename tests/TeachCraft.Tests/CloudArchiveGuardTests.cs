using System.Text.RegularExpressions;
using Homework.Core.Grading;

namespace TeachCraft.Tests;

/// <summary>
/// todo 20 · 云存档与批改界面守护（⑧⑨⑩）。
///
/// 探查结论（.omo/evidence/24/discovery.md）为「SECTL 没有对象存储端点」，云存档是
/// 降级分支：只有本机导出，没有云端副本与 TTL。⑧钉默认关闭与保留天数口径，
/// ⑨钉「试卷页不进 64 KB KV」，⑩钉批改界面复用 SeatGrid 样式白名单。
/// </summary>
public sealed class CloudArchiveGuardTests
{
    // ---- ⑧ 默认关闭与保留天数 ---------------------------------------------------------------

    [Fact]
    public void CloudArchive_DefaultsToOffAndRespectsRetention()
    {
        Assert.False(HomeworkGradingSettings.Default.CloudArchiveEnabled);
        Assert.Equal(14, HomeworkGradingSettings.Default.CloudArchiveRetentionDays);
        Assert.Equal(14, CloudArchivePolicy.DefaultRetentionDays);

        // 保留天数只做范围保护（1..365），不驱动任何定时清理。
        Assert.Equal(1, CloudArchivePolicy.MinRetentionDays);
        Assert.Equal(365, CloudArchivePolicy.MaxRetentionDays);
        Assert.Equal(1, CloudArchivePolicy.NormalizeRetentionDays(0));
        Assert.Equal(1, CloudArchivePolicy.NormalizeRetentionDays(-30));
        Assert.Equal(14, CloudArchivePolicy.NormalizeRetentionDays(14));
        Assert.Equal(365, CloudArchivePolicy.NormalizeRetentionDays(365));
        Assert.Equal(365, CloudArchivePolicy.NormalizeRetentionDays(366));
        Assert.Equal(365, CloudArchivePolicy.Normalize(
            new HomeworkGradingSettings(CloudArchiveRetentionDays: 999)).CloudArchiveRetentionDays);

        // 与计划书⑧的适配说明：计划书按「有对象存储」分支写的是「TTL == CloudArchiveRetentionDays」，
        // 但探查判定为「没有」，降级分支没有云端副本、没有到期清理，钉一个不存在的 TTL 只会是假守护。
        // 改钉真实契约：全量文案禁止「自动删除」承诺（AGENTS §十），且保留说明必须如实写明
        // 没有云端副本、不设到期时间。
        var texts = new[]
        {
            CloudArchiveText.Title, CloudArchiveText.ActionLabel, CloudArchiveText.UnsupportedNotice,
            CloudArchiveText.ConfirmContainsPii, CloudArchiveText.DisabledHint, CloudArchiveText.NoPapers,
            CloudArchiveText.Busy, CloudArchiveText.Cancelled, CloudArchiveText.FolderCancelled,
            CloudArchiveText.SourceOverlap, CloudArchiveText.MissingFolder, CloudArchiveText.MissingPage,
            CloudArchiveText.RetentionNote, CloudArchiveText.Success(1, 1, "示例目录"),
        };
        foreach (var text in texts)
            Assert.DoesNotContain("自动删除", text, StringComparison.Ordinal);
        Assert.Contains("没有云端副本", CloudArchiveText.RetentionNote, StringComparison.Ordinal);
        Assert.Contains("不设到期时间", CloudArchiveText.RetentionNote, StringComparison.Ordinal);
    }

    // ---- ⑨ 试卷页不进 KV ---------------------------------------------------------------

    [Fact]
    public void CloudArchive_DoesNotUseKvForPages()
    {
        // 试卷页是 MB 级扫描件，64 KB 的 KV 塞不下也不许塞：整条云存档路径
        // （Core 的 CloudArchive* 三份 + App 的 CloudArchive* 两份）不得引用 KV 客户端
        // 或共享名单文档存储。
        string[] forbidden =
            ["ICloudKvClient", "SectlCloudKvClient", "SectlCloudDocumentStore", "ICloudDocumentStore",
             "MaxValueBytes", "/api/cloud/kv"];

        var archive = RepoRoot.ReadAll(Path.Combine("src", "Homework.Core", "Grading"), ".cs")
            .Concat(RepoRoot.ReadAll(Path.Combine("src", "Homework.App", "Cloud"), ".cs"))
            .Where(f => Path.GetFileName(f.Path).StartsWith("CloudArchive", StringComparison.Ordinal))
            .ToList();
        Assert.True(archive.Count >= 5,
            "云存档路径的源文件数不符，扫描范围可能失效，测试需随源码更新。");

        var offenders = new List<string>();
        foreach (var (path, text) in archive)
            foreach (var token in forbidden)
                if (text.Contains(token, StringComparison.Ordinal))
                    offenders.Add($"{path} 含 KV/文档存储标记「{token}」");

        Assert.True(offenders.Count == 0,
            "云存档不得把试卷页塞进 64 KB KV：" + string.Join("；", offenders));

        // 唯一的存档落点必须是「老师选定的本机目录」，不得出现上传动词。
        var exporter = RepoRoot.Read(Path.Combine("src", "Homework.Core", "Grading", "CloudArchiveExporter.cs"));
        Assert.Contains("ExportToTeacherFolderAsync", exporter, StringComparison.Ordinal);
        Assert.DoesNotContain("Upload", exporter, StringComparison.Ordinal);
    }

    // ---- ⑩ 界面样式白名单 ---------------------------------------------------------------

    [Fact]
    public void GradingUi_ReusesSeatGridStyles()
    {
        // 只扫本特性新增的 grading / cloud 界面文件；HomeworkWindow.axaml 早于本特性，
        // 整体扫它会把既存样式误当违规，不在范围。todo 31 追加的三条入口文件一并纳入。
        var scannedAxaml = new[]
        {
            Path.Combine("src", "Homework.App", "Grading", "GradingTemplateWindow.axaml"),
            Path.Combine("src", "Homework.App", "Grading", "GradingSettingsPanel.axaml"),
            Path.Combine("src", "Homework.App", "Grading", "GradingSettingsWindow.axaml"),
            Path.Combine("src", "Homework.App", "Cloud", "CloudArchiveWindow.axaml"),
        };
        var scannedCs = new[]
        {
            Path.Combine("src", "Homework.App", "Grading", "GradingTemplateWindow.axaml.cs"),
            Path.Combine("src", "Homework.App", "Grading", "GradingTemplateViewModel.cs"),
            Path.Combine("src", "Homework.App", "Grading", "GradingSettingsPanel.axaml.cs"),
            Path.Combine("src", "Homework.App", "Grading", "GradingSettingsWindow.axaml.cs"),
            Path.Combine("src", "Homework.App", "Grading", "GradingSettingsViewModel.cs"),
            Path.Combine("src", "Homework.App", "Grading", "GradingAnswerSheetImportFlow.cs"),
            Path.Combine("src", "Homework.App", "Grading", "HomeworkGradingWiring.cs"),
            Path.Combine("src", "Homework.App", "Cloud", "CloudArchiveWindow.axaml.cs"),
            Path.Combine("src", "Homework.App", "Cloud", "CloudArchiveViewModel.cs"),
        };

        // SeatGrid 设计语言的样式白名单。每个名字都必须能在 App.axaml 里查到对应 Selector——
        // 否则白名单混进窗口局部或不存在的类，等于给了假许可，界面裸奔而测试全绿。
        var whitelist = new HashSet<string>(StringComparer.Ordinal)
        {
            "panel", "workspace-panel", "panel-card", "inspector-section", "inspector-divider",
            "chart-card", "dialog-header", "dialog-footer", "notice",
            "section-title", "subhead", "eyebrow", "helper", "field-label", "toggle-note",
            "field", "search", "segmented", "segment", "active", "selected",
            "primary", "ghost", "top", "accent-outline", "roster", "question-cell", "seat-cell",
            "seat-tag", "assigned",
        };

        var appClasses = SelectorClasses(RepoRoot.Read(Path.Combine("src", "TeachCraft.App", "App.axaml")));
        var unresolved = whitelist.Where(c => !appClasses.Contains(c)).OrderBy(c => c).ToList();
        Assert.True(unresolved.Count == 0,
            "白名单里有类在 App.axaml 查不到对应 Selector：" + string.Join("、", unresolved));

        var offenders = new List<string>();
        foreach (var relative in scannedAxaml)
        {
            var text = RepoRoot.Read(relative);
            if (text.Contains("<Style Selector=", StringComparison.Ordinal))
                offenders.Add(
                    $"{relative} 定义了局部 <Style Selector=…>，样式必须复用 App.axaml 全局白名单");

            foreach (var token in StaticClasses(text).Concat(DynamicClasses(text)))
                if (!whitelist.Contains(token))
                    offenders.Add($"{relative} 使用白名单外的样式类「{token}」");
        }

        foreach (var relative in scannedCs)
        {
            var text = RepoRoot.Read(relative);
            foreach (var token in CodeAddedClasses(text))
                if (!whitelist.Contains(token))
                    offenders.Add($"{relative} 经 Classes.Add 加入白名单外的样式类「{token}」");
        }

        Assert.True(offenders.Count == 0,
            "批改界面必须复用 SeatGrid 样式白名单：" + string.Join("；", offenders));
    }

    private static readonly Regex StaticClassPattern =
        new("Classes\\s*=\\s*\"([^\"]+)\"", RegexOptions.Compiled);
    private static readonly Regex DynamicClassPattern =
        new("Classes\\.([\\w-]+)\\s*=", RegexOptions.Compiled);
    private static readonly Regex AddedClassPattern =
        new("Classes\\.Add\\(\\s*\"([\\w-]+)\"", RegexOptions.Compiled);
    private static readonly Regex SelectorPattern =
        new("<Style\\s+Selector=\"([^\"]+)\"", RegexOptions.Compiled);
    private static readonly Regex SelectorClassPattern =
        new("\\.([\\w-]+)", RegexOptions.Compiled);

    private static IEnumerable<string> StaticClasses(string text) =>
        StaticClassPattern.Matches(text)
            .SelectMany(m => m.Groups[1].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries));

    private static IEnumerable<string> DynamicClasses(string text) =>
        DynamicClassPattern.Matches(text).Select(m => m.Groups[1].Value);

    private static IEnumerable<string> CodeAddedClasses(string text) =>
        AddedClassPattern.Matches(text).Select(m => m.Groups[1].Value);

    private static HashSet<string> SelectorClasses(string appAxml) =>
        SelectorPattern.Matches(appAxml)
            .SelectMany(m => SelectorClassPattern.Matches(m.Groups[1].Value)
                .Select(c => c.Groups[1].Value))
            .ToHashSet(StringComparer.Ordinal);
}
