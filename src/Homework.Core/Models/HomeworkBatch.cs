using Homework.Core;
using Homework.Core.Grading;
using Homework.Core.Persistence;
using Homework.Core.Recognition;
using Homework.Core.Roster;
using TeachCraft.Roster;

namespace Homework.Core.Models;

/// <summary>
/// 辑册批次聚合：名单、页、匹配与生命周期的唯一入口。
/// <para>
/// 不变量：页顺序由 Index 表达且始终密集；UnknownLabel 单调分配、永不重编号；
/// 只有 Editing 态可改动；提交前必须每页都已匹配且至少有一页。
/// </para>
/// </summary>
public sealed class HomeworkBatch
{
    private readonly List<HomeworkClass> _classes = [];
    private readonly List<HomeworkStudent> _students = [];
    private readonly List<HomeworkPage> _pages = [];
    private readonly Dictionary<Guid, HomeworkPage> _removedPages = [];
    private readonly List<string> _warnings = [];
    private int _unknownCounter;

    private HomeworkBatch(Guid id, string name, HomeworkBatchState state)
    {
        Id = id;
        Name = name;
        State = state;
    }

    public static HomeworkBatch Create(string name) =>
        new(Guid.NewGuid(), name, HomeworkBatchState.Editing);

    public Guid Id { get; }
    public string Name { get; private set; }
    public HomeworkBatchState State { get; private set; }

    /// <summary>本机归档最近一次落盘时间；只用于首页排序与展示。</summary>
    public DateTimeOffset UpdatedAt { get; internal set; } = DateTimeOffset.Now;

    /// <summary>
    /// 本实例所基于的磁盘归档版本号（0 = 还没落过盘 / 旧格式归档）。
    /// <see cref="Snapshot"/> 在它上面加一；真正写盘成功后由调用方 <see cref="MarkSaved"/> 跟上。
    /// 存储层只接受「磁盘版本 + 1」的写入，所以读档之后被别的进程写过就会在保存时被拒绝（审计 P1-1）。
    /// </summary>
    public long Revision { get; private set; }

    /// <summary>记录「这份快照已经写进磁盘」；只前进，不回退。</summary>
    public void MarkSaved(long revision)
    {
        if (revision > Revision) Revision = revision;
    }

    /// <summary>
    /// 本批次名单引用的名单库版本；null 表示名单不是从名单库来的（文件导入 / 粘贴 / 共享名单 / 还没有名单）。
    /// 只记「哪一份、哪一版」：名单库之后怎么改，这份名单都不会跟着变。
    /// </summary>
    public RosterLink? RosterLink { get; private set; }

    /// <summary>登记 / 解除名单库引用（名单本身不变）；只允许在编辑态修改。</summary>
    public void SetRosterLink(RosterLink? link)
    {
        EnsureEditing();
        RosterLink = link;
    }

    /// <summary>本批次所属的「布置作业」模板 Id；null 表示旧版未归类历史批次。</summary>
    public Guid? TemplateId { get; private set; }

    /// <summary>绑定或解除本批次所属的作业模板 Id（仅更新归类元数据，已提交的历史批次也可重新关联，不改任何页/名单/批改结果）。</summary>
    public void SetTemplateId(Guid? templateId)
    {
        TemplateId = templateId == Guid.Empty ? null : templateId;
    }

    /// <summary>重命名本批次（仅更新名称元数据，已提交的历史批次也可改名，不改任何页/名单/批改结果）。</summary>
    public void Rename(string name)
    {
        var trimmed = (name ?? string.Empty).Trim();
        if (trimmed.Length == 0)
            throw new HomeworkException("批次名称不能为空。");
        if (trimmed.Length > 80)
            throw new HomeworkException("批次名称过长（最多 80 个字）。");
        Name = trimmed;
    }

    /// <summary>本批次使用的作文评价留痕与打印设置；null 表示尚未设置。</summary>
    public EssayEvaluationTraceSettings? EssayTraceSettings { get; private set; }

    /// <summary>更新本批次的作文评价留痕设置；只允许在编辑态修改。</summary>
    public void SetEssayTraceSettings(EssayEvaluationTraceSettings? settings)
    {
        EnsureEditing();
        EssayTraceSettings = settings;
    }

    /// <summary>本批次是否包含至少一条已完成深度精批的作文评阅报告。</summary>
    public bool HasAnyEssayEvaluationReport() =>
        _pages.Any(p => p.Kind != HomeworkPageKind.EssayEvaluation
                        && p.Grading is { Count: > 0 }
                        && p.Grading.Values.Any(r => r.EssayReport is not null));

    /// <summary>某学生已匹配的原始作业页（不含生成的作文评价页，按 Index 升序）。</summary>
    public IReadOnlyList<HomeworkPage> OriginalPagesOf(Guid studentId) =>
        _pages.Where(p => p.StudentId == studentId && p.Kind != HomeworkPageKind.EssayEvaluation).ToList();

