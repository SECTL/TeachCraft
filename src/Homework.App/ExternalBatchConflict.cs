namespace Homework.App;

/// <summary>
/// 本窗口有未保存的修改、磁盘上却出现了别的程序写入的新版本（审计 P1-1）。
/// </summary>
public sealed class ExternalBatchConflictEventArgs(Guid batchId, string batchTitle) : EventArgs
{
    public Guid BatchId { get; } = batchId;

    public string BatchTitle { get; } = batchTitle;
}

/// <summary>冲突的两种解法：载入外部版本（放弃本地未保存的修改），或保留本地修改并覆盖外部版本。</summary>
public enum ExternalConflictResolution
{
    /// <summary>放弃本窗口未保存的修改，整份换成磁盘上的外部版本。</summary>
    LoadExternal,

    /// <summary>保留本窗口的修改，盖到外部版本之上。</summary>
    KeepLocal,
}
