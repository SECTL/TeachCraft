using System.Text.Json;
using System.Text.Json.Serialization;
using TeachCraft.Core.Cloud;
using TeachCraft.Shared;

namespace Homework.Core.Grading;

/// <summary>
/// AI 批改设置。默认全关：不启用、不联网、不归档；只有用户显式打开开关才会构造联网引擎。
/// <para>答案来源由模板拥有（<see cref="GradingTemplate.AnswerSource"/>），这里刻意不存第二份。</para>
/// <para>
/// 批量参数：请求单位（题 / 页 / 份）、每 X 个单位合一个请求、最高并行数。
/// 越界值经 <see cref="Normalized"/> 夹回 1–50 / 1–200，读盘与构造后都必须归一。
/// </para>
/// <para>Effort：思考强度，留空由服务端决定；token 上限不再由客户端设置。</para>
/// </summary>
public sealed record HomeworkGradingSettings(
    bool Enabled = false,
    string BaseUrl = "",
    string Model = "",
    [property: JsonIgnore] string ApiKey = "",
    int MaxEdge = 4000,
    double RegionMargin = 0.006,
    bool ConfirmBeforeRun = true,
    bool DoublePass = false,
    bool CloudArchiveEnabled = false,
    int CloudArchiveRetentionDays = 14,
    bool MarksOnlyDefault = false,
    bool AiMatchingEnabled = false,
    GradingBatchUnit BatchUnit = GradingBatchUnit.Question,
    int BatchSize = 1,
    int MaxParallelism = 1,
    string Effort = "",
    GradingPolicy? DefaultPolicy = null,
    GradingMarkStyle? DefaultMarkStyle = null,
    int TimeoutSeconds = 180,
    EssayEvaluationTraceSettings? DefaultEssayTraceSettings = null)
{
    public const int BatchSizeMin = 1;
    public const int BatchSizeMax = 50;
    public const int MaxParallelismMin = 1;
    public const int MaxParallelismMax = 200;
    public const int TimeoutSecondsMin = 15;
    public const int TimeoutSecondsMax = 600;
    public const int DefaultTimeoutSeconds = 180;

    public static HomeworkGradingSettings Default { get; } = new();

    /// <summary>把越界的批量参数夹回安全范围：BatchSize 1–50、MaxParallelism 1–200、TimeoutSeconds 15–600。</summary>
    public HomeworkGradingSettings Normalized() => this with
    {
        BatchSize = Math.Clamp(BatchSize, BatchSizeMin, BatchSizeMax),
        MaxParallelism = Math.Clamp(MaxParallelism, MaxParallelismMin, MaxParallelismMax),
        TimeoutSeconds = Math.Clamp(TimeoutSeconds <= 0 ? DefaultTimeoutSeconds : TimeoutSeconds, TimeoutSecondsMin, TimeoutSecondsMax),
    };

    /// <summary>record 自动生成的 ToString 会明文打印 ApiKey，这里必须自己写一份脱敏的。</summary>
    public override string ToString()
        => $"HomeworkGradingSettings(Enabled={Enabled}, BaseUrl={BaseUrl}, Model={Model}, "
           + $"ApiKey={(string.IsNullOrEmpty(ApiKey) ? "" : "***")}, MaxEdge={MaxEdge}, "
           + $"RegionMargin={RegionMargin}, ConfirmBeforeRun={ConfirmBeforeRun}, DoublePass={DoublePass}, "
           + $"CloudArchiveEnabled={CloudArchiveEnabled}, CloudArchiveRetentionDays={CloudArchiveRetentionDays}, "
           + $"MarksOnlyDefault={MarksOnlyDefault}, AiMatchingEnabled={AiMatchingEnabled}, "
           + $"BatchUnit={BatchUnit}, BatchSize={BatchSize}, MaxParallelism={MaxParallelism}, "
           + $"Effort={Effort}, TimeoutSeconds={TimeoutSeconds})";
}

/// <summary>批改设置的本机存储。走查路径注入 <see cref="NoopHomeworkGradingSettingsStore"/>。</summary>
public interface IHomeworkGradingSettingsStore
{
    HomeworkGradingSettings Load();
    void Save(HomeworkGradingSettings settings);
    string Path { get; }

    /// <summary>写入并如实报告结果；返回 false 时调用方必须给出用户可见提示。</summary>
    bool TrySave(HomeworkGradingSettings settings) { Save(settings); return true; }

