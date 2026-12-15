namespace TeachCraft.Roster;

/// <summary>
/// 名单里的一名学生。字段一律按原文保存：
/// 学号是字符串（<c>0012</c> 的前导零不能被当成数字吃掉），姓名不去重，顺序由所在列表决定。
/// 身高 / 视力 / 成绩是可空数值，其余是文本；认不出的字段留空，不臆造。
/// </summary>
public sealed record RosterEntry(
    string Name,
    string Number = "",
    string Gender = "",
    double? Height = null,
    double? Vision = null,
    double? Score = null,
    string Notes = "",
    string OriginalGroup = "")
{
    /// <summary>姓名去掉首尾空白后的样子；空姓名不是合法条目。</summary>
    public string CleanName => Name.Trim();

    /// <summary>学号去首尾空白后的样子（**不去前导零**）。</summary>
    public string CleanNumber => Number.Trim();

    public bool HasNumber => CleanNumber.Length > 0;

    /// <summary>性别只存「男」「女」或空串（未知），不猜。</summary>
    public static string NormalizeGender(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;

        var text = value.Trim().Replace(" ", string.Empty).Replace("　", string.Empty).ToLowerInvariant();
        return text switch
        {
            "男" or "男生" or "m" or "male" or "boy" => "男",
            "女" or "女生" or "f" or "female" or "girl" => "女",
            _ => string.Empty,
        };
    }

    /// <summary>
    /// 与旧条目逐字段比较，产出给老师看的变更描述（只列真正变了的字段）。
    /// <paramref name="previous"/> 是旧版本里的那条，描述写成「旧 → 新」。
    /// </summary>
    public IReadOnlyList<string> DescribeChangesAgainst(RosterEntry previous)
    {
        ArgumentNullException.ThrowIfNull(previous);

        var changes = new List<string>();
        if (!string.Equals(CleanName, previous.CleanName, StringComparison.Ordinal))
            changes.Add($"姓名：{Show(previous.CleanName)} → {Show(CleanName)}");
        if (!string.Equals(CleanNumber, previous.CleanNumber, StringComparison.Ordinal))
            changes.Add($"学号：{Show(previous.CleanNumber)} → {Show(CleanNumber)}");
        if (!string.Equals(NormalizeGender(Gender), NormalizeGender(previous.Gender), StringComparison.Ordinal))
            changes.Add($"性别：{Show(NormalizeGender(previous.Gender), "未知")} → {Show(NormalizeGender(Gender), "未知")}");
        if (!SameNumber(Height, previous.Height)) changes.Add($"身高：{Show(previous.Height)} → {Show(Height)}");
        if (!SameNumber(Vision, previous.Vision)) changes.Add($"视力：{Show(previous.Vision)} → {Show(Vision)}");
        if (!SameNumber(Score, previous.Score)) changes.Add($"成绩：{Show(previous.Score)} → {Show(Score)}");
        if (!string.Equals(Notes.Trim(), previous.Notes.Trim(), StringComparison.Ordinal))
            changes.Add($"备注：{Show(previous.Notes)} → {Show(Notes)}");
        if (!string.Equals(OriginalGroup.Trim(), previous.OriginalGroup.Trim(), StringComparison.Ordinal))
            changes.Add($"原小组：{Show(previous.OriginalGroup)} → {Show(OriginalGroup)}");

        return changes;
    }

    private static bool SameNumber(double? left, double? right)
    {
        if (left is null || right is null) return left is null && right is null;
        return Math.Abs(left.Value - right.Value) < 0.0001;
    }

    private static string Show(string? value, string empty = "（空）") =>
        string.IsNullOrWhiteSpace(value) ? empty : value.Trim();

    private static string Show(double? value) =>
        value is null ? "（空）" : value.Value.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
}

/// <summary>
/// 一份名单的**某个具体版本**。应用引用名单时拿到的就是它：
/// 名单库之后怎么改，这份快照都不会跟着变。
/// </summary>
public sealed record RosterSnapshot(
    string RosterId,
    int Revision,
    string Name,
    string ClassName,
    DateTimeOffset UpdatedAtUtc,
    IReadOnlyList<RosterEntry> Entries,
    string Note = "")
{
    public int EntryCount => Entries.Count;

    public RosterLink ToLink() => new(RosterId, Revision, Name, ClassName);
}

/// <summary>
/// 应用侧保存的引用：指向某个名单的某个具体版本。
/// 名单名称只是显示用，身份永远是 <see cref="RosterId"/>。
/// </summary>
public sealed record RosterLink(string RosterId, int Revision, string RosterName, string ClassName)
{
    public bool IsSameRoster(string rosterId) =>
        !string.IsNullOrWhiteSpace(rosterId)
        && string.Equals(RosterId, rosterId, StringComparison.Ordinal);

    public bool PointsAt(RosterSnapshot snapshot) =>
        snapshot is not null && IsSameRoster(snapshot.RosterId) && snapshot.Revision == Revision;

    /// <summary>
    /// 用应用当前的实际名单拼出「当前版本」的快照，交给升级确认页做差异。
    /// 顺序必须与应用里的名单一致——差异是按索引套用的。
    /// </summary>
    public RosterSnapshot ToSnapshot(IReadOnlyList<RosterEntry> entries, DateTimeOffset? updatedAtUtc = null) =>
        new(RosterId, Revision, RosterName, ClassName, updatedAtUtc ?? DateTimeOffset.UtcNow, entries);
}

/// <summary>名单库里的一份名单（列表用，不含条目）。</summary>
public sealed record RosterSummary(
    string RosterId,
    string Name,
    string ClassName,
    int CurrentRevision,
    int EntryCount,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc);

/// <summary>某个应用登记的「我引用了这份名单的哪个版本」。只在本进程内存里，不落盘。</summary>
public sealed record RosterReference(string AppKey, RosterLink Link, DateTimeOffset ReportedAtUtc);
