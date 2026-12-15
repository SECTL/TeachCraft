namespace TeachCraft.IO;

/// <summary>
/// 事务层用到的全部文件操作。生产走 <see cref="PhysicalOutputFileSystem"/>，
/// 测试与故障演练走 <see cref="FaultInjectingOutputFileSystem"/>。
/// 事务层内部**只**通过它碰磁盘，这样「哪一步失败」才能被精确注入。
/// </summary>
public interface IOutputFileSystem
{
    bool FileExists(string path);

    bool DirectoryExists(string path);

    void CreateDirectory(string path);

    void DeleteFile(string path);

    void DeleteDirectory(string path, bool recursive);

    void CopyFile(string source, string destination, bool overwrite);

    /// <summary>同卷重命名；<paramref name="overwrite"/> 为真时原子替换已有目标。</summary>
    void MoveFile(string source, string destination, bool overwrite);

    /// <summary>目录重命名；目标必须不存在。</summary>
    void MoveDirectory(string source, string destination);

    /// <summary>新建或截断后顺序写入。</summary>
    Stream OpenWrite(string path);

    /// <summary>独占打开（读写、不共享）：既用于提交前验证没人还握着暂存文件，也用于刷新到磁盘。</summary>
    Stream OpenExclusive(string path);

    /// <summary>独占打开并刷新到磁盘。文件被别的句柄占用时抛 <see cref="IOException"/>。</summary>
    void FlushToDisk(string path);

    /// <summary>打开事务锁；目标已有句柄时抛 <see cref="IOException"/>。</summary>
    Stream OpenLock(string path);

    long GetFileLength(string path);

    IReadOnlyList<string> EnumerateFiles(string path, bool recursive);

    IReadOnlyList<string> EnumerateDirectories(string path, bool recursive);

    string ReadAllText(string path);

    void WriteAllText(string path, string text);

    void AppendAllText(string path, string text);
}
