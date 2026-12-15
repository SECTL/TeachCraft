using TeachCraft.App.Agent;
using TeachCraft.Core.Agent;

namespace TeachCraft.Tests;

/// <summary>
/// CC Switch 风格多供应商、模型列表、会话内切换、子代理模型与并发上限调度测试。
/// 全部使用临时目录或内存双端；使用合成地址与合成密钥，不联网、不碰真实 %LOCALAPPDATA%。
/// </summary>
public sealed class AgentModelHubTests
{
    private static readonly DateTimeOffset Now = new(2026, 9, 7, 9, 0, 0, TimeSpan.FromHours(8));

    private sealed class CapturingClient : IAgentModelClient
    {
        private readonly Func<AgentChatRequest, CancellationToken, Task<AgentChatResult>> _handler;

        public CapturingClient(Func<AgentChatRequest, CancellationToken, Task<AgentChatResult>>? handler = null)
        {
            _handler = handler ?? ((req, _) => Task.FromResult(AgentChatResult.Ok($"ok:{req.Model}")));
        }

        public List<AgentChatRequest> Requests { get; } = [];

        public Task<AgentChatResult> CompleteAsync(AgentChatRequest request, CancellationToken cancellationToken = default)
        {
            lock (Requests)
                Requests.Add(request);
            return _handler(request, cancellationToken);
        }
    }

