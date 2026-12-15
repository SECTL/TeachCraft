using System;
using System.Collections.Generic;
using System.Linq;
using TeachCraft.App.CommandPalette.Core;
using TeachCraft.App.ViewModels;

namespace TeachCraft.App.CommandPalette.Providers;

/// <summary>
/// 14 件即用小工具。工具 ID 与标题都取自 <see cref="ToolDescriptionCatalog"/>，
/// 不在这里另抄一份——两处各写一份的话，改名时面板与主界面迟早对不上。
/// </summary>
public sealed class ToolCommandsProvider : ICommandPaletteProvider
{
    private static readonly IReadOnlyList<string> ToolIds = ToolDescriptionCatalog.ToolIds;

    /// <summary>工具 ID → 常用别名。说明文案里已经有的词不再重复写。</summary>
    private static readonly IReadOnlyDictionary<string, string[]> Aliases =
        new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["image-convert"] = new[] { "图片处理", "格式转换", "转格式", "png", "jpg", "webp" },
            ["image-resize"] = new[] { "图片处理", "缩放", "改尺寸", "像素" },
            ["image-compress"] = new[] { "图片处理", "压缩", "体积", "画质" },
            ["image-watermark"] = new[] { "图片处理", "水印", "版权" },
            ["pdf-word"] = new[] { "格式工厂", "pdf 转 word", "docx", "可编辑" },
            ["word-pdf"] = new[] { "格式工厂", "word 转 pdf", "docx" },
            ["images-pdf"] = new[] { "格式工厂", "图片转 pdf", "合成 pdf" },
            ["pdf-images"] = new[] { "格式工厂", "pdf 转图片", "导出 png" },
            ["pdf-merge"] = new[] { "格式工厂", "合并", "拼接" },
            ["pdf-split"] = new[] { "格式工厂", "拆分", "提取", "页码" },
            ["roster-compare"] = new[] { "教学工具", "名单核对", "未交", "重复" },
            ["excel-class-split"] = new[] { "教学工具", "按班拆表", "分班", "excel" },
            ["exam-paper-layout"] = new[] { "教学工具", "试卷排版", "小册子", "二合一" },
            ["certificate-batch"] = new[] { "教学工具", "奖状", "批量生成" },
        };

    public string ProviderId => "tools";

    public IReadOnlyList<CommandPaletteItem> GetItems()
    {
        var items = new List<CommandPaletteItem>(ToolIds.Count);

        for (var i = 0; i < ToolIds.Count; i++)
        {
            var id = ToolIds[i];
            var detail = ToolDescriptionCatalog.ForTool(id);
            var title = detail?.Name ?? id;

            var keywords = new List<string>();
            if (Aliases.TryGetValue(id, out var aliases)) keywords.AddRange(aliases);
            if (detail is not null)
            {
                // 说明里的要点词也进检索面：老师记得「EXIF」「页码」这类词，卡片短描述里未必有。
                keywords.AddRange(detail.Highlights);
            }

            items.Add(CommandPaletteItems.Tool(
                id,
                title,
                id,
                keywords.Where(k => !string.IsNullOrWhiteSpace(k)).Distinct(StringComparer.Ordinal).ToArray(),
                // 行首编号与主界面工具卡上的编号一致（01–14），扫一眼就知道是第几件。
                glyph: (i + 1).ToString("00"),
                order: (i + 1) * 10));
        }

        return items;
    }
}