    /// <summary>某学生名下已插入的作文评价页（按 Index 升序）。</summary>
    public IReadOnlyList<HomeworkPage> EssayEvaluationPagesOf(Guid studentId) =>
        _pages.Where(p => p.StudentId == studentId && p.Kind == HomeworkPageKind.EssayEvaluation).ToList();

    /// <summary>
    /// 在指定学生最后一张原始作业页之后插入或原地替换其作文评价页。
    /// 旧评价页移入 _removedPages 以支持单步撤销；若 <paramref name="specs"/> 为空则仅移除旧评价页。
    /// </summary>
    public IReadOnlyList<HomeworkPage> ReplaceStudentEssayEvaluationPages(
        Guid studentId,
        IReadOnlyList<EssayInsertedPageSpec> specs)
    {
        EnsureEditing();
        ArgumentNullException.ThrowIfNull(specs);
        if (!_students.Any(s => s.Id == studentId))
            throw new HomeworkException("找不到该学生，无法插入作文评价页。");

        var oldEvalPages = _pages
            .Where(p => p.StudentId == studentId && p.Kind == HomeworkPageKind.EssayEvaluation)
            .ToList();
        foreach (var old in oldEvalPages)
        {
            _pages.Remove(old);
            _removedPages[old.Id] = old;
        }

        if (specs.Count == 0)
        {
            Compact();
            return [];
        }

        var lastOriginalIndex = -1;
        for (var i = 0; i < _pages.Count; i++)
        {
            if (_pages[i].StudentId == studentId && _pages[i].Kind != HomeworkPageKind.EssayEvaluation)
                lastOriginalIndex = i;
        }

        var insertAt = lastOriginalIndex >= 0 ? lastOriginalIndex + 1 : _pages.Count;
        var inserted = new List<HomeworkPage>(specs.Count);
        for (var i = 0; i < specs.Count; i++)
        {
            var spec = specs[i];
            if (string.IsNullOrWhiteSpace(spec.SourcePath) || !File.Exists(spec.SourcePath))
                throw new HomeworkException("生成的作文评价页文件不存在，无法插入。");

            var fullPath = Path.GetFullPath(spec.SourcePath);
            var label = spec.Meta.IsBlankPlaceholder
                ? "背面留白"
                : specs.Count > 1
                    ? $"作文评价({spec.Meta.SheetPageIndex}/{spec.Meta.SheetPageCount})"
                    : "作文评价";

            var created = new HomeworkPage
            {
                Id = Guid.NewGuid(),
                SourcePath = fullPath,
                Kind = HomeworkPageKind.EssayEvaluation,
                SourcePageNumber = Math.Max(1, spec.Meta.SheetPageIndex),
                Index = insertAt + i,
                StudentId = studentId,
                UnknownLabel = label,
                ContentHash = spec.ContentHash ?? string.Empty,
                PixelWidth = Math.Max(1, spec.PixelWidth),
                PixelHeight = Math.Max(1, spec.PixelHeight),
                IsDuplicateHint = false,
                EssayEvaluationMeta = spec.Meta,
            };
            _pages.Insert(insertAt + i, created);
            inserted.Add(created);
        }

        Compact();
        return inserted;
    }

    /// <summary>移除指定学生名下的全部已插入作文评价页（用于撤回学生全部页或清理）。</summary>
    public int RemoveStudentEssayEvaluationPages(Guid studentId)
    {
        EnsureEditing();
        var oldEvalPages = _pages
            .Where(p => p.StudentId == studentId && p.Kind == HomeworkPageKind.EssayEvaluation)
            .ToList();
        if (oldEvalPages.Count == 0) return 0;
        foreach (var old in oldEvalPages)
        {
            _pages.Remove(old);
            _removedPages[old.Id] = old;
        }
        Compact();
        return oldEvalPages.Count;
    }

    /// <summary>每人应交页数，用于判断谁还缺页；默认 1 页。</summary>
    public int ExpectedPagesPerStudent { get; private set; } = 1;
    public IReadOnlyList<HomeworkClass> Classes => _classes;
    public IReadOnlyList<HomeworkStudent> Students => _students;
    /// <summary>按 Index 升序排列。</summary>
    public IReadOnlyList<HomeworkPage> Pages => _pages;
    public IReadOnlyList<string> Warnings => _warnings;

    /// <summary>批次级填涂区域；null 表示尚未框选。</summary>
    public NormalizedRect? FillInRegion { get; private set; }

    /// <summary>
    /// 老师框选的姓名 / 学号区域（归一化），供 AI 匹配裁切用；null 表示尚未框选。
    /// 位置由老师手动框选，Core 不写死；不参与撤销快照。
    /// </summary>
    public NormalizedRect? MatchRegion { get; private set; }

    /// <summary>填涂列数；null 表示按名单自动推断。</summary>
    public int? FillInColumns { get; private set; }