    private static string NewTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "teachcraft-hub-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public void FileHubStore_RoundtripsMultiProviderConfig_WithoutLeakingSecrets()
    {
        var dir = NewTempDir();
        try
        {
            var hubStore = new FileAgentModelHubStore(dir);
            var secretStore = new FileAgentProfileSecretStore(dir);

            var ds = AgentProviderProfile.Create(
                "DeepSeek 主站", "deepseek", "https://api.deepseek.invalid/v1",
                ["deepseek-chat", "deepseek-reasoner", "deepseek-coder"],
                "deepseek-chat", "deepseek-coder", 60, Now);
            var oa = AgentProviderProfile.Create(
                "OpenAI 网关", "openai", "https://openai.invalid/v1",
                ["gpt-4o", "gpt-4o-mini"], "gpt-4o", "", 45, Now);

            var hub = new AgentModelHubConfig(
                AgentModelHubConfig.CurrentSchemaVersion,
                Enabled: true,
                SendContext: true,
                ActiveProfileId: ds.Id,
                Profiles: [ds, oa],
                SubagentConcurrencyLimit: 5,
                ContextTurnLimit: 16,
                Temperature: 0.4,
                SystemPromptAppendix: "只返回表格结构化步骤。");

            Assert.True(hubStore.Save(hub));
            Assert.True(secretStore.Save(ds.Id, "sk-synthetic-deepseek-1111"));
            Assert.True(secretStore.Save(oa.Id, "sk-synthetic-openai-2222"));

            var json = File.ReadAllText(hubStore.FilePath);
            Assert.DoesNotContain("sk-synthetic", json, StringComparison.Ordinal);

            var reloaded = hubStore.Load();
            Assert.Null(reloaded.Error);
            Assert.NotNull(reloaded.Config);
            Assert.Equal(2, reloaded.Config!.Profiles.Count);
            Assert.Equal(ds.Id, reloaded.Config.ActiveProfileId);
            Assert.Equal("deepseek-coder", reloaded.Config.ActiveProfile!.EffectiveSubagentModel);
            Assert.Equal(5, reloaded.Config.SubagentConcurrencyLimit);
            Assert.Equal(16, reloaded.Config.ContextTurnLimit);
            Assert.Equal(0.4, reloaded.Config.Temperature);
            Assert.Equal("只返回表格结构化步骤。", reloaded.Config.SystemPromptAppendix);

            Assert.Equal("sk-synthetic-deepseek-1111", secretStore.Load(ds.Id));
            Assert.Equal("sk-synthetic-openai-2222", secretStore.Load(oa.Id));

            Assert.True(secretStore.Clear(ds.Id));
            Assert.Null(secretStore.Load(ds.Id));
            Assert.Equal("sk-synthetic-openai-2222", secretStore.Load(oa.Id));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void FileHubStore_CorruptJsonBacksUpAndRecoverCleanly()
    {
        var dir = NewTempDir();
        try
        {
            var hubStore = new FileAgentModelHubStore(dir);
            Directory.CreateDirectory(dir);
            File.WriteAllText(hubStore.FilePath, "{ broken-json");

            var loaded = hubStore.Load();
            Assert.Null(loaded.Config);
            Assert.NotNull(loaded.Error);

            Assert.True(hubStore.Save(AgentModelHubConfig.CreateDefault(Now)));
            Assert.Single(Directory.GetFiles(dir, "model-hub.corrupt-*.json"));
            Assert.NotNull(hubStore.Load().Config);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void BootstrapFromLegacy_AndToLegacySettings_StayConsistent()
    {
        var legacy = new AgentModelSettings(
            Enabled: true,
            BaseUrl: "https://legacy.invalid/v1/",
            Model: "legacy-model",
            SendContext: true,
            TimeoutSeconds: 45);

        var hub = AgentModelHubConfig.BootstrapFromLegacy(legacy, Now);
        Assert.True(hub.Enabled);
        Assert.True(hub.SendContext);
        Assert.Single(hub.Profiles);
        Assert.Equal("https://legacy.invalid/v1", hub.ActiveProfile!.BaseUrl);
        Assert.Equal("legacy-model", hub.ActiveProfile.ActiveModel);
        Assert.Equal("legacy-model", hub.ActiveProfile.EffectiveSubagentModel);

        var roundtrip = hub.ToLegacySettings();
        Assert.Equal(legacy.Normalized(), roundtrip);
    }

    [Fact]
    public async Task SubagentDispatcher_UsesDedicatedSubagentModel_OrFallsBackToPrimary()
    {
        var client = new CapturingClient();
        var dedicatedProfile = AgentProviderProfile.Create(
            "DeepSeek", "deepseek", "https://ds.invalid/v1",
            ["deepseek-chat", "deepseek-coder"],
            activeModel: "deepseek-chat",
            subagentModel: "deepseek-coder",
            now: Now);
        var hub = AgentModelHubConfig.CreateDefault(Now) with
        {
            Enabled = true,
            ActiveProfileId = dedicatedProfile.Id,
            Profiles = [dedicatedProfile],
            Temperature = 0.25,
        };

        var dedicatedResults = await AgentSubagentDispatcher.RunBatchAsync(
            client, hub, "sk-synth-1", ["a", "b"],
            item => [new AgentChatMessage("user", item)]);

        Assert.Equal(2, dedicatedResults.Count);
        Assert.All(dedicatedResults, r => Assert.True(r.Success));
        Assert.Equal(2, client.Requests.Count);
        Assert.All(client.Requests, req =>
        {
            Assert.Equal("deepseek-coder", req.Model);
            Assert.Equal(0.25, req.Temperature);
        });

        client.Requests.Clear();
        var fallbackProfile = dedicatedProfile with { SubagentModel = string.Empty };
        var fallbackHub = hub with { Profiles = [fallbackProfile] };
        await AgentSubagentDispatcher.RunBatchAsync(
            client, fallbackHub, "sk-synth-1", ["x"],
            item => [new AgentChatMessage("user", item)]);

        Assert.Single(client.Requests);
        Assert.Equal("deepseek-chat", client.Requests[0].Model);
    }

    [Fact]
    public async Task SubagentDispatcher_StrictlyEnforcesConcurrencyLimit()
    {
        var inFlight = 0;
        var maxObserved = 0;
        var lockObj = new object();

        var client = new CapturingClient(async (req, ct) =>
        {
            var current = Interlocked.Increment(ref inFlight);
            lock (lockObj)
            {
                if (current > maxObserved) maxObserved = current;
            }
            await Task.Delay(35, ct);
            Interlocked.Decrement(ref inFlight);
            return AgentChatResult.Ok("done");
        });

        var profile = AgentProviderProfile.Create(
            "Provider", "custom", "https://batch.invalid/v1",
            ["m-main", "m-sub"], "m-main", "m-sub", now: Now);
        var hub = AgentModelHubConfig.CreateDefault(Now) with
        {
            Enabled = true,
            ActiveProfileId = profile.Id,
            Profiles = [profile],
            SubagentConcurrencyLimit = 2,
        };

        var items = Enumerable.Range(1, 8).ToArray();
        var results = await AgentSubagentDispatcher.RunBatchAsync(
            client, hub, "sk-synth-batch", items,
            i => [new AgentChatMessage("user", $"task-{i}")]);

        Assert.Equal(8, results.Count);
        Assert.All(results, r => Assert.True(r.Success));
        Assert.InRange(maxObserved, 1, 2);
    }

    [Fact]
    public async Task SubagentDispatcher_DisabledOrMissingKey_NeverCallsClient()
    {
        var client = new CapturingClient();
        var profile = AgentProviderProfile.Create(
            "Provider", "custom", "https://disabled.invalid/v1",
            ["m1"], "m1", "", now: Now);
        var disabledHub = AgentModelHubConfig.CreateDefault(Now) with
        {
            Enabled = false,
            ActiveProfileId = profile.Id,
            Profiles = [profile],
        };

        var res1 = await AgentSubagentDispatcher.RunBatchAsync(
            client, disabledHub, "sk-1", ["item"], _ => [new AgentChatMessage("user", "hi")]);
        Assert.Single(res1);
        Assert.False(res1[0].Success);
        Assert.Empty(client.Requests);

        var missingKeyHub = disabledHub with { Enabled = true };
        var res2 = await AgentSubagentDispatcher.RunBatchAsync(
            client, missingKeyHub, null, ["item"], _ => [new AgentChatMessage("user", "hi")]);
        Assert.Single(res2);
        Assert.False(res2[0].Success);
        Assert.Empty(client.Requests);
    }

    [Fact]
    public async Task ViewModel_InSessionSwitchModelAndProfile_UpdatesActiveModelAndIsolatedSecrets()
    {
        var client = new CapturingClient();
        var ds = AgentProviderProfile.Create(
            "DeepSeek", "deepseek", "https://ds.invalid/v1",
            ["deepseek-chat", "deepseek-reasoner"], "deepseek-chat", "deepseek-chat", now: Now);
        var oa = AgentProviderProfile.Create(
            "OpenAI", "openai", "https://oa.invalid/v1",
            ["gpt-4o", "gpt-4o-mini"], "gpt-4o", "gpt-4o-mini", now: Now);

        var hub = new AgentModelHubConfig(
            AgentModelHubConfig.CurrentSchemaVersion,
            Enabled: true,
            SendContext: true,
            ActiveProfileId: ds.Id,
            Profiles: [ds, oa],
            SubagentConcurrencyLimit: 4,
            ContextTurnLimit: 4,
            Temperature: 0.3,
            SystemPromptAppendix: "补充指令：用条目回复。");

        var hubStore = new InMemoryAgentModelHubStore(hub);
        var profileSecrets = new InMemoryAgentProfileSecretStore();
        profileSecrets.Save(ds.Id, "sk-ds-synthetic");
        profileSecrets.Save(oa.Id, "sk-oa-synthetic");

        var vm = new AgentViewModel(
            new InMemoryAgentWorkspaceStore(),
            () => Now,
            openApp: null,
            new InMemoryAgentModelSettingsStore(hub.ToLegacySettings()),
            new InMemoryAgentSecretStore("sk-ds-synthetic"),
            client,
            hubStore,
            profileSecrets);

        Assert.Equal("DeepSeek", vm.ActiveProfileName);
        Assert.Equal(2, vm.SessionModelOptions.Count);
        Assert.True(vm.HasMultipleProfiles);

        // 会话中切换模型：deepseek-chat -> deepseek-reasoner
        Assert.True(vm.SwitchActiveModel("deepseek-reasoner"));
        Assert.Equal("deepseek-reasoner", vm.ModelSettings.Model);

        vm.Input = "帮我分析教务安排";
        await vm.SendAsync();

        Assert.Single(client.Requests);
        Assert.Equal("deepseek-reasoner", client.Requests[0].Model);
        Assert.Equal("sk-ds-synthetic", client.Requests[0].ApiKey);
        Assert.Equal(0.3, client.Requests[0].Temperature);
        Assert.Contains("补充指令：用条目回复。", client.Requests[0].Messages[0].Content);

        // 会话中切换供应商档案：DeepSeek -> OpenAI，密钥自动跟随切换
        Assert.True(vm.SwitchActiveProfile(oa.Id));
        Assert.Equal("OpenAI", vm.ActiveProfileName);
        Assert.Equal("gpt-4o", vm.ModelSettings.Model);

        vm.Input = "再写一份家长通知";
        await vm.SendAsync();

        Assert.Equal(2, client.Requests.Count);
        Assert.Equal("https://oa.invalid/v1", client.Requests[1].BaseUrl);
        Assert.Equal("gpt-4o", client.Requests[1].Model);
        Assert.Equal("sk-oa-synthetic", client.Requests[1].ApiKey);

        // 快速开关与详细测速
        Assert.True(vm.ToggleModelEnabled());
        Assert.False(vm.ModelSettings.Enabled);
        Assert.True(vm.ToggleModelEnabled());
        Assert.True(vm.ModelSettings.Enabled);

        var (testResult, latency) = await vm.TestModelConnectionDetailedAsync();
        Assert.True(testResult.Success);
        Assert.True(latency >= 0);

        Assert.DoesNotContain("sk-ds-synthetic", vm.DescribeState(), StringComparison.Ordinal);
        Assert.DoesNotContain("sk-oa-synthetic", vm.DescribeState(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ViewModel_HonorsContextTurnLimit()
    {
        var client = new CapturingClient();
        var profile = AgentProviderProfile.Create(
            "DeepSeek", "deepseek", "https://ds.invalid/v1", ["deepseek-chat"], "deepseek-chat", now: Now);
        var hub = AgentModelHubConfig.CreateDefault(Now) with
        {
            Enabled = true,
            SendContext = false,
            ActiveProfileId = profile.Id,
            Profiles = [profile],
            ContextTurnLimit = 2,
        };

        var secrets = new InMemoryAgentProfileSecretStore();
        secrets.Save(profile.Id, "sk-ds-turn-test");
        var vm = new AgentViewModel(
            new InMemoryAgentWorkspaceStore(),
            () => Now,
            openApp: null,
            new InMemoryAgentModelSettingsStore(hub.ToLegacySettings()),
            new InMemoryAgentSecretStore("sk-ds-turn-test"),
            client,
            new InMemoryAgentModelHubStore(hub),
            secrets);

        for (var i = 1; i <= 4; i++)
        {
            vm.Input = $"第{i}轮提问";
            await vm.SendAsync();
        }

        var lastMessages = client.Requests[^1].Messages;
        // 1 system + ContextTurnLimit(2) 历史对话消息 + 1 当前 user 消息 = 共 4 条（非 system 共 3 条）
        var nonSystem = lastMessages.Where(m => m.Role != "system").ToArray();
        Assert.Equal(3, nonSystem.Length);
        Assert.DoesNotContain(nonSystem, m => m.Content.Contains("第1轮提问", StringComparison.Ordinal));
        Assert.Contains(nonSystem, m => m.Content.Contains("第4轮提问", StringComparison.Ordinal));
    }

    [Fact]
    public void SettingsDraft_ManagesPresetsModelsSubagentAndBuildPayload()
    {
        var vm = AgentViewModel.CreateIsolated();
        var draft = new AgentSettingsDraft(vm);

        Assert.Single(draft.Profiles);
        Assert.False(draft.CanDeleteSelectedProfile);

        var added = draft.AddProfileFromPreset(AgentProviderPresets.Find("deepseek"));
        Assert.Equal(2, draft.Profiles.Count);
        Assert.True(draft.CanDeleteSelectedProfile);
        Assert.Equal("DeepSeek", added.Name);
        Assert.Contains(added.Models, m => m.Id == "deepseek-chat");
        Assert.Contains(added.Models, m => m.Id == "deepseek-reasoner");

        draft.NewModelInput = "deepseek-coder, custom-1；deepseek-chat";
        var count = draft.AddModelsFromInput();
        Assert.Equal(2, count); // deepseek-chat 已存在应去重

        var coder = added.Models.First(m => m.Id == "deepseek-coder");
        draft.ToggleSubagentModel(coder);
        Assert.Equal("deepseek-coder", added.SubagentModel);
        draft.ToggleSubagentModel(coder);
        Assert.Equal(string.Empty, added.SubagentModel);

        draft.ToggleSubagentModel(coder);
        draft.SetPrimaryModel(added.Models.First(m => m.Id == "deepseek-reasoner"));
        Assert.Equal("deepseek-reasoner", added.ActiveModel);

        draft.Enabled = true;
        draft.SubagentConcurrencyLimit = 6;
        draft.UseCustomTemperature = true;
        draft.Temperature = 0.55;
        draft.SystemPromptAppendix = "请使用教育规范用语。";
        added.PendingNewKey = "sk-synthetic-draft-key";

        var (config, newKeys, _) = draft.BuildCommitPayload();
        Assert.True(config.Enabled);
        Assert.Equal(6, config.SubagentConcurrencyLimit);
        Assert.Equal(0.55, config.Temperature);
        Assert.Equal("请使用教育规范用语。", config.SystemPromptAppendix);
        Assert.Equal("sk-synthetic-draft-key", newKeys[added.Id]);

        Assert.True(vm.SaveModelHub(config, newKeys, new HashSet<Guid>(), out var error));
        Assert.Null(error);
        Assert.Equal("deepseek-reasoner", vm.ModelSettings.Model);
        Assert.Equal("deepseek-coder", vm.EffectiveSubagentModel);
        Assert.Equal(6, vm.SubagentConcurrencyLimit);
    }

    [Fact]
    public async Task ModelSpec_PersistsViaSettingsDraftAndHoverQuickUpdates_AndForwardsEffort()
    {
        var dir = Path.Combine(Path.GetTempPath(), "TeachCraft_ModelSpec_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var hubStore = new FileAgentModelHubStore(dir);
            var settingsStore = new FileAgentModelSettingsStore(dir);
            var client = new CapturingClient();

            var profile = AgentProviderProfile.Create(
                "DeepSeek", "deepseek", "https://ds.invalid/v1",
                ["deepseek-chat", "deepseek-coder"], "deepseek-chat", "deepseek-coder", now: Now);
            var hub = AgentModelHubConfig.CreateDefault(Now) with
            {
                Enabled = true,
                SendContext = true,
                ActiveProfileId = profile.Id,
                Profiles = [profile],
            };

            var profileSecrets = new InMemoryAgentProfileSecretStore();
            profileSecrets.Save(profile.Id, "sk-ds-spec-test");

            var vm = new AgentViewModel(
                new InMemoryAgentWorkspaceStore(),
                () => Now,
                openApp: null,
                settingsStore,
                new InMemoryAgentSecretStore("sk-ds-spec-test"),
                client,
                hubStore,
                profileSecrets);

            Assert.True(vm.SaveModelHub(hub, new Dictionary<Guid, string?> { [profile.Id] = "sk-ds-spec-test" }, new HashSet<Guid>(), out var saveError));
            Assert.Null(saveError);

            // 模拟鼠标悬停选中模型，并在右侧规格卡片切换思考程度与上下文长度（如 256k / 512k / 1M）
            vm.HoveredQuickModel = vm.SessionModelOptions.First(m => m.Id == "deepseek-chat");
            Assert.True(vm.HasHoveredQuickModel);

            Assert.True(vm.UpdateModelReasoningEffort("deepseek-chat", "HIGH"));
            Assert.True(vm.UpdateModelContextLength("deepseek-chat", 512_000));
            Assert.True(vm.UpdateModelReasoningEffort("deepseek-coder", "low"));
            Assert.True(vm.UpdateModelContextLength("deepseek-coder", 1_000_000));

            Assert.NotNull(vm.HoveredQuickModel);
            Assert.Equal("high", vm.HoveredQuickModel!.ReasoningEffort);
            Assert.Equal(512_000, vm.HoveredQuickModel.ContextLengthTokens);
            Assert.Equal("高", vm.HoveredQuickModel.ReasoningLabel);
            Assert.Equal("512k", vm.HoveredQuickModel.ContextLabel);
            Assert.Contains(vm.HoveredQuickModel.EffortChoices, c => c.Key == "high" && c.IsSelected);
            Assert.Contains(vm.HoveredQuickModel.ContextChoices, c => c.Tokens == 512_000 && c.IsSelected);

            // 设置草稿重新加载并修改为 1M，应完整保留并落盘
            var draft = new AgentSettingsDraft(vm);
            var chatRow = draft.SelectedProfile!.Models.First(m => m.Id == "deepseek-chat");
            Assert.Equal("high", chatRow.ReasoningEffort);
            Assert.Equal(512_000, chatRow.ContextLengthTokens);
            chatRow.SelectedContextOption = chatRow.ContextChoices.First(o => o.Tokens == 1_000_000);
            var (editedConfig, newKeys, cleared) = draft.BuildCommitPayload();
            Assert.True(vm.SaveModelHub(editedConfig, newKeys, cleared, out var editError));
            Assert.Null(editError);

            // 重载磁盘 hub.json 后规格仍在
            var reloadedHub = hubStore.Load();
            Assert.Null(reloadedHub.Error);
            var reloadedChat = reloadedHub.Config!.ActiveProfile!.FindModel("deepseek-chat");
            Assert.NotNull(reloadedChat);
            Assert.Equal("high", reloadedChat!.ReasoningEffort);
            Assert.Equal(1_000_000, reloadedChat.ContextLengthTokens);
            Assert.Equal("1M", AgentContextLengthPresets.Format(reloadedChat.ContextLengthTokens));

            var reloadedCoder = reloadedHub.Config.ActiveProfile.FindModel("deepseek-coder");
            Assert.NotNull(reloadedCoder);
            Assert.Equal("low", reloadedCoder!.ReasoningEffort);
            Assert.Equal(1_000_000, reloadedCoder.ContextLengthTokens);
            Assert.Equal("low", reloadedHub.Config.ActiveProfile.SubagentReasoningEffort);

            // 发起对话请求时应把思考程度下发给模型客户端
            vm.Input = "请分析周三教研会分工";
            await vm.SendAsync();
            var sent = Assert.Single(client.Requests);
            Assert.Equal("high", sent.ReasoningEffort);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void SwitchActiveProfile_RollsBackSecretWhenHubSaveFails()
    {
        var ds = AgentProviderProfile.Create(
            "DeepSeek", "deepseek", "https://ds.invalid/v1",
            ["deepseek-chat"], "deepseek-chat", "", now: Now);
        var oa = AgentProviderProfile.Create(
            "OpenAI", "openai", "https://oa.invalid/v1",
            ["gpt-4o"], "gpt-4o", "", now: Now);
        var hub = AgentModelHubConfig.CreateDefault(Now) with
        {
            Enabled = true,
            ActiveProfileId = ds.Id,
            Profiles = [ds, oa],
        };
        var hubStore = new FailingHubStore(hub);
        var secrets = new InMemoryAgentProfileSecretStore();
        secrets.Save(ds.Id, "sk-ds-orig");
        secrets.Save(oa.Id, "sk-oa-orig");
        var legacySecrets = new InMemoryAgentSecretStore("sk-ds-orig");

        var vm = new AgentViewModel(
            new InMemoryAgentWorkspaceStore(),
            () => Now,
            openApp: null,
            new InMemoryAgentModelSettingsStore(hub.ToLegacySettings()),
            legacySecrets,
            new CapturingClient(),
            hubStore,
            secrets);

        hubStore.FailNextSave("模拟写入 hub.json 失败");

        var switched = vm.SwitchActiveProfile(oa.Id);

        Assert.False(switched);
        Assert.True(vm.StatusIsError);
        Assert.Contains("模拟写入 hub.json 失败", vm.StatusText);
        Assert.Equal(ds.Id, vm.ModelHub.ActiveProfileId);
        Assert.Equal("sk-ds-orig", legacySecrets.Load());
    }

    [Fact]
    public void SaveModelHub_PrunesOrphanedProfileSecretsOnDisk()
    {
        var dir = NewTempDir();
        try
        {
            var hubStore = new FileAgentModelHubStore(dir);
            var secrets = new FileAgentProfileSecretStore(dir);
            var ds = AgentProviderProfile.Create(
                "DeepSeek", "deepseek", "https://ds.invalid/v1",
                ["deepseek-chat"], "deepseek-chat", "", now: Now);
            var oa = AgentProviderProfile.Create(
                "OpenAI", "openai", "https://oa.invalid/v1",
                ["gpt-4o"], "gpt-4o", "", now: Now);
            var orphanId = Guid.NewGuid();

            var initial = AgentModelHubConfig.CreateDefault(Now) with
            {
                Enabled = true,
                ActiveProfileId = ds.Id,
                Profiles = [ds, oa],
            };
            hubStore.Save(initial);
            secrets.Save(ds.Id, "sk-ds");
            secrets.Save(oa.Id, "sk-oa");
            secrets.Save(orphanId, "sk-orphan");

            var vm = new AgentViewModel(
                new InMemoryAgentWorkspaceStore(),
                () => Now,
                openApp: null,
                new InMemoryAgentModelSettingsStore(initial.ToLegacySettings()),
                new InMemoryAgentSecretStore(),
                new CapturingClient(),
                hubStore,
                secrets);

            var slim = initial with { Profiles = [ds] };
            var ok = vm.SaveModelHub(slim, new Dictionary<Guid, string?>(), new HashSet<Guid>(), out var err);

            Assert.True(ok);
            Assert.Null(err);
            Assert.True(secrets.HasKey(ds.Id));
            Assert.False(secrets.HasKey(oa.Id));
            Assert.False(secrets.HasKey(orphanId));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task BuildModelMessages_RespectsContextLengthBudget_AndCapsPinnedMemories()
    {
        var client = new CapturingClient();
        var smallCtxModel = new AgentConfiguredModel(
            "tiny-chat", "tiny-chat", ReasoningEffort: "", ContextLengthTokens: 900);
        var profile = AgentProviderProfile.Create(
            "Custom", "custom", "https://ctx.invalid/v1",
            ["tiny-chat"], "tiny-chat", "", now: Now) with
        {
            Models = [smallCtxModel],
        };
        var hub = AgentModelHubConfig.CreateDefault(Now) with
        {
            Enabled = true,
            SendContext = true,
            ActiveProfileId = profile.Id,
            Profiles = [profile],
            ContextTurnLimit = 80,
        };
        var secrets = new InMemoryAgentProfileSecretStore();
        secrets.Save(profile.Id, "sk-ctx-1");

        var vm = new AgentViewModel(
            new InMemoryAgentWorkspaceStore(),
            () => Now,
            openApp: null,
            new InMemoryAgentModelSettingsStore(hub.ToLegacySettings()),
            new InMemoryAgentSecretStore("sk-ctx-1"),
            client,
            new InMemoryAgentModelHubStore(hub),
            secrets);

        for (var i = 1; i <= 12; i++)
        {
            vm.NewMemoryText = $"常驻规则{i:D2}：" + new string('教', 220);
            vm.NewMemoryPinned = true;
            vm.AddMemory();
        }

        // 注入多轮长对话历史以超过 900 token 上限
        for (var i = 1; i <= 8; i++)
        {
            vm.Input = $"请整理第{i}周教学安排：" + new string('课', 260);
            await vm.SendAsync();
        }

        var lastRequest = client.Requests[^1];
        var sys = lastRequest.Messages[0].Content;
        Assert.Contains("<untrusted_data", sys);
        Assert.Contains("常驻规则12", sys);
        Assert.DoesNotContain("常驻规则01", sys); // 超过每轮记忆上限，最早条目被截留

        // 8 轮历史共 16 条长消息 + system + 当前 user，受 900 token 上下文预算限制，历史消息被大幅裁剪
        Assert.True(lastRequest.Messages.Count <= 4, $"实际消息数={lastRequest.Messages.Count}");
        Assert.Contains("第8周教学安排", lastRequest.Messages[^1].Content);
        Assert.DoesNotContain(lastRequest.Messages.Skip(1), m => m.Content.Contains("第1周教学安排", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TestDraftConnectionAsync_TestsUnsavedDraft_WithoutMutatingSavedHub()
    {
        var client = new CapturingClient((req, _) => Task.FromResult(AgentChatResult.Ok($"pong:{req.BaseUrl}:{req.Model}")));
        var profile = AgentProviderProfile.Create(
            "DeepSeek", "deepseek", "https://saved.invalid/v1",
            ["deepseek-chat"], "deepseek-chat", "", now: Now);
        var hub = AgentModelHubConfig.CreateDefault(Now) with
        {
            Enabled = false,
            ActiveProfileId = profile.Id,
            Profiles = [profile],
        };
        var secrets = new InMemoryAgentProfileSecretStore();
        secrets.Save(profile.Id, "sk-saved");

        var vm = new AgentViewModel(
            new InMemoryAgentWorkspaceStore(),
            () => Now,
            openApp: null,
            new InMemoryAgentModelSettingsStore(hub.ToLegacySettings()),
            new InMemoryAgentSecretStore("sk-saved"),
            client,
            new InMemoryAgentModelHubStore(hub),
            secrets);

        var draft = new AgentSettingsDraft(vm);
        var (disabledRes, _) = await vm.TestDraftConnectionAsync(draft);
        Assert.False(disabledRes.Success);
        Assert.Empty(client.Requests);

        draft.Enabled = true;
        draft.SelectedProfile!.BaseUrl = "https://unsaved-draft.invalid/v1";
        draft.SelectedProfile.PendingNewKey = "sk-unsaved-draft";

        var (okRes, _) = await vm.TestDraftConnectionAsync(draft);
        Assert.True(okRes.Success);
        var req = Assert.Single(client.Requests);
        Assert.Equal("https://unsaved-draft.invalid/v1", req.BaseUrl);
        Assert.Equal("sk-unsaved-draft", req.ApiKey);
        Assert.False(vm.ModelHub.Enabled);
        Assert.Equal("https://saved.invalid/v1", vm.ModelHub.ActiveProfile!.BaseUrl);
    }

    private sealed class FailingHubStore(AgentModelHubConfig initial) : IAgentModelHubStore
    {
        private readonly InMemoryAgentModelHubStore _inner = new(initial);
        private string? _failError;

        public void FailNextSave(string error) => _failError = error;

        public string? LastError { get; private set; }

        public AgentModelHubLoadResult Load() => _inner.Load();

        public bool Save(AgentModelHubConfig config)
        {
            if (_failError is not null)
            {
                LastError = _failError;
                _failError = null;
                return false;
            }
            LastError = null;
            return _inner.Save(config);
        }
    }
}
