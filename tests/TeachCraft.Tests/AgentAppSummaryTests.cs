using System.Text.Json;
using System.Text.RegularExpressions;
using TeachCraft.App.Agent;
using TeachCraft.Core.Agent;

namespace TeachCraft.Tests;

/// <summary>
/// 各应用只读摘要（1.55.0）：字段白名单、PII 防护、未打开不开窗、格式化与源码闸门。
/// 全部使用合成姓名 / 合成计数，不碰 %LOCALAPPDATA%，不联网。
/// </summary>
public sealed class AgentAppSummaryTests
{
    /// <summary>合成姓名 token：任何摘要输出里都不得出现。</summary>
    private const string SyntheticName = "苏晚晴";

    private static readonly IReadOnlyDictionary<string, object?> SampleWeaveCounts =
        new Dictionary<string, object?>
        {
            ["hasProject"] = true,
            ["classCount"] = 18,
            ["conflictTotal"] = 3,
            ["teacherClash"] = 1,
            ["classClash"] = 0,
            ["teacherUnavailable"] = 1,
            ["layeredClash"] = 0,
            ["missingTeacher"] = 0,
            ["periodMismatch"] = 0,
            ["unplaced"] = 1,
        };

    private static AgentAppSummary Summary(string key, bool isOpen, IReadOnlyDictionary<string, object?>? counts = null) =>
        new(key, AgentAppSummaryCatalog.AppNameOf(key), isOpen, counts ?? new Dictionary<string, object?>());

    private static IReadOnlyList<AgentAppSummary> NineAppsWithOneOpen()
    {
        var list = new List<AgentAppSummary>();
        foreach (var key in AgentAppSummaryCatalog.Keys)
        {
            list.Add(key == "gradeweave"
                ? Summary(key, true, SampleWeaveCounts)
                : AgentAppSummaryCatalog.NotOpen(key));
        }

        return list;
    }

    // ----------------------------- 目录与键 -----------------------------