    /// <summary>替换名单并清空全部匹配；同班重复非空学号拒绝，同班同名只记警告。</summary>
    public void LoadRoster(IReadOnlyList<HomeworkClass> classes, IReadOnlyList<HomeworkStudent> students)
    {
        EnsureEditing();

        var seenNumbers = new HashSet<(Guid ClassId, string Number)>();
        foreach (var student in students)
        {
            if (string.IsNullOrWhiteSpace(student.Number)) continue;
            if (!seenNumbers.Add((student.ClassId, student.Number)))
                throw new HomeworkException($"班级内学号「{student.Number}」重复，请检查名单。");
        }

        _classes.Clear();
        _classes.AddRange(classes);
        _students.Clear();
        _students.AddRange(students);

        // 名单整份换掉：原来的名单库引用不再对应任何一版，之后不能拿它去升级。
        RosterLink = null;

        var staleEvalPages = _pages.Where(p => p.Kind == HomeworkPageKind.EssayEvaluation).ToList();
        foreach (var evalPage in staleEvalPages)
        {
            _pages.Remove(evalPage);
            _removedPages[evalPage.Id] = evalPage;
        }

        foreach (var page in _pages)
        {
            page.StudentId = null;
            page.Recognition = null;
            page.Grading = null;
            page.MatchSuggestion = null;
        }
        Compact();

        _warnings.Clear();
        foreach (var group in students.GroupBy(s => (s.ClassId, s.Name)).Where(g => g.Count() > 1))
            _warnings.Add($"班级内存在同名学生「{group.Key.Name}」，请核对。");
    }

    /// <summary>
    /// 把老师确认过的升级方案套到当前批次：延续的学生保留 Id（页匹配与批改结果都还挂在它身上），
    /// 被移除的学生连同页匹配一起清掉，新增的学生补进来；名单顺序按名单库新版本走。
    /// 方案不完整、或升级后班级内学号重复时整批拒绝，名单与页匹配都保持原样。
    /// 返回因此失去匹配的页数。
    /// </summary>
    public int ApplyRosterUpgrade(RosterSnapshot target, RosterUpgradePlan plan)
    {
        EnsureEditing();

        var upgraded = HomeworkRosterLibrary.ApplyUpgrade(_classes, _students, target, plan);

        // 先在副本上校验（与 LoadRoster 同一不变量：班级内非空学号不重复），通过才动真数据。
        var seenNumbers = new HashSet<(Guid ClassId, string Number)>();
        foreach (var student in upgraded.Students)
        {
            if (string.IsNullOrWhiteSpace(student.Number)) continue;
            if (!seenNumbers.Add((student.ClassId, student.Number)))
                throw new HomeworkException($"升级后班级内学号「{student.Number}」重复，当前名单没有改动。");
        }

        var removedIds = upgraded.RemovedStudentIds.ToHashSet();

        _classes.Clear();
        _classes.AddRange(upgraded.Classes);
        _students.Clear();
        _students.AddRange(upgraded.Students);

        var staleEvalPages = _pages
            .Where(p => p.Kind == HomeworkPageKind.EssayEvaluation && p.StudentId is { } sid && removedIds.Contains(sid))
            .ToList();
        foreach (var evalPage in staleEvalPages)
        {
            _pages.Remove(evalPage);
            _removedPages[evalPage.Id] = evalPage;
        }

        var unmatched = 0;
        foreach (var page in _pages)
        {
            if (page.StudentId is not { } studentId || !removedIds.Contains(studentId)) continue;
            page.StudentId = null;
            // 与 LoadRoster 同一口径：指向已移除学生的识别与批改结果一并清掉，不能留幽灵结果。
            page.Recognition = null;
            page.Grading = null;
            page.MatchSuggestion = null;
            unmatched++;
        }
        if (staleEvalPages.Count > 0) Compact();

        // 已删除的页仍留在批次里（删除可撤销），它们身上的匹配同样不能指向已移除的学生。
        foreach (var page in _removedPages.Values)
        {
            if (page.StudentId is not { } studentId || !removedIds.Contains(studentId)) continue;
            page.StudentId = null;
            page.Recognition = null;
            page.Grading = null;
            page.MatchSuggestion = null;
        }

        RosterLink = target.ToLink();
        RebuildWarnings();
        return unmatched;
    }

