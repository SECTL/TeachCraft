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

public sealed record McpToolCallResult(string Text, bool IsError = false)
{
    public static McpToolCallResult Ok(string text) => new(text, IsError: false);
    public static McpToolCallResult Json(object payload) =>
        new(JsonSerializer.Serialize(payload, McpStdioServer.PrettyOptions), IsError: false);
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
        _instructions = instructions ?? "知微 · TeachCraft 本地 MCP 工具集：可读写辑册作业批次、裁剪区域图、投递扫描收件箱、生成 A4 学号填涂卡、导出归档以及调用 14 件本地工具。严禁直接读取或手改 batches/*.json 原始文件——姓名匹配与 AI 批改必须先调用 homework_get_batch_details 与 homework_prepare_page_crops，再调用 homework_apply_ai_matches / homework_apply_ai_gradings 写入并实时同步到已打开的辑册窗口（不要让老师关闭重开窗口），期间每次分片完成应调用 homework_report_external_progress（传入 parallelAgents、phase、completedCount、totalCount、summaryText、highlightPageId、activePageIds 与 entries），让老师直接在知微底部活动台和辑册实时 HUD 看到子代理并发进度与页高亮，不用盯着 WorkBuddy 窗口；匹配涉及不确定的页应设 status=Suggested 与详细 reason 以便画布与右栏展示 AI 建议。重要并行规则：当任务涉及姓名匹配或 AI 批改时，请采用最多子代理（最高并行数）分片并发执行；启动最高并行子代理前必须先向用户确认是否继续；若当前子代理未开启或智能体团队不可用，请提醒用户在「WorkBuddy 设置 > 智能体」中将「智能体团队管理」切换为「开启」后再试。";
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

        return OkResponse(id, new JsonObject
        {
            ["content"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = result.Text,
                },
            },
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
