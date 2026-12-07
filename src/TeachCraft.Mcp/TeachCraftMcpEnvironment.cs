using System.Reflection;
using Homework.Core.Persistence;

namespace TeachCraft.Mcp;

/// <summary>
/// MCP 服务运行的本机目录环境与版本信息；默认对应 %LOCALAPPDATA%\TeachCraft\Homework，
/// 单元测试与集成测试可通过参数覆写路径以实现隔离。
/// </summary>
public sealed record TeachCraftMcpEnvironment(
    string? BatchesDirectory = null,
    string? TemplatesDirectory = null,
    string? ScanPreferencesPath = null,
    IHomeworkLiveClient? LiveClient = null)
{
    public IHomeworkLiveClient ResolveLiveClient() => LiveClient ?? NoopHomeworkLiveClient.Instance;

    public static TeachCraftMcpEnvironment ParseArgs(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        string? batchesDir = null;
        string? templatesDir = null;
        string? scanPrefs = null;
        string? pipeName = null;
        var allowAutoLaunch = true;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (TryReadValue(args, ref i, arg, "--batches-dir", out var b)) batchesDir = b;
            else if (TryReadValue(args, ref i, arg, "--templates-dir", out var t)) templatesDir = t;
            else if (TryReadValue(args, ref i, arg, "--scan-prefs", out var s)) scanPrefs = s;
            else if (TryReadValue(args, ref i, arg, "--live-pipe", out var p)) pipeName = p;
            else if (string.Equals(arg, "--no-live-launch", StringComparison.OrdinalIgnoreCase)) allowAutoLaunch = false;
        }

        var isIsolatedSandbox = !string.IsNullOrWhiteSpace(batchesDir) && string.IsNullOrWhiteSpace(pipeName);
        IHomeworkLiveClient liveClient = isIsolatedSandbox
            ? NoopHomeworkLiveClient.Instance
            : new NamedPipeHomeworkLiveClient(
                pipeName: pipeName,
                appExecutablePath: HomeworkLiveIpc.ResolveSourceGuiExecutable(),
                allowAutoLaunch: allowAutoLaunch);
        return new TeachCraftMcpEnvironment(batchesDir, templatesDir, scanPrefs, liveClient);
    }

    public static string ServerVersion
    {
        get
        {
            var ver = typeof(TeachCraftMcpEnvironment).Assembly.GetName().Version;
            return ver is null ? "1.0.0" : $"{ver.Major}.{ver.Minor}.{Math.Max(0, ver.Build)}";
        }
    }

    private static bool TryReadValue(string[] args, ref int index, string arg, string flag, out string? value)
    {
        var prefix = flag + "=";
        if (arg.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            value = arg[prefix.Length..];
            return true;
        }

        if (string.Equals(arg, flag, StringComparison.OrdinalIgnoreCase) && index + 1 < args.Length)
        {
            value = args[++index];
            return true;
        }

        value = null;
        return false;
    }
}
