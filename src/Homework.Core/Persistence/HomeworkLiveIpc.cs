using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Homework.Core.Persistence;

public static class HomeworkLiveActions
{
    public const string Ping = "ping";
    public const string OpenBatch = "open_batch";
    public const string FocusPage = "focus_page";
    public const string TriggerBuiltinMatching = "trigger_builtin_matching";
    public const string TriggerBuiltinGrading = "trigger_builtin_grading";
    public const string ApplyLiveMatches = "apply_live_matches";
    public const string ApplyLiveGradings = "apply_live_gradings";
    public const string ReportLiveProgress = "report_live_progress";
    public const string PaperCraftGetState = "papercraft_get_state";
    public const string PaperCraftExecuteTool = "papercraft_execute_tool";
    public const string PaperCraftInspectPreview = "papercraft_inspect_preview";
}

/// <summary>WorkBuddy / TeachCraft.Mcp 发送给运行中知微桌面端的高保真可视化操控指令。</summary>
public sealed record HomeworkLiveRequest(
    string Action,
    Guid? BatchId = null,
    string? BatchName = null,
    Guid? PageId = null,
    string? QuestionId = null,
    Guid? TemplateId = null,
    bool BringToFront = true,
    bool AutoPairContinuation = false,
    JsonObject? Payload = null);

/// <summary>知微桌面端对 Live UI 操控指令的同步回执。</summary>
public sealed record HomeworkLiveResponse(
    bool Ok,
    string? Code = null,
    string? Message = null,
    JsonObject? Data = null);

public interface IHomeworkLiveClient
{
    Task<HomeworkLiveResponse?> TrySendAsync(HomeworkLiveRequest request, CancellationToken token);
}

public sealed class NoopHomeworkLiveClient : IHomeworkLiveClient
{
    public static NoopHomeworkLiveClient Instance { get; } = new();

    public Task<HomeworkLiveResponse?> TrySendAsync(HomeworkLiveRequest request, CancellationToken token) =>
        Task.FromResult<HomeworkLiveResponse?>(null);
}

/// <summary>本机 NamedPipe 地址解析与真实 GUI 可执行文件定位（用于无桌面窗口时按需自动拉起）。</summary>
public static class HomeworkLiveIpc
{
    private const string SourceMarkerFileName = ".teachcraft-source.txt";

    public static readonly JsonSerializerOptions WireOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNameCaseInsensitive = true,
        WriteIndented = false,
    };

    public static string ResolveDefaultPipeName()
    {
        var seed = string.Join(
            '|',
            Environment.UserDomainName,
            Environment.UserName,
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(seed));
        return "TeachCraft.Homework.Live." + Convert.ToHexString(hash[..6]).ToLowerInvariant();
    }

    public static string? ResolveSourceGuiExecutable(string? explicitOverride = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitOverride) && File.Exists(explicitOverride))
            return Path.GetFullPath(explicitOverride);

        try
        {
            var marker = Path.Combine(AppContext.BaseDirectory, SourceMarkerFileName);
            if (File.Exists(marker))
            {
                var lines = File.ReadAllLines(marker, Encoding.UTF8);
                if (lines.Length > 0)
                {
                    var candidate = lines[0].Trim();
                    if (!string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate))
                        return Path.GetFullPath(candidate);
                }
            }
        }
        catch (Exception)
        {
            // 影子标记读不到时回退到当前进程路径。
        }

        var self = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(self) && File.Exists(self))
        {
            var fileName = Path.GetFileName(self);
            if (!fileName.StartsWith("dotnet", StringComparison.OrdinalIgnoreCase))
                return Path.GetFullPath(self);
        }

        return null;
    }
}

/// <summary>
/// MCP 侧使用的本机 NamedPipe Live 控制客户端。
/// 当知微桌面窗口尚未开启且显式允许自动拉起时，自动启动知微客户端并等待管道就绪；
/// 连接失败或超时返回 null，供上层平滑降级。
/// </summary>
public sealed class NamedPipeHomeworkLiveClient : IHomeworkLiveClient
{
    private readonly string _pipeName;
    private readonly string? _appExecutablePath;
    private readonly bool _allowAutoLaunch;
    private readonly Func<string, bool> _launchApp;
    private readonly SemaphoreSlim _launchGate = new(1, 1);

    public NamedPipeHomeworkLiveClient(
        string? pipeName = null,
        string? appExecutablePath = null,
        bool allowAutoLaunch = false,
        Func<string, bool>? launchApp = null)
    {
        _pipeName = string.IsNullOrWhiteSpace(pipeName) ? HomeworkLiveIpc.ResolveDefaultPipeName() : pipeName;
        _appExecutablePath = appExecutablePath;
        _allowAutoLaunch = allowAutoLaunch;
        _launchApp = launchApp ?? DefaultLaunchGui;
    }

    public async Task<HomeworkLiveResponse?> TrySendAsync(HomeworkLiveRequest request, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(request);
        token.ThrowIfCancellationRequested();

        var connected = await TryRoundTripAsync(request, connectTimeoutMs: 450, token).ConfigureAwait(false);
        if (connected is not null)
            return connected;

        if (!_allowAutoLaunch || string.IsNullOrWhiteSpace(_appExecutablePath) || !File.Exists(_appExecutablePath))
            return null;

        var ready = await EnsureGuiLaunchedAndWaitAsync(token).ConfigureAwait(false);
        if (!ready)
            return null;

        return await TryRoundTripAsync(request, connectTimeoutMs: 1200, token).ConfigureAwait(false);
    }

