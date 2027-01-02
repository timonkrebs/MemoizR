using System.Collections.Immutable;
using MemoizR.Reactive;

namespace MemoizR.Tests;

// Phase 3 of ADR 0007: optimistic state with structural rollback, driven by process-layer
// actions. The test matrix is Solid 2.0's transition lifecycle table: initial -> optimistic
// projection -> awaiting resolution -> confirm-and-refresh | rollback.
public class OptimisticTests
{
    [Fact(Timeout = 5000)]
    public async Task Optimistic_ProjectsInstantly_ThenConfirmsAndDropsThePatch()
    {
        var f = new MemoFactory();
        var todos = f.CreateSignal(ImmutableList.Create("existing"));
        var optimistic = f.CreateOptimistic<ImmutableList<string>>(todos);
        Assert.Equal(new[] { "existing" }, await optimistic.Get());

        var server = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var addTodo = f.CreateAction<string>(async (todo, ctx) =>
        {
            await ctx.Apply(optimistic, list => list.Add($"{todo} (pending)"));
            var confirmed = await server.Task;                       // the network call
            await todos.Set((await todos.Get()).Add(confirmed));     // confirm the source of truth
        });

        var run = addTodo.Run("write docs");

        // 2. Action triggered: the view instantly projects the future state; the source of
        // truth is untouched while the "server" is still deciding.
        await TestHelpers.WaitForConvergenceAsync(() => optimistic.Get().Result.Count == 2);
        Assert.Equal(new[] { "existing", "write docs (pending)" }, await optimistic.Get());
        Assert.Equal(new[] { "existing" }, await todos.Get());

        // 4. Server commit: the confirmed value replaces the projection, the patch is dropped.
        server.SetResult("write docs");
        await run.Completion;
        await run.Settled;
        Assert.Equal(new[] { "existing", "write docs" }, await optimistic.Get());
        Assert.Equal(new[] { "existing", "write docs" }, await todos.Get());
    }

    [Fact(Timeout = 5000)]
    public async Task Optimistic_RollsBackOnFault_WithoutTouchingTheSource()
    {
        var f = new MemoFactory();
        var value = f.CreateSignal(10);
        var optimistic = f.CreateOptimistic<int>(value);
        Assert.Equal(10, await optimistic.Get());

        var server = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bump = f.CreateAction<int>(async (delta, ctx) =>
        {
            await ctx.Apply(optimistic, x => x + delta);
            await server.Task;
            throw new InvalidOperationException("server rejected");
        });

        var run = bump.Run(5);
        await TestHelpers.WaitForConvergenceAsync(() => optimistic.Get().Result == 15);

        // 5. Rollback: the temporary projection vanishes, no manual recovery logic anywhere.
        server.SetResult();
        await Assert.ThrowsAsync<InvalidOperationException>(() => run.Completion);
        await run.Settled; // the rollback's own effect wavefront settles cleanly
        Assert.Equal(10, await optimistic.Get());
        Assert.Equal(10, await value.Get());
    }

