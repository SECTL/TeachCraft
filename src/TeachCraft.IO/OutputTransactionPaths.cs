using System.Security.Cryptography;
using System.Text;

namespace TeachCraft.IO;

/// <summary>
/// 暂存区与事务记录的命名规则。
///
/// 暂存目录名由**规范化后的目标路径**决定（同一目标永远得到同一个目录），
/// 这样第二个写入者能立刻发现「这个目标已经有事务在跑」，启动恢复也能按目标找到遗留物。
/// </summary>
public static class OutputTransactionPaths
{
    /// <summary>暂存目录前缀。输出路径本身禁止使用这个前缀。</summary>
    public const string StagingPrefix = ".tc-txn-";

    public const string StageFolder = "stage";

    public const string BackupFolder = "backup";

    public const string LockFileName = "lock";

    public const string MarkerFileName = "txn.json";

    /// <summary>
    /// 合并发布时逐条记录的发布日志（只留在暂存区里，与成品放在一起）。
    /// 中央事务日志不写它：相对文件名里往往就是学生姓名。
    /// </summary>
    public const string PublishLogFileName = "publish.log";

    public const string ActiveFolder = "active";

    public const string LogFileName = "journal.log";

    public const string RecoveryReportFileName = "recovery-report.txt";

    /// <summary>目标路径的稳定短哈希（大小写不敏感）。</summary>
    public static string Hash(string normalizedTargetPath)
    {
        var bytes = Encoding.UTF8.GetBytes(normalizedTargetPath.ToUpperInvariant());
        return Convert.ToHexString(SHA256.HashData(bytes))[..12].ToLowerInvariant();
    }

    /// <summary>同目录暂存区：<c>目标所在目录\.tc-txn-&lt;hash&gt;</c>。</summary>
    public static string StagingDirectory(string normalizedTargetPath)
    {
        var parent = Path.GetDirectoryName(normalizedTargetPath);
        if (string.IsNullOrEmpty(parent))
            throw new OutputTransactionException("输出路径必须位于一个已存在的文件夹内。");

        return Path.Combine(parent, StagingPrefix + Hash(normalizedTargetPath));
    }

    public static string EntryFileName(string normalizedTargetPath) => Hash(normalizedTargetPath) + ".json";
}
