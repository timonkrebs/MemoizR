using System.Collections.Immutable;

namespace MemoizR;

// Holds a memo node's CacheState and guards its transitions against the cross-flow lost-update
// race: because the per-flow ContextLock does not serialize a Set's Stale (on one flow) against a
// concurrent Get's recompute (on another), a recompute could otherwise commit CacheClean over a
// Dirty mark that arrived while it was evaluating, leaving the memo cached-stale.
//
// A monotonic generation is bumped on every invalidation. An evaluation snapshots the generation
// when it begins and only commits Clean if the generation is unchanged at the end; otherwise the
// node is left dirty for the next Get to recompute. The current state is exposed through a plain
// volatile read so the lock-free Get fast path stays lock-free; only the writers take the gate.
//
// The generation only counts invalidations that arrive through a cascade. A parent that another
// flow recomputed marks us silently (InvalidateFromParent), possibly long before the cascade gets
// here, so two more facts are kept: whether our observers have been told, and what the evaluation
// in flight has read.
internal sealed class CacheStateCell(CacheState initial)
{
    private readonly Lock gate = new();
    private volatile CacheState state = initial;
    private volatile int generation;

    // The round (Context.NotificationRound) in which an invalidation was last propagated to our
    // observers. Null once they can have settled on our answer since (BeginPull, TryCommitClean).
    private int? notifiedInRound;

    // The memos the evaluation in flight has read, each with the ValueChanges of what it got. Null
    // when none is in flight.
    private ImmutableStack<(SignalHandlR Source, int ValueChanges)>? reads;

    // The sources that the last evaluation got a fault from, each with its Publications by then. To
    // us whatever they publish next is new, even if it equals their last value.
    private (SignalHandlR Source, int Publications)[] faults = [];

    // Whether the last evaluation failed, so that our value comes from an earlier one.
    private bool lastEvaluationFailed;
    public bool LastEvaluationFailed => lastEvaluationFailed;

    // Lock-free read for the Get fast path and the state-machine branches.
    public CacheState State => state;

    // Snapshot the generation without changing anything, for a reaction's CacheCheck path (it has
    // no observers, so it needs no BeginPull) and for the tracked fast path's validation.
    // Lock-free: a volatile read can only be STALE-LOW (it never sees an unwritten bump), and a
    // stale-low token makes the later TryCommitClean -- which compares under the gate -- REFUSE,
    // which is the same conservative outcome as a racing invalidation. It can never let a commit
    // through that the locked read would have refused.
    public int Generation => generation;

    // Somebody asks for our value: return the generation to commit against. From here on observers
    // can commit Clean on whatever they get -- the value, the last good value while a parent is
    // faulted, or their own fallback for our exception -- and in the last two cases we stay dirty.
    // So the next invalidation has to reach them, no matter how dirty we are by then.
    public int BeginPull()
    {
        lock (gate)
        {
            notifiedInRound = null;
            return generation;
        }
    }

    // Begin an evaluation: mark Evaluating and return the generation to commit against.
    public int BeginEvaluation()
    {
        lock (gate)
        {
            state = CacheState.Evaluating;
            reads = [];
            faults = [];
            lastEvaluationFailed = false;
            return generation;
        }
    }

    // Called for the evaluation in flight, from any flow that reads on its behalf.
    public void RecordRead(SignalHandlR source, int valueChanges)
    {
        lock (gate)
        {
            reads = reads?.Push((source, valueChanges));
        }
    }

    // The computation may catch the fault and work with a fallback. A later read that succeeds does
    // not take that back: it can belong to another child of the same map.
    public void RecordFault(SignalHandlR source)
    {
        lock (gate)
        {
            if (reads != null) faults = [.. faults, (source, source.Publications)];
        }
    }

    // Whether a source has recovered since the last evaluation got a fault from it.
    public bool IsFaultOutdated => faults.Any(static f => f.Source.Publications != f.Publications);

    // Escalate dirtiness (Stale). ALWAYS bumps the generation -- even when the state is already at
    // least this dirty -- so an in-flight evaluation can never commit Clean over an invalidation
    // it has not observed. (A suppressed bump would let a node sitting in CacheCheck commit Clean
    // over a Stale that arrived mid-parent-check and cache a stale value with no recovery, because
    // later cascades stop at the parent that passed this one on.) Returns whether the observers
    // must be notified. Being this dirty already does not mean that they have been: a silent mark
    // tells nobody, and a faulted pull leaves us dirty under observers that settled. An observer
    // that commits Clean inside the race window is re-notified by the failed commit instead (see
    // SignalHandlR.CommitCleanOrRenotifyAsync).
    public bool Invalidate(CacheState newState, int round = 0) => Invalidate(newState, out _, round);

