namespace MemoizR.Tests;

public class UntrackTests
{
    [Fact]
    public async Task TestUntrack()
    {
        var f = new MemoFactory();
        var v1 = f.CreateSignal(1);
        var invocationCount = 0;
        var m1 = f.CreateMemoizR(async () =>
        {
            invocationCount++;
            return await f.Untrack(async () => await v1.Get()) * 2;
        });

        Assert.Equal(2, await m1.Get());
        Assert.Equal(1, invocationCount);

        await v1.Set(2);

        // m1 should not be dirty because v1 was untracked, so it should return the cached value.
        Assert.Equal(2, await m1.Get());
        Assert.Equal(1, invocationCount);

        // Now v2 is tracked normally
        var v2 = f.CreateSignal(10);
        var m2 = f.CreateMemoizR(async () =>
        {
            return await m1.Get() + await v2.Get();
        });

        Assert.Equal(12, await m2.Get());

        await v1.Set(3);
        // m1 still not dirty
        Assert.Equal(12, await m2.Get());

        await v2.Set(20);
        // m2 is dirty because of v2
        Assert.Equal(22, await m2.Get());
    }

    // It used to switch off the capture of the whole computation. What that read meanwhile was lost, and
    // after two that overlapped, everything else as well: the second one put back what it had found.
    [Theory(Timeout = 10000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Untrack_LeavesWhatTheComputationReadsMeanwhileTracked(bool isSynchronous)
    {
        var f = new MemoFactory();
        var (s, during, after) = (f.CreateSignal(1), f.CreateSignal(10), f.CreateSignal(100));
        var m = f.CreateMemoizR(async () =>
        {
            var (first, second) = (new RecomputeGate(), new RecomputeGate());
            var untracked = Run(first);
            await first.ReadDone;
            var overlapping = Run(second);
            await second.ReadDone;
            var sum = await during.Get();
            first.Proceed();
            sum += await untracked;
            second.Proceed();
            sum += await overlapping;
            return sum + await after.Get();
        });
        Assert.Equal(112, await m.Get());

        await during.Set(20);
        Assert.Equal(122, await m.Get());
        await after.Set(200);
        Assert.Equal(222, await m.Get());
        await s.Set(2);
        Assert.Equal(222, await m.Get());

        Task<int> Run(RecomputeGate gate)
        {
            gate.Arm();
            return Task.Run(() => isSynchronous ? f.Untrack(() => Read(gate).Result) : f.Untrack(() => Read(gate)).Result);
        }

        async Task<int> Read(RecomputeGate gate)
        {
            await gate.PauseIfArmedAsync();
            return await s.Get();
        }
    }

    // The result is the task of the body, so the overload for synchronous ones takes it, which returns at
    // the first await. What came after that used to be tracked.
    [Fact(Timeout = 10000)]
    public async Task Untrack_OfAnAsyncBodyWithoutAResult_CoversAllOfIt()
    {
        var f = new MemoFactory();
        var (s, tracked) = (f.CreateSignal(1), f.CreateSignal(10));
        var m = f.CreateMemoizR(async () =>
        {
            var sum = 0;
            await f.Untrack(async () =>
            {
                await Task.Yield();
                sum = await s.Get();
            });
            return sum + await tracked.Get();
        });
        Assert.Equal(11, await m.Get());

        await s.Set(2);
        Assert.Equal(11, await m.Get());
        await tracked.Set(20);
        Assert.Equal(22, await m.Get());
    }

    [Theory(Timeout = 10000)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Untrack_DoesNotAllowAWrite(bool isSynchronous, bool isRelative)
    {
        var f = new MemoFactory();
        var (s, relative) = (f.CreateSignal(1), f.CreateEagerRelativeSignal(1));
        var m = f.CreateMemoizR(async () => isSynchronous ? f.Untrack(() => Write().Result) : await f.Untrack(Write));

        var e = await Record.ExceptionAsync(m.Get);

        Assert.IsType<InvalidOperationException>(e is AggregateException ? e.InnerException : e);
        Assert.Equal((1, 1), (await s.Get(), await relative.Get()));

        async Task<int> Write()
        {
            await (isRelative ? relative.Set(v => v + 1) : s.Set(2));
            return 0;
        }
    }

    // Unlike in a computation, the reads and writes in the body have no lock in common.
    [Fact(Timeout = 10000)]
    public async Task Untrack_OutsideOfAComputation_AllowsAWriteNextToARead()
    {
        var f = new MemoFactory();
        var s = f.CreateSignal(1);
        var gate = new RecomputeGate();
        gate.Arm();
        var slow = f.CreateMemoizR(async () =>
        {
            await gate.PauseIfArmedAsync();
            return 10;
        });

        Assert.Equal(10, await f.Untrack(async () =>
        {
            var computing = slow.Get();
            await gate.ReadDone;
            await s.Set(2);
            gate.Proceed();
            return await computing;
        }));
        Assert.Equal(2, await s.Get());
    }

    // The write has a scope, but it is still in the body.
    [Fact(Timeout = 10000)]
    public async Task Untrack_AllowsAReadOfAnotherFactory_InTheFunctionOfARelativeSet()
    {
        var f = new MemoFactory();
        var other = new MemoFactory();
        var (s, relative) = (other.CreateSignal(1), other.CreateEagerRelativeSignal(1));
        var m = f.CreateMemoizR(() => f.Untrack(async () =>
        {
            await relative.Set(v => v + s.Get().Result);
            return await relative.Get();
        }));

        Assert.Equal(2, await m.Get());
    }

    // That is a part of the outer computation, even after an Untrack of its own, or in one.
    [Theory(Timeout = 10000)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Untrack_DoesNotAllowAWrite_OfAComputationOfAnotherFactory(bool isReduction, bool isInAnUntrackOfThat)
    {
        var f = new MemoFactory();
        var other = new MemoFactory();
        var s = f.CreateSignal(1);
        Func<Task<int>> foreign = isReduction ? other.CreateConcurrentMapReduce(_ => Write()).Get : other.CreateMemoizR(Write).Get;

        var e = await Record.ExceptionAsync(f.CreateMemoizR(() => f.Untrack(foreign)).Get);

        Assert.IsType<InvalidOperationException>(e is AggregateException ? e.InnerException : e);
        Assert.Equal(1, await s.Get());

        async Task<int> Write()
        {
            other.Untrack(() => 0);
            await (isInAnUntrackOfThat ? other.Untrack(() => s.Set(2)) : s.Set(2));
            return 0;
        }
    }

    // Whatever goes on after Untrack has returned still belongs to the computation, for as long as that is
    // running. A memo that has started it is gone by then, and so is the scope of that.
    [Theory(Timeout = 10000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Untrack_DoesNotAllowAWrite_OfWhatGoesOnAfterIt(bool isStartedByAMemo)
    {
        var f = new MemoFactory();
        var s = f.CreateSignal(1);
        var returned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writing = Task.CompletedTask;
        var starting = f.CreateMemoizR(async () =>
        {
            writing = Write();
            return 0;
        });
        var m = f.CreateMemoizR(async () =>
        {
            if (isStartedByAMemo)
            {
                await f.Untrack(starting.Get);
            }
            else
            {
                writing = f.Untrack(Write);
            }
            returned.SetResult();
            await writing;
            return 0;
        });

        await Assert.ThrowsAsync<InvalidOperationException>(m.Get);
        Assert.Equal(1, await s.Get());

        async Task Write()
        {
            await returned.Task;
            GC.Collect();
            await s.Set(2);
        }
    }

    // Something else that the computation has started used to be in the way: that was still computing, and
    // held its lock.
    [Fact(Timeout = 10000)]
    public async Task Untrack_AllowsAWrite_OfWhatGoesOnAfterTheComputation()
    {
        var f = new MemoFactory();
        var s = f.CreateSignal(1);
        var gate = new RecomputeGate();
        gate.Arm();
        var slow = f.CreateMemoizR(async () =>
        {
            await gate.PauseIfArmedAsync();
            return 10;
        });
        var isOver = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (computing, writing) = (Task.FromResult(0), Task.CompletedTask);
        var m = f.CreateMemoizR(async () =>
        {
            computing = f.Untrack(slow.Get);
            await gate.ReadDone;
            writing = f.Untrack(Write);
            return 0;
        });
        await m.Get();

        isOver.SetResult();
        await writing;
        Assert.Equal(2, await s.Get());
        gate.Proceed();
        Assert.Equal(10, await computing);

        async Task Write()
        {
            await isOver.Task;
            await s.Set(2);
        }
    }

    // They are no part of the computation, even if its Untrack has started them.
    [Fact(Timeout = 10000)]
    public async Task Untrack_AllowsAWrite_OfActionsAndReactions()
    {
        var f = new MemoFactory();
        var other = new MemoFactory();
        var (fromAction, fromReaction) = (f.CreateSignal(1), f.CreateSignal(1));
        var trigger = other.CreateSignal(false);
        var written = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var r = other.BuildReaction().CreateAdvancedReaction(async () =>
        {
            if (await trigger.Get())
            {
                written.SetResult(await Record.ExceptionAsync(() => fromReaction.Set(2)));
            }
        });
        await TestHelpers.WaitForConvergenceAsync(() => !r.IsPendingSnapshot);
        var action = f.CreateAction<int>(async (value, _) => await fromAction.Set(value));
        var m = f.CreateMemoizR(async () =>
        {
            await f.Untrack(async () =>
            {
                await action.Run(2).Completion;
                await trigger.Set(true);
            });
            Assert.Null(await written.Task);
            return 0;
        });

        await m.Get();
        Assert.Equal((2, 2), (await fromAction.Get(), await fromReaction.Get()));
        GC.KeepAlive(r);
    }

    // It can read for as long as it likes. Two memos that had been computed in there at the same time once
    // left it reading for the one that had begun first. That memo collected all of it, itself included, and
    // was never cached again.
    [Fact(Timeout = 10000)]
    public async Task Untrack_ReadsForNobody_WhenItGoesOnAfterTheComputation()
    {
        var f = new MemoFactory();
        var (s, polled) = (f.CreateSignal(1), f.CreateSignal(10));
        var (firstGate, secondGate) = (new RecomputeGate(), new RecomputeGate());
        firstGate.Arm();
        secondGate.Arm();
        var runs = 0;
        var first = f.CreateMemoizR(async () =>
        {
            runs++;
            await firstGate.PauseIfArmedAsync();
            return await s.Get();
        });
        var second = f.CreateMemoizR(async () =>
        {
            await secondGate.PauseIfArmedAsync();
            return await s.Get();
        });
        var isOver = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var polling = Task.FromResult(0);
        var m = f.CreateMemoizR(() => f.Untrack(async () =>
        {
            var computingFirst = first.Get();
            await firstGate.ReadDone;
            var computingSecond = second.Get();
            await secondGate.ReadDone;
            firstGate.Proceed();
            var sum = await computingFirst;
            secondGate.Proceed();
            sum += await computingSecond;
            polling = Poll();
            return sum;
        }));
        Assert.Equal(2, await m.Get());
        isOver.SetResult();
        Assert.Equal(11, await polling);

        await polled.Set(20);
        Assert.Equal(1, await first.Get());
        Assert.Equal(1, runs);

        async Task<int> Poll()
        {
            await isOver.Task;
            return await first.Get() + await polled.Get();
        }
    }

    // A memo that the body is computing meanwhile must not take what that reads for a source of its own: here
    // that would be a cycle.
    [Theory(Timeout = 10000)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Untrack_InsideOfAnother_ReadsForNobody(bool isSynchronous, bool isOfAnotherFactory)
    {
        var f = new MemoFactory();
        var inner = isOfAnotherFactory ? new MemoFactory() : f;
        var (s, detailed) = (inner.CreateSignal(1), inner.CreateSignal(false));
        var gate = new RecomputeGate();
        var slow = inner.CreateMemoizR(async () =>
        {
            await gate.PauseIfArmedAsync();
            return await s.Get();
        });
        var top = inner.CreateMemoizR(async () => await detailed.Get() ? await slow.Get() + 100 : 100);
        await top.Get();
        var m = f.CreateMemoizR(() => f.Untrack(async () =>
        {
            gate.Arm();
            var computing = slow.Get();
            await gate.ReadDone;
            var sum = isSynchronous ? inner.Untrack(() => top.Get().Result) : await inner.Untrack(async () => await top.Get());
            gate.Proceed();
            return sum + await computing;
        }));
        Assert.Equal(101, await m.Get());

        await detailed.Set(true);
        Assert.Equal(101, await top.Get());
    }

    // The reaction keeps its scope in there, for the reads of its own factory. If the memo that it is computing
    // shared that, this would be a cycle as well.
    [Theory(Timeout = 10000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Untrack_InAReactionOfAnotherFactory_ReadsForNobody(bool isSynchronous)
    {
        var f = new MemoFactory();
        var (s, detailed) = (f.CreateSignal(1), f.CreateSignal(false));
        var gate = new RecomputeGate();
        gate.Arm();
        var slow = f.CreateMemoizR(async () =>
        {
            await gate.PauseIfArmedAsync();
            return await s.Get();
        });
        var top = f.CreateMemoizR(async () => await detailed.Get() ? await slow.Get() + 100 : 100);
        await top.Get();
        var shown = 0;
        var r = new MemoFactory().BuildReaction().CreateAdvancedReaction(async () =>
        {
            var computing = slow.Get();
            await gate.ReadDone;
            var sum = isSynchronous ? f.Untrack(() => top.Get().Result) : await f.Untrack(async () => await top.Get());
            gate.Proceed();
            shown = sum + await computing;
        });
        await TestHelpers.WaitForConvergenceAsync(() => shown == 101 && !r.IsPendingSnapshot);

        await detailed.Set(true);
        Assert.Equal(101, await top.Get());
        GC.KeepAlive(r);
    }

    // A flow has the same scope key for every factory, so the wrong one could easily take it away.
    [Theory(Timeout = 10000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Untrack_OfAnotherFactory_LeavesTheReadTracked(bool isSynchronous)
    {
        var f = new MemoFactory();
        var other = new MemoFactory();
        var s = f.CreateSignal(1);
        var m = f.CreateMemoizR(async () => isSynchronous ? other.Untrack(() => s.Get().Result) : await other.Untrack(async () => await s.Get()));
        Assert.Equal(1, await m.Get());

        await s.Set(2);
        Assert.Equal(2, await m.Get());
    }
}
