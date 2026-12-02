using Homework.App.Grading;
using Homework.Core.Grading;
using Homework.Core.Recognition;
using SkiaSharp;
using TeachCraft.Core.Cloud;

namespace TeachCraft.Tests;

/// <summary>
/// todo 20 · AI 批改的本地优先守护（①-④⑥⑦）。
///
/// 每条守护都对应一条可被真实回归打破的契约：默认关闭、走查零请求、无后台定时器、
/// 不把凭据写进日志或异常、批改代码落在识别段之外、ToString 脱敏、装配点唯一。
/// 反向验证（改 Enabled 默认值、往识别段塞 HttpClient、往批改层塞 Timer）见
/// .omo/evidence/20/guard-tests.txt。
/// </summary>
public sealed class HomeworkGradingGuardTests
{
    private const string SentinelKey = "sk-guard-sentinel-9c3f7a21";
    private const string BaseUrl = "https://grader.example.test/v1";
    private const string Model = "vision-grading-test";

    /// <summary>收到请求就计数；不联网、不抛异常，便于断言「零请求」。</summary>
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

    // ---- ① 默认关闭 ---------------------------------------------------------------

    [Fact]
    public void HomeworkGrading_DefaultsToOff()
    {
        Assert.False(HomeworkGradingSettings.Default.Enabled);

        // 空目录（没有 grading-settings.json）加载出来也必须是全关，不能凭空开启。
        // NoopTokenProtector 是产品自带的恒等保护器，不碰 DPAPI，结论与平台无关。
        using var dir = new TempDir();
        Assert.False(new FileHomeworkGradingSettingsStore(dir.Path, new NoopTokenProtector()).Load().Enabled);

        // 接线把「默认关闭」当闸门：地址 / 模型 / 凭据全填好，只要 Enabled=false 就不构造联网引擎。
        var settings = HomeworkGradingSettings.Default with
        {
            BaseUrl = BaseUrl,
            Model = Model,
            ApiKey = SentinelKey,
        };
        Assert.IsType<NoopGradingEngine>(HomeworkGradingWiring.Create(false, settings, new CountingHandler()));
    }

    // ---- ② 走查零请求 ---------------------------------------------------------------

    [Fact]
    public async Task HomeworkGrading_WalkthroughMakesZeroRequests()
    {
        // 走查（截图通道）即使本机偏好写着 Enabled=true 且凭据齐全，也必须一条请求都不发：
        // 构造、批改调用全程零请求。这是「一次截图不能真的去连模型」的可观测证明。
        var handler = new CountingHandler();
        var settings = new HomeworkGradingSettings(
            Enabled: true, BaseUrl: BaseUrl, Model: Model, ApiKey: SentinelKey, MaxEdge: 1800);

        var engine = HomeworkGradingWiring.Create(isWalkthrough: true, settings, handler);
        Assert.IsType<NoopGradingEngine>(engine);

        var question = new GradingQuestion(
            "1", "第 1 题", new NormalizedRect(0.1, 0.2, 0.3, 0.4), "参考答案", 2.5);
        await engine.GradeAsync(
            new SKBitmap(4, 4), question, GradingAnswerSource.TeacherAnswerSheet, CancellationToken.None);

        Assert.Equal(0, handler.RequestCount);
    }

    // ---- ③ 无后台定时器 ---------------------------------------------------------------

    [Fact]
    public void HomeworkGrading_HasNoBackgroundTimers()
    {
        // 与 CloudLayer_HasNoBackgroundTimersOrSockets 的清单刻意不同：批改引擎在单次请求内
        // 允许有界 Task.Delay 退避（HttpGradingEngine.RetryDelay，1s/2s），所以必须自定清单，
        // 不能照抄把 Task.Delay( 也列为禁止项的旧云同步清单——那会把合法退避误伤成假红。
        string[] forbidden = ["Timer", "PeriodicTimer", "ClientWebSocket"];

        var offenders = new List<string>();
        foreach (var (path, text) in RepoRoot.ReadAll(Path.Combine("src", "Homework.Core", "Grading"), ".cs"))
            foreach (var token in forbidden)
                if (text.Contains(token, StringComparison.Ordinal))
                    offenders.Add($"{path} 含后台定时器/常驻 socket 标记「{token}」");

        Assert.True(offenders.Count == 0,
            "批改层不得自带后台定时器或常驻 socket：" + string.Join("；", offenders));
    }

