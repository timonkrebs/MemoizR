namespace MemoizR;

// Flow-ambient marker of the lock-engine computation currently evaluating on this flow --
// context-AGNOSTIC, where the per-context scope machinery cannot be: each Context has a scope of
// its own for a flow, and does not see that a computation of another one is capturing there. Three
// places need that: actor nodes reject the reads of any such computation, lock-engine nodes those of
// another context (Context.RejectReaderOfAnotherContext), and Untrack leaves the scope to a computation
// of another context. Set where a node installs itself as scope.CurrentReaction (CaptureFrame); the
// children of a map, a reduction or a race inherit it, and Untrack puts one on its own flow that is over
// from the start. Not set back after the computation, which would cost another ExecutionContext: the
// caller of the async method that evaluates does not see it, and what still runs in that method finds the
// capture switched off or the reader over. Costs one AsyncLocal set per EVALUATION (which already
// acquires async locks and resolves scopes); the Get fast paths never touch it.
internal static class LockEngineFlow
{
    internal static readonly AsyncLocal<LockEngineReader?> Reader = new();
}

// Who evaluates: a node that others can depend on, or a reaction. Neither the node itself nor its scope,
// which can name another one: everything that a computation starts inherits this, and would keep a node
// alive that has been dropped.
internal sealed class LockEngineReader(Context context, bool canBeObserved, ReactionScope? untrackedScope)
{
    // What a computation has started can go on reading when it is over. No value of it comes from that any
    // more, so the guards let it pass.
    internal volatile bool IsOver;

    // The scope of the Untrack around this, if there is one. Only keeps it alive, as the registry holds it
    // weakly: what goes on after that Untrack, while the computation is still running, would find a new
    // one with a free ContextLock.
    internal ReactionScope? UntrackedScope => untrackedScope;

    internal Context Context => context;
    internal bool CanBeObserved => canBeObserved;
    internal bool IsCapturing => !IsOver && context.IsComputationCapturing;
}

// Thrown for the read of a node of another context. It has a type of its own, because it is a mistake in
// the program and does not pass by itself: a node that fails with it no longer serves its last good value
// (MemoBase.Update), and a child that fails with it does not cancel everything else in the context.
internal sealed class ForeignNodeException(string message) : InvalidOperationException(message)
{
    // A map throws it within an AggregateException, and a computation can wrap it, too.
    internal static bool IsBehind(Exception? exception) => exception switch
    {
        null => false,
        ForeignNodeException => true,
        AggregateException aggregate => aggregate.InnerExceptions.Any(IsBehind),
        _ => IsBehind(exception.InnerException),
    };
}
