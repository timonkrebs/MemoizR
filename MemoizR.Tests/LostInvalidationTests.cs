using MemoizR.Reactive;
using MemoizR.StructuredConcurrency;

namespace MemoizR.Tests;

// What these tests guard against is a node that stays Clean over an outdated value once everything has
// settled, until a later write happens to reach it -- or forever. Many of them rely on an
// invalidation cascade not being atomic: after a Set reached p and before it reached p's observer c,
// another flow can already recompute p and mark c dirty through the diamond down-link -- silently,
// because the mark neither bumps c's generation nor tells c's observers. They hold the cascade in
// exactly that window. The others need no such window: a fault is enough, or a map that no longer
// reads one of its sources.
public class LostInvalidationTests
{
    // s -> p, with a gate between p and every observer p gets later.
    private static (Signal<int> S, MemoizR<int> P, CascadeGate Gate) GatedSource(MemoFactory f, Func<int, int>? compute = null)
    {
        var s = f.CreateSignal(1);
        var p = f.CreateMemoizR(async () => compute == null ? await s.Get() : compute(await s.Get()));
        var gate = new CascadeGate();
        p.AddObserver(gate);
        return (s, p, gate);
    }

    // Writes s, lets another flow recompute p while the cascade is held in front of p's other
    // observers, runs whileHeld, and lets the write complete.
    private static async Task WriteWithPRecomputedMidCascade(Signal<int> s, MemoizR<int> p, CascadeGate gate, int value, Func<Task>? whileHeld = null)
    {
        gate.Arm();
        var write = Task.Run(() => s.Set(value));
        await gate.Reached;
        Assert.Equal(value, await Task.Run(() => p.Get()));
        if (whileHeld != null)
        {
            await whileHeld();
        }
        gate.Proceed();
        await write;
    }

    [Fact(Timeout = 10000)]
    public async Task Memo_BelowANodeMarkedByItsParent_FollowsThisWriteAndLaterOnes()
    {
        var f = new MemoFactory();
        var (s, p, gate) = GatedSource(f);
        var c = f.CreateMemoizR(async () => await p.Get());
        var d = f.CreateMemoizR(async () => await c.Get());
        Assert.Equal(1, await d.Get());

        await WriteWithPRecomputedMidCascade(s, p, gate, 2);
        Assert.Equal(2, await d.Get());

        await s.Set(3);
        Assert.Equal(3, await d.Get());
    }

    // Only a memo unsubscribes from what it no longer reads. The others get p's mark once p is
    // recomputed for somebody else.
    [Theory(Timeout = 10000)]
    [InlineData("memo")]
    [InlineData("map")]
    [InlineData("reduce")]
    [InlineData("race")]
    public async Task Memo_BelowANodeThatNoLongerReadsAParent_FollowsTheNextWrite(string kind)
    {
        var f = new MemoFactory();
        var s = f.CreateSignal(1);
        var p = f.CreateMemoizR(async () => await s.Get());
        var (_, c) = CreateNode(f, kind, async () => await s.Get() is var v && v == 1 ? await p.Get() : v);
        var d = f.CreateMemoizR(c);
        Assert.Equal(1, await d.Get());
        await s.Set(2);
        Assert.Equal(2, await d.Get());
        Assert.Equal(2, await p.Get());

        await s.Set(3);
        Assert.Equal(3, await d.Get());
    }

    [Fact(Timeout = 10000)]
    public async Task Reaction_BelowANodeMarkedByItsParent_FollowsThisWriteAndLaterOnes()
    {
        var f = new MemoFactory();
        var (s, p, gate) = GatedSource(f);
        var c = f.CreateMemoizR(async () => await p.Get());
        var last = -1;
        var r = f.CreateReaction(c, v => Volatile.Write(ref last, v));
        await TestHelpers.WaitForConvergenceAsync(() => Volatile.Read(ref last) == 1);

        await WriteWithPRecomputedMidCascade(s, p, gate, 2);
        await TestHelpers.WaitForConvergenceAsync(() => Volatile.Read(ref last) == 2, 1000);
        Assert.Equal(2, Volatile.Read(ref last));

        await s.Set(3);
        await TestHelpers.WaitForConvergenceAsync(() => Volatile.Read(ref last) == 3, 1000);
        Assert.Equal(3, Volatile.Read(ref last));
        GC.KeepAlive(r);
    }

    [Fact(Timeout = 10000)]
    public async Task Memo_BelowARaceMarkedByItsParent_FollowsThisWriteAndLaterOnes()
    {
        var f = new MemoFactory();
        var (s, p, gate) = GatedSource(f);
        var race = f.CreateConcurrentRace<int, int>(() => p.Get(), async (_, v) => { await Task.Yield(); return v; });
        var d = f.CreateMemoizR(async () => await race.Get());
        Assert.Equal(1, await d.Get());

        await WriteWithPRecomputedMidCascade(s, p, gate, 2);
        Assert.Equal(2, await d.Get());

        await s.Set(3);
        Assert.Equal(3, await d.Get());
    }

