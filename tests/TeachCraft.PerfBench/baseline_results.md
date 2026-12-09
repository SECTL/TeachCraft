# TeachCraft Performance Benchmark Baseline

- **Timestamp (UTC)**: `2026-12-09T01:57:43.1767161+00:00`
- **Configuration**: `Release`
- **Runtime**: `.NET 10.0.15` on `Microsoft Windows 10.0.26300`
- **Total Wall Time**: `118180.4 ms` (118.18 s)
- **All Verified**: `True` (32 benchmarks)

| ID | Group | Benchmark | Warmup / Iters | P50 (ms) | P95 (ms) | Min (ms) | Max (ms) | Throughput | Alloc P50 (MB) | Peak WS (MB) | Verification |
|---|---|---|---|---:|---:|---:|---:|---:|---:|---:|---|
| `B1_GradeWeave_20Classes` | B1-GradeWeave-Scheduler | WeaveScheduler.Generate (20 classes / 62 teachers / 694 lessons) | 1/3 | 144.70 | 166.42 | 143.97 | 168.83 | 4796.0 lessons/s | 257.10 | 110.6 | PASS: 20 classes, 694/694 placed, 0 hard conflicts, deterministic |
| `B1_GradeWeave_40Classes` | B1-GradeWeave-Scheduler | WeaveScheduler.Generate (40 classes / 120 teachers / 1394 lessons) | 1/2 | 957.37 | 959.85 | 954.60 | 960.13 | 1456.1 lessons/s | 1010.42 | 115.0 | PASS: 40 classes, 1394/1394 placed, 0 hard conflicts, deterministic |
| `B2_GradeWeave_Import` | B2-GradeWeave-IO | WeaveWorkbookImporter.Import (20 classes / 62 teachers / 694 lessons) | 1/4 | 27.77 | 30.08 | 26.74 | 30.46 | 24992.5 lessons/s | 5.79 | 151.2 | PASS: 20 classes, 62 teachers, 694 baseline lessons |
| `B2_GradeWeave_ConflictAnalyze` | B2-GradeWeave-IO | ConflictAnalyzer.Analyze (20 classes / 694 lessons) | 1/10 | 1.23 | 1.28 | 1.13 | 1.28 | 564640.8 lessons/s | 0.85 | 155.3 | PASS: total=0, hard=0 |
| `B2_GradeWeave_Export_Software` | B2-GradeWeave-IO | WeaveExcelExporter.Export (Software) | 1/3 | 432.21 | 437.49 | 348.31 | 438.08 | 203.6 sheets/s | 66.65 | 166.5 | PASS: 88 non-empty sheets (Software) |
| `B2_GradeWeave_Export_Reference` | B2-GradeWeave-IO | WeaveExcelExporter.Export (Reference) | 1/3 | 165.33 | 250.19 | 137.92 | 259.62 | 532.3 sheets/s | 74.86 | 174.0 | PASS: 88 non-empty sheets (Reference) |
| `B3_GradeStrip_IsReportFile` | B3-GradeStrip | OverviewReportImporter.IsReportFile (3,000-row .xlsx) | 1/4 | 17.93 | 19.74 | 16.63 | 19.95 | 55.8 files/s | 2.22 | 178.0 | PASS: IsReportFile == false |
| `B3_GradeStrip_Import` | B3-GradeStrip | GradeSheetImporter.Load (3,000 students x 20 classes x 10 subjects) | 1/3 | 315.15 | 330.96 | 299.97 | 332.72 | 9519.2 students/s | 58.58 | 188.3 | PASS: 3,000 students, 10 subjects, 20 classes |
| `B3_GradeStrip_OverviewAndDetail` | B3-GradeStrip | MainViewModel (BuildOverview via ExcludeAbsent + OpenStudent) | 1/5 | 5.15 | 17.56 | 4.56 | 20.29 | 582366.0 students/s | 1.23 | 196.9 | PASS: Kpis=4, SubjectStats=10, Students=3000, Visible=50, Detail!=null |
| `B3_GradeStrip_Export` | B3-GradeStrip | ScoreStripExporter.Export (3,000 students -> 376 sheets) | 1/2 | 2815.56 | 2816.99 | 2813.97 | 2817.15 | 133.5 sheets/s | 940.73 | 274.9 | PASS: 3,000 students, 376 verified sheets |
| `B4_WorkFolio_ImportPdf` | B4-WorkFolio-Thumbs | PageImporter.ImportPdf (100-page synthetic PDF) | 1/2 | 4032.78 | 4040.91 | 4023.75 | 4041.81 | 24.8 pages/s | 2.47 | 274.9 | PASS: 100 pages imported, 100 PNGs (8213 KB) |
| `B4_WorkFolio_UiDecode` | B4-WorkFolio-Thumbs | PathToBitmapConverter.Convert (100 thumbnails -> Avalonia Bitmap) | 1/4 | 279.54 | 287.87 | 276.92 | 289.21 | 357.7 bitmaps/s | 0.23 | 738.2 | PASS: 100 Avalonia Bitmaps decoded, 530.4 MB pixels |
| `B4_WorkFolio_RefreshAndMatch` | B4-WorkFolio-Thumbs | BatchWorkspaceViewModel (AttachThumbnailCache + 40 MatchStudent cycles) | 1/4 | 348.07 | 373.81 | 316.23 | 377.41 | 114.9 matches/s | 12.99 | 738.2 | PASS: 40 matched, 60 pending, Snapshot JSON roundtrip valid |
| `B5_WorkFolio_Export_RenameArchive` | B5-WorkFolio-ExportFillIn | HomeworkExporter.Execute (RenameArchive: 100 split PDFs) | 1/2 | 742.20 | 746.05 | 737.92 | 746.48 | 134.7 files/s | 125.79 | 738.2 | PASS: 100 PDFs x 1 page(s) verified via PdfSharp |
| `B5_WorkFolio_Export_MergePdf` | B5-WorkFolio-ExportFillIn | HomeworkExporter.Execute (MergePdf: 50 x 2-page PDFs) | 1/2 | 825.01 | 829.50 | 820.03 | 829.99 | 60.6 files/s | 123.54 | 738.2 | PASS: 50 PDFs x 2 page(s) verified via PdfSharp |
| `B5_WorkFolio_FillInDetect` | B5-WorkFolio-ExportFillIn | FillInDetector.Detect (30 x 1600x2200 pages, 8-col x 10-row grid) | 1/4 | 130.24 | 130.97 | 127.14 | 131.09 | 230.3 pages/s | 0.03 | 738.2 | PASS: 30/30 pages Succeeded with exact 8-digit sequences |
| `B6_Tool05_PdfToWord_KeepLayout` | B6-SmallTools | PdfToolbox.PdfToWord (keepLayout=true, 16-page PDF -> DOCX) | 1/2 | 918.22 | 925.05 | 910.64 | 925.81 | 17.4 pages/s | 6.21 | 738.2 | PASS: valid .docx with 16 ImageParts |
| `B6_Tool12_ExcelClassSplit` | B6-SmallTools | ExcelClassSplitter.Split (3,000 rows x 20 classes) | 1/2 | 523.48 | 532.92 | 512.98 | 533.97 | 5730.9 rows/s | 110.63 | 738.2 | PASS: 20 .xlsx files, 3000 total data rows |
| `B6_Tool14_Certificate_RenderPdf` | B6-SmallTools | CertificateRenderer.RenderPdf (150 records -> 150-page PDF) | 1/2 | 867.84 | 871.82 | 863.42 | 872.26 | 172.8 certs/s | 0.18 | 738.2 | PASS: 150-page certificate PDF verified |
| `B6_Tool14_Certificate_Preview` | B6-SmallTools | CertificateRenderer.RenderPreview (10 calls) | 1/3 | 480.54 | 500.20 | 444.99 | 502.38 | 20.8 previews/s | 0.23 | 738.2 | PASS: 10 preview PNGs (1200x848) |
| `B6_Tool13_ExamPaperLayout` | B6-SmallTools | ExamPaperLayoutToolbox.Layout (8-page A4 TwoUp @ 300 DPI) | 1/2 | 1673.82 | 1688.18 | 1657.86 | 1689.77 | 4.8 pages/s | 789.17 | 738.2 | PASS: 8 -> 4-page 2-up PDF verified |
| `B6_Tool13_ExamPaperLayout_Preview` | B6-SmallTools | ExamPaperLayoutPreviewRenderer.Render (8-page PDF) | 1/4 | 44.71 | 45.67 | 43.97 | 45.81 | 22.4 previews/s | 0.27 | 738.2 | PASS: preview PNG 1404x993 |
| `B6_Tool04_ImageWatermark` | B6-SmallTools | ImageToolbox.Watermark (2400x1800 PNG) | 1/4 | 207.74 | 210.61 | 206.86 | 211.02 | 4.8 images/s | 0.03 | 738.2 | PASS: 2400x1800 watermarked PNG verified |
| `B6_Tool04_ImageWatermark_Preview` | B6-SmallTools | ImageToolbox.RenderWatermarkPreview (10 calls) | 1/3 | 174.02 | 176.25 | 173.27 | 176.49 | 57.5 previews/s | 0.19 | 738.2 | PASS: 10 preview PNGs (240x180) |
| `B6_RemainingTools_Smoke` | B6-SmallTools | Remaining 9 small tools (Convert/Resize/Compress/ImagesToPdf/PdfToImages/Merge/Split/WordToPdf/RosterCompare) | 0/1 | 398.84 | 398.84 | 398.84 | 398.84 | 22.6 tools/s | 19.88 | 738.2 | PASS: all 9 remaining tools verified |
| `B7_ClassBlock_Import` | B7-AppsAndHost | MasterScheduleImporter.Import (20-class master .xlsx) | 1/4 | 8.60 | 8.83 | 8.17 | 8.83 | 2324.8 classes/s | 3.63 | 738.2 | PASS: 20 classes imported |
| `B7_ClassBlock_BuildAndRender` | B7-AppsAndHost | ClassBlock (20x TimetableBuilder.Build + RenderPngBytes + 1x RenderPdf) | 1/2 | 3506.94 | 3530.59 | 3480.66 | 3533.22 | 5.7 classes/s | 5.60 | 738.2 | PASS: 20 PNGs + 1-page PDF verified |
| `B7_MeetRoster_Import` | B7-AppsAndHost | OrderBookImporter.Import (60 classes x 30 athletes) | 1/3 | 44.21 | 55.38 | 44.05 | 56.62 | 40711.0 athletes/s | 20.88 | 738.2 | PASS: 60 classes, 1,800 athletes imported |
| `B7_MeetRoster_BuildAndPreview` | B7-AppsAndHost | MeetRoster (MeetExportBuilder.Build + RenderPreviewPages(1)) | 1/3 | 10.27 | 10.75 | 10.07 | 10.80 | 5840.1 classes/s | 2.13 | 738.2 | PASS: 60 summaries, 1 preview PNG verified |
| `B7_MeetRoster_ExportPdf` | B7-AppsAndHost | MeetPdfExporter.Export (60 classes -> multi-page handbook PDF) | 0/1 | 25252.14 | 25252.14 | 25252.14 | 25252.14 | 2.4 classes/s | 28.19 | 738.2 | PASS: 107-page handbook PDF verified |
| `B7_SeatGrid_All` | B7-AppsAndHost | SeatGrid (56 students: Arrange + Compose + RenderPngBytes + ExcelExport) | 1/5 | 67.60 | 75.16 | 62.89 | 75.21 | 828.4 students/s | 6.78 | 738.2 | PASS: 56/56 seated, PNG + 4-sheet xlsx verified |
| `B7_MainHost_StartupAndSearch` | B7-AppsAndHost | TeachCraft.App MainViewModel (isolated settings load + 50-keystroke SearchText + ResultBrush) | 1/5 | 3.25 | 3.65 | 2.94 | 3.67 | 15365.2 queries/s | 1.26 | 738.2 | PASS: 50 queries deterministic, MatchCount=21, tools=4/6/4 |

## Custom Counters

- **`B1_GradeWeave_20Classes`**: classes=20, lessons=694, hardConflicts=0
- **`B1_GradeWeave_40Classes`**: classes=40, lessons=1394, hardConflicts=0
- **`B2_GradeWeave_ConflictAnalyze`**: totalConflicts=0, hardConflicts=0
- **`B2_GradeWeave_Export_Software`**: sheetCount=88
- **`B2_GradeWeave_Export_Reference`**: sheetCount=88
- **`B3_GradeStrip_Import`**: students=3000, subjects=10, classes=20
- **`B3_GradeStrip_Export`**: sheetCount=376
- **`B4_WorkFolio_ImportPdf`**: thumbnailFiles=100, thumbnailFileBytes=8409929
- **`B4_WorkFolio_UiDecode`**: thumbnailFileBytes=8409929, decodedPixelBytes=556149200
- **`B5_WorkFolio_Export_RenameArchive`**: filesWritten=100
- **`B5_WorkFolio_Export_MergePdf`**: filesWritten=50
- **`B7_MeetRoster_ExportPdf`**: pdfPages=107
