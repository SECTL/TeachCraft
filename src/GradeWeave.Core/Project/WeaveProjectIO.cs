using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using GradeWeave.Core.Export;
using GradeWeave.Core.Models;
using GradeWeave.Core.Timetable;

namespace GradeWeave.Core.Project;

/// <summary>工程文件只保存本机数据，扩展名 .weave.json，便于老师备份与换机继续。</summary>
public static class WeaveProjectIO
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>把工程序列化为可读 JSON；自动保存先在 UI 线程取快照，再由后台写入。</summary>
    public static string Serialize(WeaveProject project)
    {
        ArgumentNullException.ThrowIfNull(project);
        return JsonSerializer.Serialize(project, Options);
    }

    public static WeaveProject Deserialize(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new GradeWeaveException("工程文件内容为空，无法读取。");

        try
        {
            var project = JsonSerializer.Deserialize<WeaveProject>(json, Options)
                          ?? throw new GradeWeaveException("工程文件内容为空，无法读取。");

            // 旧工程没有作息时间表：按现有节次还原一份，老师确认后才允许重新生成。
            TimetableService.Ensure(project);
            return project;
        }
        catch (JsonException ex)
        {
            throw new GradeWeaveException("工程文件不是有效的织序工程，可能已被其他程序改写。", ex);
        }
    }

    /// <summary>
    /// 保存工程。导入的课表文件（<see cref="WeaveProject.SourceFile"/>）是受保护来源：
    /// 工程保存路径与它指向同一位置时直接拒绝，不会把源文件换成 JSON。
    /// </summary>
    public static void Save(WeaveProject project, string path) =>
        SaveJson(Serialize(project), path, [project.SourceFile]);

    public static void SaveJson(string json, string path) => SaveJson(json, path, protectedSources: null);

    /// <summary>
    /// 原子写入：整份 JSON 先写进目标同目录的暂存区，完整成功后再一次性发布。
    /// <para>
    /// 写失败或中途断电都不会留下半截工程，也不会破坏原有文件；进程被杀留下的暂存区由启动恢复处理。
    /// 自动保存（工程文件与本机恢复文件）走的是同一个入口，因此也拿到同一套保证。
    /// </para>
    /// </summary>
    private static void SaveJson(string json, string path, IEnumerable<string?>? protectedSources)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new GradeWeaveException("未指定保存路径。");
        if (string.IsNullOrWhiteSpace(json))
            throw new GradeWeaveException("工程内容为空，没有可保存的内容。");

        WeaveOutput.Write(path, protectedSources, "导入的课表文件", staged =>
            File.WriteAllText(staged, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)));
    }

    public static WeaveProject Load(string path)
    {
        if (!File.Exists(path))
            throw new GradeWeaveException("找不到这个织序工程文件。");

        return Deserialize(File.ReadAllText(path));
    }
}
