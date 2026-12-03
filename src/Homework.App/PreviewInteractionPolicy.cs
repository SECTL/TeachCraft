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
}
