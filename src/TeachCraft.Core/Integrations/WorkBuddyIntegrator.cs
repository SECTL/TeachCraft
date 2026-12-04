using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32;
using TeachCraft.Shared;

namespace TeachCraft.Core.Integrations;

/// <summary>本机 WorkBuddy 客户端安装状态探测结果。</summary>
public sealed record WorkBuddyInstallProbe(
    bool IsWorkBuddyDetected,
    bool HasUrlScheme,
    string? WorkBuddyExecutablePath);

/// <summary>本机 WorkBuddy 接入现状快照（全只读探测）。</summary>
public sealed record WorkBuddyStatus(
    bool IsWorkBuddyDetected,
    bool HasUrlScheme,
    string? WorkBuddyExecutablePath,
    string ConfigRoot,
    string McpJsonPath,
    string SkillDirectory,
    string SkillPath,
    bool IsMcpConfigured,
    bool IsConfiguredCommandStale,
    string? ConfiguredCommand,
    bool IsSkillInstalled,
    string CurrentTeachCraftCommand,
    string? ConfigReadWarning = null,
    bool IsSkillOutdated = false)
{
    public bool IsFullyConfigured =>
        IsMcpConfigured && !IsConfiguredCommandStale && IsSkillInstalled && !IsSkillOutdated && string.IsNullOrEmpty(ConfigReadWarning);
}

/// <summary>写入配置或唤起 WorkBuddy 的执行结果。</summary>
public sealed record WorkBuddyOutcome(
    bool Success,
    bool Launched,
    string Message,
    WorkBuddyStatus Status);

/// <summary>唤起 WorkBuddy 窗口的抽象；走查与单元测试注入 Noop，避免弹窗。</summary>
public interface IWorkBuddyLauncher
{
    bool TryLaunch(WorkBuddyStatus status, out string? errorMessage);
}

/// <summary>仅当真实界面点击时，通过本机可执行文件或 <c>workbuddy://</c> 协议唤起 WorkBuddy。</summary>
public sealed class ShellWorkBuddyLauncher : IWorkBuddyLauncher
{
    public bool TryLaunch(WorkBuddyStatus status, out string? errorMessage)
    {
        errorMessage = null;
        if (!status.IsWorkBuddyDetected)
            return false;

        try
        {
            if (!string.IsNullOrWhiteSpace(status.WorkBuddyExecutablePath))
            {
                if (OperatingSystem.IsMacOS()
                    && status.WorkBuddyExecutablePath.EndsWith(".app", StringComparison.OrdinalIgnoreCase)
                    && Directory.Exists(status.WorkBuddyExecutablePath))
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = "open",
                        ArgumentList = { "-a", status.WorkBuddyExecutablePath },
                        UseShellExecute = false,
                    });
                    return true;
                }

                if (File.Exists(status.WorkBuddyExecutablePath))
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = status.WorkBuddyExecutablePath,
                        UseShellExecute = true,
                    });
                    return true;
                }
            }

            if (status.HasUrlScheme)
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "workbuddy://",
                    UseShellExecute = true,
                });
                return true;
            }

            return false;
        }
        catch (Exception ex)
        {
            errorMessage = ErrorText.Describe(ex, "打开 WorkBuddy");
            return false;
        }
    }
}

/// <summary>走查与测试替身：记录调用但不启动外部程序。</summary>
public sealed class NoopWorkBuddyLauncher : IWorkBuddyLauncher
{
    public int LaunchCalls { get; private set; }
    public WorkBuddyStatus? LastStatus { get; private set; }

    public bool TryLaunch(WorkBuddyStatus status, out string? errorMessage)
    {
        LaunchCalls++;
        LastStatus = status;
        errorMessage = null;
        return status.IsWorkBuddyDetected;
    }
}

