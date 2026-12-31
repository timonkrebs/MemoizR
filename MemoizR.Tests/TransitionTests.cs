using MemoizR.Reactive;

namespace MemoizR.Tests;

// Phase 2 of ADR 0007: transition scopes (BeginTransition / Settled / Pending) and the
// per-reaction IsPending flag. The gated AdvancedReaction bodies make the pending windows
// deterministic: an effect parked on a TaskCompletionSource cannot commit, so IsPending is
// provably true at the assertion point.
public class TransitionTests
{
    [Fact(Timeout = 5000)]
    public async Task Transition_SettlesAfterTheReachedReactionCommits()
    {
        var f = new MemoFactory();
        var v = f.CreateSignal(1);
        var observed = 0;
        var r = f.BuildReaction().CreateReaction(v, x => Volatile.Write(ref observed, x));
        await TestHelpers.WaitForConvergenceAsync(() => Volatile.Read(ref observed) == 1);

        var t = f.BeginTransition();
        await v.Set(5);
        t.Dispose();

        await t.Settled;
        Assert.False(t.IsPending);
        Assert.Equal(5, Volatile.Read(ref observed));
    }

    [Fact(Timeout = 5000)]
    public async Task Transition_AwaitUsing_IsTheOnSettledAnalog()
    {
        var f = new MemoFactory();
        var v = f.CreateSignal(1);
        var observed = 0;
        var r = f.BuildReaction().CreateReaction(v, x => Volatile.Write(ref observed, x));
        await TestHelpers.WaitForConvergenceAsync(() => Volatile.Read(ref observed) == 1);

        await using (var t = f.BeginTransition())
        {
            await v.Set(7);
        }

        // DisposeAsync sealed the scope and awaited settlement: the effect has applied.
        Assert.Equal(7, Volatile.Read(ref observed));
    }

    [Fact(Timeout = 5000)]
    public async Task Transition_IsPendingWhileTheEffectIsInFlight()
    {
        var f = new MemoFactory();
        var v = f.CreateSignal(1);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var r = f.BuildReaction().CreateAdvancedReaction(async () =>
        {
            var x = await v.Get();
            if (x == 5)
            {
                await gate.Task;
            }
        });
        await TestHelpers.WaitForConvergenceAsync(() => !r.IsPendingSnapshot);

        var t = f.BeginTransition();
        await v.Set(5);
        t.Dispose();

        // The effect is parked on the gate, so it cannot have committed: both the transition
        // and the reaction are deterministically pending here.
        Assert.True(t.IsPending);
        Assert.True(await t.Pending.Get());
        Assert.True(r.IsPendingSnapshot);
        Assert.True(await r.IsPending.Get());

        gate.SetResult();
        await t.Settled;
        Assert.False(t.IsPending);

        // The reactive projections are published from a detached pump; they converge.
        await TestHelpers.WaitForConvergenceAsync(() => t.Pending.Get().Result == false);
        await TestHelpers.WaitForConvergenceAsync(() => r.IsPending.Get().Result == false);
        Assert.False(r.IsPendingSnapshot);
    }

    [Fact(Timeout = 5000)]
    public async Task Transition_MemoOnlyWavefront_SettlesAtDispose()
    {
        var f = new MemoFactory();
        var v = f.CreateSignal(1);
        var m = f.CreateMemoizR(async () => await v.Get() * 2);
        Assert.Equal(2, await m.Get());

        var t = f.BeginTransition();
        await v.Set(5);

        // Pull-based laziness: no reaction was reached, so nothing is in flight (the memo
        // recomputes whenever someone pulls) -- the transition settles at the seal.
        Assert.False(t.IsPending);
        t.Dispose();
        await t.Settled;
    }

    [Fact(Timeout = 5000)]
    public async Task Transition_DisposedWithoutWrites_SettlesImmediately()
    {
        var f = new MemoFactory();
        var t = f.BeginTransition();
        t.Dispose();
        await t.Settled;
        Assert.False(t.IsPending);
    }

