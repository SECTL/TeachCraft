using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using TeachCraft.App.Cloud;
using TeachCraft.Core.Classroom;
using TeachCraft.Core.Cloud;
using TeachCraft.Shared;

namespace TeachCraft.App.ViewModels;

public sealed record ClassroomEntryRow(string Number, string Name, string StateLabel, string RecordedText, bool IsSubmitted, bool IsPending)
{
    public bool IsMissing => !IsSubmitted && !IsPending;
}

public sealed record ClassroomCloudDocRow(string ModuleLabel, string Name, string MetaText);

/// <summary>
/// 教师端「教室端联动」窗口 ViewModel：
/// 同时支持 ① 官方 SECTL 云传输（座位表 / 课程表 / 课表总览 / 作业提交）
/// 与 ② 局域网直连（无外网教室兜底，默认关闭、零轮询、配对码仅放请求头）。
/// </summary>
public sealed partial class ClassroomLinkViewModel : ObservableObject
{
    private readonly CloudRuntime _cloud;
    private readonly IClassroomLanClient _lan;
    private LanBoardResult? _currentBoard;

    public ClassroomLinkViewModel(CloudRuntime cloud, IClassroomLanClient? lanClient = null)
    {
        _cloud = cloud ?? CloudRuntime.Disabled;
        _lan = lanClient ?? new ClassroomLanClient();
        RefreshCloudStatus();
    }

    public ObservableCollection<ClassroomCloudDocRow> CloudDocs { get; } = new();
    public ObservableCollection<DiscoveredClassroomDisplay> Devices { get; } = new();
    public ObservableCollection<string> Subjects { get; } = new();
    public ObservableCollection<ClassroomEntryRow> Entries { get; } = new();

    [ObservableProperty] private bool _isCloudTab = true;
    [ObservableProperty] private string _cloudStatusText = "未配置官方 SECTL 云同步";
    [ObservableProperty] private bool _canUseCloud;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _statusText = "就绪 · 仅在你主动点击时发起请求";
    [ObservableProperty] private string _errorText = string.Empty;

    [ObservableProperty] private bool _lanEnabled;
    [ObservableProperty] private string _manualEndpoint = string.Empty;
    [ObservableProperty] private string _pairingCode = string.Empty;
    [ObservableProperty] private DiscoveredClassroomDisplay? _selectedDevice;
    [ObservableProperty] private string? _selectedSubject;
    [ObservableProperty] private string _boardSummaryText = "尚未拉取作业提交数据";

    public bool IsLanTab => !IsCloudTab;
    public bool IsLanOff => !LanEnabled;
    public bool HasError => !string.IsNullOrWhiteSpace(ErrorText);
    public bool CanExportBoard => _currentBoard is { Entries.Count: > 0 };
    public LanBoardResult? CurrentBoard => _currentBoard;

    partial void OnIsCloudTabChanged(bool value) => OnPropertyChanged(nameof(IsLanTab));
    partial void OnLanEnabledChanged(bool value)
    {
        OnPropertyChanged(nameof(IsLanOff));
        if (!value)
        {
            Devices.Clear();
            Subjects.Clear();
            Entries.Clear();
            _currentBoard = null;
            OnPropertyChanged(nameof(CanExportBoard));
            BoardSummaryText = "局域网直连已关闭";
            StatusText = "已关闭局域网直连，不发送任何请求。";
        }
    }
    partial void OnErrorTextChanged(string value) => OnPropertyChanged(nameof(HasError));

    public void SelectCloudTab() => IsCloudTab = true;
    public void SelectLanTab() => IsCloudTab = false;

    public void RefreshCloudStatus()
    {
        if (!_cloud.IsConfigured || _cloud.ClassroomSync is null || _cloud.Account is null)
        {
            CanUseCloud = false;
            CloudStatusText = "当前未登录官方 SECTL 账号；请先在主界面「账号与云同步」登录。";
            return;
        }

        if (!_cloud.Snapshot.Enabled)
        {
            CanUseCloud = false;
            CloudStatusText = "云同步开关已关闭；可在主界面「账号与云同步」中开启。";
            return;
        }

        CanUseCloud = true;
        CloudStatusText = "官方 SECTL 云传输已就绪 · 授权后可同步座位表、课表、名单与作业提交快照";
    }