/// <summary>
/// WorkBuddy 一键本机接入器（无网络请求）：
/// 1. 安全合并写入 ~/.workbuddy/mcp.json 中的 "teachcraft" MCP 服务条目（保留原有其他服务器）；
/// 2. 释放内嵌的 teachcraft-assistant/SKILL.md 到 ~/.workbuddy/skills/teachcraft-assistant/SKILL.md；
/// 3. 探测本机安装的 WorkBuddy.exe 或 workbuddy:// 协议并一键跳转。
/// </summary>
public sealed class WorkBuddyIntegrator
{
    public const string ServerKey = "teachcraft";
    public const string SkillFolderName = "teachcraft-assistant";
    public const string EmbeddedSkillResourceName = "TeachCraft.Core.teachcraft-assistant.SKILL.md";
    private const string ShadowSourceMarkerFile = ".teachcraft-source.txt";

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly string? _configRootOverride;
    private readonly string? _teachCraftCommandOverride;
    private readonly Func<WorkBuddyInstallProbe>? _detectorOverride;
    private readonly IWorkBuddyLauncher _launcher;
    private readonly string? _shadowHostRootOverride;
    private readonly bool? _useShadowHostOverride;

    public WorkBuddyIntegrator(
        string? configRootOverride = null,
        string? teachCraftCommandOverride = null,
        Func<WorkBuddyInstallProbe>? detectorOverride = null,
        IWorkBuddyLauncher? launcher = null,
        string? shadowHostRootOverride = null,
        bool? useShadowHostOverride = null)
    {
        _configRootOverride = configRootOverride;
        _teachCraftCommandOverride = teachCraftCommandOverride;
        _detectorOverride = detectorOverride;
        _launcher = launcher ?? new ShellWorkBuddyLauncher();
        _shadowHostRootOverride = shadowHostRootOverride;
        _useShadowHostOverride = useShadowHostOverride;
    }

