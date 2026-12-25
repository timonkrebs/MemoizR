using System.Collections.Concurrent;
using MemoizR.Reactive;
using Microsoft.Extensions.Time.Testing;

namespace MemoizR.Tests;

// A write publishes its value and marks everything that depends on it in one step. These tests stop a
// write halfway through the marking and let another flow try to get in between. What a computation,
// another write or a reaction gets must not depend on how far the write has come.
public class AtomicWriteTests
{
    // The write has been to both, but not to p. A run of both would combine the new value of s with the
    // outdated one of p.
    [Fact(Timeout = 10000)]
    public async Task Memo_ReadInTheMiddleOfAWrite_SeesAllOfIt()
    {
        var f = new MemoFactory();
        var s = f.CreateSignal(1);
        var p = f.CreateMemoizR(async () => await s.Get());
        var both = f.CreateMemoizR(async () => (Direct: await s.Get(), ViaP: await p.Get()));
        var gate = new CascadeGate();
        s.AddObserver(both);
        s.AddObserver(gate);
        Assert.Equal((1, 1), await both.Get());

        Assert.Equal((2, 2), await InTheMiddleOf(() => s.Set(2), gate, both.Get));
    }

    // c finds p clean, but the write gets there first. It does not tell c, which is no observer of p yet.
    [Fact(Timeout = 10000)]
    public async Task Memo_FindingACleanMemoInTheMiddleOfAWrite_DoesNotKeepItsOldValue()
    {
        var f = new MemoFactory();
        var s = f.CreateSignal(1);
        var gate = new CascadeGate();
        s.AddObserver(gate);
        var p = f.CreateMemoizR(async () => await s.Get());
        Assert.Equal(1, await p.Get());
        var slow = new RecomputeGate();
        var c = f.CreateMemoizR(async () =>
        {
            await slow.PauseIfArmedAsync();
            return await p.Get();
        });
        slow.Arm();
        var evaluation = Task.Run(() => c.Get());
        await slow.ReadDone;

        await InTheMiddleOf(() => s.Set(2), gate, () =>
        {
            slow.Proceed();
            return evaluation;
        });

        Assert.Equal(2, await c.Get());
    }

    // The first write has told pair about the change, so the second one stops there: whoever is further
    // down knows already. That is only true once the first write is through.
    [Theory(Timeout = 10000)]
    [InlineData("signal")]
    [InlineData("signal without a stamp")]
    [InlineData("relative signal")]
    [InlineData("memo")]
    public async Task Write_InTheMiddleOfAnotherOne_IsVisibleToItsWriter(string kind)
    {
        var f = CreateFactory(kind);
        var (readA, writeA) = CreateSource(f, kind, 0);
        var (readB, writeB) = CreateSource(f, kind, 0);
        var pair = f.CreateMemoizR(async () => (A: await readA(), B: await readB()));
        var last = f.CreateMemoizR(async () => await pair.Get());
        var gate = new CascadeGate();
        pair.AddObserver(gate);
        Assert.Equal((0, 0), await last.Get());

        var seen = await InTheMiddleOf(() => writeA(1), gate, async () =>
        {
            await writeB(1);
            return await last.Get();
        });

        Assert.Equal(1, seen.B);
    }

    // The other write is not through yet, so nobody can mark p. Until then s must not show the new value
    // either, or it would not go with that of p.
    [Theory(Timeout = 10000)]
    [InlineData("signal")]
    [InlineData("signal without a stamp")]
    [InlineData("relative signal")]
    public async Task Set_WaitingForAnotherWrite_DoesNotShowItsValueYet(string kind)
    {
        var f = CreateFactory(kind);
        var (read, write) = CreateSource(f, kind, 1);
        var p = f.CreateMemoizR(async () => await read());
        var other = f.CreateSignal(0);
        var gate = new CascadeGate();
        other.AddObserver(gate);
        Assert.Equal(1, await p.Get());

        Task? waiting = null;
        var seen = await InTheMiddleOf(() => other.Set(1), gate, async () =>
        {
            waiting = Task.Run(() => write(2));
            await TestHelpers.WaitForConvergenceAsync(() => read().Result == 2, 50);
            return (Signal: await read(), Memo: await p.Get());
        });
        await waiting!;

        Assert.Equal(seen.Signal, seen.Memo);
        Assert.Equal(2, await p.Get());
    }

