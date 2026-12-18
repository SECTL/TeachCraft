using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Homework.Core.Models;
using Homework.Core.Persistence;
using Homework.Core.Recognition;
using RetryBook.Core;
using RetryBook.Core.Cropping;
using RetryBook.Core.Export;
using RetryBook.Core.Models;
using RetryBook.Core.Persistence;
using RetryBook.Core.Roster;
using RetryBook.Core.Sheets;
using SkiaSharp;
using TeachCraft.Roster;
using TeachCraft.Shared;

namespace RetryBook.App;

/// <summary>来源页（采集页用）：来自辑册归档批次或本机图片 / PDF。</summary>
public sealed class RetrySourcePage
{
    public Guid PageId { get; init; }
    public WrongSourceKind Kind { get; init; }
    public string SourcePath { get; init; } = string.Empty;
    public int SourcePageNumber { get; init; } = 1;
    public Guid? BatchId { get; init; }
    public Guid? StudentId { get; init; }
    public string StudentLabel { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public int PixelWidth { get; init; }
    public int PixelHeight { get; init; }
    public bool IsFromBatch => Kind == WrongSourceKind.HomeworkBatch;
}

/// <summary>来源分组（左栏）：一个辑册批次或「本机导入」。</summary>
public sealed class RetrySourceGroup
{
    public string Title { get; init; } = string.Empty;
    public string Subtitle { get; init; } = string.Empty;
    public bool IsLocalImport { get; init; }
    public IReadOnlyList<RetrySourcePage> Pages { get; init; } = Array.Empty<RetrySourcePage>();
    public int PageCount => Pages.Count;
    public string Header => string.IsNullOrEmpty(Subtitle) ? Title : $"{Title} · {Subtitle}";
}

/// <summary>纸张选项（重练卷页下拉）。</summary>
public sealed record PaperSizeOption(string Label, string Value)
{
    public override string ToString() => Label;
}

/// <summary>错题卡片（错题本页列表用）。</summary>
public sealed class WrongItemRowViewModel : ObservableObject
{
    private bool _isSelectedForSheet;

    public WrongItemRowViewModel(WrongItem item, byte[]? cropPng, string studentSummary, string sourceSummary)
    {
        Item = item;
        CropPng = cropPng;
        StudentSummary = studentSummary;
        SourceSummary = sourceSummary;
    }

    public WrongItem Item { get; }
    public Guid Id => Item.Id;
    public byte[]? CropPng { get; }
    public string StudentSummary { get; }
    public string SourceSummary { get; }
    public string KnowledgePoint => string.IsNullOrWhiteSpace(Item.KnowledgePoint) ? "未分类知识点" : Item.KnowledgePoint;
    public string Subject => Item.Subject;
    public string TagsText => string.Join(" · ", Item.Tags);
    public bool HasTags => Item.Tags.Count > 0;
    public string Note => Item.Note;
    public bool HasNote => !string.IsNullOrWhiteSpace(Item.Note);
    public bool Mastered => Item.Mastered;
    public string StateLabel => Item.Mastered ? "已掌握" : "待重练";

    /// <summary>是否勾选进重练卷；由 <see cref="RetryBookViewModel"/> 在勾选变化时同步。</summary>
    public bool IsSelectedForSheet
    {
        get => _isSelectedForSheet;
        set => SetProperty(ref _isSelectedForSheet, value);
    }
}

/// <summary>知识点分组（错题本页左栏）。</summary>
public sealed class KnowledgeGroupRow
{
    public string Name { get; init; } = string.Empty;
    public int Count { get; init; }
    public string Label => $"{Name}（{Count}）";
}

/// <summary>学生分组（错题本页左栏）。</summary>
public sealed class StudentGroupRow
{
    public Guid? StudentId { get; init; }
    public string Name { get; init; } = string.Empty;
    public int Count { get; init; }
    public string Label => $"{Name}（{Count}）";
}

/// <summary>
/// 「温题 · RetryBook」主视图模型：错题采集（辑册批次 / 本机图片 PDF + 归一化圈选）、
/// 错题本归堆（知识点 / 学生 / 搜索 / 已掌握 / xlsx 导出）、重练卷生成（选错题 + 设置 + 预览 + PDF / 答题卡）。
/// 刻意不引用任何 Avalonia 控件类型，测试里可以直接 new。
/// </summary>
public sealed class RetryBookViewModel : ObservableObject
{
    public const double DipPerPoint = 96d / 72d;
    private const int MaxPreviewPngBytes = 32 * 1024 * 1024;

    private readonly IRetryBookStore _store;
    private readonly IHomeworkBatchStore? _homeworkBatches;
    private readonly IRosterLibraryStore? _library;
    private readonly string? _cropRoot;

    private WrongBook _book;
    private readonly Dictionary<Guid, byte[]> _cropCache = new();
    private readonly List<WrongBookSnapshot> _undo = [];
    private readonly List<WrongBookSnapshot> _redo = [];
    private const int UndoCapacity = 100;

    // 采集页状态
    private RetrySourcePage? _selectedSourcePage;
    private NormalizedRect? _selectionRect;
    private byte[]? _pagePreviewPng;
    private int _pagePreviewWidth;
    private int _pagePreviewHeight;
    private double _previewZoom = 100;
    private bool _isLoadingPage;
    private string _formSubject = string.Empty;
    private string _formKnowledgePoint = string.Empty;
    private string _formTags = string.Empty;
    private string _formNote = string.Empty;
    private string _formStudents = string.Empty;

    // 错题本页状态
    private string _bookSearch = string.Empty;
    private string _groupMode = "all";   // all | knowledge | student
    private string? _filterKnowledge;
    private Guid? _filterStudentId;
    private WrongItemRowViewModel? _selectedItem;

    // 重练卷页状态
    private readonly HashSet<Guid> _sheetSelection = new();
    private string _sheetTitle = "错题重练卷";
    private string _sheetSubtitle = string.Empty;
    private decimal? _sheetScore = 5;
    private bool _sheetGroupByKnowledge = true;
    private bool _sheetGenerateAnswerCard;
    private string _sheetPaperSize = "A4Single";
    private byte[]? _sheetPreviewPng;
    private int _sheetPreviewPageCount;
    private int _sheetPreviewPageIndex;

    public RetryBookViewModel(
        IRetryBookStore? store = null,
        IHomeworkBatchStore? homeworkBatches = null,
        IRosterLibraryStore? library = null,
        string? cropRootDirectory = null)
    {
        _store = store ?? new FileRetryBookStore();
        _homeworkBatches = homeworkBatches;
        _library = library;
        _cropRoot = cropRootDirectory;

        _book = LoadOrCreateBook();
        _sheetTitle = $"{_book.Name} · 重练卷";
        RefreshBookView();
        RefreshSources();
        RefreshSheetPreview();
        if (SaveError is not null) SetStatus(SaveError, error: true);
        else SetStatus($"已打开错题本「{_book.Name}」，共 {_book.Items.Count} 条错题。");
    }

    // ----------------------------- 事件 -----------------------------

    /// <summary>卷面预览需要重新渲染（设置或选中的错题变化）。</summary>
    public event Action? SheetPreviewInvalidated;

    /// <summary>采集页选中的源页变了：窗口据此解码并设置预览位图。</summary>
    public event Action? SourcePageChanged;

    // ----------------------------- 错题本 -----------------------------

    public WrongBook Book => _book;

    public Guid BookId => _book.Id;

    public string BookName
    {
        get => _book.Name;
        set
        {
            var trimmed = (value ?? string.Empty).Trim();
            if (trimmed.Length == 0 || trimmed == _book.Name) return;
            Mutate("重命名错题本", () => _book.Rename(trimmed));
            OnPropertyChanged();
        }
    }

    public string BookSubject
    {
        get => _book.Subject;
        set
        {
            var trimmed = (value ?? string.Empty).Trim();
            if (trimmed == _book.Subject) return;
            Mutate("修改学科", () => _book.SetSubject(trimmed));
            OnPropertyChanged();
        }
    }