    // The out parameter returns the post-bump generation: the wavefront membership of THIS
    // invalidation (ADR 0007). A later Clean commit reflects this invalidation exactly when its
    // token is >= generationAfter, because TryCommitClean only succeeds against an unchanged
    // generation -- so a registrant comparing against generationAfter can never be completed by
    // a commit that predates its write. Taken under the gate, not read back via Generation: a
    // stale-low volatile read could hand the registrant a pre-bump threshold that a commit from
    // BEFORE the invalidation (delivered late) would wrongly satisfy.
    public bool Invalidate(CacheState newState, out int generationAfter, int round = 0)
    {
        lock (gate)
        {
            // A parent scan resolves a CacheCheck, but it only finds out what has changed since the
            // last evaluation. That is not enough if we still have the value of the one before.
            if (lastEvaluationFailed) newState = CacheState.CacheDirty;
            generation++;
            generationAfter = generation;
            var notifyObservers = newState > state || notifiedInRound != round;
            if (newState > state) state = newState;
            notifiedInRound = round;
            return notifyObservers;
        }
    }

    // Unconditionally move to a non-clean state (constructor Dirty, a paused reaction). Counts as an
    // invalidation against any in-flight evaluation.
    public void Force(CacheState newState)
    {
        lock (gate)
        {
            state = newState;
            generation++;
            reads = null;
        }
    }

    // An evaluation failed and leaves the node in newState -- unless its inputs are outdated: then
    // the failure says nothing about the current ones. Counts as an invalidation, like Force.
    public void Fail(int token, CacheState newState)
    {
        lock (gate)
        {
            state = generation == token && !ReadsReplaced ? newState : CacheState.CacheDirty;
            generation++;
            reads = null;
            lastEvaluationFailed = true;
        }
    }

    // Escalate dirtiness because a parent we depend on recomputed (the diamond down-link). This
    // does NOT bump the generation: when it fires during this node's own (same-flow) evaluation --
    // the node is reading that very parent -- it must be absorbed, not treated as a concurrent
    // invalidation, otherwise the node would needlessly recompute again. A mark from another flow
    // looks the same, so TryCommitClean tells them apart by what the evaluation has read. A later
    // Get still sees the dirty state and recomputes.
    public void InvalidateFromParent(CacheState newState)
    {
        lock (gate)
        {
            if (newState > state) state = newState;
        }
    }

    // Commit Clean only if no invalidation happened since `token` was snapshotted. Returns false
    // if a concurrent invalidation won, leaving the node dirty for the next Get to recompute.
    //
    // If a parent replaced a value the evaluation has read, the commit counts, but the node stays
    // dirty too. That is not a refusal, because there is nothing to announce: the write behind the
    // new value has not reached us yet (it would have bumped the generation), so its cascade still
    // comes by, finds our observers unnotified and re-runs a reaction. Without a write behind it (a
    // parent recovered from a fault), the next Get recomputes.
    public bool TryCommitClean(int token)
    {
        lock (gate)
        {
            var readsReplaced = ReadsReplaced;
            reads = null;
            if (generation != token) return false;
            if (!readsReplaced) state = CacheState.CacheClean;
            notifiedInRound = null;
            lastCleanCommitToken = token;
            return true;
        }
    }

    // Must be called under the gate. A mark does not say whether it announces a value we have read
    // or one we have missed, the reads do. Without an evaluation to vouch for it (it hit a
    // CacheCheck resolution or an already committed evaluation) it stands. And without a mark there
    // is nothing to compare: one that is still to come finds us committed.
    private bool ReadsReplaced =>
        state == CacheState.CacheDirty
        && (IsFaultOutdated || reads?.All(static r => r.Source.ValueChanges == r.ValueChanges) != true);

    // The token of the last successful Clean commit; -1 before the first one. Volatile so a
    // stabilization registrant on another flow can run the missed-notification recovery check
    // (ADR 0007): after registering its listener it compares this against its invalidation's
    // generationAfter -- a commit that raced the registration window is caught here, while a
    // stale-low read only defers to the listener notification that registration now guarantees.
    private volatile int lastCleanCommitToken = -1;
    public int LastCleanCommitToken => lastCleanCommitToken;
}