    // While p is faulted, c serves its last good value and stays dirty, but d settles on it. That
    // takes no concurrency at all: one fault froze everything two levels below it.
    [Fact(Timeout = 10000)]
    public async Task Memo_TwoLevelsBelowAFault_FollowsTheNextWrite()
    {
        var f = new MemoFactory();
        var s = f.CreateSignal(1);
        var p = f.CreateMemoizR(async () => FailOnTwo(await s.Get()));
        var c = f.CreateMemoizR(async () => await p.Get());
        var d = f.CreateMemoizR(async () => await c.Get());
        Assert.Equal(1, await d.Get());

        await s.Set(2);
        await OrMinusOne(d.Get); // what it serves meanwhile is not the point here

        await s.Set(3);
        Assert.Equal(3, await d.Get());
    }

    [Fact(Timeout = 10000)]
    public async Task Reaction_TwoLevelsBelowAFault_FollowsTheNextWrite()
    {
        var f = new MemoFactory();
        var s = f.CreateSignal(1);
        var p = f.CreateMemoizR(async () => FailOnTwo(await s.Get()));
        var c = f.CreateMemoizR(async () => await p.Get());
        var last = -1;
        var r = f.CreateReaction(c, v => Volatile.Write(ref last, v));
        await TestHelpers.WaitForConvergenceAsync(() => Volatile.Read(ref last) == 1 && !r.IsPendingSnapshot);

        await s.Set(2);
        await TestHelpers.WaitForConvergenceAsync(() => !r.IsPendingSnapshot);

        await s.Set(3);
        await TestHelpers.WaitForConvergenceAsync(() => Volatile.Read(ref last) == 3, 1000);
        Assert.Equal(3, Volatile.Read(ref last));
        GC.KeepAlive(r);
    }

    // To d every value is new after the fault, even the one from before it, or default(T) if the
    // source had none.
    [Theory(Timeout = 10000)]
    [InlineData(1, 3)]
    [InlineData(1, 1)]
    [InlineData(2, 0)]
    public async Task Memo_ThatCaughtTheFaultOfItsSource_FollowsTheNextWrite(int before, int after)
    {
        var f = new MemoFactory();
        var s = f.CreateSignal(before);
        var t = f.CreateSignal(0);
        var p = f.CreateMemoizR(async () => await s.Get());
        var c = f.CreateMemoizR(async () => FailOnTwo(await p.Get()));
        var d = f.CreateMemoizR(async () => await t.Get() + await OrMinusOne(c.Get));
        await d.Get();

        await s.Set(2);
        await t.Set(10); // so that d recomputes and catches the fault itself
        Assert.Equal(9, await d.Get());

        await s.Set(after);
        Assert.Equal(10 + after, await d.Get());
    }

    [Theory(Timeout = 10000)]
    [InlineData(1, 3)]
    [InlineData(1, 1)]
    [InlineData(2, 0)]
    public async Task Reaction_ThatCaughtTheFaultOfItsSource_FollowsTheNextWrite(int before, int after)
    {
        var f = new MemoFactory();
        var s = f.CreateSignal(before);
        var t = f.CreateSignal(0);
        var p = f.CreateMemoizR(async () => await s.Get());
        var c = f.CreateMemoizR(async () => FailOnTwo(await p.Get()));
        var last = -2;
        var r = f.BuildReaction().CreateAdvancedReaction(async () => Volatile.Write(ref last, await t.Get() + await OrMinusOne(c.Get)));
        await TestHelpers.WaitForConvergenceAsync(() => Volatile.Read(ref last) != -2 && !r.IsPendingSnapshot);

        await s.Set(2);
        await t.Set(10);
        await TestHelpers.WaitForConvergenceAsync(() => Volatile.Read(ref last) == 9 && !r.IsPendingSnapshot);
        Assert.Equal(9, Volatile.Read(ref last));

        await s.Set(after);
        await TestHelpers.WaitForConvergenceAsync(() => Volatile.Read(ref last) == 10 + after, 1000);
        Assert.Equal(10 + after, Volatile.Read(ref last));
        GC.KeepAlive(r);
    }

    // c could not take over the new value of q because p was faulted, and then p recovers to the
    // value c already had.
    [Fact(Timeout = 10000)]
    public async Task Memo_ThatFailedWithItsSource_StillFollowsItsOtherSource()
    {
        var f = new MemoFactory();
        var s = f.CreateSignal(1);
        var t = f.CreateSignal(10);
        var p = f.CreateMemoizR(async () => FailOnTwo(await s.Get()));
        var q = f.CreateMemoizR(async () => await t.Get());
        var c = f.CreateMemoizR(async () => await p.Get() + await q.Get());
        Assert.Equal(11, await c.Get());

        await s.Set(2);
        await t.Set(20);
        Assert.Equal(20, await q.Get()); // marks c dirty, so that it recomputes and runs into the fault
        Assert.Equal(-1, await OrMinusOne(c.Get));

        await s.Set(1);
        Assert.Equal(21, await c.Get());
    }