    public int ItemCount => _book.Items.Count;
    public int MasteredCount => _book.Items.Count(i => i.Mastered);
    public int ReadyCount => _book.Items.Count(i => !i.Mastered);
    public int KnowledgePointCount => _book.Items
        .Select(i => string.IsNullOrWhiteSpace(i.KnowledgePoint) ? "未分类知识点" : i.KnowledgePoint.Trim())
        .Distinct(StringComparer.Ordinal).Count();
    public int LinkedStudentCount => _book.Items.SelectMany(i => i.StudentIds).Distinct().Count();
    public int SourcePageCount => _book.Items
        .Select(i => (i.SourceKind, i.SourcePath.ToLowerInvariant(), i.SourcePageNumber)).Distinct().Count();
    public int RetrySheetCount { get; private set; }
    public bool HasBook => _book.Items.Count > 0;
    public string BookSummary => HasBook
        ? $"{ItemCount} 条错题 · {KnowledgePointCount} 个知识点 · {MasteredCount} 条已掌握"
        : "还没有错题；先到「采集」页圈选一条。";

    // ----------------------------- 采集页：来源 -----------------------------

    public ObservableCollection<RetrySourceGroup> SourceGroups { get; } = new();

    public bool HasSourceGroups => SourceGroups.Count > 0;

    public string SourceSummary => SourceGroups.Count == 0
        ? "还没有来源页：从辑册批次选，或导入本机图片 / PDF。"
        : $"{SourceGroups.Count} 个来源 · {SourceGroups.Sum(g => g.PageCount)} 页";

    private RetrySourceGroup? _selectedGroup;

    public RetrySourceGroup? SelectedSourceGroup
    {
        get => _selectedGroup;
        set
        {
            if (!SetProperty(ref _selectedGroup, value)) return;
            SelectedSourcePage = value?.Pages.FirstOrDefault();
        }
    }

    public RetrySourcePage? SelectedSourcePage
    {
        get => _selectedSourcePage;
        set
        {
            if (!SetProperty(ref _selectedSourcePage, value)) return;
            _selectionRect = null;
            OnPropertyChanged(nameof(SelectionRect));
            OnPropertyChanged(nameof(HasSelection));
            OnPropertyChanged(nameof(CanAddItem));
            OnPropertyChanged(nameof(SelectedPageTitle));
            OnPropertyChanged(nameof(HasSelectedPage));
            PagePreviewPng = null;
            SourcePageChanged?.Invoke();
        }
    }

    public bool HasSelectedPage => _selectedSourcePage is not null;

    public string SelectedPageTitle => _selectedSourcePage is null
        ? "还没有选页面"
        : $"{_selectedSourcePage.DisplayName} · 第 {_selectedSourcePage.SourcePageNumber} 页";

    public byte[]? PagePreviewPng
    {
        get => _pagePreviewPng;
        private set
        {
            if (SetProperty(ref _pagePreviewPng, value)) OnPropertyChanged(nameof(HasPagePreview));
        }
    }

    public bool HasPagePreview => _pagePreviewPng is not null;

    public int PagePreviewWidth
    {
        get => _pagePreviewWidth;
        private set
        {
            if (SetProperty(ref _pagePreviewWidth, value)) NotifyPreviewSize();
        }
    }

    public int PagePreviewHeight
    {
        get => _pagePreviewHeight;
        private set
        {
            if (SetProperty(ref _pagePreviewHeight, value)) NotifyPreviewSize();
        }
    }

    /// <summary>采集页预览缩放百分比（10–400）。</summary>
    public double PreviewZoom
    {
        get => _previewZoom;
        set
        {
            var clamped = PreviewZoomMath.Clamp(value);
            if (!SetProperty(ref _previewZoom, clamped)) return;
            NotifyPreviewSize();
        }
    }

    public double PreviewDisplayWidth => PagePreviewWidth * _previewZoom / 100d;
    public double PreviewDisplayHeight => PagePreviewHeight * _previewZoom / 100d;
    public string PreviewZoomText => PreviewZoomMath.Format(_previewZoom);

    public bool IsLoadingPage
    {
        get => _isLoadingPage;
        private set => SetProperty(ref _isLoadingPage, value);
    }

    public NormalizedRect? SelectionRect
    {
        get => _selectionRect;
        set
        {
            if (!SetProperty(ref _selectionRect, value)) return;
            OnPropertyChanged(nameof(HasSelection));
            OnPropertyChanged(nameof(CanAddItem));
            OnPropertyChanged(nameof(SelectionSummary));
        }
    }

    public bool HasSelection => _selectionRect is { IsUsable: true };

    public bool CanAddItem => _selectedSourcePage is not null && HasSelection;

    public string SelectionSummary => _selectionRect is { IsUsable: true } r
        ? $"选区 {r.Width * 100:0.#}% × {r.Height * 100:0.#}%（x {r.X * 100:0.#}%，y {r.Y * 100:0.#}%）"
        : "在页面上拖拽框选错题区域";

    private void NotifyPreviewSize()
    {
        OnPropertyChanged(nameof(PreviewDisplayWidth));
        OnPropertyChanged(nameof(PreviewDisplayHeight));
        OnPropertyChanged(nameof(PreviewZoomText));
    }

    // ----------------------------- 采集页：表单 -----------------------------

    public string FormSubject
    {
        get => _formSubject;
        set => SetProperty(ref _formSubject, value);
    }

    public string FormKnowledgePoint
    {
        get => _formKnowledgePoint;
        set => SetProperty(ref _formKnowledgePoint, value);
    }

    public string FormTags
    {
        get => _formTags;
        set => SetProperty(ref _formTags, value);
    }

    public string FormNote
    {
        get => _formNote;
        set => SetProperty(ref _formNote, value);
    }

    /// <summary>关联学生（逗号 / 顿号分隔的姓名或学号）；留空 = 全班共性错题。</summary>
    public string FormStudents
    {
        get => _formStudents;
        set => SetProperty(ref _formStudents, value);
    }

    public ObservableCollection<string> KnownStudents { get; } = new();

    public void RefreshSources()
    {
        SourceGroups.Clear();
        var pages = new List<RetrySourcePage>();

        if (_homeworkBatches is not null)
        {
            foreach (var batch in _homeworkBatches.List())
            {
                var studentNames = batch.Students.ToDictionary(s => s.Id, s => s.Name);
                var batchPages = batch.Pages
                    .Where(p => !string.IsNullOrWhiteSpace(p.SourcePath))
                    .Select(p => new RetrySourcePage
                    {
                        PageId = p.Id,
                        Kind = WrongSourceKind.HomeworkBatch,
                        SourcePath = p.SourcePath,
                        SourcePageNumber = Math.Max(1, p.SourcePageNumber),
                        BatchId = batch.Id,
                        StudentId = p.StudentId,
                        StudentLabel = p.StudentId is { } sid && studentNames.TryGetValue(sid, out var name) ? name : "未匹配",
                        DisplayName = string.IsNullOrWhiteSpace(batch.Name) ? "辑册批次" : batch.Name,
                        PixelWidth = p.PixelWidth,
                        PixelHeight = p.PixelHeight,
                    })
                    .ToList();
                if (batchPages.Count > 0)
                {
                    SourceGroups.Add(new RetrySourceGroup
                    {
                        Title = batch.Name,
                        Subtitle = $"辑册归档 · {batchPages.Count} 页",
                        Pages = batchPages,
                    });
                    pages.AddRange(batchPages);
                }
            }
        }

        if (LocalImportPages.Count > 0)
        {
            SourceGroups.Add(new RetrySourceGroup
            {
                Title = "本机导入",
                Subtitle = $"{LocalImportPages.Count} 页",
                IsLocalImport = true,
                Pages = LocalImportPages.ToArray(),
            });
            pages.AddRange(LocalImportPages);
        }

        OnPropertyChanged(nameof(HasSourceGroups));
        OnPropertyChanged(nameof(SourceSummary));
        if (pages.Count > 0 && _selectedSourcePage is null)
            SelectedSourceGroup = SourceGroups[0];
    }

    private readonly List<RetrySourcePage> _localImportPages = new();

    public IReadOnlyList<RetrySourcePage> LocalImportPages => _localImportPages;

