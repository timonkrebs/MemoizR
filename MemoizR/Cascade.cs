namespace MemoizR;

// One invalidation on its way through the graph (see Context.Mark). It normally stops at a node whose
// observers have been notified before.
internal sealed class Cascade
{
    // Everybody a write-wavefront observer has heard of; null if there is none (see WavefrontFlow).
    private readonly HashSet<SignalHandlR>? passed = WavefrontFlow.IsActive ? [] : null;

    // Starts the reactions we have reached, and tells their transition, once Context.Lock is free again: an
    // update takes the lock of its own context, which can be another one, and both can call user code.
    public Action? StartReactions { get; set; }

    // An observed cascade passes every node it reaches for the first time, whether or not the node has
    // notified its observers.
    public bool HasToPass(SignalHandlR node) => passed?.Add(node) == true;
}