    public async Task RefreshCloudListAsync(CancellationToken ct = default)
    {
        RefreshCloudStatus();
        if (!CanUseCloud || _cloud.ClassroomSync is not { } sync)
        {
            ErrorText = CloudStatusText;
            return;
        }

        IsBusy = true;
        ErrorText = string.Empty;
        try
        {
            CloudDocs.Clear();
            var seats = await sync.ListSeatGridsAsync(ct).ConfigureAwait(true);
            var blocks = await sync.ListClassBlocksAsync(ct).ConfigureAwait(true);
            var weaves = await sync.ListGradeWeavesAsync(ct).ConfigureAwait(true);
            var boards = await sync.ListHomeworkBoardsAsync(ct).ConfigureAwait(true);

            AddCloudRows("归位 · 座位表", seats);
            AddCloudRows("时序 · 课程表", blocks);
            AddCloudRows("织序 · 课表总览", weaves);
            AddCloudRows("作业登记", boards);

            StatusText = $"已刷新官方云端快照：共 {CloudDocs.Count} 份";
        }
        catch (Exception ex)
        {
            ErrorText = ErrorTextDescribe(ex, "读取官方云端快照");
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task PullLatestHomeworkFromCloudAsync(CancellationToken ct = default)
    {
        RefreshCloudStatus();
        if (!CanUseCloud || _cloud.ClassroomSync is not { } sync)
        {
            ErrorText = CloudStatusText;
            return;
        }

        IsBusy = true;
        ErrorText = string.Empty;
        try
        {
            var snap = await sync.PullLatestHomeworkBoardAsync(ct: ct).ConfigureAwait(true);
            if (snap is null || snap.Subjects.Count == 0)
            {
                StatusText = "官方云端暂无教室端发布的作业登记快照。";
                return;
            }

            var target = snap.Subjects.FirstOrDefault(s => string.Equals(s.Subject, snap.ActiveSubject, StringComparison.Ordinal))
                         ?? snap.Subjects[0];
            var result = new LanBoardResult(snap.ClassName, snap.Date, target.Subject, target.UpdatedAtUtc, target.Entries);
            ApplyBoardResult(result);
            StatusText = $"已从官方 SECTL 云拉取：{snap.ClassName} · {target.Subject}（{target.Entries.Count} 人）";
        }
        catch (Exception ex)
        {
            ErrorText = ErrorTextDescribe(ex, "从官方云拉取作业提交");
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task PublishSnapshotFileToCloudAsync(string moduleKind, string filePath, CancellationToken ct = default)
    {
        RefreshCloudStatus();
        if (!CanUseCloud || _cloud.ClassroomSync is not { } sync)
        {
            ErrorText = CloudStatusText;
            return;
        }

        IsBusy = true;
        ErrorText = string.Empty;
        try
        {
            switch (moduleKind)
            {
                case "seatgrid":
                    var seat = ClassroomCloudSyncService.LoadSnapshotFromFile<ClassroomSeatGridSnapshot>(filePath)
                        ?? throw new InvalidDataException("无法识别座位表快照 JSON。");
                    await sync.PublishSeatGridAsync(seat, ct).ConfigureAwait(true);
                    StatusText = $"已发布座位表到官方 SECTL 云：{seat.ClassName}";
                    break;
                case "classblock":
                    var block = ClassroomCloudSyncService.LoadSnapshotFromFile<ClassroomClassBlockSnapshot>(filePath)
                        ?? throw new InvalidDataException("无法识别课程表快照 JSON。");
                    await sync.PublishClassBlockAsync(block, ct).ConfigureAwait(true);
                    StatusText = $"已发布课程表到官方 SECTL 云：{block.ClassName}";
                    break;
                case "gradeweave":
                    var weave = ClassroomCloudSyncService.LoadSnapshotFromFile<ClassroomGradeWeaveSnapshot>(filePath)
                        ?? throw new InvalidDataException("无法识别年级课表总览快照 JSON。");
                    await sync.PublishGradeWeaveAsync(weave, ct).ConfigureAwait(true);
                    StatusText = $"已发布年级课表总览到官方 SECTL 云：{weave.ProjectTitle}";
                    break;
                case "homework":
                    var hw = ClassroomCloudSyncService.LoadSnapshotFromFile<ClassroomHomeworkBoardSnapshot>(filePath)
                        ?? throw new InvalidDataException("无法识别作业登记快照 JSON。");
                    await sync.PublishHomeworkBoardAsync(hw, ct).ConfigureAwait(true);
                    StatusText = $"已发布作业登记板到官方 SECTL 云：{hw.ClassName} · {hw.Date}";
                    break;
            }

            await RefreshCloudListAsync(ct).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            ErrorText = ErrorTextDescribe(ex, "发布快照到官方云");
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task DiscoverLanAsync(CancellationToken ct = default)
    {
        if (!LanEnabled)
        {
            ErrorText = "请先打开「局域网直连」开关。";
            return;
        }

        IsBusy = true;
        ErrorText = string.Empty;
        try
        {
            var found = await _lan.DiscoverAsync(TimeSpan.FromSeconds(1), ct).ConfigureAwait(true);
            Devices.Clear();
            foreach (var d in found) Devices.Add(d);
            SelectedDevice = Devices.FirstOrDefault();
            StatusText = Devices.Count > 0 ? $"发现 {Devices.Count} 台教室端设备" : "未发现开启局域网直连的教室端，可尝试手动输入 IP:端口。";
        }
        catch (Exception ex)
        {
            ErrorText = ErrorTextDescribe(ex, "发现局域网教室端");
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task PairAndFetchSubjectsAsync(CancellationToken ct = default)
    {
        if (!LanEnabled)
        {
            ErrorText = "请先打开「局域网直连」开关。";
            return;
        }

        if (!ResolveEndpoint(out var host, out var port))
        {
            ErrorText = "请选择发现的教室端或输入正确的 IP:端口（默认 53921）。";
            return;
        }

        if (string.IsNullOrWhiteSpace(PairingCode))
        {
            ErrorText = "请输入教室端显示的 6 位配对码。";
            return;
        }

        IsBusy = true;
        ErrorText = string.Empty;
        try
        {
            var result = await _lan.FetchSubjectsAsync(host, port, PairingCode, ct).ConfigureAwait(true);
            Subjects.Clear();
            foreach (var s in result.Subjects) Subjects.Add(s);
            SelectedSubject = Subjects.FirstOrDefault();
            StatusText = $"已配对 {host}:{port} · 读取到 {Subjects.Count} 个科目";
        }
        catch (Exception ex)
        {
            ErrorText = ErrorTextDescribe(ex, "配对教室端");
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task FetchLanBoardAsync(CancellationToken ct = default)
    {
        if (!LanEnabled || string.IsNullOrWhiteSpace(SelectedSubject)) return;
        if (!ResolveEndpoint(out var host, out var port)) return;

        IsBusy = true;
        ErrorText = string.Empty;
        try
        {
            var result = await _lan.FetchBoardAsync(host, port, PairingCode, SelectedSubject, ct: ct).ConfigureAwait(true);
            ApplyBoardResult(result);
            StatusText = $"已从局域网拉取：{result.Subject}（{result.Entries.Count} 人）";
        }
        catch (Exception ex)
        {
            ErrorText = ErrorTextDescribe(ex, "拉取作业提交板");
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void ApplyBoardResult(LanBoardResult board)
    {
        _currentBoard = board;
        Entries.Clear();
        int submitted = 0, pending = 0, missing = 0;
        foreach (var e in board.Entries)
        {
            var isSub = e.State == "submitted";
            var isPen = e.State == "pending";
            if (isSub) submitted++;
            else if (isPen) pending++;
            else missing++;
            var label = isSub ? "已交" : isPen ? "待登记" : "未交";
            var rec = e.RecordedAtUtc?.ToLocalTime().ToString("HH:mm") ?? "—";
            Entries.Add(new ClassroomEntryRow(e.StudentNumber, e.StudentName, label, rec, isSub, isPen));
        }

        BoardSummaryText = $"{board.ClassName} · {board.Date} · {board.Subject} — 已交 {submitted} / 待登记 {pending} / 未交 {missing}（共 {board.Entries.Count} 人）";
        OnPropertyChanged(nameof(CanExportBoard));
    }

    private bool ResolveEndpoint(out string host, out int port)
    {
        if (!string.IsNullOrWhiteSpace(ManualEndpoint))
            return ClassroomLanEndpoint.TryParse(ManualEndpoint, out host, out port);
        if (SelectedDevice is { } d)
        {
            host = d.Host;
            port = d.Port;
            return true;
        }

        host = string.Empty;
        port = ClassroomLanProtocol.LanPort;
        return false;
    }

    private void AddCloudRows(string label, IReadOnlyList<CloudDocumentInfo> docs)
    {
        foreach (var d in docs)
            CloudDocs.Add(new ClassroomCloudDocRow(label, d.Name, $"v{d.Revision} · {d.UpdatedAtUtc.ToLocalTime():MM-dd HH:mm}"));
    }

    private static string ErrorTextDescribe(Exception ex, string action) =>
        ex is ClassroomLanException ? ex.Message : TeachCraft.Shared.ErrorText.Describe(ex, action);
}