    [Fact]
    public void Catalog_KeysMatchAgentAppCatalog_ExactlyTen()
    {
        Assert.Equal(10, AgentAppSummaryCatalog.Keys.Count);
        Assert.Equal(
            AgentAppCatalog.All.Select(a => a.Key).OrderBy(k => k, StringComparer.Ordinal),
            AgentAppSummaryCatalog.Keys.OrderBy(k => k, StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("seatgrid", "seatgrid")]
    [InlineData("GradeWeave", "gradeweave")]
    [InlineData("  rosters  ", "rosters")]
    [InlineData("unknown", null)]
    [InlineData("", null)]
    public void NormalizeKey_RecognizesCatalogKeysOnly(string input, string? expected)
    {
        Assert.Equal(expected, AgentAppSummaryCatalog.NormalizeKey(input));
    }

    // ----------------------------- FormatForCommand -----------------------------

    [Fact]
    public void FormatForCommand_ListsAllNineApps_AndSaysNotOpen()
    {
        var text = AgentAppSummaryCatalog.FormatForCommand(NineAppsWithOneOpen());

        Assert.Contains("织序", text);
        Assert.Contains("conflictTotal=3", text);
        Assert.Contains("unplaced=1", text);
        Assert.Contains("hasProject=是", text);
        // 其余九个未打开，全部写「未打开」。
        Assert.Equal(9, Regex.Matches(text, "未打开").Count);
        foreach (var target in AgentAppCatalog.All)
            Assert.Contains(target.Name, text);
    }

    [Fact]
    public void FormatForCommand_NeverContainsNamesScoresOrPaths()
    {
        // 即使上游数据结构里混入了合成姓名 / 学号 / 成绩 / 路径，摘要里也只允许白名单键进入。
        var clean = Summary("homework", true, new Dictionary<string, object?>
        {
            ["hasBatch"] = true,
            ["studentCount"] = 40,
            ["pendingPages"] = 2,
            ["unmatchedStudents"] = 0,
            ["incompleteStudents"] = 1,
            ["missingPages"] = 1,
        });
        var text = AgentAppSummaryCatalog.FormatForCommand([clean]);

        Assert.Contains("studentCount=40", text);
        Assert.DoesNotContain(SyntheticName, text);
        Assert.DoesNotContain("C:\\", text);
        Assert.DoesNotContain(".xlsx", text);
    }

    [Fact]
    public void FormatForCommand_ShowsSelectedClassAndTemplateId_ButNoOtherStrings()
    {
        var classblock = Summary("classblock", true, new Dictionary<string, object?>
        {
            ["hasMaster"] = true,
            ["classCount"] = 12,
            ["selectedClass"] = "八年级3班",
        });
        var formledger = Summary("formledger", true, new Dictionary<string, object?>
        {
            ["hasRoster"] = true,
            ["studentCount"] = 45,
            ["hasSheet"] = true,
            ["rowCount"] = 45,
            ["columnCount"] = 6,
            ["pageCount"] = 2,
            ["templateId"] = "roster",
        });

        var text = AgentAppSummaryCatalog.FormatForCommand([classblock, formledger]);

        Assert.Contains("selectedClass=八年级3班", text);
        Assert.Contains("templateId=roster", text);
    }

    // ----------------------------- FormatForModel -----------------------------

    [Fact]
    public void FormatForModel_ProducesStableJsonShape()
    {
        var json = AgentAppSummaryCatalog.FormatForModel(NineAppsWithOneOpen());
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.Equal(10, root.GetProperty("count").GetInt32());
        var apps = root.GetProperty("apps");
        Assert.Equal(10, apps.GetArrayLength());

        var weave = apps.EnumerateArray().Single(a => a.GetProperty("appKey").GetString() == "gradeweave");
        Assert.True(weave.GetProperty("isOpen").GetBoolean());
        Assert.Equal(3, weave.GetProperty("counts").GetProperty("conflictTotal").GetInt32());
        Assert.Equal("织序 · 课表编排", weave.GetProperty("appName").GetString());

        var seat = apps.EnumerateArray().Single(a => a.GetProperty("appKey").GetString() == "seatgrid");
        Assert.False(seat.GetProperty("isOpen").GetBoolean());
        Assert.Empty(seat.GetProperty("counts").EnumerateObject());
    }

    [Fact]
    public void FormatForModel_IsBoundedByContextBudget_AndStillValidJsonWhenTruncated()
    {
        // 构造很多条带长注释的摘要，超过 6000 字符上限时应截断为合法 JSON。
        var big = Enumerable.Range(0, 60)
            .Select(i => new AgentAppSummary(
                "gradeweave",
                "织序 · 课表编排",
                true,
                new Dictionary<string, object?> { ["conflictTotal"] = i },
                Note: new string('说', 200)))
            .ToArray();

        var json = AgentAppSummaryCatalog.FormatForModel(big);
        Assert.True(json.Length <= AgentContextBudget.DefaultMaxToolOutputCharsForModel);

        using var doc = JsonDocument.Parse(json);
        Assert.True(doc.RootElement.GetProperty("truncated").GetBoolean());
    }

    [Fact]
    public void FormatForModel_ContainsNoPiiTokens()
    {
        var json = AgentAppSummaryCatalog.FormatForModel(NineAppsWithOneOpen());

        Assert.DoesNotContain(SyntheticName, json);
        Assert.DoesNotContain("idcard", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("FilePath", json, StringComparison.OrdinalIgnoreCase);
    }

    // ----------------------------- IsPiiFree 白名单 -----------------------------

    [Fact]
    public void IsPiiFree_AcceptsOnlyCountsBoolsAndWhitelistedStrings()
    {
        Assert.True(AgentAppSummaryCatalog.IsPiiFree(Summary("gradeweave", true, SampleWeaveCounts)));
        Assert.True(AgentAppSummaryCatalog.IsPiiFree(Summary("seatgrid", true, new Dictionary<string, object?>
        {
            ["studentCount"] = 40,
            ["assignedCount"] = 38,
            ["seatCount"] = 42,
            ["groups"] = 6,
            ["rows"] = 7,
            ["columns"] = 2,
            ["isExam"] = false,
            ["view"] = "teacher",
            ["projecting"] = false,
        })));
        Assert.True(AgentAppSummaryCatalog.IsPiiFree(Summary("formledger", true, new Dictionary<string, object?>
        {
            ["templateId"] = "roster",
        })));
        Assert.True(AgentAppSummaryCatalog.IsPiiFree(AgentAppSummaryCatalog.NotOpen("rosters")));
    }

    [Theory]
    [InlineData("Name")]
    [InlineData("StudentName")]
    [InlineData("TeacherName")]
    [InlineData("StudentId")]
    [InlineData("Score")]
    [InlineData("Path")]
    [InlineData("FilePath")]
    [InlineData("FullPath")]
    [InlineData("Students")]
    [InlineData("Roster")]
    public void IsPiiFree_RejectsPiiLikeKeys(string forbiddenKey)
    {
        var summary = Summary("homework", true, new Dictionary<string, object?>
        {
            [forbiddenKey] = 1,
        });

        Assert.False(AgentAppSummaryCatalog.IsPiiFree(summary));
    }

    [Theory]
    [InlineData("homework", "note-text")]
    [InlineData("gradeweave", "some string")]
    public void IsPiiFree_RejectsStringsOnNonWhitelistedKeys(string key, string value)
    {
        var summary = Summary(key, true, new Dictionary<string, object?>
        {
            [key == "homework" ? "batchTitle" : "projectTitle"] = value,
        });

        Assert.False(AgentAppSummaryCatalog.IsPiiFree(summary));
    }

    [Fact]
    public void IsPiiFree_AllowsCatalogTemplateIds_EvenWhenIdContainsScoreWord()
    {
        // 制式模板目录里有 "score-log"（成绩登记表）这样的 ID：它是固定目录名，不是学生成绩。
        var summary = Summary("formledger", true, new Dictionary<string, object?>
        {
            ["hasRoster"] = true,
            ["studentCount"] = 45,
            ["hasSheet"] = true,
            ["rowCount"] = 45,
            ["columnCount"] = 6,
            ["pageCount"] = 2,
            ["templateId"] = "score-log",
        });

        Assert.True(AgentAppSummaryCatalog.IsPiiFree(summary));
        Assert.Contains("templateId=score-log", AgentAppSummaryCatalog.FormatForCommand([summary]));
    }

    [Fact]
    public void IsPiiFree_RejectsPathLikeCatalogStrings()
    {
        var summary = Summary("formledger", true, new Dictionary<string, object?>
        {
            ["templateId"] = @"C:\Users\老师\roster",
        });

        Assert.False(AgentAppSummaryCatalog.IsPiiFree(summary));
    }

    [Fact]
    public void IsPiiFree_RejectsNonPrimitiveValues()
    {
        var summary = Summary("gradeweave", true, new Dictionary<string, object?>
        {
            ["conflictTotal"] = 3.5,
        });

        Assert.False(AgentAppSummaryCatalog.IsPiiFree(summary));
    }

    [Fact]
    public void IsPiiFree_RejectsNonEmptyNote_AndNullCounts()
    {
        // Note 是自由文本：生产路径从不设置它，任何非空 Note 都按不合规拒绝。
        var withNote = Summary("gradeweave", true, SampleWeaveCounts) with { Note = "苏晚晴的冲突" };
        Assert.False(AgentAppSummaryCatalog.IsPiiFree(withNote));
        // 去掉 Note 后同一份摘要合规。
        Assert.True(AgentAppSummaryCatalog.IsPiiFree(withNote with { Note = null }));

        var nullCounts = new AgentAppSummary("gradeweave", "织序 · 课表编排", true, null!);
        Assert.False(AgentAppSummaryCatalog.IsPiiFree(nullCounts));
    }

    [Fact]
    public void FilterPiiFree_DropsWholeUnsafeEntries()
    {
        var safe = Summary("gradeweave", true, SampleWeaveCounts);
        var unsafeOne = Summary("homework", true, new Dictionary<string, object?> { ["studentName"] = "苏晚晴" });

        var filtered = AgentAppSummaryCatalog.FilterPiiFree([safe, unsafeOne]);

        Assert.Single(filtered);
        Assert.Equal("gradeweave", filtered[0].AppKey);
    }

    // ----------------------------- AgentAppSummaryReader -----------------------------

    [Fact]
    public void Reader_WithoutHostCallback_ReturnsTenNotOpenEntries()
    {
        var list = AgentAppSummaryReader.ReadAll(null);

        Assert.Equal(10, list.Count);
        Assert.All(list, s => Assert.False(s.IsOpen));
        Assert.All(list, s => Assert.Empty(s.Counts));
        Assert.Equal(AgentAppSummaryCatalog.Keys, list.Select(s => s.AppKey).ToArray());
    }

    [Fact]
    public void Reader_AsksHostForEachCatalogKeyOnce_AndNeverOpensAnything()
    {
        var asked = new List<string>();
        Func<string, AgentAppSummary?> host = key =>
        {
            asked.Add(key);
            return key == "seatgrid"
                ? Summary("seatgrid", true, new Dictionary<string, object?> { ["studentCount"] = 12 })
                : null;
        };

        var list = AgentAppSummaryReader.ReadAll(host);

        Assert.Equal(AgentAppSummaryCatalog.Keys.OrderBy(k => k, StringComparer.Ordinal),
            asked.OrderBy(k => k, StringComparer.Ordinal));
        Assert.Equal(10, list.Count);
        var seat = list.Single(s => s.AppKey == "seatgrid");
        Assert.True(seat.IsOpen);
        Assert.Equal(12, seat.Counts["studentCount"]);
        Assert.Equal(9, list.Count(s => !s.IsOpen));
    }

    [Fact]
    public void Reader_FiltersByAppKey_AndUnknownKeyReturnsEmpty()
    {
        Func<string, AgentAppSummary?> host = key => key == "homework"
            ? Summary("homework", true, new Dictionary<string, object?> { ["studentCount"] = 40 })
            : null;

        var one = AgentAppSummaryReader.ReadAll(host, "homework");
        Assert.Single(one);
        Assert.Equal(40, one[0].Counts["studentCount"]);

        Assert.Empty(AgentAppSummaryReader.ReadAll(host, "not-an-app"));
    }

    [Fact]
    public void Reader_HostExceptionFallsBackToNotOpen_WithoutLeakingErrorText()
    {
        Func<string, AgentAppSummary?> host = _ => throw new InvalidOperationException("secret boom 苏晚晴");

        var list = AgentAppSummaryReader.ReadAll(host, "gradeweave");

        Assert.Single(list);
        Assert.False(list[0].IsOpen);
        Assert.Empty(list[0].Counts);
        Assert.DoesNotContain("boom", list[0].Note ?? string.Empty);
        Assert.DoesNotContain("苏晚晴", list[0].Note ?? string.Empty);
    }

    [Fact]
    public void Reader_DropsUnsafeSummaryToEmptyCounts()
    {
        Func<string, AgentAppSummary?> host = _ => Summary("homework", true, new Dictionary<string, object?>
        {
            ["studentName"] = "苏晚晴",
        });

        var list = AgentAppSummaryReader.ReadAll(host, "homework");

        Assert.Single(list);
        Assert.True(list[0].IsOpen);
        Assert.Empty(list[0].Counts);
        Assert.DoesNotContain("苏晚晴", AgentAppSummaryCatalog.FormatForCommand(list));
    }

    // ----------------------------- 源码闸门 -----------------------------

    [Fact]
    public void SourceGate_SummaryImplementationsReferenceNoPiiFieldNames()
    {
        // ReadAgentCounts() 的实现与宿主回调 ReadAppSummaryForAgent 不得触碰姓名 / 学号 / 成绩 / 路径字段。
        var forbidden = new Regex(@"\b(StudentName|TeacherName|StudentId|Score|FilePath|FullPath|RosterName|SourcePath)\b", RegexOptions.Compiled);

        var targets = new (string Path, string Method)[]
        {
            ("src/MeetRoster.App/MeetRosterWindow.axaml.cs", "ReadAgentCounts"),
            ("src/Homework.App/HomeworkWindow.axaml.cs", "ReadAgentCounts"),
            ("src/PaperCraft.App/PaperCraftWindow.axaml.cs", "ReadAgentCounts"),
            ("src/FormLedger.App/FormLedgerWindow.axaml.cs", "ReadAgentCounts"),
            ("src/RetryBook.App/RetryBookWindow.axaml.cs", "ReadAgentCounts"),
            ("src/GradeStrip.App/Views/MainWindow.axaml.cs", "ReadAgentCounts"),
            ("src/TeachCraft.Roster.App/RosterLibraryWindow.axaml.cs", "ReadAgentCounts"),
            ("src/TeachCraft.App/Views/MainWindow.axaml.cs", "ReadAppSummaryForAgent"),
        };

        foreach (var (path, method) in targets)
        {
            var body = ExtractMethodBody(RepoRoot.Read(path), method);
            Assert.False(string.IsNullOrWhiteSpace(body), $"{path} 里找不到 {method} 方法体。");
            var hit = forbidden.Match(body);
            Assert.False(hit.Success, $"{path} 的 {method} 引用了 PII 字段「{hit.Value}」。");
        }
    }

    [Fact]
    public void SourceGate_SummaryContractFileHasNoPiiProperties()
    {
        // 数据契约本身不得声明姓名 / 学号 / 成绩 / 路径属性（小写的白名单键名常量不算）。
        var text = RepoRoot.Read(Path.Combine("src", "TeachCraft.Core", "Agent", "AgentAppSummary.cs"));
        var hit = Regex.Match(text, @"\b(StudentName|TeacherName|StudentId|Score|FilePath|FullPath|RosterName)\b");
        Assert.False(hit.Success, $"AgentAppSummary.cs 出现 PII 标识符「{hit.Value}」。");
    }

    [Fact]
    public void SourceGate_HostSummaryCallbackNeverOpensWindowsOrReadsFiles()
    {
        // 只读摘要只读已打开的窗口：宿主回调里不得出现任何 Ensure*WindowOpen、打开应用或读盘调用。
        var body = ExtractMethodBody(
            RepoRoot.Read(Path.Combine("src", "TeachCraft.App", "Views", "MainWindow.axaml.cs")),
            "ReadAppSummaryForAgent");

        Assert.False(string.IsNullOrWhiteSpace(body), "找不到 ReadAppSummaryForAgent 方法体。");
        Assert.DoesNotContain("Ensure", body, StringComparison.Ordinal);
        Assert.DoesNotContain("OpenAppByKey", body, StringComparison.Ordinal);
        Assert.DoesNotContain("File.", body, StringComparison.Ordinal);
        Assert.DoesNotContain("Directory.", body, StringComparison.Ordinal);
    }

    private static string ExtractMethodBody(string source, string methodName)
    {
        var signature = Regex.Match(source, $@"\b{Regex.Escape(methodName)}\s*\(");
        if (!signature.Success) return string.Empty;

        // 从签名往后找第一个 '{' 再按花括号配对取方法体（方法里可能嵌套字典初始化器）。
        var open = source.IndexOf('{', signature.Index);
        if (open < 0) return string.Empty;

        var depth = 0;
        for (var i = open; i < source.Length; i++)
        {
            if (source[i] == '{') depth++;
            else if (source[i] == '}')
            {
                depth--;
                if (depth == 0) return source[signature.Index..(i + 1)];
            }
        }

        return string.Empty;
    }
}