    /// <summary>
    /// 加入一页。同一完整路径（忽略大小写）+ 同一页码视为重复而拒绝；路径必须存在。
    /// 内容哈希与更早的页相同只在后一页打提示，不阻断。
    /// </summary>
    public bool TryAddPage(
        string sourcePath,
        HomeworkPageKind kind,
        int sourcePageNumber,
        string contentHash,
        int width,
        int height,
        out HomeworkPage? page,
        out string? error)
    {
        EnsureEditing();
        page = null;
        error = null;

        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
        {
            error = "源文件不存在，无法加入。";
            return false;
        }

        var fullPath = Path.GetFullPath(sourcePath);
        if (_pages.Any(p => IsSameSource(p, fullPath, sourcePageNumber)))
        {
            error = "这一页已经加入过，不能重复加入。";
            return false;
        }

        var resurrected = _removedPages.Values.FirstOrDefault(p => IsSameSource(p, fullPath, sourcePageNumber));
        if (resurrected is not null)
        {
            _removedPages.Remove(resurrected.Id);
            resurrected.StudentId = null;
            resurrected.Recognition = null;
            resurrected.Grading = null;
            resurrected.FillInRegionOverride = null;
            resurrected.MatchSuggestion = null;
            resurrected.Index = _pages.Count;
            _pages.Add(resurrected);
            page = resurrected;
            return true;
        }

        var isDuplicateHint = !string.IsNullOrEmpty(contentHash) &&
                              _pages.Any(p => string.Equals(p.ContentHash, contentHash, StringComparison.Ordinal));

        var created = new HomeworkPage
        {
            Id = Guid.NewGuid(),
            SourcePath = fullPath,
            Kind = kind,
            SourcePageNumber = sourcePageNumber,
            Index = _pages.Count,
            StudentId = null,
            UnknownLabel = $"未知{++_unknownCounter}",
            ContentHash = contentHash ?? string.Empty,
            PixelWidth = width,
            PixelHeight = height,
            IsDuplicateHint = isDuplicateHint,
        };
        _pages.Add(created);
        page = created;
        return true;
    }

    /// <summary>把一页匹配给学生。手动匹配是最终决定，清掉可能存在的 AI 建议标记。</summary>
    public void Match(Guid pageId, Guid studentId)
    {
        EnsureEditing();
        var page = FindPage(pageId) ?? throw new HomeworkException("找不到这一页，无法匹配。");
        if (!_students.Any(s => s.Id == studentId))
            throw new HomeworkException("找不到该学生，无法匹配。");
        page.StudentId = studentId;
        page.MatchSuggestion = null;
    }

    /// <summary>清除一页的匹配，同时清掉 AI 建议标记。</summary>
    public void Unmatch(Guid pageId)
    {
        EnsureEditing();
        var page = FindPage(pageId) ?? throw new HomeworkException("找不到这一页，无法取消匹配。");
        page.StudentId = null;
        page.MatchSuggestion = null;
    }

    /// <summary>
    /// 人工改匹配 / 重新归属的专用入口：
    /// 若页已归属同一学生，仅清理可能残留的 AI 匹配建议并返回 false；
    /// 否则无条件清除旧的填涂识别与 AI 匹配建议（保留批改结果），写入新归属并返回原本是否已匹配。
    /// </summary>
    public bool Rematch(Guid pageId, Guid studentId)
    {
        EnsureEditing();
        var page = FindPage(pageId) ?? throw new HomeworkException("找不到这一页，无法改匹配。");
        if (!_students.Any(s => s.Id == studentId))
            throw new HomeworkException("找不到该学生，无法匹配。");

        if (page.StudentId == studentId)
        {
            if (page.MatchSuggestion is not null)
                page.MatchSuggestion = null;
            return false;
        }

        var wasMatched = page.StudentId is not null;
        page.Recognition = null;
        page.MatchSuggestion = null;
        page.StudentId = studentId;
        return wasMatched;
    }

    /// <summary>删除一页并压紧 Index；UnknownLabel 不重编号。</summary>
    public void DeletePage(Guid pageId)
    {
        EnsureEditing();
        var page = FindPage(pageId) ?? throw new HomeworkException("找不到这一页，无法删除。");
        _pages.Remove(page);
        _removedPages[page.Id] = page;
        Compact();
    }

    /// <summary>移动一页，delta 越界时夹到两端；随后压紧 Index。</summary>
    public void MovePage(Guid pageId, int delta)
    {
        EnsureEditing();
        var page = FindPage(pageId) ?? throw new HomeworkException("找不到这一页，无法移动。");
        var oldIndex = page.Index;
        var newIndex = Math.Clamp(oldIndex + delta, 0, _pages.Count - 1);
        if (newIndex == oldIndex) return;
        _pages.RemoveAt(oldIndex);
        _pages.Insert(newIndex, page);
        Compact();
    }

    /// <summary>某学生已匹配的页（按 Index 升序）。</summary>
    public IReadOnlyList<HomeworkPage> PagesOf(Guid studentId) =>
        _pages.Where(p => p.StudentId == studentId).ToList();

    public int UnmatchedCount => _pages.Count(p => p.StudentId is null);

    public IReadOnlyList<HomeworkPage> UnmatchedPages =>
        _pages.Where(p => p.StudentId is null).ToList();

    /// <summary>名单里还没有任何页的学生。</summary>
    public IReadOnlyList<HomeworkStudent> StudentsWithoutPages
    {
        get
        {
            var counts = CountPagesByStudent();
            return _students.Where(s => !counts.ContainsKey(s.Id)).ToList();
        }
    }

    /// <summary>已匹配页数少于应交页数的学生。</summary>
    public IReadOnlyList<HomeworkStudent> IncompleteStudents
    {
        get
        {
            var counts = CountPagesByStudent();
            return _students.Where(s => counts.GetValueOrDefault(s.Id) < ExpectedPagesPerStudent).ToList();
        }
    }

