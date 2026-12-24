using System;
using System.Collections.Generic;
using System.Linq;
using SeatGrid.Core.Models;
using SeatGrid.Core.Seating;
using TeachCraft.Roster;

namespace SeatGrid.App;

/// <summary>
/// 一份可撤销的座位表状态快照。
///
/// 为什么用整份快照而不是命令对象：归位有 30 来处会改数据的入口（自动排座、拖拽、
/// 平移、镜像、轮转、末尾增删、画布、约束、名单增删改……），每条都写一对 Do/Undo
/// 既容易漏，也容易在「撤销时依赖已被改掉的状态」上出错。快照是 O(座位数 + 人数)
/// 的扁平拷贝，一个班几十到上百人，代价可以忽略；换来的是「任何入口都没有忘记
/// 登记」这条更强的保证——只要变更前调一次 <see cref="SeatUndoStack.Capture"/>。
///
/// 快照里存的是**数据**，不是 ViewModel 对象：学生用 <see cref="Student.Copy"/> 克隆并
/// 保留 Id，座位用它自己的坐标。这样撤销时能整体重建 ViewModel，而不必去猜
/// 哪些派生属性需要重新通知。
/// </summary>
public sealed class SeatStateSnapshot
{
    /// <summary>名单库引用也进快照：撤销「升级 / 套用名单」后，工程仍指向当时那一版。</summary>
    public RosterLink? RosterLibraryLink { get; init; }

    public required SeatChartLayout Layout { get; init; }
    public required SeatChartCanvas Canvas { get; init; }
    public required IReadOnlyList<Student> Students { get; init; }
    public required IReadOnlyDictionary<SeatPosition, Guid> Assignments { get; init; }

    /// <summary>锁定：学生 Id → 座位。</summary>
    public required IReadOnlyDictionary<Guid, SeatPosition> Pins { get; init; }

    public required IReadOnlyList<SeatPairState> Mutex { get; init; }
    public required IReadOnlyList<SeatPairState> Deskmates { get; init; }
    public required IReadOnlyList<SeatPairState> AvoidDeskmates { get; init; }

    /// <summary>区域限制：学生 Id → 允许 / 禁止的排区间。</summary>
    public required IReadOnlyDictionary<Guid, SeatZoneState> Zones { get; init; }

    /// <summary>
    /// 显示样式：配色、字号、加粗、讲台间距等。**必须进快照**——
    /// 「恢复默认样式」走 RecordChange，但样式字段原先不在快照里，撤销后颜色仍是默认值，
    /// 看起来像撤销没生效。
    /// </summary>
    public required SeatStyleState Style { get; init; }

    /// <summary>
    /// 拍照时是否处在考场模式，以及（在考场里时）那份考场安排。
    ///
    /// 考场不是一个普通字段：它把 <c>CurrentLayout</c> 整体换成 <c>_examPlan.Layout</c>，
    /// 而 <c>Layout</c> 记的是**当时界面上的**布局。不记这个标志，撤销「进入考场模式」
    /// 只会还原座位与布局，`IsExamMode` 仍是 true，界面继续按考场画——
    /// 撤销看起来没生效。
    /// </summary>
    public bool IsExam { get; init; }

    /// <summary>考场安排；只有 <see cref="IsExam"/> 为真时才有值。</summary>
    public ExamPlanSnapshot? Exam { get; init; }

    /// <summary>
    /// 考场快照携带的**日常侧**数据；只有 <see cref="IsExam"/> 为真时才有值。
    ///
    /// 为什么需要它：考场态快照（<c>IsExam=true</c>）里 <see cref="Layout"/> 与
    /// <see cref="Assignments"/> 记的都是考场那一份，日常座位只存在于 EnterExamMode
    /// 的 before 快照里。一旦用户进了考场、改了一笔、再撤销，栈顶换成了考场态快照，
    /// 日常侧就再也找不回来——「返回日常座位」静默失效。
    ///
    /// 独立可空字段而不是塞进 <see cref="ExamPlanSnapshot"/>：那是考场侧的结构，
    /// 日常侧不该跟着它一起重建。可空且不设 required，旧测试的 Snapshot() 工厂
    /// 不需要改动。
    /// </summary>
    public DailySideSnapshot? DailySide { get; init; }

    /// <summary>这一步做了什么，供状态栏显示「已撤销：自动排座」。</summary>
    public required string Label { get; init; }