    [Fact(Timeout = 5000)]
    public async Task Transition_TracksEveryReachedReaction()
    {
        var f = new MemoFactory();
        var v = f.CreateSignal(1);
        var gate1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var r1 = f.BuildReaction().CreateAdvancedReaction(async () =>
        {
            if (await v.Get() == 5) await gate1.Task;
        });
        var r2 = f.BuildReaction().CreateAdvancedReaction(async () =>
        {
            if (await v.Get() == 5) await gate2.Task;
        });
        await TestHelpers.WaitForConvergenceAsync(() => !r1.IsPendingSnapshot && !r2.IsPendingSnapshot);

        var t = f.BeginTransition();
        await v.Set(5);
        t.Dispose();

        Assert.True(t.IsPending);
        gate1.SetResult();
        await TestHelpers.WaitForConvergenceAsync(() => !r1.IsPendingSnapshot);
        Assert.True(t.IsPending); // one of two reached reactions is still in flight

        gate2.SetResult();
        await t.Settled;
        Assert.False(t.IsPending);
    }

    [Fact(Timeout = 5000)]
    public async Task Transition_ReachesReactionsThroughDerivedMemos()
    {
        var f = new MemoFactory();
        var v = f.CreateSignal(1);
        var m = f.CreateMemoizR(async () => await v.Get() * 2);
        var observed = 0;
        var r = f.BuildReaction().CreateReaction(m, x => Volatile.Write(ref observed, x));
        await TestHelpers.WaitForConvergenceAsync(() => Volatile.Read(ref observed) == 2);

        // The invalidation cascade runs synchronously on the tagged flow, so the transition
        // sees the whole transitive wavefront, not just the signal's direct observers: the
        // settlement below can only be correct if the reaction registered through the memo.
        await using (var t = f.BeginTransition())
        {
            await v.Set(5);
        }

        Assert.Equal(10, Volatile.Read(ref observed));
    }

    [Fact(Timeout = 5000)]
    public async Task Transition_FaultedEffect_FaultsSettled()
    {
        var f = new MemoFactory();
        var v = f.CreateSignal(1);
        var r = f.BuildReaction().CreateAdvancedReaction(async () =>
        {
            if (await v.Get() == 5)
            {
                throw new InvalidOperationException("boom");
            }
        });
        await TestHelpers.WaitForConvergenceAsync(() => !r.IsPendingSnapshot);

        var t = f.BeginTransition();
        await v.Set(5);
        t.Dispose();

        var aggregate = await Assert.ThrowsAsync<AggregateException>(() => t.Settled);
        var inner = Assert.Single(aggregate.InnerExceptions);
        Assert.Equal("boom", Assert.IsType<InvalidOperationException>(inner).Message);
        Assert.False(t.IsPending);
    }

    [Fact(Timeout = 5000)]
    public async Task Transition_DisposedReaction_ReleasesTheTransition()
    {
        var f = new MemoFactory();
        var v = f.CreateSignal(1);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var r = f.BuildReaction().CreateAdvancedReaction(async () =>
        {
            if (await v.Get() == 5) await gate.Task;
        });
        await TestHelpers.WaitForConvergenceAsync(() => !r.IsPendingSnapshot);

        var t = f.BeginTransition();
        await v.Set(5);
        t.Dispose();
        Assert.True(t.IsPending);

        // A dead reaction can never commit; the transition must not stay pending forever.
        r.Dispose();
        await t.Settled;
        Assert.False(t.IsPending);
        gate.SetResult(); // unpark the abandoned effect
    }