    // A failed run used to forget everything it had read for the first time, so the write that would
    // have repaired it did not reach what is below it.
    [Theory(Timeout = 10000)]
    [InlineData("memo")]
    [InlineData("map")]
    [InlineData("reduce")]
    [InlineData("race")]
    public async Task Memo_BelowANodeThatFailedOnANewSource_FollowsTheNextWriteToIt(string kind)
    {
        var f = new MemoFactory();
        var useP = f.CreateSignal(false);
        var s = f.CreateSignal(2);
        var p = f.CreateMemoizR(async () => FailOnTwo(await s.Get()));
        var (_, c) = CreateNode(f, kind, async () => await useP.Get() ? await p.Get() : 1);
        var d = f.CreateMemoizR(() => OrMinusOne(c));
        Assert.Equal(1, await d.Get());

        await useP.Set(true);
        await OrMinusOne(c);
        await d.Get();

        await s.Set(3);
        Assert.Equal(3, await d.Get());
        Assert.Equal(3, await c());
    }

    [Theory(Timeout = 10000)]
    [InlineData("memo")]
    [InlineData("map")]
    [InlineData("reduce")]
    [InlineData("race")]
    public async Task Memo_BelowANodeThatFailedOnItsFirstRun_FollowsTheNextWriteAndLaterOnes(string kind)
    {
        var f = new MemoFactory();
        var s = f.CreateSignal(2);
        var p = f.CreateMemoizR(async () => FailOnTwo(await s.Get()));
        var (_, c) = CreateNode(f, kind, () => p.Get());
        var d = f.CreateMemoizR(() => OrMinusOne(c));
        Assert.Equal(-1, await d.Get());

        await s.Set(3);
        Assert.Equal(3, await d.Get());

        await s.Set(4);
        Assert.Equal(4, await d.Get());
    }

    // The next run starts before the write and reads the source only after it.
    [Theory(Timeout = 10000)]
    [InlineData("memo")]
    [InlineData("map")]
    [InlineData("reduce")]
    [InlineData("race")]
    public async Task Memo_BelowAFailedNode_FollowsAWriteDuringItsNextRun(string kind)
    {
        var f = new MemoFactory();
        var s = f.CreateSignal(2);
        var started = new TaskCompletionSource();
        var written = Task.CompletedTask;
        var (_, c) = CreateNode(f, kind, async () =>
        {
            started.TrySetResult();
            await written;
            return FailOnTwo(await s.Get());
        });
        var d = f.CreateMemoizR(() => OrMinusOne(c));
        var e = f.CreateMemoizR(() => d.Get());
        Assert.Equal(-1, await e.Get());

        started = new TaskCompletionSource();
        var write = new TaskCompletionSource();
        written = write.Task;
        var nextRun = Task.Run(() => OrMinusOne(c));
        await started.Task;
        await s.Set(1);
        write.SetResult();
        await nextRun;

        Assert.Equal(1, await e.Get());
    }

    // The second run fails for a reason of its own, before it has read anything.
    [Theory(Timeout = 10000)]
    [InlineData("memo")]
    [InlineData("map")]
    [InlineData("reduce")]
    [InlineData("race")]
    public async Task Memo_BelowANodeThatFailedAgainBeforeItReadAnything_FollowsTheNextWrite(string kind)
    {
        var f = new MemoFactory();
        var s = f.CreateSignal(2);
        var down = false;
        var (_, c) = CreateNode(f, kind, async () => down ? throw new InvalidOperationException("down") : FailOnTwo(await s.Get()));
        var d = f.CreateMemoizR(() => OrMinusOne(c));
        var e = f.CreateMemoizR(() => d.Get());
        Assert.Equal(-1, await e.Get());
        down = true;
        Assert.Equal(-1, await OrMinusOne(c));
        down = false;

        await s.Set(1);

        Assert.Equal(1, await e.Get());
    }

    // The third run fails for a reason of its own. By then it has read nothing but a source of the last
    // good value, so what the second one has read still counts.
    [Fact(Timeout = 10000)]
    public async Task Memo_BelowANodeThatFailedAgainOnAnOldSource_FollowsTheNextWrite()
    {
        var f = new MemoFactory();
        var a = f.CreateSignal(4);
        var b = f.CreateSignal(5);
        var s = f.CreateSignal(2);
        var run = 1;
        var c = f.CreateMemoizR(async () => run switch
        {
            1 => await a.Get() + await b.Get(),
            3 => await b.Get() is var _ ? throw new InvalidOperationException("down") : 0,
            _ => FailOnTwo(await s.Get()),
        });
        var d = f.CreateMemoizR(() => c.Get());
        Assert.Equal(9, await d.Get());
        foreach (var failing in Enumerable.Range(2, 2))
        {
            run = failing;
            await b.Set(failing);
            Assert.Equal(-1, await OrMinusOne(c.Get));
            Assert.Equal(9, await d.Get());
        }
        run = 4;

        await s.Set(1);

        Assert.Equal(1, await d.Get());
    }

    // x has told c about the write and never hears back: c is dirty because of t, so nobody checks x
    // before the run, and the run does not get that far.
    [Theory(Timeout = 10000)]
    [InlineData("memo")]
    [InlineData("map")]
    [InlineData("reduce")]
    [InlineData("race")]
    public async Task Memo_BelowANodeThatFailedBeforeItAskedItsSource_FollowsTheNextWrite(string kind)
    {
        var f = new MemoFactory();
        var s = f.CreateSignal(1);
        var t = f.CreateSignal(0);
        var (_, x) = CreateNode(f, kind, async () => await s.Get());
        var down = false;
        var (_, c) = CreateNode(f, kind, async () => await t.Get() is var _ && down ? throw new InvalidOperationException("down") : await x());
        var d = f.CreateMemoizR(() => OrMinusOne(c));
        var e = f.CreateMemoizR(() => d.Get());
        Assert.Equal(1, await e.Get());
        down = true;
        await t.Set(1);
        await s.Set(2);
        await e.Get(); // what it serves meanwhile is not the point here
        down = false;

        await s.Set(3);

        Assert.Equal(3, await e.Get());
    }

