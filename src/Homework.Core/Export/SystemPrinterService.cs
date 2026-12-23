using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Homework.Core.Grading;
using Homework.Core.Models;
using SkiaSharp;

namespace Homework.Core.Export;

/// <summary>本机可用打印机信息。</summary>
public sealed record SystemPrinterInfo(string Name, bool IsDefault);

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

        var ordered = ScanOrderPrintRenderer.GetOrderedPages(batch);
        if (ordered.Count == 0)
            throw new HomeworkException("当前批次还没有任何页面，无法打印。");

        var pageNumbers = ScanOrderPageRangeParser.Parse(options.PageRangeText, ordered.Count);
        var printerName = options.PrinterName?.Trim();
        if (string.IsNullOrEmpty(printerName))
        {
            printerName = ListPrinters().FirstOrDefault(p => p.IsDefault)?.Name
                          ?? ListPrinters().FirstOrDefault()?.Name;
        }
        if (string.IsNullOrEmpty(printerName))
            throw new HomeworkException("未检测到可用打印机，请检查连接或改用「导出整份 PDF」。");

        if (OperatingSystem.IsWindows())
            return WinSpoolPrinter.Print(batch, ordered, pageNumbers, markStyle, options with { PrinterName = printerName }, progress, cancellationToken);
        if (OperatingSystem.IsMacOS() || OperatingSystem.IsLinux())
            return UnixLpPrinter.Print(batch, pageNumbers, markStyle, options with { PrinterName = printerName }, progress, cancellationToken);

        throw new HomeworkException("当前平台暂不支持直接打印，请改用「导出整份 PDF」。");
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
        private const int DmCopiesOffset = 86;
        private const int DmDuplexOffset = 94;

        private const uint DmOrientation = 0x00000001u;
        private const uint DmPaperSize = 0x00000002u;
        private const uint DmCopies = 0x00000100u;
        private const uint DmDuplex = 0x00001000u;

        private const short DmOrientPortrait = 1;
        private const short DmOrientLandscape = 2;
        private const short DmPaperA3 = 8;
        private const short DmPaperA4 = 9;
        private const short DmPaperB5 = 13;
        private const short DmDupSimplex = 1;
        private const short DmDupVertical = 2;
        private const short DmDupHorizontal = 3;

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
            IReadOnlyList<HomeworkPage> orderedPages,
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
                var firstPage = orderedPages[pageNumbers[0] - 1];
                var currentLandscape = firstPage.PixelWidth > firstPage.PixelHeight;
                var devModeSize = DocumentPropertiesW(IntPtr.Zero, hPrinter, printerName, IntPtr.Zero, IntPtr.Zero, 0);
                if (devModeSize >= DmDuplexOffset + 2)
                {
                    devModePtr = Marshal.AllocHGlobal(devModeSize);
                    if (DocumentPropertiesW(IntPtr.Zero, hPrinter, printerName, devModePtr, IntPtr.Zero, DmOutBuffer) >= 0)
                    {
                        ApplyDevMode(devModePtr, currentLandscape, options);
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

                    var page = orderedPages[pageNumbers[i] - 1];
                    var pageLandscape = page.PixelWidth > page.PixelHeight;

                    // 单面打印时允许逐页切换横竖向；双面打印保持统一纸向，防止驱动中途强制翻出半张纸。
                    if (options.Duplex == ScanOrderDuplexMode.Simplex &&
                        pageLandscape != currentLandscape &&
                        devModePtr != IntPtr.Zero)
                    {
                        ApplyDevMode(devModePtr, pageLandscape, options);
                        DocumentPropertiesW(IntPtr.Zero, hPrinter, printerName, devModePtr, devModePtr, DmInBuffer | DmOutBuffer);
                        ResetDCW(hdc, devModePtr);
                        currentLandscape = pageLandscape;
                    }

                    if (StartPage(hdc) <= 0)
                        throw new HomeworkException($"开始打印第 {pageNumbers[i]} 页失败（Win32 错误 {Marshal.GetLastWin32Error()}）。");

                    try
                    {
                        var hasMarks = page.Grading is { Count: > 0 };
                        var isBlankOverlay = options.ContentMode == ScanOrderContentMode.MarksOnlyOverlay && !hasMarks;
                        if (!isBlankOverlay)
                        {
                            using var bmp = ScanOrderPrintRenderer.RenderPageToOpaqueBitmap(
                                batch, page, markStyle, options.ContentMode, ScanOrderPrintRenderer.DefaultPrintMaxEdge, GradingOptions.PdfDpi);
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

        private static void ApplyDevMode(IntPtr devModePtr, bool landscape, ScanOrderPrintOptions options)
        {
            var fields = (uint)Marshal.ReadInt32(devModePtr, DmFieldsOffset);
            fields |= DmOrientation | DmCopies | DmDuplex;
            Marshal.WriteInt16(devModePtr, DmOrientationOffset, landscape ? DmOrientLandscape : DmOrientPortrait);

            var paper = options.PaperMode switch
            {
                ScanOrderPaperMode.A4 => DmPaperA4,
                ScanOrderPaperMode.A3 => DmPaperA3,
                ScanOrderPaperMode.B5 => DmPaperB5,
                _ => (short)0,
            };
            if (paper != 0)
            {
                fields |= DmPaperSize;
                Marshal.WriteInt16(devModePtr, DmPaperSizeOffset, paper);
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
                    cancellationToken);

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
                if (options.PaperMode is ScanOrderPaperMode.A4 or ScanOrderPaperMode.A3 or ScanOrderPaperMode.B5)
                {
                    psi.ArgumentList.Add("-o");
                    psi.ArgumentList.Add($"media={options.PaperMode}");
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