    // ---- ④ 不把凭据写进日志 / 异常 ---------------------------------------------------------------

    [Fact]
    public void HomeworkGrading_DoesNotLogSecrets()
    {
        // 批改面（Core/Grading + App/Grading + 云存档宿主）不得写日志，更不得把 ApiKey
        // 插值进日志或异常消息。ToString 的脱敏行为由 GradingOptions_ToStringMasksKey 单独钉住。
        string[] logApis = ["Console.", "Debug.", "Trace.", "ILogger"];
        string[] logCallMarkers = ["WriteLine", "Console.", "Debug.", "Trace.", "ILogger", "Log."];
        string[] secretTokens = ["ApiKey", "ApiKeyProtected", "AccessToken", "RefreshToken"];

        var surface = RepoRoot.ReadAll(Path.Combine("src", "Homework.Core", "Grading"), ".cs")
            .Concat(RepoRoot.ReadAll(Path.Combine("src", "Homework.App", "Grading"), ".cs"))
            .Append((Path.Combine("src", "Homework.App", "Cloud", "CloudArchiveViewModel.cs"),
                RepoRoot.Read(Path.Combine("src", "Homework.App", "Cloud", "CloudArchiveViewModel.cs"))))
            .Append((Path.Combine("src", "Homework.App", "Cloud", "CloudArchiveWindow.axaml.cs"),
                RepoRoot.Read(Path.Combine("src", "Homework.App", "Cloud", "CloudArchiveWindow.axaml.cs"))));

        var offenders = new List<string>();
        foreach (var (path, text) in surface)
        {
            foreach (var api in logApis)
                if (text.Contains(api, StringComparison.Ordinal))
                    offenders.Add($"{path} 含日志 API「{api}」");

            foreach (var line in text.Split('\n'))
            {
                var trimmed = line.Trim();
                // 携带凭据的行不许出现在日志调用或 throw 里：把 key 插值进异常消息
                // 与写进日志是同一种泄露。
                if (secretTokens.Any(s => trimmed.Contains(s, StringComparison.Ordinal))
                    && logCallMarkers.Concat(["throw"]).Any(m => trimmed.Contains(m, StringComparison.Ordinal)))
                    offenders.Add($"{path} 的日志/异常行含凭据：{trimmed}");

                // 插值闭合形（…ApiKey}）：脱敏覆写之外，任何把 ApiKey 插进字符串的写法都拦下。
                if (trimmed.Contains("ApiKey}", StringComparison.Ordinal))
                    offenders.Add($"{path} 疑似把 ApiKey 插值进字符串：{trimmed}");
            }
        }

        Assert.True(offenders.Count == 0,
            "批改面不得写日志，更不得把凭据写进日志或异常：" + string.Join("；", offenders));
    }

    // ---- ⑤ 批改路径在识别段之外 ---------------------------------------------------------------

