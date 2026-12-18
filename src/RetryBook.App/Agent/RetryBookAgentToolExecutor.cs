using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Homework.Core.Grading;
using RetryBook.Core.Models;
using TeachCraft.Shared;

namespace RetryBook.App.Agent;

/// <summary>单次温题 Agent 工具执行的结构化回执（同时服务界面徽标与模型 JSON 回执）。</summary>
public sealed record RetryBookToolResult(
    bool Success,
    string JsonPayload,
    string BadgeTitle,
    string BadgeDetail,
    string Tone = "neutral",
    bool IsUndoableMutation = false,
    Guid? FocusItemId = null);

/// <summary>
/// 「温题 · RetryBook」工具执行器：供内置 ReAct Agent 调用。
/// <list type="bullet">
/// <item>只读工具（概览 / 列错题 / 读错题 / 读卷面设置）直接读内存里的错题本；</item>
/// <item>写工具（改知识点 / 改标签 / 改备注 / 标记已掌握 / 删除 / 勾选重练卷 / 改卷面设置）全部经
/// <see cref="RetryBookViewModel"/> 的撤销栈，一步可撤回；</item>
/// <item>导出工具只把 PDF / xlsx 写到老师明确给出的路径，且 Core 层拒绝覆盖任何错题来源；</item>
/// <item>本文件不含任何网络原语——模型连接由「AI 批改」那条通道装配，工具本身零联网。</item>
/// </list>
/// </summary>
public sealed class RetryBookAgentToolExecutor
{
    private static readonly JsonSerializerOptions WireJson = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false,
    };

    private static readonly HashSet<string> MutationToolNames = new(StringComparer.Ordinal)
    {
        "update_items",
        "remove_items",
        "set_mastered",
        "select_for_sheet",
        "update_sheet_settings",
        "undo_last_change",
    };

    private readonly RetryBookViewModel _vm;
    private readonly Func<Action, Task> _runOnUiAsync;

    public RetryBookAgentToolExecutor(
        RetryBookViewModel viewModel,
        Func<Action, Task>? runOnUiAsync = null)
    {
        _vm = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _runOnUiAsync = runOnUiAsync ?? (action =>
        {
            action();
            return Task.CompletedTask;
        });
    }

    public static bool IsMutationTool(string name) => MutationToolNames.Contains(name);

    public static string DescribeToolVerb(string name) => name switch
    {
        "get_book_overview" => "查看错题本概况",
        "list_items" => "列出错题",
        "get_item" => "读取错题详情",
        "update_items" => "修改错题",
        "remove_items" => "删除错题",
        "set_mastered" => "标记已掌握",
        "select_for_sheet" => "勾选重练卷题目",
        "get_sheet_settings" => "读取重练卷设置",
        "update_sheet_settings" => "调整重练卷设置",
        "export_sheet" => "导出重练卷或答题卡",
        "export_workbook" => "导出错题清单",
        "undo_last_change" => "撤销上一步修改",
        _ => name,
    };

    public IReadOnlyList<MasterAgentToolSpec> BuildToolSpecs() =>
    [
        new(
            "get_book_overview",
            "读取当前错题本总览：错题本名称、学科、错题总数、已掌握数、知识点数、关联学生数、来源页数、重练卷已勾选数，以及按知识点的错题分布。",
            Schema([], [])),

        new(
            "list_items",
            "按可选条件列出错题清单（知识点关键词、学生关键词、是否已掌握）。只返回摘要以节省上下文；需要裁图尺寸或备注全文时用 get_item。",
            Schema(new Dictionary<string, JsonObject>
            {
                ["knowledgePoint"] = Str("按知识点关键词筛选（包含匹配）"),
                ["student"] = Str("按关联学生标签关键词筛选"),
                ["mastered"] = Bool("是否只返回已掌握（true）或未掌握（false）的错题；不传则全部"),
            }, [])),

        new(
            "get_item",
            "读取一条错题的完整信息：学科、知识点、标签、备注、关联学生、来源、选区与裁图尺寸。",
            Schema(new Dictionary<string, JsonObject>
            {
                ["itemId"] = Str("错题 Id（Guid）"),
            }, ["itemId"])),

        new(
            "update_items",
            "批量修改一条或多条错题的学科、知识点、标签、备注或关联学生（整批合并为一步撤销；只改传入的字段，其余保持原样）。",
            Schema(new Dictionary<string, JsonObject>
            {
                ["updates"] = ObjArr("待修改条目数组", new Dictionary<string, JsonObject>
                {
                    ["itemId"] = Str("错题 Id"),
                    ["subject"] = Str("学科"),
                    ["knowledgePoint"] = Str("知识点"),
                    ["tags"] = StrArr("标签列表（整份替换）"),
                    ["note"] = Str("备注"),
                    ["students"] = StrArr("关联学生标签列表（整份替换；空数组 = 全班共性）"),
                }, ["itemId"]),
            }, ["updates"])),

        new(
            "remove_items",
            "从错题本删除一条或多条错题（整批合并为一步撤销）。",
            Schema(new Dictionary<string, JsonObject>
            {
                ["itemIds"] = StrArr("要删除的错题 Id 列表"),
            }, ["itemIds"])),

        new(
            "set_mastered",
            "把一条或多条错题标记为已掌握或取消已掌握（整批合并为一步撤销）。",
            Schema(new Dictionary<string, JsonObject>
            {
                ["itemIds"] = StrArr("错题 Id 列表"),
                ["mastered"] = Bool("true = 标记已掌握，false = 取消已掌握"),
            }, ["itemIds", "mastered"])),

        new(
            "select_for_sheet",
            "把错题加入或移出重练卷的勾选范围（不改动错题内容）。",
            Schema(new Dictionary<string, JsonObject>
            {
                ["itemIds"] = StrArr("错题 Id 列表"),
                ["selected"] = Bool("true = 加入重练卷，false = 移出重练卷"),
            }, ["itemIds", "selected"])),

        new(
            "get_sheet_settings",
            "读取当前重练卷设置：标题、副标题、每题分值、是否按知识点分节、是否同时导出答题卡、纸张规格，以及已勾选的题目数。",
            Schema([], [])),

        new(
            "update_sheet_settings",
            "调整重练卷设置（标题、副标题、每题分值、是否按知识点分节、是否同时导出答题卡、纸张规格）。只改传入的字段。",
            Schema(new Dictionary<string, JsonObject>
            {
                ["title"] = Str("卷标题"),
                ["subtitle"] = Str("副标题"),
                ["scorePerQuestion"] = Num("每题分值（0–100）"),
                ["groupByKnowledgePoint"] = Bool("是否按知识点分节"),
                ["generateAnswerCard"] = Bool("是否同时导出答题卡 PDF"),
                ["paperSize"] = StrEnum("纸张规格", ["A4Single", "A4TwoColumn", "B4TwoColumn"]),
            }, [])),

        new(
            "export_sheet",
            "把当前勾选的错题导出成重练卷 PDF 或答题卡 PDF。必须由老师给出输出文件的完整路径；导出不覆盖任何错题来源文件。",
            Schema(new Dictionary<string, JsonObject>
            {
                ["outputPath"] = Str("输出文件的完整路径（.pdf）"),
                ["kind"] = StrEnum("导出内容", ["paper", "answerCard"]),
            }, ["outputPath"])),

        new(
            "export_workbook",
            "把错题本导出成 xlsx 清单。必须由老师给出输出文件的完整路径。",
            Schema(new Dictionary<string, JsonObject>
            {
                ["outputPath"] = Str("输出文件的完整路径（.xlsx）"),
            }, ["outputPath"])),

        new(
            "undo_last_change",
            "撤销上一步错题本修改。",
            Schema([], [])),
    ];

    public Task<RetryBookToolResult> ExecuteAsync(string name, string argumentsJson, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        JsonObject args;
        try
        {
            args = string.IsNullOrWhiteSpace(argumentsJson)
                ? new JsonObject()
                : (JsonNode.Parse(argumentsJson) as JsonObject ?? new JsonObject());
        }
        catch (JsonException)
        {
            return Task.FromResult(Fail(name, "工具参数 JSON 格式无效，请检查后重试。"));
        }
        return ExecuteAsync(name, args, token);
    }

    public async Task<RetryBookToolResult> ExecuteAsync(string name, JsonObject args, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        RetryBookToolResult? result = null;
        await _runOnUiAsync(() =>
        {
            try
            {
                result = name switch
                {
                    "get_book_overview" => RunGetOverview(),
                    "list_items" => RunListItems(args),
                    "get_item" => RunGetItem(args),
                    "update_items" => RunUpdateItems(args),
                    "remove_items" => RunRemoveItems(args),
                    "set_mastered" => RunSetMastered(args),
                    "select_for_sheet" => RunSelectForSheet(args),
                    "get_sheet_settings" => RunGetSheetSettings(),
                    "update_sheet_settings" => RunUpdateSheetSettings(args),
                    "export_sheet" => RunExportSheet(args),
                    "export_workbook" => RunExportWorkbook(args),
                    "undo_last_change" => RunUndo(),
                    _ => Fail(name, $"未知工具：{name}"),
                };
            }
            catch (RetryBook.Core.RetryBookException ex)
            {
                result = Fail(name, ex.Message);
            }
            catch (Exception ex)
            {
                result = Fail(name, ErrorText.Describe(ex, DescribeToolVerb(name)));
            }
        }).ConfigureAwait(false);

        return result ?? Fail(name, "工具未返回执行结果。");
    }

    public JsonObject BuildOverviewJson()
    {
        var book = _vm.Book;
        var byKnowledge = new JsonArray();
        foreach (var group in book.Items
                     .GroupBy(i => string.IsNullOrWhiteSpace(i.KnowledgePoint) ? "未分类知识点" : i.KnowledgePoint.Trim())
                     .OrderByDescending(g => g.Count()))
        {
            byKnowledge.Add(new JsonObject
            {
                ["knowledgePoint"] = group.Key,
                ["count"] = group.Count(),
                ["mastered"] = group.Count(i => i.Mastered),
            });
        }

        return new JsonObject
        {
            ["ok"] = true,
            ["bookId"] = book.Id.ToString(),
            ["bookName"] = book.Name,
            ["subject"] = book.Subject,
            ["itemCount"] = _vm.ItemCount,
            ["masteredCount"] = _vm.MasteredCount,
            ["readyCount"] = _vm.ReadyCount,
            ["knowledgePointCount"] = _vm.KnowledgePointCount,
            ["linkedStudentCount"] = _vm.LinkedStudentCount,
            ["sourcePageCount"] = _vm.SourcePageCount,
            ["sheetSelectedCount"] = _vm.SheetSelectedCount,
            ["byKnowledgePoint"] = byKnowledge,
        };
    }

    // ----------------------------- 只读 -----------------------------

    private RetryBookToolResult RunGetOverview()
    {
        var obj = BuildOverviewJson();
        return Ok("错题本概况", $"{_vm.ItemCount} 条错题 · {_vm.KnowledgePointCount} 个知识点", obj);
    }

    private RetryBookToolResult RunListItems(JsonObject args)
    {
        var kp = GetString(args, "knowledgePoint")?.Trim();
        var student = GetString(args, "student")?.Trim();
        var mastered = GetBool(args, "mastered");

        IEnumerable<WrongItem> items = _vm.Book.Items;
        if (!string.IsNullOrEmpty(kp))
            items = items.Where(i => i.KnowledgePoint.Contains(kp, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrEmpty(student))
            items = items.Where(i => _vm.StudentLabelsOf(i).Any(l => l.Contains(student, StringComparison.OrdinalIgnoreCase)));
        if (mastered is { } m)
            items = items.Where(i => i.Mastered == m);

        var list = new JsonArray();
        foreach (var item in items.Take(200))
        {
            list.Add(new JsonObject
            {
                ["itemId"] = item.Id.ToString(),
                ["subject"] = item.Subject,
                ["knowledgePoint"] = item.KnowledgePoint,
                ["tags"] = ToJsonArray(item.Tags),
                ["students"] = ToJsonArray(_vm.StudentLabelsOf(item)),
                ["source"] = item.SourceKind.ToString(),
                ["pageNumber"] = item.SourcePageNumber,
                ["mastered"] = item.Mastered,
                ["note"] = item.Note,
            });
        }

        var obj = new JsonObject { ["ok"] = true, ["count"] = list.Count, ["items"] = list };
        return Ok("列出错题", $"{list.Count} 条", obj);
    }

    private RetryBookToolResult RunGetItem(JsonObject args)
    {
        var id = ParseId(GetString(args, "itemId"));
        var item = id is { } guid ? _vm.Book.Items.FirstOrDefault(i => i.Id == guid) : null;
        if (item is null) return Fail("get_item", "找不到这条错题，请先用 list_items 核对 itemId。");

        var obj = new JsonObject
        {
            ["ok"] = true,
            ["itemId"] = item.Id.ToString(),
            ["subject"] = item.Subject,
            ["knowledgePoint"] = item.KnowledgePoint,
            ["tags"] = ToJsonArray(item.Tags),
            ["students"] = ToJsonArray(_vm.StudentLabelsOf(item)),
            ["note"] = item.Note,
            ["mastered"] = item.Mastered,
            ["sourceKind"] = item.SourceKind.ToString(),
            ["sourceFileName"] = Path.GetFileName(item.SourcePath),
            ["sourcePageNumber"] = item.SourcePageNumber,
            ["rect"] = new JsonObject
            {
                ["x"] = item.Rect.X,
                ["y"] = item.Rect.Y,
                ["width"] = item.Rect.Width,
                ["height"] = item.Rect.Height,
            },
            ["hasCrop"] = _vm.HasCrop(item.Id),
        };
        return Ok("错题详情", item.KnowledgePoint.Length == 0 ? "未分类知识点" : item.KnowledgePoint, obj, focusItemId: item.Id);
    }

    private RetryBookToolResult RunGetSheetSettings()
    {
        var obj = new JsonObject
        {
            ["ok"] = true,
            ["title"] = _vm.SheetTitle,
            ["subtitle"] = _vm.SheetSubtitle,
            ["scorePerQuestion"] = _vm.SheetScore ?? 0,
            ["groupByKnowledgePoint"] = _vm.SheetGroupByKnowledge,
            ["generateAnswerCard"] = _vm.SheetGenerateAnswerCard,
            ["paperSize"] = _vm.SheetPaperSize,
            ["selectedCount"] = _vm.SheetSelectedCount,
        };
        return Ok("重练卷设置", $"已勾选 {_vm.SheetSelectedCount} 题", obj);
    }

    // ----------------------------- 写（走撤销栈） -----------------------------

    private RetryBookToolResult RunUpdateItems(JsonObject args)
    {
        if (args["updates"] is not JsonArray updates || updates.Count == 0)
            return Fail("update_items", "updates 不能为空。");

        var changed = _vm.ApplyAgentItemUpdates(updates, out var batchUndoable);
        if (changed == 0) return Fail("update_items", "没有找到可修改的错题，请先用 list_items 核对 itemId。");

        var obj = new JsonObject { ["ok"] = true, ["updated"] = changed, ["undoable"] = batchUndoable };
        return new RetryBookToolResult(
            true, obj.ToJsonString(WireJson), "已修改错题", $"{changed} 条", "success",
            IsUndoableMutation: batchUndoable);
    }

    private RetryBookToolResult RunRemoveItems(JsonObject args)
    {
        var ids = ParseIds(args, "itemIds");
        if (ids.Count == 0) return Fail("remove_items", "itemIds 不能为空。");

        var removed = _vm.ApplyAgentRemove(ids, out var batchUndoable);
        if (removed == 0) return Fail("remove_items", "没有找到可删除的错题。");

        var obj = new JsonObject { ["ok"] = true, ["removed"] = removed, ["undoable"] = batchUndoable };
        return new RetryBookToolResult(
            true, obj.ToJsonString(WireJson), "已删除错题", $"{removed} 条", "warning",
            IsUndoableMutation: batchUndoable);
    }

    private RetryBookToolResult RunSetMastered(JsonObject args)
    {
        var ids = ParseIds(args, "itemIds");
        var mastered = GetBool(args, "mastered") ?? true;
        if (ids.Count == 0) return Fail("set_mastered", "itemIds 不能为空。");

        var changed = _vm.ApplyAgentMastered(ids, mastered, out var batchUndoable);
        if (changed == 0) return Fail("set_mastered", "没有找到可标记的错题。");

        var obj = new JsonObject { ["ok"] = true, ["updated"] = changed, ["mastered"] = mastered, ["undoable"] = batchUndoable };
        return new RetryBookToolResult(
            true, obj.ToJsonString(WireJson), mastered ? "已标记已掌握" : "已取消已掌握", $"{changed} 条", "success",
            IsUndoableMutation: batchUndoable);
    }

    private RetryBookToolResult RunSelectForSheet(JsonObject args)
    {
        var ids = ParseIds(args, "itemIds");
        var selected = GetBool(args, "selected") ?? true;
        if (ids.Count == 0) return Fail("select_for_sheet", "itemIds 不能为空。");

        var changed = _vm.ApplyAgentSheetSelection(ids, selected);
        if (changed == 0) return Fail("select_for_sheet", "没有找到对应的错题。");

        var obj = new JsonObject
        {
            ["ok"] = true,
            ["changed"] = changed,
            ["selectedCount"] = _vm.SheetSelectedCount,
        };
        return Ok(selected ? "已加入重练卷" : "已移出重练卷", $"当前勾选 {_vm.SheetSelectedCount} 题", obj);
    }

    private RetryBookToolResult RunUpdateSheetSettings(JsonObject args)
    {
        var changed = new List<string>();
        if (GetString(args, "title") is { } title) { _vm.SheetTitle = title; changed.Add("标题"); }
        if (GetString(args, "subtitle") is { } subtitle) { _vm.SheetSubtitle = subtitle; changed.Add("副标题"); }
        if (args["scorePerQuestion"] is { } score && score.GetValueKind() == System.Text.Json.JsonValueKind.Number)
        {
            _vm.SheetScore = (decimal)Math.Clamp(score.GetValue<double>(), 0, 100);
            changed.Add("分值");
        }
        if (GetBool(args, "groupByKnowledgePoint") is { } group)
        {
            _vm.SheetGroupByKnowledge = group;
            changed.Add("分节");
        }
        if (GetBool(args, "generateAnswerCard") is { } card)
        {
            _vm.SheetGenerateAnswerCard = card;
            changed.Add("答题卡");
        }
        if (GetString(args, "paperSize") is { } paper)
        {
            if (paper is not ("A4Single" or "A4TwoColumn" or "B4TwoColumn"))
                return Fail("update_sheet_settings", $"不支持的纸张规格：{paper}（仅 A4Single / A4TwoColumn / B4TwoColumn）。");
            _vm.SheetPaperSize = paper;
            changed.Add("纸张");
        }

        if (changed.Count == 0) return Fail("update_sheet_settings", "没有可改的设置字段。");
        var obj = new JsonObject { ["ok"] = true, ["changed"] = ToJsonArray(changed) };
        return Ok("已调整重练卷设置", string.Join("、", changed), obj);
    }

    private RetryBookToolResult RunUndo()
    {
        if (!_vm.Undo())
            return Fail("undo_last_change", "撤销栈为空，当前没有可撤销的操作。");

        var obj = new JsonObject { ["ok"] = true, ["itemCount"] = _vm.ItemCount, ["remainingUndo"] = _vm.CanUndo };
        return new RetryBookToolResult(true, obj.ToJsonString(WireJson), "已撤销", "上一步变更", "warning",
            IsUndoableMutation: false);
    }

    // ----------------------------- 导出（老师给路径） -----------------------------

    private RetryBookToolResult RunExportSheet(JsonObject args)
    {
        var outputPath = GetString(args, "outputPath")?.Trim();
        if (string.IsNullOrWhiteSpace(outputPath))
            return Fail("export_sheet", "导出必须由老师提供 outputPath（完整文件路径）。");
        if (_vm.SheetSelectedCount == 0)
            return Fail("export_sheet", "还没有勾选任何错题，请先用 select_for_sheet 勾选。");

        var kind = (GetString(args, "kind") ?? "paper").Trim();
        var full = kind switch
        {
            "answerCard" => _vm.ExportAnswerCardPdf(outputPath),
            _ => _vm.ExportSheetPdf(outputPath),
        };
        var obj = new JsonObject { ["ok"] = true, ["kind"] = kind, ["outputPath"] = full };
        return Ok(kind == "answerCard" ? "已导出答题卡" : "已导出重练卷", full, obj, "success");
    }

    private RetryBookToolResult RunExportWorkbook(JsonObject args)
    {
        var outputPath = GetString(args, "outputPath")?.Trim();
        if (string.IsNullOrWhiteSpace(outputPath))
            return Fail("export_workbook", "导出必须由老师提供 outputPath（完整文件路径）。");

        var full = _vm.ExportWorkbook(outputPath);
        var obj = new JsonObject { ["ok"] = true, ["outputPath"] = full };
        return Ok("已导出错题清单", full, obj, "success");
    }

    // ----------------------------- 辅助 -----------------------------

    private static RetryBookToolResult Ok(string title, string detail, JsonObject payload, string tone = "neutral", Guid? focusItemId = null) =>
        new(true, payload.ToJsonString(WireJson), title, detail, tone, IsUndoableMutation: false, FocusItemId: focusItemId);

    private static RetryBookToolResult Fail(string name, string message)
    {
        var payload = new JsonObject { ["ok"] = false, ["error"] = message };
        return new RetryBookToolResult(false, payload.ToJsonString(WireJson), DescribeToolVerb(name), message, "error");
    }

    private static Guid? ParseId(string? text) =>
        Guid.TryParse(text, out var id) ? id : null;

    private static List<Guid> ParseIds(JsonObject args, string key)
    {
        var list = new List<Guid>();
        if (args[key] is not JsonArray arr) return list;
        foreach (var node in arr)
        {
            if (node?.GetValueKind() != System.Text.Json.JsonValueKind.String) continue;
            if (Guid.TryParse(node.GetValue<string>(), out var id) && !list.Contains(id)) list.Add(id);
        }
        return list;
    }

    private static string? GetString(JsonObject args, string key) =>
        args[key] is { } node && node.GetValueKind() == System.Text.Json.JsonValueKind.String
            ? node.GetValue<string>()
            : null;

    private static bool? GetBool(JsonObject args, string key) =>
        args[key] is { } node && node.GetValueKind() is System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False
            ? node.GetValue<bool>()
            : null;

    private static JsonArray ToJsonArray(IEnumerable<string> values)
    {
        var arr = new JsonArray();
        foreach (var v in values) arr.Add(v);
        return arr;
    }

    private static JsonObject Schema(Dictionary<string, JsonObject> props, string[] required)
    {
        var pObj = new JsonObject();
        foreach (var (k, v) in props) pObj[k] = v;
        var rArr = new JsonArray();
        foreach (var r in required) rArr.Add(r);
        return new JsonObject
        {
            ["type"] = "object",
            ["properties"] = pObj,
            ["required"] = rArr,
            ["additionalProperties"] = false,
        };
    }

    private static JsonObject Str(string desc) => new() { ["type"] = "string", ["description"] = desc };
    private static JsonObject Bool(string desc) => new() { ["type"] = "boolean", ["description"] = desc };
    private static JsonObject Num(string desc) => new() { ["type"] = "number", ["description"] = desc };

    private static JsonObject StrEnum(string desc, IEnumerable<string> values)
    {
        var arr = new JsonArray();
        foreach (var v in values) arr.Add(v);
        return new JsonObject { ["type"] = "string", ["description"] = desc, ["enum"] = arr };
    }

    private static JsonObject StrArr(string desc) => new()
    {
        ["type"] = "array",
        ["description"] = desc,
        ["items"] = new JsonObject { ["type"] = "string" },
    };

    private static JsonObject ObjArr(string desc, Dictionary<string, JsonObject> itemProps, string[] itemRequired) => new()
    {
        ["type"] = "array",
        ["description"] = desc,
        ["items"] = Schema(itemProps, itemRequired),
    };
}
