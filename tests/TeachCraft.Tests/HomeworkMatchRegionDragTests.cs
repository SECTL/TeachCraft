using Homework.App;
using Homework.Core;
using Homework.Core.Models;
using SkiaSharp;

namespace TeachCraft.Tests;

/// <summary>
/// todo 41 ·「框选匹配区域」拖不出框：预览平移的隧道指针处理抢走指针。
/// 根因：OnPreviewPointerPressed / OnPreviewPointerWheel 只挡了 IsSelectingFillInRegion，
/// 框匹配区域时隧道处理照旧 Capture(PreviewScroll) + Handled=true，选区控件收不到按下事件。
/// 修复：抽 PreviewInteractionPolicy 纯策略——任一区域框选激活就给选区让路，
/// 人工点选分支同样如此；没在框选时平移 / 缩放 / 点选行为保持原样。
/// 真值表 + 工作区 VM 状态 + 源码扫描（钉住两个隧道处理与人工分支必须走策略，防悄悄回退）。
/// </summary>
public sealed class HomeworkMatchRegionDragTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "TeachCraft", "Homework", "match-drag", Guid.NewGuid().ToString("N"));

    public HomeworkMatchRegionDragTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch { /* 临时目录清理失败不影响测试结论 */ }
    }

    /// <summary>一页合成作业页的最小工作区，供框选状态切换用。</summary>
    private BatchWorkspaceViewModel NewVm()
    {
        var batch = HomeworkBatch.Create("匹配拖拽批次");
        var png = Path.Combine(_root, "p1.png");
        using (var bitmap = new SKBitmap(120, 160))
        using (var stream = File.Create(png))
        {
            using (var canvas = new SKCanvas(bitmap)) canvas.Clear(SKColors.White);
            Assert.True(bitmap.Encode(stream, SKEncodedImageFormat.Png, 100));
        }
        Assert.True(batch.TryAddPage(png, HomeworkPageKind.Image, 1, "h1",
            120, 160, out var page, out var error), error);
        return new BatchWorkspaceViewModel(batch);
    }

    // ----------------------------- 纯策略真值表 -----------------------------

    [Theory]
    [InlineData(false, false, true)]   // 没在框选 → 照常平移
    [InlineData(true,  false, false)]  // 框填涂区 → 让路（既存行为）
    [InlineData(false, true,  false)]  // 框匹配区域 → 让路（本次修复的缺陷）
    [InlineData(true,  true,  false)]  // 两套框选同时激活 → 让路
    public void CanPanPreview_SelectingEitherRegionBlocksPanning(
        bool fillIn, bool matchRegion, bool expected)
        => Assert.Equal(expected, PreviewInteractionPolicy.CanPanPreview(fillIn, matchRegion));

    [Theory]
    [InlineData(false, false, true)]   // 人工批改且没在框选 → 照常点选题目区域
    [InlineData(true,  false, false)]  // 框填涂区 → 不做题目命中（既存行为）
    [InlineData(false, true,  false)]  // 框匹配区域 → 不做题目命中（本次修复的缺陷）
    public void CanSelectManualQuestion_SelectingEitherRegionSkipsHitTest(
        bool fillIn, bool matchRegion, bool expected)
        => Assert.Equal(expected, PreviewInteractionPolicy.CanSelectManualQuestion(fillIn, matchRegion));

    [Theory]
    [InlineData(-40, -15, 800, 600, 320, 120, 0, 0)]
    [InlineData(120, 90, 800, 600, 320, 120, 120, 90)]
    [InlineData(900, 700, 800, 600, 320, 120, 456, 456)]
    [InlineData(100, 100, 300, 100, 320, 120, 0, 0)]
    [InlineData(double.NaN, double.PositiveInfinity, 800, 600, 320, 120, 0, 0)]
    public void ClampFloatingOverlayOffset_RestrictsOverlayInsidePreviewViewport(
        double x, double y,
        double viewportW, double viewportH,
        double itemW, double itemH,
        double expectedX, double expectedY)
    {
        var (actualX, actualY) = PreviewInteractionPolicy.ClampFloatingOverlayOffset(
            x, y, viewportW, viewportH, itemW, itemH, margin: 12);
        Assert.Equal(expectedX, actualX, 5);
        Assert.Equal(expectedY, actualY, 5);
    }

    // ----------------------------- 工作区 VM 状态 -----------------------------

    [Fact]
    public void Workspace_NothingSelecting_PanAllowed()
    {
        // 修复不得误伤：没框选任何区域时平移照常。
        var vm = NewVm();

        Assert.True(PreviewInteractionPolicy.CanPanPreview(vm));
    }

    [Fact]
    public void Workspace_MatchRegionSelection_BlocksPan_UntilSelectionEnds()
    {
        // 复现用户反馈：进入「框选匹配区域」后，预览平移必须给选区让路；退出后恢复。
        var vm = NewVm();
        vm.SelectPage(vm.PendingPages[0]);

        vm.StartMatchRegionSelection();
        Assert.True(vm.IsSelectingMatchRegion);
        Assert.False(PreviewInteractionPolicy.CanPanPreview(vm));

        vm.CancelMatchRegionSelection();
        Assert.False(vm.IsSelectingMatchRegion);
        Assert.True(PreviewInteractionPolicy.CanPanPreview(vm));
    }

    [Fact]
    public void Workspace_FillInSelection_BlocksPan_UntilSelectionEnds()
    {
        // 既存行为锁住：框填涂区时也让路（这是原来唯一被挡的情形）。
        var vm = NewVm();

        vm.StartFillInRegionSelection();
        Assert.True(vm.IsSelectingFillInRegion);
        Assert.False(PreviewInteractionPolicy.CanPanPreview(vm));

        vm.CancelFillInRegion();
        Assert.True(PreviewInteractionPolicy.CanPanPreview(vm));
    }

    [Fact]
    public void Workspace_ManualGradingAlone_DoesNotBlockPan()
    {
        // 人工批改本身靠平移做点选，不得被误伤；只有叠加框选时才让路。
        var vm = NewVm();
        vm.SelectPage(vm.PendingPages[0]);
        vm.IsManualGrading = true;

        Assert.True(vm.IsManualGrading);
        Assert.True(PreviewInteractionPolicy.CanPanPreview(vm));

        vm.StartMatchRegionSelection();
        Assert.False(PreviewInteractionPolicy.CanPanPreview(vm));
    }

    // ----------------------------- 源码扫描：隧道处理必须走策略 -----------------------------

    [Fact]
    public void WindowTunnelHandlers_GateOnPolicy_NotJustFillIn()
    {
        var window = RepoRoot.Read(Path.Combine("src", "Homework.App", "HomeworkWindow.axaml.cs"));

        // OnPreviewPointerPressed：人工点选分支在框选匹配区域时必须让路（不能只挡填涂），
        // 平移入口必须经 CanPanPreview——否则 Capture(PreviewScroll) 抢走指针，选区画不出框。
        var pressed = MethodBodyOf(window,
            "private void OnPreviewPointerPressed", "private void OnPreviewPointerMoved");
        Assert.Contains("PreviewInteractionPolicy.CanSelectManualQuestion", pressed, StringComparison.Ordinal);
        Assert.Contains("PreviewInteractionPolicy.CanPanPreview", pressed, StringComparison.Ordinal);

        // OnPreviewPointerWheel：框选匹配区域时不得缩放，必须经同一个策略。
        var wheel = MethodBodyOf(window,
            "private void OnPreviewPointerWheel", "private void StartZoomSpring");
        Assert.Contains("PreviewInteractionPolicy.CanPanPreview", wheel, StringComparison.Ordinal);
    }

    /// <summary>按方法签名边界截出方法体片段；标记消失时让测试失败，避免断言静默失效。</summary>
    private static string MethodBodyOf(string source, string startMarker, string endMarker)
    {
        var start = source.IndexOf(startMarker, StringComparison.Ordinal);
        Assert.True(start >= 0, $"找不到 {startMarker}");
        var end = source.IndexOf(endMarker, start, StringComparison.Ordinal);
        Assert.True(end > start, $"找不到 {endMarker}");
        return source[start..end];
    }
}
