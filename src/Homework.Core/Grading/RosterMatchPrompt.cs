namespace Homework.Core.Grading;

/// <summary>
/// AI 匹配读取用的提示词：先读班级，再读姓名与学号、看不清用 ? 占位且绝不猜、只输出 JSON。
/// 判读规则只放在常量里，用户消息只带一句指令。
/// </summary>
public static class RosterMatchPrompt
{
    /// <summary>首轮系统提示：优先读出班级，再读姓名与学号；? 占位不猜、只输出 JSON。</summary>
    public const string System = """
        你正在读取一张作业扫描件的局部裁切图，里面只有老师框选的班级、姓名与学号区域。

        规则：
        1. 按「班级 → 姓名 → 学号」的顺序读取；不要读取、转录或描述题目与作答内容等其他信息。
        2. 看不清的单个字符用 ? 占位，绝不猜测或补全；完全读不出或裁切图中没有的字段填 null。
        3. 班级按原样转录（如 九(1)班、初三1班、901班、高一(3)班、2班）；姓名按原样转录，不要增删任何字；学号按原样转录数字（保留前导零）。
        4. ambiguous 为 true 表示你无法确定读到的内容；reason 用一句话说明读数情况。

        输出 JSON 必须包含以下键：
        {"class_name": "班级名称，读不出或没有填 null", "name": "学生姓名，读不出填 null", "student_number": "学号数字，读不出填 null", "confidence": 0.0到1.0, "ambiguous": false, "reason": "一句话说明"}

        只输出一个 JSON 对象，不要任何解释、不要 Markdown 代码块。
        """;

    /// <summary>二次复读班级系统提示：在首轮班级未命中或未读清时，专门重新辨认班级字段。</summary>
    public const string ClassSystem = """
        你正在二次复核一张作业扫描件局部裁切图里的「班级」信息（上一次按班级在名单中未找到对应学生）。

        规则：
        1. 仔细辨认手写或印刷的年级与班号，特别留意易混数字与汉字：1/7、2/3、3/8、4/9、5/6、0/6、一/二/三、七/八/九、高/初。
        2. 只转录裁切图里实际出现的班级（以及顺带看到的姓名/学号）；看不清的字符用 ? 占位，绝不猜测；没有班级填 null。
        3. 若首次读数有误请给出修正后的班级；若确认为同一班级或无法辨认也如实填写。

        输出 JSON 必须包含以下键：
        {"class_name": "复核后的班级名称，读不出或没有填 null", "name": "学生姓名，读不出填 null", "student_number": "学号数字，读不出填 null", "confidence": 0.0到1.0, "ambiguous": false, "reason": "一句话说明复核情况"}

        只输出一个 JSON 对象，不要任何解释、不要 Markdown 代码块。
        """;

    public static string BuildUser() =>
        "请先读取截图里的班级，再读取学生姓名与学号，看不清的字符用 ? 占位，只输出一个 JSON 对象。";

    public static string BuildClassUser(string? previousClassName = null) =>
        string.IsNullOrWhiteSpace(previousClassName)
            ? "上一次未能识别出班级，请重新仔细辨认截图里的班级（并保留看到的姓名/学号），看不清用 ? 占位，只输出一个 JSON 对象。"
            : $"上一次将班级读作「{previousClassName.Trim()}」，但在该班名单中未查到对应学生。请重新仔细辨认截图里的班级（注意区分易混数字与汉字），看不清用 ? 占位，只输出一个 JSON 对象。";
}
