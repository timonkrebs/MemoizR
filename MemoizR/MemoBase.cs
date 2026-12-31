namespace MemoizR;

// Shared skeleton for every cached, recomputing node (MemoizR<T>, ConcurrentMap<T>,
// ConcurrentMapReduce<T>): the lock-free Clean fast path, the locked Get slow path, the
// CacheCheck parent scan, and the generation-guarded recompute protocol (see
// docs/architecture/concurrency.md §4-§7 and CacheStateCell). Subclasses supply only the
// computation (ComputeAsync) and two small policy hooks. The protocol previously lived as three
// byte-identical copies, which had to be edited in lockstep for every hardening; keeping it here
// means a node type CANNOT wire the lost-update guard subtly differently.
//
// Deliberately NOT on this base: ReactionBase (push-driven, no Get, debounce-scheduled commits)
// and ConcurrentRace (uncached -- it recomputes on every Get, so the guard buys it nothing).
public abstract class MemoBase<T> : MemoHandlR<T>, IMemoizR, IStampedGetR<T>
{
    // State is read on the lock-free Get fast path (alongside the volatile CurrentReaction); the
    // inherited cell exposes a lock-free volatile read and guards transitions so a concurrent
    // Stale can't be clobbered by an in-flight recompute committing Clean (see CacheStateCell).
    private protected CacheState State => stateCell.State;

    // The only external writer of this is the diamond down-link (a parent marking us dirty after
    // it recomputed), which must be absorbed -- not generation-bumped -- during our own evaluation.
    CacheState IMemoizR.State { get => stateCell.State; set => stateCell.InvalidateFromParent(value); }

    internal MemoBase(Context context) : base(context)
    {
        stateCell.Force(CacheState.CacheDirty);
    }

    // Run this node's computation and return the new value. Called inside the evaluation window:
    // dependency capture is installed on the flow's scope and the cell is marked Evaluating.
    internal abstract Task<T> ComputeAsync();

    // Whether this node rewires its own source/observer links after computing. ConcurrentMap
    // returns false: its StructuredResultsJob children capture and wire the links themselves.
    internal virtual bool RewireOwnLinks => true;

    // Value comparison for the diamond down-link guard (observers are only dirtied when the
    // recomputed value actually changed). ConcurrentMap overrides with a sequence comparison.
    internal virtual bool ValuesEqual(T oldValue, T newValue) => Equals(oldValue, newValue);

    public Task<T> Get()
    {
        ActorFlowGuards.RejectLockNodeReadInsideActorComputation();

        // The clean untracked read stays the two-volatile-reads, zero-allocation fast path
        // (concurrency.md §7): the box's cached completed task is handed out directly -- no
        // async state machine, no per-read Task<T> -- and the State (acquire) read still
        // precedes the box read. ReadWithEvidence re-checks the same condition for callers
        // that need the (value, evidence) pair.
        if (State == CacheState.CacheClean && !Context.HasFlowScope && CachedValueTask is { } cached)
        {
            return cached;
        }
        return GetSlow();
    }

    private async Task<T> GetSlow()
    {
        return (await ReadWithEvidence()).Value;
    }

    public async Task<(T Value, CausalityStamp Stamp)> GetWithStamp()
    {
        var (value, evidence) = await ReadWithEvidence();
        return (value, evidence.Stamp);
    }

    public Task<(T Value, StampEvidence Evidence)> GetWithEvidence() => ReadWithEvidence();

    internal override Task<(T Value, StampEvidence Evidence)> ReadWithEvidence() => ReadWithEvidence(null);