    /// <summary>导入本机图片 / PDF：只读源文件，加入采集页列表（不落盘到错题本）。返回加入页数。</summary>
    public int ImportLocalFiles(IReadOnlyList<string> paths, out IReadOnlyList<string> warnings)
    {
        var warns = new List<string>();
        warnings = warns;
        var added = 0;
        if (paths is null || paths.Count == 0) return 0;

        foreach (var path in paths.OrderBy(p => Path.GetFileName(p), StringComparer.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                warns.Add($"找不到文件：{Path.GetFileName(path ?? string.Empty)}，已跳过。");
                continue;
            }
            var ext = Path.GetExtension(path).ToLowerInvariant();
            try
            {
                if (ext == ".pdf")
                {
                    var pageCount = CountPdfPages(path);
                    for (var p = 1; p <= pageCount; p++)
                    {
                        _localImportPages.Add(new RetrySourcePage
                        {
                            PageId = Guid.NewGuid(),
                            Kind = WrongSourceKind.LocalPdf,
                            SourcePath = path,
                            SourcePageNumber = p,
                            DisplayName = Path.GetFileName(path),
                        });
                        added++;
                    }
                }
                else
                {
                    using var decoded = Homework.Core.Pages.PageImageDecoder.DecodePreview(path, 2800);
                    _localImportPages.Add(new RetrySourcePage
                    {
                        PageId = Guid.NewGuid(),
                        Kind = WrongSourceKind.LocalImage,
                        SourcePath = path,
                        SourcePageNumber = 1,
                        DisplayName = Path.GetFileName(path),
                        PixelWidth = decoded.Width,
                        PixelHeight = decoded.Height,
                    });
                    added++;
                }
            }
            catch (Exception ex)
            {
                warns.Add($"{Path.GetFileName(path)}：{ErrorText.Describe(ex, "读取文件")}");
            }
        }

        RefreshSources();
        return added;
    }

    private static int CountPdfPages(string path)
    {
        try
        {
            using var doc = PdfSharp.Pdf.IO.PdfReader.Open(path, PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import);
            return Math.Max(1, doc.PageCount);
        }
        catch (Exception)
        {
            return 1;
        }
    }

    /// <summary>解码当前选中的源页为预览位图（窗口在 UI 线程外调用，再回 UI 线程写入）。</summary>
    public async Task LoadSelectedPagePreviewAsync()
    {
        var page = _selectedSourcePage;
        if (page is null)
        {
            PagePreviewPng = null;
            return;
        }

        IsLoadingPage = true;
        try
        {
            var png = await Task.Run(() =>
            {
                using var decoded = RetryPageDecoder.Decode(page.Kind, page.SourcePath, page.SourcePageNumber);
                return EncodePng(decoded.Bitmap);
            }).ConfigureAwait(true);
            if (!ReferenceEquals(page, _selectedSourcePage)) return;
            var (w, h) = ReadPngSize(png);
            PagePreviewWidth = w;
            PagePreviewHeight = h;
            PagePreviewPng = png;
            var fit = PreviewZoomMath.Fit(w, h, 820, 560);
            PreviewZoom = fit;
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(page, _selectedSourcePage))
            {
                PagePreviewPng = null;
                SetStatus(ErrorText.Describe(ex, "读取页面"), error: true);
            }
        }
        finally
        {
            if (ReferenceEquals(page, _selectedSourcePage)) IsLoadingPage = false;
        }
    }

    /// <summary>把当前选区加入错题本：裁图、落盘、入撤销栈。返回是否成功。</summary>
    public bool AddSelectionToBook()
    {
        var page = _selectedSourcePage;
        var rect = _selectionRect;
        if (page is null || rect is not { IsUsable: true })
        {
            SetStatus("先在页面上框选一块错题区域，再加入错题本。", error: true);
            return false;
        }

        try
        {
            var itemId = Guid.NewGuid();
            var cropBytes = WrongItemCropper.CropFromSource(page.Kind, page.SourcePath, page.SourcePageNumber, rect);
            var studentIds = ResolveStudentIds(FormStudents);
            var item = new WrongItem(
                itemId,
                page.Kind,
                page.SourcePath,
                page.BatchId,
                page.SourcePageNumber,
                rect.Clamp(),
                FormSubject,
                FormKnowledgePoint,
                SplitTags(FormTags),
                studentIds,
                FormNote,
                DateTimeOffset.Now);

            if (_book.Items.Any(existing => WrongItemDedup.IsSame(existing, item)))
            {
                SetStatus("这条错题已经在错题本里了。");
                return false;
            }

            var before = _book.Capture();
            _book.AddItem(item);
            WrongItemCropper.SaveCrop(_book.Id, itemId, cropBytes, _cropRoot);
            _cropCache[itemId] = cropBytes;

            if (!Persist())
            {
                // 保存失败整次回滚（内存与裁图缓存都回到改前）。
                _book.Restore(before);
                _cropCache.Remove(itemId);
                SetStatus("保存错题本失败，这条错题没有加入。", error: true);
                return false;
            }

            PushUndo(before);
            RefreshBookView();
            _selectionRect = null;
            OnPropertyChanged(nameof(SelectionRect));
            OnPropertyChanged(nameof(HasSelection));
            OnPropertyChanged(nameof(CanAddItem));
            SetStatus($"已加入错题本：{(string.IsNullOrWhiteSpace(item.KnowledgePoint) ? "未分类知识点" : item.KnowledgePoint)}。");
            return true;
        }
        catch (Exception ex)
        {
            SetStatus(ErrorText.Describe(ex, "加入错题本"), error: true);
            return false;
        }
    }

