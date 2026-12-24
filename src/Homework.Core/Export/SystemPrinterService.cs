using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Homework.Core.Grading;
using Homework.Core.Models;
using Homework.Core.Reporting;
using SkiaSharp;

namespace Homework.Core.Export;

/// <summary>本机可用打印机信息。</summary>
public sealed record SystemPrinterInfo(string Name, bool IsDefault);

/// <summary>报告位图打印参数。</summary>
public sealed record ReportPrintOptions(
    string? PrinterName,
    ScanOrderDuplexMode Duplex = ScanOrderDuplexMode.Simplex,
    int Copies = 1,
    string? PageRangeText = null,
    ReportOrientation Orientation = ReportOrientation.Portrait);

/// <summary>系统打印服务抽象（便于 UI 测试注入）。</summary>
public interface ISystemPrinterService
{
    IReadOnlyList<SystemPrinterInfo> ListPrinters();

    int PrintBatch(
        HomeworkBatch batch,
        GradingMarkStyle? markStyle,
        ScanOrderPrintOptions options,
        IProgress<int>? progress = null,
        CancellationToken cancellationToken = default);

    int PrintBitmaps(
        string documentTitle,
        IReadOnlyList<SKBitmap> pages,
        ReportPrintOptions options,
        IProgress<int>? progress = null,
        CancellationToken cancellationToken = default) =>
        throw new HomeworkException("当前打印服务不支持直接打印报告位图，请改用「导出 PDF」。");
}

/// <summary>
/// 跨平台系统直打实现：
/// Windows 使用 winspool.drv + gdi32.dll 原生打印管道（零新增第三方包、按物理纸张坐标精确对齐套打，支持单双面/份数/纸张/偏移校准/取消）；
/// macOS / Linux 通过 lpstat 枚举打印机并生成按扫描顺序的临时 PDF 交给 lp 输出。
/// </summary>
public sealed class SystemPrinterService : ISystemPrinterService
{
    public static SystemPrinterService Default { get; } = new();

    public IReadOnlyList<SystemPrinterInfo> ListPrinters()
    {
        if (OperatingSystem.IsWindows())
            return WinSpoolPrinter.ListPrinters();
        if (OperatingSystem.IsMacOS() || OperatingSystem.IsLinux())
            return UnixLpPrinter.ListPrinters();
        return [];
    }

    public int PrintBatch(
        HomeworkBatch batch,
        GradingMarkStyle? markStyle,
        ScanOrderPrintOptions options,
        IProgress<int>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(batch);
        ArgumentNullException.ThrowIfNull(options);

        var plan = ScanOrderPrintRenderer.BuildAlignedPlan(batch, options.PageFilter, options.PadMissingEssayBacks);
        if (plan.Slots.Count == 0)
            throw new HomeworkException("当前筛选范围内还没有任何页面，无法打印。");

        var pageNumbers = ScanOrderPageRangeParser.Parse(options.PageRangeText, plan.Slots.Count);
        var printerName = options.PrinterName?.Trim();
        if (string.IsNullOrEmpty(printerName))
        {
            printerName = ListPrinters().FirstOrDefault(p => p.IsDefault)?.Name
                          ?? ListPrinters().FirstOrDefault()?.Name;
        }
        if (string.IsNullOrEmpty(printerName))
            throw new HomeworkException("未检测到可用打印机，请检查连接或改用「导出整份 PDF」。");

        if (OperatingSystem.IsWindows())
            return WinSpoolPrinter.Print(batch, plan.Slots, pageNumbers, markStyle, options with { PrinterName = printerName }, progress, cancellationToken);
        if (OperatingSystem.IsMacOS() || OperatingSystem.IsLinux())
            return UnixLpPrinter.Print(batch, pageNumbers, markStyle, options with { PrinterName = printerName }, progress, cancellationToken);

        throw new HomeworkException("当前平台暂不支持直接打印，请改用「导出整份 PDF」。");
    }

    public int PrintBitmaps(
        string documentTitle,
        IReadOnlyList<SKBitmap> pages,
        ReportPrintOptions options,
        IProgress<int>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pages);
        ArgumentNullException.ThrowIfNull(options);
        if (pages.Count == 0)
            throw new HomeworkException("当前报告没有可打印的页面。");

        var pageNumbers = ScanOrderPageRangeParser.Parse(options.PageRangeText, pages.Count);
        var printerName = options.PrinterName?.Trim();
        if (string.IsNullOrEmpty(printerName))
        {
            printerName = ListPrinters().FirstOrDefault(p => p.IsDefault)?.Name
                          ?? ListPrinters().FirstOrDefault()?.Name;
        }
        if (string.IsNullOrEmpty(printerName))
            throw new HomeworkException("未检测到可用打印机，请检查连接或改用「导出 PDF」。");