    // isolatedReader: the reaction this read is for when it runs on a scope of its own, where no
    // capturing reaction is installed (ReactionBuilder.EvaluateOnOwnScopeAsync).
    internal async Task<(T Value, StampEvidence Evidence)> ReadWithEvidence(IMemoHandlR? isolatedReader)
    {
        ActorFlowGuards.RejectLockNodeReadInsideActorComputation();
        Context.CheckReader();

        // An UNPINNED flow's scope would be freshly minted with CurrentReaction == null by
        // construction, so a clean read from one needs no scope at all: two volatile reads and
        // out -- no lock, no allocation. (Without this, every top-level Get minted and
        // registered a scope just to look at a field that is always null.) The single box read
        // returns the (value, evidence) pair of one publication -- never torn (see MemoHandlR).
        if (State == CacheState.CacheClean && !Context.HasFlowScope)
        {
            return ReadFor(isolatedReader);
        }

        var scope = Context.GetOrCreateScope();
        if (State == CacheState.CacheClean && scope.CurrentReaction == null)
        {
            return ReadFor(isolatedReader);
        }

        // A clean TRACKED read takes the leaf-signal path: no node mutex (ADR 0002's rationale
        // -- there is no recompute for it to guard), so concurrent capturing readers of a
        // shared clean memo do not serialize on its mutex. Correctness hangs on ORDER: an
        // invalidation sweeps the observer list exactly once, so a Stale whose sweep completed
        // BEFORE the caller registered could never notify it -- "clean" must be proven AFTER
        // registration. TryTrackedCleanRead registers first and then validates the generation
        // snapshot taken here (while Clean was observed) under the same Context.Lock as the box
        // read: unchanged means no invalidation -- and so no republish -- happened since, so
        // the pair is current; a Stale landing later sweeps a list that already contains the
        // caller, the same benign race as one landing right after a mutex-held read returned.
        // A failed verdict falls through to the serialized path, skipping its re-registration
        // (the dependency edge is already wired).
        var alreadyRegistered = false;
        var cleanToken = stateCell.Generation;
        if (State == CacheState.CacheClean)
        {
            using (await scope.ContextLock.UpgradeableLockAsync())
            {
                if (Context.TryTrackedCleanRead(this, scope, cleanToken, out var pair))
                {
                    GC.KeepAlive(scope);
                    return pair;
                }
            }
            alreadyRegistered = true;
        }

        // Only one thread should evaluate the graph at a time. otherwise the context could get messed up.
        // This should lead to perf gains because memoization can be utilized more efficiently.
        try
        {
            using (await mutex.LockAsync())
            using (await scope.ContextLock.UpgradeableLockAsync())
            {
                Context.EnterEvaluationScope();
                try
                {
                    if (!alreadyRegistered && scope.CurrentReaction != null)
                    {
                        Context.CheckDependenciesTheSame(this);
                    }

                    // if someone else did read the graph while this thread was blocked it could be that this is already Clean
                    if (State != CacheState.CacheClean)
                    {
                        try
                        {
                            await UpdateIfNecessary();
                        }
                        catch
                        {
                            // The dependency edge is already registered, but no stamp will be
                            // recorded for this read. A caller that catches this fault and
                            // publishes a fallback would otherwise publish evidence silently
                            // omitting a real control-flow dependency -- so its capture is
                            // marked unverifiable before the fault propagates. The caller's cell
                            // keeps the fault for the same reason: once we recover, that
                            // fallback is outdated.
                            Context.MarkStampCaptureUnverifiable(scope.CurrentReaction);
                            (scope.CurrentReaction as SignalHandlR)?.stateCell.RecordFault(this);
                            throw;
                        }
                    }

                    // One box read: what is recorded for the capturing evaluation (if this read
                    // is tracked) -- and what is returned to the caller -- must describe exactly
                    // the value returned; a concurrent recompute or Set must not split the
                    // pair. A source whose own evidence is unverifiable poisons the caller's
                    // capture instead of contributing a stamp: unverifiability is contagious,
                    // or a consumer could trust evidence partly built on a value nobody can
                    // vouch for.
                    var (value, sourceEvidence) = ReadFor(scope.CurrentReaction ?? isolatedReader);
                    if (sourceEvidence.Unverifiable)
                    {
                        Context.MarkStampCaptureUnverifiable(scope.CurrentReaction);
                    }
                    else
                    {
                        Context.RecordSourceStamp(scope.CurrentReaction, Id, sourceEvidence.Stamp);
                    }
                    return (value, sourceEvidence);
                }
                finally
                {
                    Context.ExitEvaluationScope();
                }
            }
        }
        finally
        {
            // Pin the weakly-registered scope for the whole evaluation: were it collected
            // mid-flight, later Context.ReactionScope resolutions would resurrect a DIFFERENT
            // instance whose fresh ContextLock is not the one this evaluation holds.
            GC.KeepAlive(scope);
        }
    }