    [Fact(Timeout = 10000)]
    public async Task Reaction_ThatFailedBeforeItAskedItsSource_FollowsTheNextWrite()
    {
        var f = new MemoFactory();
        var s = f.CreateSignal(1);
        var t = f.CreateSignal(0);
        var x = f.CreateMemoizR(async () => await s.Get());
        var down = false;
        var last = -1;
        var r = f.BuildReaction().AddDebounceTime(TimeSpan.FromMilliseconds(100)).CreateAdvancedReaction(async () =>
            Volatile.Write(ref last, await t.Get() is var _ && Volatile.Read(ref down) ? throw new InvalidOperationException("down") : await x.Get()));
        await TestHelpers.WaitForConvergenceAsync(() => Volatile.Read(ref last) == 1 && !r.IsPendingSnapshot);
        Volatile.Write(ref down, true);
        await t.Set(1);
        await s.Set(2);
        await TestHelpers.WaitForConvergenceAsync(() => !r.IsPendingSnapshot);
        Volatile.Write(ref down, false);

        await s.Set(3);

        await TestHelpers.WaitForConvergenceAsync(() => Volatile.Read(ref last) == 3, 1000);
        Assert.Equal(3, Volatile.Read(ref last));
        GC.KeepAlive(r);
    }

    // c waits for a request that is going to fail. Until then it has not asked x, which has told it
    // about the write before.
    [Theory(Timeout = 10000)]
    [InlineData("memo")]
    [InlineData("map")]
    [InlineData("reduce")]
    [InlineData("race")]
    public async Task Memo_BelowANodeThatIsFailingAgain_FollowsAWriteDuringThatRun(string kind)
    {
        var f = new MemoFactory();
        var s = f.CreateSignal(1);
        var x = f.CreateMemoizR(async () => await s.Get());
        var request = () => Task.CompletedTask;
        var (_, c) = CreateNode(f, kind, async () =>
        {
            await request();
            return await x.Get();
        });
        var d = f.CreateMemoizR(() => OrMinusOne(c));
        var e = f.CreateMemoizR(() => d.Get());
        Assert.Equal(1, await e.Get());
        request = () => Task.FromException(new InvalidOperationException("down"));
        await s.Set(2);
        await e.Get();

        var timeout = new RecomputeGate();
        request = async () =>
        {
            await timeout.PauseIfArmedAsync();
            throw new InvalidOperationException("timeout");
        };
        await s.Set(3);
        timeout.Arm();
        var failing = Task.Run(() => e.Get());
        await timeout.ReadDone;
        request = () => Task.CompletedTask;
        await s.Set(4);
        timeout.Proceed();
        await failing;

        Assert.Equal(4, await e.Get());
    }

    [Fact(Timeout = 10000)]
    public async Task Reaction_ThatIsFailingAgain_FollowsAWriteDuringThatRun()
    {
        var f = new MemoFactory();
        var s = f.CreateSignal(1);
        var x = f.CreateMemoizR(async () => await s.Get());
        var request = () => Task.CompletedTask;
        var last = -1;
        var r = f.BuildReaction().CreateAdvancedReaction(async () =>
        {
            await Volatile.Read(ref request)();
            Volatile.Write(ref last, await x.Get());
        });
        await TestHelpers.WaitForConvergenceAsync(() => Volatile.Read(ref last) == 1 && !r.IsPendingSnapshot);
        Volatile.Write(ref request, () => Task.FromException(new InvalidOperationException("down")));
        await s.Set(2);
        await TestHelpers.WaitForConvergenceAsync(() => !r.IsPendingSnapshot);

        var timeout = new RecomputeGate();
        Volatile.Write(ref request, async () =>
        {
            await timeout.PauseIfArmedAsync();
            throw new InvalidOperationException("timeout");
        });
        timeout.Arm();
        await s.Set(3);
        await timeout.ReadDone;
        Volatile.Write(ref request, () => Task.CompletedTask);
        await s.Set(4);
        timeout.Proceed();

        await TestHelpers.WaitForConvergenceAsync(() => Volatile.Read(ref last) == 4, 1000);
        Assert.Equal(4, Volatile.Read(ref last));
        GC.KeepAlive(r);
    }

