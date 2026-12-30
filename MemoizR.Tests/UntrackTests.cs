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
    [InlineData(false)]
    [InlineData(true)]
    public async Task Untrack_DoesNotAllowAWrite(bool isSynchronous)
    {
        var f = new MemoFactory();
        var s = f.CreateSignal(1);
        var m = f.CreateMemoizR(async () => isSynchronous ? f.Untrack(() => Write().Result) : await f.Untrack(Write));

        var e = await Record.ExceptionAsync(m.Get);

        Assert.IsType<InvalidOperationException>(e is AggregateException ? e.InnerException : e);
        Assert.Equal(1, await s.Get());

        async Task<int> Write()
        {
            await s.Set(2);
            return 0;
        }
    }

    // Whatever goes on after Untrack has returned still belongs to the computation. The registry holds the
    // scope only weakly, and with a new one a write would no longer find out.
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

    // Nothing tracks what the body of the outer one reads, so the inner one looks superfluous. But a memo
    // that the body is computing meanwhile would take what that reads for a source of its own: here a cycle.
    [Theory(Timeout = 10000)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Untrack_InsideOfAnother_HasAScopeOfItsOwn(bool isSynchronous, bool isOfAnotherFactory)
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
