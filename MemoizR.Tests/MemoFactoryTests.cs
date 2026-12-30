using System.Runtime.CompilerServices;
using MemoizR.Reactive;
using xRetry.v3;

namespace MemoizR.Tests;

// Contracts of MemoFactory's context model: keyed factories share one Context (so their nodes
// form one graph), unkeyed factories are isolated (only a reaction can depend on nodes of another
// one), and the static keyed registry holds contexts weakly (no leak; CleanUpContexts prunes the dead
// entries).
public class MemoFactoryTests
{
    [Fact(Timeout = 10000)]
    public async Task KeyedFactories_ShareOneContext_AndTheirNodesInteract()
    {
        var key = $"shared-{Guid.NewGuid():N}";
        var f1 = new MemoFactory(key);
        var f2 = new MemoFactory(key);

        Assert.Same(f1.Context, f2.Context);

        // A cross-factory edge through the shared context behaves like a single graph.
        var v = f1.CreateSignal(1);
        var m = f2.CreateMemoizR(async () => await v.Get() * 2);

        Assert.Equal(2, await m.Get());
        await v.Set(5);
        Assert.Equal(10, await m.Get());
    }

    [Fact]
    public void UnkeyedFactories_GetIsolatedContexts()
    {
        var f1 = new MemoFactory();
        var f2 = new MemoFactory();
        var keyed = new MemoFactory($"iso-{Guid.NewGuid():N}");

        Assert.NotSame(f1.Context, f2.Context);
        Assert.NotSame(f1.Context, keyed.Context);
    }

    // A node looks for its reader in its own context, so it would never tell a computation of another
    // factory about a change. The computation used to keep its outdated value without a word.
    [Fact(Timeout = 10000)]
    public async Task Computation_ReadingANodeOfAnotherFactory_IsRefused()
    {
        var f = new MemoFactory();
        var other = new MemoFactory();
        var s = other.CreateSignal(1);
        Func<Task<int>>[] sources =
        [
            async () => await s.Get(),
            other.CreateMemoizR(async () => await s.Get()).Get,
            other.CreateConcurrentRace<int, int>(async () => await s.Get(), (_, v) => Task.FromResult(v)).Get,
            // Once a memo of its own has been computed, the reader is the outer computation again.
            async () => await f.CreateMemoizR(async () => 0).Get() + await s.Get()
        ];

        foreach (var read in sources)
        {
            Assert.Equal(1, await read());
            await AssertRefused(f.CreateMemoizR(read).Get);
            await AssertRefused(f.CreateConcurrentMap(_ => read()).Get);
            await AssertRefused(f.CreateConcurrentMapReduce(_ => read()).Get);
            await AssertRefused(f.CreateConcurrentRace<int, int>(read, (_, v) => Task.FromResult(v)).Get);
        }

        static async Task AssertRefused(Func<Task> get)
        {
            var e = await Record.ExceptionAsync(get);
            Assert.Contains("belongs to another MemoFactory", e is AggregateException ? e.InnerException!.Message : e?.Message);
        }
    }

    // Its view is a memo and would refuse, too. But if only a reaction reads that, nobody hears of it.
    [Fact]
    public void OptimisticState_OverANodeOfAnotherFactory_IsRefused()
    {
        var f = new MemoFactory();
        var other = new MemoFactory();
        var s = other.CreateSignal(1);
        IStateGetR<int>[] sources = [s, other.CreateMemoizR(async () => await s.Get()), other.CreateOptimistic<int>(s)];

        Assert.All(sources, source =>
        {
            var e = Assert.Throws<InvalidOperationException>(() => f.CreateOptimistic(source));
            Assert.Contains("belongs to another MemoFactory", e.Message);
        });
    }

    [Fact(Timeout = 10000)]
    public async Task Computation_CanReadANodeOfAnotherFactoryUntracked()
    {
        var f = new MemoFactory();
        var s = new MemoFactory().CreateSignal(1);
        var own = f.CreateSignal(10);
        var m = f.CreateMemoizR(async () => await own.Get() + await f.Untrack(async () => await s.Get()));
        Assert.Equal(11, await m.Get());

        await s.Set(2);
        Assert.Equal(11, await m.Get());
        await own.Set(20);
        Assert.Equal(22, await m.Get());
    }

