using Noah.Core.Sessions;
using Noah.Sdk.Json;
using Noah.Sdk.Models;

namespace Noah.Core.Tests;

public class SessionTreeTests
{
    [Fact]
    public void AppendTurn_BuildsLinearHistory()
    {
        var tree = new SessionTree();
        tree.AppendTurn(new[] { ChatMessage.User("hello") });
        tree.AppendTurn(new[] { ChatMessage.User("again") });

        var messages = tree.Linearize();
        Assert.Equal(2, messages.Count);
        Assert.Equal("hello", messages[0].Content);
        Assert.Equal("again", messages[1].Content);
    }

    [Fact]
    public void Branch_PreservesSiblings()
    {
        var tree = new SessionTree();
        var a = tree.AppendTurn(new[] { ChatMessage.User("attempt 1") });
        var b = tree.AppendTurn(new[] { ChatMessage.User("attempt 2") });

        // Navigate back to A and fork a new path.
        tree.Branch(a, "redo");
        var c = tree.AppendTurn(new[] { ChatMessage.User("attempt 1 revised") });

        Assert.Equal(4, tree.NodeCount);
        Assert.Equal(a, b is Guid _ ? tree.ParentOf(b) : default);
        Assert.Equal(a, tree.ParentOf(c));
        Assert.Equal("redo", tree.BranchLabelOf(a));
    }

    [Fact]
    public void Linearize_PathReflectsCurrentNode()
    {
        var tree = new SessionTree();
        var a = tree.AppendTurn(new[] { ChatMessage.User("base") });
        var _ = tree.AppendTurn(new[] { ChatMessage.User("branch-a") });
        tree.Branch(a);
        tree.AppendTurn(new[] { ChatMessage.User("branch-b") });

        var messages = tree.Linearize();
        Assert.Equal(2, messages.Count);
        Assert.Equal("base", messages[0].Content);
        Assert.Equal("branch-b", messages[1].Content);
    }

    [Fact]
    public void Serialize_Deserialize_RoundTrips()
    {
        var tree = new SessionTree();
        var a = tree.AppendTurn(new[] { ChatMessage.User("u1"), ChatMessage.Assistant("a1") }, "blue");
        _ = a;
        tree.Branch(tree.RootId);
        tree.AppendTurn(new[] { ChatMessage.User("fork") });

        var json = tree.Serialize();
        var restored = SessionTree.Deserialize(json);

        Assert.Equal(tree.NodeCount, restored.NodeCount);
        Assert.Equal(tree.CurrentId, restored.CurrentId);
        Assert.Equal(
            NoahJson.Serialize(tree.Linearize()),
            NoahJson.Serialize(restored.Linearize()));
    }

    [Fact]
    public void Reset_DiscardsEveryBranchAndCreatesFreshRoot()
    {
        var tree = new SessionTree();
        tree.AppendTurn(new[] { ChatMessage.User("old") });
        var previousRoot = tree.RootId;

        tree.Reset();

        Assert.Empty(tree.Linearize());
        Assert.Equal(1, tree.NodeCount);
        Assert.NotEqual(previousRoot, tree.RootId);
        Assert.Equal(tree.RootId, tree.CurrentId);
    }
}
