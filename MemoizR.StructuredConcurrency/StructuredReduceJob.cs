namespace MemoizR.StructuredConcurrency;

public sealed class StructuredReduceJob<T> : OwnedStructuredJob<T>
{
    private readonly IReadOnlyCollection<Func<IStructuredResourceGroup, Task<T>>> fns;
    private readonly CancellationTokenSource cancellationTokenSource;
    private readonly Func<T, T, T?> reduce;
    private readonly Context context;

    public StructuredReduceJob(IReadOnlyCollection<Func<IStructuredResourceGroup, Task<T>>> fns, Func<T, T, T?> reduce, Context context, ConcurrentMapReduce<T> @this) : base(@this)
    {
        this.fns = fns;
        this.reduce = reduce;
        this.context = context;
        this.cancellationTokenSource = context.CancellationTokenSource!;
    }

    protected override Task AddConcurrentWork(StructuredResourceGroup resourceGroup)
    {
        tasks.AddRange(fns
            .Select(x => new Task<Task>(() => ExecuteFn(x, resourceGroup), resourceGroup.Token)));
        return Task.CompletedTask;
    }

    // Runs one mapped function, folds its result into the accumulator under Lock, and hands the
    // captured sources to the shared accumulator. Extracted from the AddConcurrentWork lambda to
    // keep Cognitive Complexity in budget.
    private async Task ExecuteFn(Func<IStructuredResourceGroup, Task<T>> x, StructuredResourceGroup resourceGroup)
    {
        // A capture of its own, as in StructuredResultsJob: on a shared one, a memo that a sibling is
        // computing would take what we read for a source of its own, and the reduction would lose it.
        // The ContextLock stays that of the evaluation, so a Set in here still throws. The local is the
        // only strong root of the scope.
        var evaluation = context.ReactionScope;
        var scope = context.ForceNewScope();
        scope.ContextLock = evaluation.ContextLock;
        scope.CurrentReaction = owner;
        try
        {
            var r = await x(resourceGroup);
            lock (Lock)
            {
                result = reduce(r, result!);
            }
        }
        catch
        {
            cancellationTokenSource.Cancel();
            throw;
        }
        finally
        {
            // If the run fails, MemoBase looks there for what it has read.
            lock (Lock)
            {
                evaluation.CurrentGets = [.. evaluation.CurrentGets, .. scope.CurrentGets];
            }
        }
        AccumulateSourcesAndObservers(scope);
        GC.KeepAlive(scope);
    }
}