    // The memo is capturing on the same flow meanwhile, but it is not the one that reads.
    [Fact(Timeout = 10000)]
    public async Task Computation_CanReadANodeOfAnotherFactoryUntracked_WhileAMemoIsComputedThere()
    {
        var f = new MemoFactory();
        var s = new MemoFactory().CreateSignal(1);
        var slow = new RecomputeGate();
        slow.Arm();
        var own = f.CreateMemoizR(async () =>
        {
            await slow.PauseIfArmedAsync();
            return 10;
        });
        var m = f.CreateMemoizR(async () => await f.Untrack(async () =>
        {
            var first = own.Get();
            await slow.ReadDone;
            var second = s.Get();
            slow.Proceed();
            return await first + await second;
        }));

        Assert.Equal(11, await m.Get());
    }

    // A computation has started some work that goes on after it. While that work reads a memo of its own
    // factory, something is capturing on the scope it has inherited, but nothing depends on its reads.
    // That holds even if it had begun with the memo while the computation was still running.
    [Theory(Timeout = 10000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WorkThatAComputationHasStarted_CanReadANodeOfAnotherFactoryAfterwards(bool beginsEarlier)
    {
        var f = new MemoFactory();
        var s = f.CreateSignal(1);
        var foreign = new MemoFactory().CreateSignal(10);
        var isOver = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (begin, slow) = (new RecomputeGate(), new RecomputeGate());
        begin.Arm();
        slow.Arm();
        var source = f.CreateMemoizR(async () =>
        {
            await slow.PauseIfArmedAsync();
            return await s.Get();
        });
        var own = f.CreateMemoizR(async () =>
        {
            await begin.PauseIfArmedAsync();
            return await source.Get();
        });
        Task<int>? work = null;
        var m = f.CreateMemoizR(async () =>
        {
            work = Task.Run(async () =>
            {
                await (beginsEarlier ? Task.CompletedTask : isOver.Task);
                var first = own.Get();
                await isOver.Task;
                begin.Proceed();
                await slow.ReadDone;
                var value = await foreign.Get();
                slow.Proceed();
                return value + await first;
            });
            await (beginsEarlier ? begin.ReadDone : Task.CompletedTask);
            return await s.Get();
        });
        await m.Get();

        isOver.SetResult();
        Assert.Equal(11, await work!);
    }

    // A reaction names its sources, so it can register with them wherever they belong.
    [Fact(Timeout = 10000)]
    public async Task Reaction_OnNodesOfAnotherFactory_FollowsThem()
    {
        var f = new MemoFactory();
        var other = new MemoFactory();
        var s = other.CreateSignal(1);
        var m = other.CreateMemoizR(async () => await s.Get() * 10);
        var own = f.CreateSignal(0);
        int fromSignal = 0, fromMemo = 0;
        var fromBoth = (Own: -1, Other: -1);
        var r1 = f.BuildReaction().CreateReaction(s, v => fromSignal = v);
        var r2 = f.BuildReaction().CreateReaction(m, v => fromMemo = v);
        var r3 = f.BuildReaction().CreateReaction(own, m, (x, y) => fromBoth = (x, y));
        await TestHelpers.WaitForConvergenceAsync(() => fromSignal == 1 && fromMemo == 10 && fromBoth == (0, 10));

        await s.Set(2);
        await TestHelpers.WaitForConvergenceAsync(() => fromSignal == 2 && fromMemo == 20 && fromBoth == (0, 20));
        Assert.Equal((2, 20, (0, 20)), (fromSignal, fromMemo, fromBoth));

        await own.Set(1);
        await TestHelpers.WaitForConvergenceAsync(() => fromBoth == (1, 20));
        Assert.Equal((1, 20), fromBoth);
        GC.KeepAlive((r1, r2, r3));
    }

    [RetryFact(3, 200)]
    public async Task AsyncEnumerable_OverANodeOfAnotherFactory_FollowsIt()
    {
        var s = new MemoFactory().CreateSignal(1);
        await using var values = new MemoFactory().BuildReaction().CreateAsyncEnumerableExperimental(s)
            .GetAsyncEnumerator(TestContext.Current.CancellationToken);
        await Task.Delay(100, TestContext.Current.CancellationToken); // it drops the initial value: nobody is waiting for it yet

        var next = values.MoveNextAsync().AsTask();
        await s.Set(2);

        Assert.True(await next.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        Assert.Equal(2, values.Current);
    }

    // What the body reads on its own is a snapshot, as it is in an action. Refusing it would silence
    // the reaction, because only Resume and Transition.Settled pass its exceptions on.
    [Fact(Timeout = 10000)]
    public async Task Reaction_WhoseBodyReadsANodeOfAnotherFactory_StillRuns()
    {
        var f = new MemoFactory();
        var s = new MemoFactory().CreateSignal(1);
        var own = f.CreateSignal(10);
        var seen = (Own: 0, Other: 0);
        var r = f.BuildReaction().CreateAdvancedReaction(async () => seen = (await own.Get(), await s.Get()));
        await TestHelpers.WaitForConvergenceAsync(() => seen == (10, 1));

        await s.Set(2);
        await own.Set(20);
        await TestHelpers.WaitForConvergenceAsync(() => seen == (20, 2));
        Assert.Equal((20, 2), seen);
        GC.KeepAlive(r);
    }

    // Meanwhile the memo is capturing on the scope of the reaction, but it is not the one that reads.
    [Fact(Timeout = 10000)]
    public async Task Reaction_WhoseBodyReadsANodeOfAnotherFactory_WhileAMemoIsComputed_StillRuns()
    {
        var f = new MemoFactory();
        var s = new MemoFactory().CreateSignal(1);
        var slow = new RecomputeGate();
        slow.Arm();
        var own = f.CreateMemoizR(async () =>
        {
            await slow.PauseIfArmedAsync();
            return 10;
        });
        var seen = (Own: 0, Other: 0);
        var r = f.BuildReaction().CreateAdvancedReaction(async () =>
        {
            var first = own.Get();
            await slow.ReadDone;
            var second = s.Get();
            slow.Proceed();
            seen = (await first, await second);
        });

        await TestHelpers.WaitForConvergenceAsync(() => seen == (10, 1));
        Assert.Equal((10, 1), seen);
        GC.KeepAlive(r);
    }

    // A write holds the lock of its context while it marks the graph. If it needed the one of the
    // reaction as well, two of these writes would wait for each other.
    [Fact(Timeout = 10000)]
    public async Task Reactions_OnEachOthersFactory_DoNotBlockTheWrites()
    {
        var (f1, f2) = (new MemoFactory(), new MemoFactory());
        var (s1, s2) = (f1.CreateSignal(0), f2.CreateSignal(0));
        var (gate1, gate2) = (new CascadeGate(), new CascadeGate());
        s1.AddObserver(gate1);
        s2.AddObserver(gate2);
        int seen1 = -1, seen2 = -1;
        var r1 = f1.BuildReaction().CreateReaction(s2, v => Volatile.Write(ref seen2, v));
        var r2 = f2.BuildReaction().CreateReaction(s1, v => Volatile.Write(ref seen1, v));
        await TestHelpers.WaitForConvergenceAsync(() => Volatile.Read(ref seen1) == 0 && Volatile.Read(ref seen2) == 0);

        gate1.Arm();
        gate2.Arm();
        var writes = Task.WhenAll(
            Task.Run(() => s1.Set(1), TestContext.Current.CancellationToken),
            Task.Run(() => s2.Set(1), TestContext.Current.CancellationToken));
        await Task.WhenAll(gate1.Reached, gate2.Reached);
        gate1.Proceed();
        gate2.Proceed();
        await writes;

        await TestHelpers.WaitForConvergenceAsync(() => Volatile.Read(ref seen1) == 1 && Volatile.Read(ref seen2) == 1);
        Assert.Equal((1, 1), (Volatile.Read(ref seen1), Volatile.Read(ref seen2)));
        GC.KeepAlive((r1, r2));
    }

    // The keyed registry must hold contexts weakly: dropping every factory for a key must make
    // the context collectable (no static leak), and CleanUpContexts prunes without throwing.
    // Depends on the GC actually collecting, so retried like the other GC-dependent tests.
    [RetryFact(3, 200)]
    public void KeyedRegistry_HoldsContextsWeakly_NoLeak()
    {
        var weakContext = CreateAndDropKeyedFactory($"dead-{Guid.NewGuid():N}");

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        Assert.False(weakContext.TryGetTarget(out _),
            "the static keyed registry kept the Context alive after every factory was dropped");

        MemoFactory.CleanUpContexts(); // prunes the dead entry without throwing
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference<Context> CreateAndDropKeyedFactory(string key)
    {
        var factory = new MemoFactory(key);
        return new WeakReference<Context>(factory.Context);
    }
}
