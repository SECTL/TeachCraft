using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using System.ComponentModel;
using TeachCraft.Core.Agent;
using TeachCraft.Shared;

namespace TeachCraft.App.Agent;

/// <summary>设置对话框的两页：模型与调度中心（CC Switch 风格）与流程编辑器。</summary>
public enum AgentSettingsPage
{
    Model,
    Workflows,
}

/// <summary>
/// 「知微 Agent」设置对话框：
/// ① CC Switch 风格的多供应商档案切换、模型列表（主模型 / 子代理模型）、子代理并发上限与上下文参数；
/// ② 流程编辑器与运行预览（预览只在本机计算，不执行任何步骤）。
/// 密钥输入框永远从空白开始，留空表示沿用已保存的密钥；任何情况下都不回显整把密钥。
/// 「测试连接并测速」只在老师显式勾选启用且点击测速时发一条最短探测请求。
/// </summary>
public partial class AgentSettingsWindow : Window
{
    private readonly AgentViewModel _viewModel;
    private readonly AgentSettingsDraft _draft;
    private bool _busy;
    private bool _syncingKeyBox;
    private bool _allowClose;
    private bool _confirmingClose;
    private bool _isClosed;
    private CancellationTokenSource? _testCts;
    private bool _hasShownInitialPage;
    private AgentSettingsPage _currentPage;

    public AgentSettingsWindow()
        : this(AgentViewModel.CreateIsolated())
    {
    }

    public AgentSettingsWindow(AgentViewModel viewModel, AgentSettingsPage page = AgentSettingsPage.Model)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _draft = new AgentSettingsDraft(_viewModel);

        InitializeComponent();
        DataContext = _viewModel;
        ModelPage.DataContext = _draft;
        WindowMotion.Attach(this);
        WindowFit.Clamp(this);
        SyncKeyBoxFromSelected();
        ShowModelError(_viewModel.ModelSettingsError);
        ShowPage(page);
        SyncWorkflowEditorVisibility();

