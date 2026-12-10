using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using TeachCraft.Shared;

namespace TeachCraft.Mcp;

public sealed record McpToolDefinition(
    string Name,
    string Description,
    JsonObject InputSchema,
    Func<JsonObject, CancellationToken, Task<McpToolCallResult>> Handler);

public sealed record McpImageContent(string MimeType, string Base64Data);

public sealed record McpToolCallResult(
    string Text,
    bool IsError = false,
    IReadOnlyList<McpImageContent>? Images = null)
{
    public static McpToolCallResult Ok(string text) => new(text, IsError: false);
    public static McpToolCallResult Json(object payload) =>
        new(JsonSerializer.Serialize(payload, McpStdioServer.PrettyOptions), IsError: false);
    public static McpToolCallResult JsonWithImages(object payload, IReadOnlyList<McpImageContent> images) =>
        new(JsonSerializer.Serialize(payload, McpStdioServer.PrettyOptions), IsError: false, images);
    public static McpToolCallResult Fail(string message) => new(message, IsError: true);
}

/// <summary>
/// 标准 MCP（Model Context Protocol）JSON-RPC 2.0 换行分帧 Stdio 服务端。
/// 面向 WorkBuddy / 各类本地桌面智能体宿主：无任何额外网络监听器，生命周期随 Stdio EOF 结束。
/// </summary>
public sealed class McpStdioServer
{
    private static readonly string[] SupportedProtocols = ["2025-03-26", "2024-11-05", "2024-10-07"];

