using System.Text.Json;
using Avalonia.Input;
using TeachCraft.App.CommandPalette.Core;

namespace TeachCraft.Tests;

/// <summary>
/// 全局命令面板的契约层（Lane 0）：匹配评分、去重与排序、使用记录、键位与焦点判定。
/// 全部是纯函数或内存替身，不起窗口、不碰网络、不写开发者本机的 %LOCALAPPDATA%。
/// </summary>
public sealed class CommandPaletteCoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(
        Path.GetTempPath(), "teachcraft-palette-tests", Guid.NewGuid().ToString("N"));

    public CommandPaletteCoreTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
        }
        catch (Exception)
        {
        }
    }

    private static CommandPaletteItem Item(
        string id,
        string title,
        CommandPaletteGroup group = CommandPaletteGroup.Action,
        string subtitle = "",
        params string[] keywords) => new()
    {
        Id = id,
        Title = title,
        Subtitle = subtitle,
        Group = group,
        Keywords = keywords,
        Target = CommandPaletteTarget.Action(id),
    };

    // ----------------------------- 查询规范化 -----------------------------

    [Fact]
    public void Normalize_FoldsFullWidthAndSeparators()
    {
        // 全角输入（IME 全角模式）与半角标题必须能对上。
        Assert.Equal("pdf 转 word", CommandPaletteQuery.Normalize("ＰＤＦ　转　Word"));
        // 中点、连字符、斜杠一律折成空格：ID 与标题都折，所以两种写法都命中。
        Assert.Equal("归位 seatgrid", CommandPaletteQuery.Normalize("归位 · SeatGrid"));
        Assert.Equal("open tool pdf merge", CommandPaletteQuery.Normalize("open-tool-pdf-merge"));
        Assert.Equal(string.Empty, CommandPaletteQuery.Normalize("   "));
        Assert.Equal(string.Empty, CommandPaletteQuery.Normalize(null));
    }

    [Fact]
    public void Tokenize_SplitsOnAnySeparator()
    {
        Assert.Equal(new[] { "pdf", "merge" }, CommandPaletteQuery.Tokenize("PDF-Merge"));
        Assert.Empty(CommandPaletteQuery.Tokenize("  "));
    }

    // ----------------------------- 拼音 -----------------------------

    [Fact]
    public void Pinyin_ProducesInitialsAndFull()
    {
        Assert.Equal("gw", CommandPalettePinyin.Initials("归位"));
        Assert.Equal("guiwei", CommandPalettePinyin.Full("归位"));
        // 拉丁字母原样保留（转小写），老师混着打也能命中。
        Assert.Equal("gwseatgrid", CommandPalettePinyin.Initials("归位 SeatGrid"));
        Assert.Equal("fx", CommandPalettePinyin.Initials("分晓"));
        Assert.Equal("sc", CommandPalettePinyin.Initials("删除"));
    }

    // ----------------------------- 匹配评分 -----------------------------

    [Fact]
    public void Score_PrefersTitleOverKeywordOverSubtitle()
    {
        // 同一个词分别落在三个不同的面里：命中面决定分数档，标题必须压过别名，别名压过副标题。
        var byTitle = CommandPaletteSearchFields.Build(Item("open-a", "安全设置"));
        var byKeyword = CommandPaletteSearchFields.Build(
            Item("open-b", "锁定窗口", CommandPaletteGroup.Action, "", "安全"));
        var bySubtitle = CommandPaletteSearchFields.Build(Item("open-c", "锁定窗口", subtitle: "安全"));

        var title = CommandPaletteMatcher.Score(byTitle, "安全");
        var keyword = CommandPaletteMatcher.Score(byKeyword, "安全");
        var subtitle = CommandPaletteMatcher.Score(bySubtitle, "安全");

        Assert.True(title > keyword, $"标题命中应高于别名命中：title={title} keyword={keyword}");
        Assert.True(keyword > subtitle, $"别名命中应高于副标题命中：keyword={keyword} subtitle={subtitle}");
        Assert.True(subtitle > 0);
    }

    [Fact]
    public void Score_ExactTitleOutranksExactIdOutranksExactKeyword()
    {
        var byTitle = CommandPaletteSearchFields.Build(Item("open-x", "归位"));
        var byId = CommandPaletteSearchFields.Build(Item("归位", "座位表"));
        var byKeyword = CommandPaletteSearchFields.Build(
            Item("open-y", "座位表", CommandPaletteGroup.Action, "", "归位"));

        var title = CommandPaletteMatcher.Score(byTitle, "归位");
        var id = CommandPaletteMatcher.Score(byId, "归位");
        var keyword = CommandPaletteMatcher.Score(byKeyword, "归位");

        Assert.True(title > id, $"标题完全相等应高于 ID 完全相等：title={title} id={id}");
        Assert.True(id > keyword, $"ID 完全相等应高于别名完全相等：id={id} keyword={keyword}");
    }

    [Fact]
    public void Score_IdAndKeywordAreSearchable()
    {
        var fields = CommandPaletteSearchFields.Build(Item(
            "open-tool-pdf-merge", "PDF 合并", CommandPaletteGroup.Tool, "merge-tool", "拼接"));

        Assert.True(CommandPaletteMatcher.Score(fields, "pdf merge") > 0, "工具 ID 应可搜");
        Assert.True(CommandPaletteMatcher.Score(fields, "拼接") > 0, "别名应可搜");
        Assert.Equal(CommandPaletteMatcher.NoMatch, CommandPaletteMatcher.Score(fields, "座位"));
    }

    [Fact]
    public void Score_PrefixBeatsSubstringBeatsSubsequence()
    {
        var fields = CommandPaletteSearchFields.Build(Item("open-secure", "安全设置"));

        var exact = CommandPaletteMatcher.Score(fields, "安全设置");
        var prefix = CommandPaletteMatcher.Score(fields, "安全");
        var subsequence = CommandPaletteMatcher.Score(fields, "安设");

        Assert.True(exact > prefix);
        Assert.True(prefix > subsequence);
        Assert.True(subsequence > 0, "模糊子序列必须命中");
    }

    [Fact]
    public void Score_MatchesPinyinInitials()
    {
        var fields = CommandPaletteSearchFields.Build(Item("open-seatgrid", "归位 · SeatGrid"));

        Assert.True(CommandPaletteMatcher.Score(fields, "gw") > 0, "首字母应命中");
        Assert.True(CommandPaletteMatcher.Score(fields, "guiwei") > 0, "全拼应命中");
        // ID 也能命中。
        Assert.True(CommandPaletteMatcher.Score(fields, "seatgrid") > 0);
    }

    [Fact]
    public void Score_RequiresEveryTokenToMatch()
    {
        var fields = CommandPaletteSearchFields.Build(Item("open-tool-pdf-merge", "PDF 合并"));

        Assert.True(CommandPaletteMatcher.Score(fields, "pdf 合并") > 0);
        Assert.Equal(CommandPaletteMatcher.NoMatch, CommandPaletteMatcher.Score(fields, "pdf 座位"));
        Assert.Equal(CommandPaletteMatcher.NoMatch, CommandPaletteMatcher.Score(fields, "完全不存在的词"));
        Assert.Equal(CommandPaletteMatcher.NoMatch, CommandPaletteMatcher.Score(fields, string.Empty));
    }

    [Fact]
    public void Score_RejectsScatteredSubsequence()
    {
        // 跨得太散的子序列是噪音：两个字中间隔二十个字不算命中。
        var fields = CommandPaletteSearchFields.Build(
            Item("open-long", "图片格式转换与压缩水印合并拆分一站式批量处理"));

        Assert.Equal(CommandPaletteMatcher.NoMatch, CommandPaletteMatcher.Score(fields, "图批"));
    }

    // ----------------------------- 索引与去重 -----------------------------

    [Fact]
    public void Index_DropsDuplicateIdsAndRecordsThem()
    {
        var host = new FakeCommandPaletteHost();
        var first = new FakeCommandPaletteProvider("a", Item("open-x", "甲"));
        var second = new FakeCommandPaletteProvider("b", Item("OPEN-X", "乙"), Item("open-y", "丙"));

        var index = new CommandPaletteIndex(new[] { first, second }, host);

        Assert.Equal(2, index.Items.Count);
        Assert.Equal("甲", index.Find("open-x")!.Title);
        var duplicate = Assert.Single(index.Duplicates);
        Assert.Equal("open-x", duplicate.CommandId);
        Assert.Equal("a", duplicate.KeptProviderId);
        Assert.Equal("b", duplicate.DroppedProviderId);
    }

    [Fact]
    public void Index_RejectsItemsWithoutIdTitleOrTarget()
    {
        var host = new FakeCommandPaletteHost();
        var provider = new FakeCommandPaletteProvider(
            "bad",
            new CommandPaletteItem { Id = "  ", Title = "无 ID", Target = CommandPaletteTarget.Action("x") },
            new CommandPaletteItem { Id = "open-blank", Title = " ", Target = CommandPaletteTarget.Action("x") },
            new CommandPaletteItem { Id = "open-orphan", Title = "无目标" },
            Item("open-ok", "正常"));

        var index = new CommandPaletteIndex(new[] { provider }, host);

        Assert.Single(index.Items);
        Assert.Equal(3, index.Rejections.Count);
    }

    [Fact]
    public void Index_ReportsTitleCollisionsWithoutMerging()
    {
        var host = new FakeCommandPaletteHost();
        var provider = new FakeCommandPaletteProvider(
            "dup-title",
            Item("open-a", "同名", CommandPaletteGroup.App),
            Item("open-tool-b", "同名", CommandPaletteGroup.Tool));

        var index = new CommandPaletteIndex(new[] { provider }, host);

        Assert.Equal(2, index.Items.Count);
        var collision = Assert.Single(index.TitleCollisions);
        Assert.Equal("同名", collision.Title);
        Assert.Equal(2, collision.CommandIds.Count);
    }

    [Fact]
    public void Index_ResolvesDisabledReasonFromHostAndProbe()
    {
        var host = new FakeCommandPaletteHost();
        host.MarkUnavailable(CommandPaletteTarget.Action("open-x"), "这个入口暂时不可用");

        var probed = new CommandPaletteItem
        {
            Id = "open-probed",
            Title = "探针项",
            Target = CommandPaletteTarget.Action("open-probed"),
            UnavailableProbe = _ => "探针说不可用",
        };
        var provider = new FakeCommandPaletteProvider("p", Item("open-x", "甲"), probed, Item("open-ok", "乙"));

        var index = new CommandPaletteIndex(new[] { provider }, host);

        Assert.False(index.Find("open-x")!.IsEnabled);
        Assert.Equal("这个入口暂时不可用", index.Find("open-x")!.DisabledReason);
        Assert.Equal("探针说不可用", index.Find("open-probed")!.DisabledReason);
        Assert.True(index.Find("open-ok")!.IsEnabled);
        Assert.Null(index.Find("open-ok")!.DisabledReason);
    }

    [Fact]
    public void Index_ProbeThrowingBecomesDisabledInsteadOfCrashing()
    {
        var host = new FakeCommandPaletteHost();
        var item = new CommandPaletteItem
        {
            Id = "open-boom",
            Title = "会抛的探针",
            Target = CommandPaletteTarget.Action("open-boom"),
            UnavailableProbe = _ => throw new InvalidOperationException("探针坏了"),
        };

        var index = new CommandPaletteIndex(new[] { new FakeCommandPaletteProvider("p", item) }, host);

        Assert.False(index.Find("open-boom")!.IsEnabled);
        // 原因给老师看，不带异常原文。
        Assert.Equal("无法确认这个命令是否可用，请稍后再试。", index.Find("open-boom")!.DisabledReason);
    }

    // ----------------------------- 排序 -----------------------------

    [Fact]
    public void Search_EmptyQueryListsRecentFirstWithoutDuplicating()
    {
        var host = new FakeCommandPaletteHost();
        var provider = new FakeCommandPaletteProvider(
            "p",
            Item("open-a", "甲", CommandPaletteGroup.App),
            Item("open-b", "乙", CommandPaletteGroup.App),
            Item("open-tool-c", "丙", CommandPaletteGroup.Tool),
            Item("open-d", "丁", CommandPaletteGroup.Action));

        var index = new CommandPaletteIndex(new[] { provider }, host);
        var usage = CommandPaletteUsage.Empty
            .WithUse("open-tool-c", DateTimeOffset.UtcNow.AddMinutes(-5))
            .WithUse("open-d", DateTimeOffset.UtcNow);

        var results = index.Search(string.Empty, usage);

        Assert.Equal(
            new[] { "open-d", "open-tool-c", "open-a", "open-b" },
            results.Entries.Select(e => e.Item.Id).ToArray());
        Assert.Equal(CommandPaletteGroup.Recent, results.Entries[0].Group);
        // 最近使用段与原分组不重复出现：工具与动作各只有一条，全被最近使用段领走。
        Assert.Equal(1, results.Entries.Count(e => e.Item.Id == "open-d"));
        Assert.Equal(1, results.Entries.Count(e => e.Item.Id == "open-tool-c"));
        Assert.Equal(new[] { "最近使用", "应用" }, results.Sections.Select(s => s.Title).ToArray());
    }

    [Fact]
    public void Search_IgnoresRecentIdsThatNoLongerExist()
    {
        var host = new FakeCommandPaletteHost();
        var index = new CommandPaletteIndex(
            new[] { new FakeCommandPaletteProvider("p", Item("open-a", "甲")) }, host);
        var usage = CommandPaletteUsage.Empty.WithUse("open-removed", DateTimeOffset.UtcNow);

        var results = index.Search(null, usage);

        Assert.Equal(new[] { "open-a" }, results.Entries.Select(e => e.Item.Id).ToArray());
    }

    [Fact]
    public void Search_QueryKeepsGroupOrderAndRanksWithinGroup()
    {
        var host = new FakeCommandPaletteHost();
        // 三条命令都命中「归位」，但分数故意倒过来：动作组的标题完全相等，分数最高。
        var provider = new FakeCommandPaletteProvider(
            "p",
            Item("open-tool-zuowei", "归位小工具", CommandPaletteGroup.Tool),
            Item("open-account", "归位", CommandPaletteGroup.Action),
            Item("open-seatgrid", "归位 · SeatGrid", CommandPaletteGroup.App));

        var index = new CommandPaletteIndex(new[] { provider }, host);

        var results = index.Search("归位", usage: null);

        // 分组顺序恒为 应用 → 工具 → 设置与操作，分数只在组内起作用。
        Assert.Equal(
            new[] { "open-seatgrid", "open-tool-zuowei", "open-account" },
            results.Entries.Select(e => e.Item.Id).ToArray());
        Assert.Equal(
            new[] { CommandPaletteGroup.App, CommandPaletteGroup.Tool, CommandPaletteGroup.Action },
            results.Entries.Select(e => e.Group).ToArray());
        Assert.Equal(3, results.Sections.Count);
        Assert.Equal("应用", results.Sections[0].Title);
        Assert.Equal("设置与操作", results.Sections[2].Title);
    }

    [Fact]
    public void Search_QueryWithoutRecentSection()
    {
        var host = new FakeCommandPaletteHost();
        var index = new CommandPaletteIndex(
            new[] { new FakeCommandPaletteProvider("p", Item("open-seatgrid", "归位", CommandPaletteGroup.App)) },
            host);
        var usage = CommandPaletteUsage.Empty.WithUse("open-seatgrid", DateTimeOffset.UtcNow);

        var results = index.Search("归位", usage);

        // 有查询时不另开「最近使用」段（否则同一条命令会出现两次）。
        Assert.Single(results.Entries);
        Assert.Equal(CommandPaletteGroup.App, results.Entries[0].Group);
        Assert.False(results.Entries[0].IsRecent);
    }

    [Fact]
    public void Search_RecentBonusOnlyBreaksTiesWithinTheSameTier()
    {
        var host = new FakeCommandPaletteHost();
        var provider = new FakeCommandPaletteProvider(
            "p",
            Item("open-tool-1", "PDF 合并", CommandPaletteGroup.Tool, "pdf-merge"),
            Item("open-tool-2", "PDF 拆分", CommandPaletteGroup.Tool, "pdf-split"));

        var index = new CommandPaletteIndex(new[] { provider }, host);
        var usage = CommandPaletteUsage.Empty.WithUse("open-tool-2", DateTimeOffset.UtcNow);

        var results = index.Search("pdf", usage);

        // 两条都只是 ID 命中（同一档），最近用过的那条排前面。
        Assert.Equal(new[] { "open-tool-2", "open-tool-1" }, results.Entries.Select(e => e.Item.Id).ToArray());
        Assert.True(results.Entries[0].Score > results.Entries[1].Score);
        Assert.True(CommandPaletteIndex.RecentBonus(0) <= CommandPaletteIndex.MaxRecentBonus);
        Assert.Equal(0, CommandPaletteIndex.RecentBonus(99));
    }

    [Fact]
    public void Search_RecentBonusCannotLiftSubtitleHitAboveTitleHit()
    {
        var host = new FakeCommandPaletteHost();
        var provider = new FakeCommandPaletteProvider(
            "p",
            Item("open-title", "安全设置", CommandPaletteGroup.Action),
            Item("open-subtitle", "锁定窗口", CommandPaletteGroup.Action, "安全"));

        var index = new CommandPaletteIndex(new[] { provider }, host);
        var usage = CommandPaletteUsage.Empty.WithUse("open-subtitle", DateTimeOffset.UtcNow);

        var results = index.Search("安全", usage);

        // 标题命中（800 档）必须压过副标题命中（460 档）＋最近使用加分（≤40）。
        Assert.Equal("open-title", results.Entries[0].Item.Id);
    }

    [Fact]
    public void Search_RespectsMaxResults()
    {
        var host = new FakeCommandPaletteHost();
        var items = Enumerable.Range(0, 30)
            .Select(i => Item($"open-tool-{i}", $"工具{i}", CommandPaletteGroup.Tool))
            .ToArray();
        var index = new CommandPaletteIndex(new[] { new FakeCommandPaletteProvider("p", items) }, host);

        Assert.Equal(30, index.Search("工具").Entries.Count);
        Assert.Equal(10, index.Search("工具", maxResults: 10).Entries.Count);
        Assert.True(index.Search("完全不存在").IsEmpty);
    }

    // ----------------------------- 使用记录 -----------------------------

    [Fact]
    public void Usage_RecordsUseTimeAndCount()
    {
        var now = DateTimeOffset.UtcNow;
        var usage = CommandPaletteUsage.Empty
            .WithUse("open-a", now.AddMinutes(-10))
            .WithUse("open-b", now.AddMinutes(-5))
            .WithUse("open-a", now);

        Assert.Equal(new[] { "open-a", "open-b" }, usage.RecentIds(5).ToArray());
        Assert.Equal(2, usage.Entries.First(e => e.CommandId == "open-a").UseCount);
        Assert.True(usage.Contains("OPEN-A"));
        Assert.Empty(usage.RecentIds(0));
    }

    [Fact]
    public void Usage_DropsBlankIdsAndCapsEntries()
    {
        var now = DateTimeOffset.UtcNow;
        var entries = Enumerable.Range(0, CommandPaletteUsage.MaxEntries + 10)
            .Select(i => new CommandPaletteUsageEntry($"open-{i}", now.AddMinutes(i), 1))
            .Append(new CommandPaletteUsageEntry("   ", now, 1))
            .Append(new CommandPaletteUsageEntry("open-0", now.AddHours(1), 9));

        var usage = CommandPaletteUsage.FromEntries(entries);

        Assert.Equal(CommandPaletteUsage.MaxEntries, usage.Entries.Count);
        Assert.DoesNotContain(usage.Entries, e => string.IsNullOrWhiteSpace(e.CommandId));
        // 同 ID 重复时保留时间最新的那条。
        Assert.Equal(9, usage.Entries.First(e => e.CommandId == "open-0").UseCount);
    }

    [Fact]
    public void Usage_PrunesIdsThatNoLongerExist()
    {
        var now = DateTimeOffset.UtcNow;
        var usage = CommandPaletteUsage.Empty.WithUse("open-a", now).WithUse("open-gone", now);

        var pruned = usage.PrunedTo(new[] { "open-a" });

        Assert.Equal(new[] { "open-a" }, pruned.Entries.Select(e => e.CommandId).ToArray());
    }

    [Fact]
    public void FileStore_RoundTripsAndStoresOnlyIdAndTime()
    {
        var store = new CommandPaletteUsageFileStore(_dir);
        var usage = CommandPaletteUsage.Empty.WithUse("open-seatgrid", DateTimeOffset.UtcNow);

        Assert.True(store.Save(usage));

        var loaded = new CommandPaletteUsageFileStore(_dir).Load();
        Assert.Equal(new[] { "open-seatgrid" }, loaded.Entries.Select(e => e.CommandId).ToArray());

        // 文件里只允许出现 ID、时间、次数与版本号。
        var json = File.ReadAllText(store.FilePath);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        Assert.Equal(
            new[] { "schemaVersion", "entries" },
            root.EnumerateObject().Select(p => p.Name).ToArray());
        Assert.Equal(
            new[] { "id", "lastUsedUtc", "useCount" },
            root.GetProperty("entries")[0].EnumerateObject().Select(p => p.Name).ToArray());
        Assert.DoesNotContain("查询", json);
        Assert.DoesNotContain("query", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void FileStore_MissingFileIsEmpty()
    {
        var store = new CommandPaletteUsageFileStore(Path.Combine(_dir, "不存在"));

        Assert.Same(CommandPaletteUsage.Empty, store.Load());
        Assert.Null(store.CorruptBackupPath);
    }

    [Fact]
    public void FileStore_CorruptJsonLoadsAsEmptyAndBacksUpBeforeOverwrite()
    {
        var store = new CommandPaletteUsageFileStore(_dir);
        Directory.CreateDirectory(_dir);
        File.WriteAllText(store.FilePath, "{ 这不是 JSON");

        var loaded = store.Load();

        Assert.Same(CommandPaletteUsage.Empty, loaded);
        Assert.NotNull(store.LastError);
        Assert.Null(store.CorruptBackupPath);

        Assert.True(store.Save(CommandPaletteUsage.Empty.WithUse("open-a", DateTimeOffset.UtcNow)));

        Assert.NotNull(store.CorruptBackupPath);
        Assert.True(File.Exists(store.CorruptBackupPath));
        Assert.Contains("这不是 JSON", File.ReadAllText(store.CorruptBackupPath!));
        Assert.Equal(new[] { "open-a" }, new CommandPaletteUsageFileStore(_dir).Load().Entries.Select(e => e.CommandId).ToArray());
    }

    [Fact]
    public void FileStore_UnknownNewerSchemaIsTreatedAsCorrupt()
    {
        var store = new CommandPaletteUsageFileStore(_dir);
        Directory.CreateDirectory(_dir);
        File.WriteAllText(store.FilePath, """{"schemaVersion": 99, "entries": []}""");

        Assert.Same(CommandPaletteUsage.Empty, store.Load());
        Assert.True(store.Save(CommandPaletteUsage.Empty));
        Assert.NotNull(store.CorruptBackupPath);
    }

    [Fact]
    public void FileStore_EntriesWithBadShapeAreSkippedNotFatal()
    {
        var store = new CommandPaletteUsageFileStore(_dir);
        Directory.CreateDirectory(_dir);
        File.WriteAllText(store.FilePath, """
        {
          "schemaVersion": 1,
          "entries": [
            { "id": "open-a", "lastUsedUtc": "2026-12-14T10:00:00+08:00", "useCount": 3 },
            { "id": "  " },
            { "id": 42 },
            "不是对象",
            { "id": "open-b", "lastUsedUtc": "不是时间" }
          ]
        }
        """);

        var loaded = store.Load();

        Assert.Equal(new[] { "open-a", "open-b" }, loaded.Entries.Select(e => e.CommandId).ToArray());
        Assert.Null(store.CorruptBackupPath);
    }

    [Fact]
    public void FileStore_SaveFailureNeverThrows()
    {
        // 目录位置被一个文件占住：保存必须返回 false 而不是把启动流程炸掉。
        var blocked = Path.Combine(_dir, "blocked");
        File.WriteAllText(blocked, "占位");
        var store = new CommandPaletteUsageFileStore(Path.Combine(blocked, "子目录"));

        Assert.False(store.Save(CommandPaletteUsage.Empty.WithUse("open-a", DateTimeOffset.UtcNow)));
        Assert.NotNull(store.LastError);
    }

    [Fact]
    public void InMemoryStore_NeverTouchesDisk()
    {
        var store = new InMemoryCommandPaletteUsageStore();

        Assert.True(store.Save(CommandPaletteUsage.Empty.WithUse("open-a", DateTimeOffset.UtcNow)));

        Assert.Equal(1, store.SaveCount);
        Assert.Equal(new[] { "open-a" }, store.Load().Entries.Select(e => e.CommandId).ToArray());
        Assert.Equal("(memory)", store.FilePath);
    }

    // ----------------------------- 键位 -----------------------------

    [Theory]
    [InlineData(Key.Enter, KeyModifiers.None, false, true, CommandPaletteKeyIntent.Activate)]
    [InlineData(Key.Up, KeyModifiers.None, false, true, CommandPaletteKeyIntent.MoveUp)]
    [InlineData(Key.Down, KeyModifiers.None, false, true, CommandPaletteKeyIntent.MoveDown)]
    [InlineData(Key.Escape, KeyModifiers.None, false, true, CommandPaletteKeyIntent.Close)]
    [InlineData(Key.K, KeyModifiers.Control, false, true, CommandPaletteKeyIntent.Toggle)]
    [InlineData(Key.K, KeyModifiers.Control, false, false, CommandPaletteKeyIntent.Toggle)]
    [InlineData(Key.K, KeyModifiers.Meta, false, false, CommandPaletteKeyIntent.Toggle)]
    [InlineData(Key.Enter, KeyModifiers.None, true, true, CommandPaletteKeyIntent.None)]
    [InlineData(Key.Escape, KeyModifiers.None, true, true, CommandPaletteKeyIntent.None)]
    [InlineData(Key.Up, KeyModifiers.None, true, true, CommandPaletteKeyIntent.None)]
    [InlineData(Key.Enter, KeyModifiers.Control, false, true, CommandPaletteKeyIntent.None)]
    [InlineData(Key.Down, KeyModifiers.Shift, false, true, CommandPaletteKeyIntent.None)]
    [InlineData(Key.Enter, KeyModifiers.None, false, false, CommandPaletteKeyIntent.None)]
    [InlineData(Key.A, KeyModifiers.None, false, true, CommandPaletteKeyIntent.None)]
    public void KeyPolicy_Decides(
        Key key, KeyModifiers modifiers, bool isComposing, bool isOpen, CommandPaletteKeyIntent expected)
    {
        Assert.Equal(expected, CommandPaletteKeyPolicy.Decide(key, modifiers, isComposing, isOpen));
    }

    // ----------------------------- 焦点归还 -----------------------------

    [Theory]
    [InlineData(true, true, true, true, CommandPaletteFocusReturn.Origin)]
    [InlineData(true, true, false, true, CommandPaletteFocusReturn.Fallback)]
    [InlineData(true, false, false, true, CommandPaletteFocusReturn.Fallback)]
    [InlineData(true, true, false, false, CommandPaletteFocusReturn.None)]
    [InlineData(false, true, true, true, CommandPaletteFocusReturn.None)]
    public void FocusPolicy_Decides(
        bool wants, bool hasOrigin, bool originCanFocus, bool fallbackCanFocus, CommandPaletteFocusReturn expected)
    {
        Assert.Equal(expected, CommandPaletteFocusPolicy.Decide(wants, hasOrigin, originCanFocus, fallbackCanFocus));
    }

    // ----------------------------- 替身 -----------------------------

    [Fact]
    public async Task FakeHost_RecordsCallsAndNeverTouchesNetwork()
    {
        var host = new FakeCommandPaletteHost();
        var provider = new FakeCommandPaletteProvider("p", Item("open-a", "甲"));
        var index = new CommandPaletteIndex(new[] { provider }, host);
        var entry = index.Search("甲").Entries[0];

        var outcome = entry.Item.Execute is { } execute
            ? await execute(host, CancellationToken.None)
            : await host.RunActionAsync(entry.Item.Target!.Key);

        Assert.True(outcome.Succeeded);
        Assert.Single(host.Calls);
        Assert.Equal(0, host.NetworkRequestCount);
    }

    // ----------------------------- 遮罩可见性 -----------------------------

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, true)]
    public void VisibilityPolicy_RequiresBothAViewModelAndAnOpenState(bool hasViewModel, bool isOpen, bool expected)
    {
        // 没有状态机时一律隐藏：IsVisible 的默认值是 true，交给绑定就会在启动时盖住主窗口。
        Assert.Equal(expected, CommandPaletteVisibilityPolicy.ShouldShow(hasViewModel, isOpen));
    }
}
