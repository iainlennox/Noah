using Noah.Sdk.Json;
using Noah.Sdk.Tools;

namespace Noah.Core.Tests;

public sealed class ToolResultTextTests
{
    [Fact]
    public void Code_IsShownToTheModelWithoutUnicodeCodes()
    {
        const string code = "<h1 class=\"a\">£1 + 'x' && `y`</h1>\n\tC:\\dir";

        var text = ToolResult.Ok(new { filePath = "a.cshtml", content = code, missing = (string?)null }).ToText();

        Assert.DoesNotContain("\\u", text);
        Assert.Contains("""<h1 class=\"a\">£1 + 'x' && `y`</h1>\n\tC:\\dir""", text);
        Assert.DoesNotContain("missing", text);
        Assert.Equal(code, NoahJson.Parse(text).GetProperty("content").GetString());
    }
}
