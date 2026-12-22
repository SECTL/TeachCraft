using System.Xml.Linq;

namespace Homework.Core.Scanning;

/// <summary>GET /eSCL/ScannerStatus 的解析结果。</summary>
public sealed record EsclScannerStatus(
    bool Reachable,
    string State,
    IReadOnlyList<string> StateReasons,
    string AdfState,
    int ActiveJobsCount,
    string RawXml)
{
    public string Describe()
    {
        if (!Reachable)
            return "无法读取扫描仪状态。";

        var stateText = State switch
        {
            "Idle" => "设备就绪",
            "Processing" => "正在工作（校准 / 处理中）",
            "Stopped" => "设备已暂停 / 异常",
            _ when !string.IsNullOrWhiteSpace(State) => $"状态：{State}",
            _ => "设备已响应",
        };

        var adfText = AdfState switch
        {
            "ScannerAdfLoaded" => "输稿器有纸",
            "ScannerAdfEmpty" => "输稿器无纸（可用稿台玻璃）",
            "ScannerAdfJam" => "输稿器卡纸",
            "ScannerAdfDoorOpen" => "输稿器盖未合上",
            "ScannerAdfProcessing" => "输稿器进纸中",
            _ => string.Empty,
        };

        var parts = new List<string> { stateText };
        if (!string.IsNullOrWhiteSpace(adfText))
            parts.Add(adfText);
        if (ActiveJobsCount > 0)
            parts.Add($"进行中任务 {ActiveJobsCount}");

        var reasons = StateReasons.Where(r => !string.IsNullOrWhiteSpace(r) && r != "None").ToList();
        if (reasons.Count > 0)
            parts.Add($"原因：{string.Join(", ", reasons)}");

        return string.Join(" · ", parts);
    }
}

/// <summary>GET /eSCL/ScannerCapabilities 的解析结果。</summary>
public sealed record EsclDeviceCapabilities(
    string Version,
    string MakeAndModel,
    string SerialNumber,
    IReadOnlyList<ScanSource> Sources,
    IReadOnlyList<ScanColorMode> ColorModes,
    IReadOnlyList<int> Resolutions,
    IReadOnlyList<string> DocumentFormats,
    IReadOnlyList<string> Intents,
    int MaxWidth300ths,
    int MaxHeight300ths,
    string RawXml)
{
    public string Summary()
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(MakeAndModel))
            parts.Add(MakeAndModel);
        if (!string.IsNullOrWhiteSpace(Version))
            parts.Add($"eSCL {Version}");
        if (Sources.Count > 0)
            parts.Add(string.Join(" / ", Sources.Select(ScanSettingsText.SourceLabel)));
        if (Resolutions.Count > 0)
            parts.Add($"{string.Join(" / ", Resolutions.OrderBy(v => v))} dpi");
        if (ColorModes.Count > 0)
            parts.Add(string.Join(" / ", ColorModes.Select(ScanSettingsText.ColorModeLabel)));
        if (DocumentFormats.Count > 0)
            parts.Add(string.Join(" / ", DocumentFormats));
        if (MaxWidth300ths > 0 && MaxHeight300ths > 0)
        {
            var wMm = Math.Round(MaxWidth300ths * 25.4 / 300.0);
            var hMm = Math.Round(MaxHeight300ths * 25.4 / 300.0);
            parts.Add($"最大 {wMm:0}×{hMm:0} mm");
        }

        return parts.Count > 0 ? string.Join(" · ", parts) : "已读取能力响应，未识别出明细项";
    }
}

/// <summary>纯 eSCL XML 构造与解析工具；命名空间无关解析，兼容不同厂商前缀。</summary>
public static class EsclXml
{
    public static readonly XNamespace ScanNs = "http://schemas.hp.com/imaging/escl/2011/05/03";
    public static readonly XNamespace PwgNs = "http://www.pwg.org/schemas/2010/12/sm";