    public static string ResolveDefaultConfigRoot()
    {
        var userHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(userHome))
            userHome = AppContext.BaseDirectory;
        return Path.Combine(userHome, ".workbuddy");
    }

    public static string ResolveDefaultMcpHostRoot()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localAppData))
            localAppData = ResolveDefaultConfigRoot();
        return Path.Combine(localAppData, "TeachCraft", "WorkBuddyMcpHost");
    }

    public static string ResolveDefaultTeachCraftCommand()
    {
        var processPath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(processPath))
        {
            var fileName = Path.GetFileNameWithoutExtension(processPath);
            if (!string.Equals(fileName, "dotnet", StringComparison.OrdinalIgnoreCase)
                && !fileName.StartsWith("testhost", StringComparison.OrdinalIgnoreCase))
            {
                return processPath;
            }
        }

        var candidateName = OperatingSystem.IsWindows() ? "TeachCraft.exe" : "TeachCraft";
        var sideBySide = Path.Combine(AppContext.BaseDirectory, candidateName);
        if (File.Exists(sideBySide))
            return sideBySide;

        return !string.IsNullOrWhiteSpace(processPath) ? processPath : sideBySide;
    }

    public static WorkBuddyInstallProbe DetectLocalWorkBuddy()
    {
        if (OperatingSystem.IsWindows())
            return DetectWindowsWorkBuddy();

        if (OperatingSystem.IsMacOS())
        {
            var userHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var candidates = new[]
            {
                "/Applications/WorkBuddy.app",
                string.IsNullOrWhiteSpace(userHome) ? "" : Path.Combine(userHome, "Applications", "WorkBuddy.app"),
            };
            foreach (var app in candidates)
            {
                if (!string.IsNullOrWhiteSpace(app) && Directory.Exists(app))
                    return new WorkBuddyInstallProbe(true, false, app);
            }
        }

        return new WorkBuddyInstallProbe(false, false, null);
    }

    public WorkBuddyStatus InspectStatus()
    {
        var configRoot = string.IsNullOrWhiteSpace(_configRootOverride)
            ? ResolveDefaultConfigRoot()
            : Path.GetFullPath(_configRootOverride);
        var mcpJsonPath = Path.Combine(configRoot, "mcp.json");
        var skillDirectory = Path.Combine(configRoot, "skills", SkillFolderName);
        var skillPath = Path.Combine(skillDirectory, "SKILL.md");
        var sourceCommand = ResolveSourceCommand();
        var shadowHostRoot = ResolveShadowHostRoot();
        var useShadow = ShouldUseShadowHost(sourceCommand, shadowHostRoot);
        var sourceStamp = useShadow ? ComputeSourceStamp(sourceCommand) : string.Empty;
        var command = useShadow
            ? ResolveShadowHostExePath(shadowHostRoot, sourceCommand, sourceStamp)
            : sourceCommand;

        var probe = _detectorOverride is not null ? _detectorOverride() : DetectLocalWorkBuddy();

        var isMcpConfigured = false;
        var isCommandStale = false;
        string? configuredCommand = null;
        string? warning = null;

        if (File.Exists(mcpJsonPath))
        {
            var readResult = TryReadMcpRoot(mcpJsonPath);
            if (readResult.ErrorMessage is not null)
            {
                warning = readResult.ErrorMessage;
            }
            else if (readResult.Root?["mcpServers"] is JsonObject servers
                && servers[ServerKey] is JsonObject serverObj)
            {
                configuredCommand = serverObj["command"] is JsonValue cmdVal
                    && cmdVal.TryGetValue<string>(out var cmdText)
                    ? cmdText
                    : null;
                if (!string.IsNullOrWhiteSpace(configuredCommand))
                {
                    isMcpConfigured = true;
                    var hasArg = HasExpectedMcpArg(serverObj["args"] as JsonArray);
                    isCommandStale = !hasArg || (useShadow
                        ? !IsShadowCommandCurrent(configuredCommand, shadowHostRoot, sourceCommand, sourceStamp)
                        : !string.Equals(
                            NormalizePathForCompare(configuredCommand),
                            NormalizePathForCompare(command),
                            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
                }
            }
        }

        var isSkillInstalled = false;
        var isSkillOutdated = false;
        try
        {
            if (File.Exists(skillPath))
            {
                var diskSkill = File.ReadAllText(skillPath, Encoding.UTF8);
                isSkillInstalled = !string.IsNullOrWhiteSpace(diskSkill);
                if (isSkillInstalled)
                {
                    var expectedSkill = ReadEmbeddedSkillMarkdown();
                    isSkillOutdated = !string.Equals(
                        diskSkill.Replace("\r\n", "\n"),
                        expectedSkill.Replace("\r\n", "\n"),
                        StringComparison.Ordinal);
                }
            }
        }
        catch (Exception ex)
        {
            warning ??= ErrorText.Describe(ex, "读取 WorkBuddy 技能文件");
        }

        return new WorkBuddyStatus(
            IsWorkBuddyDetected: probe.IsWorkBuddyDetected,
            HasUrlScheme: probe.HasUrlScheme,
            WorkBuddyExecutablePath: probe.WorkBuddyExecutablePath,
            ConfigRoot: configRoot,
            McpJsonPath: mcpJsonPath,
            SkillDirectory: skillDirectory,
            SkillPath: skillPath,
            IsMcpConfigured: isMcpConfigured,
            IsConfiguredCommandStale: isCommandStale,
            ConfiguredCommand: configuredCommand,
            IsSkillInstalled: isSkillInstalled,
            CurrentTeachCraftCommand: command,
            ConfigReadWarning: warning,
            IsSkillOutdated: isSkillOutdated);
    }

    public string BuildMcpSnippetJson()
    {
        var sourceCommand = ResolveSourceCommand();
        var shadowHostRoot = ResolveShadowHostRoot();
        var command = ShouldUseShadowHost(sourceCommand, shadowHostRoot)
            ? ResolveShadowHostExePath(shadowHostRoot, sourceCommand, ComputeSourceStamp(sourceCommand))
            : sourceCommand;

        var snippet = new JsonObject
        {
            ["mcpServers"] = new JsonObject
            {
                [ServerKey] = BuildServerEntry(command),
            },
        };
        return snippet.ToJsonString(WriteOptions);
    }

    public static string ReadEmbeddedSkillMarkdown()
    {
        var assembly = typeof(WorkBuddyIntegrator).Assembly;
        using var stream = assembly.GetManifestResourceStream(EmbeddedSkillResourceName);
        if (stream is null)
            throw new InvalidOperationException($"未找到内嵌资源 {EmbeddedSkillResourceName}。");
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    public WorkBuddyOutcome Install()
    {
        var before = InspectStatus();

        try
        {
            Directory.CreateDirectory(before.ConfigRoot);
            Directory.CreateDirectory(before.SkillDirectory);

            JsonObject root;
            if (File.Exists(before.McpJsonPath))
            {
                var readResult = TryReadMcpRoot(before.McpJsonPath);
                if (readResult.ErrorMessage is not null || readResult.Root is null)
                {
                    return new WorkBuddyOutcome(
                        false,
                        false,
                        readResult.ErrorMessage ?? "现有的 WorkBuddy mcp.json 格式无效，未自动覆盖。",
                        before);
                }

                root = readResult.Root;
            }
            else
            {
                root = new JsonObject();
            }

            if (root["mcpServers"] is null)
            {
                root["mcpServers"] = new JsonObject();
            }
            else if (root["mcpServers"] is not JsonObject)
            {
                return new WorkBuddyOutcome(
                    false,
                    false,
                    "现有的 WorkBuddy mcp.json 中 mcpServers 字段结构异常，为免误改已有配置，已中止写入。",
                    before);
            }

            var sourceCommand = ResolveSourceCommand();
            var shadowHostRoot = ResolveShadowHostRoot();
            var targetCommand = ShouldUseShadowHost(sourceCommand, shadowHostRoot)
                ? StageShadowHost(sourceCommand, shadowHostRoot, ComputeSourceStamp(sourceCommand))
                : before.CurrentTeachCraftCommand;

            var servers = (JsonObject)root["mcpServers"]!;
            servers[ServerKey] = BuildServerEntry(targetCommand);

            WriteTextAtomically(before.McpJsonPath, root.ToJsonString(WriteOptions));

            var skillMarkdown = ReadEmbeddedSkillMarkdown();
            WriteTextAtomically(before.SkillPath, skillMarkdown);

            var after = InspectStatus();
            return new WorkBuddyOutcome(
                true,
                false,
                $"已写入本机 WorkBuddy 配置与教学助手技能：{after.ConfigRoot}",
                after);
        }
        catch (Exception ex)
        {
            return new WorkBuddyOutcome(false, false, ErrorText.Describe(ex, "写入 WorkBuddy 配置"), InspectStatus());
        }
    }

    public WorkBuddyOutcome InstallAndLaunch()
    {
        var installResult = Install();
        if (!installResult.Success)
            return installResult;

        if (!installResult.Status.IsWorkBuddyDetected)
        {
            return new WorkBuddyOutcome(
                true,
                false,
                "已为你配置好本机 WorkBuddy 连接（MCP 与教学助手技能）。这台电脑暂未检测到已安装的 WorkBuddy，装好 WorkBuddy 后打开即可直接使用。",
                installResult.Status);
        }

        if (_launcher.TryLaunch(installResult.Status, out var launchError))
        {
            return new WorkBuddyOutcome(
                true,
                true,
                "已写入配置并正在打开 WorkBuddy，若 WorkBuddy 已打开可刷新/查看 MCP 与技能列表。",
                installResult.Status);
        }

        return new WorkBuddyOutcome(
            true,
            false,
            string.IsNullOrWhiteSpace(launchError)
                ? "已写入配置，但未能自动唤起 WorkBuddy，请手动打开 WorkBuddy 客户端。"
                : $"已写入配置，但唤起 WorkBuddy 失败：{launchError}",
            installResult.Status);
    }

    public WorkBuddyOutcome LaunchOnly()
    {
        var status = InspectStatus();
        if (!status.IsWorkBuddyDetected)
        {
            return new WorkBuddyOutcome(
                false,
                false,
                "未在这台电脑上检测到 WorkBuddy 安装程序或启动协议；若你刚刚安装，可重启一次客户端后再试。",
                status);
        }

        if (_launcher.TryLaunch(status, out var error))
        {
            return new WorkBuddyOutcome(true, true, "正在打开 WorkBuddy…", status);
        }

        return new WorkBuddyOutcome(
            false,
            false,
            error ?? "未能打开 WorkBuddy，请手动启动客户端。",
            status);
    }

    public WorkBuddyOutcome Remove()
    {
        var before = InspectStatus();
        try
        {
            if (File.Exists(before.McpJsonPath))
            {
                var readResult = TryReadMcpRoot(before.McpJsonPath);
                if (readResult.ErrorMessage is not null || readResult.Root is null)
                {
                    return new WorkBuddyOutcome(
                        false,
                        false,
                        "现有的 WorkBuddy mcp.json 格式异常，未自动修改，避免误伤你的其他 MCP 服务。",
                        before);
                }

                if (readResult.Root["mcpServers"] is JsonObject servers && servers.Remove(ServerKey))
                {
                    WriteTextAtomically(before.McpJsonPath, readResult.Root.ToJsonString(WriteOptions));
                }
            }

            if (File.Exists(before.SkillPath))
                File.Delete(before.SkillPath);

            if (Directory.Exists(before.SkillDirectory)
                && !Directory.EnumerateFileSystemEntries(before.SkillDirectory).Any())
            {
                Directory.Delete(before.SkillDirectory);
            }

            var after = InspectStatus();
            return new WorkBuddyOutcome(true, false, "已从本机 WorkBuddy 移除知微 MCP 服务与教学助手技能。", after);
        }
        catch (Exception ex)
        {
            return new WorkBuddyOutcome(false, false, ErrorText.Describe(ex, "移除 WorkBuddy 接入"), InspectStatus());
        }
    }

    private string ResolveSourceCommand() =>
        string.IsNullOrWhiteSpace(_teachCraftCommandOverride)
            ? ResolveDefaultTeachCraftCommand()
            : _teachCraftCommandOverride;

    private string ResolveShadowHostRoot() =>
        string.IsNullOrWhiteSpace(_shadowHostRootOverride)
            ? ResolveDefaultMcpHostRoot()
            : Path.GetFullPath(_shadowHostRootOverride);

    private bool ShouldUseShadowHost(string sourceCommand, string shadowHostRoot)
    {
        var enabled = _useShadowHostOverride
            ?? (string.IsNullOrWhiteSpace(_teachCraftCommandOverride) && OperatingSystem.IsWindows());
        if (!enabled)
            return false;

        if (string.IsNullOrWhiteSpace(sourceCommand) || !File.Exists(sourceCommand))
            return false;

        // 如果知微本身就已经运行在隔离 MCP 宿主目录中，不再二次套娃复制。
        return !IsPathUnderDirectory(sourceCommand, shadowHostRoot);
    }

    private static string ResolveShadowHostExePath(string shadowHostRoot, string sourceCommand, string stamp)
    {
        var exeName = Path.GetFileName(sourceCommand);
        return Path.Combine(shadowHostRoot, $"host-{stamp}", exeName);
    }

    private static string ComputeSourceStamp(string sourceCommand)
    {
        var sourceDir = Path.GetDirectoryName(sourceCommand) ?? AppContext.BaseDirectory;
        var probeNames = new[]
        {
            Path.GetFileName(sourceCommand),
            "TeachCraft.dll",
            "TeachCraft.Mcp.dll",
            "TeachCraft.Core.dll",
            "Homework.Core.dll",
        };

        var sb = new StringBuilder();
        foreach (var name in probeNames)
        {
            if (string.IsNullOrEmpty(name)) continue;
            var filePath = Path.Combine(sourceDir, name);
            if (!File.Exists(filePath)) continue;
            var info = new FileInfo(filePath);
            sb.Append(name.ToLowerInvariant())
              .Append(':')
              .Append(info.Length)
              .Append(':')
              .Append(info.LastWriteTimeUtc.Ticks)
              .Append('|');
        }

        if (sb.Length == 0)
            sb.Append(NormalizePathForCompare(sourceCommand));

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(hash[..6]).ToLowerInvariant();
    }

    private static bool IsShadowCommandCurrent(
        string configuredCommand, string shadowHostRoot, string sourceCommand, string expectedStamp)
    {
        var normalizedConfigured = NormalizePathForCompare(configuredCommand);
        if (!IsPathUnderDirectory(normalizedConfigured, shadowHostRoot) || !File.Exists(normalizedConfigured))
            return false;

        var hostDir = Path.GetDirectoryName(normalizedConfigured);
        if (string.IsNullOrEmpty(hostDir))
            return false;

        return HasMatchingShadowMarker(hostDir, sourceCommand, expectedStamp);
    }

    private static bool HasMatchingShadowMarker(string hostDir, string sourceCommand, string expectedStamp)
    {
        var markerPath = Path.Combine(hostDir, ShadowSourceMarkerFile);
        if (!File.Exists(markerPath))
            return false;

        try
        {
            var lines = File.ReadAllLines(markerPath, Encoding.UTF8);
            if (lines.Length < 2)
                return false;

            var pathMatches = string.Equals(
                lines[0].Trim(),
                NormalizePathForCompare(sourceCommand),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
            return pathMatches && string.Equals(lines[1].Trim(), expectedStamp, StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 把当前运行目录的可执行文件与本机所需依赖复制到独立隔离目录（<c>%LOCALAPPDATA%\TeachCraft\WorkBuddyMcpHost</c>），
    /// 避免 WorkBuddy 常驻拉起 <c>TeachCraft.exe --mcp</c> 后锁定 Visual Studio Debug/Release 编译输出或安装目录。
    /// </summary>
    private static string StageShadowHost(string sourceCommand, string shadowHostRoot, string stamp)
    {
        var sourceDir = Path.GetDirectoryName(sourceCommand)
            ?? throw new InvalidOperationException("无法确定当前知微可执行文件所在目录。");
        var normalizedSource = NormalizePathForCompare(sourceCommand);
        var targetDirName = $"host-{stamp}";
        var targetDir = Path.Combine(shadowHostRoot, targetDirName);
        var exeName = Path.GetFileName(sourceCommand);
        var targetExe = Path.Combine(targetDir, exeName);

        Directory.CreateDirectory(shadowHostRoot);

        if (File.Exists(targetExe) && HasMatchingShadowMarker(targetDir, normalizedSource, stamp))
        {
            CleanupStaleShadowHosts(shadowHostRoot, targetDirName);
            return targetExe;
        }

        var stageDir = Path.Combine(shadowHostRoot, $".stage-{stamp}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stageDir);
        try
        {
            CopyMinimalMcpRuntime(sourceDir, stageDir);
            File.WriteAllText(
                Path.Combine(stageDir, ShadowSourceMarkerFile),
                $"{normalizedSource}\n{stamp}\n",
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            if (Directory.Exists(targetDir))
            {
                if (!File.Exists(targetExe) || !HasMatchingShadowMarker(targetDir, normalizedSource, stamp))
                {
                    try
                    {
                        Directory.Delete(targetDir, recursive: true);
                        Directory.Move(stageDir, targetDir);
                    }
                    catch
                    {
                        // 若同印记副本仍被占用，改用唯一子目录以免冲突。
                        var uniqueDirName = $"{targetDirName}-{Guid.NewGuid().ToString("N")[..8]}";
                        targetDirName = uniqueDirName;
                        targetDir = Path.Combine(shadowHostRoot, uniqueDirName);
                        targetExe = Path.Combine(targetDir, exeName);
                        Directory.Move(stageDir, targetDir);
                    }
                }
            }
            else
            {
                Directory.Move(stageDir, targetDir);
            }
        }
        finally
        {
            try
            {
                if (Directory.Exists(stageDir))
                    Directory.Delete(stageDir, recursive: true);
            }
            catch { }
        }

        CleanupStaleShadowHosts(shadowHostRoot, targetDirName);
        return targetExe;
    }

    private static void CopyMinimalMcpRuntime(string sourceDir, string destDir)
    {
        foreach (var file in Directory.EnumerateFiles(sourceDir, "*", SearchOption.TopDirectoryOnly))
        {
            var fileName = Path.GetFileName(file);
            if (fileName.Equals(ShadowSourceMarkerFile, StringComparison.OrdinalIgnoreCase))
                continue;
            File.Copy(file, Path.Combine(destDir, fileName), overwrite: true);
        }

        foreach (var dir in Directory.EnumerateDirectories(sourceDir, "*", SearchOption.TopDirectoryOnly))
        {
            var dirName = Path.GetFileName(dir);
            if (string.Equals(dirName, "runtimes", StringComparison.OrdinalIgnoreCase))
            {
                var destRuntimes = Path.Combine(destDir, "runtimes");
                foreach (var ridDir in Directory.EnumerateDirectories(dir, "*", SearchOption.TopDirectoryOnly))
                {
                    var rid = Path.GetFileName(ridDir);
                    if (!IsCompatibleRuntimeFolderName(rid))
                        continue;
                    Directory.CreateDirectory(destRuntimes);
                    CopyDirectoryRecursive(ridDir, Path.Combine(destRuntimes, rid));
                }
                continue;
            }

            CopyDirectoryRecursive(dir, Path.Combine(destDir, dirName));
        }
    }

    private static void CopyDirectoryRecursive(string sourceDir, string destDir)
    {
        Directory.CreateDirectory(destDir);
        foreach (var file in Directory.EnumerateFiles(sourceDir, "*", SearchOption.TopDirectoryOnly))
            File.Copy(file, Path.Combine(destDir, Path.GetFileName(file)), overwrite: true);

        foreach (var subDir in Directory.EnumerateDirectories(sourceDir, "*", SearchOption.TopDirectoryOnly))
            CopyDirectoryRecursive(subDir, Path.Combine(destDir, Path.GetFileName(subDir)));
    }

    private static bool IsCompatibleRuntimeFolderName(string rid)
    {
        if (OperatingSystem.IsWindows())
        {
            if (string.Equals(rid, "win", StringComparison.OrdinalIgnoreCase))
                return true;
            var archRid = RuntimeInformation.ProcessArchitecture switch
            {
                Architecture.Arm64 => "win-arm64",
                Architecture.X86 => "win-x86",
                _ => "win-x64",
            };
            return string.Equals(rid, archRid, StringComparison.OrdinalIgnoreCase);
        }

        if (OperatingSystem.IsMacOS())
        {
            if (string.Equals(rid, "osx", StringComparison.OrdinalIgnoreCase))
                return true;
            var archRid = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "osx-arm64" : "osx-x64";
            return string.Equals(rid, archRid, StringComparison.OrdinalIgnoreCase);
        }

        if (string.Equals(rid, "linux", StringComparison.OrdinalIgnoreCase)
            || string.Equals(rid, "unix", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var linuxArch = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "linux-arm64" : "linux-x64";
        return string.Equals(rid, linuxArch, StringComparison.OrdinalIgnoreCase);
    }

    private static void CleanupStaleShadowHosts(string shadowHostRoot, string keepDirName)
    {
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(shadowHostRoot))
            {
                var name = Path.GetFileName(dir);
                if (string.Equals(name, keepDirName, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!name.StartsWith("host-", StringComparison.OrdinalIgnoreCase)
                    && !name.StartsWith(".stage-", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                try { Directory.Delete(dir, recursive: true); }
                catch { /* 旧副本若仍被运行中的 WorkBuddy 占用，留待下次清理。 */ }
            }
        }
        catch { }
    }

    private static bool IsPathUnderDirectory(string candidatePath, string directoryPath)
    {
        var fullCandidate = NormalizePathForCompare(candidatePath);
        var fullDir = NormalizePathForCompare(directoryPath)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        return fullCandidate.StartsWith(
            fullDir,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    private static JsonObject BuildServerEntry(string command) => new()
    {
        ["command"] = command,
        ["args"] = new JsonArray("--mcp"),
    };

    private static bool HasExpectedMcpArg(JsonArray? args)
    {
        if (args is null) return false;
        foreach (var item in args)
        {
            if (item is JsonValue argVal && argVal.TryGetValue<string>(out var argText)
                && string.Equals(argText, "--mcp", StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static string NormalizePathForCompare(string path)
    {
        try
        {
            return Path.GetFullPath(path.Trim().Trim('"'));
        }
        catch
        {
            return path.Trim();
        }
    }

    private static (JsonObject? Root, string? ErrorMessage) TryReadMcpRoot(string mcpJsonPath)
    {
        try
        {
            var raw = File.ReadAllText(mcpJsonPath, Encoding.UTF8);
            if (string.IsNullOrWhiteSpace(raw))
                return (new JsonObject(), null);

            var parsed = JsonNode.Parse(raw);
            if (parsed is not JsonObject obj)
            {
                return (null, "现有的 WorkBuddy mcp.json 根节点不是 JSON 对象，为保护现有配置，未自动修改。");
            }
            return (obj, null);
        }
        catch (JsonException)
        {
            return (null, "现有的 WorkBuddy mcp.json 存在语法错误，为避免丢失你原来的配置，未自动覆盖。请先检查该文件。");
        }
        catch (Exception ex)
        {
            return (null, ErrorText.Describe(ex, "读取 WorkBuddy 配置文件"));
        }
    }

    private static void WriteTextAtomically(string path, string content)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        var tempPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(tempPath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tempPath, path, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath)) File.Delete(tempPath);
            }
            catch (Exception) { }
        }
    }

    [SupportedOSPlatform("windows")]
    private static WorkBuddyInstallProbe DetectWindowsWorkBuddy()
    {
        var exeCandidates = new List<string>();

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            exeCandidates.Add(Path.Combine(localAppData, "Programs", "WorkBuddy", "WorkBuddy.exe"));
            exeCandidates.Add(Path.Combine(localAppData, "WorkBuddy", "WorkBuddy.exe"));
        }

        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (!string.IsNullOrWhiteSpace(programFiles))
            exeCandidates.Add(Path.Combine(programFiles, "WorkBuddy", "WorkBuddy.exe"));

        var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        if (!string.IsNullOrWhiteSpace(programFilesX86))
            exeCandidates.Add(Path.Combine(programFilesX86, "WorkBuddy", "WorkBuddy.exe"));

        string? foundExe = null;
        foreach (var candidate in exeCandidates)
        {
            if (File.Exists(candidate))
            {
                foundExe = candidate;
                break;
            }
        }

        var (hasUrlScheme, schemeExe) = ProbeWindowsWorkBuddyUrlScheme();
        foundExe ??= schemeExe;

        return new WorkBuddyInstallProbe(
            IsWorkBuddyDetected: foundExe is not null || hasUrlScheme,
            HasUrlScheme: hasUrlScheme,
            WorkBuddyExecutablePath: foundExe);
    }

    [SupportedOSPlatform("windows")]
    private static (bool HasScheme, string? ExePath) ProbeWindowsWorkBuddyUrlScheme()
    {
        foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
        {
            foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                try
                {
                    using var root = RegistryKey.OpenBaseKey(hive, view);
                    using var schemeKey = root.OpenSubKey(@"Software\Classes\workbuddy");
                    if (schemeKey is null) continue;

                    using var commandKey = schemeKey.OpenSubKey(@"shell\open\command");
                    var command = commandKey?.GetValue(null) as string;
                    var extractedExe = TryExtractExistingExeFromCommand(command);
                    return (true, extractedExe);
                }
                catch (Exception)
                {
                    // 注册表访问受限或视图不存在时静默继续。
                }
            }
        }

        return (false, null);
    }

    private static string? TryExtractExistingExeFromCommand(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return null;
        var trimmed = command.Trim();
        string candidate;
        if (trimmed.StartsWith('"'))
        {
            var endQuote = trimmed.IndexOf('"', 1);
            if (endQuote <= 1) return null;
            candidate = trimmed[1..endQuote];
        }
        else
        {
            var firstSpace = trimmed.IndexOf(' ');
            candidate = firstSpace > 0 ? trimmed[..firstSpace] : trimmed;
        }

        return File.Exists(candidate) ? candidate : null;
    }
}
