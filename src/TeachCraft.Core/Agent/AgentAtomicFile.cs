using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace TeachCraft.Core.Agent;

/// <summary>
/// 提供带异常清理与跨平台权限收紧的原子文件写入，确保配置与凭证持久化不留半成品或残留临时文件。
/// </summary>
internal static class AgentAtomicFile
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static string PrepareDirectoryAndTempPath(string filePath, bool restrictPermissions)
    {
        var dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
            if (restrictPermissions)
                TrySetPrivateDirectoryMode(dir);
        }

        return $"{filePath}.{Guid.NewGuid():N}.tmp";
    }

    public static void WriteAllTextAtomic(string filePath, string content, bool restrictPermissions = false)
    {
        var tempPath = PrepareDirectoryAndTempPath(filePath, restrictPermissions);
        try
        {
            File.WriteAllText(tempPath, content, Utf8NoBom);
            if (restrictPermissions)
                TrySetPrivateFileMode(tempPath);
            File.Move(tempPath, filePath, overwrite: true);
            if (restrictPermissions)
                TrySetPrivateFileMode(filePath);
        }
        finally
        {
            TryDeleteTemp(tempPath);
        }
    }

    public static async Task WriteAllTextAtomicAsync(
        string filePath,
        string content,
        bool restrictPermissions = false,
        CancellationToken cancellationToken = default)
    {
        var tempPath = PrepareDirectoryAndTempPath(filePath, restrictPermissions);
        try
        {
            await File.WriteAllTextAsync(tempPath, content, Utf8NoBom, cancellationToken).ConfigureAwait(false);
            if (restrictPermissions)
                TrySetPrivateFileMode(tempPath);
            File.Move(tempPath, filePath, overwrite: true);
            if (restrictPermissions)
                TrySetPrivateFileMode(filePath);
        }
        finally
        {
            TryDeleteTemp(tempPath);
        }
    }

    private static void TrySetPrivateDirectoryMode(string dir)
    {
        if (OperatingSystem.IsWindows())
            return;

        try
        {
            File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        catch
        {
            // 部分文件系统不支持 Unix 权限位，忽略并保持原子写入成功
        }
    }

    private static void TrySetPrivateFileMode(string path)
    {
        if (OperatingSystem.IsWindows())
            return;

        try
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch
        {
            // 部分文件系统不支持 Unix 权限位，忽略
        }
    }

    private static void TryDeleteTemp(string tempPath)
    {
        try
        {
            if (File.Exists(tempPath))
                File.Delete(tempPath);
        }
        catch
        {
            // 临时文件清理失败不应掩盖原始错误
        }
    }
}