    /// <summary>
    /// 内容相等，不含 Label。拖一次滑块会连发几十次变更，
    /// 用内容比对把它们合成一步，否则 Ctrl+Z 要按几十次才退得回去。
    /// </summary>
    public bool ContentEquals(SeatStateSnapshot? other)
    {
        if (other is null) return false;

        if (Layout.Groups != other.Layout.Groups ||
            Layout.Rows != other.Layout.Rows ||
            Layout.Columns != other.Layout.Columns) return false;

        if (Students.Count != other.Students.Count) return false;
        for (var i = 0; i < Students.Count; i++)
        {
            var a = Students[i];
            var b = other.Students[i];
            if (a.Id != b.Id || a.Name != b.Name || a.Gender != b.Gender ||
                a.Number != b.Number || a.Height != b.Height || a.Vision != b.Vision ||
                a.Score != b.Score || a.Notes != b.Notes || a.OriginalGroup != b.OriginalGroup)
                return false;
        }

        if (Assignments.Count != other.Assignments.Count) return false;
        foreach (var (position, id) in Assignments)
            if (!other.Assignments.TryGetValue(position, out var otherId) || otherId != id) return false;

        if (Pins.Count != other.Pins.Count) return false;
        foreach (var (id, seat) in Pins)
            if (!other.Pins.TryGetValue(id, out var otherSeat) || otherSeat != seat) return false;

        if (!PairsEqual(Mutex, other.Mutex)) return false;
        if (!PairsEqual(Deskmates, other.Deskmates)) return false;
        if (!PairsEqual(AvoidDeskmates, other.AvoidDeskmates)) return false;

        if (Zones.Count != other.Zones.Count) return false;
        foreach (var (id, zone) in Zones)
            if (!other.Zones.TryGetValue(id, out var otherZone) || !zone.Equals(otherZone)) return false;

        if (IsExam != other.IsExam) return false;

        // 考场模式下布局本身就是考场布局，上面已比过；座号表由 ExamPlanner 决定，不单独比。

        if (!Style.Equals(other.Style)) return false;

        // 画布：过道集合 + 三条走廊 + 门窗。SeatChartCanvas 自己实现了结构相等。
        return Canvas.Equals(other.Canvas);
    }

    private static bool PairsEqual(IReadOnlyList<SeatPairState> a, IReadOnlyList<SeatPairState> b) =>
        a.Count == b.Count && a.Zip(b).All(p => p.First == p.Second);
}

/// <summary>
/// 显示样式的快照形态。字段与 <c>SeatGridViewModel.ResetStyleCore</c> 触碰的集合一致：
/// 配色九项、字号、加粗、隐藏空座、女生标记、两字姓名加空、组排提示、讲台间距。
/// </summary>
public sealed class SeatStyleState
{
    public required string SeatBackground { get; init; }
    public required string EmptySeatBackground { get; init; }
    public required string SeatText { get; init; }
    public required string SeatBorder { get; init; }
    public required string PodiumBackground { get; init; }
    public required string PodiumText { get; init; }
    public required string GroupLabel { get; init; }
    public required string RowLabel { get; init; }
    public required string FemaleMark { get; init; }
    public required int NameFontSize { get; init; }
    public required bool BoldNames { get; init; }
    public required bool HideEmptySeats { get; init; }
    public required bool MarkFemales { get; init; }
    public required bool SpaceTwoCharNames { get; init; }
    public required bool ShowGroupRowHints { get; init; }
    public required int PodiumGap { get; init; }
    public bool MentorEnabled { get; init; }
    public int MentorSeatIndex { get; init; }

    public bool Equals(SeatStyleState? other) =>
        other is not null &&
        SeatBackground == other.SeatBackground &&
        EmptySeatBackground == other.EmptySeatBackground &&
        SeatText == other.SeatText &&
        SeatBorder == other.SeatBorder &&
        PodiumBackground == other.PodiumBackground &&
        PodiumText == other.PodiumText &&
        GroupLabel == other.GroupLabel &&
        RowLabel == other.RowLabel &&
        FemaleMark == other.FemaleMark &&
        NameFontSize == other.NameFontSize &&
        BoldNames == other.BoldNames &&
        HideEmptySeats == other.HideEmptySeats &&
        MarkFemales == other.MarkFemales &&
        SpaceTwoCharNames == other.SpaceTwoCharNames &&
        ShowGroupRowHints == other.ShowGroupRowHints &&
        PodiumGap == other.PodiumGap &&
        MentorEnabled == other.MentorEnabled &&
        MentorSeatIndex == other.MentorSeatIndex;
}

/// <summary>约束里的一对（互斥 / 结对 / 上期同桌）。与 Core 的 StudentPair 同构，但可序列化比较。</summary>
public readonly record struct SeatPairState(Guid A, Guid B);

/// <summary>区域限制的快照形态：允许 / 禁止的矩形列表。</summary>
public sealed class SeatZoneState
{
    public required IReadOnlyList<SeatRect> Allowed { get; init; }
    public required IReadOnlyList<SeatRect> Denied { get; init; }

    public bool IsEmpty => Allowed.Count == 0 && Denied.Count == 0;

    public StudentZone ToZone() => new(Allowed.ToList(), Denied.ToList());

    public bool Equals(SeatZoneState? other)
    {
        if (other is null) return false;
        return Allowed.SequenceEqual(other.Allowed) && Denied.SequenceEqual(other.Denied);
    }
}

