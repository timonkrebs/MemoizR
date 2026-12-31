using System.Runtime.CompilerServices;
using MemoizR.Reactive;
using MemoizR.StructuredConcurrency;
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
    }

    // While a memo is publishing its value, nothing is capturing on the scope of the computation that reads
    // it. Every now and then, a read next to that got through, and its value stayed outdated for good.
    [Theory(Timeout = 10000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Computation_ReadingANodeOfAnotherFactory_WhileAMemoPublishesItsValue_IsRefused(bool isInUntrackOfThat)
    {
        var (f, other) = (new MemoFactory(), new MemoFactory());
        var (s, isInParallel) = (f.CreateSignal(1), f.CreateSignal(false));
        var foreign = other.CreateSignal(10);
        var comparison = new RecomputeGate();
        var published = f.CreateMemoizR(async () =>
        {
            await s.Get();
            return new SlowToCompare(comparison);
        });
        var m = f.CreateMemoizR(async () =>
        {
            if (!await isInParallel.Get())
            {
                await published.Get();
                return 0;
            }
            var publishing = Task.Run(() => published.Get());
            await comparison.ReadDone;
            try
            {
                return await (isInUntrackOfThat ? other.Untrack(foreign.Get) : foreign.Get());
            }
            finally
            {
                comparison.Proceed();
                await publishing;
            }
        });
        Assert.Equal(0, await m.Get());

        comparison.Arm();
        await s.Set(2);
        await isInParallel.Set(true);
        await AssertRefused(m.Get);
    }

    [Sendable]
    private sealed class SlowToCompare(RecomputeGate comparison)
    {
        public override bool Equals(object? obj)
        {
            comparison.PauseIfArmedAsync().Wait();
            return true;
        }

        public override int GetHashCode() => 0;
    }

    // It has lost already, so nobody needs what it reads.
    [Fact(Timeout = 10000)]
    public async Task Race_WhoseLoserReadsANodeOfAnotherFactory_KeepsItsWinner()
    {
        var f = new MemoFactory();
        var s = new MemoFactory().CreateSignal(1);
        var isRunning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hasLost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var race = f.CreateConcurrentRace<int, int>(async () => 0, async (_, _) =>
        {
            await isRunning.Task;
            return 10;
        }, async (group, _) =>
        {
            using var registration = group.Token.Register(hasLost.SetResult);
            isRunning.SetResult();
            await hasLost.Task;
            return await s.Get();
        });

        Assert.Equal(10, await race.Get());
    }

    // The other child would wait for good, and the read with it.
    [Theory(Timeout = 10000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Map_WhoseChildReadsANodeOfAnotherFactory_StopsItsOtherChildrenAndNothingElse(bool isReduction)
    {
        var f = new MemoFactory();
        var s = new MemoFactory().CreateSignal(1);
        var gate = new RecomputeGate();
        gate.Arm();
        var healthy = f.CreateConcurrentMap(async group =>
        {
            await gate.PauseIfArmedAsync();
            group.Token.ThrowIfCancellationRequested();
            return 2;
        });
        Func<IStructuredResourceGroup, Task<int>>[] children =
        [
            async _ => await s.Get(),
            async group =>
            {
                await Task.Delay(Timeout.Infinite, group.Token);
                return 0;
            }
        ];

        var computing = healthy.Get();
        await gate.ReadDone;
        await AssertRefused(isReduction ? f.CreateConcurrentMapReduce(children).Get : f.CreateConcurrentMap(children).Get);
        gate.Proceed();

        Assert.Equal([2], await computing);
    }

    // After any other error, a node that has a last good value goes on serving it. Only its first reader
    // hears of the error, or nobody if that is a memo. This time, the value would stay outdated for good.
    [Theory(Timeout = 10000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Computation_ReadingANodeOfAnotherFactoryLater_IsRefusedUntilAnInputChanges(bool isReadFromTheTop)
    {
        var f = new MemoFactory();
        var detailed = f.CreateSignal(false);
        var s = new MemoFactory().CreateSignal(10);
        Func<Func<Task<int>>, Func<Task<int>>>[] kinds =
        [
            read => f.CreateMemoizR(read).Get,
            read =>
            {
                var map = f.CreateConcurrentMap(_ => read());
                return async () => (await map.Get()).Single();
            },
            read => f.CreateConcurrentMapReduce(_ => read()).Get,
            // The other branch goes on until it is stopped.
            read => f.CreateConcurrentRace<int, int>(async () => 0, (_, _) => read(), async (group, _) =>
            {
                await Task.Delay(Timeout.Infinite, group.Token);
                return 0;
            }).Get
        ];
        // Each kind over each, and two memos on top.
        var nodes = kinds.SelectMany(_ => kinds, (lower, upper) =>
        {
            var first = lower(async () => await detailed.Get() ? await s.Get() : 0);
            var second = upper(first);
            var third = kinds[0](second);
            return new[] { first, second, third, kinds[0](third) };
        }).SelectMany(x => x).ToArray();
        if (isReadFromTheTop)
        {
            Array.Reverse(nodes);
        }
        await AssertAllServe(0);

        await detailed.Set(true);
        foreach (var get in nodes.Concat(nodes))
        {
            await AssertRefused(get);
        }

        await detailed.Set(false);
        await AssertAllServe(0);

        async Task AssertAllServe(int expected)
        {
            foreach (var get in nodes)
            {
                Assert.Equal(expected, await get());
            }
        }
    }

    // Nothing tells the computation when that read is no longer refused.
    [Fact(Timeout = 10000)]
    public async Task Computation_WithAnUntrackedReadThatIsRefused_RecoversAlongWithIt()
    {
        var f = new MemoFactory();
        var (detailed, own) = (f.CreateSignal(false), f.CreateSignal(10));
        var s = new MemoFactory().CreateSignal(1);
        var inner = f.CreateMemoizR(async () => await detailed.Get() ? await s.Get() : 0);
        var m = f.CreateMemoizR(async () => await own.Get() + await f.Untrack(inner.Get));
        var top = f.CreateMemoizR(async () => await m.Get());
        Assert.Equal(10, await top.Get());

        await detailed.Set(true);
        await own.Set(20);
        await AssertRefused(top.Get);
        await AssertRefused(top.Get);

        await detailed.Set(false);
        Assert.Equal(20, await top.Get());
    }

    // The value from before the refusal must not come back with the next error of another kind.
    [Fact(Timeout = 10000)]
    public async Task Computation_FailingOnceBeforeTheReadThatIsRefused_IsRefusedAgain()
    {
        var f = new MemoFactory();
        var detailed = f.CreateSignal(false);
        var s = new MemoFactory().CreateSignal(10);
        var isOffline = false;
        var m = f.CreateMemoizR(async () =>
        {
            var isDetailed = await detailed.Get();
            if (isOffline)
            {
                throw new TimeoutException();
            }
            return isDetailed ? await s.Get() : 0;
        });
        await m.Get();
        await detailed.Set(true);
        await AssertRefused(m.Get);

        isOffline = true;
        await Assert.ThrowsAsync<TimeoutException>(m.Get);
        isOffline = false;
        await AssertRefused(m.Get);
    }

    [Fact(Timeout = 10000)]
    public async Task Computation_WrappingTheRefusalInAnErrorOfItsOwn_IsRefusedUntilAnInputChanges()
    {
        var f = new MemoFactory();
        var detailed = f.CreateSignal(false);
        var s = new MemoFactory().CreateSignal(10);
        var m = f.CreateMemoizR(async () =>
        {
            try
            {
                return await detailed.Get() ? await s.Get() : 0;
            }
            catch (Exception e)
            {
                throw new FormatException("wrapped", e);
            }
        });
        await m.Get();

        await detailed.Set(true);
        await Assert.ThrowsAsync<FormatException>(m.Get);
        await Assert.ThrowsAsync<FormatException>(m.Get);
        await detailed.Set(false);
        Assert.Equal(0, await m.Get());

        // A map collects the errors of its children, and that one need not be the first.
        Assert.True(ForeignNodeException.IsBehind(new AggregateException(new FormatException(), new ForeignNodeException(""))));
    }

    [Theory(Timeout = 10000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reaction_OnAMemoThatReadsANodeOfAnotherFactoryLater_PassesTheRefusalOn(bool hasAMemoInBetween)
    {
        var f = new MemoFactory();
        var detailed = f.CreateSignal(false);
        var s = new MemoFactory().CreateSignal(10);
        var memo = f.CreateMemoizR(async () => await detailed.Get() ? await s.Get() : 0);
        var shown = -1;
        var r = f.BuildReaction().CreateReaction(
            hasAMemoInBetween ? f.CreateMemoizR(async () => await memo.Get()) : memo,
            v => Volatile.Write(ref shown, v));
        await TestHelpers.WaitForConvergenceAsync(() => Volatile.Read(ref shown) == 0 && !r.IsPendingSnapshot);

        var transition = f.BeginTransition();
        await detailed.Set(true);
        transition.Dispose();
        await AssertRefused(() => transition.Settled);
        r.Pause();
        await AssertRefused(r.Resume);

        await detailed.Set(false);
        await r.Resume();
        Assert.Equal(0, await memo.Get());
    }

    private static async Task AssertRefused(Func<Task> get)
    {
        var e = await Record.ExceptionAsync(get);
        Assert.Contains("belongs to another MemoFactory", (e as AggregateException)?.Flatten().InnerException?.Message ?? e?.Message);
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

    // A memo that is computed there meanwhile does not change that.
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

    // A computation has started some work that goes on after it. Nothing depends on what that reads. That
    // holds even if the work has begun with a memo (own) while the computation was still running, and what
    // this memo reads (source) is being computed on the scope of the work.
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
    // the reaction, because only Resume and Transition.Settled pass its exceptions on. What it reads
    // afterwards has to stay tracked: those snapshots are taken without a scope.
    [Fact(Timeout = 10000)]
    public async Task Reaction_WhoseBodyReadsNodesOfAnotherFactory_StillRuns()
    {
        var f = new MemoFactory();
        var other = new MemoFactory();
        var s = other.CreateSignal(1);
        var m = other.CreateMemoizR(async () => await s.Get() * 10);
        var race = other.CreateConcurrentRace(async () => 100, async (_, factor) => await s.Get() * factor);
        var own = f.CreateSignal(10);
        var seen = (Other: 0, Own: 0);
        var r = f.BuildReaction().CreateAdvancedReaction(async () =>
            seen = (await s.Get() + await m.Get() + (await race.GetWithEvidence()).Value, await own.Get()));
        await TestHelpers.WaitForConvergenceAsync(() => seen == (111, 10));

        await s.Set(2);
        await own.Set(20);
        await TestHelpers.WaitForConvergenceAsync(() => seen == (222, 20));
        Assert.Equal((222, 20), seen);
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

    // The read is only a snapshot, but it is a part of the update.
    [Fact(Timeout = 10000)]
    public async Task Reaction_WhoseBodyReadsAMemoOfAnotherFactory_DoesNotAllowItAWrite()
    {
        var f = new MemoFactory();
        var s = f.CreateSignal(1);
        Exception? thrown = null;
        var isIsolated = false;
        var m = new MemoFactory().CreateMemoizR(async () =>
        {
            isIsolated = f.Context.IsEvaluationIsolated;
            thrown = await Record.ExceptionAsync(() => s.Set(2));
            return 0;
        });
        var hasRun = false;
        var r = f.BuildReaction().CreateAdvancedReaction(async () =>
        {
            await m.Get();
            hasRun = true;
        });

        await TestHelpers.WaitForConvergenceAsync(() => hasRun);
        Assert.IsType<InvalidOperationException>(thrown);
        Assert.True(isIsolated);
        Assert.Equal(1, await s.Get());
        GC.KeepAlive(r);
    }

    // The memo that it was computing used to take what the reaction read meanwhile for a source of its own.
    // Here that would be a cycle.
    [Fact(Timeout = 10000)]
    public async Task Reaction_WhoseBodyReadsNodesOfAnotherFactoryInParallel_KeepsThemApart()
    {
        var other = new MemoFactory();
        var (s, detailed) = (other.CreateSignal(1), other.CreateSignal(false));
        var gate = new RecomputeGate();
        gate.Arm();
        var slow = other.CreateMemoizR(async () =>
        {
            await gate.PauseIfArmedAsync();
            return await s.Get();
        });
        var top = other.CreateMemoizR(async () => await detailed.Get() ? await slow.Get() + 100 : 100);
        var seen = (Slow: 0, Top: 0);
        var r = new MemoFactory().BuildReaction().CreateAdvancedReaction(async () =>
        {
            var first = slow.Get();
            await gate.ReadDone;
            var second = await top.Get();
            gate.Proceed();
            seen = (await first, second);
        });
        await TestHelpers.WaitForConvergenceAsync(() => seen == (1, 100) && !r.IsPendingSnapshot);

        await detailed.Set(true);
        Assert.Equal(101, await top.Get());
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