        var docTitle = string.IsNullOrWhiteSpace(documentTitle) ? "知微_作业报告" : documentTitle.Trim();
        var resolved = options with { PrinterName = printerName };
        if (OperatingSystem.IsWindows())
            return WinSpoolPrinter.PrintBitmaps(docTitle, pages, pageNumbers, resolved, progress, cancellationToken);
        if (OperatingSystem.IsMacOS() || OperatingSystem.IsLinux())
            return UnixLpPrinter.PrintBitmaps(docTitle, pages, pageNumbers, resolved, progress, cancellationToken);

        throw new HomeworkException("当前平台暂不支持直接打印，请改用「导出 PDF」。");
    }

    [SupportedOSPlatform("windows")]
    private static class WinSpoolPrinter
    {
        private const uint PrinterEnumLocal = 0x00000002;
        private const uint PrinterEnumConnections = 0x00000004;
        private const uint DmOutBuffer = 2;
        private const uint DmInBuffer = 8;

        private const int DmFieldsOffset = 72;
        private const int DmOrientationOffset = 76;
        private const int DmPaperSizeOffset = 78;
        private const int DmPaperLengthOffset = 80;
        private const int DmPaperWidthOffset = 82;
        private const int DmCopiesOffset = 86;
        private const int DmDuplexOffset = 94;

        private const uint DmOrientation = 0x00000001u;
        private const uint DmPaperSize = 0x00000002u;
        private const uint DmPaperLength = 0x00000004u;
        private const uint DmPaperWidth = 0x00000008u;
        private const uint DmCopies = 0x00000100u;
        private const uint DmDuplex = 0x00001000u;

        private const short DmOrientPortrait = 1;
        private const short DmOrientLandscape = 2;
        private const short DmPaperLetter = 1;
        private const short DmPaperA3 = 8;
        private const short DmPaperA4 = 9;
        private const short DmPaperA5 = 11;
        private const short DmPaperB4 = 12;
        private const short DmPaperB5 = 13;
        private const short DmPaperUser = 256;
        private const short DmDupSimplex = 1;
        private const short DmDupVertical = 2;
        private const short DmDupHorizontal = 3;

        private const ushort DcPapers = 2;
        private const ushort DcPaperSize = 3;
        private const ushort DcPaperNames = 16;

        private const int LogPixelsX = 88;
        private const int LogPixelsY = 90;
        private const int PhysicalWidth = 110;
        private const int PhysicalHeight = 111;
        private const int PhysicalOffsetX = 112;
        private const int PhysicalOffsetY = 113;
        private const int HorzRes = 8;
        private const int VertRes = 10;

        private const uint SrcCopy = 0x00CC0020;
        private const uint DibRgbColors = 0;
        private const uint BiRgb = 0;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct PRINTER_INFO_4W
        {
            public IntPtr pPrinterName;
            public IntPtr pServerName;
            public uint Attributes;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DOCINFOW
        {
            public int cbSize;
            public string? lpszDocName;
            public string? lpszOutput;
            public string? lpszDatatype;
            public uint fwType;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BITMAPINFOHEADER
        {
            public uint biSize;
            public int biWidth;
            public int biHeight;
            public ushort biPlanes;
            public ushort biBitCount;
            public uint biCompression;
            public uint biSizeImage;
            public int biXPelsPerMeter;
            public int biYPelsPerMeter;
            public uint biClrUsed;
            public uint biClrImportant;
        }

        [DllImport("winspool.drv", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool EnumPrintersW(
            uint flags, string? name, uint level, IntPtr pPrinterEnum,
            uint cbBuf, out uint pcbNeeded, out uint pcReturned);

        [DllImport("winspool.drv", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool GetDefaultPrinterW(StringBuilder? pszBuffer, ref int pcchBuffer);

        [DllImport("winspool.drv", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool OpenPrinterW(string pPrinterName, out IntPtr phPrinter, IntPtr pDefault);

        [DllImport("winspool.drv", SetLastError = true)]
        private static extern bool ClosePrinter(IntPtr hPrinter);

        [DllImport("winspool.drv", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern int DocumentPropertiesW(
            IntPtr hwnd, IntPtr hPrinter, string pDeviceName,
            IntPtr pDevModeOutput, IntPtr pDevModeInput, uint fMode);

        [DllImport("winspool.drv", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern int DeviceCapabilitiesW(
            string pDevice, string? pPort, ushort fwCapability, IntPtr pOutput, IntPtr pDevMode);

        [DllImport("gdi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateDCW(string lpszDriver, string lpszDevice, string? lpszOutput, IntPtr lpInitData);

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern IntPtr ResetDCW(IntPtr hdc, IntPtr lpInitData);

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern bool DeleteDC(IntPtr hdc);

        [DllImport("gdi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern int StartDocW(IntPtr hdc, ref DOCINFOW lpdi);

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern int EndDoc(IntPtr hdc);

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern int AbortDoc(IntPtr hdc);

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern int StartPage(IntPtr hdc);

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern int EndPage(IntPtr hdc);

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern int GetDeviceCaps(IntPtr hdc, int index);

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern int StretchDIBits(
            IntPtr hdc, int xDest, int yDest, int destWidth, int destHeight,
            int xSrc, int ySrc, int srcWidth, int srcHeight,
            IntPtr lpBits, ref BITMAPINFOHEADER lpbmi, uint iUsage, uint rop);

        public static IReadOnlyList<SystemPrinterInfo> ListPrinters()
        {
            var defaultName = TryGetDefaultPrinter();
            var list = new List<SystemPrinterInfo>();

            try
            {
                const uint flags = PrinterEnumLocal | PrinterEnumConnections;
                EnumPrintersW(flags, null, 4, IntPtr.Zero, 0, out var needed, out _);
                if (needed == 0) return list;

                var buffer = Marshal.AllocHGlobal((int)needed);
                try
                {
                    if (!EnumPrintersW(flags, null, 4, buffer, needed, out _, out var count))
                        return list;

                    var entrySize = Marshal.SizeOf<PRINTER_INFO_4W>();
                    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    for (var i = 0; i < count; i++)
                    {
                        var ptr = IntPtr.Add(buffer, i * entrySize);
                        var info = Marshal.PtrToStructure<PRINTER_INFO_4W>(ptr);
                        var name = Marshal.PtrToStringUni(info.pPrinterName);
                        if (!string.IsNullOrWhiteSpace(name) && seen.Add(name))
                        {
                            list.Add(new SystemPrinterInfo(
                                name,
                                !string.IsNullOrEmpty(defaultName) &&
                                string.Equals(name, defaultName, StringComparison.OrdinalIgnoreCase)));
                        }
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
            catch
            {
                // 打印后台服务未启动或受限时返回空列表，界面可提示用户改用导出整份 PDF。
                return [];
            }

            return list
                .OrderByDescending(p => p.IsDefault)
                .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private static string? TryGetDefaultPrinter()
        {
            var len = 0;
            GetDefaultPrinterW(null, ref len);
            if (len <= 0) return null;
            var sb = new StringBuilder(len);
            return GetDefaultPrinterW(sb, ref len) ? sb.ToString() : null;
        }

        public static int Print(
            HomeworkBatch batch,
            IReadOnlyList<ScanOrderPrintSlot> orderedSlots,
            IReadOnlyList<int> pageNumbers,
            GradingMarkStyle? markStyle,
            ScanOrderPrintOptions options,
            IProgress<int>? progress,
            CancellationToken cancellationToken)
        {
            var printerName = options.PrinterName!;
            if (!OpenPrinterW(printerName, out var hPrinter, IntPtr.Zero) || hPrinter == IntPtr.Zero)
                throw new HomeworkException($"无法打开打印机「{printerName}」，请检查打印机是否在线或驱动是否正常。");

            var devModePtr = IntPtr.Zero;
            var hdc = IntPtr.Zero;
            var docStarted = false;
            var aborted = false;

            try
            {
                var firstSlot = orderedSlots[pageNumbers[0] - 1];
                var currentLandscape = firstSlot.ReferenceWidthPx > firstSlot.ReferenceHeightPx;
                var driverPaperId = TryMatchDriverPaperId(printerName, options.PaperMode);
                var devModeSize = DocumentPropertiesW(IntPtr.Zero, hPrinter, printerName, IntPtr.Zero, IntPtr.Zero, 0);
                if (devModeSize >= DmDuplexOffset + 2)
                {
                    devModePtr = Marshal.AllocHGlobal(devModeSize);
                    if (DocumentPropertiesW(IntPtr.Zero, hPrinter, printerName, devModePtr, IntPtr.Zero, DmOutBuffer) >= 0)
                    {
                        ApplyDevMode(devModePtr, currentLandscape, options, driverPaperId);
                        DocumentPropertiesW(IntPtr.Zero, hPrinter, printerName, devModePtr, devModePtr, DmInBuffer | DmOutBuffer);
                    }
                    else
                    {
                        Marshal.FreeHGlobal(devModePtr);
                        devModePtr = IntPtr.Zero;
                    }
                }

                hdc = CreateDCW("WINSPOOL", printerName, null, devModePtr);
                if (hdc == IntPtr.Zero)
                    throw new HomeworkException($"无法创建打印机「{printerName}」的打印上下文（Win32 错误 {Marshal.GetLastWin32Error()}）。");

                var docInfo = new DOCINFOW
                {
                    cbSize = Marshal.SizeOf<DOCINFOW>(),
                    lpszDocName = $"知微_按扫描顺序留痕_{batch.Name}",
                };
                if (StartDocW(hdc, ref docInfo) <= 0)
                    throw new HomeworkException($"向打印机「{printerName}」提交打印任务失败（Win32 错误 {Marshal.GetLastWin32Error()}）。");
                docStarted = true;

                var printed = 0;
                for (var i = 0; i < pageNumbers.Count; i++)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        AbortDoc(hdc);
                        aborted = true;
                        cancellationToken.ThrowIfCancellationRequested();
                    }

                    var slot = orderedSlots[pageNumbers[i] - 1];
                    var pageLandscape = slot.ReferenceWidthPx > slot.ReferenceHeightPx;

                    // 单面打印时允许逐页切换横竖向；双面打印保持统一纸向，防止驱动中途强制翻出半张纸。
                    if (options.Duplex == ScanOrderDuplexMode.Simplex &&
                        pageLandscape != currentLandscape &&
                        devModePtr != IntPtr.Zero)
                    {
                        ApplyDevMode(devModePtr, pageLandscape, options, driverPaperId);
                        DocumentPropertiesW(IntPtr.Zero, hPrinter, printerName, devModePtr, devModePtr, DmInBuffer | DmOutBuffer);
                        ResetDCW(hdc, devModePtr);
                        currentLandscape = pageLandscape;
                    }

                    if (StartPage(hdc) <= 0)
                        throw new HomeworkException($"开始打印第 {pageNumbers[i]} 页失败（Win32 错误 {Marshal.GetLastWin32Error()}）。");

                    try
                    {
                        var page = slot.Page;
                        var hasMarks = page?.Grading is { Count: > 0 };
                        var isBlankSlot = slot.IsAutoBlankBackPlaceholder
                                          || page is null
                                          || (options.ContentMode == ScanOrderContentMode.MarksOnlyOverlay
                                              && !hasMarks
                                              && page.Kind != HomeworkPageKind.EssayEvaluation);
                        if (!isBlankSlot)
                        {
                            using var bmp = ScanOrderPrintRenderer.RenderPageToOpaqueBitmap(
                                batch, page!, markStyle, options.ContentMode, ScanOrderPrintRenderer.DefaultPrintMaxEdge, GradingOptions.PdfDpi);
                            DrawBitmapToPrinterDc(hdc, bmp, options.OffsetXMm, options.OffsetYMm);
                        }
                    }
                    finally
                    {
                        EndPage(hdc);
                    }

                    printed++;
                    progress?.Report(printed * 100 / pageNumbers.Count);
                }

                EndDoc(hdc);
                docStarted = false;
                return printed;
            }
            catch
            {
                if (docStarted && !aborted && hdc != IntPtr.Zero)
                    AbortDoc(hdc);
                throw;
            }
            finally
            {
                if (hdc != IntPtr.Zero) DeleteDC(hdc);
                if (devModePtr != IntPtr.Zero) Marshal.FreeHGlobal(devModePtr);
                ClosePrinter(hPrinter);
            }
        }

        public static int PrintBitmaps(
            string documentTitle,
            IReadOnlyList<SKBitmap> pages,
            IReadOnlyList<int> pageNumbers,
            ReportPrintOptions options,
            IProgress<int>? progress,
            CancellationToken cancellationToken)
        {
            var printerName = options.PrinterName!;
            if (!OpenPrinterW(printerName, out var hPrinter, IntPtr.Zero) || hPrinter == IntPtr.Zero)
                throw new HomeworkException($"无法打开打印机「{printerName}」，请检查打印机是否在线或驱动是否正常。");

            var devModePtr = IntPtr.Zero;
            var hdc = IntPtr.Zero;
            var docStarted = false;
            var aborted = false;

            try
            {
                var first = pages[pageNumbers[0] - 1];
                var landscape = options.Orientation == ReportOrientation.Landscape || first.Width > first.Height;
                var scanOpts = new ScanOrderPrintOptions(
                    printerName,
                    ScanOrderContentMode.WithOriginalPage,
                    options.Duplex,
                    ScanOrderPaperMode.A4,
                    options.Copies);
                var devModeSize = DocumentPropertiesW(IntPtr.Zero, hPrinter, printerName, IntPtr.Zero, IntPtr.Zero, 0);
                if (devModeSize >= DmDuplexOffset + 2)
                {
                    devModePtr = Marshal.AllocHGlobal(devModeSize);
                    if (DocumentPropertiesW(IntPtr.Zero, hPrinter, printerName, devModePtr, IntPtr.Zero, DmOutBuffer) >= 0)
                    {
                        ApplyDevMode(devModePtr, landscape, scanOpts, null);
                        DocumentPropertiesW(IntPtr.Zero, hPrinter, printerName, devModePtr, devModePtr, DmInBuffer | DmOutBuffer);
                    }
                    else
                    {
                        Marshal.FreeHGlobal(devModePtr);
                        devModePtr = IntPtr.Zero;
                    }
                }

                hdc = CreateDCW("WINSPOOL", printerName, null, devModePtr);
                if (hdc == IntPtr.Zero)
                    throw new HomeworkException($"无法创建打印机「{printerName}」的打印上下文（Win32 错误 {Marshal.GetLastWin32Error()}）。");

                var docInfo = new DOCINFOW
                {
                    cbSize = Marshal.SizeOf<DOCINFOW>(),
                    lpszDocName = documentTitle,
                };
                if (StartDocW(hdc, ref docInfo) <= 0)
                    throw new HomeworkException($"向打印机「{printerName}」提交打印任务失败（Win32 错误 {Marshal.GetLastWin32Error()}）。");
                docStarted = true;

                var printed = 0;
                for (var i = 0; i < pageNumbers.Count; i++)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        AbortDoc(hdc);
                        aborted = true;
                        cancellationToken.ThrowIfCancellationRequested();
                    }

                    var bmp = pages[pageNumbers[i] - 1];
                    if (StartPage(hdc) <= 0)
                        throw new HomeworkException($"开始打印第 {pageNumbers[i]} 页失败（Win32 错误 {Marshal.GetLastWin32Error()}）。");

                    try
                    {
                        DrawBitmapToPrinterDc(hdc, bmp, 0d, 0d);
                    }
                    finally
                    {
                        EndPage(hdc);
                    }

                    printed++;
                    progress?.Report(printed * 100 / pageNumbers.Count);
                }

                EndDoc(hdc);
                docStarted = false;
                return printed;
            }
            catch
            {
                if (docStarted && !aborted && hdc != IntPtr.Zero)
                    AbortDoc(hdc);
                throw;
            }
            finally
            {
                if (hdc != IntPtr.Zero) DeleteDC(hdc);
                if (devModePtr != IntPtr.Zero) Marshal.FreeHGlobal(devModePtr);
                ClosePrinter(hPrinter);
            }
        }

        private static void ApplyDevMode(IntPtr devModePtr, bool landscape, ScanOrderPrintOptions options, short? driverPaperId)
        {
            var fields = (uint)Marshal.ReadInt32(devModePtr, DmFieldsOffset);
            fields |= DmOrientation | DmCopies | DmDuplex;
            Marshal.WriteInt16(devModePtr, DmOrientationOffset, landscape ? DmOrientLandscape : DmOrientPortrait);

            var standardPaper = options.PaperMode switch
            {
                ScanOrderPaperMode.A3 => DmPaperA3,
                ScanOrderPaperMode.A4 => DmPaperA4,
                ScanOrderPaperMode.A5 => DmPaperA5,
                ScanOrderPaperMode.B4 => DmPaperB4,
                ScanOrderPaperMode.B5 => DmPaperB5,
                ScanOrderPaperMode.Letter => DmPaperLetter,
                _ => (short)0,
            };

            if (options.PaperMode == ScanOrderPaperMode.AutoMatchPage)
            {
                // 保持驱动默认纸张
            }
            else if (driverPaperId is short matchedId && matchedId > 0)
            {
                fields |= DmPaperSize;
                fields &= ~(DmPaperWidth | DmPaperLength);
                Marshal.WriteInt16(devModePtr, DmPaperSizeOffset, matchedId);
            }
            else if (standardPaper != 0)
            {
                fields |= DmPaperSize;
                fields &= ~(DmPaperWidth | DmPaperLength);
                Marshal.WriteInt16(devModePtr, DmPaperSizeOffset, standardPaper);
            }
            else
            {
                // 驱动未内置 8K / 16K / ISO B5 等名目时，使用 DMPAPER_USER + 0.1 mm 精确宽高下发
                var (shortMm, longMm) = ScanOrderPaperCatalog.ResolveDimensionsMm(options.PaperMode);
                fields |= DmPaperSize | DmPaperWidth | DmPaperLength;
                Marshal.WriteInt16(devModePtr, DmPaperSizeOffset, DmPaperUser);
                Marshal.WriteInt16(devModePtr, DmPaperWidthOffset, (short)Math.Round(shortMm * 10d));
                Marshal.WriteInt16(devModePtr, DmPaperLengthOffset, (short)Math.Round(longMm * 10d));
            }

            var copies = (short)Math.Clamp(options.Copies, 1, 99);
            Marshal.WriteInt16(devModePtr, DmCopiesOffset, copies);

            var duplex = options.Duplex switch
            {
                ScanOrderDuplexMode.LongEdge => DmDupVertical,
                ScanOrderDuplexMode.ShortEdge => DmDupHorizontal,
                _ => DmDupSimplex,
            };
            Marshal.WriteInt16(devModePtr, DmDuplexOffset, duplex);
            Marshal.WriteInt32(devModePtr, DmFieldsOffset, unchecked((int)fields));
        }

        /// <summary>
        /// 查询打印机驱动自身声明的纸张表（如复印机驱动内建的 8K / 16K / B4 纸盒），
        /// 优先按实际物理尺寸（±3 mm 容差）匹配，其次按名称关键词匹配。
        /// </summary>
        private static short? TryMatchDriverPaperId(string printerName, ScanOrderPaperMode mode)
        {
            if (mode is ScanOrderPaperMode.AutoMatchPage) return null;
            var isCustomFamily = mode is ScanOrderPaperMode.K8 or ScanOrderPaperMode.K8Small
                or ScanOrderPaperMode.K16 or ScanOrderPaperMode.K16Small or ScanOrderPaperMode.B5Iso;
            if (!isCustomFamily) return null;

            try
            {
                var count = DeviceCapabilitiesW(printerName, null, DcPapers, IntPtr.Zero, IntPtr.Zero);
                if (count <= 0) return null;

                var idBuf = Marshal.AllocHGlobal(count * sizeof(ushort));
                var sizeBuf = Marshal.AllocHGlobal(count * 8);
                var nameBuf = Marshal.AllocHGlobal(count * 64 * sizeof(char));
                try
                {
                    var idsRead = DeviceCapabilitiesW(printerName, null, DcPapers, idBuf, IntPtr.Zero);
                    var sizesRead = DeviceCapabilitiesW(printerName, null, DcPaperSize, sizeBuf, IntPtr.Zero);
                    var namesRead = DeviceCapabilitiesW(printerName, null, DcPaperNames, nameBuf, IntPtr.Zero);
                    var n = Math.Min(count, idsRead);
                    var (targetShort, targetLong) = ScanOrderPaperCatalog.ResolveDimensionsMm(mode);
                    var keyword = ScanOrderPaperCatalog.NameKeyword(mode);

                    short? nameMatch = null;
                    double bestDelta = 6.5d; // 宽+高合计容差（每边约 ±3 mm）
                    short? sizeMatch = null;

                    for (var i = 0; i < n; i++)
                    {
                        var id = (short)Marshal.ReadInt16(idBuf, i * 2);
                        if (id <= 0) continue;

                        if (i < sizesRead)
                        {
                            var px = Marshal.ReadInt32(sizeBuf, i * 8) / 10d;
                            var py = Marshal.ReadInt32(sizeBuf, i * 8 + 4) / 10d;
                            var sMm = Math.Min(px, py);
                            var lMm = Math.Max(px, py);
                            var delta = Math.Abs(sMm - targetShort) + Math.Abs(lMm - targetLong);
                            if (delta < bestDelta)
                            {
                                bestDelta = delta;
                                sizeMatch = id;
                            }
                        }

                        if (nameMatch is null && !string.IsNullOrEmpty(keyword) && i < namesRead)
                        {
                            var name = Marshal.PtrToStringUni(IntPtr.Add(nameBuf, i * 64 * 2), 64)?.TrimEnd('\0').Trim();
                            if (!string.IsNullOrEmpty(name) && name.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                                nameMatch = id;
                        }
                    }

                    return sizeMatch ?? nameMatch;
                }
                finally
                {
                    Marshal.FreeHGlobal(idBuf);
                    Marshal.FreeHGlobal(sizeBuf);
                    Marshal.FreeHGlobal(nameBuf);
                }
            }
            catch
            {
                return null;
            }
        }

        private static void DrawBitmapToPrinterDc(IntPtr hdc, SKBitmap bmp, double offsetXMm, double offsetYMm)
        {
            var dpiX = Math.Max(72, GetDeviceCaps(hdc, LogPixelsX));
            var dpiY = Math.Max(72, GetDeviceCaps(hdc, LogPixelsY));
            var physW = GetDeviceCaps(hdc, PhysicalWidth);
            var physH = GetDeviceCaps(hdc, PhysicalHeight);
            var offX = GetDeviceCaps(hdc, PhysicalOffsetX);
            var offY = GetDeviceCaps(hdc, PhysicalOffsetY);
            if (physW <= 0 || physH <= 0)
            {
                physW = Math.Max(1, GetDeviceCaps(hdc, HorzRes));
                physH = Math.Max(1, GetDeviceCaps(hdc, VertRes));
                offX = 0;
                offY = 0;
            }

            // 以物理纸张全幅尺寸为基准扣除硬边距偏移，使「仅留痕套打」与原始扫描纸严格 1:1 对齐。
            var (fitX, fitY, fitW, fitH) = ScanOrderPrintRenderer.ComputeFitRect(bmp.Width, bmp.Height, physW, physH);
            var calX = Math.Clamp(offsetXMm, -30d, 30d) * dpiX / 25.4d;
            var calY = Math.Clamp(offsetYMm, -30d, 30d) * dpiY / 25.4d;

            var destX = (int)Math.Round(fitX - offX + calX);
            var destY = (int)Math.Round(fitY - offY + calY);
            var destW = Math.Max(1, (int)Math.Round(fitW));
            var destH = Math.Max(1, (int)Math.Round(fitH));

            var header = new BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = bmp.Width,
                // 负数表示自顶向下扫描行，避免图像上下颠倒。
                biHeight = -bmp.Height,
                biPlanes = 1,
                biBitCount = 32,
                biCompression = BiRgb,
                biSizeImage = (uint)bmp.ByteCount,
            };

            var pixels = bmp.GetPixels();
            var drawn = StretchDIBits(
                hdc, destX, destY, destW, destH,
                0, 0, bmp.Width, bmp.Height,
                pixels, ref header, DibRgbColors, SrcCopy);
            if (drawn <= 0)
                throw new HomeworkException($"向打印设备写入图像失败（Win32 错误 {Marshal.GetLastWin32Error()}）。");
        }
    }

    private static class UnixLpPrinter
    {
        public static IReadOnlyList<SystemPrinterInfo> ListPrinters()
        {
            var printers = new List<string>();
            string? defaultName = null;
            try
            {
                var pOut = RunCommand("lpstat", ["-p"]);
                foreach (var raw in pOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (!raw.StartsWith("printer ", StringComparison.OrdinalIgnoreCase)) continue;
                    var parts = raw.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 2) printers.Add(parts[1]);
                }

                var dOut = RunCommand("lpstat", ["-d"]);
                var colon = dOut.LastIndexOf(':');
                if (colon >= 0) defaultName = dOut[(colon + 1)..].Trim();
            }
            catch
            {
                return [];
            }

            return printers
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(n => new SystemPrinterInfo(
                    n,
                    !string.IsNullOrEmpty(defaultName) &&
                    string.Equals(n, defaultName, StringComparison.OrdinalIgnoreCase)))
                .OrderByDescending(p => p.IsDefault)
                .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        public static int Print(
            HomeworkBatch batch,
            IReadOnlyList<int> pageNumbers,
            GradingMarkStyle? markStyle,
            ScanOrderPrintOptions options,
            IProgress<int>? progress,
            CancellationToken cancellationToken)
        {
            var tempPdf = Path.Combine(Path.GetTempPath(), $"teachcraft_print_{Guid.NewGuid():N}.pdf");
            try
            {
                ScanOrderPrintRenderer.WriteScanOrderPdf(
                    batch, tempPdf, markStyle, options.ContentMode, options.PaperMode,
                    pageNumbers, options.OffsetXMm, options.OffsetYMm,
                    progress is null ? null : new Progress<int>(p => progress.Report(Math.Min(90, p * 90 / 100))),
                    cancellationToken,
                    options.PageFilter,
                    options.PadMissingEssayBacks);

                cancellationToken.ThrowIfCancellationRequested();

                var psi = new ProcessStartInfo("lp")
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                };
                psi.ArgumentList.Add("-d");
                psi.ArgumentList.Add(options.PrinterName!);
                psi.ArgumentList.Add("-n");
                psi.ArgumentList.Add(Math.Clamp(options.Copies, 1, 99).ToString());
                psi.ArgumentList.Add("-o");
                psi.ArgumentList.Add(options.Duplex switch
                {
                    ScanOrderDuplexMode.LongEdge => "sides=two-sided-long-edge",
                    ScanOrderDuplexMode.ShortEdge => "sides=two-sided-short-edge",
                    _ => "sides=one-sided",
                });
                if (options.PaperMode != ScanOrderPaperMode.AutoMatchPage)
                {
                    psi.ArgumentList.Add("-o");
                    var media = options.PaperMode switch
                    {
                        ScanOrderPaperMode.A3 or ScanOrderPaperMode.A4 or ScanOrderPaperMode.A5
                            or ScanOrderPaperMode.B4 or ScanOrderPaperMode.B5 or ScanOrderPaperMode.Letter => options.PaperMode.ToString(),
                        _ => BuildCustomMediaArg(options.PaperMode),
                    };
                    psi.ArgumentList.Add($"media={media}");
                }
                psi.ArgumentList.Add(tempPdf);

                using var proc = Process.Start(psi)
                    ?? throw new HomeworkException("无法启动系统打印命令 lp。");
                var stderr = proc.StandardError.ReadToEnd();
                proc.WaitForExit();
                if (proc.ExitCode != 0)
                    throw new HomeworkException($"系统打印命令执行失败：{stderr.Trim()}");

                progress?.Report(100);
                return pageNumbers.Count;
            }
            finally
            {
                try { if (File.Exists(tempPdf)) File.Delete(tempPdf); } catch { }
            }
        }

        public static int PrintBitmaps(
            string documentTitle,
            IReadOnlyList<SKBitmap> pages,
            IReadOnlyList<int> pageNumbers,
            ReportPrintOptions options,
            IProgress<int>? progress,
            CancellationToken cancellationToken)
        {
            var selected = pageNumbers.Select(n => pages[n - 1]).ToList();
            var tempPdf = Path.Combine(Path.GetTempPath(), $"teachcraft_report_{Guid.NewGuid():N}.pdf");
            try
            {
                HomeworkReportPdfExporter.GeneratePdfFromBitmaps(selected, options.Orientation, tempPdf, cancellationToken);
                progress?.Report(60);
                cancellationToken.ThrowIfCancellationRequested();

                var psi = new ProcessStartInfo("lp")
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                };
                psi.ArgumentList.Add("-d");
                psi.ArgumentList.Add(options.PrinterName!);
                psi.ArgumentList.Add("-n");
                psi.ArgumentList.Add(Math.Clamp(options.Copies, 1, 99).ToString());
                psi.ArgumentList.Add("-o");
                psi.ArgumentList.Add(options.Duplex switch
                {
                    ScanOrderDuplexMode.LongEdge => "sides=two-sided-long-edge",
                    ScanOrderDuplexMode.ShortEdge => "sides=two-sided-short-edge",
                    _ => "sides=one-sided",
                });
                psi.ArgumentList.Add("-o");
                psi.ArgumentList.Add("media=A4");
                psi.ArgumentList.Add(tempPdf);

                using var proc = Process.Start(psi)
                    ?? throw new HomeworkException("无法启动系统打印命令 lp。");
                var stderr = proc.StandardError.ReadToEnd();
                proc.WaitForExit();
                if (proc.ExitCode != 0)
                    throw new HomeworkException($"系统打印命令执行失败：{stderr.Trim()}");

                progress?.Report(100);
                return selected.Count;
            }
            finally
            {
                try { if (File.Exists(tempPdf)) File.Delete(tempPdf); } catch { }
            }
        }

        private static string BuildCustomMediaArg(ScanOrderPaperMode mode)
        {
            var (sMm, lMm) = ScanOrderPaperCatalog.ResolveDimensionsMm(mode);
            return $"Custom.{sMm:0.##}x{lMm:0.##}mm";
        }

        private static string RunCommand(string file, IReadOnlyList<string> args)
        {
            var psi = new ProcessStartInfo(file)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var proc = Process.Start(psi);
            if (proc is null) return string.Empty;
            var output = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit();
            return output;
        }
    }
}
