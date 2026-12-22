namespace Homework.App;

/// <summary>
/// 预览面隧道指针处理的放行策略（todo 41）：「框选匹配区域」拖不出框的根因是
/// OnPreviewPointerPressed / OnPreviewPointerWheel 只挡了填涂框选（IsSelectingFillInRegion），
/// 框匹配区域时隧道处理照旧 Capture(PreviewScroll) 并把事件标记为已处理，选区控件收不到按下事件。
/// 纯策略便于单元测试真值表：任一区域框选激活就给选区让路；人工点选分支同样如此；
/// 没在框选时平移 / 缩放 / 点选行为保持原样（人工批改本身靠平移做点选，不挡）。
/// </summary>
public static class PreviewInteractionPolicy
{
    /// <summary>预览能否开始平移 / 缩放：正在框选填涂区域或匹配区域时必须让路。</summary>
    public static bool CanPanPreview(bool selectingFillInRegion, bool selectingMatchRegion) =>
        !selectingFillInRegion && !selectingMatchRegion;

    /// <summary>工作区重载：读两个框选状态位，窗口隧道处理一律走这里，不各自手写条件。</summary>
    public static bool CanPanPreview(BatchWorkspaceViewModel ws) =>
        ws is not null && CanPanPreview(ws.IsSelectingFillInRegion, ws.IsSelectingMatchRegion);

    /// <summary>
    /// 人工批改的题目点选是否放行：任一框选激活时不做命中测试，让选区控件优先收指针。
    /// </summary>
    public static bool CanSelectManualQuestion(bool selectingFillInRegion, bool selectingMatchRegion) =>
        !selectingFillInRegion && !selectingMatchRegion;

    /// <summary>
    /// 将预览区浮层（如 AI 匹配建议卡片）的相对偏移限制在预览视口边界内。
    /// 浮层基准位置为左上角 <paramref name="margin"/> 偏移处，因此合法区间为
    /// <c>[0, max(0, viewport - item - margin * 2)]</c>。
    /// </summary>
    public static (double X, double Y) ClampFloatingOverlayOffset(
        double x, double y,
        double viewportWidth, double viewportHeight,
        double itemWidth, double itemHeight,
        double margin = 12d)
    {
        var safeMargin = double.IsFinite(margin) && margin >= 0d ? margin : 0d;
        var maxX = double.IsFinite(viewportWidth) && double.IsFinite(itemWidth)
            ? Math.Max(0d, viewportWidth - itemWidth - safeMargin * 2d)
            : 0d;
        var maxY = double.IsFinite(viewportHeight) && double.IsFinite(itemHeight)
            ? Math.Max(0d, viewportHeight - itemHeight - safeMargin * 2d)
            : 0d;
        var clampedX = double.IsFinite(x) ? Math.Clamp(x, 0d, maxX) : 0d;
        var clampedY = double.IsFinite(y) ? Math.Clamp(y, 0d, maxY) : 0d;
        return (clampedX, clampedY);
    }
}