    internal static readonly JsonSerializerOptions WireOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false,
    };

    internal static readonly JsonSerializerOptions PrettyOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true,
    };

    private readonly Dictionary<string, McpToolDefinition> _tools;
    private readonly string _serverName;
    private readonly string _serverVersion;
    private readonly string _instructions;

    public McpStdioServer(
        IEnumerable<McpToolDefinition> tools,
        string serverName = "teachcraft-workbuddy",
        string? serverVersion = null,
        string? instructions = null)
    {
        ArgumentNullException.ThrowIfNull(tools);
        _tools = tools.ToDictionary(t => t.Name, StringComparer.Ordinal);
        _serverName = serverName;
        _serverVersion = string.IsNullOrWhiteSpace(serverVersion)
            ? TeachCraftMcpEnvironment.ServerVersion
            : serverVersion;
        _instructions = instructions ?? "知微 · TeachCraft 本地 MCP 工具集：可直接在运行中的知微、辑册与成卷（PaperCraft）窗口内进行可视化联动，支持内存内联取图（禁止复制图像到临时目录）与软件画布逐页联动写入撤销栈。成卷试卷与答题卡排版请使用 papercraft_get_paper / papercraft_import_paper / papercraft_edit_questions / papercraft_update_settings / papercraft_inspect_preview / papercraft_export_or_sync 直接操控运行中的成卷窗口（所有变更自动进入撤销栈，改完可用 papercraft_inspect_preview 内存看图核验）。重要协同与并发策略：收到姓名匹配或 AI 批改任务时，必须优先调用 homework_visual_ai_match / homework_visual_ai_grade 拉起或聚焦知微辑册窗口；若软件已配置接口将直接在软件界面内置执行；若需使用 WorkBuddy 自身视觉能力，禁止用 homework_prepare_page_crops 复制文件到临时目录，必须改用 homework_inspect_live_page 在内存中返回图像并同步定位软件当前页，随后分批实时调用 homework_apply_ai_matches / homework_apply_ai_gradings 写入当前打开窗口的可撤销工作区（批改时请尽量附带 cropAnswerRect 或 answerRect 定位学生手写答案位置，使勾叉留痕直接打在答案上），并配合 homework_report_external_progress 推送实时工位进度（严禁直接读取或手改 batches/*.json）。当任务涉及姓名匹配或 AI 批改且需要子代理并发时，请采用最多子代理（最高并行数）分片并发执行；启动最高并行子代理前必须先向用户确认是否继续；若当前子代理未开启或智能体团队不可用，请提醒用户在「WorkBuddy 设置 > 智能体」中将「智能体团队管理」切换为「开启」后再试。";
    }

    public async Task RunAsync(TextReader input, TextWriter output, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);

        while (!cancellationToken.IsCancellationRequested)
        {
            string? line;
            try
            {
                line = await input.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            if (line is null) break;
            if (string.IsNullOrWhiteSpace(line)) continue;

            var response = await HandleLineAsync(line, cancellationToken).ConfigureAwait(false);
            if (response is null) continue;

            var wire = response.ToJsonString(WireOptions);
            await output.WriteLineAsync(wire.AsMemory(), cancellationToken).ConfigureAwait(false);
            await output.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    internal async Task<JsonObject?> HandleLineAsync(string line, CancellationToken cancellationToken)
    {
        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(line);
        }
        catch (JsonException)
        {
            return ErrorResponse(null, -32700, "JSON 解析失败。");
        }

        if (parsed is not JsonObject request)
            return ErrorResponse(null, -32600, "无效的 JSON-RPC 请求。");

        var hasId = request.TryGetPropertyValue("id", out var idNode) && idNode is not null;
        var idCopy = hasId ? idNode!.DeepClone() : null;
        var method = request["method"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(method))
            return hasId ? ErrorResponse(idCopy, -32600, "缺少 method 字段。") : null;

        // 通知消息（无 id）绝不能回发响应（含 notifications/initialized、notifications/cancelled 等）。
        if (!hasId) return null;

        var @params = request["params"] as JsonObject ?? new JsonObject();

        return method switch
        {
            "initialize" => OkResponse(idCopy, BuildInitializeResult(@params)),
            "ping" => OkResponse(idCopy, new JsonObject()),
            "tools/list" => OkResponse(idCopy, BuildToolsListResult()),
            "tools/call" => await HandleToolCallAsync(idCopy, @params, cancellationToken).ConfigureAwait(false),
            _ => ErrorResponse(idCopy, -32601, $"不支持的方法：{method}"),
        };
    }

    private JsonObject BuildInitializeResult(JsonObject @params)
    {
        var requested = @params["protocolVersion"]?.GetValue<string>();
        var negotiated = requested is not null && SupportedProtocols.Contains(requested, StringComparer.Ordinal)
            ? requested
            : SupportedProtocols[1];

        return new JsonObject
        {
            ["protocolVersion"] = negotiated,
            ["capabilities"] = new JsonObject
            {
                ["tools"] = new JsonObject
                {
                    ["listChanged"] = false,
                },
            },
            ["serverInfo"] = new JsonObject
            {
                ["name"] = _serverName,
                ["version"] = _serverVersion,
            },
            ["instructions"] = _instructions,
        };
    }

    private JsonObject BuildToolsListResult()
    {
        var list = new JsonArray();
        foreach (var tool in _tools.Values)
        {
            list.Add(new JsonObject
            {
                ["name"] = tool.Name,
                ["description"] = tool.Description,
                ["inputSchema"] = tool.InputSchema.DeepClone(),
            });
        }
        return new JsonObject { ["tools"] = list };
    }

    private async Task<JsonObject> HandleToolCallAsync(
        JsonNode? id, JsonObject @params, CancellationToken cancellationToken)
    {
        var name = @params["name"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(name) || !_tools.TryGetValue(name, out var tool))
            return ErrorResponse(id, -32602, $"未找到工具：{name ?? "(空)"}");

        var args = @params["arguments"] as JsonObject ?? new JsonObject();
        McpToolCallResult result;
        try
        {
            result = await tool.Handler(args, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            result = McpToolCallResult.Fail("操作已取消。");
        }
        catch (Exception ex)
        {
            result = McpToolCallResult.Fail(ErrorText.Describe(ex, $"执行 {name}"));
        }

        var content = new JsonArray
        {
            new JsonObject
            {
                ["type"] = "text",
                ["text"] = result.Text,
            },
        };
        if (result.Images is { Count: > 0 } images)
        {
            foreach (var img in images)
            {
                content.Add(new JsonObject
                {
                    ["type"] = "image",
                    ["data"] = img.Base64Data,
                    ["mimeType"] = img.MimeType,
                });
            }
        }

        return OkResponse(id, new JsonObject
        {
            ["content"] = content,
            ["isError"] = result.IsError,
        });
    }

    private static JsonObject OkResponse(JsonNode? id, JsonObject result) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["result"] = result,
    };

    private static JsonObject ErrorResponse(JsonNode? id, int code, string message) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["error"] = new JsonObject
        {
            ["code"] = code,
            ["message"] = message,
        },
    };
}
