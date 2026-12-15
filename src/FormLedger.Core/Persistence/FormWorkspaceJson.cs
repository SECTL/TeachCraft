using System.Text.Json;
using System.Text.Json.Serialization;
using FormLedger.Core.Models;
using TeachCraft.Roster;

namespace FormLedger.Core.Persistence;

/// <summary>
/// 工作区文件的读写。读不到、写不进都返回 null / false，不抛——
/// 工作区只是「下次打开还在」的便利，坏了也不能让老师打不开窗口。
/// </summary>
internal static class FormWorkspaceJson
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static string Serialize(FormWorkspace workspace) => JsonSerializer.Serialize(workspace, Options);

    /// <summary>
    /// 反序列化并做结构校验。版本比当前新、缺关键字段、枚举是未知值时一律返回 null，
    /// 让上层按「文件无法识别」处理，而不是带着半截数据继续跑。
    /// </summary>
    public static FormWorkspace? Deserialize(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;

        var workspace = JsonSerializer.Deserialize<FormWorkspace>(json, Options);
        if (workspace is null) return null;
        if (workspace.SchemaVersion <= 0 || workspace.SchemaVersion > FormWorkspace.CurrentSchemaVersion) return null;

        var students = workspace.Students?.ToArray() ?? Array.Empty<FormStudent>();
        if (students.Any(student => student is null || string.IsNullOrWhiteSpace(student.Name))) return null;

        var settings = new Dictionary<string, FormTemplateSettings>(StringComparer.Ordinal);
        foreach (var pair in workspace.Settings ?? new Dictionary<string, FormTemplateSettings>())
        {
            if (string.IsNullOrWhiteSpace(pair.Key) || pair.Value is null) return null;
            var columns = pair.Value.Columns?.ToArray() ?? Array.Empty<FormColumn>();
            if (columns.Any(column => column is null || string.IsNullOrWhiteSpace(column.Key))) return null;
            settings[pair.Key] = pair.Value with
            {
                Columns = columns,
                RowLabels = pair.Value.RowLabels?.ToArray() ?? Array.Empty<string>(),
            };
        }

        return workspace with
        {
            ClassName = workspace.ClassName ?? string.Empty,
            Students = students,
            Settings = settings,
            LinkedRoster = NormalizeLink(workspace.LinkedRoster),
        };
    }

    /// <summary>
    /// 名单库引用只做「能用就留、不能用就丢」：编号为空或版本号不是正数时当作没引用，
    /// 绝不让一个坏掉的引用把整份工作区判成无法识别——老师的工作区不能因此打不开。
    /// </summary>
    private static RosterLink? NormalizeLink(RosterLink? link)
    {
        if (link is null) return null;
        if (string.IsNullOrWhiteSpace(link.RosterId) || link.Revision <= 0) return null;

        return link with
        {
            RosterId = link.RosterId.Trim(),
            RosterName = link.RosterName?.Trim() ?? string.Empty,
            ClassName = link.ClassName?.Trim() ?? string.Empty,
        };
    }
}
