using System.Collections.Concurrent;
using System.Collections.Immutable;
using MemoizR.Reactive;
using MemoizR.StructuredConcurrency;

namespace MemoizR.Tests;

// A node that was computed from a value its parent has replaced stays dirty (see
// CacheStateCell.TryCommitClean and LostInvalidationTests). These tests pin the other side of that
// rule: a node that is up to date is cached, and nothing keeps the graph busy.
public class ReplacedReadTests
{
    // Two flows can meet between the moment p publishes a new value and the moment it marks its
    // observers. Whoever got the new value in between is not outdated by that mark.
    [Theory(Timeout = 10000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Memo_ReadingANewValueBeforeItsMarkArrives_IsCached(bool comparisonIsSlow)
    {
        var f = new MemoFactory();
        var s = f.CreateSignal(1);
        var t = f.CreateSignal(1);
        RecomputeGate comparison = new(), marks = new();
        var p = f.CreateMemoizR(async () => new SlowToCompare(await s.Get(), comparison));
        p.AddObserver(new CascadeGate { Marks = marks });
        var slow = new RecomputeGate();
        var evaluations = 0;
        var c = f.CreateMemoizR(async () =>
        {
            evaluations++;
            var sum = await t.Get() + (await p.Get()).Value;
            await slow.PauseIfArmedAsync();
            return sum;
        });
        Assert.Equal(2, await c.Get());

        await s.Set(2);
        await t.Set(2); // c recomputes because of t, without checking p first
        var held = comparisonIsSlow ? comparison : marks;
        held.Arm();
        var recompute = Task.Run(() => p.Get());
        await held.ReadDone;

        slow.Arm();
        var evaluation = Task.Run(() => c.Get());
        await Task.WhenAny(slow.ReadDone, Task.Delay(100, TestContext.Current.CancellationToken)); // p may hold c back until it has compared
        held.Proceed();
        await recompute;
        slow.Proceed();
        Assert.Equal(4, await evaluation);

        Assert.Equal(4, await c.Get());
        Assert.Equal(2, evaluations);
    }

    [Sendable]
    private sealed class SlowToCompare(int value, RecomputeGate comparison)
    {
        public int Value => value;

        public override bool Equals(object? obj)
        {
            comparison.PauseIfArmedAsync().Wait();
            return obj is SlowToCompare other && other.Value == value;
        }

        public override int GetHashCode() => value;
    }

    // Nobody reads p, so its observers know after the first write. Only a run that fails, whichever it
    // is, makes the next cascade go all the way once more.
    [Fact(Timeout = 10000)]
    public async Task Cascade_StopsWhereTheObserversKnow_UntilARunFails()
    {
        var f = new MemoFactory();
        var s = f.CreateSignal(1);
        var p = f.CreateMemoizR(async () => await s.Get());
        var observer = new CascadeGate();
        p.AddObserver(observer);
        await p.Get();
        var other = f.CreateMemoizR(async () => await s.Get() is var v && v == 4 ? throw new InvalidOperationException("boom") : v);

        foreach (var value in Enumerable.Range(2, 2))
        {
            await s.Set(value);
            await other.Get();
        }
        Assert.Equal(1, observer.Cascades);

        await s.Set(4);
        await Assert.ThrowsAsync<InvalidOperationException>(other.Get);
        Assert.Equal(1, observer.Cascades);
        await s.Set(5);
        await s.Set(6);
        Assert.Equal(2, observer.Cascades);
    }

    // Arrays have no value equality, so every result of the race counts as a different value.
    private static ConcurrentRace<ImmutableArray<int>, int> FreshResults(MemoFactory f, Signal<int> s, Action? onRun = null)
        => f.CreateConcurrentRace<ImmutableArray<int>, int>(() => s.Get(), async (_, v) =>
        {
            onRun?.Invoke();
            await Task.Yield();
            return [v];
        });

    [Fact(Timeout = 10000)]
    public async Task Memos_OverTheSameRace_DoNotOutdateEachOther()
    {
        var f = new MemoFactory();
        var s = f.CreateSignal(1);
        var broken = true;
        var runs = 0;
        var race = FreshResults(f, s, () => runs += broken ? throw new InvalidOperationException("boom") : 1);
        await Assert.ThrowsAnyAsync<Exception>(race.Get); // the first result after it outdates the observers, the others do not
        broken = false;
        var a = f.CreateMemoizR(async () => await race.Get());
        var b = f.CreateMemoizR(async () => await race.Get());

        Assert.Equal([1, 1, 1, 1], new[] { await a.Get(), await b.Get(), await a.Get(), await b.Get() }.SelectMany(v => v));
        Assert.Equal(2, runs);

        await s.Set(2);
        Assert.Equal([2, 2, 2, 2], new[] { await a.Get(), await b.Get(), await a.Get(), await b.Get() }.SelectMany(v => v));
        Assert.Equal(4, runs);
    }

    [Theory(Timeout = 10000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Memo_ReadingAMemoOverARaceAgain_IsCached(bool readsTheRaceInBetween)
    {
        var f = new MemoFactory();
        var race = FreshResults(f, f.CreateSignal(1));
        var a = f.CreateMemoizR(async () => await race.Get());
        var b = f.CreateMemoizR(async () => await race.Get());
        var evaluations = 0;
        var c = f.CreateMemoizR(async () =>
        {
            evaluations++;
            return (await a.Get())[0] + (readsTheRaceInBetween ? await race.Get() : await b.Get())[0] + (await a.Get())[0];
        });

        Assert.Equal(3, await c.Get());
        Assert.Equal(3, await c.Get());
        Assert.Equal(1, evaluations);
    }

    // Checking its sources is what marks the memo dirty here, it has not been written to since.
    [Fact(Timeout = 10000)]
    public async Task Memo_OverARaceThatRecovered_FollowsWithoutAWrite()
    {
        var f = new MemoFactory();
        var s = f.CreateSignal(1);
        var broken = false;
        var race = f.CreateConcurrentRace<int, int>(() => s.Get(), async (_, v) =>
        {
            await Task.Yield();
            return Volatile.Read(ref broken) ? throw new InvalidOperationException("boom") : v;
        });
        var m = f.CreateMemoizR(async () => await race.Get());
        Assert.Equal(1, await m.Get());

        Volatile.Write(ref broken, true);
        await s.Set(2);
        await Assert.ThrowsAnyAsync<Exception>(() => m.Get());

        Volatile.Write(ref broken, false);
        Assert.Equal(2, await m.Get());
    }

    // A race is not cached, so checking it means running it again.
    [Fact(Timeout = 10000)]
    public async Task Memo_CheckingARaceThatBringsAnotherResult_Recomputes()
    {
        var f = new MemoFactory();
        var result = 1;
        var race = f.CreateConcurrentRace<int, int>(() => Task.FromResult(0), async (_, _) =>
        {
            await Task.Yield();
            return Volatile.Read(ref result);
        });
        var s = f.CreateSignal(10);
        var p = f.CreateMemoizR(async () => await s.Get() / 10);
        var m = f.CreateMemoizR(async () => await race.Get() + await p.Get());
        Assert.Equal(2, await m.Get());
        Volatile.Write(ref result, 5);
        Assert.Equal(2, await m.Get());

        await s.Set(11);
        Assert.Equal(6, await m.Get());
    }

    [Fact(Timeout = 10000)]
    public async Task Reaction_ReadingAMemoOverARaceTwice_ComesToRest()
    {
        var f = new MemoFactory();
        var s = f.CreateSignal(1);
        var race = FreshResults(f, s);
        var a = f.CreateMemoizR(async () => await race.Get());
        var b = f.CreateMemoizR(async () => await race.Get());
        var last = 0;
        var r = f.BuildReaction().CreateAdvancedReaction(async () =>
        {
            Volatile.Write(ref last, (await a.Get())[0] + (await b.Get())[0] + (await a.Get())[0]);
        });
        await TestHelpers.WaitForConvergenceAsync(() => Volatile.Read(ref last) == 3 && !r.IsPendingSnapshot, 1000);
        Assert.False(r.IsPendingSnapshot);

        var transition = f.BeginTransition();
        await s.Set(2);
        transition.Dispose();
        await transition.Settled;
        await TestHelpers.WaitForConvergenceAsync(() => !r.IsPendingSnapshot, 1000);
        Assert.False(r.IsPendingSnapshot);
        Assert.Equal(6, Volatile.Read(ref last));
        GC.KeepAlive(r);
    }

    // p is recomputed to the same value while the reaction runs, before the cascade of that write
    // gets there. q marks the reaction in its own flow, so it has something to compare. (A write to
    // t reaches the reaction directly and through q, hence the debounce.)
    [Fact(Timeout = 10000)]
    public async Task Reaction_OnAParentRecomputedToAnEqualValue_DoesNotRepeatItsSideEffect()
    {
        var f = new MemoFactory();
        var s = f.CreateSignal(10);
        var t = f.CreateSignal(1);
        var p = f.CreateMemoizR(async () => await s.Get() / 10);
        var q = f.CreateMemoizR(async () => await t.Get() * 2);
        var cascade = new CascadeGate();
        p.AddObserver(cascade);
        var slow = new RecomputeGate();
        var effects = new ConcurrentQueue<string>();
        var r = f.BuildReaction().AddDebounceTime(TimeSpan.FromMilliseconds(250)).CreateAdvancedReaction(async () =>
        {
            var x = await t.Get();
            var y = await p.Get();
            await slow.PauseIfArmedAsync();
            effects.Enqueue($"{x},{y},{await q.Get()}");
        });
        await TestHelpers.WaitForConvergenceAsync(() => effects.Count == 1 && !r.IsPendingSnapshot);

        slow.Arm();
        await t.Set(2);
        await slow.ReadDone;

        cascade.Arm();
        var write = Task.Run(() => s.Set(11), TestContext.Current.CancellationToken);
        await cascade.Reached;
        Assert.Equal(1, await Task.Run(() => p.Get()));
        slow.Proceed();
        await TestHelpers.WaitForConvergenceAsync(() => effects.Count >= 2 && !r.IsPendingSnapshot);
        cascade.Proceed();
        await write;

        await TestHelpers.WaitForConvergenceAsync(() => !r.IsPendingSnapshot);
        Assert.Equal(["1,1,2", "2,1,4"], effects);
        GC.KeepAlive(r);
    }

    // The reaction never got the fault, whoever else did, so p's old value is still the one it has
    // acted on.
    [Theory(Timeout = 10000)]
    [InlineData("nobody")]
    [InlineData("a caller")]
    [InlineData("a memo")]
    public async Task Reaction_OnAParentThatRecoveredToTheSameValue_DoesNotRepeatItsSideEffect(string whoElseGetsTheFault)
    {
        var f = new MemoFactory();
        var s = f.CreateSignal(1);
        var p = f.CreateMemoizR(async () => await s.Get() is var v && v == 2 ? throw new InvalidOperationException("boom") : v);
        var effects = new ConcurrentQueue<int>();
        var r = f.BuildReaction().AddDebounceTime(TimeSpan.FromMilliseconds(50)).CreateReaction(p, effects.Enqueue);
        await TestHelpers.WaitForConvergenceAsync(() => effects.Count == 1 && !r.IsPendingSnapshot);

        await s.Set(2);
        var fallback = f.CreateMemoizR(async () =>
        {
            try { return await p.Get(); } catch (InvalidOperationException) { return -1; }
        });
        if (whoElseGetsTheFault != "nobody")
        {
            await Record.ExceptionAsync(() => whoElseGetsTheFault == "a memo" ? fallback.Get() : p.Get());
        }
        await TestHelpers.WaitForConvergenceAsync(() => whoElseGetsTheFault == "nobody" ? r.LastStabilizationFault != null : !r.IsPendingSnapshot);
        await s.Set(1);
        await TestHelpers.WaitForConvergenceAsync(() => !r.IsPendingSnapshot);
        Assert.Equal([1], effects);

        await s.Set(3);
        await TestHelpers.WaitForConvergenceAsync(() => effects.Count == 2);
        Assert.Equal([1, 3], effects);
        GC.KeepAlive(r);
    }

    // While its new source is down, the memo serves its last good value. Reading that must not run
    // the source again, let alone wait for it.
    [Theory(Timeout = 10000)]
    [InlineData("memo")]
    [InlineData("map")]
    [InlineData("reduce")]
    public async Task Memo_ServingItsLastGoodValue_DoesNotRetryTheSourceThatFailed(string kind)
    {
        var f = new MemoFactory();
        var useP = f.CreateSignal(false);
        var runs = 0;
        var p = f.CreateMemoizR<int>(async () =>
        {
            runs++;
            await Task.Yield();
            throw new InvalidOperationException("down");
        });
        async Task<int> Compute() => await useP.Get() ? await p.Get() : 1;
        var map = f.CreateConcurrentMap(async _ => await Compute());
        Func<Task<int>> c = kind switch
        {
            "map" => async () => (await map.Get()).Single(),
            "reduce" => f.CreateConcurrentMapReduce((x, y) => x + y, async _ => await Compute()).Get,
            _ => f.CreateMemoizR(Compute).Get,
        };
        Assert.Equal(1, await c());

        await useP.Set(true);
        await Assert.ThrowsAnyAsync<Exception>(c);
        int[] served = [await c(), await c(), await c()];
        Assert.Equal([1, 1, 1], served);
        Assert.Equal(1, runs);
    }

    // p recovers to its last value, which is new to c only once.
    [Fact(Timeout = 10000)]
    public async Task Memo_WhoseSourceRecovered_IgnoresAnEqualValueAgain()
    {
        var f = new MemoFactory();
        var s = f.CreateSignal(1);
        var p = f.CreateMemoizR(async () => await s.Get() is var v && v == 2 ? throw new InvalidOperationException("boom") : v % 2);
        Assert.Equal(1, await p.Get());
        await s.Set(2);
        var evaluations = 0;
        var c = f.CreateMemoizR(async () =>
        {
            evaluations++;
            try { return await p.Get(); } catch (InvalidOperationException) { return -1; }
        });
        Assert.Equal(-1, await c.Get());
        await s.Set(3);
        Assert.Equal(1, await c.Get());
        Assert.Equal(2, evaluations);

        await s.Set(5);
        Assert.Equal(1, await c.Get());
        Assert.Equal(2, evaluations);
    }

    [Fact(Timeout = 10000)]
    public async Task Memo_WhoseComparisonReadsASignal_DoesNotDependOnIt()
    {
        var f = new MemoFactory();
        var s = f.CreateSignal(1);
        var tolerance = f.CreateSignal(0);
        var evaluations = 0;
        var p = f.CreateMemoizR(async () =>
        {
            evaluations++;
            return new Tolerant(await s.Get(), tolerance);
        });
        var c = f.CreateMemoizR(async () => (await p.Get()).Value);
        Assert.Equal(1, await c.Get());
        await s.Set(2);
        Assert.Equal(2, await c.Get());
        Assert.Empty(tolerance.Observers);

        await tolerance.Set(1);
        Assert.Equal(2, await c.Get());
        Assert.Equal(2, evaluations);
    }

    [Sendable]
    private sealed class Tolerant(int value, Signal<int> tolerance)
    {
        public int Value => value;

        public override bool Equals(object? obj)
            => obj is Tolerant other && Math.Abs(other.Value - value) <= tolerance.Get().GetAwaiter().GetResult();

        public override int GetHashCode() => 0;
    }

    // The parent scan finds p faulted and q changed. The reaction runs because of q, falls back for
    // p, and p recovers before the commit. The run counts, so p's fault is not the wavefront's.
    [Fact(Timeout = 10000)]
    public async Task Transition_OverAReactionWhoseFaultedParentRecovered_SettlesWithoutAFault()
    {
        var f = new MemoFactory();
        var broken = true;
        var p = f.CreateMemoizR(async () =>
        {
            await Task.Yield();
            return Volatile.Read(ref broken) ? throw new InvalidOperationException("boom") : 3;
        });
        var s = f.CreateSignal(1);
        var q = f.CreateMemoizR(async () => await s.Get());
        var slow = new RecomputeGate();
        var last = 0;
        var r = f.BuildReaction().CreateAdvancedReaction(async () =>
        {
            try { await p.Get(); } catch (InvalidOperationException) { }
            await slow.PauseIfArmedAsync();
            Volatile.Write(ref last, await q.Get());
        });
        await TestHelpers.WaitForConvergenceAsync(() => Volatile.Read(ref last) == 1 && !r.IsPendingSnapshot);

        slow.Arm();
        var transition = f.BeginTransition();
        await s.Set(5);
        transition.Dispose();
        await slow.ReadDone;
        Volatile.Write(ref broken, false);
        Assert.Equal(3, await Task.Run(() => p.Get()));
        slow.Proceed();

        await transition.Settled;
        Assert.Equal(5, Volatile.Read(ref last));
        await TestHelpers.WaitForConvergenceAsync(() => !r.IsPendingSnapshot);
        Assert.Null(r.LastStabilizationFault);
    }
}