    [Fact(Timeout = 5000)]
    public async Task Reaction_IsPending_CoversResumeUpdates()
    {
        var f = new MemoFactory();
        var v = f.CreateSignal(1);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var r = f.BuildReaction().CreateAdvancedReaction(async () =>
        {
            if (await v.Get() == 5)
            {
                await gate.Task;
            }
        });
        await TestHelpers.WaitForConvergenceAsync(() => !r.IsPendingSnapshot);

        // Paused: the scheduled update parks out without executing, draining the counter.
        r.Pause();
        await v.Set(5);
        await TestHelpers.WaitForConvergenceAsync(() => !r.IsPendingSnapshot);

        // The resume update runs the arbitrary-length effect; the pending flag must cover it.
        var resume = r.Resume();
        await TestHelpers.WaitForConvergenceAsync(() => r.IsPendingSnapshot);
        Assert.True(r.IsPendingSnapshot);

        gate.SetResult();
        await resume;
        Assert.False(r.IsPendingSnapshot);
        await TestHelpers.WaitForConvergenceAsync(() => !r.IsPending.Get().Result);
    }

    [Fact(Timeout = 5000)]
    public async Task Transition_PausedReaction_KeepsPendingUntilResumeCommits()
    {
        var f = new MemoFactory();
        var v = f.CreateSignal(1);
        var observed = 0;
        var r = f.BuildReaction().CreateReaction(v, x => Volatile.Write(ref observed, x));
        await TestHelpers.WaitForConvergenceAsync(() => Volatile.Read(ref observed) == 1);

        r.Pause();
        var t = f.BeginTransition();
        await v.Set(5);
        t.Dispose();

        // The paused update ran and parked dirty without committing: the reaction itself is
        // not pending (nothing scheduled) but the transition honestly still is.
        await TestHelpers.WaitForConvergenceAsync(() => !r.IsPendingSnapshot);
        Assert.True(t.IsPending);
        Assert.NotEqual(5, Volatile.Read(ref observed));

        await r.Resume();
        await t.Settled;
        Assert.Equal(5, Volatile.Read(ref observed));
    }

    [Fact(Timeout = 5000)]
    public async Task Transition_ParentFaultDuringCheck_FaultsSettled()
    {
        var f = new MemoFactory();
        var v = f.CreateSignal(1);
        var shouldThrow = false;
        var m = f.CreateMemoizR(async () =>
        {
            var x = await v.Get();
            if (Volatile.Read(ref shouldThrow))
            {
                throw new InvalidOperationException("parent boom");
            }
            return x;
        });
        var observed = 0;
        var r = f.BuildReaction().CreateReaction(m, x => Volatile.Write(ref observed, x));
        await TestHelpers.WaitForConvergenceAsync(() => Volatile.Read(ref observed) == 1);

        // The write reaches the reaction only as CacheCheck; the parent scan then hits the
        // faulting memo, no commit follows, and nothing reschedules -- the transition must
        // hear the fault instead of hanging on a wavefront that already failed.
        Volatile.Write(ref shouldThrow, true);
        var t = f.BeginTransition();
        await v.Set(5);
        t.Dispose();

        var aggregate = await Assert.ThrowsAsync<AggregateException>(() => t.Settled);
        var inner = Assert.Single(aggregate.InnerExceptions);
        Assert.Equal("parent boom", Assert.IsType<InvalidOperationException>(inner).Message);
        Assert.False(t.IsPending);
        Assert.Equal(1, Volatile.Read(ref observed)); // the effect never ran with a broken parent
    }

    [Fact(Timeout = 5000)]
    public async Task Transition_InitialReactionRun_DoesNotJoinTheWavefront()
    {
        var f = new MemoFactory();
        var v = f.CreateSignal(1);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // A reaction BUILT inside the scope, with a parked initial run: creation is not a
        // write, so the transition (which performed no Sets) settles at the seal instead of
        // waiting on the eager first run.
        var t = f.BeginTransition();
        var r = f.BuildReaction().CreateAdvancedReaction(async () =>
        {
            await v.Get();
            await gate.Task;
        });
        t.Dispose();
        Assert.False(t.IsPending);
        await t.Settled;

        gate.SetResult();
        await TestHelpers.WaitForConvergenceAsync(() => !r.IsPendingSnapshot);
    }