    private IReadOnlyList<Guid> ResolveStudentIds(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return Array.Empty<Guid>();
        var tokens = text.Split([',', '，', '、', ';', '；', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(t => t.Trim()).Where(t => t.Length > 0).ToArray();
        if (tokens.Length == 0) return Array.Empty<Guid>();

        var ids = new List<Guid>();
        foreach (var token in tokens)
        {
            // 优先匹配名单库快照里已知的学生标签；匹配不到就生成稳定 Guid（同名 → 同一 Guid）。
            var known = KnownStudentIds.FirstOrDefault(kv =>
                string.Equals(kv.Value, token, StringComparison.OrdinalIgnoreCase));
            if (known.Key != Guid.Empty) ids.Add(known.Key);
            else ids.Add(StableStudentId(token));
        }
        return ids.Distinct().ToArray();
    }

    private readonly Dictionary<Guid, string> KnownStudentIds = new();

    private static Guid StableStudentId(string label)
    {
        var bytes = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("retrybook:" + label.Trim().ToLowerInvariant()));
        return new Guid(bytes.AsSpan(0, 16));
    }

    private static string[] SplitTags(string? text) =>
        string.IsNullOrWhiteSpace(text)
            ? Array.Empty<string>()
            : text.Split([',', '，', '、', ';', '；', ' '], StringSplitOptions.RemoveEmptyEntries)
                .Select(t => t.Trim()).Where(t => t.Length > 0).Distinct(StringComparer.Ordinal).ToArray();

    /// <summary>把名单库快照里的学生加入已知标签（供采集页关联学生自动完成）。</summary>
    public void ApplyRosterSnapshot(RosterSnapshot? snapshot)
    {
        KnownStudentIds.Clear();
        KnownStudents.Clear();
        if (snapshot is not null)
        {
            foreach (var entry in snapshot.Entries)
            {
                var label = RetryBookRosterLibrary.LabelOf(entry);
                if (label.Length == 0) continue;
                KnownStudents.Add(label);
            }
        }
        else
        {
            foreach (var student in _book.Items.SelectMany(i => i.StudentIds).Distinct())
            {
                var label = $"学生 #{student.ToString("N")[..6]}";
                KnownStudents.Add(label);
            }
        }
    }

    // ----------------------------- 视图切换 -----------------------------

    private string _currentView = "collect";

    /// <summary>当前页：collect（采集）/ book（错题本）/ sheet（重练卷）。</summary>
    public string CurrentView
    {
        get => _currentView;
        set
        {
            var normalized = value is "collect" or "book" or "sheet" ? value : "collect";
            if (!SetProperty(ref _currentView, normalized)) return;
            OnPropertyChanged(nameof(IsCollectView));
            OnPropertyChanged(nameof(IsBookView));
            OnPropertyChanged(nameof(IsSheetView));
        }
    }

    public bool IsCollectView => _currentView == "collect";
    public bool IsBookView => _currentView == "book";
    public bool IsSheetView => _currentView == "sheet";

    public void SetView(string view) => CurrentView = view;

    // ----------------------------- 错题本页 -----------------------------

    public ObservableCollection<WrongItemRowViewModel> VisibleItems { get; } = new();
    public ObservableCollection<KnowledgeGroupRow> KnowledgeGroups { get; } = new();
    public ObservableCollection<StudentGroupRow> StudentGroups { get; } = new();

    public string BookSearch
    {
        get => _bookSearch;
        set
        {
            if (!SetProperty(ref _bookSearch, value)) return;
            RefreshBookView();
        }
    }

    public string GroupMode
    {
        get => _groupMode;
        set
        {
            if (!SetProperty(ref _groupMode, value)) return;
            OnPropertyChanged(nameof(IsGroupAll));
            OnPropertyChanged(nameof(IsGroupKnowledge));
            OnPropertyChanged(nameof(IsGroupStudent));
            RefreshBookView();
        }
    }

    public bool IsGroupAll => _groupMode == "all";
    public bool IsGroupKnowledge => _groupMode == "knowledge";
    public bool IsGroupStudent => _groupMode == "student";

    public void SetGroupMode(string mode)
    {
        if (mode is "all" or "knowledge" or "student") GroupMode = mode;
    }

    public string? FilterKnowledge
    {
        get => _filterKnowledge;
        set
        {
            if (!SetProperty(ref _filterKnowledge, value)) return;
            RefreshBookView();
        }
    }

    public Guid? FilterStudentId
    {
        get => _filterStudentId;
        set
        {
            if (!SetProperty(ref _filterStudentId, value)) return;
            RefreshBookView();
        }
    }

    public WrongItemRowViewModel? SelectedItem
    {
        get => _selectedItem;
        set
        {
            if (!SetProperty(ref _selectedItem, value)) return;
            OnPropertyChanged(nameof(HasSelectedItem));
            OnPropertyChanged(nameof(EditKnowledgePoint));
            OnPropertyChanged(nameof(EditSubject));
            OnPropertyChanged(nameof(EditTags));
            OnPropertyChanged(nameof(EditNote));
            OnPropertyChanged(nameof(EditStudents));
            OnPropertyChanged(nameof(EditMastered));
            OnPropertyChanged(nameof(EditCropPng));
        }
    }

    public bool HasSelectedItem => _selectedItem is not null;

    // 右栏编辑字段（绑定到 SelectedItem）
    public string EditKnowledgePoint
    {
        get => _selectedItem?.Item.KnowledgePoint ?? string.Empty;
        set => UpdateSelected(item => item with { KnowledgePoint = value ?? string.Empty });
    }

    public string EditSubject
    {
        get => _selectedItem?.Item.Subject ?? string.Empty;
        set => UpdateSelected(item => item with { Subject = value ?? string.Empty });
    }

    public string EditTags
    {
        get => string.Join(", ", _selectedItem?.Item.Tags ?? Array.Empty<string>());
        set => UpdateSelected(item => item with { Tags = SplitTags(value) });
    }

    public string EditNote
    {
        get => _selectedItem?.Item.Note ?? string.Empty;
        set => UpdateSelected(item => item with { Note = value ?? string.Empty });
    }

    public string EditStudents
    {
        get => _selectedItem is null || _selectedItem.Item.StudentIds.Count == 0
            ? string.Empty
            : string.Join("、", _selectedItem.Item.StudentIds.Select(LabelOfStudent));
        set => UpdateSelected(item => item with { StudentIds = ResolveStudentIds(value) });
    }

    public bool EditMastered
    {
        get => _selectedItem?.Item.Mastered ?? false;
        set
        {
            if (_selectedItem is null || _selectedItem.Item.Mastered == value) return;
            var id = _selectedItem.Id;
            Mutate(value ? "标记已掌握" : "取消已掌握", () => _book.SetMastered(id, value));
            RefreshBookView();
        }
    }

    public byte[]? EditCropPng => _selectedItem?.CropPng;

    private void UpdateSelected(Func<WrongItem, WrongItem> update)
    {
        if (_selectedItem is null) return;
        var id = _selectedItem.Id;
        var next = update(_selectedItem.Item) with { Id = id };
        if (new WrongBookSnapshot(_book.Name, _book.Subject, [_selectedItem.Item])
            .ContentEquals(new WrongBookSnapshot(_book.Name, _book.Subject, [next])))
            return;
        Mutate("修改错题", () => _book.UpdateItem(next));
        RefreshBookView();
        SelectItemById(id);
    }

    private void SelectItemById(Guid id)
    {
        SelectedItem = VisibleItems.FirstOrDefault(r => r.Id == id);
    }

    private string LabelOfStudent(Guid id)
    {
        if (KnownStudentIds.TryGetValue(id, out var label)) return label;
        var map = RetryBookRosterLibrary.LabelsById(_book.Items.SelectMany(i => i.StudentIds).Distinct().ToArray(), null);
        return map.TryGetValue(id, out var l) ? l : $"学生 #{id.ToString("N")[..6]}";
    }

    public void DeleteSelectedItem()
    {
        if (_selectedItem is null) return;
        var id = _selectedItem.Id;
        Mutate("删除错题", () => _book.RemoveItem(id));
        _sheetSelection.Remove(id);
        SelectedItem = null;
        RefreshBookView();
        OnPropertyChanged(nameof(SheetSelectedCount));
        SetStatus("已删除这条错题。");
    }

    /// <summary>Agent 徽标「定位到这条错题」：清掉筛选、切到错题本页并选中该条。</summary>
    public void FocusItemInBook(Guid id)
    {
        _bookSearch = string.Empty;
        _filterKnowledge = null;
        _filterStudentId = null;
        _groupMode = "all";
        OnPropertyChanged(nameof(BookSearch));
        OnPropertyChanged(nameof(FilterKnowledge));
        OnPropertyChanged(nameof(FilterStudentId));
        OnPropertyChanged(nameof(GroupMode));
        OnPropertyChanged(nameof(IsGroupAll));
        OnPropertyChanged(nameof(IsGroupKnowledge));
        OnPropertyChanged(nameof(IsGroupStudent));
        RefreshBookView();
        SelectedItem = VisibleItems.FirstOrDefault(r => r.Id == id);
        CurrentView = "book";
    }

    public void RefreshBookView()
    {
        var query = _bookSearch.Trim().ToLowerInvariant();
        IEnumerable<WrongItem> items = _book.Items;

        if (query.Length > 0)
        {
            items = items.Where(i =>
                i.KnowledgePoint.ToLowerInvariant().Contains(query)
                || i.Subject.ToLowerInvariant().Contains(query)
                || i.Note.ToLowerInvariant().Contains(query)
                || i.Tags.Any(t => t.ToLowerInvariant().Contains(query)));
        }
        if (_filterKnowledge is not null)
        {
            items = items.Where(i => string.Equals(
                string.IsNullOrWhiteSpace(i.KnowledgePoint) ? "未分类知识点" : i.KnowledgePoint.Trim(),
                _filterKnowledge, StringComparison.Ordinal));
        }
        if (_filterStudentId is { } sid)
        {
            items = items.Where(i => i.StudentIds.Contains(sid));
        }

        var rows = items.Select(ToRow).ToList();
        VisibleItems.Clear();
        foreach (var row in rows) VisibleItems.Add(row);

        KnowledgeGroups.Clear();
        foreach (var group in _book.Items
                     .GroupBy(i => string.IsNullOrWhiteSpace(i.KnowledgePoint) ? "未分类知识点" : i.KnowledgePoint.Trim())
                     .OrderByDescending(g => g.Count())
                     .ThenBy(g => g.Key, StringComparer.Ordinal))
        {
            KnowledgeGroups.Add(new KnowledgeGroupRow { Name = group.Key, Count = group.Count() });
        }

        StudentGroups.Clear();
        foreach (var group in _book.Items
                     .SelectMany(i => i.StudentIds.Select(id => (id, i)))
                     .GroupBy(p => p.id)
                     .OrderByDescending(g => g.Count()))
        {
            StudentGroups.Add(new StudentGroupRow
            {
                StudentId = group.Key,
                Name = LabelOfStudent(group.Key),
                Count = group.Count(),
            });
        }

        OnPropertyChanged(nameof(ItemCount));
        OnPropertyChanged(nameof(MasteredCount));
        OnPropertyChanged(nameof(ReadyCount));
        OnPropertyChanged(nameof(KnowledgePointCount));
        OnPropertyChanged(nameof(LinkedStudentCount));
        OnPropertyChanged(nameof(SourcePageCount));
        OnPropertyChanged(nameof(HasBook));
        OnPropertyChanged(nameof(BookSummary));
        OnPropertyChanged(nameof(VisibleItemCount));
        OnPropertyChanged(nameof(HasVisibleItems));
        OnPropertyChanged(nameof(EmptyListHint));
        OnPropertyChanged(nameof(SheetSelectedCount));
        OnPropertyChanged(nameof(CanGenerateSheet));
    }

    public int VisibleItemCount => VisibleItems.Count;
    public bool HasVisibleItems => VisibleItems.Count > 0;
    public string EmptyListHint => _book.Items.Count == 0
        ? "错题本还是空的：到「采集」页圈选第一条错题。"
        : "没有匹配当前筛选的错题。";

    private WrongItemRowViewModel ToRow(WrongItem item)
    {
        if (!_cropCache.TryGetValue(item.Id, out var crop))
        {
            crop = WrongItemCropper.ReadCrop(_book.Id, item.Id, _cropRoot);
            if (crop is not null) _cropCache[item.Id] = crop;
        }
        var studentSummary = item.StudentIds.Count == 0
            ? "全班共性"
            : string.Join("、", item.StudentIds.Select(LabelOfStudent));
        var sourceSummary = $"{SourceLabel(item.SourceKind)} · 第 {item.SourcePageNumber} 页";
        return new WrongItemRowViewModel(item, crop, studentSummary, sourceSummary)
        {
            IsSelectedForSheet = _sheetSelection.Contains(item.Id),
        };
    }

    private void SyncRowSelection()
    {
        foreach (var row in VisibleItems) row.IsSelectedForSheet = _sheetSelection.Contains(row.Id);
    }

    private static string SourceLabel(WrongSourceKind kind) => kind switch
    {
        WrongSourceKind.HomeworkBatch => "辑册批次",
        WrongSourceKind.LocalImage => "本机图片",
        WrongSourceKind.LocalPdf => "本机 PDF",
        _ => "未知来源",
    };

    // ----------------------------- 重练卷页 -----------------------------

    public IReadOnlyList<WrongItemRowViewModel> SheetItems => VisibleItems;

    public int SheetSelectedCount => _sheetSelection.Count;
    public bool CanGenerateSheet => _sheetSelection.Count > 0;

    public bool IsSelectedForSheet(Guid id) => _sheetSelection.Contains(id);

    public void SetSheetSelection(Guid id, bool selected)
    {
        if (selected) _sheetSelection.Add(id);
        else _sheetSelection.Remove(id);
        var row = VisibleItems.FirstOrDefault(r => r.Id == id);
        if (row is not null) row.IsSelectedForSheet = selected;
        OnPropertyChanged(nameof(SheetSelectedCount));
        OnPropertyChanged(nameof(CanGenerateSheet));
        OnPropertyChanged(nameof(SheetSelectionSummary));
        SheetPreviewInvalidated?.Invoke();
    }

    public void SelectAllVisibleForSheet()
    {
        foreach (var row in VisibleItems)
        {
            _sheetSelection.Add(row.Id);
            row.IsSelectedForSheet = true;
        }
        OnPropertyChanged(nameof(SheetSelectedCount));
        OnPropertyChanged(nameof(CanGenerateSheet));
        OnPropertyChanged(nameof(SheetSelectionSummary));
        SheetPreviewInvalidated?.Invoke();
    }

    public void ClearSheetSelection()
    {
        _sheetSelection.Clear();
        SyncRowSelection();
        OnPropertyChanged(nameof(SheetSelectedCount));
        OnPropertyChanged(nameof(CanGenerateSheet));
        OnPropertyChanged(nameof(SheetSelectionSummary));
        SheetPreviewInvalidated?.Invoke();
    }

    public string SheetSelectionSummary => _sheetSelection.Count == 0
        ? "还没有选中错题"
        : $"已选 {_sheetSelection.Count} 条错题";

    public string SheetTitle
    {
        get => _sheetTitle;
        set
        {
            if (SetProperty(ref _sheetTitle, value)) SheetPreviewInvalidated?.Invoke();
        }
    }

    public string SheetSubtitle
    {
        get => _sheetSubtitle;
        set
        {
            if (SetProperty(ref _sheetSubtitle, value)) SheetPreviewInvalidated?.Invoke();
        }
    }

    public decimal? SheetScore
    {
        get => _sheetScore;
        set
        {
            if (SetProperty(ref _sheetScore, value)) SheetPreviewInvalidated?.Invoke();
        }
    }

    public bool SheetGroupByKnowledge
    {
        get => _sheetGroupByKnowledge;
        set
        {
            if (SetProperty(ref _sheetGroupByKnowledge, value)) SheetPreviewInvalidated?.Invoke();
        }
    }

    public bool SheetGenerateAnswerCard
    {
        get => _sheetGenerateAnswerCard;
        set => SetProperty(ref _sheetGenerateAnswerCard, value);
    }

    public string SheetPaperSize
    {
        get => _sheetPaperSize;
        set
        {
            if (SetProperty(ref _sheetPaperSize, value)) SheetPreviewInvalidated?.Invoke();
        }
    }

    public IReadOnlyList<PaperSizeOption> PaperSizeOptions { get; } =
    [
        new("A4 单栏", "A4Single"),
        new("A4 双栏", "A4TwoColumn"),
        new("B4 双栏", "B4TwoColumn"),
    ];

    public byte[]? SheetPreviewPng
    {
        get => _sheetPreviewPng;
        private set
        {
            if (SetProperty(ref _sheetPreviewPng, value)) OnPropertyChanged(nameof(HasSheetPreview));
        }
    }

    public bool HasSheetPreview => _sheetPreviewPng is not null;

    public int SheetPreviewPageCount
    {
        get => _sheetPreviewPageCount;
        private set
        {
            if (SetProperty(ref _sheetPreviewPageCount, value))
            {
                OnPropertyChanged(nameof(SheetPreviewPageLabel));
                OnPropertyChanged(nameof(CanTurnSheetPage));
            }
        }
    }

    public int SheetPreviewPageIndex
    {
        get => _sheetPreviewPageIndex;
        set
        {
            var clamped = Math.Clamp(value, 0, Math.Max(0, _sheetPreviewPageCount - 1));
            if (SetProperty(ref _sheetPreviewPageIndex, clamped))
            {
                OnPropertyChanged(nameof(SheetPreviewPageLabel));
                SheetPreviewInvalidated?.Invoke();
            }
        }
    }

    public string SheetPreviewPageLabel => _sheetPreviewPageCount == 0
        ? "—"
        : $"第 {_sheetPreviewPageIndex + 1} / {_sheetPreviewPageCount} 页";

    public bool CanTurnSheetPage => _sheetPreviewPageCount > 1;

    public string SheetPreviewHint => _sheetSelection.Count == 0
        ? "在左侧勾选错题后生成卷面预览。"
        : HasSheetPreview
            ? $"{_sheetSelection.Count} 题 · {SheetPreviewPageCount} 页"
            : "正在生成预览…";

    private RetrySheetSettings BuildSheetSettings() => new(
        Title: string.IsNullOrWhiteSpace(_sheetTitle) ? $"{_book.Name} · 重练卷" : _sheetTitle.Trim(),
        Subtitle: _sheetSubtitle,
        ScorePerQuestion: _sheetScore is { } score ? (double)score : RetrySheetSettings.DefaultScorePerQuestion,
        GroupByKnowledgePoint: _sheetGroupByKnowledge,
        GenerateAnswerCard: _sheetGenerateAnswerCard,
        PaperSize: _sheetPaperSize switch
        {
            "B4TwoColumn" => PaperCraft.Core.ExamPaperSize.B4TwoColumn,
            "A4TwoColumn" => PaperCraft.Core.ExamPaperSize.A4TwoColumn,
            _ => PaperCraft.Core.ExamPaperSize.A4Single,
        },
        AnswerCardStyle: PaperCraft.Core.ExamAnswerCardStyle.ByPaperOrder);

    /// <summary>当前选中的错题（按错题本顺序）。</summary>
    public IReadOnlyList<WrongItem> SelectedSheetItems() =>
        _book.Items.Where(i => _sheetSelection.Contains(i.Id)).ToArray();

    /// <summary>装配重练卷（裁图来自缓存 / 磁盘）。没有选中错题时抛可读异常。</summary>
    public RetrySheet BuildSheet()
    {
        var items = SelectedSheetItems();
        var sheet = RetrySheetBuilder.Build(items, BuildSheetSettings(), id =>
        {
            if (_cropCache.TryGetValue(id, out var cached)) return cached;
            var crop = WrongItemCropper.ReadCrop(_book.Id, id, _cropRoot);
            if (crop is not null) _cropCache[id] = crop;
            return crop;
        });
        RetrySheetCount = 1;
        return sheet;
    }

    /// <summary>渲染当前页卷面预览（后台线程）。没有选中错题时清空预览。</summary>
    public async Task RenderSheetPreviewAsync()
    {
        if (_sheetSelection.Count == 0)
        {
            SheetPreviewPng = null;
            SheetPreviewPageCount = 0;
            SheetPreviewPageIndex = 0;
            OnPropertyChanged(nameof(SheetPreviewHint));
            return;
        }

        var page = _sheetPreviewPageIndex;
        try
        {
            var (png, count, pageIndex) = await Task.Run(() =>
            {
                var sheet = BuildSheet();
                var rendered = RetrySheetExporter.RenderPreview(sheet, 110f);
                try
                {
                    var index = Math.Clamp(page, 0, rendered.Count - 1);
                    var pngBytes = EncodePng(rendered[index]);
                    return (pngBytes, rendered.Count, index);
                }
                finally
                {
                    foreach (var bmp in rendered) bmp.Dispose();
                }
            }).ConfigureAwait(true);

            SheetPreviewPageCount = count;
            if (_sheetPreviewPageIndex != pageIndex) _sheetPreviewPageIndex = pageIndex;
            SheetPreviewPng = png;
            OnPropertyChanged(nameof(SheetPreviewHint));
        }
        catch (Exception ex)
        {
            SheetPreviewPng = null;
            SheetPreviewPageCount = 0;
            SetStatus(ErrorText.Describe(ex, "生成卷面预览"), error: true);
            OnPropertyChanged(nameof(SheetPreviewHint));
        }
    }

    public void RefreshSheetPreview() => SheetPreviewInvalidated?.Invoke();

    // ----------------------------- Agent 批量写入口（整批一步撤销） -----------------------------

    /// <summary>错题关联学生的显示标签（供 Agent 与界面用）。</summary>
    public IReadOnlyList<string> StudentLabelsOf(WrongItem item) =>
        item.StudentIds.Count == 0 ? Array.Empty<string>() : item.StudentIds.Select(LabelOfStudent).ToArray();

    /// <summary>这条错题的裁图是否还在本机。</summary>
    public bool HasCrop(Guid itemId) =>
        _cropCache.ContainsKey(itemId) || WrongItemCropper.ReadCrop(_book.Id, itemId, _cropRoot) is not null;

    /// <summary>Agent 批量修改错题：整批合并为一步撤销；返回实际改动的条数。</summary>
    public int ApplyAgentItemUpdates(System.Text.Json.Nodes.JsonArray updates, out bool undoable)
    {
        undoable = false;
        var byId = _book.Items.ToDictionary(i => i.Id);
        var targets = new List<WrongItem>();
        foreach (var node in updates)
        {
            if (node is not System.Text.Json.Nodes.JsonObject obj) continue;
            if (!Guid.TryParse(Str(obj, "itemId"), out var id) || !byId.TryGetValue(id, out var current)) continue;

            var next = current;
            if (Str(obj, "subject") is { } subject) next = next with { Subject = subject };
            if (Str(obj, "knowledgePoint") is { } kp) next = next with { KnowledgePoint = kp };
            if (Str(obj, "note") is { } note) next = next with { Note = note };
            if (obj["tags"] is System.Text.Json.Nodes.JsonArray tags)
                next = next with { Tags = tags.Select(t => t?.ToString() ?? string.Empty).ToArray() };
            if (obj["students"] is System.Text.Json.Nodes.JsonArray students)
                next = next with { StudentIds = ResolveStudentIds(string.Join("、", students.Select(s => s?.ToString() ?? string.Empty))) };
            if (ReferenceEquals(next, current) || next == current) continue;
            targets.Add(next);
        }
        if (targets.Count == 0) return 0;

        var before = _book.Capture();
        foreach (var next in targets) _book.UpdateItem(next);
        if (!Persist())
        {
            _book.Restore(before);
            SetStatus("保存错题本失败，批量修改没有生效。", error: true);
            return 0;
        }
        PushUndo(before);
        undoable = true;
        RefreshBookView();
        SetStatus($"已修改 {targets.Count} 条错题。");
        return targets.Count;
    }

    private static string? Str(System.Text.Json.Nodes.JsonObject obj, string key) =>
        obj[key] is { } node && node.GetValueKind() == System.Text.Json.JsonValueKind.String
            ? node.GetValue<string>()
            : null;

    /// <summary>Agent 批量删除错题：整批合并为一步撤销；返回实际删除的条数。</summary>
    public int ApplyAgentRemove(IReadOnlyList<Guid> ids, out bool undoable)
    {
        undoable = false;
        var existing = _book.Items.Where(i => ids.Contains(i.Id)).ToArray();
        if (existing.Length == 0) return 0;

        var before = _book.Capture();
        foreach (var item in existing)
        {
            _book.RemoveItem(item.Id);
            _sheetSelection.Remove(item.Id);
        }
        if (!Persist())
        {
            _book.Restore(before);
            SetStatus("保存错题本失败，删除没有生效。", error: true);
            return 0;
        }
        PushUndo(before);
        undoable = true;
        SelectedItem = null;
        RefreshBookView();
        OnPropertyChanged(nameof(SheetSelectedCount));
        SetStatus($"已删除 {existing.Length} 条错题。");
        return existing.Length;
    }

    /// <summary>Agent 批量标记已掌握 / 取消已掌握：整批合并为一步撤销。</summary>
    public int ApplyAgentMastered(IReadOnlyList<Guid> ids, bool mastered, out bool undoable)
    {
        undoable = false;
        var existing = _book.Items.Where(i => ids.Contains(i.Id) && i.Mastered != mastered).ToArray();
        if (existing.Length == 0) return 0;

        var before = _book.Capture();
        foreach (var item in existing) _book.SetMastered(item.Id, mastered);
        if (!Persist())
        {
            _book.Restore(before);
            SetStatus("保存错题本失败，标记没有生效。", error: true);
            return 0;
        }
        PushUndo(before);
        undoable = true;
        RefreshBookView();
        SetStatus($"已{(mastered ? "标记" : "取消")} {existing.Length} 条错题为已掌握。");
        return existing.Length;
    }

    /// <summary>Agent 勾选 / 取消勾选重练卷题目：只改勾选，不进撤销栈。返回实际变动的条数。</summary>
    public int ApplyAgentSheetSelection(IReadOnlyList<Guid> ids, bool selected)
    {
        var changed = 0;
        foreach (var id in ids)
        {
            if (!_book.Items.Any(i => i.Id == id)) continue;
            if (selected == _sheetSelection.Contains(id)) continue;
            SetSheetSelection(id, selected);
            changed++;
        }
        return changed;
    }

    public string SuggestedSheetFileName() => RetrySheetExporter.SuggestedFileName(_book.Name, ".pdf");

    public string SuggestedAnswerCardFileName() => RetrySheetExporter.SuggestedFileName(_book.Name + "_答题卡", ".pdf");

    public string SuggestedWorkbookFileName() => RetryBookWorkbookExporter.SuggestedFileName(_book.Name);

    /// <summary>导出重练卷 PDF（后台线程调用）。</summary>
    public string ExportSheetPdf(string path)
    {
        var sheet = BuildSheet();
        return RetrySheetExporter.ExportPaperPdf(sheet, path);
    }

    /// <summary>导出配套答题卡 PDF（后台线程调用）。</summary>
    public string ExportAnswerCardPdf(string path)
    {
        var sheet = BuildSheet();
        return RetrySheetExporter.ExportAnswerCardPdf(sheet, path);
    }

    /// <summary>导出错题本 xlsx（后台线程调用）。</summary>
    public string ExportWorkbook(string path)
    {
        var labels = new Dictionary<Guid, string>();
        foreach (var id in _book.Items.SelectMany(i => i.StudentIds).Distinct())
            labels[id] = LabelOfStudent(id);
        return RetryBookWorkbookExporter.Export(_book, path, labels,
            _book.Items.Select(i => i.SourcePath).Where(p => !string.IsNullOrWhiteSpace(p)));
    }

    // ----------------------------- 撤销 / 重做 -----------------------------

    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;
    public string UndoLabel => _undo.Count > 0 ? "撤销上一步" : string.Empty;

    private void PushUndo(WrongBookSnapshot before)
    {
        _undo.Add(before);
        if (_undo.Count > UndoCapacity) _undo.RemoveAt(0);
        _redo.Clear();
        NotifyUndoState();
    }

    private void NotifyUndoState()
    {
        OnPropertyChanged(nameof(CanUndo));
        OnPropertyChanged(nameof(CanRedo));
        OnPropertyChanged(nameof(UndoLabel));
    }

    private void Mutate(string label, Action change)
    {
        var before = _book.Capture();
        change();
        if (!Persist())
        {
            _book.Restore(before);
            SetStatus($"{label}失败：错题本未保存。", error: true);
            return;
        }
        PushUndo(before);
        OnPropertyChanged(nameof(BookName));
        OnPropertyChanged(nameof(BookSubject));
    }

    public bool Undo()
    {
        if (_undo.Count == 0) return false;
        var before = _undo[^1];
        _undo.RemoveAt(_undo.Count - 1);
        var current = _book.Capture();
        _book.Restore(before);
        if (!Persist())
        {
            _book.Restore(current);
            _undo.Add(before);
            SetStatus("撤销失败：错题本未保存。", error: true);
            return false;
        }
        _redo.Add(current);
        NotifyUndoState();
        RefreshBookView();
        OnPropertyChanged(nameof(BookName));
        OnPropertyChanged(nameof(BookSubject));
        SetStatus("已撤销。");
        return true;
    }

    public bool Redo()
    {
        if (_redo.Count == 0) return false;
        var after = _redo[^1];
        _redo.RemoveAt(_redo.Count - 1);
        var current = _book.Capture();
        _book.Restore(after);
        if (!Persist())
        {
            _book.Restore(current);
            _redo.Add(after);
            SetStatus("重做失败：错题本未保存。", error: true);
            return false;
        }
        _undo.Add(current);
        NotifyUndoState();
        RefreshBookView();
        OnPropertyChanged(nameof(BookName));
        OnPropertyChanged(nameof(BookSubject));
        SetStatus("已重做。");
        return true;
    }

    // ----------------------------- 持久化 -----------------------------

    public string? SaveError { get; private set; }
    public bool HasSaveError => SaveError is not null;

    private bool Persist()
    {
        var archive = _book.ToArchive(DateTimeOffset.Now);
        var saved = _store.Save(archive);
        var error = saved ? null : _store.LastError ?? "保存错题本失败。";
        if (SaveError != error)
        {
            SaveError = error;
            OnPropertyChanged(nameof(SaveError));
            OnPropertyChanged(nameof(HasSaveError));
        }
        if (saved) _book.MarkSaved(archive.Revision);
        return saved;
    }

    private WrongBook LoadOrCreateBook()
    {
        var summaries = _store.List();
        if (summaries.Count > 0)
        {
            var latest = summaries[0];
            var file = _store.Load(latest.Id);
            if (file is not null) return WrongBook.FromArchive(file);
        }
        return WrongBook.Create("我的错题本");
    }

    // ----------------------------- 名单库 -----------------------------

    public IRosterLibraryStore? Library => _library;

    private RosterLink? _rosterLink;
    private string _rosterUpgradeHint = string.Empty;
    private bool _canUpgradeRoster;

    public RosterLink? RosterLink => _rosterLink;
    public bool HasRosterLink => _rosterLink is not null;
    public string RosterLinkSummary => _rosterLink is null
        ? string.Empty
        : $"名单库「{_rosterLink.RosterName}」第 {_rosterLink.Revision} 版";
    public bool CanUpgradeRoster => _canUpgradeRoster;
    public string RosterUpgradeHint => _rosterUpgradeHint;
    public bool HasRosterUpgradeHint => _rosterUpgradeHint.Length > 0;

    /// <summary>把名单库的某个版本套到错题本（记引用 + 更新已知学生标签）。名单库版本为空时拒绝。</summary>
    public bool ApplyLibraryRoster(RosterSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot.Entries.Count == 0)
        {
            SetStatus("名单库里这份名单是空的，没有套用。");
            return false;
        }

        var before = _book.Capture();
        var beforeLink = _rosterLink;
        _book.SetRosterLink(snapshot.ToLink());
        SetLink(snapshot.ToLink(), snapshot);
        ApplyRosterSnapshot(snapshot);
        if (!Persist())
        {
            _book.Restore(before);
            SetLink(beforeLink, null);
            SetStatus("保存错题本失败，名单与引用都没有改动。", error: true);
            return false;
        }
        PushUndo(before);
        RefreshRosterLinkState();
        SetStatus($"已套用名单库「{snapshot.Name}」第 {snapshot.Revision} 版（{snapshot.EntryCount} 名学生）。");
        return true;
    }