    public static string BuildScanSettingsXml(EsclScanProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var normalized = profile.Normalized();

        var root = new XElement(
            ScanNs + "ScanSettings",
            new XAttribute(XNamespace.Xmlns + "scan", ScanNs),
            new XAttribute(XNamespace.Xmlns + "pwg", PwgNs));

        var version = EsclProfileText.ProtocolVersionWireValue(normalized.ProtocolVersion);
        if (!string.IsNullOrEmpty(version))
            root.Add(new XElement(PwgNs + "Version", version));

        var intent = EsclProfileText.IntentWireValue(normalized.Intent);
        if (!string.IsNullOrEmpty(intent))
            root.Add(new XElement(ScanNs + "Intent", intent));

        if (normalized.IncludeScanRegions && normalized.GetScanRegionMm() is { } region)
        {
            var xOffset = EsclScanProfile.MillimetersToThreeHundredthsOfInches(region.XOffsetMm);
            var yOffset = EsclScanProfile.MillimetersToThreeHundredthsOfInches(region.YOffsetMm);
            var width = Math.Max(1, EsclScanProfile.MillimetersToThreeHundredthsOfInches(region.WidthMm));
            var height = Math.Max(1, EsclScanProfile.MillimetersToThreeHundredthsOfInches(region.HeightMm));

            root.Add(new XElement(
                PwgNs + "ScanRegions",
                new XElement(
                    PwgNs + "ScanRegion",
                    new XElement(PwgNs + "ContentRegionUnits", "escl:ThreeHundredthsOfInches"),
                    new XElement(PwgNs + "Height", height),
                    new XElement(PwgNs + "Width", width),
                    new XElement(PwgNs + "XOffset", xOffset),
                    new XElement(PwgNs + "YOffset", yOffset))));
        }

        root.Add(new XElement(PwgNs + "InputSource", normalized.IsFeeder ? "Feeder" : "Platen"));

        if (normalized.IsDuplex)
            root.Add(new XElement(ScanNs + "Duplex", "true"));
        else if (normalized.IsFeeder && normalized.SendDuplexFalseWhenSimplex)
            root.Add(new XElement(ScanNs + "Duplex", "false"));

        root.Add(new XElement(ScanNs + "ColorMode", EsclProfileText.ColorModeWireValue(normalized.ColorMode)));

        var mime = EsclProfileText.MimeType(normalized.DocumentFormat);
        root.Add(new XElement(PwgNs + "DocumentFormat", mime));
        if (normalized.IncludeDocumentFormatExt)
            root.Add(new XElement(ScanNs + "DocumentFormatExt", mime));

        root.Add(new XElement(ScanNs + "XResolution", normalized.ResolutionDpi));
        root.Add(new XElement(ScanNs + "YResolution", normalized.ResolutionDpi));

        if (normalized.CompressionFactor is int compression)
            root.Add(new XElement(ScanNs + "CompressionFactor", compression));
        if (normalized.Brightness is int brightness)
            root.Add(new XElement(ScanNs + "Brightness", brightness));
        if (normalized.Contrast is int contrast)
            root.Add(new XElement(ScanNs + "Contrast", contrast));

        var document = new XDocument(new XDeclaration("1.0", "UTF-8", null), root);
        return document.ToString(SaveOptions.DisableFormatting);
    }

    public static EsclScannerStatus ParseScannerStatus(string xml)
    {
        if (string.IsNullOrWhiteSpace(xml))
            return new EsclScannerStatus(true, string.Empty, [], string.Empty, 0, xml ?? string.Empty);

        try
        {
            var doc = XDocument.Parse(xml);
            var root = doc.Root;
            if (root is null)
                return new EsclScannerStatus(true, string.Empty, [], string.Empty, 0, xml);

            var state = FirstValue(root, "State");
            var adf = FirstValue(root, "AdfState");
            var reasons = root.Descendants()
                .Where(el => el.Name.LocalName.Equals("StateReason", StringComparison.OrdinalIgnoreCase)
                             || el.Name.LocalName.Equals("StateReasons", StringComparison.OrdinalIgnoreCase))
                .Select(el => el.Value.Trim())
                .Where(v => !string.IsNullOrWhiteSpace(v))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var activeJobs = root.Descendants()
                .Where(el => el.Name.LocalName.Equals("JobInfo", StringComparison.OrdinalIgnoreCase))
                .Count(el =>
                {
                    var jobState = FirstValue(el, "JobState");
                    return jobState.Equals("Pending", StringComparison.OrdinalIgnoreCase)
                           || jobState.Equals("Processing", StringComparison.OrdinalIgnoreCase);
                });

            return new EsclScannerStatus(true, state, reasons, adf, activeJobs, xml);
        }
        catch
        {
            return new EsclScannerStatus(true, string.Empty, [], string.Empty, 0, xml);
        }
    }

