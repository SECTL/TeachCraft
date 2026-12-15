using System;
using System.Collections.Concurrent;
using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Media;

namespace TeachCraft.App.Converters;

/// <summary>
/// 把 SVG 路径字符串在 UI 渲染期解析为 Avalonia <see cref="Geometry"/> 并缓存。
/// 视图模型只保存纯字符串，避免无头单元测试构造 ViewModel 时触碰未初始化的渲染平台。
/// </summary>
public sealed class GeometryPathConverter : IValueConverter
{
    public static readonly GeometryPathConverter Instance = new();
    private static readonly ConcurrentDictionary<string, Geometry> Cache = new(StringComparer.Ordinal);

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not string path || string.IsNullOrWhiteSpace(path))
            return null;

        return Cache.GetOrAdd(path, Geometry.Parse);
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
