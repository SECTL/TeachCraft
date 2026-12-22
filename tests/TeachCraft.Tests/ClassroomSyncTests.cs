using System.Net;
using System.Text;
using ClosedXML.Excel;
using TeachCraft.App.Cloud;
using TeachCraft.App.ViewModels;
using TeachCraft.Core.Classroom;
using TeachCraft.Core.Cloud;

namespace TeachCraft.Tests;

/// <summary>教师端 ↔ 独立教室端：官方 SECTL 云传输（允许姓名/座位/课表/作业）与局域网直连测试。</summary>
public sealed class ClassroomSyncTests
{
    private sealed class MemoryDocumentStore : ICloudDocumentStore
    {
        private readonly Dictionary<string, (CloudDocumentInfo Info, string Json)> _docs = new(StringComparer.Ordinal);

        public Task<IReadOnlyList<CloudDocumentInfo>> ListAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<CloudDocumentInfo>>(_docs.Values.Select(v => v.Info).ToArray());

        public Task<CloudDocumentPayload?> GetAsync(string id, CancellationToken ct) =>
            Task.FromResult(_docs.TryGetValue(id, out var v) ? new CloudDocumentPayload(v.Info, v.Json) : null);

        public Task<CloudDocumentInfo> PutAsync(string? id, string name, string kind, string json, int expectedRevision, CancellationToken ct)
        {
            var docId = string.IsNullOrEmpty(id) ? Guid.NewGuid().ToString("N") : id;
            var nextRev = expectedRevision + 1;
            var info = new CloudDocumentInfo(docId, name, kind, DateTimeOffset.UtcNow, Encoding.UTF8.GetByteCount(json), nextRev);
            _docs[docId] = (info, json);
            return Task.FromResult(info);
        }

        public Task DeleteAsync(string id, CancellationToken ct)
        {
            _docs.Remove(id);
            return Task.CompletedTask;
        }

