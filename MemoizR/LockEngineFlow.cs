namespace MemoizR;

// Flow-ambient marker of the lock-engine computation currently evaluating on this flow --
// context-AGNOSTIC, where the per-context scope machinery cannot be: each Context has a scope of
// its own for a flow, and does not see that a computation of another one is capturing there. Two
// guards need that: actor nodes reject the reads of any such computation, and lock-engine nodes
// those of another context (Context.RejectReaderOfAnotherContext). Set where a node installs itself
// as scope.CurrentReaction (CaptureFrame); the children of a map, a reduction or a race inherit it.
// Not set back, which would cost another ExecutionContext: the caller of the async method that evaluates
// does not see it, and that method reads no nodes after the computation. Untrack needs no mirroring: the
// guards re-check CurrentReaction through the ambient context, and Untrack nulls it. Costs one AsyncLocal
// set per EVALUATION (which already acquires async locks and resolves scopes); the Get fast paths never
// touch it.
internal static class LockEngineFlow
{
    internal static readonly AsyncLocal<LockEngineReader?> Reader = new();
}

// Who evaluates: a node that others can depend on, or a reaction. Not the node itself: everything that a
// computation starts inherits this, and would keep a node alive that has been dropped.
internal sealed class LockEngineReader(Context context, bool canBeObserved)
{
    // What a computation has started can go on reading when it is over. Nothing depends on that.
    internal volatile bool IsOver;

    internal Context Context => context;
    internal bool CanBeObserved => canBeObserved;
    internal bool IsCapturing => !IsOver && context.IsComputationCapturing;
}
