using Avalonia;
using Avalonia.Media;
using System;
using TeachCraft.Mcp;

namespace TeachCraft.App;

internal sealed class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // 读取旧版 .xls 需要的 GBK 编码。
        System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);

        // WorkBuddy / 本地 MCP 连接器无界面入口：必须在 Avalonia 与单实例互斥锁之前分流，
        // 以便老师开着知微窗口时也能由 WorkBuddy 并发启动本机工具服务。
        if (args.Length > 0 && string.Equals(args[0], "--mcp", StringComparison.OrdinalIgnoreCase))
            return TeachCraftMcpHost.RunStdioAsync(args[1..]).GetAwaiter().GetResult();

        if (args.Length > 0 && string.Equals(args[0], "--sync-workbuddy", StringComparison.OrdinalIgnoreCase))
        {
            var outcome = new TeachCraft.Core.Integrations.WorkBuddyIntegrator().Install();
            Console.WriteLine(outcome.Message);
            return outcome.Success ? 0 : 1;
        }

        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        return 0;
    }

    public static AppBuilder BuildAvaloniaApp()
    {
        string defaultFont;
        FontFallback[] fallbacks;

        if (OperatingSystem.IsMacOS())
        {
            defaultFont = "PingFang SC";
            fallbacks = new[]
            {
                new FontFallback { FontFamily = new FontFamily("Hiragino Sans GB") },
                new FontFallback { FontFamily = new FontFamily("Songti SC") },
                new FontFallback { FontFamily = new FontFamily("SimSun") },
            };
        }
        else if (OperatingSystem.IsLinux())
        {
            defaultFont = "Noto Sans CJK SC";
            fallbacks = new[]
            {
                new FontFallback { FontFamily = new FontFamily("WenQuanYi Micro Hei") },
                new FontFallback { FontFamily = new FontFamily("DejaVu Sans") },
            };
        }
        else
        {
            defaultFont = "Microsoft YaHei UI";
            fallbacks = new[]
            {
                new FontFallback { FontFamily = new FontFamily("Microsoft YaHei") },
                new FontFallback { FontFamily = new FontFamily("SimSun") },
            };
        }

        return AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .With(new FontManagerOptions
            {
                DefaultFamilyName = defaultFont,
                FontFallbacks = fallbacks,
            })
            .LogToTrace();
    }
}
