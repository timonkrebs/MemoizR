using System.Runtime.ExceptionServices;

namespace MemoizR;

// Flow-ambient marker of the lock-engine computation currently evaluating on this flow --
// context-AGNOSTIC, where the per-context scope machinery cannot be: each Context has a scope of
// its own for a flow, and does not see that a computation of another one is capturing there. Three
// places need that: actor nodes reject the reads of any such computation, lock-engine nodes keep those of
// another context off their scopes (Context.CheckReader), and Untrack must not take the scope away from a
// computation of another context. Set where a node installs itself as scope.CurrentReaction
// (CaptureFrame); the children of a map, a reduction or a race inherit it. So does the body of an
// Untrack, but as that has no scope, nothing is capturing there. Not set back after the computation,
// which would cost another ExecutionContext: the caller of the async method that evaluates does not see
// it, and what still runs in that method finds the reader over. Costs one AsyncLocal set per EVALUATION
// (which already acquires async locks and resolves scopes); the Get fast paths never touch it.
internal static class LockEngineFlow
{
    internal static readonly AsyncLocal<LockEngineReader?> Reader = new();

    // For whoever reads a value that a node of another context is behind (see Context.CheckReader). A
    // computation goes on with it, and passes the exception on with its own value. Everybody else gets the
    // exception.
    internal static void HandOver(ExceptionDispatchInfo? foreignRead)
    {
        if (!TakeOver(foreignRead))
        {
            foreignRead?.Throw();
        }
    }

    // For whoever gets the error of a source that has read such a node. A computation takes the exception over
    // all the same: even if it catches the error, what it does then depends on that node.
    internal static bool TakeOver(ExceptionDispatchInfo? foreignRead)
    {
        if (Reader.Value is not { IsOver: false, CanBeObserved: true } reader)
        {
            return false;
        }
        reader.ForeignRead ??= foreignRead;
        return true;
    }
}

// Who evaluates: a node that others can depend on, or a reaction. Neither the node itself nor its scope,
// which can name another one: everything that a computation starts inherits this, and would keep a node
// alive that has been dropped.
internal sealed class LockEngineReader(Context context, bool canBeObserved)
{
    // What a computation has started can go on reading when it is over. No value of it comes from that any
    // more, so the guards let it pass, and it no longer reads on the scope.
    internal volatile bool IsOver;

    // The first read of a node of another context, if there was one (see HandOver).
    internal volatile ExceptionDispatchInfo? ForeignRead;

    internal Context Context => context;
    internal bool CanBeObserved => canBeObserved;
    internal bool IsCapturing => !IsOver && context.IsComputationCapturing;
}