    [Fact(Timeout = 5000)]
    public async Task Transition_RedundantDispose_DoesNotClobberANewerAmbientScope()
    {
        var f = new MemoFactory();
        var v = f.CreateSignal(1);
        var observed = 0;
        var r = f.BuildReaction().CreateReaction(v, x => Volatile.Write(ref observed, x));
        await TestHelpers.WaitForConvergenceAsync(() => Volatile.Read(ref observed) == 1);

        var t1 = f.BeginTransition();
        t1.Dispose();

        // A second scope is now ambient; a redundant second Dispose of the OLD scope must not
        // restore its stale prior over the active one -- t2 would silently stop tracking.
        var t2 = f.BeginTransition();
        t1.Dispose();
        Assert.Same(t2, TransitionFlow.Current);

        await v.Set(5);
        t2.Dispose();
        await t2.Settled;
        Assert.Equal(5, Volatile.Read(ref observed));
    }

    [Fact(Timeout = 5000)]
    public async Task Transition_WritesAfterSeal_DoNotExtendTheWavefront()
    {
        var f = new MemoFactory();
        var v1 = f.CreateSignal(1);
        var v2 = f.CreateSignal(1);
        var gate1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var r1 = f.BuildReaction().CreateAdvancedReaction(async () =>
        {
            if (await v1.Get() == 5) await gate1.Task;
        });
        var r2 = f.BuildReaction().CreateAdvancedReaction(async () =>
        {
            if (await v2.Get() == 9) await gate2.Task;
        });
        await TestHelpers.WaitForConvergenceAsync(() => !r1.IsPendingSnapshot && !r2.IsPendingSnapshot);

        var t = f.BeginTransition();
        await v1.Set(5);
        t.Dispose();
        Assert.True(t.IsPending); // r1 is parked, the sealed wavefront is {r1}

        // Fire-and-forget work that escaped the scope still carries the tag: its write must not
        // extend the SEALED wavefront -- r2 stays parked forever, so joining it would hang
        // settlement on a write the scope never made.
        TransitionFlow.Current = t;
        await v2.Set(9);
        TransitionFlow.Suppress();

        gate1.SetResult();
        await t.Settled; // settles on r1 alone
        Assert.False(t.IsPending);
        gate2.SetResult(); // unpark the stray effect
    }

    [Fact(Timeout = 5000)]
    public async Task Transition_ParentFaultWithSuccessfulRerun_SettlesClean_WithoutAFaultRecord()
    {
        var f = new MemoFactory();
        var va = f.CreateSignal(1);
        var vb = f.CreateSignal(1);
        var faultA = false;
        var mA = f.CreateMemoizR(async () =>
        {
            var x = await va.Get();
            if (Volatile.Read(ref faultA))
            {
                throw new InvalidOperationException("A boom");
            }
            return x;
        });
        var mB = f.CreateMemoizR(async () => await vb.Get() * 2);
        var observed = 0;
        var timeProvider = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        var r = f.BuildReaction().AddTimeProvider(timeProvider).CreateAdvancedReaction(async () =>
        {
            try
            {
                await mA.Get();
            }
            catch
            {
                // Tolerated: the body falls back to B alone.
            }
            Volatile.Write(ref observed, await mB.Get());
        });
        await TestHelpers.WaitForConvergenceAsync(() => Volatile.Read(ref observed) == 2);

        // Inside the transition, parent A's recompute faults during the scan but parent B's
        // change dirties the reaction and its rerun commits: the wavefront stabilized, so the
        // transition settles clean and the scan fault must NOT be recorded over the commit.
        Volatile.Write(ref faultA, true);
        var t = f.BeginTransition();
        await va.Set(2);
        await vb.Set(5);
        t.Dispose();
        timeProvider.Advance(TimeSpan.FromSeconds(1)); // one update for both writes

        await t.Settled;
        Assert.Equal(10, Volatile.Read(ref observed));
        Assert.Null(r.LastStabilizationFault);
    }

