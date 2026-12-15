using System;
using System.Collections.Generic;
using System.Linq;

namespace TeachCraft.App.CommandPalette.Core;

/// <summary>
/// 测试与走查用的假 Provider：只按给定的条目原样返回，不做任何 IO。
/// </summary>
public sealed class FakeCommandPaletteProvider : ICommandPaletteProvider
{
    public FakeCommandPaletteProvider(string providerId, params CommandPaletteItem[] items)
    {
        ProviderId = providerId;
        Items = items?.ToArray() ?? Array.Empty<CommandPaletteItem>();
    }

    public string ProviderId { get; }

    public IReadOnlyList<CommandPaletteItem> Items { get; }

    public IReadOnlyList<CommandPaletteItem> GetItems() => Items;
}
