using TeachCraft.IO;

namespace MeetRoster.Core.Export;

/// <summary>
/// 事务层文件系统的「重试」外壳：Windows 的实时扫描 / 索引服务会短暂锁住刚写完或刚改名的文件，
/// 事务层的备份与替换因此偶发 IOException。这里只给**会碰成品与暂存文件**的操作加重试
/// （与 <see cref="FileRetry"/> 同一套退避）；锁文件（<see cref="OpenLock"/>）不重试——
/// 它失败表示「另一个写入者正在导出」，必须立刻报出去。
/// </summary>
internal sealed class RetryingOutputFileSystem : IOutputFileSystem
{
    public static RetryingOutputFileSystem Instance { get; } = new();

    private readonly IOutputFileSystem _inner = PhysicalOutputFileSystem.Instance;

    public bool FileExists(string path) => _inner.FileExists(path);

    public bool DirectoryExists(string path) => _inner.DirectoryExists(path);

    public void CreateDirectory(string path) => FileRetry.Run(() => _inner.CreateDirectory(path));

    public void DeleteFile(string path) => FileRetry.Run(() => _inner.DeleteFile(path));

    public void DeleteDirectory(string path, bool recursive) =>
        FileRetry.Run(() => _inner.DeleteDirectory(path, recursive));

    public void CopyFile(string source, string destination, bool overwrite) =>
        FileRetry.Run(() => _inner.CopyFile(source, destination, overwrite));

    public void MoveFile(string source, string destination, bool overwrite) =>
        FileRetry.Run(() => _inner.MoveFile(source, destination, overwrite));

    public void MoveDirectory(string source, string destination) =>
        FileRetry.Run(() => _inner.MoveDirectory(source, destination));

    public Stream OpenWrite(string path) => _inner.OpenWrite(path);

    public Stream OpenExclusive(string path) => Retry(() => _inner.OpenExclusive(path));

    public void FlushToDisk(string path) => FileRetry.Run(() => _inner.FlushToDisk(path));

    public Stream OpenLock(string path) => _inner.OpenLock(path);

    public long GetFileLength(string path) => _inner.GetFileLength(path);

    public IReadOnlyList<string> EnumerateFiles(string path, bool recursive) =>
        _inner.EnumerateFiles(path, recursive);

    public IReadOnlyList<string> EnumerateDirectories(string path, bool recursive) =>
        _inner.EnumerateDirectories(path, recursive);

    public string ReadAllText(string path) => _inner.ReadAllText(path);

    public void WriteAllText(string path, string text) => _inner.WriteAllText(path, text);

    public void AppendAllText(string path, string text) => _inner.AppendAllText(path, text);

    private static T Retry<T>(Func<T> action)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return action();
            }
            catch (IOException) when (attempt < 8)
            {
                Thread.Sleep(150 * attempt);
            }
        }
    }
}