    [Fact(Timeout = 5000)]
    public async Task Transition_FaultThatBeatsRegistration_IsRecovered()
    {
        var f = new MemoFactory();
        var v = f.CreateSignal(1);
        var r = f.BuildReaction().CreateAdvancedReaction(async () =>
        {
            if (await v.Get() == 5)
            {
                throw new InvalidOperationException("boom");
            }
        });
        await TestHelpers.WaitForConvergenceAsync(() => !r.IsPendingSnapshot);

        // Fault once with NO transition listening: only the (token, exception) record remains.
        await v.Set(5);
        await TestHelpers.WaitForConvergenceAsync(() => r.LastStabilizationFault != null);

        // A registration whose threshold the recorded fault token satisfies must recover the
        // fault instead of waiting for a commit that will never come -- the fault mirror of the
        // LastCleanCommitToken recovery, driven directly through the internal registration.
        var t = f.BeginTransition();
        t.RegisterReached(r, r.LastStabilizationFault!.Token);
        t.Dispose();

        var aggregate = await Assert.ThrowsAsync<AggregateException>(() => t.Settled);
        Assert.Contains(aggregate.InnerExceptions, e => e.Message == "boom");
        Assert.False(t.IsPending);
    }

    // Parallel writes can register in any order. Here the clock of another reaction holds up the thread of
    // the first one: by the time it registers, the reaction has run for it and has failed on the second.
    [Fact(Timeout = 10000)]
    public async Task Transition_WhoseFirstWriteRegistersLast_KeepsTheFaultOfTheSecond()
    {
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        var slowClock = new HookedTimeProvider();
        var f = new MemoFactory();
        var a = f.CreateSignal(0);
        var b = f.CreateSignal(0);
        var other = f.BuildReaction().AddTimeProvider(slowClock).CreateReaction(a, _ => { });
        await TestHelpers.WaitForConvergenceAsync(() => !other.IsPendingSnapshot);
        var r = f.BuildReaction().AddTimeProvider(clock).CreateReaction(a, b, (_, x) =>
        {
            if (x == 5)
            {
                throw new InvalidOperationException("boom");
            }
        });
        await TestHelpers.WaitForConvergenceAsync(() => !r.IsPendingSnapshot);
        await b.Set(1); // starts the update that the first write is going to rely on

        using var isHeldUp = new ManualResetEventSlim();
        using var proceed = new ManualResetEventSlim();
        slowClock.OnCreateTimer = () =>
        {
            isHeldUp.Set();
            proceed.Wait();
        };
        var t = f.BeginTransition();
        var first = Task.Run(() => a.Set(1), TestContext.Current.CancellationToken);
        isHeldUp.Wait(TestContext.Current.CancellationToken);
        clock.Advance(TimeSpan.FromMilliseconds(1));
        await TestHelpers.WaitForConvergenceAsync(() => !r.IsPendingSnapshot);
        await b.Set(5);
        clock.Advance(TimeSpan.FromMilliseconds(1));
        await TestHelpers.WaitForConvergenceAsync(() => !r.IsPendingSnapshot);
        proceed.Set();
        await first;
        t.Dispose();

        var aggregate = await Assert.ThrowsAsync<AggregateException>(() => t.Settled);
        Assert.Equal("boom", Assert.Single(aggregate.InnerExceptions).Message);
        GC.KeepAlive(other);
    }

