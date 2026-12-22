using TeachCraft.Core.Cloud;

namespace TeachCraft.Core.Classroom;

/// <summary>
/// 教师端与独立教室端之间的官方 SECTL 云快照同步服务。
/// 全部读写经由既有 <see cref="ICloudDocumentStore"/>（账号 OAuth + 角色授权 + 60KB 压缩保护）。
/// 允许同步姓名、学号、座位表、课表与作业提交状态。
/// </summary>
public sealed class ClassroomCloudSyncService
{
    private readonly ICloudDocumentStore _seatGrid;
    private readonly ICloudDocumentStore _classBlock;
    private readonly ICloudDocumentStore _gradeWeave;
    private readonly ICloudDocumentStore _homework;

    public ClassroomCloudSyncService(
        ICloudDocumentStore seatGrid,
        ICloudDocumentStore classBlock,
        ICloudDocumentStore gradeWeave,
        ICloudDocumentStore homework)
    {
        _seatGrid = seatGrid ?? throw new ArgumentNullException(nameof(seatGrid));
        _classBlock = classBlock ?? throw new ArgumentNullException(nameof(classBlock));
        _gradeWeave = gradeWeave ?? throw new ArgumentNullException(nameof(gradeWeave));
        _homework = homework ?? throw new ArgumentNullException(nameof(homework));
    }

    public Task<CloudDocumentInfo> PublishSeatGridAsync(ClassroomSeatGridSnapshot snapshot, CancellationToken ct = default)
        => UpsertByNameAsync(
            _seatGrid,
            string.IsNullOrWhiteSpace(snapshot.ClassName) ? snapshot.Title : snapshot.ClassName,
            CloudDocumentNamespace.ClassroomSeatGrid.Kind,
            ClassroomSnapshotJson.Serialize(snapshot),
            ct);

    public Task<CloudDocumentInfo> PublishClassBlockAsync(ClassroomClassBlockSnapshot snapshot, CancellationToken ct = default)
        => UpsertByNameAsync(
            _classBlock,
            snapshot.ClassName,
            CloudDocumentNamespace.ClassroomClassBlock.Kind,
            ClassroomSnapshotJson.Serialize(snapshot),
            ct);

    public Task<CloudDocumentInfo> PublishGradeWeaveAsync(ClassroomGradeWeaveSnapshot snapshot, CancellationToken ct = default)
        => UpsertByNameAsync(
            _gradeWeave,
            string.IsNullOrWhiteSpace(snapshot.ProjectTitle) ? snapshot.Grade : snapshot.ProjectTitle,
            CloudDocumentNamespace.ClassroomGradeWeave.Kind,
            ClassroomSnapshotJson.Serialize(snapshot),
            ct);

    public Task<CloudDocumentInfo> PublishHomeworkBoardAsync(ClassroomHomeworkBoardSnapshot snapshot, CancellationToken ct = default)
        => UpsertByNameAsync(
            _homework,
            $"{snapshot.ClassName}-{snapshot.Date}",
            CloudDocumentNamespace.ClassroomHomeworkBoard.Kind,
            ClassroomSnapshotJson.Serialize(snapshot),
            ct);

    public Task<IReadOnlyList<CloudDocumentInfo>> ListHomeworkBoardsAsync(CancellationToken ct = default)
        => _homework.ListAsync(ct);

    public Task<IReadOnlyList<CloudDocumentInfo>> ListSeatGridsAsync(CancellationToken ct = default)
        => _seatGrid.ListAsync(ct);

    public Task<IReadOnlyList<CloudDocumentInfo>> ListClassBlocksAsync(CancellationToken ct = default)
        => _classBlock.ListAsync(ct);

    public Task<IReadOnlyList<CloudDocumentInfo>> ListGradeWeavesAsync(CancellationToken ct = default)
        => _gradeWeave.ListAsync(ct);

    public async Task<ClassroomSeatGridSnapshot?> PullLatestSeatGridAsync(string? className = null, CancellationToken ct = default)
        => await PullLatestAsync<ClassroomSeatGridSnapshot>(_seatGrid, className, ct).ConfigureAwait(false);

    public async Task<ClassroomClassBlockSnapshot?> PullLatestClassBlockAsync(string? className = null, CancellationToken ct = default)
        => await PullLatestAsync<ClassroomClassBlockSnapshot>(_classBlock, className, ct).ConfigureAwait(false);

    public async Task<ClassroomGradeWeaveSnapshot?> PullLatestGradeWeaveAsync(CancellationToken ct = default)
        => await PullLatestAsync<ClassroomGradeWeaveSnapshot>(_gradeWeave, null, ct).ConfigureAwait(false);

    public async Task<ClassroomHomeworkBoardSnapshot?> PullLatestHomeworkBoardAsync(string? nameFilter = null, CancellationToken ct = default)
        => await PullLatestAsync<ClassroomHomeworkBoardSnapshot>(_homework, nameFilter, ct).ConfigureAwait(false);

    public static void SaveSnapshotToFile<T>(string path, T snapshot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var full = Path.GetFullPath(path);
        var dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = $"{full}.{Guid.NewGuid():N}.tmp";
        File.WriteAllText(tmp, ClassroomSnapshotJson.Serialize(snapshot));
        File.Move(tmp, full, overwrite: true);
    }

    public static T? LoadSnapshotFromFile<T>(string path) where T : class
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        return ClassroomSnapshotJson.Deserialize<T>(File.ReadAllText(path));
    }

    private static async Task<CloudDocumentInfo> UpsertByNameAsync(
        ICloudDocumentStore store,
        string name,
        string kind,
        string json,
        CancellationToken ct)
    {
        var label = string.IsNullOrWhiteSpace(name) ? "未命名快照" : name.Trim();
        var existing = (await store.ListAsync(ct).ConfigureAwait(false))
            .FirstOrDefault(d => string.Equals(d.Name, label, StringComparison.Ordinal));
        return existing is null
            ? await store.PutAsync(null, label, kind, json, 0, ct).ConfigureAwait(false)
            : await store.PutAsync(existing.Id, label, kind, json, existing.Revision, ct).ConfigureAwait(false);
    }

    private static async Task<T?> PullLatestAsync<T>(
        ICloudDocumentStore store,
        string? nameFilter,
        CancellationToken ct) where T : class
    {
        var items = await store.ListAsync(ct).ConfigureAwait(false);
        if (items.Count == 0) return null;
        var ordered = items
            .Where(d => string.IsNullOrWhiteSpace(nameFilter) || d.Name.Contains(nameFilter.Trim(), StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(d => d.UpdatedAtUtc)
            .ToArray();
        var target = ordered.Length > 0 ? ordered[0] : items.OrderByDescending(d => d.UpdatedAtUtc).First();
        var payload = await store.GetAsync(target.Id, ct).ConfigureAwait(false);
        return payload is null ? null : ClassroomSnapshotJson.Deserialize<T>(payload.Json);
    }
}