    /// <summary>所有缺页学生合计还差多少页。</summary>
    public int MissingPageCount
    {
        get
        {
            var counts = CountPagesByStudent();
            var missing = 0;
            foreach (var student in _students)
            {
                var have = counts.GetValueOrDefault(student.Id);
                if (have < ExpectedPagesPerStudent) missing += ExpectedPagesPerStudent - have;
            }

            return missing;
        }
    }

    /// <summary>
    /// 每个学生已匹配的页数：一次遍历页表建索引。
    /// 旧实现三个属性各自对每个学生扫一遍全部页，是 O(学生 × 页)——3000 人 × 12000 页 ≈ 3600 万次比较，
    /// 每轮刷新与每次导出计划都会调用（审计 P3-16）。
    /// </summary>
    private Dictionary<Guid, int> CountPagesByStudent()
    {
        var counts = new Dictionary<Guid, int>();
        foreach (var page in _pages)
        {
            if (page.Kind == HomeworkPageKind.EssayEvaluation) continue;
            if (page.StudentId is not { } studentId) continue;
            counts[studentId] = counts.TryGetValue(studentId, out var count) ? count + 1 : 1;
        }

        return counts;
    }

    /// <summary>设置每人应交页数；只允许在编辑态修改。</summary>
    public void SetExpectedPages(int pages)
    {
        EnsureEditing();
        if (pages is < 1 or > 99)
            throw new HomeworkException("每人应交页数必须在 1 到 99 之间。");
        ExpectedPagesPerStudent = pages;
    }

    /// <summary>设置一页的识别结果；传 null 表示清除该页识别。未知页拒绝。</summary>
    public void SetRecognition(Guid pageId, PageRecognition? recognition)
    {
        EnsureEditing();
        var page = FindPage(pageId) ?? throw new HomeworkException("找不到这一页，无法记录识别结果。");
        page.Recognition = recognition;
    }

    /// <summary>清空全部页的识别结果。</summary>
    public void ClearRecognitions()
    {
        EnsureEditing();
        foreach (var page in _pages) page.Recognition = null;
    }

    /// <summary>设置一页的逐题批改结果；整份替换，不就地改内层字典。未知页拒绝。</summary>
    public void SetGrading(Guid pageId, IReadOnlyDictionary<string, GradingResult> results)
    {
        EnsureEditing();
        var page = FindPage(pageId) ?? throw new HomeworkException("找不到这一页，无法记录批改结果。");
        page.Grading = results;
    }

    /// <summary>读取一页的逐题批改结果；尚未批改时返回 null。未知页拒绝。</summary>
    public IReadOnlyDictionary<string, GradingResult>? GradingsOf(Guid pageId)
    {
        EnsureEditing();
        var page = FindPage(pageId) ?? throw new HomeworkException("找不到这一页，无法读取批改结果。");
        return page.Grading;
    }

    /// <summary>清空全部页的批改结果。</summary>
    public void ClearGradings()
    {
        EnsureEditing();
        foreach (var page in _pages) page.Grading = null;
    }

    /// <summary>设置批次级填涂区域；传 null 表示清除。值变化时清空所有未设单页覆盖的页的识别结果。</summary>
    public void SetFillInRegion(NormalizedRect? region)
    {
        EnsureEditing();
        if (FillInRegion == region) return;
        FillInRegion = region;
        foreach (var page in _pages)
        {
            if (page.FillInRegionOverride is null)
                page.Recognition = null;
        }
    }

    /// <summary>设置或清除单页填涂区域覆盖；值变化时清空该页识别结果并返回 true。</summary>
    public bool SetPageFillInRegionOverride(Guid pageId, NormalizedRect? region)
    {
        EnsureEditing();
        var page = FindPage(pageId) ?? throw new HomeworkException("找不到这一页，无法设置单页识别区域。");
        if (page.FillInRegionOverride == region) return false;
        page.FillInRegionOverride = region;
        page.Recognition = null;
        return true;
    }

    /// <summary>清除批次级填涂区域与全部单页覆盖，并清空受影响页的识别结果；原本全为空时返回 false。</summary>
    public bool ClearAllFillInRegions()
    {
        EnsureEditing();
        var hadBatchRegion = FillInRegion is not null;
        var hadAnyOverride = _pages.Any(p => p.FillInRegionOverride is not null);
        if (!hadBatchRegion && !hadAnyOverride) return false;

        foreach (var page in _pages)
        {
            var hasOverride = page.FillInRegionOverride is not null;
            if (hasOverride)
                page.FillInRegionOverride = null;
            if (hasOverride || hadBatchRegion)
                page.Recognition = null;
        }

        FillInRegion = null;
        return true;
    }

    /// <summary>设置老师框选的姓名 / 学号区域（AI 匹配裁切用）；传 null 表示清除。坐标越界夹回 0..1。</summary>
    public void SetMatchRegion(NormalizedRect? region)
    {
        EnsureEditing();
        MatchRegion = region?.Clamp();
    }

