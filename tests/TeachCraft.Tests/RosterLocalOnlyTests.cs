namespace TeachCraft.Tests;

/// <summary>
/// 名单库的「本机优先」守卫：名单库与名单库界面里不得出现任何联网入口、后台定时器或日志，
/// 也不得去扫描别的应用的数据。名单只存在本机，不发给模型或 SECTL。
/// </summary>
public sealed class RosterLocalOnlyTests
{
    private static IEnumerable<(string Path, string Text)> RosterSources() =>
        RepoRoot.ReadAll(Path.Combine("src", "TeachCraft.Roster"), ".cs")
            .Concat(RepoRoot.ReadAll(Path.Combine("src", "TeachCraft.Roster.App"), ".cs"))
            .Concat(RepoRoot.ReadAll(Path.Combine("src", "TeachCraft.Roster.App"), ".axaml"));

    [Fact]
    public void RosterSources_HaveNoNetworkEndpoint()
    {
        string[] forbidden =
        [
            "HttpClient", "WebRequest", "WebSocket", "Socket", "ISharedRosterSource",
            "ICloudDocumentStore", "SectlOAuthClient", "IAgentModelClient", "OpenAiCompatible",
        ];

        var offenders = new List<string>();
        foreach (var (path, text) in RosterSources())
        {
            foreach (var token in forbidden)
            {
                if (text.Contains(token, StringComparison.Ordinal))
                    offenders.Add($"{path} 含联网 / 云同步标记「{token}」");
            }

            // XAML 里的 xmlns 本身就是 https://，所以只对 .cs 查协议头。
            if (path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
                && (text.Contains("http://", StringComparison.Ordinal) || text.Contains("https://", StringComparison.Ordinal)))
            {
                offenders.Add($"{path} 含网络地址");
            }
        }

        Assert.True(offenders.Count == 0, "名单库不得引入任何联网入口：" + string.Join("；", offenders));
    }

    [Fact]
    public void RosterSources_HaveNoTimersOrPolling()
    {
        string[] forbidden = ["Timer", "PeriodicTimer", "Task.Delay("];

        var offenders = new List<string>();
        foreach (var (path, text) in RosterSources())
        {
            foreach (var token in forbidden)
            {
                if (text.Contains(token, StringComparison.Ordinal))
                    offenders.Add($"{path} 含定时器 / 轮询标记「{token}」");
            }
        }

        Assert.True(offenders.Count == 0, "名单库不得自带定时器或轮询：" + string.Join("；", offenders));
    }

    [Fact]
    public void RosterSources_DoNotLogAnything()
    {
        string[] forbidden = ["Console.", "Debug.", "Trace.", "ILogger"];

        var offenders = new List<string>();
        foreach (var (path, text) in RosterSources())
        {
            foreach (var token in forbidden)
            {
                if (text.Contains(token, StringComparison.Ordinal))
                    offenders.Add($"{path} 含日志 API「{token}」");
            }
        }

        Assert.True(offenders.Count == 0, "名单库不写日志（更不写学生内容）：" + string.Join("；", offenders));
    }

    [Fact]
    public void RosterStore_LivesUnderLocalAppDataAndTouchesNothingElse()
    {
        var store = RepoRoot.Read(Path.Combine("src", "TeachCraft.Roster", "RosterLibraryStore.cs"));

        Assert.Contains("SpecialFolder.LocalApplicationData", store);
        Assert.Contains("\"TeachCraft\", \"Rosters\"", store);

        // 不扫描别的应用的数据目录。
        foreach (var app in new[] { "SeatGrid", "Homework", "FormLedger", "RetryBook", "MeetRoster", "GradeStrip", "GradeWeave" })
        {
            Assert.DoesNotContain(app, store);
        }
    }
}
