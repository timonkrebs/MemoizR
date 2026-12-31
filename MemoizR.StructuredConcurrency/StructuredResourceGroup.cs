namespace MemoizR.StructuredConcurrency;

public sealed class StructuredResourceGroup : IStructuredResourceGroup
{
    private readonly List<object> resources = new();
    private readonly Lock mutex = new();
    private readonly CancellationTokenSource cancellationTokenSource;

    public CancellationToken Token { get; }

    public StructuredResourceGroup(CancellationToken token)
    {
        cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(token);
        Token = cancellationTokenSource.Token;
    }

    // Stops the children of this group, but nothing else in the context.
    internal void Cancel() => cancellationTokenSource.Cancel();

    public void AddResource(IDisposable resource)
    {
        lock (mutex)
        {
            resources.Add(resource);
        }
    }

    public void AddResource(IAsyncDisposable resource)
    {
        lock (mutex)
        {
            resources.Add(resource);
        }
    }

    public async Task DisposeResources()
    {
        List<object> resourcesToDispose;
        lock (mutex)
        {
            resourcesToDispose = new List<object>(resources);
            resources.Clear();
        }

        resourcesToDispose.Reverse();

        List<Exception>? exceptions = null;

        foreach (var resource in resourcesToDispose)
        {
            try
            {
                if (resource is IAsyncDisposable asyncDisposable)
                {
                    await asyncDisposable.DisposeAsync();
                }
                else if (resource is IDisposable disposable)
                {
                    disposable.Dispose();
                }
            }
            catch (Exception ex)
            {
                (exceptions ??= new()).Add(ex);
            }
        }
        cancellationTokenSource.Dispose();
        if (exceptions != null)
        {
            throw new AggregateException(exceptions);
        }
    }
}
