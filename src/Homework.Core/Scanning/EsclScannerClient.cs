using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;

namespace Homework.Core.Scanning;

/// <summary>一次 eSCL 扫描的结果。</summary>
public sealed record EsclScanResult(
    bool Success,
    bool Canceled,
    IReadOnlyList<string> PagePaths,
    string WorkingDirectory,
    int PageCount,
    string Message);

/// <summary>通用 eSCL / Mopria 网络扫描客户端抽象（便于 ViewModel 单测）。</summary>
public interface IEsclScannerClient
{
    Task<EsclScannerStatus> GetStatusAsync(
        EsclScanProfile profile,
        string? password,
        CancellationToken token);

    Task<EsclDeviceCapabilities?> GetCapabilitiesAsync(
        EsclScanProfile profile,
        string? password,
        CancellationToken token);

    Task<IReadOnlyList<EsclDiscoveredDevice>> DiscoverAsync(
        TimeSpan timeout,
        CancellationToken token);

    Task<EsclScanResult> ScanAsync(
        EsclScanProfile profile,
        string? password,
        Action<string>? log,
        IProgress<int>? pageProgress,
        CancellationToken token);
}

/// <summary>
/// 通用跨平台 eSCL / Mopria（AirScan）客户端。
/// 不绑定任何设备 IP / 型号 / 厂商；仅在用户主动触发时连接配置的局域网地址或发送单次 mDNS 发现查询。
/// </summary>
public sealed class EsclScannerClient : IEsclScannerClient
{
    private readonly HttpMessageHandler? _handlerOverride;

    public EsclScannerClient(HttpMessageHandler? handlerOverride = null)
    {
        _handlerOverride = handlerOverride;
    }

    public async Task<EsclScannerStatus> GetStatusAsync(
        EsclScanProfile profile,
        string? password,
        CancellationToken token)
    {
        var normalized = RequireBaseUri(profile, out var baseUri);
        var url = CombineEndpoint(baseUri, "ScannerStatus");

        using var client = CreateHttpClient(normalized, password);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(normalized.StatusTimeoutSeconds));

        using var response = await client.GetAsync(url, timeoutCts.Token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new HomeworkException(FriendlyHttpError(response.StatusCode, isCreateJob: false));

        var xml = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
        return EsclXml.ParseScannerStatus(xml);
    }

    public async Task<EsclDeviceCapabilities?> GetCapabilitiesAsync(
        EsclScanProfile profile,
        string? password,
        CancellationToken token)
    {
        var normalized = RequireBaseUri(profile, out var baseUri);
        var url = CombineEndpoint(baseUri, "ScannerCapabilities");

        using var client = CreateHttpClient(normalized, password);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(normalized.StatusTimeoutSeconds));

        using var response = await client.GetAsync(url, timeoutCts.Token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            return null;

        var xml = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
        return EsclXml.ParseScannerCapabilities(xml);
    }