    /// <summary>把当前已知学生标签存入名单库后：只把引用改到刚存下的那一版。</summary>
    public bool LinkLibraryRoster(RosterSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var before = _book.Capture();
        var beforeLink = _rosterLink;
        SetLink(snapshot.ToLink(), snapshot);
        _book.SetRosterLink(snapshot.ToLink());
        if (!Persist())
        {
            _book.Restore(before);
            SetLink(beforeLink, null);
            SetStatus("保存错题本失败，名单库引用没有改动。", error: true);
            return false;
        }
        PushUndo(before);
        RefreshRosterLinkState();
        return true;
    }

    public bool ApplyRosterUpgrade(RosterSnapshot target, RosterUpgradePlan plan)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(plan);
        if (_rosterLink is null || !_rosterLink.IsSameRoster(target.RosterId))
            throw new RetryBookException("当前名单不是从名单库的这份名单来的，没有升级。");

        var before = _book.Capture();
        var beforeLink = _rosterLink;
        var upgraded = RetryBookRosterLibrary.ApplyUpgrade(_book.Items, target, plan);
        for (var i = 0; i < upgraded.Count; i++) _book.UpdateItem(upgraded[i]);
        SetLink(target.ToLink(), target);
        _book.SetRosterLink(target.ToLink());
        ApplyRosterSnapshot(target);
        if (!Persist())
        {
            _book.Restore(before);
            SetLink(beforeLink, null);
            SetStatus("保存错题本失败，升级没有套用。", error: true);
            return false;
        }
        PushUndo(before);
        RefreshRosterLinkState();
        SetStatus($"已升级到第 {target.Revision} 版：{plan.Describe()}");
        return true;
    }

    private void SetLink(RosterLink? link, RosterSnapshot? snapshot)
    {
        var previous = _rosterLink;
        _rosterLink = link;
        if (_library is not null)
        {
            if (previous is not null && (link is null || !previous.IsSameRoster(link.RosterId)))
                _library.ClearReference(RetryBookRosterLibrary.AppKey, previous.RosterId);
            if (link is not null) _library.ReportReference(link, RetryBookRosterLibrary.AppKey);
        }
        OnPropertyChanged(nameof(RosterLink));
        OnPropertyChanged(nameof(HasRosterLink));
        OnPropertyChanged(nameof(RosterLinkSummary));
    }

    public void RefreshRosterLinkState()
    {
        var hint = string.Empty;
        var canUpgrade = false;
        if (_library is not null && _rosterLink is not null)
        {
            try
            {
                if (_library.IsMissing(_rosterLink))
                    hint = "名单库里已经没有这份名单；当前错题本不受影响，只是不能再升级。";
                else if (_library.HasNewerRevision(_rosterLink))
                {
                    canUpgrade = true;
                    hint = "名单库里有更新的版本，可以升级。";
                }
            }
            catch (Exception)
            {
                hint = string.Empty;
                canUpgrade = false;
            }
        }
        if (!string.Equals(_rosterUpgradeHint, hint, StringComparison.Ordinal))
        {
            _rosterUpgradeHint = hint;
            OnPropertyChanged(nameof(RosterUpgradeHint));
            OnPropertyChanged(nameof(HasRosterUpgradeHint));
        }
        if (_canUpgradeRoster != canUpgrade)
        {
            _canUpgradeRoster = canUpgrade;
            OnPropertyChanged(nameof(CanUpgradeRoster));
        }
    }

    // ----------------------------- 状态 -----------------------------

    private string _statusText = string.Empty;
    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    private bool _statusIsError;
    public bool StatusIsError
    {
        get => _statusIsError;
        private set => SetProperty(ref _statusIsError, value);
    }

    public void SetStatus(string text, bool error = false)
    {
        StatusText = text;
        StatusIsError = error;
    }

    private bool _isBusy;
    public bool IsBusy
    {
        get => _isBusy;
        set => SetProperty(ref _isBusy, value);
    }

    // ----------------------------- 走查状态 -----------------------------

    /// <summary>走查取证用的一行状态。</summary>
    public string DescribeState() =>
        $"books=1; items={ItemCount}; mastered={MasteredCount}; knowledgePoints={KnowledgePointCount}; " +
        $"linkedStudents={LinkedStudentCount}; sources={SourceGroups.Count}; sourcePages={SourceGroups.Sum(g => g.PageCount)}; " +
        $"sheetSelected={SheetSelectedCount}; hasSheetPreview={HasSheetPreview}; statusError={StatusIsError}";

    // ----------------------------- 演示数据（走查） -----------------------------

    /// <summary>合成演示：3 条错题 + 2 张合成源图页（苏晚晴 / 陈屿 / 许砚，不含真实数据）。</summary>
    public static RetryBookViewModel CreateDemo(IRetryBookStore? store = null, IHomeworkBatchStore? homeworkBatches = null)
    {
        var inMemory = store ?? new InMemoryRetryBookStore();
        var vm = new RetryBookViewModel(inMemory, homeworkBatches, library: null, cropRootDirectory: Path.Combine(Path.GetTempPath(), "TeachCraft", "RetryBook", "demo-" + Guid.NewGuid().ToString("N")));
        vm.SeedDemo();
        return vm;
    }

    private void SeedDemo()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "TeachCraft", "RetryBook", "demo-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        var page1 = Path.Combine(tempRoot, "合成作业页-1.png");
        var page2 = Path.Combine(tempRoot, "合成作业页-2.png");
        WriteDemoPage(page1, "八年级数学 · 合成演示页 1", "1. 解方程 2x + 3 = 11", "2. 计算 (-3)² + 4 × 2");
        WriteDemoPage(page2, "八年级数学 · 合成演示页 2", "3. 化简 3a - 2(a - 1)", "4. 已知 x = 2，求 x² - 3x + 1");

        var now = DateTimeOffset.Now;
        var s1 = StableStudentId("苏晚晴");
        var s2 = StableStudentId("陈屿");
        var s3 = StableStudentId("许砚");

        void Add(Guid id, string path, int pageNo, NormalizedRect rect, string kp, string tags, Guid[] students, string note)
        {
            var bytes = WrongItemCropper.CropFromSource(WrongSourceKind.LocalImage, path, pageNo, rect);
            var item = new WrongItem(id, WrongSourceKind.LocalImage, path, null, pageNo, rect,
                "数学", kp, tags.Split('、', StringSplitOptions.RemoveEmptyEntries), students, note, now);
            _book.AddItem(item);
            WrongItemCropper.SaveCrop(_book.Id, id, bytes, _cropRoot);
            _cropCache[id] = bytes;
        }

        Add(Guid.NewGuid(), page1, 1, new NormalizedRect(0.06, 0.12, 0.86, 0.22), "一元一次方程", "移项、去括号", [s1], "移项时忘记变号");
        Add(Guid.NewGuid(), page1, 1, new NormalizedRect(0.06, 0.38, 0.86, 0.24), "有理数运算", "符号、乘方", [s2], "负数的平方写成负数");
        Add(Guid.NewGuid(), page2, 1, new NormalizedRect(0.06, 0.12, 0.86, 0.22), "整式加减", "合并同类项", [s1, s3], "去括号漏乘");
        Add(Guid.NewGuid(), page2, 1, new NormalizedRect(0.06, 0.38, 0.86, 0.24), "代数式求值", "代入、符号", Array.Empty<Guid>(), "全班共性错题");

        _sheetSelection.Clear();
        foreach (var item in _book.Items.Take(3)) _sheetSelection.Add(item.Id);

        _localImportPages.Add(new RetrySourcePage
        {
            PageId = Guid.NewGuid(), Kind = WrongSourceKind.LocalImage, SourcePath = page1, SourcePageNumber = 1,
            DisplayName = Path.GetFileName(page1), PixelWidth = 1200, PixelHeight = 1600,
        });
        _localImportPages.Add(new RetrySourcePage
        {
            PageId = Guid.NewGuid(), Kind = WrongSourceKind.LocalImage, SourcePath = page2, SourcePageNumber = 1,
            DisplayName = Path.GetFileName(page2), PixelWidth = 1200, PixelHeight = 1600,
        });

        Persist();
        RefreshSources();
        RefreshBookView();
        _sheetTitle = $"{_book.Name} · 重练卷";
        OnPropertyChanged(nameof(SheetTitle));
        SetStatus("演示数据：4 条错题，已选 3 条生成重练卷预览。");
    }

    private static SKTypeface ResolveCjkTypeface()
    {
        string[] candidates =
        [
            "Microsoft YaHei", "PingFang SC", "Noto Sans CJK SC", "Source Han Sans SC", "SimHei", "SimSun",
        ];
        foreach (var family in candidates)
        {
            var typeface = SKFontManager.Default.MatchFamily(family);
            if (typeface is not null) return typeface;
        }
        return SKTypeface.Default;
    }

    private static void WriteDemoPage(string path, string title, string q1, string q2)
    {
        using var bmp = new SKBitmap(1200, 1600);
        using var canvas = new SKCanvas(bmp);
        canvas.Clear(SKColors.White);
        using var typeface = ResolveCjkTypeface();
        using var titleFont = new SKFont(typeface, 44);
        using var bodyFont = new SKFont(typeface, 36);
        using var smallFont = new SKFont(typeface, 26);
        using var ink = new SKPaint { Color = SKColor.Parse("#141413"), IsAntialias = true };
        using var muted = new SKPaint { Color = SKColor.Parse("#6F6A5E"), IsAntialias = true };
        canvas.DrawText(title, 80, 120, SKTextAlign.Left, titleFont, ink);
        canvas.DrawRect(70, 180, 1060, 320, new SKPaint { Color = SKColor.Parse("#F7F4EB"), IsAntialias = true });
        canvas.DrawRect(70, 180, 1060, 320, new SKPaint { Color = SKColor.Parse("#D6D1C4"), Style = SKPaintStyle.Stroke, StrokeWidth = 2, IsAntialias = true });
        canvas.DrawText(q1, 110, 340, SKTextAlign.Left, bodyFont, ink);
        canvas.DrawText("答：2x = 11 - 3 = 8，x = 4", 110, 430, SKTextAlign.Left, smallFont, muted);
        canvas.DrawRect(70, 560, 1060, 360, new SKPaint { Color = SKColor.Parse("#F7F4EB"), IsAntialias = true });
        canvas.DrawRect(70, 560, 1060, 360, new SKPaint { Color = SKColor.Parse("#D6D1C4"), Style = SKPaintStyle.Stroke, StrokeWidth = 2, IsAntialias = true });
        canvas.DrawText(q2, 110, 730, SKTextAlign.Left, bodyFont, ink);
        canvas.DrawText("答：9 + 8 = 17", 110, 830, SKTextAlign.Left, smallFont, muted);
        using var image = SKImage.FromBitmap(bmp);
        using var data = image.Encode(SKEncodedImageFormat.Png, 90);
        File.WriteAllBytes(path, data.ToArray());
    }

    private static byte[] EncodePng(SKBitmap bitmap)
    {
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 88);
        if (data is null) throw new RetryBookException("编码预览图失败。");
        return data.ToArray();
    }

    private static (int Width, int Height) ReadPngSize(byte[] png)
    {
        try
        {
            using var bmp = SKBitmap.Decode(png);
            return bmp is null ? (0, 0) : (bmp.Width, bmp.Height);
        }
        catch (Exception)
        {
            return (0, 0);
        }
    }
}
