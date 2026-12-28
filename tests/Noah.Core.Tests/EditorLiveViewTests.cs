using System.Text.Json;
using Noah.Cli;
using Noah.Sdk.Agent;
using Noah.Sdk.Models;

namespace Noah.Core.Tests;

public sealed class EditorLiveViewTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"noah-live-test-{Guid.NewGuid():N}");
    private readonly string _workspace = Path.Combine(Path.GetTempPath(), "noah-live-project");
    private readonly EditorLiveView _view;

    public EditorLiveViewTests() => _view = new EditorLiveView(_directory, TimeSpan.Zero);

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch { }
    }

    [Theory]
    [InlineData("", null, false)]
    [InlineData("""{"pa""", null, false)]
    [InlineData("""{"path":"src/A""", "src/A", false)]
    [InlineData("""{"path":"src/A.cs","content":"x""", "src/A.cs", true)]
    [InlineData("""{"overwrite":true,"other":{"path":"no","n":[1,"}"]},"path":"b"}""", "b", true)]
    public void ReadsThePathFromArgumentsThatStopAnywhere(string json, string? path, bool complete)
    {
        var found = PartialToolArguments.ReadStrings(json).TryGetValue("path", out var value);

        Assert.Equal(path is not null, found);
        if (path is not null) Assert.Equal(new PartialText(path, complete), value);
    }

    [Fact]
    public void EveryCutOffPointGivesTheStartOfTheRealText()
    {
        const string content = "line \"one\"\n\tC:\\dir \u00e9 \U0001F600 end\r\n";
        foreach (var json in new[]
        {
            JsonSerializer.Serialize(new { content }),
            JsonSerializer.Serialize(new { content }, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }),
        })
        {
            for (var length = 0; length < json.Length; length++)
                if (PartialToolArguments.ReadStrings(json[..length]).TryGetValue("content", out var part))
                {
                    Assert.StartsWith(part.Value, content, StringComparison.Ordinal);
                    Assert.False(part.Value.Length > 0 && char.IsHighSurrogate(part.Value[^1]));
                }
            Assert.Equal(new PartialText(content, true), PartialToolArguments.ReadStrings(json)["content"]);
        }
    }

    [Fact]
    public void SendsTheFileAsItArrivesThenSaysItIsSaved()
    {
        _view.Append(_workspace, 0, "fs_write", """{"path":"src/A""");
        Assert.Null(Sent());

        _view.Append(_workspace, 0, "fs_write", """.cs","content":"one\ntw""");
        var writing = Sent()!.Value;
        Assert.Equal("writing", writing.GetProperty("state").GetString());
        Assert.Equal(Path.Combine(_workspace, "src", "A.cs"), writing.GetProperty("path").GetString());
        Assert.Equal("one\ntw", writing.GetProperty("content").GetString());

        var call = Call("fs_write", new { path = "src/A.cs", content = "one\ntwo" });
        _view.Started(_workspace, 0, call);
        Assert.Equal("one\ntwo", Sent()!.Value.GetProperty("content").GetString());
        Assert.Equal(writing.GetProperty("change").GetInt32(), Sent()!.Value.GetProperty("change").GetInt32());

        _view.Finished(_workspace, new ToolResultInfo("fs_write", "{}", IsError: false));
        Assert.Equal("saved", Sent()!.Value.GetProperty("state").GetString());
    }

    [Fact]
    public void AnEditSendsItsPlaceBeforeItsNewText()
    {
        _view.Append(_workspace, 0, "fs_edit", """{"path":"A.cs","oldText":"ab""");
        Assert.False(Sent()!.Value.TryGetProperty("oldText", out _));

        _view.Append(_workspace, 0, "fs_edit", """c","newText":"x""");
        Assert.Equal("abc", Sent()!.Value.GetProperty("oldText").GetString());
        Assert.Equal("x", Sent()!.Value.GetProperty("newText").GetString());

        _view.Started(_workspace, 0, Call("fs_edit", new { path = "A.cs", oldText = "abc", newText = "xy" }));
        _view.Finished(_workspace, new ToolResultInfo("fs_edit", """{"path":"A.cs","replacements":1,"line":7}""", IsError: false));
        Assert.Equal(7, Sent()!.Value.GetProperty("line").GetInt32());
    }

    [Fact]
    public void AFailedOrAbandonedChangeIsTakenAway()
    {
        var call = Call("fs_write", new { path = "A.cs", content = "x" });
        _view.Started(_workspace, 0, call);
        _view.Finished(_workspace, new ToolResultInfo("fs_write", "Not allowed.", IsError: true));
        Assert.Equal("cancelled", Sent()!.Value.GetProperty("state").GetString());

        _view.Append(_workspace, 0, "fs_write", """{"path":"B.cs","content":"half""");
        _view.Reset(_workspace);
        Assert.Equal("cancelled", Sent()!.Value.GetProperty("state").GetString());

        // The second try starts clean instead of adding to the first.
        _view.Append(_workspace, 0, "fs_write", """{"path":"B.cs","content":"new""");
        Assert.Equal("new", Sent()!.Value.GetProperty("content").GetString());
    }

    [Fact]
    public void OnlyShowsFilesInsideTheProject()
    {
        _view.Append(_workspace, 0, "fs_write", """{"path":"../elsewhere.txt","content":"x""");
        _view.Append(_workspace, 1, "fs_read", """{"path":"A.cs","content":"x""");

        Assert.Null(Sent());
    }

    [Fact]
    public void ItsFileIsPrivateAndGoneAfterwards()
    {
        _view.Started(_workspace, 0, Call("fs_write", new { path = "A.cs", content = "x" }));
        var file = Assert.Single(Directory.GetFiles(_directory));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));

        _view.Dispose();

        Assert.Empty(Directory.GetFiles(_directory));
    }

    private static ToolCallInfo Call(string name, object arguments)
        => new("1", name, JsonSerializer.SerializeToElement(arguments));

    private JsonElement? Sent()
    {
        if (!Directory.Exists(_directory)) return null;
        var file = Directory.GetFiles(_directory, "live-*.json").SingleOrDefault();
        return file is null ? null : JsonDocument.Parse(File.ReadAllText(file)).RootElement.Clone();
    }
}