    [Fact]
    public void GradingPath_IsOutsideRecognitionSlice()
    {
        // AI 批改是独立能力段：必须位于「提交 / 放弃 / 导出」之后；识别段（本机填涂识别，
        // 本地优先红线最严的一段）里不得出现任何批改代码或网络调用。
        // 与 RecognitionPath_IntroducesNoNetworkEndpoint / RecognitionPath_StillHasNoCloudCalls
        // 同一切法：只扫 BatchWorkspaceViewModel 的识别段，不把同文件其它功能算进来。
        var vm = RepoRoot.Read(Path.Combine("src", "Homework.App", "BatchWorkspaceViewModel.cs"));
        var start = vm.IndexOf("填涂识别 ---", StringComparison.Ordinal);
        var end = vm.IndexOf("提交 / 放弃 / 导出 ---", StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start,
            "未能定位 BatchWorkspaceViewModel 的识别段，测试需随源码更新。");

        var slice = vm[start..end];
        string[] forbidden =
            ["RunGradingAsync", "IGradingEngine", "Grading", "批改", "HttpClient", "http://", "https://"];
        var offenders = new List<string>();
        foreach (var token in forbidden)
            if (slice.Contains(token, StringComparison.Ordinal))
                offenders.Add($"识别段含批改/网络标记「{token}」");

        Assert.True(offenders.Count == 0,
            "识别段里不得出现 AI 批改代码：" + string.Join("；", offenders));

        // 批改入口必须真的存在于「提交 / 放弃 / 导出」段之后，而不是被挪进识别段或删掉。
        var gradingIndex = vm.IndexOf("RunGradingAsync", StringComparison.Ordinal);
        Assert.True(gradingIndex > end, "RunGradingAsync 必须位于「提交 / 放弃 / 导出」段之后。");
    }

    // ---- ⑥ ToString 脱敏 ---------------------------------------------------------------

    [Fact]
    public void GradingOptions_ToStringMasksKey()
    {
        // record 自动生成的 ToString 会把 ApiKey 明文打出来；脱敏覆写必须真的生效，
        // 否则任何拿到 options 的人打印一下就泄露凭据。
        var options = new GradingEngineOptions(BaseUrl, Model, SentinelKey, 4000, 60, 0.2);

        var text = options.ToString();

        Assert.DoesNotContain(SentinelKey, text, StringComparison.Ordinal);
        Assert.Contains("sk-***", text, StringComparison.Ordinal);
        // 其余连接参数仍要可读，排查连接问题时有用。
        Assert.Contains(BaseUrl, text, StringComparison.Ordinal);
        Assert.Contains(Model, text, StringComparison.Ordinal);
    }

    // ---- ⑦ 装配点唯一 ---------------------------------------------------------------

    [Fact]
    public void GradingWiring_IsTheOnlyConstructionPoint()
    {
        // 批改引擎只能经装配点构造：除 HomeworkGradingWiring.cs 外，Homework.App / Homework.Core
        // 下任何 .cs 都不得出现 new HttpGradingEngine——否则走查路径会漏掉「默认关闭」这道闸。
        var wiringRelative = Path.Combine("src", "Homework.App", "Grading", "HomeworkGradingWiring.cs");
        var offenders = RepoRoot.ReadAll(Path.Combine("src", "Homework.App"), ".cs")
            .Concat(RepoRoot.ReadAll(Path.Combine("src", "Homework.Core"), ".cs"))
            .Where(f => !f.Path.EndsWith(wiringRelative, StringComparison.Ordinal))
            .Where(f => f.Text.Contains("new HttpGradingEngine", StringComparison.Ordinal))
            .Select(f => f.Path)
            .ToList();

        Assert.Empty(offenders);
        Assert.Contains("new HttpGradingEngine", RepoRoot.Read(wiringRelative), StringComparison.Ordinal);
        Assert.Contains("HomeworkGradingWiring.Create",
            RepoRoot.Read(Path.Combine("src", "Homework.App", "HomeworkWindow.axaml.cs")),
            StringComparison.Ordinal);

        // 批改工作区只收注入的 IGradingEngine：不自己装配，也不引用装配点。
        var batch = RepoRoot.Read(Path.Combine("src", "Homework.App", "BatchWorkspaceViewModel.cs"));
        Assert.Contains("IGradingEngine engine", batch, StringComparison.Ordinal);
        Assert.DoesNotContain("new HttpGradingEngine", batch, StringComparison.Ordinal);
        Assert.DoesNotContain("HomeworkGradingWiring", batch, StringComparison.Ordinal);
    }
}
