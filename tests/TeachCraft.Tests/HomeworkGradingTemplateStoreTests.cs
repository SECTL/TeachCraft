using Homework.Core.Grading;
using Homework.Core.Recognition;

namespace TeachCraft.Tests;

public sealed class HomeworkGradingTemplateStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "hw-grading-store-" + Guid.NewGuid().ToString("N"));

    public HomeworkGradingTemplateStoreTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, true);
        }
        catch
        {
        }
    }

    private static GradingTemplate Template(string name, Guid? id = null) => new(
        id ?? Guid.NewGuid(),
        name,
        2480,
        3508,
        GradingAnswerSource.TeacherAnswerSheet,
        GradingAnswerSheetForm.SameLayoutAsPaper,
        GradingScoreMode.Points,
        new[]
        {
            new GradingQuestion("15", "第15题", new NormalizedRect(0.1, 0.2, 0.3, 0.08), "A", 5),
            new GradingQuestion("15.2", "第15题第2小问", new NormalizedRect(0.1, 0.3, 0.3, 0.08), "B", 3),
        });

    [Fact]
    public void Save_ThenList_ReturnsTemplatesSortedByName()
    {
        var store = new FileGradingTemplateStore(_root);
        var beta = Template("B 模板");
        var alpha = Template("A 模板");

        store.Save(beta);
        store.Save(alpha);

        var names = store.List().Select(t => t.Name).ToArray();
        Assert.Equal(new[] { "A 模板", "B 模板" }, names);
        Assert.Null(store.LastError);
    }

    [Fact]
    public void Save_ThenLoad_RoundTripsAllFields()
    {
        var store = new FileGradingTemplateStore(_root);
        var template = Template("往返模板");

        store.Save(template);

        var loaded = store.Load(template.Id);
        Assert.NotNull(loaded);
        Assert.Equal(template.Id, loaded.Id);
        Assert.Equal(template.Name, loaded.Name);
        Assert.Equal(template.PageWidth, loaded.PageWidth);
        Assert.Equal(template.PageHeight, loaded.PageHeight);
        Assert.Equal(template.AnswerSource, loaded.AnswerSource);
        Assert.Equal(template.AnswerSheetForm, loaded.AnswerSheetForm);
        Assert.Equal(template.ScoreMode, loaded.ScoreMode);
        Assert.Equal(template.Questions.Count, loaded.Questions.Count);
        Assert.Equal("15.2", loaded.Questions[1].Id);
        Assert.Equal("第15题第2小问", loaded.Questions[1].Label);
        Assert.Equal(0.3, loaded.Questions[1].Rect.Y);
        Assert.Equal("B", loaded.Questions[1].Answer);
        Assert.Equal(3, loaded.Questions[1].Score);
    }

    [Fact]
    public void Save_ThenList_ReadsFromDiskInNewStoreInstance()
    {
        var writer = new FileGradingTemplateStore(_root);
        var template = Template("落盘模板");

        writer.Save(template);

        var reader = new FileGradingTemplateStore(_root);
        var loaded = Assert.Single(reader.List());
        Assert.Equal(template.Id, loaded.Id);
        Assert.Equal(template.Name, loaded.Name);
        Assert.Equal("15.2", loaded.Questions[1].Id);
    }

    [Fact]
    public void CorruptedFile_ListSkipsItAndSetsLastError()
    {
        var store = new FileGradingTemplateStore(_root);
        var good = Template("完好模板");
        store.Save(good);
        File.WriteAllText(Path.Combine(_root, Guid.NewGuid() + ".json"), "{ not json");

        var list = store.List();

        var item = Assert.Single(list);
        Assert.Equal(good.Id, item.Id);
        Assert.False(string.IsNullOrWhiteSpace(store.LastError));
    }

    [Fact]
    public void Load_MissingId_ReturnsNull()
    {
        var store = new FileGradingTemplateStore(_root);

        Assert.Null(store.Load(Guid.NewGuid()));
    }

    [Fact]
    public void Delete_RemovesTemplateFromDisk()
    {
        var store = new FileGradingTemplateStore(_root);
        var template = Template("待删模板");
        store.Save(template);

        store.Delete(template.Id);

        Assert.Empty(store.List());
        Assert.Null(store.Load(template.Id));
        Assert.False(File.Exists(Path.Combine(_root, template.Id + ".json")));
    }

    [Fact]
    public void NoopStore_IsInert()
    {
        IGradingTemplateStore store = new NoopGradingTemplateStore();

        Assert.Empty(store.List());
        Assert.Null(store.Load(Guid.NewGuid()));
        store.Save(Template("走查模板"));
        store.Delete(Guid.NewGuid());
        Assert.Empty(store.List());
        Assert.Null(store.LastError);
    }
}
