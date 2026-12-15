using GradeWeave.Core.Models;

namespace GradeWeave.Core.Export;

/// <summary>
/// PNG 成品导出：路径保护与落盘都在 Core 层完成，界面只负责选路径。
/// <para>
/// 以前图片导出是界面层直接 <c>File.WriteAllBytes</c>，Core 层没有任何路径守卫——
/// 「导出不得覆盖导入源」这条红线只靠界面那一处比较撑着。现在与其它导出同构。
/// </para>
/// </summary>
public sealed class WeavePngExporter
{
    public void ExportClassPng(WeaveProject project, string classId, string path, int scale = 2)
    {
        try
        {
            WeaveExportSupport.Prepare(project, path);
            var bytes = new WeaveImageRenderer().RenderClassPng(project, classId, scale);
            WeaveOutput.Write(path, [project.SourceFile], "导入的课表文件", staged => File.WriteAllBytes(staged, bytes));
        }
        catch (GradeWeaveException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new GradeWeaveException("导出课表图片失败，请检查保存位置后重试。", ex);
        }
    }

    public void ExportTeacherPng(WeaveProject project, string teacherId, string path, int scale = 2)
    {
        try
        {
            WeaveExportSupport.Prepare(project, path);
            var bytes = new WeaveImageRenderer().RenderTeacherPng(project, teacherId, scale);
            WeaveOutput.Write(path, [project.SourceFile], "导入的课表文件", staged => File.WriteAllBytes(staged, bytes));
        }
        catch (GradeWeaveException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new GradeWeaveException("导出教师课表图片失败，请检查保存位置后重试。", ex);
        }
    }
}