        _viewModel.PropertyChanged += OnSettingsViewModelPropertyChanged;
        KeyDown += OnWindowKeyDown;
        Closing += OnWindowClosing;
        Closed += (_, _) =>
        {
            _isClosed = true;
            _viewModel.PropertyChanged -= OnSettingsViewModelPropertyChanged;
            _testCts?.Cancel();
            _testCts?.Dispose();
            _testCts = null;
        };
        Opened += (_, _) =>
        {
            if (_currentPage == AgentSettingsPage.Model && string.IsNullOrWhiteSpace(BaseUrlBox.Text))
                BaseUrlBox.Focus();
        };
    }

    internal void ScrollModelDetailToEndForAudit() => ModelDetailScroll.ScrollToEnd();

    /// <summary>把对话框渲染成 PNG，供设计走查使用。</summary>
    public void CaptureTo(string path, double scale = 1)
    {
        var pixelSize = new PixelSize(
            (int)Math.Max(1, Bounds.Width * scale),
            (int)Math.Max(1, Bounds.Height * scale));
        using var bitmap = new RenderTargetBitmap(pixelSize, new Vector(96 * scale, 96 * scale));
        bitmap.Render(this);
        using var stream = File.Create(path);
        bitmap.Save(stream, new PngBitmapEncoderOptions());
    }

    /// <summary>走查取证用的一行状态；只有布尔值、计数与模型名称，绝不包含密钥本身。</summary>
    public string DescribeState() =>
        $"settings-dialog: enabled={_draft.Enabled}; " +
        $"base-url-filled={!string.IsNullOrWhiteSpace(_draft.SelectedProfile?.BaseUrl)}; " +
        $"model-filled={!string.IsNullOrWhiteSpace(_draft.SelectedProfile?.ActiveModel)}; " +
        $"send-context={_draft.SendContext}; " +
        $"share-app-summaries={_draft.ShareAppSummaries}; " +
        $"timeout={_draft.SelectedProfile?.TimeoutSeconds ?? AgentModelSettings.DefaultTimeoutSeconds}; " +
        $"key-box-empty={string.IsNullOrEmpty(ApiKeyBox.Text)}; " +
        $"clear-key={_draft.SelectedProfile?.ClearSavedKey == true}; " +
        $"model-active={_viewModel.IsModelActive}; key-saved={_viewModel.HasApiKey}; " +
        $"page={(WorkflowPage.IsVisible ? "workflows" : "model")}; " +
        $"profiles={_draft.Profiles.Count}; models={_draft.SelectedProfile?.Models.Count ?? 0}; " +
        $"subagent-model={_draft.SelectedProfile?.EffectiveSubagentModel ?? string.Empty}; " +
        $"concurrency={_draft.SubagentConcurrencyLimit}; " +
        $"editor={_viewModel.IsWorkflowEditorOpen}; draft-steps={_viewModel.WorkflowDraftSteps.Count}; " +
        $"draft-valid={_viewModel.IsWorkflowDraftValid}; draft-dirty={_viewModel.IsWorkflowDraftDirty}; " +
        $"settings-dirty={_draft.IsDirty}";

    private void ShowPage(AgentSettingsPage page)
    {
        var changed = _hasShownInitialPage && _currentPage != page;
        var workflows = page == AgentSettingsPage.Workflows;
        _currentPage = page;
        ModelPage.IsVisible = !workflows;
        ModelFooter.IsVisible = !workflows;
        WorkflowPage.IsVisible = workflows;
        WorkflowFooter.IsVisible = workflows;
        ModelSegment.Classes.Set("active", !workflows);
        WorkflowSegment.Classes.Set("active", workflows);

        if (changed)
        {
            var direction = workflows ? 1 : -1;
            PaperEntrance.CancelCascade(workflows ? ModelPage : WorkflowPage);
            PaperEntrance.RunStaggeredCascade(workflows ? WorkflowPage : ModelPage, fromX: -20, fromY: 0, staggerMs: 40, durationMs: 500, maxStaggerItems: 15);
            AgentEntranceMotion.RunDirectionalReveal(workflows ? WorkflowFooter : ModelFooter, direction, distance: 8, responseSeconds: 0.14);
        }

        _hasShownInitialPage = true;
    }

    private void OnShowModelPage(object? sender, RoutedEventArgs e) => ShowPage(AgentSettingsPage.Model);

    private void OnShowWorkflowPage(object? sender, RoutedEventArgs e) => ShowPage(AgentSettingsPage.Workflows);

    /// <summary>
    /// 视图模型自己关掉编辑器（左侧列表删除流程等，不经过本窗口的按钮）时补上退场动画。
    /// 「新建 / 编辑」按钮已在各自处理函数里主动播入场，所以这里只兜底关闭方向。
    /// </summary>
    private void OnSettingsViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_isClosed || e.PropertyName != nameof(AgentViewModel.IsWorkflowEditorOpen)) return;
        if (!_viewModel.IsWorkflowEditorOpen && WorkflowEditorGrid.IsVisible)
            PlayWorkflowEditorDismiss();
    }

    // ----------------------------- 关闭与未保存更改拦截 -----------------------------

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        _ = RequestCloseAsync();
    }

    private async void OnWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_allowClose) return;
        if (!_draft.IsDirty && !_viewModel.IsWorkflowDraftDirty) return;

        e.Cancel = true;
        await PromptAndCloseOnUnsavedChangesAsync();
    }

    private void OnCancel(object? sender, RoutedEventArgs e) => _ = RequestCloseAsync();

    private async Task RequestCloseAsync()
    {
        if (_allowClose) return;
        if (!_draft.IsDirty && !_viewModel.IsWorkflowDraftDirty)
        {
            _allowClose = true;
            Close(null);
            return;
        }

        await PromptAndCloseOnUnsavedChangesAsync();
    }

    private async Task PromptAndCloseOnUnsavedChangesAsync()
    {
        if (_confirmingClose || _isClosed) return;
        _confirmingClose = true;
        try
        {
            var modelDirty = _draft.IsDirty;
            var workflowDirty = _viewModel.IsWorkflowDraftDirty;
            var message = (modelDirty, workflowDirty) switch
            {
                (true, true) => "模型设置与流程编辑器都有尚未保存的改动，关闭前要怎么处理？",
                (true, false) => "「模型与调度」里有尚未保存的修改，确定放弃修改还是先保存？",
                _ => "「流程编辑器」里有尚未保存的步骤改动，确定放弃修改还是先保存？",
            };

            var choice = await UnsavedChangesDialog.ShowAsync(
                this,
                "有未保存的设置",
                message,
                "保存并关闭",
                "放弃改动",
                "继续编辑");

            if (choice == UnsavedChangesChoice.Cancel) return;

            if (choice == UnsavedChangesChoice.Discard)
            {
                if (workflowDirty)
                    _viewModel.CancelWorkflowEdit();
                _allowClose = true;
                Close(null);
                return;
            }

            if (modelDirty && !TrySaveModelSettings())
            {
                ShowPage(AgentSettingsPage.Model);
                return;
            }

            if (workflowDirty && !_viewModel.SaveWorkflowDraft())
            {
                ShowWorkflowFeedback(_viewModel.StatusText, _viewModel.StatusIsError);
                ShowPage(AgentSettingsPage.Workflows);
                return;
            }

            _allowClose = true;
            Close(true);
        }
        finally
        {
            _confirmingClose = false;
        }
    }

    // ----------------------------- 供应商档案与模型列表 -----------------------------

    private void SyncKeyBoxFromSelected()
    {
        _syncingKeyBox = true;
        try
        {
            ApiKeyBox.Text = _draft.SelectedProfile?.PendingNewKey ?? string.Empty;
        }
        finally
        {
            _syncingKeyBox = false;
        }
    }

    private void OnApiKeyTextChanged(object? sender, TextChangedEventArgs e)
    {
        if (_syncingKeyBox || _draft.SelectedProfile is null) return;
        _draft.SelectedProfile.PendingNewKey = ApiKeyBox.Text ?? string.Empty;
    }

    private void ResetLatencyForProfileSwitch()
    {
        _testCts?.Cancel();
        SetLatencyStatus("尚未测速", ResolveBrush("MutedBrush", Color.Parse("#6F6A5E")));
        ShowFeedback(string.Empty, isError: false);
    }

    private void OnAddBlankProfile(object? sender, RoutedEventArgs e)
    {
        _draft.AddProfileFromPreset(AgentProviderPresets.Find("custom"));
        SyncKeyBoxFromSelected();
        ResetLatencyForProfileSwitch();
        ProfileNameBox.Focus();
    }

    private void OnAddPresetProfile(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: AgentProviderPreset preset }) return;
        _draft.AddProfileFromPreset(preset);
        SyncKeyBoxFromSelected();
        ResetLatencyForProfileSwitch();
        ApiKeyBox.Focus();
    }

    private void OnSelectProviderProfile(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: AgentProviderDraftRow row }) return;
        if (ReferenceEquals(_draft.SelectedProfile, row)) return;
        _draft.SelectProfile(row);
        SyncKeyBoxFromSelected();
        ResetLatencyForProfileSwitch();
        if (IsLoaded)
            PaperEntrance.RunStaggeredCascade(ModelDetailContent, fromX: -20, fromY: 0, staggerMs: 40, durationMs: 500, maxStaggerItems: 12);
    }

    private void OnActivateProviderProfile(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: AgentProviderDraftRow row }) return;
        _draft.ActivateProfile(row);
        SyncKeyBoxFromSelected();
    }

    private void OnActivateSelectedProfile(object? sender, RoutedEventArgs e)
    {
        if (_draft.SelectedProfile is null) return;
        _draft.ActivateProfile(_draft.SelectedProfile);
    }

    private void OnDuplicateProviderProfile(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: AgentProviderDraftRow row }) return;
        _draft.SelectProfile(row);
        _draft.DuplicateSelectedProfile();
        SyncKeyBoxFromSelected();
        ResetLatencyForProfileSwitch();
    }

    private async void OnDeleteProviderProfile(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: AgentProviderDraftRow row }) return;
        if (_draft.Profiles.Count <= 1)
        {
            ShowFeedback("至少保留一套供应商配置。", isError: true);
            return;
        }

        var confirmed = await ConfirmDialog.ShowAsync(
            this,
            "删除供应商配置",
            $"确定删除「{row.Name}」吗？保存设置后，该档案在本机的独立密钥也会一并清理。",
            "删除配置",
            "保留",
            danger: true);
        if (!confirmed) return;

        if (!_draft.DeleteProfile(row))
        {
            ShowFeedback("至少保留一套供应商配置。", isError: true);
            return;
        }
        SyncKeyBoxFromSelected();
        ResetLatencyForProfileSwitch();
    }

    private void OnFillSuggestedModels(object? sender, RoutedEventArgs e) =>
        _draft.FillSuggestedModels();

    private void OnAddModels(object? sender, RoutedEventArgs e) =>
        _draft.AddModelsFromInput();

    /// <summary>
    /// 获取模型列表：按当前草稿选中供应商的接口地址与密钥向 GET /models 请求一次（只有点这个按钮才会请求），
    /// 拿到后弹出「选择模型」弹窗，勾选结果点「应用」才写回草稿。失败时在底部反馈区如实说明。
    /// </summary>
    private async void OnFetchModelList(object? sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (_draft.SelectedProfile is null) return;

        _busy = true;
        FetchModelsButton.IsEnabled = false;
        SaveButton.IsEnabled = false;
        ShowFeedback("正在获取模型列表…", isError: false);
        try
        {
            var result = await _viewModel.FetchDraftModelListAsync(_draft);
            if (_isClosed) return;

            if (!result.Success)
            {
                ShowFeedback(result.Error ?? "获取模型列表失败。", isError: true);
                return;
            }

            if (result.ModelIds.Count == 0)
            {
                ShowFeedback("接口返回了空的模型列表。", isError: true);
                return;
            }

            var currentIds = _draft.SelectedProfile.Models.Select(m => m.Id).ToArray();
            var pickerVm = new AgentModelPickerViewModel(result.ModelIds, currentIds);
            var picker = new AgentModelPickerWindow(
                pickerVm,
                ct => _viewModel.FetchDraftModelListAsync(_draft, ct));
            var picked = await picker.ShowDialog<IReadOnlyList<string>?>(this);
            if (_isClosed) return;

            if (picked is null)
            {
                ShowFeedback("已取消选择模型。", isError: false);
                return;
            }

            var (added, removed) = _draft.ApplyModelSelection(pickerVm.AvailableIds, picked);
            ShowFeedback($"已应用模型列表：新增 {added} 个、移除 {removed} 个，共 {_draft.SelectedProfile.Models.Count} 个模型。", isError: false);
        }
        catch (OperationCanceledException)
        {
            // 窗口关闭时已取消，无需回写界面
        }
        finally
        {
            if (!_isClosed)
            {
                _busy = false;
                FetchModelsButton.IsEnabled = true;
                SaveButton.IsEnabled = true;
            }
        }
    }

    private void OnNewModelKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        _draft.AddModelsFromInput();
    }

    private void OnSetPrimaryModel(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: AgentModelEditorRow row })
            _draft.SetPrimaryModel(row);
    }

    private void OnToggleSubagentModel(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: AgentModelEditorRow row })
            _draft.ToggleSubagentModel(row);
    }

    private void OnMoveModelUp(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: AgentModelEditorRow row })
            _draft.MoveModel(row, -1);
    }

    private void OnMoveModelDown(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: AgentModelEditorRow row })
            _draft.MoveModel(row, 1);
    }

    private void OnRemoveModel(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: AgentModelEditorRow row })
            _draft.RemoveModel(row);
    }

    // ----------------------------- 保存与测速 -----------------------------

    private bool TrySaveModelSettings()
    {
        if (_busy) return false;

        _busy = true;
        try
        {
            if (!string.IsNullOrWhiteSpace(_draft.NewModelInput))
                _draft.AddModelsFromInput();

            var (config, newKeys, clearedKeys) = _draft.BuildCommitPayload();
            var saved = _viewModel.SaveModelHub(config, newKeys, clearedKeys, out var error);
            if (!saved)
            {
                ShowFeedback(error ?? "保存失败，请重试。", isError: true);
                return false;
            }

            _draft.MarkClean();
            return true;
        }
        finally
        {
            _busy = false;
        }
    }

    private void OnSave(object? sender, RoutedEventArgs e)
    {
        if (!TrySaveModelSettings()) return;
        _allowClose = true;
        Close(true);
    }

    private async void OnTestConnection(object? sender, RoutedEventArgs e)
    {
        if (_busy) return;

        _testCts?.Cancel();
        _testCts?.Dispose();
        var cts = new CancellationTokenSource();
        _testCts = cts;

        _busy = true;
        TestButton.IsEnabled = false;
        SaveButton.IsEnabled = false;
        SetLatencyStatus("测速中…", ResolveBrush("MutedBrush", Color.Parse("#6F6A5E")));
        ShowFeedback("正在按当前草稿配置发一条最短探测请求…", isError: false);
        try
        {
            var (result, latencyMs) = await _viewModel.TestDraftConnectionAsync(_draft, cts.Token);
            if (_isClosed || cts.IsCancellationRequested) return;

            if (result.Success && !string.IsNullOrWhiteSpace(result.Text))
            {
                SetLatencyStatus($"{latencyMs} ms · 连接正常", ResolveBrush("MossBrush", Color.Parse("#5A7A4B")));
                ShowFeedback($"连接成功（{latencyMs} ms）：{result.Text.Trim()}", isError: false);
            }
            else
            {
                SetLatencyStatus("连接失败", ResolveBrush("SealBrush", Color.Parse("#A34A36")));
                ShowFeedback(result.Error ?? "模型没有返回内容。", isError: true);
            }
        }
        catch (OperationCanceledException)
        {
            // 窗口关闭时已取消测试，无需回写界面
        }
        finally
        {
            if (!_isClosed)
            {
                _busy = false;
                TestButton.IsEnabled = true;
                SaveButton.IsEnabled = true;
            }
        }
    }

    private void SetLatencyStatus(string text, IBrush brush)
    {
        LatencyText.Text = text;
        LatencyText.Foreground = brush;
        LatencyDot.Fill = brush;
    }

    private static IBrush ResolveBrush(string resourceKey, Color fallbackColor)
    {
        if (Application.Current is { } app && app.TryGetResource(resourceKey, app.ActualThemeVariant, out var val) && val is IBrush brush)
            return brush;
        return new SolidColorBrush(fallbackColor);
    }

    // ----------------------------- 流程编辑 -----------------------------

    private async Task<bool> ConfirmDiscardWorkflowDraftIfNeededAsync()
    {
        if (!_viewModel.IsWorkflowDraftDirty) return true;

        return await ConfirmDialog.ShowAsync(
            this,
            "放弃未保存的流程草稿",
            "当前流程编辑区有未保存的步骤修改，继续操作将丢弃这些改动。确定放弃吗？",
            "放弃改动",
            "继续编辑",
            danger: true);
    }

    private async void OnNewWorkflow(object? sender, RoutedEventArgs e)
    {
        if (!await ConfirmDiscardWorkflowDraftIfNeededAsync()) return;
        _viewModel.BeginNewWorkflow();
        ShowWorkflowFeedback(string.Empty, isError: false);
        PlayWorkflowEditorReveal();
    }

    private async void OnEditWorkflow(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: AgentWorkflowRowViewModel row }) return;
        if (_viewModel.EditingWorkflowId == row.Id && _viewModel.IsWorkflowEditorOpen) return;
        if (!await ConfirmDiscardWorkflowDraftIfNeededAsync()) return;

        _viewModel.EditWorkflow(row);
        ShowWorkflowFeedback(string.Empty, isError: false);
        PlayWorkflowEditorReveal();
    }

    /// <summary>
    /// 编辑器打开的入场动画。可见性只由本方法与 <see cref="PlayWorkflowEditorDismiss"/> 决定
    /// （XAML 不再绑 IsVisible）：打开时编辑器可见、空态隐藏；两者互斥，任何时刻都不会叠在一起。
    /// </summary>
    private void PlayWorkflowEditorReveal()
    {
        WorkflowEditorPlaceholder.IsVisible = false;
        WorkflowEditorGrid.IsVisible = true;
        AgentEntranceMotion.RunDirectionalReveal(WorkflowEditorGrid, 1, distance: 8, responseSeconds: 0.15);
    }

    private void OnAddStep(object? sender, RoutedEventArgs e)
    {
        _viewModel.AddWorkflowDraftStep();
        if (_viewModel.StatusIsError)
            ShowWorkflowFeedback(_viewModel.StatusText, isError: true);
        else
            ShowWorkflowFeedback("已添加步骤（记住点「保存流程」生效）", isError: false);
    }

    private void OnNewStepKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        OnAddStep(sender, e);
    }

    private void OnMoveStepUp(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: AgentWorkflowStepRowViewModel row })
            _viewModel.MoveWorkflowDraftStep(row, -1);
    }

    private void OnMoveStepDown(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: AgentWorkflowStepRowViewModel row })
            _viewModel.MoveWorkflowDraftStep(row, 1);
    }

    private void OnRemoveStep(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: AgentWorkflowStepRowViewModel row })
            _viewModel.RemoveWorkflowDraftStep(row);
    }

    private void OnSaveWorkflow(object? sender, RoutedEventArgs e)
    {
        _viewModel.SaveWorkflowDraft();
        ShowWorkflowFeedback(_viewModel.StatusText, _viewModel.StatusIsError);
    }

    private async void OnCancelWorkflowEdit(object? sender, RoutedEventArgs e)
    {
        if (!await ConfirmDiscardWorkflowDraftIfNeededAsync()) return;
        _viewModel.CancelWorkflowEdit();
        ShowWorkflowFeedback(string.Empty, isError: false);
        PlayWorkflowEditorDismiss();
    }

    /// <summary>
    /// 编辑器关闭时的退场动画，与打开时的 <see cref="AgentEntranceMotion.RunDirectionalReveal"/> 对称。
    /// 退场期间编辑器保持可见并淡出，空态等淡出结束才出现——两者互斥、不会重影。
    /// 不用 ClearValue 还原绑定：Avalonia 的 ClearValue 会把绑定一并清掉，之后两个控件都会退回默认的可见状态。
    /// </summary>
    private void PlayWorkflowEditorDismiss()
    {
        if (MotionPreference.ReduceMotion || _isClosed || TopLevel.GetTopLevel(this) is null)
        {
            SyncWorkflowEditorVisibility();
            return;
        }

        WorkflowEditorPlaceholder.IsVisible = false;
        WorkflowEditorGrid.IsVisible = true;
        AgentEntranceMotion.RunDirectionalDismiss(
            WorkflowEditorGrid,
            1,
            distance: 8,
            responseSeconds: 0.15,
            onCompleted: SyncWorkflowEditorVisibility);
    }

    /// <summary>按视图模型的 IsWorkflowEditorOpen 把编辑器 / 空态摆到正确的互斥状态（不带动画）。</summary>
    private void SyncWorkflowEditorVisibility()
    {
        if (_isClosed) return;
        var open = _viewModel.IsWorkflowEditorOpen;
        WorkflowEditorGrid.IsVisible = open;
        WorkflowEditorPlaceholder.IsVisible = !open;
        if (!open)
        {
            WorkflowEditorGrid.Opacity = 1.0;
            WorkflowEditorGrid.RenderTransform = null;
        }
    }

    private async void OnDeleteEditedWorkflow(object? sender, RoutedEventArgs e)
    {
        var name = string.IsNullOrWhiteSpace(_viewModel.WorkflowDraftName) ? "当前流程" : _viewModel.WorkflowDraftName;
        var confirmed = await ConfirmDialog.ShowAsync(
            this,
            "删除流程",
            $"确定删除流程「{name}」吗？此操作无法撤销。",
            "删除流程",
            "保留",
            danger: true);
        if (!confirmed) return;

        var wasOpen = _viewModel.IsWorkflowEditorOpen;
        if (_viewModel.DeleteEditedWorkflow() && wasOpen)
        {
            ShowWorkflowFeedback(_viewModel.StatusText, _viewModel.StatusIsError);
            PlayWorkflowEditorDismiss();
            return;
        }

        ShowWorkflowFeedback(_viewModel.StatusText, _viewModel.StatusIsError);
    }

    private async void OnRunEditedWorkflow(object? sender, RoutedEventArgs e)
    {
        if (_viewModel.WorkflowDraftSteps.Any(s => s.IsEnabled && s.IsIrreversible))
        {
            var confirmed = await ConfirmDialog.ShowAsync(
                this,
                "确认运行流程",
                $"流程「{_viewModel.WorkflowDraftName}」包含「打开应用」步骤，确定立即运行吗？",
                "立即运行",
                "取消",
                danger: false);
            if (!confirmed) return;
        }

        _viewModel.RunEditedWorkflow();
        ShowWorkflowFeedback(_viewModel.StatusText, _viewModel.StatusIsError);
    }

    private void OnUndoWorkflowRun(object? sender, RoutedEventArgs e)
    {
        _viewModel.UndoLastWorkflowRun();
        ShowWorkflowFeedback(_viewModel.StatusText, _viewModel.StatusIsError);
    }

    private void ShowFeedback(string text, bool isError)
    {
        FeedbackInfoText.Text = isError ? string.Empty : text;
        FeedbackInfoText.IsVisible = !isError && !string.IsNullOrEmpty(text);
        FeedbackErrorText.Text = isError ? text : string.Empty;
        FeedbackErrorText.IsVisible = isError && !string.IsNullOrEmpty(text);
    }

    private void ShowWorkflowFeedback(string text, bool isError)
    {
        WorkflowFeedbackInfoText.Text = isError ? string.Empty : text;
        WorkflowFeedbackInfoText.IsVisible = !isError && !string.IsNullOrEmpty(text);
        WorkflowFeedbackErrorText.Text = isError ? text : string.Empty;
        WorkflowFeedbackErrorText.IsVisible = isError && !string.IsNullOrEmpty(text);
    }

    private void ShowModelError(string? error)
    {
        ModelErrorText.Text = error ?? string.Empty;
        ModelErrorText.IsVisible = !string.IsNullOrEmpty(error);
    }
}
