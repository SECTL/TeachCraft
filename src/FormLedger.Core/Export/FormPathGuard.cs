namespace FormLedger.Core.Export;

/// <summary>
/// 输出路径防线：导出目标不得覆盖任何导入来源。路径先归一化成完整路径再按
/// OrdinalIgnoreCase 比较（Windows / macOS 默认文件系统大小写不敏感）。
/// </summary>
public static class FormPathGuard
{
    public static string Normalize(string path) => Path.GetFullPath(path);

    public static bool IsSamePath(string left, string right) =>
        string.Equals(Normalize(left), Normalize(right), StringComparison.OrdinalIgnoreCase);

    /// <summary>目标命中任一非空来源即视为被封锁。</summary>
    public static bool IsBlockedTarget(string target, IEnumerable<string> sources) =>
        sources.Any(source =>
            !string.IsNullOrWhiteSpace(source) &&
            string.Equals(Normalize(target), Normalize(source), StringComparison.OrdinalIgnoreCase));

    /// <summary>Core 层最后一道防线：UI 的保存框可能漏判，这里无条件再挡一次。</summary>
    public static void EnsureNotOverwritingSources(string target, IEnumerable<string>? sources, string sourceLabel)
    {
        if (sources is null) return;
        if (IsBlockedTarget(target, sources))
            throw new FormLedgerException($"输出文件「{target}」是{sourceLabel}，不能覆盖。请换一个文件名或位置。");
    }
}
