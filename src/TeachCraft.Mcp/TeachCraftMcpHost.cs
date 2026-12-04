using System.Text;

namespace TeachCraft.Mcp;

/// <summary>
/// TeachCraft.exe --mcp 的入口宿主：用无 BOM UTF-8 接管标准输入输出，确保在 WinExe 子进程管道上
/// 能与 WorkBuddy 等 MCP 宿主稳定通信。
/// </summary>
public static class TeachCraftMcpHost
{
    public static async Task<int> RunStdioAsync(string[] args, CancellationToken cancellationToken = default)
    {
        var env = TeachCraftMcpEnvironment.ParseArgs(args);
        var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        using var stdin = Console.OpenStandardInput();
        using var stdout = Console.OpenStandardOutput();
        using var reader = new StreamReader(stdin, utf8NoBom, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
        using var writer = new StreamWriter(stdout, utf8NoBom, leaveOpen: true) { AutoFlush = false };

        var tools = TeachCraftMcpTools.BuildAll(env);
        var server = new McpStdioServer(tools);
        await server.RunAsync(reader, writer, cancellationToken).ConfigureAwait(false);
        return 0;
    }
}