    /// <summary>记录 / 清除一页的 AI 匹配建议；传 null 表示清除。未知页拒绝。</summary>
    public void SetMatchSuggestion(Guid pageId, PageMatchSuggestion? suggestion)
    {
        EnsureEditing();
        var page = FindPage(pageId) ?? throw new HomeworkException("找不到这一页，无法记录 AI 匹配建议。");
        page.MatchSuggestion = suggestion;
    }

    /// <summary>设置填涂列数；null 表示自动，显式值必须在 1 到 12 之间。值变化时清空全部页识别结果。</summary>
    public void SetFillInColumns(int? columns)
    {
        EnsureEditing();
        if (columns.HasValue && (columns.Value < FillInOptions.MinColumns || columns.Value > FillInOptions.MaxColumns))
            throw new HomeworkException($"填涂列数必须在 {FillInOptions.MinColumns} 到 {FillInOptions.MaxColumns} 之间。");
        if (FillInColumns == columns) return;
        FillInColumns = columns;
        foreach (var page in _pages) page.Recognition = null;
    }

    /// <summary>该页实际使用的填涂区域：单页覆盖优先于批次区域。</summary>
    public NormalizedRect? EffectiveFillInRegion(HomeworkPage page) =>
        page.FillInRegionOverride ?? FillInRegion;

    /// <summary>
    /// 按名单推断列数：取非空且全为数字的学号中最长的位数，夹到 1..12；
    /// 没有合格学号时返回 1。
    /// </summary>
    public int AutoColumns()
    {
        var longest = _students
            .Where(s => !string.IsNullOrEmpty(s.Number) && s.Number.All(char.IsDigit))
            .Select(s => s.Number.Length)
            .DefaultIfEmpty(0)
            .Max();
        return Math.Clamp(longest, FillInOptions.MinColumns, FillInOptions.MaxColumns);
    }

    /// <summary>
    /// 拍下当前页顺序、匹配、识别、批改结果、AI 匹配建议与每人应交页数，供撤销栈使用。
    /// 外层字典每次新建；内层批改字典复用同一引用——快照按引用比较内层，深拷会产生假撤销步。
    /// </summary>
    public BatchEditSnapshot Capture()
    {
        var order = _pages.Select(p => p.Id).ToList();
        var matches = new Dictionary<Guid, Guid?>();
        var recognitions = new Dictionary<Guid, PageRecognition?>();
        var gradings = new Dictionary<Guid, IReadOnlyDictionary<string, GradingResult>?>();
        var suggestions = new Dictionary<Guid, PageMatchSuggestion?>();
        foreach (var page in _pages)
        {
            matches[page.Id] = page.StudentId;
            recognitions[page.Id] = page.Recognition;
            gradings[page.Id] = page.Grading;
            suggestions[page.Id] = page.MatchSuggestion;
        }
        return new BatchEditSnapshot(order, matches, recognitions, gradings, suggestions, ExpectedPagesPerStudent);
    }

    /// <summary>
    /// 恢复页顺序、匹配、识别、批改结果、AI 匹配建议与每人应交页数。快照里的页 / 学生 Id 必须都还存在于本批次，
    /// 否则拒绝；已删除的页仍保留在批次内，因此删除也可以撤销。各维结果按页写回（含 null）；
    /// 应交页数仅在快照显式携带合法值（1..99）时恢复，避免旧快照误改。
    /// </summary>
    public void Restore(BatchEditSnapshot snapshot)
    {
        EnsureEditing();

        var pagesById = _pages.Concat(_removedPages.Values).ToDictionary(p => p.Id);
        foreach (var pageId in snapshot.PageOrder)
            if (!pagesById.ContainsKey(pageId))
                throw new HomeworkException("快照包含已不存在的页，无法恢复。");
        foreach (var pageId in snapshot.Matches.Keys)
            if (!pagesById.ContainsKey(pageId))
                throw new HomeworkException("快照包含已不存在的页，无法恢复。");
        foreach (var pageId in snapshot.Recognitions.Keys)
            if (!pagesById.ContainsKey(pageId))
                throw new HomeworkException("快照包含已不存在的页，无法恢复。");
        foreach (var pageId in snapshot.Gradings.Keys)
            if (!pagesById.ContainsKey(pageId))
                throw new HomeworkException("快照包含已不存在的页，无法恢复。");
        foreach (var pageId in snapshot.MatchSuggestions.Keys)
            if (!pagesById.ContainsKey(pageId))
                throw new HomeworkException("快照包含已不存在的页，无法恢复。");

        var studentIds = _students.Select(s => s.Id).ToHashSet();
        foreach (var studentId in snapshot.Matches.Values)
            if (studentId.HasValue && !studentIds.Contains(studentId.Value))
                throw new HomeworkException("快照包含已不存在的学生，无法恢复。");

        var restored = snapshot.PageOrder.ToHashSet();
        foreach (var page in _pages.Where(p => !restored.Contains(p.Id)))
            _removedPages[page.Id] = page;

        _pages.Clear();
        foreach (var pageId in snapshot.PageOrder)
        {
            var page = pagesById[pageId];
            _removedPages.Remove(page.Id);
            _pages.Add(page);
            page.StudentId = snapshot.Matches.TryGetValue(page.Id, out var studentId) ? studentId : null;
            page.Recognition = snapshot.Recognitions.TryGetValue(page.Id, out var recognition) ? recognition : null;
            page.Grading = snapshot.Gradings.TryGetValue(page.Id, out var grading) ? grading : null;
            page.MatchSuggestion =
                snapshot.MatchSuggestions.TryGetValue(page.Id, out var suggestion) ? suggestion : null;
        }
        if (snapshot.ExpectedPagesPerStudent is int expected and >= 1 and <= 99)
            ExpectedPagesPerStudent = expected;
        Compact();
    }

