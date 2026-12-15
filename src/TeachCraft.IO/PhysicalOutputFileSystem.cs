namespace TeachCraft.IO;

/// <summary>真实磁盘实现。</summary>
public sealed class PhysicalOutputFileSystem : IOutputFileSystem
{
    public static PhysicalOutputFileSystem Instance { get; } = new();

    public bool FileExists(string path) => File.Exists(path);

    public bool DirectoryExists(string path) => Directory.Exists(path);

    public void CreateDirectory(string path) => Directory.CreateDirectory(path);

    public void DeleteFile(string path) => File.Delete(path);

    public void DeleteDirectory(string path, bool recursive) => Directory.Delete(path, recursive);

    public void CopyFile(string source, string destination, bool overwrite) =>
        File.Copy(source, destination, overwrite);

    public void MoveFile(string source, string destination, bool overwrite) =>
        File.Move(source, destination, overwrite);

    public void MoveDirectory(string source, string destination) =>
        Directory.Move(source, destination);

    public Stream OpenWrite(string path) =>
        new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);

    public Stream OpenExclusive(string path) =>
        new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

    public void FlushToDisk(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        stream.Flush(flushToDisk: true);
    }

    public Stream OpenLock(string path) =>
        new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    public long GetFileLength(string path) => new FileInfo(path).Length;

    public IReadOnlyList<string> EnumerateFiles(string path, bool recursive) =>
        Directory.GetFiles(path, "*", recursive
            ? SearchOption.AllDirectories
            : SearchOption.TopDirectoryOnly);

    public IReadOnlyList<string> EnumerateDirectories(string path, bool recursive) =>
        Directory.GetDirectories(path, "*", recursive
            ? SearchOption.AllDirectories
            : SearchOption.TopDirectoryOnly);

    public string ReadAllText(string path) => File.ReadAllText(path);

    public void WriteAllText(string path, string text) => File.WriteAllText(path, text);

    public void AppendAllText(string path, string text) => File.AppendAllText(path, text);
}
