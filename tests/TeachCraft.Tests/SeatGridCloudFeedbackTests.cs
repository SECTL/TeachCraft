using System;
using System.Linq;
using SeatGrid.App;
using SeatGrid.App.Cloud;
using SeatGrid.Core;
using SeatGrid.Core.Models;
using SeatGrid.Core.Roster;

namespace TeachCraft.Tests;

/// <summary>
/// 两处「点了没反应」的回归：云端窗口空状态按钮必须给出中文提示，
/// 归位主窗口准备云端座位表失败必须弹模态框说明原因。
/// </summary>
public sealed class SeatGridCloudFeedbackTests
{
    private static void AssertChinese(string message)
    {
        Assert.False(string.IsNullOrWhiteSpace(message));
        Assert.Contains(message, c => c is >= '一' and <= '鿿');
    }

    [Fact]
    public void UploadDocument_WithoutDocument_ShowsErrorNotSilentReturn()
    {
        var message = SeatGridCloudWindow.DescribeMissingDocumentMessage();
        AssertChinese(message);
        Assert.Contains("共享名单", message);
        Assert.Contains("上传座位表", message);
        Assert.Contains("页签", message);

        var source = RepoRoot.Read("src/SeatGrid.App/Cloud/SeatGridCloudWindow.cs");
        Assert.DoesNotContain("if (_document is null) return;", source);
        Assert.Contains("ShowError(DescribeMissingDocumentMessage());", source);
        Assert.Contains("_error.IsVisible = true;", source);
    }

    [Fact]
    public void UploadRoster_WithoutStudents_ShowsErrorNotSilentReturn()
    {
        var message = SeatGridCloudWindow.DescribeMissingRosterMessage();
        AssertChinese(message);
        Assert.Contains("名单", message);

        var source = RepoRoot.Read("src/SeatGrid.App/Cloud/SeatGridCloudWindow.cs");
        Assert.DoesNotContain("if (_students is null || _students.Count == 0) return;", source);
        Assert.Contains("ShowError(DescribeMissingRosterMessage());", source);
    }

    [Fact]
    public void BuildCloudDocument_WithoutLinkedRoster_ThrowsChineseMessage()
    {
        var vm = new SeatGridViewModel();
        vm.LoadRoster(new RosterImportResult(
            string.Empty, "合成名单",
            new[] { new Student { Name = "苏晚晴", Gender = Gender.Female, Number = "S0001" } },
            Array.Empty<string>()));

        var ex = Assert.Throws<SeatGridException>(() => vm.BuildCloudDocument("座位表"));
        AssertChinese(ex.Message);
        Assert.Contains("共享名单", ex.Message);
    }

    [Fact]
    public void OnCloudDocument_UsesConfirmDialog()
    {
        var source = RepoRoot.Read("src/SeatGrid.App/SeatGridWindow.axaml.cs");
        var start = source.IndexOf("private async void OnCloudDocument", StringComparison.Ordinal);
        Assert.True(start >= 0, "找不到 OnCloudDocument 处理器。");
        var end = source.IndexOf("private async Task ApplyPickedRosterAsync", start, StringComparison.Ordinal);
        Assert.True(end > start, "找不到 OnCloudDocument 处理器的结束位置。");
        var method = source[start..end];

        Assert.Contains("catch (Exception ex)", method);
        Assert.Contains("Report(ex, \"准备云端座位表失败\")", method);
        Assert.Contains("ConfirmDialog.ShowAsync", method);
        Assert.Contains("ErrorText.Describe(ex, \"准备云端座位表\")", method);
        Assert.DoesNotContain("ex.Message", method);
        Assert.Contains("\"知道了\"", method);
    }

    [Fact]
    public void ExamSnapshotBlockedMessage_IsChineseAndActionable()
    {
        var message = SeatGridCloudWindow.ExamSnapshotBlockedMessage;
        AssertChinese(message);
        Assert.Contains("考场快照", message);
        Assert.Contains("返回日常座位", message);
    }

