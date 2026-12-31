using System.Runtime.CompilerServices;
using xRetry.v3;

namespace MemoizR.Tests;

// Contracts of the per-flow scope machinery (Context.GetOrCreateScope / ReactionScope /
// CreateNewScopeIfNeeded / CleanScope / PruneDeadScopes): scope identity within a flow,
// throwaway scopes for unpinned flows, resurrection of a collected scope under a still-pinned
// key, and boundedness of the registry. The whole locking design hangs off scope identity, so
// these pin it directly rather than through graph behavior.
public class ContextScopeTests
{
    [Fact]
    public void GetOrCreateScope_IsStableWithinAFlow_AndAgreesWithTheGetter()
    {
        var ctx = new Context();

        var first = ctx.GetOrCreateScope();   // pins this flow
        var second = ctx.GetOrCreateScope();
        var viaGetter = ctx.ReactionScope;

        Assert.Same(first, second);
        Assert.Same(first, viaGetter);
    }

    [Fact]
    public void UnpinnedFlow_GetsThrowawayScopes_WithoutRegisteringThem()
    {
        var ctx = new Context();

        // No pin on this flow: every getter access hands out a fresh throwaway scope and must
        // NOT grow the registry (registering them was an unbounded leak -- the entries could
        // never be looked up again).
        var s1 = ctx.ReactionScope;
        var s2 = ctx.ReactionScope;

        Assert.NotSame(s1, s2);
        Assert.Equal(0, ctx.RegisteredScopeCount);
    }

    // A pinned flow whose scope got collected (nothing strongly referenced it) must get a fresh
    // scope resurrected under the same key -- and that fresh scope must then be stable. This is
    // the substrate the CleanScope bug class lived on, so it gets a direct pin.
    [RetryFact(3, 200)]
    public void CollectedScope_IsResurrectedFresh_UnderTheSamePinnedKey()
    {
        var ctx = new Context();

        var weakScope = PinAndDropScope(ctx);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        Assert.False(weakScope.TryGetTarget(out _), "the unreferenced scope should have been collected");

        var resurrected = ctx.ReactionScope;
        Assert.NotNull(resurrected);
        Assert.Same(resurrected, ctx.ReactionScope); // stable again once resurrected
        GC.KeepAlive(resurrected);
    }

    // Synchronous and non-inlined: the AsyncLocal pin must propagate to the caller (a sync
    // callee shares the caller's execution context) while the scope itself stays unreferenced.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference<ReactionScope> PinAndDropScope(Context ctx)
    {
        return new WeakReference<ReactionScope>(ctx.GetOrCreateScope());
    }

    [Fact]
    public void CleanScope_ThenReuseOnTheSameFlow_ResurrectsCleanly()
    {
        var ctx = new Context();

        Assert.True(ctx.CreateNewScopeIfNeeded());
        var original = ctx.ReactionScope;
        ctx.CleanScope();

        // The flow's key is still pinned but the entry is gone: accesses must mint a fresh,
        // stable scope rather than crash or return null.
        var reused = ctx.ReactionScope;
        Assert.NotNull(reused);
        Assert.NotSame(original, reused);
        Assert.Same(reused, ctx.GetOrCreateScope());
    }

    // An async lambda in CreateReaction goes on after the update, from its first await on. Everything that
    // it read then used to share the scope of the update. So if it computed two memos in parallel, one took
    // the other for a source, which would be a cycle here. And a Set threw until both were done.
    [Theory(Timeout = 10000)]
    [InlineData("memo", false)]
    [InlineData("map", false)]
    [InlineData("reduction", false)]
    [InlineData("race", false)]
    [InlineData("reaction", false)]
    [InlineData("reaction", true)]
    public async Task WorkLeftBehindByAComputation_DoesNotReadOnItsScope(string kind, bool readsAnotherFactory)
    {
        var f = new MemoFactory();
        var other = readsAnotherFactory ? new MemoFactory() : f;
        var (s, detailed) = (other.CreateSignal(1), other.CreateSignal(false));
        var gate = new RecomputeGate();
        gate.Arm();
        var slow = other.CreateMemoizR(async () =>
        {
            await gate.PauseIfArmedAsync();
            return await s.Get();
        });
        var top = other.CreateMemoizR(async () => await detailed.Get() ? await slow.Get() + 100 : 100);
        var written = other.CreateSignal(1);
        var isOver = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var work = Task.FromResult(0);
        Task computing = kind switch
        {
            "memo" => f.CreateMemoizR(Compute).Get(),
            "map" => f.CreateConcurrentMap(_ => Compute()).Get(),
            "reduction" => f.CreateConcurrentMapReduce(_ => Compute()).Get(),
            "race" => f.CreateConcurrentRace<int, int>(async () => 0, (_, _) => Compute()).Get(),
            _ => React()
        };
        await computing;

        isOver.SetResult();
        Assert.Equal(101, await work);
        Assert.Equal(2, await written.Get());
        await detailed.Set(true);
        Assert.Equal(101, await top.Get());

        Task<int> Compute()
        {
            work = Work();
            return Task.FromResult(0);
        }

        async Task React()
        {
            var r = f.BuildReaction().CreateReaction(f.CreateSignal(0), _ => work = Work());
            await TestHelpers.WaitForConvergenceAsync(() => !r.IsPendingSnapshot);
            GC.KeepAlive(r);
        }

        async Task<int> Work()
        {
            await isOver.Task;
            var first = slow.Get();
            await gate.ReadDone;
            var second = await top.Get();
            await written.Set(2);
            gate.Proceed();
            return second + await first;
        }
    }

