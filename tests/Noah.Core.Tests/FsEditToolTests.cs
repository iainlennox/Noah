using System.Text;
using System.Text.Json;
using Noah.Core.Guards;
using Noah.Core.UI;
using Noah.Extensions.Builtin;
using Noah.Extensions.BusinessCentral;
using Noah.Sdk.Hooks;
using Noah.Sdk.Json;
using Noah.Sdk.Tools;

namespace Noah.Core.Tests;

public sealed class FsEditToolTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"noah-edit-{Guid.NewGuid():N}");

    public FsEditToolTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task ReplacesOnlyTheMatchedText()
    {
        Write("one\ntwo\nthree\n");

        var result = await EditAsync("two", "TWO £ <b>");

        Assert.False(result.IsError, result.ToText());
        Assert.Equal("one\nTWO £ <b>\nthree\n", Read());
        Assert.Equal(2, NoahJson.Parse(result.ToText()).GetProperty("line").GetInt32());
    }

    [Fact]
    public async Task EmptyNewText_DeletesTheMatch()
    {
        Write("one\ntwo\nthree\n");

        Assert.False((await EditAsync("two\n", "")).IsError);

        Assert.Equal("one\nthree\n", Read());
    }

    [Fact]
    public async Task SeveralMatches_ChangeNothingUnlessReplaceAll()
    {
        Write("a\nb\na\n");

        var refused = await EditAsync("a", "aa");
        Assert.True(refused.IsError);
        Assert.Contains("2 places (lines 1, 3)", refused.ToText());
        Assert.Equal("a\nb\na\n", Read());

        Assert.False((await EditAsync("a", "aa", replaceAll: true)).IsError);
        Assert.Equal("aa\nb\naa\n", Read());
    }

    [Fact]
    public async Task KeepsWindowsLineEndingsAndByteOrderMark()
    {
        File.WriteAllText(FilePath, "one\r\ntwo\r\nthree\r\n", new UTF8Encoding(true));

        Assert.False((await EditAsync("one\ntwo", "1\n2\n2b")).IsError);

        Assert.Equal(
            new byte[] { 0xEF, 0xBB, 0xBF }.Concat(Encoding.UTF8.GetBytes("1\r\n2\r\n2b\r\nthree\r\n")),
            File.ReadAllBytes(FilePath));
    }

    [Fact]
    public async Task WrongIndentation_ShowsTheRealText()
    {
        Write("class A\n{\n    int x;\n    int y;\n}\n");

        var result = await EditAsync("int x;\nint y;", "int z;");

        Assert.True(result.IsError);
        Assert.Contains("Line 3 differs only in spacing", result.ToText());
        Assert.Contains("    int x;\n    int y;", result.ToText());
        Assert.Equal("class A\n{\n    int x;\n    int y;\n}\n", Read());
    }

    [Theory]
    [InlineData("missing", "x", "was not found")]
    [InlineData("one", "one", "are the same")]
    [InlineData("", "x", "'oldText' argument is required")]
    public async Task UnusableEdit_FailsWithoutChangingTheFile(string oldText, string newText, string expected)
    {
        Write("one\n");

        var result = await EditAsync(oldText, newText);

        Assert.True(result.IsError);
        Assert.Contains(expected, result.ToText());
        Assert.Equal("one\n", Read());
    }

    [Fact]
    public async Task MissingNewText_DoesNotDeleteTheMatch()
    {
        Write("one\n");

        var result = await RunAsync(new { path = "file.txt", oldText = "one" });

        Assert.True(result.IsError);
        Assert.Equal("one\n", Read());
    }

    [Fact]
    public async Task MissingFile_IsNotCreated()
    {
        Assert.True((await EditAsync("one", "two")).IsError);
        Assert.False(File.Exists(FilePath));
    }

    [Fact]
    public async Task NonUtf8File_IsLeftAlone()
    {
        byte[] original = [(byte)'a', 0xFF, 0xFE, (byte)'b'];
        File.WriteAllBytes(FilePath, original);

        Assert.True((await EditAsync("a", "c")).IsError);

        Assert.Equal(original, File.ReadAllBytes(FilePath));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Guards_BlockPathsOutsideTheWorkingDirectory(bool confinedOnly)
    {
        var guard = new GuardRail(_root) { Enabled = !confinedOnly };
        if (confinedOnly) guard.ConfineFileAccessTo(_root);

        var result = await guard.EvaluateAsync(
            new ToolCallArgs("fs_edit", Json(new { path = "../other.txt", oldText = "a", newText = "b" }), null!),
            CancellationToken.None);

        Assert.Equal("guard_blocked", result.ToolName);
    }

    [Fact]
    public async Task BusinessCentral_RequiresReviewInsteadOfADirectEdit()
    {
        var args = new ToolCallArgs("fs_edit", Json(new { path = "src/A.al", oldText = "a", newText = "b" }), null!);

        var result = await new BusinessCentralReviewPolicy().EvaluateAsync(args, CancellationToken.None);

        Assert.Equal("guard_blocked", result.ToolName);
        Assert.Contains("vscode_review", result.Arguments.GetProperty("reason").GetString());
    }

    private string FilePath => Path.Combine(_root, "file.txt");

    private void Write(string text) => File.WriteAllText(FilePath, text);

    private string Read() => File.ReadAllText(FilePath);

    private Task<ToolResult> EditAsync(string oldText, string newText, bool replaceAll = false)
        => RunAsync(new { path = "file.txt", oldText, newText, replaceAll });

    private Task<ToolResult> RunAsync(object arguments)
        => new FsEditTool().ExecuteAsync(
            new ToolContext { WorkingDirectory = _root, Services = null!, UserInterface = new NullUserInterface() }, Json(arguments), CancellationToken.None);

    private static JsonElement Json(object value) => NoahJson.Parse(NoahJson.Serialize(value));
}