    [Fact]
    public void OnCloudDocument_ExamMode_ShowsInformationalDialogBeforeBuild()
    {
        var source = RepoRoot.Read("src/SeatGrid.App/SeatGridWindow.axaml.cs");
        var start = source.IndexOf("private async void OnCloudDocument", StringComparison.Ordinal);
        Assert.True(start >= 0, "找不到 OnCloudDocument 处理器。");
        var end = source.IndexOf("private SeatGridCloudDocument? TryBuildCloudDocumentOrNull", start, StringComparison.Ordinal);
        Assert.True(end > start, "找不到 OnCloudDocument 处理器的结束位置。");
        var method = source[start..end];

        var guard = method.IndexOf("if (ViewModel.IsExamMode)", StringComparison.Ordinal);
        var build = method.IndexOf("ViewModel.BuildCloudDocument", StringComparison.Ordinal);
        Assert.True(guard >= 0, "考场态缺少前置拦截。");
        Assert.True(guard < build, "考场拦截必须发生在构建座位表之前。");
        Assert.Contains("SeatGridCloudWindow.ExamSnapshotBlockedMessage", method);
        Assert.DoesNotContain("ViewModel.IsExamMode ||", method);
    }

    [Fact]
    public void ReconcileExistingDocument_ClearsStaleOrInvalidIdentity_AndKeepsLiveMatch()
    {
        var docs = new[]
        {
            new SeatGridCloudEntry("doc-live", "八一班座位表", DateTimeOffset.UtcNow, 1024, 3),
        };

        // 1) 远端已删 → 自动清零，防 NotFound 死锁
        var missing = SeatGridCloudWindow.ReconcileExistingDocument("doc-deleted", 2, docs);
        Assert.Null(missing.ExistingId);
        Assert.Equal(0, missing.ExpectedRevision);
        Assert.True(missing.ClearedStale);

        // 2) 修订号无效（<= 0）→ 自动清零，防新建冲突
        var badRev = SeatGridCloudWindow.ReconcileExistingDocument("doc-live", 0, docs);
        Assert.Null(badRev.ExistingId);
        Assert.Equal(0, badRev.ExpectedRevision);
        Assert.True(badRev.ClearedStale);

        // 3) 正常存在且修订号有效 → 保留（冲突仍由存储层校验）
        var live = SeatGridCloudWindow.ReconcileExistingDocument("doc-live", 3, docs);
        Assert.Equal("doc-live", live.ExistingId);
        Assert.Equal(3, live.ExpectedRevision);
        Assert.False(live.ClearedStale);

        // 4) 本无旧文档 ID → 无变更
        var none = SeatGridCloudWindow.ReconcileExistingDocument(null, 0, docs);
        Assert.Null(none.ExistingId);
        Assert.Equal(0, none.ExpectedRevision);
        Assert.False(none.ClearedStale);
    }

    [Theory]
    [InlineData("九年级六班座位表", "九六班", "九年级六班座位表")]
    [InlineData("   ", "九六班", "九六班座位表")]
    [InlineData("", "", "班级座位表")]
    public void ResolveCloudDocumentName_NeverReturnsBlank(string? title, string? rosterName, string expected)
        => Assert.Equal(expected, SeatGridViewModel.ResolveCloudDocumentName(title, rosterName));

    [Fact]
    public void UploadDocumentButton_NotHardDisabledWithoutDocument_AndAccountSettingsOpensSettingsCenter()
    {
        var cloudWindow = RepoRoot.Read("src/SeatGrid.App/Cloud/SeatGridCloudWindow.cs");
        Assert.DoesNotContain("_documentUpload.IsEnabled = _document is not null;", cloudWindow);
        Assert.Contains("_documentUpload.IsEnabled = _cloud.IsAvailable;", cloudWindow);
        Assert.Contains("ReconcileExistingDocument(_existingId, _expectedRevision, documents)", cloudWindow);

        var seatBridge = RepoRoot.Read("src/TeachCraft.App/Cloud/SeatGridCloudBridge.cs");
        Assert.Contains("OpenSettingsAsync(SettingsSection.AccountSync)", seatBridge);
        var homeworkBridge = RepoRoot.Read("src/TeachCraft.App/Cloud/HomeworkRosterBridge.cs");
        Assert.Contains("OpenSettingsAsync(SettingsSection.AccountSync)", homeworkBridge);
    }
}
