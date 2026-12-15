namespace TeachCraft.IO;

/// <summary>输出事务的目标形态。</summary>
public enum OutputTargetKind
{
    /// <summary>单个文件：暂存一个文件，提交时原子替换目标。</summary>
    File,

    /// <summary>文件夹或多文件输出：一次事务里写出整棵树，全部成功才整体可见。</summary>
    Directory,
}

/// <summary>文件夹事务的发布方式。</summary>
public enum OutputDirectoryMode
{
    /// <summary>
    /// 目标不存在或为空文件夹时整体替换（一次重命名，整棵树同时可见）；
    /// 目标里已有其它文件时逐文件合并发布并保留无关文件。
    /// </summary>
    Auto,

    /// <summary>整体替换：旧目录整棵移入备份，新目录一次就位。调用方必须确认这个目录归本次导出独占。</summary>
    Replace,

    /// <summary>合并：只写本次暂存的文件，已有的无关文件原样保留。</summary>
    Merge,
}

/// <summary>事务阶段。写进事务日志，用于下次启动时判断遗留暂存区该怎么处理。</summary>
public enum OutputTransactionPhase
{
    /// <summary>已登记、尚未写入任何暂存内容。</summary>
    Preparing,

    /// <summary>正在写暂存区；此时没有任何发布动作，遗留物可以安全清除。</summary>
    Staging,

    /// <summary>正在发布（备份旧目标 → 原子替换）。中断后需要按磁盘现状判断。</summary>
    Publishing,

    /// <summary>已发布成功，只剩清理。</summary>
    Committed,

    /// <summary>已回滚，只剩清理。</summary>
    RolledBack,
}

/// <summary>启动恢复对一条遗留事务采取的动作。</summary>
public enum OutputRecoveryAction
{
    /// <summary>未发布的暂存文件已清除，目标未受影响。</summary>
    CleanedStaging,

    /// <summary>发布中断时旧目标尚未就位，已把备份恢复回目标。</summary>
    RestoredOldTarget,

    /// <summary>发布其实已完成，只清掉了多余的备份。</summary>
    CleanedBackup,

    /// <summary>另一个写入者仍在进行，已跳过。</summary>
    InProgress,

    /// <summary>无法判断是否安全，只报告、未删除任何文件。</summary>
    NeedsAttention,

    /// <summary>事务记录损坏或无法解析，只报告、未删除任何文件。</summary>
    Unreadable,

    /// <summary>没有遗留物，记录已移除。</summary>
    AlreadyGone,
}