    public static EsclDeviceCapabilities ParseScannerCapabilities(string xml)
    {
        if (string.IsNullOrWhiteSpace(xml))
        {
            return new EsclDeviceCapabilities(
                string.Empty, string.Empty, string.Empty, [], [], [], [], [], 0, 0, xml ?? string.Empty);
        }

        try
        {
            var doc = XDocument.Parse(xml);
            var root = doc.Root;
            if (root is null)
            {
                return new EsclDeviceCapabilities(
                    string.Empty, string.Empty, string.Empty, [], [], [], [], [], 0, 0, xml);
            }

            var version = FirstValue(root, "Version");
            var model = FirstValue(root, "MakeAndModel");
            var serial = FirstValue(root, "SerialNumber");

            var sources = new List<ScanSource>();
            if (HasElement(root, "Platen"))
                sources.Add(ScanSource.Flatbed);
            if (HasElement(root, "AdfSimplexInputCaps") || HasElement(root, "Adf"))
                sources.Add(ScanSource.FeederSingle);
            if (HasElement(root, "AdfDuplexInputCaps"))
                sources.Add(ScanSource.FeederDuplex);

            var colorModes = new List<ScanColorMode>();
            foreach (var rawColor in AllValues(root, "ColorMode"))
            {
                if (rawColor.StartsWith("RGB", StringComparison.OrdinalIgnoreCase)
                    && !colorModes.Contains(ScanColorMode.Color))
                    colorModes.Add(ScanColorMode.Color);
                else if (rawColor.StartsWith("Grayscale", StringComparison.OrdinalIgnoreCase)
                         && !colorModes.Contains(ScanColorMode.Grayscale))
                    colorModes.Add(ScanColorMode.Grayscale);
                else if (rawColor.StartsWith("BlackAndWhite", StringComparison.OrdinalIgnoreCase)
                         && !colorModes.Contains(ScanColorMode.BlackWhite))
                    colorModes.Add(ScanColorMode.BlackWhite);
            }

            var resolutions = new HashSet<int>();
            foreach (var rawDpi in AllValues(root, "XResolution"))
            {
                if (int.TryParse(rawDpi, out var dpi) && dpi is >= 50 and <= 2400)
                    resolutions.Add(dpi);
            }

            foreach (var range in root.Descendants()
                         .Where(el => el.Name.LocalName.Equals("XResolutionRange", StringComparison.OrdinalIgnoreCase)))
            {
                if (int.TryParse(FirstValue(range, "Min"), out var min)
                    && int.TryParse(FirstValue(range, "Max"), out var max)
                    && max >= min)
                {
                    foreach (var std in EsclProfileText.StandardResolutions)
                    {
                        if (std >= min && std <= max)
                            resolutions.Add(std);
                    }
                }
            }

            var formats = AllValues(root, "DocumentFormat")
                .Concat(AllValues(root, "DocumentFormatExt"))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var intents = AllValues(root, "Intent")
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var maxWidth = AllIntValues(root, "MaxWidth").DefaultIfEmpty(0).Max();
            var maxHeight = AllIntValues(root, "MaxHeight").DefaultIfEmpty(0).Max();

            return new EsclDeviceCapabilities(
                version,
                model,
                serial,
                sources,
                colorModes,
                resolutions.OrderBy(v => v).ToList(),
                formats,
                intents,
                maxWidth,
                maxHeight,
                xml);
        }
        catch
        {
            return new EsclDeviceCapabilities(
                string.Empty, string.Empty, string.Empty, [], [], [], [], [], 0, 0, xml);
        }
    }

    private static bool HasElement(XElement root, string localName) =>
        root.Descendants().Any(el => el.Name.LocalName.Equals(localName, StringComparison.OrdinalIgnoreCase));

    private static string FirstValue(XElement root, string localName) =>
        root.Descendants()
            .FirstOrDefault(el => el.Name.LocalName.Equals(localName, StringComparison.OrdinalIgnoreCase)
                                  && !el.HasElements)?
            .Value.Trim() ?? string.Empty;

    private static IEnumerable<string> AllValues(XElement root, string localName) =>
        root.Descendants()
            .Where(el => el.Name.LocalName.Equals(localName, StringComparison.OrdinalIgnoreCase)
                         && !el.HasElements)
            .Select(el => el.Value.Trim())
            .Where(v => !string.IsNullOrWhiteSpace(v));

    private static IEnumerable<int> AllIntValues(XElement root, string localName)
    {
        foreach (var raw in AllValues(root, localName))
        {
            if (int.TryParse(raw, out var value) && value > 0)
                yield return value;
        }
    }
}