    /** update() if dirty, or a parent turns out to be dirty. */
    internal async Task UpdateIfNecessary()
    {
        if (State == CacheState.CacheClean)
        {
            return;
        }

        // Snapshot the generation up front: if a Stale invalidates us while we check parents or
        // recompute, the final commit below must not mark us Clean over it.
        var token = stateCell.BeginPull();

        // If we are potentially dirty, see if a parent has actually changed value.
        var parentFault = State == CacheState.CacheCheck ? await ScanParentsForDirty() : null;

        // If we were already dirty or marked dirty by the step above, update.
        if (State == CacheState.CacheDirty)
        {
            await Update();
        }

        if (State == CacheState.Evaluating) throw new InvalidOperationException("Cyclic behavior detected");

        // A parent that faulted never resolved our CacheCheck: committing Clean over it would
        // stop all future re-checks (this Get serves the last good value, but nothing would ever
        // re-dirty us, so the failed parent would never be retried). Stay CacheCheck so every
        // later Get re-attempts the parent until it recovers.
        if (parentFault != null)
        {
            return;
        }

        // By now, we're clean -- unless a Stale invalidated us along the way, in which case leave
        // the node dirty so the next Get recomputes instead of caching a stale value (and
        // re-notify observers that may have committed Clean against our pre-invalidation value).
        CommitCleanOrRenotify(token);
    }

    // Whether there is a last good value. Only touched under the node mutex.
    private bool hasGoodValue;

    // What failed runs have read beyond our Sources, which stay those of our last value. We keep the
    // down-links to it (the capture has wired them), because the next write to it can be the one we
    // succeed with, and an observer that settled on a fallback hears of it only through us. The
    // parent scan leaves it alone: whoever reads our last good value must not wait for the source
    // that failed, or run it again. Stays empty for a ConcurrentMap, whose children capture on
    // scopes of their own: it never gives up a down-link. Only touched under the node mutex.
    private IMemoHandlR[] failedReads = [];

