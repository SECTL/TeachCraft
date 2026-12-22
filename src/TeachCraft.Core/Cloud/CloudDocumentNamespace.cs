namespace TeachCraft.Core.Cloud;

/// <summary>
/// 一份云端文档集合的键空间。文档键 = <see cref="KeyPrefix"/> + 32 位 hex id，
/// 索引单独一份。两个命名空间互不重叠，归位与名单不会互相覆盖。
/// </summary>
public sealed record CloudDocumentNamespace(string KeyPrefix, string IndexKey, string Kind)
{
    /// <summary>归位日常座位表。文档类型沿用已冻结的 <c>seatgrid.daily</c>。</summary>
    public static CloudDocumentNamespace SeatGrid { get; } =
        new("teachcraft.seatgrid.v1.", "teachcraft.seatgrid.v1.index", "seatgrid.daily");

    /// <summary>共享名单。文档类型沿用已冻结的 <c>teachcraft.roster.v1</c>。</summary>
    public static CloudDocumentNamespace Roster { get; } =
        new("teachcraft.roster.v1.", "teachcraft.roster.v1.index", "teachcraft.roster.v1");

    /// <summary>教室端座位表快照（日常/考场，含座号与学生姓名，经官方 SECTL 云传输）。</summary>
    public static CloudDocumentNamespace ClassroomSeatGrid { get; } =
        new("teachcraft.classroom.seatgrid.v1.", "teachcraft.classroom.seatgrid.v1.index", "classroom.seatgrid.v1");

    /// <summary>教室端单班课程表快照。</summary>
    public static CloudDocumentNamespace ClassroomClassBlock { get; } =
        new("teachcraft.classroom.classblock.v1.", "teachcraft.classroom.classblock.v1.index", "classroom.classblock.v1");

    /// <summary>教室端全年级课表总览快照。</summary>
    public static CloudDocumentNamespace ClassroomGradeWeave { get; } =
        new("teachcraft.classroom.gradeweave.v1.", "teachcraft.classroom.gradeweave.v1.index", "classroom.gradeweave.v1");

    /// <summary>教室端作业提交登记板快照（含各科提交状态与登记时间）。</summary>
    public static CloudDocumentNamespace ClassroomHomeworkBoard { get; } =
        new("teachcraft.classroom.homework.v1.", "teachcraft.classroom.homework.v1.index", "classroom.homework.v1");
}