    private async Task<bool> EnsureGuiLaunchedAndWaitAsync(CancellationToken token)
    {
        await _launchGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (await TryPingPipeAsync(connectTimeoutMs: 250, token).ConfigureAwait(false))
                return true;

            if (!_launchApp(_appExecutablePath!))
                return false;

            var sw = Stopwatch.StartNew();
            while (sw.Elapsed < TimeSpan.FromSeconds(8))
            {
                token.ThrowIfCancellationRequested();
                await Task.Delay(200, token).ConfigureAwait(false);
                if (await TryPingPipeAsync(connectTimeoutMs: 250, token).ConfigureAwait(false))
                    return true;
            }
            return false;
        }
        finally
        {
            _launchGate.Release();
        }
    }

    private async Task<bool> TryPingPipeAsync(int connectTimeoutMs, CancellationToken token)
    {
        var resp = await TryRoundTripAsync(
            new HomeworkLiveRequest(HomeworkLiveActions.Ping, BringToFront: false),
            connectTimeoutMs,
            token).ConfigureAwait(false);
        return resp is { Ok: true };
    }

    private async Task<HomeworkLiveResponse?> TryRoundTripAsync(
        HomeworkLiveRequest request, int connectTimeoutMs, CancellationToken token)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(
                ".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(connectTimeoutMs, token).ConfigureAwait(false);

            var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            using var writer = new StreamWriter(pipe, utf8NoBom, leaveOpen: true) { AutoFlush = false };
            using var reader = new StreamReader(pipe, utf8NoBom, detectEncodingFromByteOrderMarks: false, leaveOpen: true);

            var wire = JsonSerializer.Serialize(request, HomeworkLiveIpc.WireOptions);
            await writer.WriteLineAsync(wire.AsMemory(), token).ConfigureAwait(false);
            await writer.FlushAsync(token).ConfigureAwait(false);

            var line = await reader.ReadLineAsync(token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(line))
                return null;

            return JsonSerializer.Deserialize<HomeworkLiveResponse>(line, HomeworkLiveIpc.WireOptions);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or ObjectDisposedException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool DefaultLaunchGui(string executablePath)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = executablePath,
                UseShellExecute = true,
            });
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }
}

/// <summary>
/// 运行在知微桌面进程里的并发 NamedPipe Live 服务端：
/// 支持多路 WorkBuddy SubAgent 同时发送切页 / 实时写入指令，立即转发至 UI 处理。
/// </summary>
public sealed class NamedPipeHomeworkLiveServer : IAsyncDisposable
{
    private readonly Func<HomeworkLiveRequest, CancellationToken, Task<HomeworkLiveResponse>> _handler;
    private readonly CancellationTokenSource _cts = new();
    private Task? _acceptLoop;

    public NamedPipeHomeworkLiveServer(
        Func<HomeworkLiveRequest, CancellationToken, Task<HomeworkLiveResponse>> handler,
        string? pipeName = null)
    {
        _handler = handler ?? throw new ArgumentNullException(nameof(handler));
        PipeName = string.IsNullOrWhiteSpace(pipeName) ? HomeworkLiveIpc.ResolveDefaultPipeName() : pipeName;
    }

    public string PipeName { get; }

    public void Start()
    {
        if (_acceptLoop is not null) return;
        _acceptLoop = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = new NamedPipeServerStream(
                    PipeName,
                    PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous);

                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
                var connected = server;
                server = null;
                _ = Task.Run(() => HandleConnectionAsync(connected, ct), CancellationToken.None);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                server?.Dispose();
                break;
            }
            catch (Exception)
            {
                server?.Dispose();
                if (!ct.IsCancellationRequested)
                {
                    try { await Task.Delay(100, ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                }
            }
        }
    }

    private async Task HandleConnectionAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        using (pipe)
        {
            try
            {
                var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
                using var reader = new StreamReader(pipe, utf8NoBom, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
                using var writer = new StreamWriter(pipe, utf8NoBom, leaveOpen: true) { AutoFlush = false };

                var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                HomeworkLiveResponse response;
                if (string.IsNullOrWhiteSpace(line))
                {
                    response = new HomeworkLiveResponse(false, "empty_request", "请求内容为空。");
                }
                else
                {
                    HomeworkLiveRequest? req = null;
                    try
                    {
                        req = JsonSerializer.Deserialize<HomeworkLiveRequest>(line, HomeworkLiveIpc.WireOptions);
                    }
                    catch (JsonException)
                    {
                        req = null;
                    }

                    response = req is null
                        ? new HomeworkLiveResponse(false, "invalid_json", "请求 JSON 格式无效。")
                        : await _handler(req, ct).ConfigureAwait(false);
                }

                var wire = JsonSerializer.Serialize(response, HomeworkLiveIpc.WireOptions);
                await writer.WriteLineAsync(wire.AsMemory(), ct).ConfigureAwait(false);
                await writer.FlushAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // 正常关闭
            }
            catch (Exception)
            {
                // 单个管道连接断开不影响服务端继续监听其它并行子代理
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (!_cts.IsCancellationRequested)
            _cts.Cancel();

        if (_acceptLoop is { } loop)
        {
            try { await loop.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false); }
            catch (Exception) { }
        }
        _cts.Dispose();
    }
}
