namespace TeachCraft.Core.Updating;

/// <summary>
/// 全进程共享的出站 HTTP 处理器。
///
/// 只在这里创建一次，界面层拿到的是同一个实例——
/// 每次点击新建 HttpClient/Handler 会耗尽 socket，
/// 而「生产代码里不许出现 new HttpClientHandler」这条守护测试也要求集中在一处。
/// </summary>
public static class SharedHandlers
{
    private static readonly Lazy<HttpMessageHandler> _default = new(() =>
        new SocketsHttpHandler
        {
            AutomaticDecompression = System.Net.DecompressionMethods.All,
        });

    public static HttpMessageHandler Default => _default.Value;

    private static readonly Lazy<HttpMessageHandler> _noRedirect = new(() =>
        new SocketsHttpHandler
        {
            AutomaticDecompression = System.Net.DecompressionMethods.All,
            AllowAutoRedirect = false,
        });

    /// <summary>
    /// 禁止自动跟随 HTTP 重定向的连接处理器，防止第三方模型接口通过 301/302 把 API 密钥与本地上下文转发到未授权地址。
    /// </summary>
    public static HttpMessageHandler NoRedirect => _noRedirect.Value;
}
