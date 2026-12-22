using Homework.App;
using Homework.App.Grading;
using Homework.Core;
using Homework.Core.Grading;
using Homework.Core.Models;
using Homework.Core.Recognition;
using SkiaSharp;
using System.Text.Json;
using TeachCraft.Core.Cloud;

namespace TeachCraft.Tests;

/// <summary>
/// todo 31 · 批改三条 UI 入口接线：批改模板入口 + 答案卷导入回调 + 批改设置编辑 + 云存档入口。
/// 全部走 VM / 纯函数层，引擎与选文件注入假件，零网络；走查级证据（状态串）见
/// .omo/evidence/31/entry-wiring-tests.txt。
/// </summary>
public sealed class HomeworkGradingEntryWiringTests : IDisposable
{
    private const string SentinelKey = "sk-entry-sentinel-31a7c9";
    private const string BaseUrlV2 = "https://grader.example.test/v2";

    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "TeachCraft", "Homework", "entry-wiring", Guid.NewGuid().ToString("N"));

    public HomeworkGradingEntryWiringTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch { /* 临时目录清理失败不影响测试结论 */ }
    }

    private sealed class CountingHandler : HttpMessageHandler
    {
        public int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("{}"),
            });
        }
    }

    private sealed class BodyRecordingHandler : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken));
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("{}"),
            };
        }
    }

    private sealed class FailingSettingsStore : IHomeworkGradingSettingsStore
    {
        public HomeworkGradingSettings Load() => HomeworkGradingSettings.Default;
        public void Save(HomeworkGradingSettings settings) { }
        public string Path => "";
        public bool TrySave(HomeworkGradingSettings settings) => false;
        public string? LastError => "本机目录不可写（测试假件）。";
    }

    /// <summary>按调用次序返回可读答案的假引擎：同版式逐题读取时第 1 题 → 3、第 2 题 → 4。</summary>
    private sealed class AnswerSheetFakeEngine : IGradingEngine
    {
        public int CallCount { get; private set; }

        public Task<GradingResult> GradeAsync(
            SKBitmap crop, GradingQuestion question, GradingAnswerSource source, CancellationToken token)
        {
            CallCount++;
            var answer = CallCount == 1 ? "3" : "4";
            return Task.FromResult(new GradingResult(
                GradingVerdict.Correct, answer, null, null, 0.9d, null, "fake",
                DateTimeOffset.UtcNow, question.Rect, question.Score));
        }
    }

    private string NewPng(string name)
    {
        var path = Path.Combine(_root, name + ".png");
        using var bitmap = new SKBitmap(120, 160);
        using (var canvas = new SKCanvas(bitmap)) canvas.Clear(SKColors.White);
        using (var stream = File.Create(path))
            Assert.True(bitmap.Encode(stream, SKEncodedImageFormat.Png, 100));
        return path;
    }

    private static GradingTemplate TwoQuestionTemplate() => new(
        Guid.NewGuid(), "入口测试模板", 120, 160,
        GradingAnswerSource.TeacherAnswerSheet, GradingAnswerSheetForm.SameLayoutAsPaper,
        GradingScoreMode.Correctness,
        [
            new GradingQuestion("1", "第一题", new NormalizedRect(0.05, 0.05, 0.3, 0.2), null, 5d),
            new GradingQuestion("2", "第二题", new NormalizedRect(0.05, 0.4, 0.3, 0.2), null, 5d),
        ]);

    private static GradingTemplateViewModel EditorWithTwoRegions(IGradingTemplateStore store)
    {
        var vm = new GradingTemplateViewModel(store);
        vm.AddRegion(new NormalizedRect(0.05, 0.05, 0.3, 0.2), "1");
        vm.AddRegion(new NormalizedRect(0.05, 0.4, 0.3, 0.2), "2");
        return vm;
    }

    private static async Task WaitForAsync(Func<bool> condition, int seconds = 5)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition() && DateTime.UtcNow < deadline)
            await Task.Delay(20);
        Assert.True(condition(), "等待条件超时。");
    }

    // ----------------------------- ② 批改设置编辑 -----------------------------

    [Fact]
    public void SettingsSave_FlipsCanRunGrading_AndWiringBuildsHttpEngine()
    {
        using var dir = new TempDir();
        var store = new FileHomeworkGradingSettingsStore(dir.Path, new NoopTokenProtector());
        var shell = new HomeworkViewModel();
        shell.BeginNewBatch();
        var ws = shell.Workspace!;
        var template = TwoQuestionTemplate();
        shell.ConfigureGrading(store.Load(), [template]);

        Assert.False(ws.CanRunGrading);
        Assert.Contains("未启用批改", ws.GradingButtonTip, StringComparison.Ordinal);
        Assert.Contains("「批改设置」", ws.GradingButtonTip, StringComparison.Ordinal);

        var editor = new GradingSettingsViewModel(store, onSaved: () =>
            shell.ConfigureGrading(store.Load(), [template]));
        editor.Load();
        Assert.False(editor.Enabled);
        Assert.False(editor.CloudArchiveEnabled);

        editor.Enabled = true;
        editor.BaseUrl = BaseUrlV2;
        editor.Model = "vision-entry-test";
        editor.ApiKey = SentinelKey;

        Assert.True(editor.Save());

        var saved = store.Load();
        Assert.True(saved.Enabled);
        Assert.Equal(BaseUrlV2, saved.BaseUrl);
        Assert.Equal(SentinelKey, saved.ApiKey);
        Assert.DoesNotContain(SentinelKey, editor.StatusText, StringComparison.Ordinal);

        // 保存回调刷新了外壳，工作区的批改门槛随之打开。
        Assert.True(ws.CanRunGrading);
        Assert.Contains("入口测试模板", ws.GradingButtonTip, StringComparison.Ordinal);

        // 装配点按新设置返回联网引擎（注入假 handler；尚未发请求）。
        var handler = new CountingHandler();
        var engine = HomeworkGradingWiring.Create(false, store.Load(), handler);
        Assert.IsType<HttpGradingEngine>(engine);
        Assert.Equal(0, handler.RequestCount);
    }

    [Fact]
    public void SettingsSave_FailingStore_FailsClosedAndSkipsRefresh()
    {
        var store = new FailingSettingsStore();
        var refreshed = 0;
        var editor = new GradingSettingsViewModel(store, onSaved: () => refreshed++);
        editor.Load();
        editor.Enabled = true;

        Assert.False(editor.Save());
        Assert.Equal(0, refreshed);
        Assert.Contains("不可写", editor.StatusText, StringComparison.Ordinal);
        Assert.False(store.Load().Enabled);
    }

    [Fact]
    public void SettingsSave_EmptyKey_StillSucceeds_AndButtonStaysDisabled()
    {
        using var dir = new TempDir();
        var store = new FileHomeworkGradingSettingsStore(dir.Path, new NoopTokenProtector());
        var shell = new HomeworkViewModel();
        shell.BeginNewBatch();
        var ws = shell.Workspace!;
        var template = TwoQuestionTemplate();
        shell.ConfigureGrading(store.Load(), [template]);

        var editor = new GradingSettingsViewModel(store, onSaved: () =>
            shell.ConfigureGrading(store.Load(), [template]));
        editor.Load();
        editor.BaseUrl = BaseUrlV2;
        editor.Model = "vision-entry-test";
        // key 留空：TrySave 仍成功（信封允许空 key），开关关着时提示仍是「未启用批改」。
        Assert.True(editor.Save());
        Assert.Equal(0, store.Load().ApiKey.Length);
        shell.ConfigureGrading(store.Load(), [template]);
        Assert.False(ws.CanRunGrading);
        Assert.Contains("未启用批改", ws.GradingButtonTip, StringComparison.Ordinal);

        // 开关开 + key 空：按钮门槛放开，但装配点仍拒绝构造联网引擎（缺 key → Noop）。
        editor.Load();
        editor.Enabled = true;
        Assert.True(editor.Save());
        shell.ConfigureGrading(store.Load(), [template]);
        Assert.True(ws.CanRunGrading);
        Assert.IsType<NoopGradingEngine>(
            HomeworkGradingWiring.Create(false, store.Load(), new CountingHandler()));
    }

    [Fact]
    public void SettingsSave_PreservesFieldsOutsideTheEditor()
    {
        using var dir = new TempDir();
        var store = new FileHomeworkGradingSettingsStore(dir.Path, new NoopTokenProtector());
        store.TrySave(new HomeworkGradingSettings(
            Enabled: false, DoublePass: true, ConfirmBeforeRun: false,
            CloudArchiveEnabled: true, CloudArchiveRetentionDays: 7,
            MarksOnlyDefault: true, MaxEdge: 3000, RegionMargin: 0.01));

        var editor = new GradingSettingsViewModel(store);
        editor.Load();
        editor.Enabled = true;
        editor.BaseUrl = BaseUrlV2;
        editor.Model = "vision-entry-test";
        editor.ApiKey = SentinelKey;

        Assert.True(editor.Save());

        var saved = store.Load();
        Assert.True(saved.DoublePass);
        Assert.False(saved.ConfirmBeforeRun);
        Assert.True(saved.CloudArchiveEnabled);
        Assert.Equal(7, saved.CloudArchiveRetentionDays);
        Assert.True(saved.MarksOnlyDefault);
        Assert.Equal(3000, saved.MaxEdge);
        Assert.Equal(0.01, saved.RegionMargin, 5);
    }

    [Fact]
    public void SettingsPanel_MasksApiKeyInput()
    {
        var xaml = RepoRoot.Read(Path.Combine("src", "Homework.App", "Grading", "GradingSettingsPanel.axaml"));

        Assert.DoesNotContain("<Style Selector=", xaml, StringComparison.Ordinal);
        var nameAt = xaml.IndexOf("API 密钥", StringComparison.Ordinal);
        Assert.True(nameAt > 0, "找不到 API 密钥字段。");
        var elementStart = xaml.LastIndexOf("<TextBox", nameAt, StringComparison.Ordinal);
        var elementEnd = xaml.IndexOf("/>", nameAt, StringComparison.Ordinal);
        Assert.True(elementStart >= 0 && elementEnd > elementStart, "API 密钥字段结构异常。");
        var keyElement = xaml[elementStart..elementEnd];
        Assert.Contains("PasswordChar", keyElement, StringComparison.Ordinal);
    }

    [Fact]
    public void Effort_SettingsPanel_ContainsEffortFieldAndWarning()
    {
        var xaml = RepoRoot.Read(Path.Combine("src", "Homework.App", "Grading", "GradingSettingsPanel.axaml"));

        Assert.Contains("effort（思考强度，留空由服务端决定）", xaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"{Binding Effort, Mode=TwoWay}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("low / medium / high / max", xaml, StringComparison.Ordinal);
        Assert.Contains(
            "提示：effort=max 时服务端有输出预算下限；低于它时思考会吃掉大半预算、正文可能被截断（抬的是上限，不是目标长度）。客户端不再设置 max_tokens。",
            xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void Effort_SettingsViewModel_RoundTripsThroughStore()
    {
        using var dir = new TempDir();
        var store = new FileHomeworkGradingSettingsStore(dir.Path, new NoopTokenProtector());

        var editor = new GradingSettingsViewModel(store);
        editor.Load();
        Assert.Equal(string.Empty, editor.Effort);

        editor.Effort = " high ";
        Assert.True(editor.Save());

        Assert.Equal("high", store.Load().Effort);
        var reloaded = new GradingSettingsViewModel(store);
        reloaded.Load();
        Assert.Equal("high", reloaded.Effort);
    }

    [Fact]
    public async Task Effort_Wiring_PassesSettingsEffortIntoRequestBody()
    {
        using var dir = new TempDir();
        var store = new FileHomeworkGradingSettingsStore(dir.Path, new NoopTokenProtector());
        var editor = new GradingSettingsViewModel(store);
        editor.Load();
        editor.Enabled = true;
        editor.BaseUrl = BaseUrlV2;
        editor.Model = "vision-entry-test";
        editor.ApiKey = SentinelKey;
        editor.Effort = "high";
        Assert.True(editor.Save());

        var handler = new BodyRecordingHandler();
        var engine = HomeworkGradingWiring.Create(false, store.Load(), handler);
        using var crop = new SKBitmap(16, 12);
        var question = new GradingQuestion(
            "1", "接线测试", new NormalizedRect(0, 0, 1, 1), null, 5d);
        await engine.GradeAsync(
            crop, question, GradingAnswerSource.TeacherAnswerSheet, CancellationToken.None);

        var request = Assert.Single(handler.Bodies);
        using var body = JsonDocument.Parse(request);
        Assert.Equal("high", body.RootElement.GetProperty("effort").GetString());
        Assert.False(
            body.RootElement.TryGetProperty("max_tokens", out _),
            "装配点产出的请求同样不得携带 max_tokens。");
    }

    // ----------------------------- ③ 云存档入口门控 -----------------------------

    [Fact]
    public void ArchiveEntry_GatesOnSettingsPagesAndBusy()
    {
        var shell = new HomeworkViewModel();
        shell.BeginNewBatch();
        var ws = shell.Workspace!;
        var template = TwoQuestionTemplate();

        shell.ConfigureGrading(HomeworkGradingSettings.Default, [template]);
        Assert.False(ws.CanOpenCloudArchive);
        Assert.Contains("云存档未开启", ws.CloudArchiveEntryTip, StringComparison.Ordinal);

        shell.ConfigureGrading(
            HomeworkGradingSettings.Default with { CloudArchiveEnabled = true }, [template]);
        Assert.False(ws.CanOpenCloudArchive);
        Assert.Contains("还没有试卷页", ws.CloudArchiveEntryTip, StringComparison.Ordinal);

        Assert.True(ws.Batch.TryAddPage(NewPng("p"), HomeworkPageKind.Image, 1, "h1",
            120, 160, out _, out _));
        Assert.True(ws.CanOpenCloudArchive);

        ws.IsGradingWindowBusy = true;
        Assert.False(ws.CanOpenCloudArchive);
        Assert.Contains("正在处理", ws.CloudArchiveEntryTip, StringComparison.Ordinal);
        ws.IsGradingWindowBusy = false;
        Assert.True(ws.CanOpenCloudArchive);

        // 开关重新关上 → 立刻置灰（ReloadGradingOptions 一进来就会重算）。
        shell.ConfigureGrading(HomeworkGradingSettings.Default, [template]);
        Assert.False(ws.CanOpenCloudArchive);
    }

    [Fact]
    public void CloudArchivePapers_SnapshotCarriesGradingJson()
    {
        var batch = HomeworkBatch.Create("入口批次");
        var cls = new HomeworkClass(Guid.NewGuid(), "八年级1班");
        var student = new HomeworkStudent(Guid.NewGuid(), cls.Id, "01", "苏晚晴");
        batch.LoadRoster([cls], [student]);
        Assert.True(batch.TryAddPage(NewPng("p"), HomeworkPageKind.Image, 1, "h1",
            120, 160, out var page, out _));
        batch.Match(page!.Id, student.Id);
        var template = TwoQuestionTemplate();
        batch.SetGrading(page.Id, new Dictionary<string, GradingResult>
        {
            ["1"] = new(GradingVerdict.Correct, "3", null, null, 0.9d, null, "fake",
                DateTimeOffset.UtcNow, template.Questions[0].Rect, 5d),
        });

        var json = GradingResult.ToJson(batch.GradingsOf(page.Id));
        Assert.NotNull(json);
        Assert.Contains("\"verdict\"", json, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"Correct\"", json, StringComparison.Ordinal);
        Assert.Null(GradingResult.ToJson(null));
        Assert.Null(GradingResult.ToJson(new Dictionary<string, GradingResult>()));
    }

    // ----------------------------- ① 答案卷导入回调 -----------------------------

    [Fact]
    public async Task ImportFlow_NoFileSelected_PromptsAndCallsNothing()
    {
        var engine = new AnswerSheetFakeEngine();
        var editor = EditorWithTwoRegions(new NoopGradingTemplateStore());
        var flow = new GradingAnswerSheetImportFlow(
            new NoopHomeworkGradingSettingsStore(), isWalkthrough: false,
            pickAnswerSheetAsync: () => Task.FromResult<string?>(null),
            engineOverride: engine);

        var outcome = await flow.RunAsync(editor);

        Assert.Equal(GradingAnswerSheetImportFlow.ImportOutcome.NoFile, outcome);
        Assert.Contains("未选择答案卷", editor.StatusText, StringComparison.Ordinal);
        Assert.Equal(0, engine.CallCount);
        Assert.False(editor.HasImportRows);
        Assert.Equal(string.Empty, editor.Questions[0].Answer);
    }

    [Fact]
    public async Task ImportFlow_InvalidDraft_ReportsReadableReason()
    {
        var engine = new AnswerSheetFakeEngine();
        var editor = new GradingTemplateViewModel(new NoopGradingTemplateStore());
        var flow = new GradingAnswerSheetImportFlow(
            new NoopHomeworkGradingSettingsStore(), isWalkthrough: false,
            pickAnswerSheetAsync: () => Task.FromResult<string?>(NewPng("answer")),
            engineOverride: engine);

        var outcome = await flow.RunAsync(editor);

        Assert.Equal(GradingAnswerSheetImportFlow.ImportOutcome.InvalidDraft, outcome);
        Assert.Contains("框选", editor.StatusText, StringComparison.Ordinal);
        Assert.Equal(0, engine.CallCount);
    }

    [Fact]
    public async Task ImportFlow_RejectsUnsupportedFile_BeforeAnyEngineCall()
    {
        var txtPath = Path.Combine(_root, "answer.txt");
        await File.WriteAllTextAsync(txtPath, "1. 3\n2. 4");
        var engine = new AnswerSheetFakeEngine();
        var editor = EditorWithTwoRegions(new NoopGradingTemplateStore());
        var flow = new GradingAnswerSheetImportFlow(
            new NoopHomeworkGradingSettingsStore(), isWalkthrough: false,
            pickAnswerSheetAsync: () => Task.FromResult<string?>(txtPath),
            engineOverride: engine);

        await Assert.ThrowsAsync<HomeworkException>(() => flow.RunAsync(editor));

        Assert.Equal(0, engine.CallCount);
        Assert.False(editor.HasImportRows);
    }

    [Fact]
    public async Task ImportFlow_FakeEngine_AlignedRows_ConfirmWritesAnswersAndSaves()
    {
        var templateStore = new FileGradingTemplateStore(_root);
        var editor = EditorWithTwoRegions(templateStore);
        var engine = new AnswerSheetFakeEngine();
        var flow = new GradingAnswerSheetImportFlow(
            new NoopHomeworkGradingSettingsStore(), isWalkthrough: false,
            pickAnswerSheetAsync: () => Task.FromResult<string?>(NewPng("answer")),
            engineOverride: engine);

        var runTask = flow.RunAsync(editor);
        await WaitForAsync(() => editor.ImportRows.Count == 2);

        // 按题号对齐：两行都是「已读到」，缺题不挪用邻题答案。
        Assert.True(editor.HasImportRows);
        Assert.Equal("1", editor.ImportRows[0].QuestionId);
        Assert.Equal("3", editor.ImportRows[0].Answer);
        Assert.True(editor.ImportRows[0].IsRead);
        Assert.Equal("2", editor.ImportRows[1].QuestionId);
        Assert.Equal("4", editor.ImportRows[1].Answer);
        Assert.Equal(2, engine.CallCount);

        editor.ImportRows[0].Answer = "9";
        editor.ConfirmImport();
        var outcome = await runTask;

        Assert.Equal(GradingAnswerSheetImportFlow.ImportOutcome.Saved, outcome);
        Assert.False(editor.HasImportRows);
        Assert.Equal("9", editor.Questions.Single(q => q.Id == "1").Answer);
        Assert.Equal("4", editor.Questions.Single(q => q.Id == "2").Answer);

        var saved = templateStore.Load(editor.Id);
        Assert.NotNull(saved);
        Assert.Equal("9", saved!.Questions.Single(q => q.Id == "1").Answer);
        Assert.Equal("4", saved.Questions.Single(q => q.Id == "2").Answer);
    }

    [Fact]
    public async Task ImportFlow_Cancelled_LeavesTemplateAndStoreUntouched()
    {
        var templateStore = new FileGradingTemplateStore(Path.Combine(_root, "cancel"));
        var editor = EditorWithTwoRegions(templateStore);
        var engine = new AnswerSheetFakeEngine();
        var flow = new GradingAnswerSheetImportFlow(
            new NoopHomeworkGradingSettingsStore(), isWalkthrough: false,
            pickAnswerSheetAsync: () => Task.FromResult<string?>(NewPng("answer")),
            engineOverride: engine);

        var runTask = flow.RunAsync(editor);
        await WaitForAsync(() => editor.ImportRows.Count == 2);
        editor.CancelImport();

        var outcome = await runTask;

        Assert.Equal(GradingAnswerSheetImportFlow.ImportOutcome.Cancelled, outcome);
        Assert.False(editor.HasImportRows);
        Assert.Equal(string.Empty, editor.Questions[0].Answer);
        Assert.Empty(templateStore.List());
    }

    [Fact]
    public async Task ImportFlow_ProductionPath_UsesWiringNoopWhenDisabled()
    {
        // 没有注入引擎时必须走装配点：默认设置（开关关）→ Noop，引擎一个题都读不到，导入如实失败。
        var editor = EditorWithTwoRegions(new NoopGradingTemplateStore());
        var flow = new GradingAnswerSheetImportFlow(
            new NoopHomeworkGradingSettingsStore(), isWalkthrough: false,
            pickAnswerSheetAsync: () => Task.FromResult<string?>(NewPng("answer")));

        await Assert.ThrowsAsync<HomeworkException>(() => flow.RunAsync(editor));
        Assert.False(editor.HasImportRows);
    }

    // ----------------------------- ④ 视图切换不丢共享批改状态 -----------------------------

    [Fact]
    public async Task ViewSwitches_PreserveSharedGradingState()
    {
        var batch = HomeworkBatch.Create("切换批次");
        var cls = new HomeworkClass(Guid.NewGuid(), "八年级1班");
        var student = new HomeworkStudent(Guid.NewGuid(), cls.Id, "01", "苏晚晴");
        batch.LoadRoster([cls], [student]);
        Assert.True(batch.TryAddPage(NewPng("p"), HomeworkPageKind.Image, 1, "h1",
            120, 160, out var page, out _));
        batch.Match(page!.Id, student.Id);

        var ws = new BatchWorkspaceViewModel(batch);
        var template = TwoQuestionTemplate();
        ws.ConfigureGrading(HomeworkGradingSettings.Default with { Enabled = true }, [template]);

        var engine = new AnswerSheetFakeEngine();
        await ws.RunGradingAsync(template, engine, HomeworkGradingSettings.Default, null, CancellationToken.None);

        var before = batch.GradingsOf(page.Id)!;
        Assert.NotEmpty(before);
        var beforeKeys = before.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray();
        var beforeVerdicts = before.ToDictionary(kv => kv.Key, kv => kv.Value.Verdict);
        var canUndoBefore = ws.CanUndo;
        Assert.True(canUndoBefore);

        // 人工批改 → 按题批 → 进度表 → 逐级互斥切回，批改结果与撤销栈原样。
        ws.IsManualGrading = true;
        Assert.True(ws.IsManualGrading);
        ws.IsQuestionMajor = true;
        Assert.True(ws.IsQuestionMajor);
        Assert.False(ws.IsManualGrading);
        ws.IsProgressView = true;
        Assert.True(ws.IsProgressView);
        Assert.False(ws.IsQuestionMajor);

        var afterKeys = batch.GradingsOf(page.Id)!.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray();
        Assert.Equal(beforeKeys, afterKeys);
        foreach (var (id, verdict) in beforeVerdicts)
            Assert.Equal(verdict, batch.GradingsOf(page.Id)![id].Verdict);
        Assert.Equal(canUndoBefore, ws.CanUndo);
        Assert.Same(template, ws.SelectedGradingTemplate);
        Assert.True(ws.CanRunGrading);
        Assert.True(ws.CanEnterQuestionMajor);

        ws.IsProgressView = false;
        Assert.False(ws.IsProgressView);
        Assert.Equal(beforeKeys, batch.GradingsOf(page.Id)!.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray());
    }

    // ----------------------------- ⑤ 入口存在与提示指向 -----------------------------

    [Fact]
    public void WorkspaceToolbar_ExposesTheThreeEntries_KeepsFillInTemplateEntry()
    {
        var xaml = RepoRoot.Read(Path.Combine("src", "Homework.App", "HomeworkWindow.axaml"));

        Assert.Contains("Content=\"布置作业…\"", xaml, StringComparison.Ordinal);
        Assert.Contains("OnOpenGradingTemplate", xaml, StringComparison.Ordinal);
        Assert.Contains("Content=\"批改设置\"", xaml, StringComparison.Ordinal);
        Assert.Contains("OnToggleGradingSettings", xaml, StringComparison.Ordinal);
        Assert.Contains("Content=\"云存档…\"", xaml, StringComparison.Ordinal);
        Assert.Contains("OnOpenCloudArchive", xaml, StringComparison.Ordinal);
        Assert.Contains("CanOpenCloudArchive", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("<grading:GradingSettingsPanel", xaml, StringComparison.Ordinal);
        Assert.Contains("IsGradingSettingsOpen", xaml, StringComparison.Ordinal);
        var code = RepoRoot.Read(Path.Combine("src", "Homework.App", "HomeworkWindow.axaml.cs"));
        Assert.Contains("new GradingSettingsWindow(", code, StringComparison.Ordinal);

        // 既有的「模板…」（填涂识别）入口原样保留。
        Assert.Contains("Content=\"模板…\"", xaml, StringComparison.Ordinal);
        Assert.Contains("OnOpenTemplateDialog", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void EmptyTemplateHints_PointToTheRealGradingTemplateEntry()
    {
        var vm = RepoRoot.Read(Path.Combine("src", "Homework.App", "BatchWorkspaceViewModel.cs"));
        Assert.DoesNotContain("「模板…」里新建", vm, StringComparison.Ordinal);
        Assert.DoesNotContain("「批改模板…」", vm, StringComparison.Ordinal);
        Assert.Contains("「布置作业…」里新建", vm, StringComparison.Ordinal);
        Assert.Contains("「批改设置」里打开开关", vm, StringComparison.Ordinal);

        var window = RepoRoot.Read(Path.Combine("src", "Homework.App", "HomeworkWindow.axaml.cs"));
        Assert.DoesNotContain("「模板…」里新建", window, StringComparison.Ordinal);
        Assert.DoesNotContain("「批改模板…」", window, StringComparison.Ordinal);
        Assert.Contains("「布置作业…」里新建", window, StringComparison.Ordinal);
        Assert.Contains("「批改设置」里打开开关", window, StringComparison.Ordinal);
    }

    [Fact]
    public void GradingTemplateEditor_WindowShowsImportConfirmationSection()
    {
        var xaml = RepoRoot.Read(Path.Combine("src", "Homework.App", "Grading", "GradingTemplateWindow.axaml"));

        Assert.Contains("答案卷确认", xaml, StringComparison.Ordinal);
        Assert.Contains("HasImportRows", xaml, StringComparison.Ordinal);
        Assert.Contains("GradingImportRow", xaml, StringComparison.Ordinal);
        Assert.Contains("OnConfirmImport", xaml, StringComparison.Ordinal);
        Assert.Contains("OnCancelImport", xaml, StringComparison.Ordinal);

        var codeBehind = RepoRoot.Read(Path.Combine("src", "Homework.App", "Grading", "GradingTemplateWindow.axaml.cs"));
        Assert.Contains("OnConfirmImport", codeBehind, StringComparison.Ordinal);
        Assert.Contains("OnCancelImport", codeBehind, StringComparison.Ordinal);
    }

    [Fact]
    public void EntryHost_AssignsImportCallback_AndReloadsAfterEditorCloses()
    {
        var window = RepoRoot.Read(Path.Combine("src", "Homework.App", "HomeworkWindow.axaml.cs"));

        // 回调必须被宿主赋值（F4 W1 的断线）；编辑器关闭后必须刷新下拉与门槛（F4 W1 后果链）。
        Assert.Contains("editor.ImportAnswerSheetAsync = () => flow.RunAsync(editor);", window, StringComparison.Ordinal);
        Assert.Contains("new GradingAnswerSheetImportFlow(", window, StringComparison.Ordinal);
        Assert.Contains("await window.ShowDialog<bool>(this);", window, StringComparison.Ordinal);
        Assert.Contains("ReloadGradingOptions();", window, StringComparison.Ordinal);
        Assert.Contains("CloudArchiveWindow.Create(", window, StringComparison.Ordinal);
        Assert.Contains("new FileCloudArchiveExporter()", window, StringComparison.Ordinal);
    }
}