    // Without a debounce the reaction is ready to run as soon as near is marked, but far is not yet.
    [Fact(Timeout = 10000)]
    public async Task Reaction_ReachedInTheMiddleOfAWrite_DoesNotShowHalfOfIt()
    {
        var f = new MemoFactory();
        var s = f.CreateSignal(0);
        var near = f.CreateMemoizR(async () => await s.Get());
        var far = f.CreateMemoizR(async () => await s.Get());
        var gate = new CascadeGate();
        s.AddObserver(near);
        s.AddObserver(gate);
        var shown = new ConcurrentQueue<(int Near, int Far)>();
        var r = f.BuildReaction().AddDebounceTime(TimeSpan.Zero).CreateReaction(near, far, (x, y) => shown.Enqueue((x, y)));
        await TestHelpers.WaitForConvergenceAsync(() => shown.Count == 1 && !r.IsPendingSnapshot);

        await InTheMiddleOf(() => s.Set(1), gate, async () =>
        {
            await TestHelpers.WaitForConvergenceAsync(() => shown.Count > 1, 100);
            return shown.Count;
        });
        await TestHelpers.WaitForConvergenceAsync(() => shown.Contains((1, 1)));

        Assert.Equal<(int, int)>([(0, 0), (1, 1)], shown);
        GC.KeepAlive(r);
    }

    // view creates its inner memo anew in every run. If it could run before the write gets to the inner
    // memo, the write would only find the old one, which nobody reads any more, and the transition would
    // never hear of the reaction.
    [Fact(Timeout = 10000)]
    public async Task Transition_WhoseGraphIsRewiredInTheMiddleOfTheWrite_WaitsForTheReaction()
    {
        var timeProvider = new FakeTimeProvider();
        var f = new MemoFactory();
        var name = f.CreateSignal(0);
        var other = f.CreateSignal(0);
        var gate = new CascadeGate();
        name.AddObserver(gate);
        var view = f.CreateMemoizR(async () =>
        {
            var inner = f.CreateMemoizR(async () => await name.Get());
            return (Name: await inner.Get(), Other: await other.Get());
        });
        var shown = -1;
        var r = f.BuildReaction()
            .AddTimeProvider(timeProvider)
            .AddDebounceTime(TimeSpan.FromMinutes(5))
            .CreateReaction(view, v => Volatile.Write(ref shown, v.Name));
        await TestHelpers.WaitForConvergenceAsync(() => Volatile.Read(ref shown) == 0 && !r.IsPendingSnapshot);

        Transition? transition = null;
        await InTheMiddleOf(async () =>
        {
            using (transition = f.BeginTransition())
            {
                await name.Set(1);
            }
        }, gate, async () =>
        {
            await other.Set(1);
            return await view.Get();
        });

        Assert.False(transition!.Settled.IsCompleted);
        timeProvider.Advance(TimeSpan.FromMinutes(5));
        await transition.Settled;
        Assert.Equal(1, Volatile.Read(ref shown));
        GC.KeepAlive(r);
    }

    // A reaction of another factory does not wait for the write. It registers and then reads, so the
    // write has to publish its value before it looks for observers.
    [Fact(Timeout = 10000)]
    public async Task Reaction_CreatedInTheMiddleOfAWriteToAnotherFactory_ShowsIt()
    {
        var s = new MemoFactory().CreateSignal(1);
        var gate = new CascadeGate();
        s.AddObserver(gate);
        var shown = 0;

        var r = await InTheMiddleOf(() => s.Set(2), gate, async () =>
        {
            var r = new MemoFactory().BuildReaction().CreateReaction(s, v => Volatile.Write(ref shown, v));
            await TestHelpers.WaitForConvergenceAsync(() => Volatile.Read(ref shown) != 0 && !r.IsPendingSnapshot);
            return r;
        });

        await TestHelpers.WaitForConvergenceAsync(() => Volatile.Read(ref shown) == 2, 1000);
        Assert.Equal(2, Volatile.Read(ref shown));
        GC.KeepAlive(r);
    }