    [Theory(Timeout = 10000)]
    [InlineData("memo")]
    [InlineData("race")]
    public async Task Transition_TracksWritesThroughAnAlreadyDirtyNode(string kind)
    {
        var timeProvider = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        var f = new MemoFactory();
        var v = f.CreateSignal(1);
        IStateGetR<int> m = kind == "race"
            ? f.CreateConcurrentRace<int, int>(async () => await v.Get() * 2, (_, x) => Task.FromResult(x))
            : f.CreateMemoizR(async () => await v.Get() * 2);
        var observed = 0;
        var r = f.BuildReaction()
            .AddTimeProvider(timeProvider)
            .AddDebounceTime(TimeSpan.FromMinutes(5))
            .CreateReaction(m, x => Volatile.Write(ref observed, x));
        await TestHelpers.WaitForConvergenceAsync(() => Volatile.Read(ref observed) == 2);

        // Write 1 (untagged) dirties the memo; the frozen fake clock keeps the reaction's
        // update parked in its debounce window, so nothing pulls the memo clean.
        await v.Set(2);

        // The tagged write hits the ALREADY-DIRTY memo. The pruned cascade would hide it from
        // the reaction's registration -- the transition would settle at dispose with the effect
        // still unapplied; the wavefront-aware cascade must reach and register the reaction.
        var t = f.BeginTransition();
        await v.Set(5);
        t.Dispose();
        Assert.True(t.IsPending);

        timeProvider.Advance(TimeSpan.FromMinutes(6));
        await t.Settled;
        Assert.Equal(10, Volatile.Read(ref observed));
        Assert.False(t.IsPending);
        GC.KeepAlive(r);
    }

    // The tagged write has to pass nodes that have notified their observers already, but not once per
    // path: there are eight of them to the last memo here, and twice as many with every further level.
    [Fact(Timeout = 10000)]
    public async Task Transition_WritingToAGraphWithManyPaths_PassesEveryNodeOnce()
    {
        var f = new MemoFactory();
        var s = f.CreateSignal(1);
        Func<Task<int>> top = async () => await s.Get();
        foreach (var _ in Enumerable.Range(0, 3))
        {
            var source = top;
            var left = f.CreateMemoizR(source);
            var right = f.CreateMemoizR(source);
            top = async () => await left.Get() + await right.Get();
        }
        var last = f.CreateMemoizR(top);
        var gate = new CascadeGate();
        last.AddObserver(gate);
        Assert.Equal(8, await last.Get());

        using (f.BeginTransition())
        {
            await s.Set(2);
            Assert.Equal(1, gate.Cascades);
            await s.Set(3);
            Assert.Equal(2, gate.Cascades);
        }
        Assert.Equal(24, await last.Get());
    }

    // The source was cut short, so nobody knows whether it has a new value. That used to count as "it
    // has none": the reaction went on showing the old value, and the transition had settled.
    [Fact(Timeout = 10000)]
    public async Task Transition_OverAReactionWhoseSourceWasCancelled_FaultsSettled()
    {
        var f = new MemoFactory();
        var s = f.CreateSignal(1);
        var slow = new RecomputeGate();
        var map = f.CreateConcurrentMap(async group =>
        {
            var v = await s.Get();
            await slow.PauseIfArmedAsync();
            group.Token.ThrowIfCancellationRequested();
            return v;
        });
        var shown = 0;
        var r = f.BuildReaction().CreateReaction(map, values => Volatile.Write(ref shown, values.Single()));
        await TestHelpers.WaitForConvergenceAsync(() => Volatile.Read(ref shown) == 1 && !r.IsPendingSnapshot);

        slow.Arm();
        var t = f.BeginTransition();
        await s.Set(2);
        t.Dispose();
        await slow.ReadDone;
        map.Cancel();
        slow.Proceed();

        var aggregate = await Assert.ThrowsAsync<AggregateException>(() => t.Settled);
        Assert.IsAssignableFrom<OperationCanceledException>(Assert.Single(aggregate.InnerExceptions));
        GC.KeepAlive(r);
    }

