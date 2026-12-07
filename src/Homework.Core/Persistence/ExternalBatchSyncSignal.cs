using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Homework.Core.Persistence;

/// <summary>WorkBuddy / MCP 实时活动流水单条胶囊。</summary>
public sealed record ExternalActivityEntry(
    string TimeLabel,
    string Tag,
    string TargetLabel,
    string OutcomeText,
    string Tone = "neutral",
    Guid? PageId = null);

/// <summary>WorkBuddy 并发子代理单个工位的实时状态。</summary>
public sealed record ExternalSubagentWorker(
    string WorkerId,
    string TargetLabel,
    string StatusText,
    string State = "running",
    Guid? PageId = null);

/// <summary>
/// 外部协同写入 / 实时进度信号（由 TeachCraft.Mcp 等本机工具写入 batches 目录旁的隐藏信号文件，
/// 不使用 .json 后缀，避免被批次快照枚举误扫）。
/// 知微主窗口与已打开的辑册窗口共同监听此文件，零延迟呈现 Agent 当前操作、并行路数、子代理工位、活跃页与实时流水。
/// </summary>
public sealed record ExternalBatchSyncSignal(
    Guid BatchId,
    string Source,
    string Action,
    DateTimeOffset UpdatedAtUtc,
    string SummaryText,
    int CompletedCount = 0,
    int TotalCount = 0,
    int MatchedCount = 0,
    int SuggestedCount = 0,
    int UnmatchedCount = 0,
    int GradedCount = 0,
    Guid? HighlightPageId = null,
    string Phase = "",
    int ParallelAgentCount = 0,
    string CurrentStepTitle = "",
    string CurrentFocusLabel = "",
    string? ToolName = null,
    bool IsRunning = false,
    IReadOnlyList<Guid>? ActivePageIds = null,
    IReadOnlyList<ExternalActivityEntry>? RecentEntries = null,
    IReadOnlyList<ExternalSubagentWorker>? Workers = null);

public sealed class ExternalBatchSyncSignalStore
{
    public const string SignalFileName = ".workbuddy-sync.signal";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNameCaseInsensitive = true,
        WriteIndented = false,
    };

    public ExternalBatchSyncSignalStore(string batchesDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(batchesDirectory);
        BatchesDirectory = Path.GetFullPath(batchesDirectory);
        SignalPath = Path.Combine(BatchesDirectory, SignalFileName);
    }

    public static string ResolveDefaultBatchesDirectory() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "TeachCraft", "Homework", "batches");

    public static ExternalBatchSyncSignalStore CreateDefault() => new(ResolveDefaultBatchesDirectory());

    public string BatchesDirectory { get; }
    public string SignalPath { get; }

    public bool TryWrite(ExternalBatchSyncSignal signal)
    {
        ArgumentNullException.ThrowIfNull(signal);
        try
        {
            Directory.CreateDirectory(BatchesDirectory);
            var temp = $"{SignalPath}.{Guid.NewGuid():N}.tmp";
            var payload = JsonSerializer.Serialize(signal, JsonOptions);
            File.WriteAllText(temp, payload, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(temp, SignalPath, overwrite: true);
            try { if (File.Exists(temp)) File.Delete(temp); }
            catch (Exception) { }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or JsonException)
        {
            return false;
        }
    }

    public ExternalBatchSyncSignal? TryRead()
    {
        if (!File.Exists(SignalPath)) return null;

        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                using var stream = new FileStream(
                    SignalPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                var raw = reader.ReadToEnd();
                if (string.IsNullOrWhiteSpace(raw)) return null;
                return JsonSerializer.Deserialize<ExternalBatchSyncSignal>(raw, JsonOptions);
            }
            catch (IOException) when (attempt < 2)
            {
                Thread.Sleep(10);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or JsonException)
            {
                return null;
            }
        }

        return null;
    }
}
