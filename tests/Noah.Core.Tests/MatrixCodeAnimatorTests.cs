using Noah.Cli;

namespace Noah.Core.Tests;

public class MatrixCodeAnimatorTests
{
    [Fact]
    public void Render_UsesOnlyCharactersCapturedFromModelOutput()
    {
        var animator = new MatrixCodeAnimator();
        animator.Capture("ABC123");

        var rows = animator.Render(width: 40, height: 3, frame: 2);

        Assert.Equal(3, rows.Count);
        var visibleCharacters = string.Concat(rows)
            .Where(character => !char.IsWhiteSpace(character))
            .ToArray();
        Assert.NotEmpty(visibleCharacters);
        Assert.All(visibleCharacters, character => Assert.Contains(character, "ABC123"));
    }

    [Fact]
    public void Render_HasNoFallbackContentBeforeAnythingWasStreamed()
    {
        var animator = new MatrixCodeAnimator();

        Assert.Empty(animator.Render(width: 40, height: 3, frame: 0));
    }
}