    /// <summary>提交：必须至少一页且全部已匹配。</summary>
    /// <summary>
    /// 生成可持久化的本机归档快照。只读数据，不改变撤销栈；UpdatedAt 由调用方给出，
    /// 便于存储层与首页按同一时间排序。
    /// </summary>
    public HomeworkBatchSnapshot Snapshot(DateTimeOffset updatedAt)
    {
        UpdatedAt = updatedAt;
        return new HomeworkBatchSnapshot(
            HomeworkBatchSnapshot.CurrentFormatVersion,
            Id,
            Name,
            State,
            ExpectedPagesPerStudent,
            FillInRegion,
            MatchRegion,
            FillInColumns,
            _unknownCounter,
            updatedAt,
            _classes.ToArray(),
            _students.ToArray(),
            _pages
                .OrderBy(p => p.Index)
                .Select(p => new HomeworkPageSnapshot(
                    p.Id,
                    p.SourcePath,
                    p.Kind,
                    p.SourcePageNumber,
                    p.Index,
                    p.StudentId,
                    p.UnknownLabel,
                    p.ContentHash,
                    p.PixelWidth,
                    p.PixelHeight,
                    p.IsDuplicateHint,
                    p.Recognition,
                    p.MatchSuggestion,
                    p.FillInRegionOverride,
                    p.Grading is null ? null : new Dictionary<string, GradingResult>(p.Grading),
                    p.EssayEvaluationMeta))
                .ToArray(),
            // 纯读：不改 Revision。写盘成功由调用方 MarkSaved 跟上，失败时下次快照仍是同一个版本号。
            Revision + 1,
            RosterLink,
            TemplateId,
            EssayTraceSettings);
    }

    /// <summary>
    /// 从本机归档快照恢复批次。页面 Id 与名单 Id 原样保留，撤销栈由调用方重建；
    /// 源文件缺失只写警告，不丢页，避免老师打开归档时整批消失。
    /// </summary>
    public static HomeworkBatch Restore(HomeworkBatchSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot.FormatVersion != HomeworkBatchSnapshot.CurrentFormatVersion)
            throw new HomeworkException("作业归档版本不受支持，请升级知微后再打开。");

        if (snapshot.Classes.Select(c => c.Id).Distinct().Count() != snapshot.Classes.Count)
            throw new HomeworkException("作业归档中存在重复班级，已拒绝加载。");
        if (snapshot.Students.Select(s => s.Id).Distinct().Count() != snapshot.Students.Count)
            throw new HomeworkException("作业归档中存在重复学生，已拒绝加载。");
        if (snapshot.Pages.Select(p => p.Id).Distinct().Count() != snapshot.Pages.Count)
            throw new HomeworkException("作业归档中存在重复页面，已拒绝加载。");

        var batch = new HomeworkBatch(snapshot.Id, snapshot.Name, snapshot.State)
        {
            ExpectedPagesPerStudent = Math.Max(1, snapshot.ExpectedPagesPerStudent),
            FillInRegion = snapshot.FillInRegion,
            MatchRegion = snapshot.MatchRegion,
            FillInColumns = snapshot.FillInColumns,
            UpdatedAt = snapshot.UpdatedAt,
            Revision = snapshot.Revision,
            RosterLink = NormalizeLink(snapshot.RosterLink),
            TemplateId = snapshot.TemplateId == Guid.Empty ? null : snapshot.TemplateId,
            EssayTraceSettings = snapshot.EssayTraceSettings,
        };
        batch._unknownCounter = Math.Max(0, snapshot.UnknownCounter);
        batch._classes.AddRange(snapshot.Classes);
        batch._students.AddRange(snapshot.Students);

        var classIds = batch._classes.Select(c => c.Id).ToHashSet();
        foreach (var student in batch._students)
            if (!classIds.Contains(student.ClassId))
                throw new HomeworkException("作业归档中的学生引用了不存在的班级，已拒绝加载。");