    // The function is user code, so nobody else may have to wait until it is done.
    [Fact(Timeout = 10000)]
    public async Task Set_WhoseFunctionIsStillRunning_DoesNotBlockOtherWrites()
    {
        var f = new MemoFactory();
        var relative = f.CreateEagerRelativeSignal(0);
        var s = f.CreateSignal(0);
        var slow = new RecomputeGate();
        slow.Arm();
        var writing = Task.Run(() => relative.Set(v =>
        {
            slow.PauseIfArmedAsync().Wait();
            return v + 1;
        }), TestContext.Current.CancellationToken);
        await slow.ReadDone;

        var other = Task.Run(() => s.Set(1), TestContext.Current.CancellationToken);
        await Task.WhenAny(other, Task.Delay(5000, TestContext.Current.CancellationToken));
        var isBlocked = !other.IsCompleted;
        slow.Proceed();
        await Task.WhenAll(writing, other);

        Assert.False(isBlocked);
    }

    // The clock is user code as well. Another flow can hold a lock that it needs, and be about to write.
    [Theory(Timeout = 10000)]
    [InlineData("signal")]
    [InlineData("relative signal")]
    [InlineData("memo")]
    public async Task Write_StartingAReaction_DoesNotBlockOtherWrites(string kind)
    {
        var timeProvider = new HookedTimeProvider();
        var f = new MemoFactory();
        var (read, write) = CreateSource(f, kind, 0);
        var m = f.CreateMemoizR(async () => await read());
        var last = -1;
        var r = f.BuildReaction().AddTimeProvider(timeProvider).CreateReaction(m, v => Volatile.Write(ref last, v));
        await TestHelpers.WaitForConvergenceAsync(() => Volatile.Read(ref last) == 0 && !r.IsPendingSnapshot);

        var isBlocked = false;
        timeProvider.OnCreateTimer = () =>
        {
            timeProvider.OnCreateTimer = null;
            isBlocked = !Task.Run(() => write(2)).Wait(5000);
        };
        await write(1);

        Assert.False(isBlocked);
        await TestHelpers.WaitForConvergenceAsync(() => Volatile.Read(ref last) == 2);
        Assert.Equal(2, Volatile.Read(ref last));
        GC.KeepAlive(r);
    }

    // To register a reaction can complete Settled, and that calls the SynchronizationContext of whoever
    // awaits it. So the transition must not hear of the reaction as long as the write blocks everybody else.
    [Fact(Timeout = 10000)]
    public async Task Transition_HearsOfItsReactions_OnceTheGraphIsMarked()
    {
        var f = new MemoFactory();
        var s = f.CreateSignal(0);
        var gate = new CascadeGate();
        var r = f.CreateReaction(s, _ => { });
        await TestHelpers.WaitForConvergenceAsync(() => s.Observers.Length == 1 && !r.IsPendingSnapshot);
        s.AddObserver(gate);

        using var transition = f.BeginTransition();
        var isPending = await InTheMiddleOf(() => s.Set(1), gate, () => Task.FromResult(transition.IsPending));
        transition.Dispose();
        await transition.Settled;

        Assert.False(isPending);
        GC.KeepAlive(r);
    }

    private static MemoFactory CreateFactory(string kind)
        => new(options: kind == "signal without a stamp" ? MemoFactoryOptions.DisableCausalityStamps : MemoFactoryOptions.None);

    // What can be written to. For a memo that is an Invalidate, after something outside the graph has changed.
    private static (Func<Task<int>> Read, Func<int, Task> Write) CreateSource(MemoFactory f, string kind, int value)
    {
        switch (kind)
        {
            case "relative signal":
                var relative = f.CreateEagerRelativeSignal(value);
                return (relative.Get, x => relative.Set(_ => x));
            case "memo":
                var memo = f.CreateMemoizR(() => Task.FromResult(value));
                return (memo.Get, x =>
                {
                    value = x;
                    return memo.Invalidate();
                });
            default:
                var signal = f.CreateSignal(value);
                return (signal.Get, signal.Set);
        }
    }

    // The other flow gets 100 ms to get in between, then the write goes on.
    private static async Task<T> InTheMiddleOf<T>(Func<Task> write, CascadeGate gate, Func<Task<T>> other)
    {
        gate.Arm();
        var writing = Task.Run(write);
        await gate.Reached;
        var running = Task.Run(other);
        await Task.WhenAny(running, Task.Delay(100));
        gate.Proceed();
        await writing;
        return await running;
    }
}