/// <summary>
/// 撤销 / 重做栈。
///
/// 语义与老师对「撤销」的预期一致：
/// - **超出上限时从最老的一端丢**（保留最近的 N 步），而不是停止记录——
///   停止记录意味着「按了没反应」，比丢最老的一步更让人困惑。
/// - **内容没变就不入栈**：滑块连发、重复点击同一按钮都不该占一步。
/// - **撤销后新的改动清空重做栈**（标准编辑器语义），否则重做会把两条分叉揉在一起。
/// - 撤销 / 重做自身不入栈。
/// </summary>
public sealed class SeatUndoStack
{
    /// <summary>默认 100 步。一个班一周的编辑远远不到，但足够撤回一次误操作。</summary>
    public const int DefaultCapacity = 100;

    private readonly List<SeatStateSnapshot> _undo = new();
    private readonly List<SeatStateSnapshot> _redo = new();
    private readonly int _capacity;

    public SeatUndoStack(int capacity = DefaultCapacity)
    {
        _capacity = Math.Max(1, capacity);
    }

    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;

    public int UndoCount => _undo.Count;
    public int RedoCount => _redo.Count;

    /// <summary>下一步撤销会退回的标签（「自动排座」），供按钮悬浮提示。</summary>
    public string? NextUndoLabel => _undo.Count > 0 ? _undo[^1].Label : null;

    public string? NextRedoLabel => _redo.Count > 0 ? _redo[^1].Label : null;

    /// <summary>
    /// 记一步。<paramref name="before"/> 是**变更前**的状态，<paramref name="label"/> 说明这次做了什么。
    ///
    /// 变更前的状态与栈顶内容相同就整个跳过：那意味着上一次所谓「变更」其实什么都没改
    /// （滑块同一档位连发、点了没反应的按钮）。跳过而不是覆盖栈顶——栈顶是上一步的真实
    /// 起点，覆盖它会让那一步撤不回去。
    ///
    /// 注意这条守卫能挡住的只是「连续两次 before 相同」的情形（第一次入栈、第二次命中）；
    /// 真实变更之后的第一次假编辑仍会入栈一次。要彻底消除空转步骤，得让调用方同时持有
    /// before 与 after 并在此之外比对——滑块路径已经这么做了（见
    /// `SeatGridViewModel.EndInteractiveLayoutChange`）。**不要**在没有替代机制的前提下
    /// 删掉这道守卫：无变化操作会逐次清空重做栈。
    /// </summary>
    public void Push(SeatStateSnapshot before, string label)
    {
        if (_undo.Count > 0 && _undo[^1].ContentEquals(before)) return;

        _undo.Add(before);
        if (_undo.Count > _capacity) _undo.RemoveAt(0);
        _redo.Clear();
    }

    /// <summary>
    /// 撤销：把 <paramref name="current"/> 压进重做栈，返回要恢复的状态。
    /// 没有可撤销的步骤时返回 null。
    /// </summary>
    public SeatStateSnapshot? Undo(SeatStateSnapshot current)
    {
        if (_undo.Count == 0) return null;

        var previous = _undo[^1];
        _undo.RemoveAt(_undo.Count - 1);
        _redo.Add(current);
        return previous;
    }

    /// <summary>重做：把 <paramref name="current"/> 压回撤销栈，返回要恢复的状态。</summary>
    public SeatStateSnapshot? Redo(SeatStateSnapshot current)
    {
        if (_redo.Count == 0) return null;

        var next = _redo[^1];
        _redo.RemoveAt(_redo.Count - 1);
        _undo.Add(current);
        return next;
    }

    public void Clear()
    {
        _undo.Clear();
        _redo.Clear();
    }
}

/// <summary>
/// 考场快照里的日常侧：进考场前的日常布局、座位、设置与标题。
///
/// 只留重建 <c>_dailySnapshot</c> 所需的东西。座位按学生 Id 记，恢复时换回当前
/// ViewModel 实例（与撤销的其他路径同一套做法，新造会让选中状态脱钩）。
/// </summary>
public sealed class DailySideSnapshot
{
    public required SeatChartLayout Layout { get; init; }
    public required IReadOnlyDictionary<SeatPosition, Guid> Assignments { get; init; }
    public required SeatChartSettings Settings { get; init; }
    public required string Title { get; init; }
}

/// <summary>
/// 考场安排的快照。只留重建所需的东西：布局、谁坐哪、座号与备注。
/// 与 <see cref="ExamPlan"/> 分开是因为那个类型带着 <c>Student</c> 引用，
/// 而快照里学生是按 Id 记的（撤销时再换回当前实例）。
/// </summary>
public sealed class ExamPlanSnapshot
{
    public required SeatChartLayout Layout { get; init; }
    public required IReadOnlyDictionary<SeatPosition, Guid> Assignments { get; init; }
    public required IReadOnlyDictionary<SeatPosition, int> SeatNumbers { get; init; }
    public required IReadOnlyList<string> Notes { get; init; }

    public SeatGrid.Core.Exam.ExamPlan ToExamPlan(IReadOnlyDictionary<Guid, Student> byId)
    {
        var assignments = new Dictionary<SeatPosition, Student>();
        foreach (var (position, id) in Assignments)
            if (byId.TryGetValue(id, out var student)) assignments[position] = student;

        return new SeatGrid.Core.Exam.ExamPlan(
            Layout, assignments, new Dictionary<SeatPosition, int>(SeatNumbers), Notes.ToList());
    }
}