        var studentIds = batch._students.Select(s => s.Id).ToHashSet();
        foreach (var page in snapshot.Pages.OrderBy(p => p.Index))
        {
            if (page.StudentId is { } studentId && !studentIds.Contains(studentId))
                throw new HomeworkException("作业归档中的页面引用了不存在的学生，已拒绝加载。");

            var restored = new HomeworkPage
            {
                Id = page.Id,
                SourcePath = page.SourcePath,
                Kind = page.Kind,
                SourcePageNumber = page.SourcePageNumber,
                UnknownLabel = page.UnknownLabel,
                ContentHash = page.ContentHash,
                PixelWidth = page.PixelWidth,
                PixelHeight = page.PixelHeight,
            };
            restored.Index = page.Index;
            restored.StudentId = page.StudentId;
            restored.IsDuplicateHint = page.IsDuplicateHint;
            restored.Recognition = page.Recognition;
            restored.MatchSuggestion = page.MatchSuggestion;
            restored.FillInRegionOverride = page.FillInRegionOverride;
            restored.Grading = page.Grading;
            restored.EssayEvaluationMeta = page.EssayEvaluationMeta;
            batch._pages.Add(restored);
        }

        batch.Compact();
        batch.RebuildWarnings();
        return batch;
    }

    /// <summary>
    /// 从外部协同进程（如 TeachCraft.Mcp / WorkBuddy）写入的完整归档快照就地同步本批次，
    /// 保持现有实例引用不变以便打开的窗口列表与工作区同步刷新。
    /// </summary>
    public void ApplyExternalSnapshot(HomeworkBatchSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot.Id != Id)
            throw new HomeworkException("外部归档快照与当前批次 Id 不一致，已拒绝同步。");

        var validated = Restore(snapshot);
        Name = validated.Name;
        State = validated.State;
        ExpectedPagesPerStudent = validated.ExpectedPagesPerStudent;
        FillInRegion = validated.FillInRegion;
        MatchRegion = validated.MatchRegion;
        FillInColumns = validated.FillInColumns;
        UpdatedAt = validated.UpdatedAt;
        Revision = validated.Revision;
        RosterLink = validated.RosterLink;
        TemplateId = validated.TemplateId;
        EssayTraceSettings = validated.EssayTraceSettings;
        _unknownCounter = validated._unknownCounter;

        _classes.Clear();
        _classes.AddRange(validated._classes);
        _students.Clear();
        _students.AddRange(validated._students);
        _removedPages.Clear();
        _pages.Clear();
        _pages.AddRange(validated._pages);

        Compact();
        RebuildWarnings();
    }

    private void RebuildWarnings()
    {
        _warnings.Clear();
        foreach (var group in _students.GroupBy(s => (s.ClassId, s.Name)).Where(g => g.Count() > 1))
            _warnings.Add($"班级内存在同名学生：{group.Key.Name}，请核对。");

        var missing = _pages.Count(p => !File.Exists(p.SourcePath));
        if (missing > 0)
            _warnings.Add($"{missing} 页的源文件已不存在，预览或导出可能失败；请重新导入这些页。");
    }

    public void Commit()
    {
        EnsureEditing();
        if (_pages.Count == 0)
            throw new HomeworkException("还没有加入任何页，不能提交。");
        if (UnmatchedCount > 0)
            throw new HomeworkException($"还有 {UnmatchedCount} 页未匹配学生，不能提交。");
        State = HomeworkBatchState.Committed;
    }

    /// <summary>放弃整批。</summary>
    public void Abandon()
    {
        EnsureEditing();
        State = HomeworkBatchState.Abandoned;
    }

    /// <summary>将已提交（已导出过）的批次重新打开编辑，便于补批超时题、改判后再次导出；已放弃的批次不可恢复。</summary>
    public void ReopenForEditing()
    {
        if (State == HomeworkBatchState.Editing) return;
        if (State == HomeworkBatchState.Abandoned)
            throw new HomeworkException("当前批次已放弃，无法重新打开编辑。");
        State = HomeworkBatchState.Editing;
    }

    private void EnsureEditing()
    {
        if (State != HomeworkBatchState.Editing)
            throw new HomeworkException("当前批次已结束编辑，不能修改。");
    }

    /// <summary>
    /// 名单库引用「能用就留、不能用就丢」：编号为空或版本号不是正数时当作没引用，
    /// 绝不让一个坏掉的引用把整份归档判成无法识别——老师的归档不能因此打不开。
    /// </summary>
    private static RosterLink? NormalizeLink(RosterLink? link) =>
        link is null || string.IsNullOrWhiteSpace(link.RosterId) || link.Revision <= 0 ? null : link;

    private HomeworkPage? FindPage(Guid pageId) => _pages.FirstOrDefault(p => p.Id == pageId);

    private static bool IsSameSource(HomeworkPage page, string fullPath, int sourcePageNumber) =>
        page.SourcePageNumber == sourcePageNumber &&
        string.Equals(page.SourcePath, fullPath, StringComparison.OrdinalIgnoreCase);

    private void Compact()
    {
        for (var i = 0; i < _pages.Count; i++) _pages[i].Index = i;
    }
}
