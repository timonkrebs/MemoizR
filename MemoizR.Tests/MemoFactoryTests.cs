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

    // If it has lost already, nobody needs what it reads.
    [Theory(Timeout = 10000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Race_WhoseLoserReadsANodeOfAnotherFactory_IsRefusedUntilItHasAWinner(bool hasAWinner)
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
            var value = hasAWinner ? 0 : await s.Get();
            isRunning.SetResult();
            await hasLost.Task;
            return value + await s.Get();
        });

        if (hasAWinner)
        {
            Assert.Equal(10, await race.Get());
        }
        else
        {
            await AssertRefused(race.Get);
        }
    }

    // Something can wait for what comes after the read, here another child, and through a map of its own at
    // that. An exception in the middle would leave it waiting for good, and the reader with it.
    [Theory(Timeout = 10000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Computation_ReadingANodeOfAnotherFactory_RunsToItsEnd(bool isRefusedInAMemoBefore)
    {
        var f = new MemoFactory();
        var s = new MemoFactory().CreateSignal(1);
        Func<Task<int>> read = isRefusedInAMemoBefore ? f.CreateMemoizR(async () => await s.Get()).Get : async () => await s.Get();
        var passedOn = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiting = f.CreateConcurrentMap(_ => passedOn.Task);
        Func<IStructuredResourceGroup, Task<int>>[] children =
        [
            async _ =>
            {
                passedOn.TrySetResult(await read());
                return 0;
            },
            async _ => (await waiting.Get()).Single()
        ];

        await AssertRefused(f.CreateConcurrentMapReduce(children).Get);
        await AssertRefused(f.CreateConcurrentMap(children).Get);
        await AssertRefused(f.CreateMemoizR(async () => (await Task.WhenAll(children.Select(x => x(null!)))).Sum()).Get);
    }

    // The value stays the same, so only the refusal tells the readers that something has changed.
    [Theory(Timeout = 10000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Computation_ReadingANodeOfAnotherFactoryLater_IsRefusedUntilAnInputChanges(bool isReadFromTheTop)
    {
        var f = new MemoFactory();
        var detailed = f.CreateSignal(false);
        var s = new MemoFactory().CreateSignal(0);
        var kinds = KindsOfNodes(f);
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

    private static Func<Func<Task<int>>, Func<Task<int>>>[] KindsOfNodes(MemoFactory f) =>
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

    [Fact(Timeout = 10000)]
    public async Task Computation_WithAnUntrackedReadThatIsRefused_IsRefusedAsWell()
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

        await detailed.Set(false);
        await own.Set(30);
        Assert.Equal(30, await top.Get());
    }

    // The last good value would never be replaced: the node that the failed run has read tells nobody.
    [Theory(Timeout = 10000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Computation_FailingAfterTheReadThatIsRefused_HasNoLastGoodValueAnyMore(bool isRefusedBefore)
    {
        var f = new MemoFactory();
        var (detailed, own) = (f.CreateSignal(false), f.CreateSignal(1));
        var s = new MemoFactory().CreateSignal(10);
        var failsAt = "";
        void FailAt(string place)
        {
            if (failsAt == place)
            {
                throw new TimeoutException();
            }
        }
        var m = f.CreateMemoizR(async () =>
        {
            FailAt("the beginning");
            var details = await own.Get() > 0 && await detailed.Get() ? await s.Get() : 0;
            FailAt("the end");
            return details;
        });
        await m.Get();
        await detailed.Set(true);
        if (isRefusedBefore)
        {
            await AssertRefused(m.Get);
        }

        foreach (var place in new[] { "the end", "the beginning" })
        {
            failsAt = place;
            await own.Set(await own.Get() + 1);
            await Assert.ThrowsAsync<TimeoutException>(m.Get);
            await AssertRefused(m.Get);
        }

        failsAt = "";
        await detailed.Set(false);
        Assert.Equal(0, await m.Get());
    }

    // Even if a computation catches the failure: what it does then depends on that node, too.
    [Fact(Timeout = 10000)]
    public async Task Computation_OverOneThatFailsAfterTheReadThatIsRefused_IsRefusedAsWell()
    {
        var f = new MemoFactory();
        var detailed = f.CreateSignal(false);
        var s = new MemoFactory().CreateSignal(10);
        Func<Func<Task<int>>, Func<Task<int>>>[] readers =
        [
            read => f.CreateMemoizR(read).Get,
            read => f.CreateMemoizR(f.CreateMemoizR(read).Get).Get,
            read => f.CreateMemoizR(async () => await detailed.Get() ? await read() : 0).Get,
            read => f.CreateMemoizR(async () =>
            {
                try
                {
                    return await read();
                }
                catch (Exception)
                {
                    return -1;
                }
            }).Get
        ];
        var nodes = KindsOfNodes(f).SelectMany(_ => readers, (kind, reader) => reader(kind(async () =>
            await detailed.Get() ? throw new TimeoutException($"{await s.Get()}") : 0))).ToArray();
        foreach (var get in nodes)
        {
            Assert.Equal(0, await get());
        }

        await detailed.Set(true);
        foreach (var get in nodes)
        {
            await Assert.ThrowsAnyAsync<Exception>(get);
            await AssertRefused(get);
        }

        await detailed.Set(false);
        foreach (var get in nodes)
        {
            Assert.Equal(0, await get());
        }
    }

    // It has read the last good value while that was still one, and no write has reached it since.
    [Fact(Timeout = 10000)]
    public async Task Computation_OverOneThatFailsAfterTheReadThatIsRefused_WhileItIsRunning_IsRefusedAsWell()
    {
        var f = new MemoFactory();
        var (own, s) = (f.CreateSignal(1), new MemoFactory().CreateSignal(10));
        var detailed = false;
        var race = f.CreateConcurrentRace<bool, int>(async () => 0, async (_, _) => detailed);
        var isPositive = f.CreateMemoizR(async () => await own.Get() > 0);
        var checksTheRace = f.CreateMemoizR(async () => await isPositive.Get() && await race.Get());
        var failing = f.CreateMemoizR(async () => await race.Get() ? throw new TimeoutException($"{await s.Get()}") : 0);
        var gate = new RecomputeGate();
        gate.Arm();
        var m = f.CreateMemoizR(async () =>
        {
            var value = await failing.Get();
            await gate.PauseIfArmedAsync();
            return value;
        });
        await checksTheRace.Get();
        var beforeIt = m.Get();
        await gate.ReadDone;

        detailed = true;
        await own.Set(2);
        await checksTheRace.Get();
        await Assert.ThrowsAsync<TimeoutException>(failing.Get);
        gate.Proceed();
        Assert.Equal(0, await beforeIt);
        await AssertRefused(m.Get);
    }

    // Each run of it cancels whatever else is running in the factory, so a Get must not start another one.
    [Fact(Timeout = 10000)]
    public async Task Map_FailingAfterTheReadThatIsRefused_DoesNotGoOnCancelingOthers()
    {
        var f = new MemoFactory();
        var detailed = f.CreateSignal(false);
        var s = new MemoFactory().CreateSignal(10);
        var failing = f.CreateConcurrentMap(async _ => await detailed.Get() ? throw new TimeoutException($"{await s.Get()}") : 0);
        await failing.Get();
        await detailed.Set(true);
        await Assert.ThrowsAnyAsync<Exception>(failing.Get);

        var gate = new RecomputeGate();
        gate.Arm();
        var other = f.CreateConcurrentMap(async group =>
        {
            await gate.PauseIfArmedAsync();
            group.Token.ThrowIfCancellationRequested();
            return 1;
        });
        var values = other.Get();
        await gate.ReadDone;
        await AssertRefused(failing.Get);
        gate.Proceed();
        Assert.Equal([1], await values);
    }

    // Whether a race is refused can differ from run to run, just like its result.
    [Fact(Timeout = 10000)]
    public async Task Memo_OverARaceThatIsNotRefusedTheNextTime_IsNotEither()
    {
        var f = new MemoFactory();
        var (own, s) = (f.CreateSignal(1), new MemoFactory().CreateSignal(0));
        var isRefused = true;
        var race = f.CreateConcurrentRace<int, int>(async () => 0, async (_, x) => isRefused ? await s.Get() : x);
        var isPositive = f.CreateMemoizR(async () => await own.Get() > 0);
        var m = f.CreateMemoizR(async () => await isPositive.Get() ? await race.Get() : -1);
        await AssertRefused(m.Get);

        isRefused = false;
        await own.Set(2);
        Assert.Equal(0, await m.Get());
    }

    [Fact(Timeout = 10000)]
    public async Task Memo_OverARaceThatFailsAfterSuchAReadTheNextTime_IsRefused()
    {
        var f = new MemoFactory();
        var (own, s) = (f.CreateSignal(1), new MemoFactory().CreateSignal(0));
        var fails = false;
        var race = f.CreateConcurrentRace<int, int>(async () => 0, async (_, x) =>
            fails ? throw new TimeoutException($"{await s.Get()}") : x);
        var isPositive = f.CreateMemoizR(async () => await own.Get() > 0);
        var m = f.CreateMemoizR(async () => await isPositive.Get() ? await race.Get() : -1);
        Assert.Equal(0, await m.Get());

        fails = true;
        await own.Set(2);
        await Assert.ThrowsAnyAsync<Exception>(m.Get);
        await AssertRefused(m.Get);
    }

    // The value is cached like any other, so this takes no longer than without the refusal.
    [Fact(Timeout = 10000)]
    public async Task Computation_ReadingANodeOfAnotherFactory_RunsOnce()
    {
        var f = new MemoFactory();
        var s = new MemoFactory().CreateSignal(1);
        var runs = 0;
        var top = Enumerable.Range(0, 30).Aggregate((Func<Task<int>>)(async () => await s.Get()), (read, _) =>
        {
            var (left, right) = (f.CreateMemoizR(read), f.CreateMemoizR(read));
            return f.CreateMemoizR(async () =>
            {
                Interlocked.Increment(ref runs);
                return await left.Get() + await right.Get() - 1;
            }).Get;
        });

        await AssertRefused(top);
        await AssertRefused(top);
        Assert.Equal(30, runs);
    }

    [Fact(Timeout = 10000)]
    public async Task Computation_ReadingANodeOfAnotherFactory_SaysWhere()
    {
        var f = new MemoFactory();
        var s = new MemoFactory().CreateSignal(1);
        var m = f.CreateMemoizR(ReadForeignSignal);
        var top = f.CreateMemoizR(async () => await m.Get());

        foreach (var get in new[] { top.Get, m.Get, top.Get })
        {
            Assert.Contains(nameof(ReadForeignSignal), (await Assert.ThrowsAsync<InvalidOperationException>(get)).StackTrace);
        }

        async Task<int> ReadForeignSignal() => await s.Get();
    }

    [Theory(Timeout = 10000)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Reaction_OnAMemoThatReadsANodeOfAnotherFactoryLater_PassesTheRefusalOn(bool hasAMemoInBetween, bool fails)
    {
        var f = new MemoFactory();
        var detailed = f.CreateSignal(false);
        var s = new MemoFactory().CreateSignal(10);
        var memo = f.CreateMemoizR(async () =>
        {
            var details = await detailed.Get() ? await s.Get() : 0;
            return fails && details > 0 ? throw new TimeoutException() : details;
        });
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

    [Theory(Timeout = 10000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NodeThatIsRefused_AndAReactionThatCatchesTheRefusal_ClaimNoStamp(bool isARace)
    {
        var f = new MemoFactory();
        var s = new MemoFactory().CreateSignal(10);
        var own = f.CreateSignal(1);
        IStampedGetR<int> node = isARace
            ? f.CreateConcurrentRace<int, int>(async () => await own.Get(), async (_, x) => x + await s.Get())
            : f.CreateMemoizR(async () => await own.Get() + await s.Get());
        await AssertRefused(node.Get);
        Assert.True(node.Evidence.Unverifiable);
        var hasCaught = false;
        var r = f.BuildReaction().CreateAdvancedReaction(async () =>
        {
            await own.Get();
            await AssertRefused(node.Get);
            hasCaught = true;
        });
        await TestHelpers.WaitForConvergenceAsync(() => !r.IsPendingSnapshot);

        Assert.True(hasCaught);
        Assert.True(r.Evidence.Unverifiable);
    }

    private static async Task AssertRefused(Func<Task> get)
    {
        var e = await Assert.ThrowsAnyAsync<Exception>(get);
        Assert.Contains("belongs to another MemoFactory", (e as AggregateException)?.InnerException?.Message ?? e.Message);
    }

    // Its view is a memo, so a Get would throw as well. But if only a reaction reads that, nobody hears of it.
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

    // There is no computation any more that could pass the refusal on.
    [Theory(Timeout = 10000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WorkThatAComputationHasStarted_IsRefusedAfterwards(bool beginsEarlier)
    {
        var f = new MemoFactory();
        var s = new MemoFactory().CreateSignal(1);
        var isOver = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slow = new RecomputeGate();
        slow.Arm();
        var memo = f.CreateMemoizR(async () =>
        {
            await slow.PauseIfArmedAsync();
            return await s.Get();
        });
        Task<int>? work = null;
        await f.CreateMemoizR(async () =>
        {
            work = Task.Run(async () =>
            {
                await (beginsEarlier ? Task.CompletedTask : isOver.Task);
                return await memo.Get();
            });
            await (beginsEarlier ? slow.ReadDone : Task.CompletedTask);
            return 0;
        }).Get();

        isOver.SetResult();
        await slow.ReadDone;
        slow.Proceed();
        await AssertRefused(() => work!);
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

    // The memo that was being computed there used to take what was read meanwhile for a source of its own.
    // Here that would be a cycle.
    [Theory(Timeout = 10000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReactionOrMemo_ReadingNodesOfAnotherFactoryInParallel_KeepsThemApart(bool isAMemo)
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
        async Task<int> ReadBoth()
        {
            var first = slow.Get();
            await gate.ReadDone;
            var second = await top.Get();
            gate.Proceed();
            seen = (await first, second);
            return 0;
        }
        var f = new MemoFactory();
        var r = isAMemo ? null : f.BuildReaction().CreateAdvancedReaction(ReadBoth);
        if (isAMemo)
        {
            await AssertRefused(f.CreateMemoizR(ReadBoth).Get);
        }
        await TestHelpers.WaitForConvergenceAsync(() => seen == (1, 100) && r?.IsPendingSnapshot != true);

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