        public Task DeleteAllAsync(CancellationToken ct)
        {
            _docs.Clear();
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingLanHandler : HttpMessageHandler
    {
        public Uri? LastUri { get; private set; }
        public string? LastTokenHeader { get; private set; }
        public int Calls { get; private set; }
        public string ResponseJson { get; set; } = """{"subjects":["语文","数学"]}""";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            LastUri = request.RequestUri;
            LastTokenHeader = request.Headers.TryGetValues(ClassroomLanProtocol.TokenHeader, out var values)
                ? values.FirstOrDefault()
                : null;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(ResponseJson, Encoding.UTF8, "application/json"),
            });
        }
    }

    [Fact]
    public async Task OfficialCloudSync_RoundTripsSeatGridClassBlockGradeWeaveAndHomeworkWithNames()
    {
        var service = new ClassroomCloudSyncService(
            new MemoryDocumentStore(),
            new MemoryDocumentStore(),
            new MemoryDocumentStore(),
            new MemoryDocumentStore());
        var now = new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero);

        await service.PublishSeatGridAsync(new ClassroomSeatGridSnapshot(
            "八年级(3)班", "日常座位表", "daily", "teacher", 2, 2, 1, now,
            new[] { new ClassroomSeatCell(0, 0, 1, "苏晚晴", "01") }));
        await service.PublishClassBlockAsync(new ClassroomClassBlockSnapshot(
            "八年级", "2026秋", "八年级(3)班", now, ["周一"],
            new[] { new ClassroomPeriodRow(1, "第1节", "08:00-08:40", "regular", new[] { new ClassroomTimetableCell(0, "数学", "周老师", "303") }) }));
        await service.PublishGradeWeaveAsync(new ClassroomGradeWeaveSnapshot(
            "八年级总课表", "八年级", "2026秋", now, ["周一"], ["第1节"],
            new[] { new ClassroomGradeClassRow("八年级(3)班", new[] { new ClassroomGradeCell(0, 0, "语文", "林老师") }) }));
        await service.PublishHomeworkBoardAsync(new ClassroomHomeworkBoardSnapshot(
            "八年级(3)班", "2026-12-20", "数学", now,
            new[] { new ClassroomHomeworkSubject("数学", new[] { new ClassroomHomeworkEntry("陈屿", "02", "submitted", now) }, now) }));

        var seat = await service.PullLatestSeatGridAsync("八年级(3)班");
        Assert.NotNull(seat);
        Assert.Equal("苏晚晴", seat!.Seats[0].StudentName);

        var block = await service.PullLatestClassBlockAsync("八年级(3)班");
        Assert.NotNull(block);
        Assert.Equal("数学", block!.Periods[0].Cells[0].Subject);

        var weave = await service.PullLatestGradeWeaveAsync();
        Assert.NotNull(weave);
        Assert.Equal("语文", weave!.Classes[0].Cells[0].Subject);

        var hw = await service.PullLatestHomeworkBoardAsync();
        Assert.NotNull(hw);
        Assert.Equal("陈屿", hw!.Subjects[0].Entries[0].StudentName);
        Assert.Equal("submitted", hw.Subjects[0].Entries[0].State);
    }

    [Fact]
    public async Task LanClient_SendsPairingTokenStrictlyInHeader()
    {
        Assert.Equal("teachcraft-display-discover", ClassroomLanProtocol.ProbePayload);
        var handler = new RecordingLanHandler();
        var client = new ClassroomLanClient(handler);
        var subjects = await client.FetchSubjectsAsync("192.168.1.20", 53921, "abc234");
        Assert.Equal(new[] { "语文", "数学" }, subjects.Subjects);
        Assert.Equal("ABC234", handler.LastTokenHeader);
        Assert.DoesNotContain("token", handler.LastUri!.ToString(), StringComparison.OrdinalIgnoreCase);

        handler.ResponseJson = """{"className":"八年级(3)班","date":"2026-12-20","subject":"数学","entries":[{"studentName":"苏晚晴","studentNumber":"01","state":"submitted"}]}""";
        var board = await client.FetchBoardAsync("192.168.1.20", 53921, "abc234", "数学");
        Assert.Single(board.Entries);
        Assert.DoesNotContain("token", handler.LastUri!.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ClassroomLinkViewModel_LanOffSendsZeroRequests()
    {
        Assert.Equal("teachcraft-display-discover", ClassroomLanProtocol.ProbePayload);
        var handler = new RecordingLanHandler();
        var vm = new ClassroomLinkViewModel(CloudRuntime.Disabled, new ClassroomLanClient(handler));
        Assert.False(vm.LanEnabled);
        await vm.DiscoverLanAsync();
        await vm.PairAndFetchSubjectsAsync();
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public void HomeworkBoardWorkbookExporter_WritesSixContractColumns()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"tc-hw-export-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "out.xlsx");
            var board = new LanBoardResult("八年级(3)班", "2026-12-20", "数学", DateTimeOffset.UtcNow, new[]
            {
                new ClassroomHomeworkEntry("苏晚晴", "01", "submitted", new DateTimeOffset(2026, 12, 20, 1, 0, 0, TimeSpan.Zero)),
                new ClassroomHomeworkEntry("陈屿", "02", "pending"),
                new ClassroomHomeworkEntry("许砚", "03", "missing"),
            });
            HomeworkBoardWorkbookExporter.Export(board, path);

            using var wb = new XLWorkbook(path);
            var ws = wb.Worksheet("作业提交");
            Assert.Equal("班级", ws.Cell(1, 1).GetString());
            Assert.Equal("日期", ws.Cell(1, 2).GetString());
            Assert.Equal("科目", ws.Cell(1, 3).GetString());
            Assert.Equal("姓名", ws.Cell(1, 4).GetString());
            Assert.Equal("状态", ws.Cell(1, 5).GetString());
            Assert.Equal("登记时间", ws.Cell(1, 6).GetString());
            Assert.Equal("已交", ws.Cell(2, 5).GetString());
            Assert.Equal("待登记", ws.Cell(3, 5).GetString());
            Assert.Equal("未交", ws.Cell(4, 5).GetString());
            Assert.Equal(string.Empty, ws.Cell(4, 6).GetString());
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }
}
