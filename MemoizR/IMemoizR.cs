namespace MemoizR;

internal interface IMemoizR : IMemoHandlR
{
    Task UpdateIfNecessary();

    CacheState State { get; set; }

    void Stale(CacheState state, Cascade cascade);
}
