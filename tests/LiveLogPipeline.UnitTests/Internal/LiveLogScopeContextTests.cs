using LiveLogPipeline.Internal;

namespace LiveLogPipeline.UnitTests.Internal;

public sealed class LiveLogScopeContextTests
{
    [Fact]
    public void CreateScope_WhenNested_RestoresParentInLifoOrder()
    {
        var context = new LiveLogScopeContext();
        Assert.Null(context.CurrentScopeId);
        using var outer = context.CreateScope();
        Assert.Equal(outer.ScopeId, context.CurrentScopeId);
        using var inner = context.CreateScope();
        Assert.NotEqual(outer.ScopeId, inner.ScopeId);
        Assert.Equal(inner.ScopeId, context.CurrentScopeId);

        inner.Dispose();
        Assert.Equal(outer.ScopeId, context.CurrentScopeId);
        outer.Dispose();
        Assert.Null(context.CurrentScopeId);
    }

    [Fact]
    public void Dispose_WhenParentIsDisposedFirst_SkipsInactiveAncestors()
    {
        var context = new LiveLogScopeContext();
        using var outer = context.CreateScope();
        using var middle = context.CreateScope();
        using var inner = context.CreateScope();

        middle.Dispose();
        outer.Dispose();
        Assert.Equal(inner.ScopeId, context.CurrentScopeId);

        inner.Dispose();
        Assert.Null(context.CurrentScopeId);
    }

    [Fact]
    public void Dispose_WhenCalledTwice_DoesNotDeactivateNewScope()
    {
        var context = new LiveLogScopeContext();
        var old = context.CreateScope();
        old.Dispose();
        using var current = context.CreateScope();

        old.Dispose();

        Assert.Equal(current.ScopeId, context.CurrentScopeId);
    }

    [Fact]
    public async Task CreateScope_InChildFlow_InheritsParentWithoutChangingParentFlow()
    {
        var context = new LiveLogScopeContext();
        using var parent = context.CreateScope();
        var childReady = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseChild = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task child = Task.Run(async () =>
        {
            Assert.Equal(parent.ScopeId, context.CurrentScopeId);
            using var nested = context.CreateScope();
            childReady.SetResult(nested.ScopeId);
            await releaseChild.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(nested.ScopeId, context.CurrentScopeId);
            nested.Dispose();
            Assert.Equal(parent.ScopeId, context.CurrentScopeId);
        });

        try
        {
            long childId = await childReady.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.NotEqual(parent.ScopeId, childId);
            Assert.Equal(parent.ScopeId, context.CurrentScopeId);
        }
        finally
        {
            _ = releaseChild.TrySetResult();
            await child.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Fact]
    public async Task Dispose_WhenScopeWasInherited_ChildFlowIgnoresInactiveScope()
    {
        var context = new LiveLogScopeContext();
        using var parent = context.CreateScope();
        var childReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseChild = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<long?> child = Task.Run(async () =>
        {
            childReady.SetResult();
            await releaseChild.Task.WaitAsync(TimeSpan.FromSeconds(10));
            return context.CurrentScopeId;
        });

        try
        {
            await childReady.Task.WaitAsync(TimeSpan.FromSeconds(10));
            parent.Dispose();
        }
        finally
        {
            _ = releaseChild.TrySetResult();
        }

        Assert.Null(await child.WaitAsync(TimeSpan.FromSeconds(10)));
    }
}