    /** run the computation, updating the cached value */
    private async Task Update()
    {
        var oldValue = Value;

        /* Evaluate the reactive function body, dynamically capturing any other reactives used.
           Resolve the scope once -- it is stable for the whole evaluation (same flow), and the
           local additionally keeps the weakly-held scope strongly referenced until restored.
           The frame installs this node as the capturing reaction and opens its stamp-capture
           bucket: tracked source reads -- including those performed by structured-concurrency
           children on other flows, which evaluate on this node's behalf -- record the source
           stamps they observed, keyed by this node. */
        var scope = Context.ReactionScope;
        var frame = CaptureFrame.Install(Context, scope, this);

        // Mark Evaluating and snapshot the generation; commit Clean below only if no Stale
        // invalidates us while the computation runs.
        var token = BeginEvaluation();
        var changed = false;
        try
        {
            var newValue = await ComputeAsync();
            // Before publishing, so that whoever reads the new value has it counted as a change
            // already (ReadFor), but no longer as a part of the computation: a user Equals can read
            // nodes, too. ValuesEqual itself can be costly (sequence comparisons), so skip it when
            // nobody is listening. Our first value is news even if it is default(T): whoever has
            // settled without one did so on our fault.
            frame.EndComputation();
            var foreignRead = frame.ForeignRead;
            changed = Observers.Length > 0
                && (!hasGoodValue || (foreignRead == null) != (ForeignRead == null) || !ValuesEqual(oldValue, newValue));
            hasGoodValue = true;
            // Publish the value with the joined captured stamps in one box swap, then Clean
            // early so lock-free fast-path readers can serve the new value while the links are
            // rewired; the trailing commit below re-confirms after the diamond propagation.
            PublishValueWithCapturedStamps(newValue, changed, foreignRead);
            TryCommitCleanAndNotify(token);

            if (RewireOwnLinks)
            {
                UpdateSourceAndObserverLinks();
            }
            if (failedReads.Length > 0)
            {
                ReplaceFailedReads([]);
            }
        }
        catch
        {
            // With a last good value, stay CacheCheck: the documented contract is "serve the
            // last good value; the next write recomputes and recovers" (see
            // Memo_TransientException_DoesNotPoisonNode). Before ANY success there is no good
            // value -- a CacheCheck would let the next Get commit Clean over default(T) and
            // serve fabricated data forever -- so stay Dirty: every Get retries the computation
            // and surfaces the error until one succeeds. After the read of a node of another context,
            // the last one is no good either: no write of that would make us run again.
            //
            // What only earlier failed runs have read goes when this one has read something new, or a
            // memo that keeps failing on nodes of its own would collect them. Otherwise it stays:
            // this run may just have been cut short.
            IMemoHandlR[] reads = [.. scope.CurrentGets.Except(Sources)];
            if (reads.Except(failedReads).Any())
            {
                ReplaceFailedReads(reads);
            }
            hasGoodValue &= frame.ForeignRead == null;
            FailEvaluation(token, hasGoodValue ? CacheState.CacheCheck : CacheState.CacheDirty);
            throw;
        }
        finally
        {
            frame.Restore();
        }

        // handles diamond dependencies if we're the parent of a diamond.
        if (changed)
        {
            MarkObserversDirty();
        }

        // We've rerun with the latest values from all of our Sources, so we no longer need to
        // update until a signal changes -- unless a Stale invalidated us mid-evaluation, in which
        // case the commit is dropped, the node stays dirty for the next Get, and observers that
        // raced us to Clean are re-notified.
        CommitCleanOrRenotify(token);
    }

    private void ReplaceFailedReads(IMemoHandlR[] reads)
    {
        foreach (var source in failedReads.Except(Sources).Except(reads))
        {
            source.RemoveObserver(this);
        }
        failedReads = reads;
    }

    /// <summary>
    /// Forces this memo to recompute on its next evaluation, exactly as if a source signal had
    /// changed: the refresh primitive (ADR 0007) for cache expiry, server-push invalidation, or
    /// reconciling an optimistic projection with its source of truth. Observers are marked
    /// CacheCheck, so downstream effects re-run only if the recomputed value actually changed.
    /// An in-flight evaluation that started before this call can no longer commit (the
    /// generation bump refuses it), so the next Get always recomputes. Like
    /// <see cref="Signal{T}.Set"/>, it must not be called from inside a computation -- the
    /// evaluation lock rejects that with <see cref="InvalidOperationException"/>.
    /// </summary>
    public async Task Invalidate()
    {
        // Resolve the scope once and keep it strongly rooted for the whole write, for the same
        // reason as Signal.Set: repeated getter access can resolve different instances (weak
        // registry + resurrection), which would hand the body a ContextLock other than the one
        // held here.
        var scope = Context.ReactionScope;
        try
        {
            using (await scope.ContextLock.ExclusiveLockAsync())
            {
                // Self to Dirty (must recompute), observers to CacheCheck (they re-run only if
                // the recompute changes the value) -- the same shape as a parent-driven Stale,
                // including the always-bumped generation that refuses in-flight commits.
                Context.Mark(cascade => InvalidateAndPropagate(CacheState.CacheDirty, cascade));
            }
        }
        finally
        {
            GC.KeepAlive(scope);
        }
    }

    // The IMemoizR fan-in (a parent scanning this node, or a reaction flow where no root Get holds
    // the evaluation scope) reaches the same locked recompute as Get, via the shared scaffold.
    Task IMemoizR.UpdateIfNecessary()
    {
        return Context.UpdateUnderLockAsync(mutex, UpdateIfNecessary);
    }

    void IMemoizR.Stale(CacheState state, Cascade cascade)
    {
        InvalidateAndPropagate(state, cascade);
    }
}