    /// <summary>最近一次读写失败的本机原因；成功时为 null。只含简短原因，不含用户目录。</summary>
    string? LastError => null;
}

/// <summary>走查 / 自动化用的空实现：读永远为默认，写与清都丢弃。</summary>
public sealed class NoopHomeworkGradingSettingsStore : IHomeworkGradingSettingsStore
{
    public HomeworkGradingSettings Load() => HomeworkGradingSettings.Default;
    public void Save(HomeworkGradingSettings settings) { }
    public string Path => "";
}

/// <summary>
/// 落在 %LOCALAPPDATA%\TeachCraft\Homework\grading-settings.json。
/// 信封 {V:1, Protector:"...", ApiKeyProtected:"<保护后的文本>", 其余设置字段}：
/// 只有 ApiKey 受保护，绝不把明文写进文件；版本 / 保护方式不符或解开失败一律回默认（fail closed）。
/// </summary>
public sealed class FileHomeworkGradingSettingsStore : IHomeworkGradingSettingsStore
{
    private const string FileName = "grading-settings.json";
    private const int EnvelopeVersion = 1;

    private readonly ITokenProtector _protector;
    private readonly string _path;
    private string? _lastError;

    public FileHomeworkGradingSettingsStore(string? directory = null, ITokenProtector? protector = null)
    {
        var dir = directory ?? System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "TeachCraft", "Homework");
        _path = System.IO.Path.Combine(dir, FileName);
        _protector = protector ?? TokenProtectorFactory.Create();
    }

    public string Path => _path;

    public string? LastError => _lastError;

    public const string SettingsLoadFailedReason = "本机批改设置无法读取，已恢复默认值。";
    public const string SettingsDecryptFailedReason = "本机批改设置中的凭据无法解开，已恢复默认值。";

    public HomeworkGradingSettings Load()
    {
        string? text;
        try
        {
            text = File.Exists(_path) ? File.ReadAllText(_path) : null;
        }
        catch (Exception)
        {
            text = null;
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            // 文件不存在是正常初始态；存在却读不出来必须如实报告，不能静默回退。
            _lastError = File.Exists(_path) ? SettingsLoadFailedReason : null;
            return HomeworkGradingSettings.Default;
        }

        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("V", out var v) || v.ValueKind != JsonValueKind.Number
                || !v.TryGetInt32(out var version) || version != EnvelopeVersion
                || !root.TryGetProperty("Protector", out var p) || p.ValueKind != JsonValueKind.String
                || !string.Equals(p.GetString(), _protector.Name, StringComparison.Ordinal)
                || !root.TryGetProperty("ApiKeyProtected", out var k) || k.ValueKind != JsonValueKind.String)
            {
                _lastError = SettingsLoadFailedReason;
                return HomeworkGradingSettings.Default;
            }

            string apiKey;
            try
            {
                apiKey = _protector.Unprotect(k.GetString()!);
            }
            catch (Exception)
            {
                // 解开失败即 fail closed：绝不拿密文当明文，也不降级成空 key 继续联网。
                _lastError = SettingsDecryptFailedReason;
                return HomeworkGradingSettings.Default;
            }

            _lastError = null;
            return new HomeworkGradingSettings(
                Enabled: GetBool(root, "Enabled"),
                BaseUrl: GetString(root, "BaseUrl"),
                Model: GetString(root, "Model"),
                ApiKey: apiKey,
                MaxEdge: GetInt(root, "MaxEdge", 4000),
                RegionMargin: GetDouble(root, "RegionMargin", 0.006),
                ConfirmBeforeRun: GetBool(root, "ConfirmBeforeRun", true),
                DoublePass: GetBool(root, "DoublePass"),
                CloudArchiveEnabled: GetBool(root, "CloudArchiveEnabled"),
                CloudArchiveRetentionDays: GetInt(root, "CloudArchiveRetentionDays", 14),
                MarksOnlyDefault: GetBool(root, "MarksOnlyDefault"),
                AiMatchingEnabled: GetBool(root, "AiMatchingEnabled"),
                BatchUnit: ParseBatchUnit(GetString(root, "BatchUnit")),
                BatchSize: GetInt(root, "BatchSize", 1),
                MaxParallelism: GetInt(root, "MaxParallelism", 1),
                Effort: GetString(root, "Effort"),
                DefaultPolicy: ReadSubObject<GradingPolicy>(root, "DefaultPolicy"),
                DefaultMarkStyle: ReadSubObject<GradingMarkStyle>(root, "DefaultMarkStyle"),
                TimeoutSeconds: GetInt(root, "TimeoutSeconds", HomeworkGradingSettings.DefaultTimeoutSeconds),
                DefaultEssayTraceSettings: ReadSubObject<EssayEvaluationTraceSettings>(root, "DefaultEssayTraceSettings")).Normalized();
        }
        catch (Exception)
        {
            _lastError = SettingsLoadFailedReason;
            return HomeworkGradingSettings.Default;
        }
    }

    public void Save(HomeworkGradingSettings settings)
    {
        TrySave(settings);
    }

    public bool TrySave(HomeworkGradingSettings settings)
    {
        string envelope;
        try
        {
            // 先算出完整信封（含保护后的 key）再落盘：保护失败时一个字节都不写。
            envelope = JsonSerializer.Serialize(new
            {
                V = EnvelopeVersion,
                Protector = _protector.Name,
                ApiKeyProtected = _protector.Protect(settings.ApiKey),
                Enabled = settings.Enabled,
                BaseUrl = settings.BaseUrl,
                Model = settings.Model,
                MaxEdge = settings.MaxEdge,
                RegionMargin = settings.RegionMargin,
                ConfirmBeforeRun = settings.ConfirmBeforeRun,
                DoublePass = settings.DoublePass,
                CloudArchiveEnabled = settings.CloudArchiveEnabled,
                CloudArchiveRetentionDays = settings.CloudArchiveRetentionDays,
                MarksOnlyDefault = settings.MarksOnlyDefault,
                AiMatchingEnabled = settings.AiMatchingEnabled,
                BatchUnit = settings.BatchUnit.ToString(),
                BatchSize = settings.BatchSize,
                MaxParallelism = settings.MaxParallelism,
                Effort = settings.Effort,
                DefaultPolicy = settings.DefaultPolicy,
                DefaultMarkStyle = settings.DefaultMarkStyle,
                TimeoutSeconds = settings.Normalized().TimeoutSeconds,
                DefaultEssayTraceSettings = settings.DefaultEssayTraceSettings,
            }, new JsonSerializerOptions { WriteIndented = true });
        }
        catch (Exception ex)
        {
            _lastError = ErrorText.Describe(ex, "保存本机批改设置");
            return false;
        }

        try
        {
            WriteAtomicDetectable(_path, envelope);
            _lastError = null;
            return true;
        }
        catch (Exception ex)
        {
            _lastError = ErrorText.Describe(ex, "保存本机批改设置");
            return false;
        }
    }

    // CloudJsonFile.WriteAtomic 吞掉所有 IO 异常，无法据此判断成败；这里单独走一条可失败的原子写。
    private static void WriteAtomicDetectable(string path, string json)
    {
        var directory = System.IO.Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        var temp = path + ".tmp";
        File.WriteAllText(temp, json);
        File.Move(temp, path, overwrite: true);
    }

    private static bool GetBool(JsonElement obj, string name, bool fallback = false)
        => obj.TryGetProperty(name, out var e)
           && (e.ValueKind == JsonValueKind.True || e.ValueKind == JsonValueKind.False)
            ? e.GetBoolean() : fallback;

    private static int GetInt(JsonElement obj, string name, int fallback = 0)
        => obj.TryGetProperty(name, out var e) && e.ValueKind == JsonValueKind.Number
           && e.TryGetInt32(out var v) ? v : fallback;

    private static double GetDouble(JsonElement obj, string name, double fallback = 0)
        => obj.TryGetProperty(name, out var e) && e.ValueKind == JsonValueKind.Number
           && e.TryGetDouble(out var v) ? v : fallback;

    private static string GetString(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var e) && e.ValueKind == JsonValueKind.String
           ? e.GetString() ?? "" : "";

    /// <summary>旧信封没有 BatchUnit 字段或写法不认识时，一律回落到默认的按题。</summary>
    private static GradingBatchUnit ParseBatchUnit(string text)
        => Enum.TryParse<GradingBatchUnit>(text, ignoreCase: true, out var unit)
           && Enum.IsDefined(unit) ? unit : GradingBatchUnit.Question;

    private static T? ReadSubObject<T>(JsonElement obj, string name) where T : class
    {
        if (!obj.TryGetProperty(name, out var element) || element.ValueKind != JsonValueKind.Object)
            return null;
        try
        {
            return JsonSerializer.Deserialize<T>(element.GetRawText(), new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                Converters = { new JsonStringEnumConverter() },
            });
        }
        catch (Exception)
        {
            return null;
        }
    }
}
