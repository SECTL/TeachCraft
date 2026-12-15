namespace TeachCraft.IO;

/// <summary>解析符号链接；测试可替换成假实现。</summary>
public interface IPathLinkResolver
{
    /// <summary>路径本身是符号链接时返回最终目标；不是链接时返回 null。</summary>
    string? ResolveLinkTarget(string path);
}

/// <summary>真实文件系统上的符号链接解析。</summary>
public sealed class PhysicalPathLinkResolver : IPathLinkResolver
{
    public static PhysicalPathLinkResolver Instance { get; } = new();

    public string? ResolveLinkTarget(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                var target = File.ResolveLinkTarget(path, returnFinalTarget: true);
                return target?.FullName;
            }

            if (Directory.Exists(path))
            {
                var target = Directory.ResolveLinkTarget(path, returnFinalTarget: true);
                return target?.FullName;
            }
        }
        catch (Exception)
        {
            // 解析不了就按「不是链接」处理：宁可少拦一次，也不能让一个怪路径把正常导出顶掉。
        }

        return null;
    }
}

/// <summary>
/// 输出路径守卫：统一处理大小写、相对路径、符号链接与目录边界。
///
/// 比较一律大小写不敏感——在大小写敏感卷上这会多拦一次（把「a.xlsx」与「A.xlsx」当成同一个），
/// 方向是安全的：宁可拒绝一次导出，也不能覆盖掉导入源。
/// </summary>
public static class OutputPathGuard
{
    private const int MaxLinkHops = 16;

    /// <summary>转成绝对路径并去掉多余的末尾分隔符（根目录除外）。</summary>
    public static string Normalize(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("路径为空。", nameof(path));

        var full = Path.GetFullPath(path.Trim());
        return TrimTrailingSeparators(full);
    }

    /// <summary>规范化并解析符号链接（含尚不存在的路径：解析到最深的存在祖先再拼回去）。</summary>
    public static string Resolve(string path, IPathLinkResolver? resolver = null) =>
        ResolveLinks(Normalize(path), 0, resolver ?? PhysicalPathLinkResolver.Instance);

    /// <summary>两条路径是否指向同一个位置。</summary>
    public static bool AreSamePath(string? left, string? right, IPathLinkResolver? resolver = null)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)) return false;
        try
        {
            return string.Equals(Resolve(left, resolver), Resolve(right, resolver), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary><paramref name="candidate"/> 是否严格位于 <paramref name="directory"/> 之内（不含相等）。</summary>
    public static bool IsInside(string? candidate, string? directory, IPathLinkResolver? resolver = null)
    {
        if (string.IsNullOrWhiteSpace(candidate) || string.IsNullOrWhiteSpace(directory)) return false;
        try
        {
            var child = Resolve(candidate, resolver);
            var parent = Resolve(directory, resolver);
            if (string.Equals(child, parent, StringComparison.OrdinalIgnoreCase)) return false;

            var prefix = TrimTrailingSeparators(parent) + Path.DirectorySeparatorChar;
            return child.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>相等或位于其内。</summary>
    public static bool IsSameOrInside(string? candidate, string? directory, IPathLinkResolver? resolver = null) =>
        AreSamePath(candidate, directory, resolver) || IsInside(candidate, directory, resolver);

    /// <summary>输出是否会覆盖导入源（两者指向同一位置）。</summary>
    public static bool WouldOverwrite(string outputPath, string? sourcePath, IPathLinkResolver? resolver = null) =>
        AreSamePath(outputPath, sourcePath, resolver);

    /// <summary>
    /// 输出是否与任一导入源冲突。文件输出只比对「是不是同一个文件」；
    /// 文件夹输出在整体替换时还要拒绝「源文件位于输出目录之内」——那会把源一起换掉。
    /// </summary>
    public static bool ConflictsWithSources(
        string outputPath,
        IEnumerable<string>? sources,
        OutputTargetKind kind = OutputTargetKind.File,
        OutputDirectoryMode directoryMode = OutputDirectoryMode.Auto,
        IPathLinkResolver? resolver = null)
    {
        if (sources is null) return false;

        foreach (var source in sources)
        {
            if (string.IsNullOrWhiteSpace(source)) continue;

            if (AreSamePath(outputPath, source, resolver)) return true;

            if (kind == OutputTargetKind.Directory
                && directoryMode != OutputDirectoryMode.Merge
                && IsInside(source, outputPath, resolver))
                return true;
        }

        return false;
    }

    /// <summary>冲突时抛 <see cref="OutputPathConflictException"/>。</summary>
    public static void EnsureNotOverwritingSources(
        string outputPath,
        IEnumerable<string>? sources,
        OutputTargetKind kind = OutputTargetKind.File,
        OutputDirectoryMode directoryMode = OutputDirectoryMode.Auto,
        string? sourceDescription = null,
        IPathLinkResolver? resolver = null)
    {
        if (sources is null) return;

        foreach (var source in sources)
        {
            if (string.IsNullOrWhiteSpace(source)) continue;

            if (AreSamePath(outputPath, source, resolver))
                throw new OutputPathConflictException(
                    $"输出路径不能覆盖{sourceDescription ?? "导入源文件"}，请换一个位置。",
                    outputPath,
                    source);

            if (kind == OutputTargetKind.Directory
                && directoryMode != OutputDirectoryMode.Merge
                && IsInside(source, outputPath, resolver))
                throw new OutputPathConflictException(
                    $"输出文件夹里含有{sourceDescription ?? "导入源文件"}，整体替换会把它一起换掉，请换一个位置。",
                    outputPath,
                    source);
        }
    }

    private static string ResolveLinks(string full, int depth, IPathLinkResolver resolver)
    {
        if (depth > MaxLinkHops) return full;

        try
        {
            var target = resolver.ResolveLinkTarget(full);
            if (!string.IsNullOrWhiteSpace(target)
                && !string.Equals(Normalize(target), full, StringComparison.OrdinalIgnoreCase))
            {
                return ResolveLinks(Normalize(target), depth + 1, resolver);
            }
        }
        catch (Exception)
        {
            // 解析失败按原路径处理。
        }

        var parent = Path.GetDirectoryName(full);
        if (string.IsNullOrEmpty(parent) || string.Equals(parent, full, StringComparison.OrdinalIgnoreCase))
            return full;

        var name = Path.GetFileName(full);
        if (string.IsNullOrEmpty(name)) return full;

        var resolvedParent = ResolveLinks(parent, depth + 1, resolver);
        return string.Equals(resolvedParent, parent, StringComparison.OrdinalIgnoreCase)
            ? full
            : Path.Combine(resolvedParent, name);
    }

    private static string TrimTrailingSeparators(string full)
    {
        var root = Path.GetPathRoot(full) ?? string.Empty;
        if (full.Length <= root.Length) return full;

        var trimmed = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return trimmed.Length < root.Length ? root : trimmed;
    }
}
