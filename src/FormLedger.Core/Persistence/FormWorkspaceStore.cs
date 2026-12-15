using FormLedger.Core.Models;
using TeachCraft.IO;
using TeachCraft.Roster;

namespace FormLedger.Core.Persistence;

/// <summary>
/// 制式的工作区：班级、名单、当前模板与每张模板的设置。
/// 表里的内容不进工作区——成品导出后由老师自己在 Excel 里维护，这里不承诺回读。
/// </summary>
public sealed record FormWorkspace(
    int SchemaVersion,
    string ClassName,
    string? RosterSourcePath,
    IReadOnlyList<FormStudent> Students,
    string? SelectedTemplateId,
    IReadOnlyDictionary<string, FormTemplateSettings> Settings,
    DateTimeOffset UpdatedAt)
{
    public const int CurrentSchemaVersion = 1;

    /// <summary>
    /// 当前名单引用的名单库版本；null 表示名单不是从名单库来的（文件导入 / 粘贴 / 还没有名单）。
    /// 只记「哪一份、哪一版」：名单库之后怎么改，这份名单都不会跟着变。
    /// </summary>
    public RosterLink? LinkedRoster { get; init; }

    public static FormWorkspace Empty { get; } = new(
        CurrentSchemaVersion,
        string.Empty,
        null,
        Array.Empty<FormStudent>(),
        null,
        new Dictionary<string, FormTemplateSettings>(StringComparer.Ordinal),
        DateTimeOffset.MinValue);
}

/// <summary>读取结果：工作区 + 读取失败时给老师的一句话（失败时工作区为空）。</summary>
public sealed record FormWorkspaceLoadResult(FormWorkspace Workspace, string? Error);

public interface IFormWorkspaceStore
{
    FormWorkspaceLoadResult Load();

    /// <summary>保存成功返回 true；失败时 <see cref="LastError"/> 给出原因。</summary>
    bool Save(FormWorkspace workspace);

    string? LastError { get; }
}

/// <summary>
/// 落在 %LOCALAPPDATA%\TeachCraft\FormLedger\workspace.json。
/// 写盘走 .tmp + File.Move 覆盖：进程中途被杀不会留下半截 JSON。
/// 读到的文件若已损坏，不删它——第一次保存前先改名留底，免得一次自动保存把现场盖掉。
/// </summary>
public sealed class FileFormWorkspaceStore : IFormWorkspaceStore
{
    private const string FileName = "workspace.json";

    private readonly string _directory;
    private bool _corruptNeedsBackup;

    public FileFormWorkspaceStore(string? directory = null)
    {
        _directory = string.IsNullOrWhiteSpace(directory)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "TeachCraft", "FormLedger")
            : Path.GetFullPath(directory);
    }

    public string RootDirectory => _directory;

    public string FilePath => Path.Combine(_directory, FileName);

    public string? LastError { get; private set; }

    public FormWorkspaceLoadResult Load()
    {
        LastError = null;
        if (!File.Exists(FilePath)) return new FormWorkspaceLoadResult(FormWorkspace.Empty, null);

        try
        {
            var json = File.ReadAllText(FilePath);
            var workspace = FormWorkspaceJson.Deserialize(json);
            if (workspace is null)
            {
                _corruptNeedsBackup = true;
                return new FormWorkspaceLoadResult(
                    FormWorkspace.Empty, "工作区文件无法识别，已当作空工作区；原文件会保留一份备份。");
            }

            return new FormWorkspaceLoadResult(workspace, null);
        }
        catch (Exception)
        {
            _corruptNeedsBackup = true;
            return new FormWorkspaceLoadResult(
                FormWorkspace.Empty, "工作区文件读取失败，已当作空工作区；原文件会保留一份备份。");
        }
    }

    public bool Save(FormWorkspace workspace)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        LastError = null;

        try
        {
            Directory.CreateDirectory(_directory);
            BackupCorruptFileIfNeeded();

            // 工程保存同样走输出事务：整份 JSON 写完才原子替换，失败不留半截文件，也不会破坏原工作区。
            using var transaction = OutputTransaction.BeginFile(FilePath);
            File.WriteAllText(transaction.StagedPath, FormWorkspaceJson.Serialize(workspace));
            transaction.Commit();
            return true;
        }
        catch (Exception ex)
        {
            LastError = ex is OutputTransactionBusyException
                ? "工作区正在被另一次保存占用，请稍后重试。"
                : ex is UnauthorizedAccessException
                ? "没有权限写入工作区文件夹。"
                : ex is IOException
                    ? "写入工作区时出错，请确认磁盘空间充足、文件夹未被占用。"
                    : "保存工作区失败。";
            return false;
        }
    }

    private void BackupCorruptFileIfNeeded()
    {
        if (!_corruptNeedsBackup || !File.Exists(FilePath)) return;

        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var backup = Path.Combine(_directory, $"workspace.corrupt-{stamp}.json");
        var suffix = 1;
        while (File.Exists(backup))
        {
            backup = Path.Combine(_directory, $"workspace.corrupt-{stamp}-{suffix}.json");
            suffix++;
        }

        File.Move(FilePath, backup);
        _corruptNeedsBackup = false;
    }
}

/// <summary>走查与测试用：只在内存里读写，绝不碰开发者本机的工作区文件。</summary>
public sealed class InMemoryFormWorkspaceStore : IFormWorkspaceStore
{
    private FormWorkspace? _workspace;
    private string? _nextFailure;

    public InMemoryFormWorkspaceStore(FormWorkspace? initial = null) => _workspace = initial;

    public string? LastError { get; private set; }

    public int SaveCount { get; private set; }

    public FormWorkspaceLoadResult Load() => new(_workspace ?? FormWorkspace.Empty, null);

    public bool Save(FormWorkspace workspace)
    {
        ArgumentNullException.ThrowIfNull(workspace);

        if (_nextFailure is not null)
        {
            LastError = _nextFailure;
            _nextFailure = null;
            return false;
        }

        _workspace = workspace;
        SaveCount++;
        LastError = null;
        return true;
    }

    /// <summary>测试用：让下一次保存失败，验证界面不会静默丢数据。</summary>
    public void FailNextSave(string message) => _nextFailure = message;
}