    public async Task<IReadOnlyList<EsclDiscoveredDevice>> DiscoverAsync(
        TimeSpan timeout,
        CancellationToken token)
    {
        var effectiveTimeout = timeout <= TimeSpan.Zero ? TimeSpan.FromSeconds(2.5) : timeout;
        var devices = new List<EsclDiscoveredDevice>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            using var udp = new UdpClient(AddressFamily.InterNetwork);
            udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            udp.Client.Bind(new IPEndPoint(IPAddress.Any, 0));

            var multicast = new IPEndPoint(IPAddress.Parse(EsclMdnsCodec.MulticastAddressText), EsclMdnsCodec.MulticastPort);
            var queryUscan = EsclMdnsCodec.BuildPtrQuery(EsclMdnsCodec.UscanService, requestUnicastResponse: true);
            var queryUscans = EsclMdnsCodec.BuildPtrQuery(EsclMdnsCodec.UscansService, requestUnicastResponse: true);

            await udp.SendAsync(queryUscan, multicast, token).ConfigureAwait(false);
            await udp.SendAsync(queryUscans, multicast, token).ConfigureAwait(false);

            using var deadlineCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadlineCts.CancelAfter(effectiveTimeout);

            while (!deadlineCts.IsCancellationRequested)
            {
                UdpReceiveResult result;
                try
                {
                    result = await udp.ReceiveAsync(deadlineCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                foreach (var device in EsclMdnsCodec.ParseResponse(result.Buffer))
                {
                    var key = $"{device.Scheme}|{device.Host}|{device.Port}|{device.RootPath}";
                    if (seen.Add(key))
                        devices.Add(device);
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (SocketException)
        {
            // 防火墙 / 无局域网接口时优雅返回空列表，用户仍可手动填写地址。
        }

        return devices.OrderBy(d => d.DisplayText, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    public async Task<EsclScanResult> ScanAsync(
        EsclScanProfile profile,
        string? password,
        Action<string>? log,
        IProgress<int>? pageProgress,
        CancellationToken token)
    {
        var normalized = RequireBaseUri(profile, out var baseUri);
        var scanXml = EsclXml.BuildScanSettingsXml(normalized);
        var createUrl = CombineEndpoint(baseUri, "ScanJobs");

        using var client = CreateHttpClient(normalized, password);
        Uri? jobUri = null;
        var pages = new List<EsclCapturedPage>();
        var canceled = false;

        try
        {
            log?.Invoke($"正在连接扫描仪 {baseUri} …");
            HttpResponseMessage createResponse;
            try
            {
                using var createTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                createTimeout.CancelAfter(TimeSpan.FromSeconds(normalized.CreateJobTimeoutSeconds));
                using var content = new StringContent(scanXml, Encoding.UTF8, "text/xml");
                createResponse = await client.PostAsync(createUrl, content, createTimeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return new EsclScanResult(false, true, [], string.Empty, 0, "已取消扫描，未保存文件。");
            }
            catch (Exception ex)
            {
                var detail = ex is OperationCanceledException ? "连接或创建任务超时" : ex.Message;
                return new EsclScanResult(
                    false,
                    false,
                    [],
                    string.Empty,
                    0,
                    $"无法连接扫描仪 {baseUri}。\n请确认设备已开机、与电脑在同一局域网，且地址与端口正确。\n（{detail}）");
            }

            using (createResponse)
            {
                if (createResponse.StatusCode != HttpStatusCode.Created || createResponse.Headers.Location is null)
                {
                    return new EsclScanResult(
                        false,
                        false,
                        [],
                        string.Empty,
                        0,
                        FriendlyHttpError(createResponse.StatusCode, isCreateJob: true));
                }

                jobUri = ResolveJobUri(baseUri, createResponse.Headers.Location);
            }

            log?.Invoke($"扫描任务已创建（{jobUri.AbsolutePath}），开始取回页面…");

            var nextDocumentUrl = CombineEndpoint(jobUri, "NextDocument");
            var maxPages = normalized.EffectiveMaxPages;
            var transportFailures = 0;
            var waitPolls = 0;

            while (true)
            {
                if (token.IsCancellationRequested)
                {
                    canceled = true;
                    break;
                }

                if (pages.Count >= maxPages)
                    break;

                HttpResponseMessage response;
                try
                {
                    using var docTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                    docTimeout.CancelAfter(TimeSpan.FromSeconds(normalized.DocumentTimeoutSeconds));
                    response = await client.GetAsync(nextDocumentUrl, docTimeout.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    canceled = true;
                    break;
                }
                catch (Exception ex)
                {
                    if (++transportFailures > normalized.TransportRetryCount)
                    {
                        var detail = ex is OperationCanceledException ? "等待页面超时" : ex.Message;
                        return new EsclScanResult(
                            false,
                            false,
                            [],
                            string.Empty,
                            pages.Count,
                            $"取回扫描页时网络中断：{detail}");
                    }

                    log?.Invoke($"网络波动，正在第 {transportFailures}/{normalized.TransportRetryCount} 次重试…");
                    await DelayQuietlyAsync(TimeSpan.FromMilliseconds(800), token).ConfigureAwait(false);
                    continue;
                }

                using (response)
                {
                    if (response.StatusCode == HttpStatusCode.OK)
                    {
                        var data = await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
                        if (data.Length == 0)
                            break;

                        transportFailures = 0;
                        waitPolls = 0;

                        var contentType = response.Content.Headers.ContentType?.MediaType;
                        var captured = EsclDocumentProcessor.ProcessPage(
                            data,
                            contentType,
                            normalized.DocumentFormat,
                            normalized.RotateMode,
                            normalized.PdfJpegQuality);
                        pages.Add(captured);
                        pageProgress?.Report(pages.Count);
                        log?.Invoke($"第 {pages.Count} 页已接收（{data.Length / 1024.0:0} KB，{captured.Extension.TrimStart('.').ToUpperInvariant()}）");

                        if (!normalized.IsFeeder || normalized.PageLimit == ScanPageLimit.FirstPage)
                            break;

                        continue;
                    }

                    if (response.StatusCode == HttpStatusCode.NotFound)
                        break;

                    if (response.StatusCode is HttpStatusCode.ServiceUnavailable or HttpStatusCode.Accepted)
                    {
                        if (++waitPolls > normalized.MaxWaitPolls)
                        {
                            return new EsclScanResult(
                                false,
                                false,
                                [],
                                string.Empty,
                                pages.Count,
                                "等待扫描仪响应超时，请检查设备面板状态。");
                        }

                        var waitMs = ComputeRetryDelayMs(response.Headers.RetryAfter, normalized.PollIntervalMs);
                        await DelayQuietlyAsync(TimeSpan.FromMilliseconds(waitMs), token).ConfigureAwait(false);
                        continue;
                    }

                    return new EsclScanResult(
                        false,
                        false,
                        [],
                        string.Empty,
                        pages.Count,
                        FriendlyHttpError(response.StatusCode, isCreateJob: false));
                }
            }
        }
        finally
        {
            if (normalized.DeleteJobWhenFinished && jobUri is not null)
            {
                await TryDeleteJobAsync(client, jobUri).ConfigureAwait(false);
            }
        }

        if (canceled && pages.Count == 0)
            return new EsclScanResult(false, true, [], string.Empty, 0, "已取消扫描，未保存文件。");

        if (pages.Count == 0)
        {
            return new EsclScanResult(
                false,
                false,
                [],
                string.Empty,
                0,
                "没有取到任何页面。\n\n· 使用输稿器时请确认已放纸；\n· 或把来源切换为「稿台玻璃」后再扫描。");
        }

        var workingDirectory = ResolveWorkingDirectory(normalized);
        var savedPaths = EsclDocumentProcessor.SavePages(pages, normalized, workingDirectory, log);
        var message = canceled
            ? $"已取消：已保存前 {pages.Count} 页。"
            : $"扫描完成：共 {pages.Count} 页。";
        return new EsclScanResult(true, canceled, savedPaths, workingDirectory, pages.Count, message);
    }

    public static Uri ResolveJobUri(Uri baseUri, Uri location)
    {
        if (location.IsAbsoluteUri)
            return location;

        var raw = location.OriginalString;
        if (raw.StartsWith('/'))
            return new Uri(baseUri.GetLeftPart(UriPartial.Authority) + raw);

        var baseWithSlash = baseUri.AbsoluteUri.EndsWith('/')
            ? baseUri
            : new Uri(baseUri.AbsoluteUri + "/");
        return new Uri(baseWithSlash, raw);
    }

    public static Uri CombineEndpoint(Uri baseUri, string relativePath)
    {
        var baseText = baseUri.AbsoluteUri.TrimEnd('/');
        var rel = relativePath.TrimStart('/');
        return new Uri($"{baseText}/{rel}");
    }

    public static string FriendlyHttpError(HttpStatusCode statusCode, bool isCreateJob) => statusCode switch
    {
        HttpStatusCode.Conflict => isCreateJob
            ? "扫描仪返回 409（忙碌 / 未就绪）。常见原因：设备节能休眠、输稿器未放纸、或其他电脑正在占用扫描仪。"
            : "扫描仪返回 409（扫描被中断或设备忙碌），请稍后重试。",
        HttpStatusCode.ServiceUnavailable => "扫描仪返回 503（暂时不可用），请稍后重试。",
        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => "扫描仪拒绝了请求（需要认证或无权限，请检查用户名与密码）。",
        HttpStatusCode.BadRequest => "扫描仪拒绝了参数（HTTP 400）。请尝试将原稿尺寸改为「自动」、关闭 DocumentFormatExt、或调整分辨率 / 色彩后重试。",
        HttpStatusCode.NotFound => isCreateJob
            ? "未找到 eSCL 接口（HTTP 404）。请确认扫描仪支持 eSCL / AirScan 并检查服务路径（通常为 /eSCL）。"
            : "扫描任务已不存在（HTTP 404）。",
        _ => $"扫描仪返回错误 HTTP {(int)statusCode}。",
    };

    private static EsclScanProfile RequireBaseUri(EsclScanProfile profile, out Uri baseUri)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var normalized = profile.Normalized();
        if (!normalized.TryBuildBaseUri(out var parsed, out var error) || parsed is null)
            throw new HomeworkException(error);
        baseUri = parsed;
        return normalized;
    }

    private HttpClient CreateHttpClient(EsclScanProfile profile, string? password)
    {
        HttpClient client;
        if (_handlerOverride is not null)
        {
            client = new HttpClient(_handlerOverride, disposeHandler: false);
        }
        else
        {
            var handler = new SocketsHttpHandler
            {
                UseProxy = !profile.BypassProxy,
                ConnectTimeout = TimeSpan.FromSeconds(profile.ConnectTimeoutSeconds),
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
                AllowAutoRedirect = true,
            };
            if (profile.IgnoreCertificateErrors)
            {
                handler.SslOptions.RemoteCertificateValidationCallback = (_, _, _, _) => true;
            }

            client = new HttpClient(handler, disposeHandler: true);
        }

        // 每次请求自行通过 CancellationTokenSource 控制细分超时，避免 HttpClient.Timeout 提前截断单页接收。
        client.Timeout = Timeout.InfiniteTimeSpan;
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("*/*"));
        if (!string.IsNullOrEmpty(profile.Username))
        {
            var rawCredentials = $"{profile.Username}:{password ?? string.Empty}";
            var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(rawCredentials));
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", encoded);
        }

        return client;
    }

    private static int ComputeRetryDelayMs(RetryConditionHeaderValue? retryAfter, int fallbackMs)
    {
        if (retryAfter?.Delta is TimeSpan delta)
            return Math.Clamp((int)delta.TotalMilliseconds, 300, 3000);
        if (retryAfter?.Date is DateTimeOffset date)
        {
            var ms = (int)(date - DateTimeOffset.UtcNow).TotalMilliseconds;
            return Math.Clamp(ms, 300, 3000);
        }

        return Math.Clamp(fallbackMs, 200, 5000);
    }

    private static async Task DelayQuietlyAsync(TimeSpan delay, CancellationToken token)
    {
        try
        {
            await Task.Delay(delay, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 取消由主循环统一收尾。
        }
    }

    private static async Task TryDeleteJobAsync(HttpClient client, Uri jobUri)
    {
        try
        {
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            using var _ = await client.DeleteAsync(jobUri, timeoutCts.Token).ConfigureAwait(false);
        }
        catch
        {
            // 部分扫描仪在 404 后自动销毁任务或不支持 DELETE，忽略清理错误。
        }
    }

    private static string ResolveWorkingDirectory(EsclScanProfile profile)
    {
        if (!string.IsNullOrWhiteSpace(profile.OutputDirectory))
        {
            var custom = Path.GetFullPath(profile.OutputDirectory);
            Directory.CreateDirectory(custom);
            return custom;
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var root = string.IsNullOrWhiteSpace(localAppData)
            ? Path.Combine(Path.GetTempPath(), "TeachCraft", "Homework", "Scans")
            : Path.Combine(localAppData, "TeachCraft", "Homework", "Scans");

        var directory = Path.Combine(
            root,
            DateTime.Now.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture));
        Directory.CreateDirectory(directory);
        return directory;
    }
}