    // On the thread of a user interface, the work nearly always goes on before the update has ended.
    [Theory(Timeout = 20000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WorkLeftBehindByAnAction_DoesNotReadOnTheScopeOfTheUpdate(bool actionThrows)
    {
        using var executor = new DedicatedThreadExecutor();
        for (var i = 0; i < 30; i++)
        {
            var f = new MemoFactory();
            var s = f.CreateSignal(1);
            var m = f.CreateMemoizR(async () =>
            {
                await Task.Delay(1);
                return await s.Get();
            });
            var work = new TaskCompletionSource<Task<int>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var r = f.BuildReaction().AddExecutor(executor).CreateReaction(f.CreateSignal(0), _ =>
            {
                work.SetResult(Work());
                if (actionThrows)
                {
                    throw new InvalidOperationException("boom");
                }
            });
            Assert.Equal(1, await await work.Task);

            await s.Set(2);
            Assert.Equal(2, await m.Get());
            GC.KeepAlive(r);

            async Task<int> Work()
            {
                await Task.Yield();
                return await m.Get();
            }
        }
    }

    // What the action reads before it returns counts for the reaction.
    [Fact(Timeout = 10000)]
    public async Task Reaction_FollowsWhatItsActionReads()
    {
        var f = new MemoFactory();
        var s = f.CreateSignal(1);
        var shown = 0;
        var r = f.BuildReaction().CreateReaction(f.CreateSignal(0), async _ => Volatile.Write(ref shown, await s.Get()));
        await TestHelpers.WaitForConvergenceAsync(() => !r.IsPendingSnapshot);
        Assert.Equal(1, shown);

        await s.Set(2);
        await TestHelpers.WaitForConvergenceAsync(() => Volatile.Read(ref shown) == 2);
        Assert.Equal(2, shown);
        GC.KeepAlive(r);
    }

    // An inner computation has left the work behind, and the outer one is still running. A memo that the work
    // computed took what the outer one read meanwhile for a source of its own, and the outer one kept its
    // value for good.
    [Fact(Timeout = 10000)]
    public async Task WorkLeftBehindByAnInnerComputation_DoesNotTakeTheReadsOfTheOuterOne()
    {
        var f = new MemoFactory();
        var s = f.CreateSignal(1);
        var gate = new RecomputeGate();
        gate.Arm();
        var slow = f.CreateMemoizR(async () =>
        {
            await gate.PauseIfArmedAsync();
            return 0;
        });
        var isOver = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var work = Task.CompletedTask;
        var inner = f.CreateMemoizR(async () =>
        {
            work = Work();
            return 0;
        });
        var outer = f.CreateMemoizR(async () =>
        {
            await inner.Get();
            isOver.TrySetResult();
            await gate.ReadDone;
            var value = await s.Get();
            if (!work.IsCompleted)
            {
                gate.Proceed();
                await work;
            }
            return value;
        });
        Assert.Equal(1, await outer.Get());

        await s.Set(2);
        Assert.Equal(2, await outer.Get());

        async Task Work()
        {
            await isOver.Task;
            await slow.Get();
        }
    }

    // The PRODUCTION path version of the boundedness test: no explicit PruneDeadScopes call --
    // the amortized sweep built into scope registration itself must clear the dead entries.
    // The trigger fires once the registrations since the last sweep reach max(64, tableSize/2),
    // so with 200 dead entries it is guaranteed to fire within ~263 further registrations
    // (since >= (200 + since)/2 once since >= 200). Without the sweep the registry would hold
    // ~500 entries at the end; with it, only the post-GC registrations survive.
    [RetryFact(3, 200)]
    public async Task ScopeRegistry_StaysBounded_ViaAmortizedRegistrationSweep()
    {
        var ctx = new Context();

        for (var i = 0; i < 200; i++)
        {
            await Task.Run(() => ctx.GetOrCreateScope());
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        // Drive ONLY the production path: registrations must trigger the sweep on their own.
        for (var i = 0; i < 300; i++)
        {
            await Task.Run(() => ctx.GetOrCreateScope());
        }

        Assert.True(ctx.RegisteredScopeCount <= 350,
            $"scope registry held {ctx.RegisteredScopeCount} entries; the amortized registration sweep never cleared the 200 dead flows");
    }

    // The registry holds scopes weakly, but the ENTRIES are pruned on each new registration:
    // many short-lived flows must not grow it without bound.
    [RetryFact(3, 200)]
    public async Task ScopeRegistry_StaysBounded_AcrossManyDeadFlows()
    {
        var ctx = new Context();

        for (var i = 0; i < 30; i++)
        {
            await Task.Run(() => ctx.GetOrCreateScope());
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        // The next registration sweeps the dead entries.
        await Task.Run(() => ctx.GetOrCreateScope());

        Assert.True(ctx.RegisteredScopeCount <= 3,
            $"scope registry grew to {ctx.RegisteredScopeCount} entries; dead flows are not being pruned");
    }

    // A flow that another context has pinned gets a scope here as well. A context that meets no others
    // (a store that the reactions of other factories observe) has to drop the dead ones, too.
    [RetryFact(3, 200)]
    public async Task ScopeRegistry_StaysBounded_AcrossDeadFlowsOfAnotherContext()
    {
        var ctx = new Context();
        var other = new Context();

        for (var i = 0; i < 30; i++)
        {
            await Task.Run(ReadOnAFlowOfTheOther);
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        await Task.Run(ReadOnAFlowOfTheOther);

        Assert.True(ctx.RegisteredScopeCount <= 3,
            $"scope registry grew to {ctx.RegisteredScopeCount} entries; dead flows of another context are not being pruned");

        void ReadOnAFlowOfTheOther()
        {
            other.ForceNewScope();
            _ = ctx.ReactionScope;
            other.CleanScope();
        }
    }
}