    [Fact(Timeout = 5000)]
    public async Task Optimistic_RollsBackOnCancellation()
    {
        var f = new MemoFactory();
        var value = f.CreateSignal(10);
        var optimistic = f.CreateOptimistic<int>(value);

        var bump = f.CreateAction<int>(async (delta, ctx) =>
        {
            await ctx.Apply(optimistic, x => x + delta);
            await Task.Delay(Timeout.Infinite, ctx.Token);
        });

        var run = bump.Run(5);
        await TestHelpers.WaitForConvergenceAsync(() => optimistic.Get().Result == 15);

        run.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.Completion);
        await run.Settled;
        Assert.Equal(10, await optimistic.Get());
    }

    [Fact(Timeout = 5000)]
    public async Task Optimistic_OverlappingActions_RollBackIndependently()
    {
        var f = new MemoFactory();
        var items = f.CreateSignal(ImmutableList<string>.Empty);
        var optimistic = f.CreateOptimistic<ImmutableList<string>>(items);

        var serverA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var serverB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var add = f.CreateAction<(string Item, Task Server, bool Fail)>(async (p, ctx) =>
        {
            await ctx.Apply(optimistic, list => list.Add(p.Item));
            await p.Server;
            if (p.Fail)
            {
                throw new InvalidOperationException("rejected");
            }
            await items.Set((await items.Get()).Add(p.Item));
        });

        var runA = add.Run(("a", serverA.Task, true));
        var runB = add.Run(("b", serverB.Task, false));
        await TestHelpers.WaitForConvergenceAsync(() => optimistic.Get().Result.Count == 2);

        // A fails: only A's projection vanishes -- B's stays, because rollback is patch
        // removal, not a compensating write over shared state.
        serverA.SetResult();
        await Assert.ThrowsAsync<InvalidOperationException>(() => runA.Completion);
        await runA.Settled;
        Assert.Equal(new[] { "b" }, await optimistic.Get());
        Assert.Empty(await items.Get());

        serverB.SetResult();
        await runB.Completion;
        await runB.Settled;
        Assert.Equal(new[] { "b" }, await optimistic.Get());
        Assert.Equal(new[] { "b" }, await items.Get());
    }

    [Fact(Timeout = 5000)]
    public async Task Action_IsPending_CoversTheWholeRun()
    {
        var f = new MemoFactory();
        var value = f.CreateSignal(1);
        var optimistic = f.CreateOptimistic<int>(value);
        var server = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var act = f.CreateAction<int>(async (x, ctx) =>
        {
            await ctx.Apply(optimistic, v => v + x);
            await server.Task;
        });

        Assert.False(act.IsPendingSnapshot);
        Assert.False(await act.IsPending.Get());

        var run = act.Run(1);
        await TestHelpers.WaitForConvergenceAsync(() => act.IsPending.Get().Result);
        Assert.True(act.IsPendingSnapshot);

        server.SetResult();
        await run.Completion;
        Assert.False(act.IsPendingSnapshot);
        await TestHelpers.WaitForConvergenceAsync(() => !act.IsPending.Get().Result);
    }

    [Fact(Timeout = 5000)]
    public async Task Optimistic_IsTracked_InMultiParameterReactions()
    {
        var f = new MemoFactory();
        var v = f.CreateSignal(10);
        var optimistic = f.CreateOptimistic<int>(v);
        var other = f.CreateSignal(1);
        var sum = 0;
        var r = f.BuildReaction().CreateReaction(optimistic, other, (a, b) => Volatile.Write(ref sum, a + b));
        await TestHelpers.WaitForConvergenceAsync(() => Volatile.Read(ref sum) == 11);

        // A patch on the optimistic view ALONE must re-run the two-parameter reaction: the
        // builder unwraps the node-backed wrapper, so the reaction subscribes to the view.
        var server = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var act = f.CreateAction<int>(async (delta, ctx) =>
        {
            await ctx.Apply(optimistic, x => x + delta);
            await server.Task;
        });
        var run = act.Run(5);
        await TestHelpers.WaitForConvergenceAsync(() => Volatile.Read(ref sum) == 16);
        Assert.Equal(16, Volatile.Read(ref sum));

        server.SetResult();
        await run.Completion;
        await run.Settled;
        await TestHelpers.WaitForConvergenceAsync(() => Volatile.Read(ref sum) == 11); // rollback

        // Source-of-truth changes flow through the wrapper too.
        await v.Set(20);
        await TestHelpers.WaitForConvergenceAsync(() => Volatile.Read(ref sum) == 21);
    }

    [Fact(Timeout = 5000)]
    public async Task Optimistic_DependentPatches_RollBackAtomically()
    {
        var f = new MemoFactory();
        var items = f.CreateSignal(ImmutableList<string>.Empty);
        var optimistic = f.CreateOptimistic<ImmutableList<string>>(items);
        var server = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var act = f.CreateAction<string>(async (item, ctx) =>
        {
            await ctx.Apply(optimistic, list => list.Add(item));
            // Depends on the first patch's shape: the last element must exist. The rollback
            // removes both in ONE overlay write, so no frame ever applies this patch alone.
            await ctx.Apply(optimistic, list => list.SetItem(list.Count - 1, $"{list[^1]} (pending)"));
            await server.Task;
            throw new InvalidOperationException("rejected");
        });

        var run = act.Run("a");
        await TestHelpers.WaitForConvergenceAsync(() => optimistic.Get().Result.Contains("a (pending)"));
        Assert.Equal(new[] { "a (pending)" }, await optimistic.Get());

        server.SetResult();
        await Assert.ThrowsAsync<InvalidOperationException>(() => run.Completion);
        await run.Settled;
        Assert.Empty(await optimistic.Get());
        Assert.Empty(await items.Get());
    }

    [Fact(Timeout = 5000)]
    public async Task Apply_AfterTheRunEnded_IsRejected_AndOrphansNoPatch()
    {
        var f = new MemoFactory();
        var value = f.CreateSignal(10);
        var optimistic = f.CreateOptimistic<int>(value);

        // A body that leaks its context to later fire-and-forget work.
        OptimisticActionContext leaked = null!;
        var act = f.CreateAction<int>((x, ctx) =>
        {
            leaked = ctx;
            return Task.CompletedTask;
        });
        var run = act.Run(1);
        await run.Completion;
        await run.Settled;

        // A late Apply must throw instead of adding a patch no drop will ever own.
        await Assert.ThrowsAsync<InvalidOperationException>(() => leaked.Apply(optimistic, x => x + 5));
        Assert.Equal(10, await optimistic.Get());
    }

    // One read is about to need the memo that the other one has just asked for. With one scope for both,
    // each would hold the lock that the other waits for.
    [Theory(Timeout = 10000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Action_ReadingTwoMemosAtOnce_GetsBoth(bool startedByAReaction)
    {
        var f = new MemoFactory();
        var s = f.CreateSignal(1);
        var slow = new RecomputeGate();
        slow.Arm();
        var inner = f.CreateMemoizR(async () => await s.Get());
        var outer = f.CreateMemoizR(async () =>
        {
            await slow.PauseIfArmedAsync();
            return await inner.Get() * 10;
        });
        var values = (Outer: 0, Inner: 0);
        var load = f.CreateAction<int>(async (_, _) =>
        {
            var first = outer.Get();
            await slow.ReadDone;
            var second = inner.Get();
            slow.Proceed();
            values = (await first, await second);
        });
        var run = new TaskCompletionSource<ActionRun>(TaskCreationOptions.RunContinuationsAsynchronously);
        var r = startedByAReaction ? f.CreateReaction(s, v => run.SetResult(load.Run(v))) : null;
        if (!startedByAReaction)
        {
            run.SetResult(load.Run(1));
        }

        await (await run.Task).Completion.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.Equal((10, 1), values);
        GC.KeepAlive(r);
    }

    // It is no part of the memo. That holds where a write has a scope, too.
    [Theory(Timeout = 10000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Action_StartedByAMemo_DoesNotReadForIt(bool isTheMemoOfAnotherFactory)
    {
        var (f, other) = (new MemoFactory(), new MemoFactory());
        var total = f.CreateEagerRelativeSignal(1);
        var s = (isTheMemoOfAnotherFactory ? f : other).CreateSignal(10);
        var add = f.CreateAction<int>((_, _) => total.Set(v => v + s.Get().Result));
        var m = (isTheMemoOfAnotherFactory ? other : f).CreateMemoizR(async () =>
        {
            await add.Run(0).Completion;
            return 0;
        });

        await m.Get();

        Assert.Equal(11, await total.Get());
    }

    // The body used to inherit the identity of the flow that starts the action, here an update of a
    // reaction. Its writes then counted as nested in each other, and the lock refused the second one
    // instead of letting it wait.
    [Fact(Timeout = 10000)]
    public async Task Action_StartedByAReaction_CanWriteTwoSignalsAtOnce()
    {
        var f = new MemoFactory();
        var a = f.CreateEagerRelativeSignal(0);
        var b = f.CreateEagerRelativeSignal(0);
        using var firstIsWriting = new ManualResetEventSlim();
        using var proceed = new ManualResetEventSlim();
        var save = f.CreateAction<int>(async (value, _) =>
        {
            var first = Task.Run(() => a.Set(_ =>
            {
                firstIsWriting.Set();
                proceed.Wait();
                return value;
            }));
            firstIsWriting.Wait();
            var second = Task.Run(() => b.Set(_ => value));
            await Task.WhenAny(second, Task.Delay(100)); // time to be refused
            proceed.Set();
            await Task.WhenAll(first, second);
        });
        var draft = f.CreateSignal(0);
        var run = new TaskCompletionSource<ActionRun>(TaskCreationOptions.RunContinuationsAsynchronously);
        var r = f.BuildReaction().CreateReaction(draft, v =>
        {
            if (v > 0)
            {
                run.SetResult(save.Run(v));
            }
        });
        await TestHelpers.WaitForConvergenceAsync(() => !r.IsPendingSnapshot);

        await draft.Set(5);
        await (await run.Task).Completion;

        Assert.Equal((5, 5), (await a.Get(), await b.Get()));
        GC.KeepAlive(r);
    }

    [Fact]
    public void CreateAction_StrictMode_HoldsThePayloadToTheSendableBar()
    {
        var f = new MemoFactory(null, MemoFactoryOptions.StrictSendableChecks);

        // The payload is captured onto a detached body flow, so strict mode must reject a
        // mutable reference type exactly as it would for a signal of that type.
        Assert.Throws<InvalidOperationException>(
            () => f.CreateAction<List<int>>((p, ctx) => Task.CompletedTask));

        // The optimistic view publishes T across flows, even when the source is not a strict
        // MemoizR creation.
        Assert.Throws<InvalidOperationException>(
            () => f.CreateOptimistic<List<int>>(new ExternalListSource()));

        // Immutable payloads pass.
        _ = f.CreateAction<string>((p, ctx) => Task.CompletedTask);
    }

    private sealed class ExternalListSource : IStateGetR<List<int>>
    {
        public Task<List<int>> Get() => Task.FromResult(new List<int>());
    }

    [Fact(Timeout = 5000)]
    public async Task ActionRun_Settled_MeansTheUiReflectsTheFinalOutcome()
    {
        var f = new MemoFactory();
        var todos = f.CreateSignal(ImmutableList.Create("existing"));
        var optimistic = f.CreateOptimistic<ImmutableList<string>>(todos);

        ImmutableList<string> observed = ImmutableList<string>.Empty;
        var r = f.BuildReaction().CreateReaction(optimistic, list => Volatile.Write(ref observed, list));
        await TestHelpers.WaitForConvergenceAsync(() => Volatile.Read(ref observed).Count == 1);

        var addTodo = f.CreateAction<string>(async (todo, ctx) =>
        {
            await ctx.Apply(optimistic, list => list.Add($"{todo} (pending)"));
            await todos.Set((await todos.Get()).Add(todo));
        });

        var run = addTodo.Run("ship it");
        await run.Completion;
        await run.Settled;

        // The patch-drop is the run's LAST write, so settlement guarantees the reaction's
        // committed view reflects it: the confirmed item, no pending duplicate.
        Assert.Equal(new[] { "existing", "ship it" }, Volatile.Read(ref observed));
    }

    // The pattern that docs/diagnostics.md recommends for a write from a reaction.
    [Fact(Timeout = 10000)]
    public async Task ActionAwaitedByAReaction_WritesTheLatestValueLast()
    {
        var f = new MemoFactory();
        var source = f.CreateSignal(1);
        var copy = f.CreateSignal(0);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var copied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var setCopy = f.CreateAction<int>(async (value, _) =>
        {
            if (value == 1)
            {
                entered.TrySetResult();
                await release.Task;
            }

            await copy.Set(value);
            if (value == 2)
            {
                copied.TrySetResult();
            }
        });
        var r = f.BuildReaction().CreateAdvancedReaction(async () =>
        {
            var value = await source.Get();
            await setCopy.Run(value).Completion;
        });

        await entered.Task;
        var set = source.Set(2);
        release.SetResult();
        await set;
        await copied.Task;

        Assert.Equal(2, await copy.Get());
        GC.KeepAlive(r);
    }
}