    // c misses the new value of p because its run fails for a reason of its own. The next write
    // leaves p as it is, so checking p does not tell that c is behind.
    [Theory(Timeout = 10000)]
    [InlineData("memo")]
    [InlineData("map")]
    [InlineData("reduce")]
    public async Task Memo_ThatMissedAValueBecauseItsRunFailed_CatchesUpWithTheNextWrite(string kind)
    {
        var f = new MemoFactory();
        var s = f.CreateSignal(10);
        var p = f.CreateMemoizR(async () => await s.Get() / 10);
        var down = false;
        var (_, c) = CreateNode(f, kind, async () => await p.Get() is var v && down ? throw new InvalidOperationException("down") : v);
        var d = f.CreateMemoizR(c);
        Assert.Equal(1, await d.Get());
        down = true;
        await s.Set(20);
        Assert.Equal(-1, await OrMinusOne(c));
        Assert.Equal(1, await d.Get());
        down = false;

        await s.Set(21);

        Assert.Equal(2, await d.Get());
        Assert.Equal(2, await c());
    }

    // The failed run read something else than the last good one, for a reason outside the graph.
    [Theory(Timeout = 10000)]
    [InlineData("memo")]
    [InlineData("map")]
    [InlineData("reduce")]
    [InlineData("race")]
    public async Task Memo_BelowANodeThatFailedOnAnotherSource_StillFollowsTheSourcesOfItsValue(string kind)
    {
        var f = new MemoFactory();
        var s = f.CreateSignal(1);
        var other = f.CreateSignal(2);
        var useOther = false;
        var (_, c) = CreateNode(f, kind, async () => useOther ? FailOnTwo(await other.Get()) : await s.Get());
        var d = f.CreateMemoizR(() => OrMinusOne(c));
        var e = f.CreateMemoizR(() => d.Get());
        Assert.Equal(1, await e.Get());
        useOther = true;
        await s.Set(3);
        await e.Get(); // what it serves meanwhile is not the point here
        useOther = false;

        await s.Set(4);

        Assert.Equal(4, await e.Get());
    }

    // In the second run, the child that fails has read nothing new, and the one it cancels has.
    [Fact(Timeout = 10000)]
    public async Task Memo_BelowAMapWithAFailedAndACancelledChild_FollowsTheNextWrite()
    {
        var f = new MemoFactory();
        var s = f.CreateSignal(2);
        var other = f.CreateSignal(0);
        var secondRun = false;
        var ready = new TaskCompletionSource();
        var map = f.CreateConcurrentMap(
            async _ =>
            {
                await ready.Task;
                return FailOnTwo(await s.Get());
            },
            async group =>
            {
                if (secondRun)
                {
                    await other.Get();
                    ready.SetResult();
                    await Task.Delay(Timeout.Infinite, group.Token);
                }
                return 0;
            });
        var d = f.CreateMemoizR(() => OrMinusOne(async () => (await map.Get()).First()));
        var e = f.CreateMemoizR(() => d.Get());
        ready.SetResult();
        Assert.Equal(-1, await e.Get());
        ready = new TaskCompletionSource();
        secondRun = true;
        Assert.Equal(-1, await OrMinusOne(async () => (await map.Get()).First()));
        secondRun = false;

        await s.Set(1);

        Assert.Equal(1, await e.Get());
    }

