using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Homework.Core;
using Homework.Core.Scanning;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;
using SkiaSharp;

namespace TeachCraft.Tests;

public sealed class HomeworkEsclCoreTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "hw-escl-core-" + Guid.NewGuid().ToString("N"));

    public HomeworkEsclCoreTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch
        {
        }
    }

    [Fact]
    public void ProfileDefaults_ContainNoHardcodedHostOrModel()
    {
        var profile = new EsclScanProfile();

        Assert.Equal(string.Empty, profile.Host);
        Assert.Null(profile.Port);
        Assert.Equal("/eSCL", profile.RootPath);
        Assert.True(profile.BypassProxy);
        Assert.False(profile.IgnoreCertificateErrors);
        Assert.Equal(string.Empty, profile.Username);
        Assert.Equal(string.Empty, profile.OutputDirectory);
    }

    [Theory]
    [InlineData("192.0.2.10", EsclScheme.Http, null, "/eSCL", "http://192.0.2.10/eSCL")]
    [InlineData("scanner.local", EsclScheme.Https, 8443, "custom/escl/", "https://scanner.local:8443/custom/escl")]
    [InlineData("192.0.2.20:8080", EsclScheme.Http, null, "/eSCL", "http://192.0.2.20:8080/eSCL")]
    [InlineData("https://192.0.2.30:9443/ipp/escl", EsclScheme.Http, null, "/eSCL", "https://192.0.2.30:9443/ipp/escl")]
    [InlineData("fe80::1", EsclScheme.Http, 80, "/eSCL", "http://[fe80::1]/eSCL")]
    public void TryBuildBaseUri_ParsesUniversalInputs(
        string host,
        EsclScheme scheme,
        int? port,
        string rootPath,
        string expected)
    {
        var profile = new EsclScanProfile
        {
            Host = host,
            Scheme = scheme,
            Port = port,
            RootPath = rootPath,
        };

        var ok = profile.TryBuildBaseUri(out var uri, out var error);

        Assert.True(ok, error);
        Assert.Equal(expected, uri?.AbsoluteUri);
    }

    [Theory]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData("192.0.2.10", 70000)]
    [InlineData("192.0.2.10:99999", null)]
    [InlineData("not a host!", null)]
    public void TryBuildBaseUri_RejectsInvalidInputs(string host, int? port)
    {
        var profile = new EsclScanProfile { Host = host, Port = port };

        var ok = profile.TryBuildBaseUri(out var uri, out var error);

        Assert.False(ok);
        Assert.Null(uri);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void ScanTaskPreferences_RoundTripsEsclWithoutPassword_AndLoadsOldJson()
    {
        var path = Path.Combine(_root, "scan-task.json");
        var store = new ScanTaskPreferencesStore(path);
        var prefs = new ScanTaskPreferences
        {
            InboxFolder = Path.Combine(_root, "inbox"),
            Escl = new EsclScanProfile
            {
                Scheme = EsclScheme.Https,
                Host = "scanner.local",
                Port = 8443,
                RootPath = "/alt/eSCL",
                BypassProxy = false,
                IgnoreCertificateErrors = true,
                Username = "teacher",
                Source = ScanSource.FeederDuplex,
                PageSize = EsclPageSize.Custom,
                CustomXOffsetMm = 5,
                CustomYOffsetMm = 10,
                CustomWidthMm = 200,
                CustomHeightMm = 280,
                ResolutionDpi = 400,
                ColorMode = ScanColorMode.Grayscale,
                Intent = EsclIntent.TextAndGraphic,
                DocumentFormat = EsclDocumentFormat.Png,
                PageLimit = ScanPageLimit.All,
                MaxPagesOverride = 40,
                RotateMode = EsclRotateMode.CounterClockwise90,
                OutputMode = EsclOutputMode.MergedPdf,
                ProtocolVersion = EsclProtocolVersion.V26,
                IncludeDocumentFormatExt = false,
                SendDuplexFalseWhenSimplex = true,
                DeleteJobWhenFinished = false,
                CompressionFactor = 85,
                Brightness = 10,
                Contrast = -5,
                PollIntervalMs = 600,
            },
        };

        Assert.True(store.TrySave(prefs));
        var json = File.ReadAllText(path);
        Assert.DoesNotContain("Password", json, StringComparison.OrdinalIgnoreCase);

        var loaded = store.Load();
        Assert.Equal(EsclScheme.Https, loaded.Escl.Scheme);
        Assert.Equal("scanner.local", loaded.Escl.Host);
        Assert.Equal(8443, loaded.Escl.Port);
        Assert.Equal("/alt/eSCL", loaded.Escl.RootPath);
        Assert.False(loaded.Escl.BypassProxy);
        Assert.True(loaded.Escl.IgnoreCertificateErrors);
        Assert.Equal("teacher", loaded.Escl.Username);
        Assert.Equal(ScanSource.FeederDuplex, loaded.Escl.Source);
        Assert.Equal(EsclPageSize.Custom, loaded.Escl.PageSize);
        Assert.Equal(200, loaded.Escl.CustomWidthMm);
        Assert.Equal(400, loaded.Escl.ResolutionDpi);
        Assert.Equal(EsclIntent.TextAndGraphic, loaded.Escl.Intent);
        Assert.Equal(EsclDocumentFormat.Png, loaded.Escl.DocumentFormat);
        Assert.Equal(40, loaded.Escl.MaxPagesOverride);
        Assert.Equal(EsclRotateMode.CounterClockwise90, loaded.Escl.RotateMode);
        Assert.Equal(EsclOutputMode.MergedPdf, loaded.Escl.OutputMode);
        Assert.Equal(EsclProtocolVersion.V26, loaded.Escl.ProtocolVersion);
        Assert.False(loaded.Escl.IncludeDocumentFormatExt);
        Assert.True(loaded.Escl.SendDuplexFalseWhenSimplex);
        Assert.False(loaded.Escl.DeleteJobWhenFinished);
        Assert.Equal(85, loaded.Escl.CompressionFactor);
        Assert.Equal(10, loaded.Escl.Brightness);
        Assert.Equal(-5, loaded.Escl.Contrast);
        Assert.Equal(600, loaded.Escl.PollIntervalMs);

        // 旧版 JSON 不含 Escl 字段时应平滑回落默认配置
        var legacyPath = Path.Combine(_root, "legacy.json");
        File.WriteAllText(legacyPath, JsonSerializer.Serialize(new { InboxFolder = "C:\\inbox", ResolutionDpi = 300 }));
        var legacy = new ScanTaskPreferencesStore(legacyPath).Load();
        Assert.NotNull(legacy.Escl);
        Assert.Equal(string.Empty, legacy.Escl.Host);
        Assert.Equal("/eSCL", legacy.Escl.RootPath);
    }

    [Fact]
    public void BuildScanSettingsXml_EmitsStandardAndOptionalTags()
    {
        var profile = new EsclScanProfile
        {
            Source = ScanSource.FeederDuplex,
            PageSize = EsclPageSize.A4,
            ResolutionDpi = 300,
            ColorMode = ScanColorMode.BlackWhite,
            Intent = EsclIntent.Document,
            DocumentFormat = EsclDocumentFormat.Jpeg,
            ProtocolVersion = EsclProtocolVersion.V20,
            IncludeDocumentFormatExt = true,
            IncludeScanRegions = true,
            CompressionFactor = 70,
            Brightness = 12,
            Contrast = -8,
        };

        var xml = EsclXml.BuildScanSettingsXml(profile);
        var doc = XDocument.Parse(xml);
        var scan = EsclXml.ScanNs;
        var pwg = EsclXml.PwgNs;

        Assert.Equal("2.0", doc.Root?.Element(pwg + "Version")?.Value);
        Assert.Equal("Document", doc.Root?.Element(scan + "Intent")?.Value);
        Assert.Equal("Feeder", doc.Root?.Element(pwg + "InputSource")?.Value);
        Assert.Equal("true", doc.Root?.Element(scan + "Duplex")?.Value);
        Assert.Equal("BlackAndWhite1", doc.Root?.Element(scan + "ColorMode")?.Value);
        Assert.Equal("image/jpeg", doc.Root?.Element(pwg + "DocumentFormat")?.Value);
        Assert.Equal("image/jpeg", doc.Root?.Element(scan + "DocumentFormatExt")?.Value);
        Assert.Equal("300", doc.Root?.Element(scan + "XResolution")?.Value);
        Assert.Equal("300", doc.Root?.Element(scan + "YResolution")?.Value);
        Assert.Equal("70", doc.Root?.Element(scan + "CompressionFactor")?.Value);
        Assert.Equal("12", doc.Root?.Element(scan + "Brightness")?.Value);
        Assert.Equal("-8", doc.Root?.Element(scan + "Contrast")?.Value);

        var region = doc.Root?.Element(pwg + "ScanRegions")?.Element(pwg + "ScanRegion");
        Assert.Equal("2480", region?.Element(pwg + "Width")?.Value);
        Assert.Equal("3508", region?.Element(pwg + "Height")?.Value);
    }

    [Fact]
    public void BuildScanSettingsXml_OmitsOptionalTagsWhenAutoOrDisabled()
    {
        var profile = new EsclScanProfile
        {
            Source = ScanSource.Flatbed,
            PageSize = EsclPageSize.Auto,
            Intent = EsclIntent.Auto,
            ProtocolVersion = EsclProtocolVersion.Omit,
            IncludeDocumentFormatExt = false,
            CompressionFactor = null,
            Brightness = null,
            Contrast = null,
        };

        var doc = XDocument.Parse(EsclXml.BuildScanSettingsXml(profile));
        Assert.Null(doc.Root?.Element(EsclXml.PwgNs + "Version"));
        Assert.Null(doc.Root?.Element(EsclXml.ScanNs + "Intent"));
        Assert.Null(doc.Root?.Element(EsclXml.PwgNs + "ScanRegions"));
        Assert.Null(doc.Root?.Element(EsclXml.ScanNs + "Duplex"));
        Assert.Null(doc.Root?.Element(EsclXml.ScanNs + "DocumentFormatExt"));
        Assert.Null(doc.Root?.Element(EsclXml.ScanNs + "CompressionFactor"));
        Assert.Equal("Platen", doc.Root?.Element(EsclXml.PwgNs + "InputSource")?.Value);
    }

    [Fact]
    public void ParseStatusAndCapabilities_HandlesNamespacesAndRanges()
    {
        const string statusXml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <scan:ScannerStatus xmlns:scan="http://schemas.hp.com/imaging/escl/2011/05/03"
                                xmlns:pwg="http://www.pwg.org/schemas/2010/12/sm">
              <pwg:State>Idle</pwg:State>
              <scan:AdfState>ScannerAdfLoaded</scan:AdfState>
              <scan:Jobs>
                <scan:JobInfo><pwg:JobState>Processing</pwg:JobState></scan:JobInfo>
                <scan:JobInfo><pwg:JobState>Completed</pwg:JobState></scan:JobInfo>
              </scan:Jobs>
            </scan:ScannerStatus>
            """;

        var status = EsclXml.ParseScannerStatus(statusXml);
        Assert.True(status.Reachable);
        Assert.Equal("Idle", status.State);
        Assert.Equal("ScannerAdfLoaded", status.AdfState);
        Assert.Equal(1, status.ActiveJobsCount);
        Assert.Contains("输稿器有纸", status.Describe());

        const string capsXml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <scan:ScannerCapabilities xmlns:scan="http://schemas.hp.com/imaging/escl/2011/05/03"
                                      xmlns:pwg="http://www.pwg.org/schemas/2010/12/sm">
              <pwg:Version>2.6</pwg:Version>
              <pwg:MakeAndModel>Generic MFP 3000</pwg:MakeAndModel>
              <scan:Platen>
                <scan:PlatenInputCaps>
                  <scan:MaxWidth>2550</scan:MaxWidth>
                  <scan:MaxHeight>3508</scan:MaxHeight>
                  <scan:SettingProfiles>
                    <scan:SettingProfile>
                      <scan:ColorModes>
                        <scan:ColorMode>RGB24</scan:ColorMode>
                        <scan:ColorMode>Grayscale8</scan:ColorMode>
                      </scan:ColorModes>
                      <scan:DocumentFormats>
                        <pwg:DocumentFormat>image/jpeg</pwg:DocumentFormat>
                        <scan:DocumentFormatExt>application/pdf</scan:DocumentFormatExt>
                      </scan:DocumentFormats>
                      <scan:SupportedResolutions>
                        <scan:ResolutionRange>
                          <scan:XResolutionRange><scan:Min>150</scan:Min><scan:Max>300</scan:Max></scan:XResolutionRange>
                        </scan:ResolutionRange>
                      </scan:SupportedResolutions>
                    </scan:SettingProfile>
                  </scan:SettingProfiles>
                </scan:PlatenInputCaps>
              </scan:Platen>
              <scan:Adf>
                <scan:AdfSimplexInputCaps />
                <scan:AdfDuplexInputCaps />
              </scan:Adf>
            </scan:ScannerCapabilities>
            """;

        var caps = EsclXml.ParseScannerCapabilities(capsXml);
        Assert.Equal("2.6", caps.Version);
        Assert.Equal("Generic MFP 3000", caps.MakeAndModel);
        Assert.Equal([ScanSource.Flatbed, ScanSource.FeederSingle, ScanSource.FeederDuplex], caps.Sources);
        Assert.Equal([ScanColorMode.Color, ScanColorMode.Grayscale], caps.ColorModes);
        Assert.Equal([150, 200, 300], caps.Resolutions);
        Assert.Contains("application/pdf", caps.DocumentFormats);
        Assert.Equal(2550, caps.MaxWidth300ths);
    }

    [Fact]
    public void DocumentProcessor_RotatesAndMergesImagesAndPdfs()
    {
        var jpeg = CreateSolidImageBytes(120, 80, SKEncodedImageFormat.Jpeg);

        var rotated = EsclDocumentProcessor.ProcessPage(
            jpeg,
            "image/jpeg",
            EsclDocumentFormat.Jpeg,
            EsclRotateMode.CounterClockwise90,
            jpegQuality: 90);

        Assert.Equal(".jpg", rotated.Extension);
        Assert.Equal(80, rotated.Width);
        Assert.Equal(120, rotated.Height);

        var profile = new EsclScanProfile { OutputMode = EsclOutputMode.MergedPdf, ResolutionDpi = 150 };
        var saved = EsclDocumentProcessor.SavePages([rotated, rotated], profile, _root);

        var pdfPath = Assert.Single(saved);
        Assert.EndsWith(".pdf", pdfPath);
        using var doc = PdfReader.Open(pdfPath, PdfDocumentOpenMode.Import);
        Assert.Equal(2, doc.PageCount);
        Assert.True(doc.Pages[0].Height.Point > doc.Pages[0].Width.Point);
    }

    [Fact]
    public void MdnsCodec_BuildsQueryAndParsesCompressedResponse()
    {
        var query = EsclMdnsCodec.BuildPtrQuery(EsclMdnsCodec.UscanService);
        Assert.True(query.Length > 12);
        Assert.Equal(1, BinaryPrimitives.ReadUInt16BigEndian(query.AsSpan(4, 2)));

        var packet = BuildSampleMdnsResponse(
            service: "_uscans._tcp.local.",
            instance: "OfficeScanner._uscans._tcp.local.",
            targetHost: "office-scanner.local.",
            port: 443,
            ipv4: new IPAddress([192, 0, 2, 55]),
            txtEntries: ["ty=Sample AirScan", "rs=eSCL", "pdl=image/jpeg,application/pdf"]);

        var devices = EsclMdnsCodec.ParseResponse(packet);
        var device = Assert.Single(devices);
        Assert.Equal(EsclScheme.Https, device.Scheme);
        Assert.Equal("192.0.2.55", device.Host);
        Assert.Equal(443, device.Port);
        Assert.Equal("/eSCL", device.RootPath);
        Assert.Equal("Sample AirScan", device.Model);

        // 查询包（QR=0）应被忽略
        Assert.Empty(EsclMdnsCodec.ParseResponse(query));
    }

    [Fact]
    public async Task EsclScannerClient_CompletesFullScanLifecycle_WithRetryAndDelete()
    {
        var jpeg = CreateSolidImageBytes(100, 60, SKEncodedImageFormat.Jpeg);
        var calls = new List<string>();
        var nextDocCount = 0;
        var sawAuth = false;
        string? postedXml = null;

        var handler = new StubHttpHandler(async (req, _) =>
        {
            calls.Add($"{req.Method} {req.RequestUri?.AbsolutePath}");
            if (req.Headers.Authorization?.Scheme == "Basic")
                sawAuth = true;

            if (req.Method == HttpMethod.Post && req.RequestUri?.AbsolutePath == "/eSCL/ScanJobs")
            {
                postedXml = await req.Content!.ReadAsStringAsync();
                var created = new HttpResponseMessage(HttpStatusCode.Created);
                created.Headers.Location = new Uri("/eSCL/ScanJobs/job-1", UriKind.Relative);
                return created;
            }

            if (req.Method == HttpMethod.Get && req.RequestUri?.AbsolutePath == "/eSCL/ScanJobs/job-1/NextDocument")
            {
                nextDocCount++;
                if (nextDocCount == 1)
                {
                    var busy = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                    busy.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(0));
                    return busy;
                }

                if (nextDocCount == 2)
                {
                    var ok = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(jpeg) };
                    ok.Content.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
                    return ok;
                }

                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            if (req.Method == HttpMethod.Delete && req.RequestUri?.AbsolutePath == "/eSCL/ScanJobs/job-1")
                return new HttpResponseMessage(HttpStatusCode.OK);

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var client = new EsclScannerClient(handler);
        var profile = new EsclScanProfile
        {
            Host = "192.0.2.88",
            Username = "user",
            Source = ScanSource.FeederSingle,
            PageLimit = ScanPageLimit.All,
            OutputMode = EsclOutputMode.IndividualFiles,
            OutputDirectory = _root,
            RotateMode = EsclRotateMode.Clockwise90,
            PollIntervalMs = 200,
        };

        var result = await client.ScanAsync(profile, "secret", null, null, CancellationToken.None);

        Assert.True(result.Success);
        Assert.False(result.Canceled);
        Assert.Equal(1, result.PageCount);
        Assert.Single(result.PagePaths);
        Assert.True(File.Exists(result.PagePaths[0]));
        Assert.True(sawAuth);
        Assert.NotNull(postedXml);
        Assert.Contains("Feeder", postedXml);
        Assert.Contains("DELETE /eSCL/ScanJobs/job-1", calls);
    }

    [Fact]
    public async Task EsclScannerClient_ReturnsFriendlyErrorOn409()
    {
        var handler = new StubHttpHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.Conflict)));

        var client = new EsclScannerClient(handler);
        var profile = new EsclScanProfile { Host = "192.0.2.88", OutputDirectory = _root };

        var result = await client.ScanAsync(profile, null, null, null, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("409", result.Message);
        Assert.Contains("节能休眠", result.Message);
    }

    private static byte[] CreateSolidImageBytes(int width, int height, SKEncodedImageFormat format)
    {
        using var bitmap = new SKBitmap(width, height);
        bitmap.Erase(SKColors.CornflowerBlue);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(format, 90);
        return data.ToArray();
    }

    private static byte[] BuildSampleMdnsResponse(
        string service,
        string instance,
        string targetHost,
        ushort port,
        IPAddress ipv4,
        string[] txtEntries)
    {
        var buf = new List<byte>();
        // Header: ID=0, Flags=0x8400 (Response + AA), QD=0, AN=4, NS=0, AR=0
        buf.AddRange([0, 0, 0x84, 0x00, 0, 0, 0, 4, 0, 0, 0, 0]);

        void WriteName(string name)
        {
            foreach (var label in name.Trim('.').Split('.'))
            {
                var bytes = Encoding.UTF8.GetBytes(label);
                buf.Add((byte)bytes.Length);
                buf.AddRange(bytes);
            }

            buf.Add(0);
        }

        void WriteU16(ushort v) { buf.Add((byte)(v >> 8)); buf.Add((byte)(v & 0xFF)); }
        void WriteU32(uint v) { WriteU16((ushort)(v >> 16)); WriteU16((ushort)(v & 0xFFFF)); }

        // 1. PTR
        WriteName(service);
        WriteU16(12); WriteU16(1); WriteU32(120);
        var ptrLenPos = buf.Count; WriteU16(0);
        var ptrStart = buf.Count;
        var instanceOffset = buf.Count;
        WriteName(instance);
        var ptrLen = (ushort)(buf.Count - ptrStart);
        buf[ptrLenPos] = (byte)(ptrLen >> 8);
        buf[ptrLenPos + 1] = (byte)(ptrLen & 0xFF);

        // 2. SRV (owner uses compression pointer to instance)
        buf.Add((byte)(0xC0 | ((instanceOffset >> 8) & 0x3F)));
        buf.Add((byte)(instanceOffset & 0xFF));
        WriteU16(33); WriteU16(0x8001); WriteU32(120);
        var srvLenPos = buf.Count; WriteU16(0);
        var srvStart = buf.Count;
        WriteU16(0); WriteU16(0); WriteU16(port);
        var targetOffset = buf.Count;
        WriteName(targetHost);
        var srvLen = (ushort)(buf.Count - srvStart);
        buf[srvLenPos] = (byte)(srvLen >> 8);
        buf[srvLenPos + 1] = (byte)(srvLen & 0xFF);

        // 3. TXT
        WriteName(instance);
        WriteU16(16); WriteU16(0x8001); WriteU32(120);
        var txtBytes = new List<byte>();
        foreach (var entry in txtEntries)
        {
            var raw = Encoding.UTF8.GetBytes(entry);
            txtBytes.Add((byte)raw.Length);
            txtBytes.AddRange(raw);
        }

        WriteU16((ushort)txtBytes.Count);
        buf.AddRange(txtBytes);

        // 4. A (owner uses compression pointer to targetHost)
        buf.Add((byte)(0xC0 | ((targetOffset >> 8) & 0x3F)));
        buf.Add((byte)(targetOffset & 0xFF));
        WriteU16(1); WriteU16(0x8001); WriteU32(120);
        WriteU16(4);
        buf.AddRange(ipv4.GetAddressBytes());

        return [.. buf];
    }

    private sealed class StubHttpHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }
}
