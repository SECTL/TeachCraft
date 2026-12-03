namespace Homework.Core.Grading;

/// <summary>
/// AI 匹配读取用的提示词：只读姓名与学号、看不清用 ? 占位且绝不猜、只输出 JSON。
/// 判读规则只放在 <see cref="System"/> 常量里，用户消息只带一句指令。
/// </summary>
public static class RosterMatchPrompt
{
    /// <summary>系统提示：钉死「只读姓名 / 学号、? 占位不猜、只输出 JSON」的要求，且以 JSON 要求结尾。</summary>
    public const string System = """
        你正在读取一张作业扫描件的局部裁切图，里面只有老师框选的姓名与学号区域。

        规则：
        1. 只转录图里的学生姓名与学号；不要读取、转录或描述题目与作答内容等其他信息。
        2. 看不清的单个字符用 ? 占位，绝不猜测或补全；完全读不出的字段填 null。
        3. 姓名按原样转录，不要增删任何字；学号按原样转录数字（保留前导零）。
        4. ambiguous 为 true 表示你无法确定读到的内容；reason 用一句话说明读数情况。

        输出 JSON 必须包含以下键：
        {"name": "学生姓名，读不出填 null", "student_number": "学号数字，读不出填 null", "confidence": 0.0到1.0, "ambiguous": false, "reason": "一句话说明"}

        只输出一个 JSON 对象，不要任何解释、不要 Markdown 代码块。
        """;

    public static string BuildUser() =>
        "请读取截图里的学生姓名与学号，看不清的字符用 ? 占位，只输出一个 JSON 对象。";
}