    // The second run fails on something new. The child that failed in the first one either got through
    // before that or was cut short. Its source counts in both cases.
    [Theory(Timeout = 10000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Memo_BelowAMapThatFailedInAnotherChild_FollowsTheNextWrite(bool gotThrough)
    {
        var f = new MemoFactory();
        var s = f.CreateSignal(2);
        var other = f.CreateSignal(0);
        var otherFails = false;
        var through = new TaskCompletionSource();
        var map = f.CreateConcurrentMap(
            async group =>
            {
                if (otherFails && !gotThrough) await Task.Delay(Timeout.Infinite, group.Token);
                var v = FailOnTwo(await s.Get());
                through.TrySetResult();
                return v;
            },
            async _ =>
            {
                if (!otherFails) return 0;
                if (gotThrough) await through.Task;
                await other.Get();
                throw new InvalidOperationException("down");
            });
        var first = () => OrMinusOne(async () => (await map.Get()).First());
        var d = f.CreateMemoizR(first);
        Assert.Equal(-1, await d.Get());
        otherFails = true;
        await s.Set(1);
        Assert.Equal(-1, await first());
        await d.Get();
        otherFails = false;

        await s.Set(3);

        Assert.Equal(3, await d.Get());
    }

    // Every failed run reads one memo of its own here and one that they all read.
    [Theory(Timeout = 10000)]
    [InlineData("memo", true)]
    [InlineData("memo", false)]
    [InlineData("reduce", true)]
    public async Task Memo_ThatKeepsFailing_StaysSubscribedToItsLastRunOnly(string kind, bool succeedsFirst)
    {
        var f = new MemoFactory();
        var run = f.CreateSignal(succeedsFirst ? 0 : 1);
        var shared = f.CreateMemoizR(() => Task.FromResult(0));
        var sources = new List<IMemoHandlR>();
        var (node, c) = CreateNode(f, kind, async () =>
        {
            var id = await run.Get();
            if (id == 0)
            {
                return 0;
            }
            var source = f.CreateMemoizR(() => Task.FromResult(id));
            sources.Add(source);
            await shared.Get();
            await source.Get();
            throw new InvalidOperationException("boom");
        });
        Assert.Equal(succeedsFirst ? 0 : -1, await OrMinusOne(c));

        foreach (var id in Enumerable.Range(2, 3))
        {
            await run.Set(id);
            await OrMinusOne(c);
        }

        Assert.True(TestHelpers.Observes(sources[^1].Observers, node));
        Assert.True(TestHelpers.Observes(shared.Observers, node));
        Assert.All(sources.SkipLast(1), s => Assert.Empty(s.Observers));

        await run.Set(0);
        Assert.Equal(0, await c());
        Assert.All(sources.Append(shared), s => Assert.Empty(s.Observers));
    }

    [Fact(Timeout = 10000)]
    public async Task Reaction_CreatedWhileItsSourceIsFaulted_FollowsTheNextWrite()
    {
        var f = new MemoFactory();
        var s = f.CreateSignal(2);
        var p = f.CreateMemoizR(async () => FailOnTwo(await s.Get()));
        var last = -1;
        var r = f.CreateReaction(p, v => Volatile.Write(ref last, v));
        await TestHelpers.WaitForConvergenceAsync(() => r.LastStabilizationFault != null);

        await s.Set(3);
        await TestHelpers.WaitForConvergenceAsync(() => Volatile.Read(ref last) == 3, 1000);
        Assert.Equal(3, Volatile.Read(ref last));
        GC.KeepAlive(r);
    }

    [Fact(Timeout = 10000)]
    public async Task Memo_ThatCaughtTheFaultOfARace_FollowsTheNextWrite()
    {
        var f = new MemoFactory();
        var s = f.CreateSignal(1);
        var p = f.CreateMemoizR(async () => await s.Get());
        var race = f.CreateConcurrentRace<int, int>(async () => FailOnTwo(await p.Get()), async (_, v) => { await Task.Yield(); return v; });
        var d = f.CreateMemoizR(() => OrMinusOne(race.Get));
        Assert.Equal(1, await d.Get());

        await s.Set(2);
        Assert.Equal(-1, await d.Get());

        await s.Set(3);
        Assert.Equal(3, await d.Get());
    }

    // One child worked without p and the other one, a moment later, with it.
    [Fact(Timeout = 10000)]
    public async Task ConcurrentMap_WhoseChildrenGotBothAFaultAndAValue_DoesNotKeepTheResult()
    {
        var f = new MemoFactory();
        var broken = true;
        var p = f.CreateMemoizR(async () =>
        {
            await Task.Yield();
            return Volatile.Read(ref broken) ? throw new InvalidOperationException("boom") : 3;
        });
        var fellBack = new TaskCompletionSource();
        var map = f.CreateConcurrentMap(
            async _ =>
            {
                var v = await OrMinusOne(p.Get);
                fellBack.TrySetResult();
                return v;
            },
            async _ =>
            {
                await fellBack.Task;
                Volatile.Write(ref broken, false);
                return await p.Get();
            });
        await map.Get();

        Assert.Equal([3, 3], await map.Get());
    }

    // Nobody writes, but somebody else asks the source once it works again. By then c has settled on its
    // fallback, or it is still computing with it. (Not with a map: its failure cancels every other map
    // of the context until c is done.) 0 is default(T), which a source without a value seems to have.
    [Theory(Timeout = 10000)]
    [InlineData("memo", true, 3)]
    [InlineData("memo", false, 3)]
    [InlineData("memo", true, 0)]
    [InlineData("memo", false, 0)]
    [InlineData("map", true, 3)]
    [InlineData("reduce", true, 3)]
    [InlineData("reduce", true, 0)]
    [InlineData("race", true, 3)]
    [InlineData("race", false, 3)]
    [InlineData("race", true, 0)]
    public async Task Memo_ThatCaughtAFault_FollowsTheFirstValueAfterIt(string kind, bool hasSettled, int value)
    {
        var f = new MemoFactory();
        var broken = true;
        var (_, source) = CreateNode(f, kind, async () =>
        {
            await Task.Yield();
            return Volatile.Read(ref broken) ? throw new InvalidOperationException("boom") : value;
        });
        var slow = new RecomputeGate();
        var c = f.CreateMemoizR(async () =>
        {
            var v = await OrMinusOne(source);
            await slow.PauseIfArmedAsync();
            return v;
        });
        if (!hasSettled) slow.Arm();
        var evaluation = Task.Run(() => c.Get());
        await (hasSettled ? evaluation : slow.ReadDone);

        Volatile.Write(ref broken, false);
        Assert.Equal(value, await source());
        slow.Proceed();
        Assert.Equal(-1, await evaluation);

        Assert.Equal(value, await c.Get());
    }

    // m brings c to check its sources, and the other one turns out to have recovered. That its value is
    // default(T), as before the fault, makes no difference to c.
    [Theory(Timeout = 10000)]
    [InlineData("memo")]
    [InlineData("race")]
    public async Task Memo_ThatCaughtAFault_NoticesTheRecoveryWhenItChecksItsSources(string kind)
    {
        var f = new MemoFactory();
        var broken = true;
        var s = f.CreateSignal(10);
        var m = f.CreateMemoizR(async () => await s.Get() / 10);
        var (_, source) = CreateNode(f, kind, async () =>
        {
            await Task.Yield();
            return Volatile.Read(ref broken) ? throw new InvalidOperationException("boom") : 0;
        });
        var c = f.CreateMemoizR(async () => await m.Get() + await OrMinusOne(source));
        Assert.Equal(0, await c.Get());

        Volatile.Write(ref broken, false);
        await s.Set(11);
        Assert.Equal(1, await c.Get());
    }

    private static (IMemoHandlR Node, Func<Task<int>> Get) CreateNode(MemoFactory f, string kind, Func<Task<int>> compute)
    {
        switch (kind)
        {
            case "map":
                var map = f.CreateConcurrentMap(async _ => await compute());
                return (map, async () => (await map.Get()).Single());
            case "reduce":
                var reduce = f.CreateConcurrentMapReduce((x, y) => x + y, async _ => await compute());
                return (reduce, reduce.Get);
            case "race":
                var race = f.CreateConcurrentRace<int, int>(compute, async (_, v) => { await Task.Yield(); return v; });
                return (race, race.Get);
            default:
                var memo = f.CreateMemoizR(compute);
                return (memo, memo.Get);
        }
    }

    private static int FailOnTwo(int v) => v == 2 ? throw new InvalidOperationException("boom") : v;

    private static async Task<int> OrMinusOne(Func<Task<int>> read)
    {
        try
        {
            return await read();
        }
        catch (Exception e) when (e is InvalidOperationException or AggregateException)
        {
            return -1;
        }
    }

    // A clean parent is read on a path of its own, without p's mutex.
    [Theory(Timeout = 10000)]
    [InlineData(MemoFactoryOptions.None, false)]
    [InlineData(MemoFactoryOptions.None, true)]
    [InlineData(MemoFactoryOptions.DisableCausalityStamps, false)]
    [InlineData(MemoFactoryOptions.DisableCausalityStamps, true)]
    public async Task Memo_ComputingFromAValueItsParentReplaced_DoesNotKeepTheResult(MemoFactoryOptions options, bool parentIsClean)
    {
        var f = new MemoFactory(options: options);
        var (s, p, gate) = GatedSource(f);
        if (parentIsClean)
        {
            await p.Get();
        }
        var slow = new RecomputeGate();
        var c = f.CreateMemoizR(async () =>
        {
            var v = await p.Get();
            await slow.PauseIfArmedAsync();
            return v * 10;
        });

        slow.Arm();
        var evaluation = Task.Run(() => c.Get());
        await slow.ReadDone;

        await WriteWithPRecomputedMidCascade(s, p, gate, 2, async () =>
        {
            slow.Proceed();
            Assert.Equal(10, await evaluation); // it overlaps the write, so either value is fine here
        });

        Assert.Equal(20, await c.Get());
    }

    // A fault that the computation caught is an input like any value.
    [Theory(Timeout = 10000)]
    [InlineData(MemoFactoryOptions.None)]
    [InlineData(MemoFactoryOptions.DisableCausalityStamps)]
    public async Task Memo_ComputingAFallbackForAParentThatRecovered_DoesNotKeepIt(MemoFactoryOptions options)
    {
        var f = new MemoFactory(options: options);
        var (s, p, gate) = GatedSource(f, FailOnTwo);
        Assert.Equal(1, await p.Get());
        await s.Set(2);

        var slow = new RecomputeGate();
        var c = f.CreateMemoizR(async () =>
        {
            var v = await OrMinusOne(p.Get);
            await slow.PauseIfArmedAsync();
            return v;
        });
        slow.Arm();
        var evaluation = Task.Run(() => c.Get());
        await slow.ReadDone;

        await WriteWithPRecomputedMidCascade(s, p, gate, 3, async () =>
        {
            slow.Proceed();
            Assert.Equal(-1, await evaluation);
        });

        Assert.Equal(3, await c.Get());
    }

    // The failure belongs to s = 2. Keeping the last good value must not also swallow the write
    // that arrived while the evaluation was failing.
    [Fact(Timeout = 10000)]
    public async Task Memo_WrittenToWhileItsEvaluationWasFailing_RecomputesFromThatWrite()
    {
        var f = new MemoFactory();
        var s = f.CreateSignal(1);
        var slow = new RecomputeGate();
        var m = f.CreateMemoizR(async () =>
        {
            var v = await s.Get();
            await slow.PauseIfArmedAsync();
            return FailOnTwo(v);
        });
        Assert.Equal(1, await m.Get());

        await s.Set(2);
        slow.Arm();
        var failing = Task.Run(() => m.Get());
        await slow.ReadDone;
        await Task.Run(() => s.Set(3), TestContext.Current.CancellationToken);
        slow.Proceed();
        await Assert.ThrowsAsync<InvalidOperationException>(() => failing);

        Assert.Equal(3, await m.Get());
    }

    [Fact(Timeout = 10000)]
    public async Task Memo_FailingOnAValueItsParentReplaced_RecomputesFromTheNewOne()
    {
        var f = new MemoFactory();
        var (s, p, gate) = GatedSource(f);
        var slow = new RecomputeGate();
        var c = f.CreateMemoizR(async () =>
        {
            var v = await p.Get();
            await slow.PauseIfArmedAsync();
            return FailOnTwo(v);
        });
        Assert.Equal(1, await c.Get());

        await s.Set(2);
        slow.Arm();
        var failing = Task.Run(() => c.Get());
        await slow.ReadDone;
        await WriteWithPRecomputedMidCascade(s, p, gate, 3, async () =>
        {
            slow.Proceed();
            await Assert.ThrowsAsync<InvalidOperationException>(() => failing);
        });

        Assert.Equal(3, await c.Get());
    }

    // The write arrives while c checks its other source, so the evaluation after that includes it.
    // That c's observers were told about it must not keep them from hearing of the next one.
    [Fact(Timeout = 10000)]
    public async Task Memo_BelowANodeWrittenToDuringItsParentCheck_FollowsTheNextWrite()
    {
        var f = new MemoFactory();
        var (s, p, gate) = GatedSource(f);
        var t = f.CreateSignal(1);
        var check = new RecomputeGate();
        var q = f.CreateMemoizR(async () =>
        {
            var v = await t.Get();
            await check.PauseIfArmedAsync();
            return v;
        });
        var c = f.CreateMemoizR(async () => await q.Get() + await p.Get());
        var d = f.CreateMemoizR(async () => await c.Get());
        Assert.Equal(2, await d.Get());

        await t.Set(10);
        check.Arm();
        var pull = Task.Run(() => c.Get());
        await check.ReadDone;
        await s.Set(2);
        check.Proceed();
        Assert.Equal(12, await pull);
        Assert.Equal(12, await d.Get());

        await WriteWithPRecomputedMidCascade(s, p, gate, 3);
        Assert.Equal(13, await d.Get());
    }

    [Theory(Timeout = 10000)]
    [InlineData(MemoFactoryOptions.None)]
    [InlineData(MemoFactoryOptions.DisableCausalityStamps)]
    public async Task ConcurrentMap_ComputingFromAValueItsParentReplaced_DoesNotKeepTheResult(MemoFactoryOptions options)
    {
        var f = new MemoFactory(options: options);
        var (s, p, gate) = GatedSource(f);
        var slow = new RecomputeGate();
        var map = f.CreateConcurrentMap(
            _ => p.Get(),
            async _ =>
            {
                var v = await p.Get();
                await slow.PauseIfArmedAsync();
                return v * 10;
            });

        slow.Arm();
        var evaluation = Task.Run(() => map.Get());
        await slow.ReadDone;

        await WriteWithPRecomputedMidCascade(s, p, gate, 2, async () =>
        {
            slow.Proceed();
            await evaluation;
        });

        Assert.Equal([2, 20], await map.Get());
    }

    [Theory(Timeout = 10000)]
    [InlineData(MemoFactoryOptions.None)]
    [InlineData(MemoFactoryOptions.DisableCausalityStamps)]
    public async Task Reaction_ActingOnAValueItsParentReplaced_RunsAgain(MemoFactoryOptions options)
    {
        var f = new MemoFactory(options: options);
        var (s, p, gate) = GatedSource(f);
        var last = -1;
        using var acting = new ManualResetEventSlim();
        using var finish = new ManualResetEventSlim();
        var r = f.CreateReaction(p, v =>
        {
            Volatile.Write(ref last, v);
            if (v == 1)
            {
                acting.Set();
                finish.Wait(5000);
            }
        });
        Assert.True(await Task.Run(() => acting.Wait(5000)));

        await WriteWithPRecomputedMidCascade(s, p, gate, 2, async () =>
        {
            finish.Set();
            await TestHelpers.WaitForConvergenceAsync(() => !r.IsPendingSnapshot);
        });

        await TestHelpers.WaitForConvergenceAsync(() => Volatile.Read(ref last) == 2, 1000);
        Assert.Equal(2, Volatile.Read(ref last));
        GC.KeepAlive(r);
    }

    // Several dependencies are read on flows of their own, outside the reaction's capture.
    [Theory(Timeout = 10000)]
    [InlineData(MemoFactoryOptions.None, false)]
    [InlineData(MemoFactoryOptions.None, true)]
    [InlineData(MemoFactoryOptions.DisableCausalityStamps, false)]
    [InlineData(MemoFactoryOptions.DisableCausalityStamps, true)]
    public async Task ReactionOnTwoMemos_ActingOnAValueItsParentReplaced_RunsAgain(MemoFactoryOptions options, bool parentIsClean)
    {
        var f = new MemoFactory(options: options);
        var (s, p, gate) = GatedSource(f);
        if (parentIsClean)
        {
            await p.Get();
        }
        var t = f.CreateSignal(0);
        var q = f.CreateMemoizR(async () => await t.Get());
        var last = -1;
        using var acting = new ManualResetEventSlim();
        using var finish = new ManualResetEventSlim();
        var r = f.CreateReaction(q, p, (_, v) =>
        {
            Volatile.Write(ref last, v);
            if (v == 1)
            {
                acting.Set();
                finish.Wait(5000);
            }
        });
        Assert.True(await Task.Run(() => acting.Wait(5000)));

        await WriteWithPRecomputedMidCascade(s, p, gate, 2, async () =>
        {
            finish.Set();
            await TestHelpers.WaitForConvergenceAsync(() => !r.IsPendingSnapshot);
        });

        await TestHelpers.WaitForConvergenceAsync(() => Volatile.Read(ref last) == 2, 1000);
        Assert.Equal(2, Volatile.Read(ref last));
        GC.KeepAlive(r);
    }
}