    // A timeout of HttpClient looks like a cancellation, except for the message.
    [Fact(Timeout = 10000)]
    public async Task Transition_OverAReactionWhoseSourceTimedOut_FaultsSettledWithThatException()
    {
        var f = new MemoFactory();
        var s = f.CreateSignal(1);
        var m = f.CreateMemoizR(async () => await s.Get() == 1 ? 1 : throw new TaskCanceledException("It took too long."));
        var shown = 0;
        var r = f.BuildReaction().CreateReaction(m, v => Volatile.Write(ref shown, v));
        await TestHelpers.WaitForConvergenceAsync(() => Volatile.Read(ref shown) == 1 && !r.IsPendingSnapshot);

        var t = f.BeginTransition();
        await s.Set(2);
        t.Dispose();

        var aggregate = await Assert.ThrowsAsync<AggregateException>(() => t.Settled);
        Assert.Equal("It took too long.", Assert.Single(aggregate.InnerExceptions).Message);
        GC.KeepAlive(r);
    }

    [Fact(Timeout = 5000)]
    public async Task Transition_OldFault_DoesNotSettleANewerRegistration()
    {
        var f = new MemoFactory();
        var v = f.CreateSignal(1);
        var r = f.BuildReaction().CreateAdvancedReaction(async () =>
        {
            if (await v.Get() == 5)
            {
                throw new InvalidOperationException("boom");
            }
        });
        await TestHelpers.WaitForConvergenceAsync(() => !r.IsPendingSnapshot);

        await v.Set(5);
        await TestHelpers.WaitForConvergenceAsync(() => r.LastStabilizationFault != null);
        var oldFault = r.LastStabilizationFault!;

        // A registration with a NEWER threshold than the recorded fault: the old fault belongs
        // to a superseded trigger and must not fault this wavefront -- its own update is still
        // owed a commit-or-fault at or above the threshold.
        var t = f.BeginTransition();
        t.RegisterReached(r, oldFault.Token + 1);
        t.Dispose();
        Assert.True(t.IsPending);
        Assert.False(t.Settled.IsCompleted);

        // The newer trigger arrives and commits cleanly: the transition settles unfaulted.
        await v.Set(6);
        await t.Settled;
        Assert.False(t.IsPending);
    }

    [Fact(Timeout = 5000)]
    public async Task Transition_PendingSignal_DrivesOtherReactions()
    {
        var f = new MemoFactory();
        var v = f.CreateSignal(1);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var r = f.BuildReaction().CreateAdvancedReaction(async () =>
        {
            if (await v.Get() == 5) await gate.Task;
        });
        await TestHelpers.WaitForConvergenceAsync(() => !r.IsPendingSnapshot);

        var t = f.BeginTransition();

        // A spinner is just another reaction -- on the transition's Pending node. Built OUTSIDE
        // the tagged flow's writes so it observes, not participates.
        var spinnerShown = false;
        var spinner = f.BuildReaction().CreateReaction(t.Pending, pending => Volatile.Write(ref spinnerShown, pending));

        await v.Set(5);
        t.Dispose();
        await TestHelpers.WaitForConvergenceAsync(() => Volatile.Read(ref spinnerShown));

        gate.SetResult();
        await t.Settled;
        await TestHelpers.WaitForConvergenceAsync(() => !Volatile.Read(ref spinnerShown));
    }

    // Reads in parallel can wire a cycle into the graph (b here gets a as its observer, and the other way
    // round). A write that has to pass every node must not go round in it, or the stack overflows.
    [Fact(Timeout = 10000)]
    public async Task Transition_WritingIntoAGraphThatIsReadInParallel_ComesBack()
    {
        var f = new MemoFactory();
        var s = f.CreateSignal(1);
        var a = f.CreateMemoizR(async () =>
        {
            var v = await s.Get();
            await Task.Delay(20);
            return v;
        });
        var b = f.CreateMemoizR(async () => await a.Get() + 1);
        var m = f.CreateMemoizR(async () => (await Task.WhenAll(a.Get(), b.Get())).Sum());
        Assert.Equal(3, await m.Get());

        using (f.BeginTransition())
        {
            await s.Set(2);
        }
        Assert.Equal(5, await m.Get());
    }
}
