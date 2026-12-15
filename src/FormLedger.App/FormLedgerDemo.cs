using FormLedger.Core.Models;

namespace FormLedger.App;

/// <summary>
/// 走查与测试专用的合成数据：一律虚构班级与姓名，不含任何真实学生信息。
/// 正常启动路径不调用它——制式窗口默认是空工作区。
/// </summary>
public static class FormLedgerDemo
{
    public static FormRoster CreateRoster() => new(
        "八年级1班",
        [
            FormStudent.Create("01", "苏晚晴", "女", "第一组"),
            FormStudent.Create("02", "陈屿", "男", "第一组"),
            FormStudent.Create("03", "许砚", "男", "第二组"),
            FormStudent.Create("04", "沈青禾", "女", "第二组"),
            FormStudent.Create("05", "陆明川", "男", "第三组"),
            FormStudent.Create("06", "叶临溪", "女", "第三组"),
        ]);
}
