namespace TeachCraft.IO;

/// <summary>
/// 故障注入文件系统：包一层真实文件系统，按「操作名 + 路径 + 第几次出现」决定是否抛错。
/// 用于回归「磁盘只读 / 目标被占用 / 中途失败 / 进程被杀」这些平时造不出来的场景。
/// </summary>
public sealed class FaultInjectingOutputFileSystem : IOutputFileSystem
{
    private readonly IOutputFileSystem _inner;
    private readonly List<string> _operations = [];
    private readonly List<Rule> _rules = [];
    private int _counter;

    public FaultInjectingOutputFileSystem(IOutputFileSystem? inner = null) =>
        _inner = inner ?? PhysicalOutputFileSystem.Instance;

    public IOutputFileSystem Inner => _inner;

    /// <summary>已发生的操作，格式「操作名:路径」，按发生顺序。</summary>
    public IReadOnlyList<string> Operations => _operations;

    public int OperationCount => _counter;

    /// <summary>指定操作在第 <paramref name="occurrence"/> 次出现时抛 <paramref name="error"/>。</summary>
    public void FailOn(string operation, string? pathContains = null, int occurrence = 1, Exception? error = null)
    {
        _rules.Add(new Rule(operation, pathContains, occurrence, error ?? new IOException("注入的磁盘故障。")));
    }

    /// <summary>指定操作在第 <paramref name="occurrence"/> 次出现时模拟进程终止。</summary>
    public void CrashOn(string operation, string? pathContains = null, int occurrence = 1)
    {
        _rules.Add(new Rule(operation, pathContains, occurrence, new SimulatedCrashException()));
    }

    /// <summary>任意操作在第 <paramref name="operationIndex"/> 次发生时抛错（从 1 起）。</summary>
    public void FailAtOperation(int operationIndex, Exception? error = null)
    {
        _rules.Add(new Rule(null, null, operationIndex, error ?? new IOException("注入的磁盘故障。")));
    }

    public void ClearRules() => _rules.Clear();

    /// <summary>某类操作已发生的次数。</summary>
    public int CountOf(string operation, string? pathContains = null) =>
        _operations.Count(op => Matches(op, operation, pathContains));

    private static bool Matches(string recorded, string operation, string? pathContains)
    {
        var separator = recorded.IndexOf(':');
        var name = separator < 0 ? recorded : recorded[..separator];
        var path = separator < 0 ? string.Empty : recorded[(separator + 1)..];
        if (!string.Equals(name, operation, StringComparison.Ordinal)) return false;
        return pathContains is null || path.Contains(pathContains, StringComparison.OrdinalIgnoreCase);
    }

    private void Guard(string operation, string path)
    {
        _counter++;
        _operations.Add(operation + ":" + path);

        foreach (var rule in _rules)
        {
            if (rule.Operation is not null && !string.Equals(rule.Operation, operation, StringComparison.Ordinal))
                continue;
            if (rule.PathContains is not null && !path.Contains(rule.PathContains, StringComparison.OrdinalIgnoreCase))
                continue;
            if (rule.Occurrence != _counter && rule.Operation is null) continue;

            // 「第 N 次出现」按同类操作计数；无操作名的规则按全局序号计数。
            var seen = rule.Operation is null
                ? _counter
                : _operations.Count(op => Matches(op, rule.Operation, rule.PathContains));
            if (seen != rule.Occurrence) continue;

            throw rule.Error;
        }
    }

    public bool FileExists(string path)
    {
        Guard(nameof(FileExists), path);
        return _inner.FileExists(path);
    }

    public bool DirectoryExists(string path)
    {
        Guard(nameof(DirectoryExists), path);
        return _inner.DirectoryExists(path);
    }

    public void CreateDirectory(string path)
    {
        Guard(nameof(CreateDirectory), path);
        _inner.CreateDirectory(path);
    }

    public void DeleteFile(string path)
    {
        Guard(nameof(DeleteFile), path);
        _inner.DeleteFile(path);
    }

    public void DeleteDirectory(string path, bool recursive)
    {
        Guard(nameof(DeleteDirectory), path);
        _inner.DeleteDirectory(path, recursive);
    }

    public void CopyFile(string source, string destination, bool overwrite)
    {
        Guard(nameof(CopyFile), destination);
        _inner.CopyFile(source, destination, overwrite);
    }

    public void MoveFile(string source, string destination, bool overwrite)
    {
        Guard(nameof(MoveFile), destination);
        _inner.MoveFile(source, destination, overwrite);
    }

    public void MoveDirectory(string source, string destination)
    {
        Guard(nameof(MoveDirectory), destination);
        _inner.MoveDirectory(source, destination);
    }

    public Stream OpenWrite(string path)
    {
        Guard(nameof(OpenWrite), path);
        return _inner.OpenWrite(path);
    }

    public Stream OpenExclusive(string path)
    {
        Guard(nameof(OpenExclusive), path);
        return _inner.OpenExclusive(path);
    }

    public void FlushToDisk(string path)
    {
        Guard(nameof(FlushToDisk), path);
        _inner.FlushToDisk(path);
    }

    public Stream OpenLock(string path)
    {
        Guard(nameof(OpenLock), path);
        return _inner.OpenLock(path);
    }

    public long GetFileLength(string path)
    {
        Guard(nameof(GetFileLength), path);
        return _inner.GetFileLength(path);
    }

    public IReadOnlyList<string> EnumerateFiles(string path, bool recursive)
    {
        Guard(nameof(EnumerateFiles), path);
        return _inner.EnumerateFiles(path, recursive);
    }

    public IReadOnlyList<string> EnumerateDirectories(string path, bool recursive)
    {
        Guard(nameof(EnumerateDirectories), path);
        return _inner.EnumerateDirectories(path, recursive);
    }

    public string ReadAllText(string path)
    {
        Guard(nameof(ReadAllText), path);
        return _inner.ReadAllText(path);
    }

    public void WriteAllText(string path, string text)
    {
        Guard(nameof(WriteAllText), path);
        _inner.WriteAllText(path, text);
    }

    public void AppendAllText(string path, string text)
    {
        Guard(nameof(AppendAllText), path);
        _inner.AppendAllText(path, text);
    }

    private sealed record Rule(string? Operation, string? PathContains, int Occurrence, Exception Error);
}
