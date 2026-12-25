namespace MemoizR.Tests;

// Unit tests for the CacheStateCell protocol -- the correctness core of the cross-flow
// lost-update guard (see docs/architecture/concurrency.md §6 and ADR 0001). Every rule here is
// otherwise pinned only end-to-end through race reproductions; these lock the contract at the
// unit level so a refactor cannot quietly weaken it.
public class CacheStateCellTests
{
    [Fact]
    public void Invalidate_Escalates_AndBumpsGeneration()
    {
        var cell = new CacheStateCell(CacheState.CacheClean);
        var token = cell.Generation;

        Assert.True(cell.Invalidate(CacheState.CacheDirty));
        Assert.Equal(CacheState.CacheDirty, cell.State);

        // The bump must block a commit snapshotted before the invalidation.
        Assert.False(cell.TryCommitClean(token));
        Assert.Equal(CacheState.CacheDirty, cell.State);
    }

    [Fact]
    public void Invalidate_Suppressed_StillBumpsGeneration()
    {
        // The rule that closes the suppressed-Stale lost update: a node that is already this dirty
        // and has told its observers lets the cascade stop, but the generation must bump so an
        // in-flight evaluation cannot commit Clean over the invalidation it never observed.
        var cell = new CacheStateCell(CacheState.CacheClean);
        cell.Invalidate(CacheState.CacheDirty);

        var token = cell.Generation;
        Assert.False(cell.Invalidate(CacheState.CacheCheck)); // suppressed: Check <= Dirty
        Assert.Equal(CacheState.CacheDirty, cell.State);      // state untouched

        Assert.False(cell.TryCommitClean(token));             // but the commit is refused
        Assert.Equal(CacheState.CacheDirty, cell.State);
    }

    [Fact]
    public void Invalidate_EscalatesOverEvaluating()
    {
        // Evaluating is the LOWEST enum value, so any invalidation escalates over it -- this is
        // what catches a Stale that lands mid-recompute.
        var cell = new CacheStateCell(CacheState.CacheClean);
        var token = cell.BeginEvaluation();
        Assert.Equal(CacheState.Evaluating, cell.State);

        Assert.True(cell.Invalidate(CacheState.CacheCheck)); // 1 > -1: escalates
        Assert.Equal(CacheState.CacheCheck, cell.State);
        Assert.False(cell.TryCommitClean(token));
    }

    [Fact]
    public void InvalidateFromParent_Escalates_WithoutBumpingGeneration()
    {
        // The diamond down-link: a parent marking us dirty during our own same-flow evaluation
        // (we are reading that very parent) must be absorbed -- the commit still succeeds.
        var cell = new CacheStateCell(CacheState.CacheClean);
        var token = cell.BeginEvaluation();

        cell.InvalidateFromParent(CacheState.CacheDirty);
        Assert.Equal(CacheState.CacheDirty, cell.State);     // escalated...

        Assert.True(cell.TryCommitClean(token));             // ...but absorbed: commit wins
        Assert.Equal(CacheState.CacheClean, cell.State);
    }

    [Fact]
    public void InvalidateFromParent_NeverDowngrades()
    {
        var cell = new CacheStateCell(CacheState.CacheClean);
        cell.Invalidate(CacheState.CacheDirty);

        cell.InvalidateFromParent(CacheState.CacheCheck);    // Check < Dirty: ignored
        Assert.Equal(CacheState.CacheDirty, cell.State);
    }

    [Fact]
    public void BeginEvaluation_MarksEvaluating_WithoutBumpingGeneration()
    {
        var cell = new CacheStateCell(CacheState.CacheClean);
        cell.Invalidate(CacheState.CacheDirty);

        var token = cell.BeginEvaluation();
        Assert.Equal(CacheState.Evaluating, cell.State);

        // No invalidation happened since the snapshot: the evaluation may commit.
        Assert.True(cell.TryCommitClean(token));
        Assert.Equal(CacheState.CacheClean, cell.State);
    }

    [Fact]
    public void Generation_SnapshotMatchesBeginEvaluation_WhenUndisturbed()
    {
        // UpdateIfNecessary snapshots via Generation (parent-check phase); Update re-snapshots
        // via BeginEvaluation. With no invalidation in between they must agree, so a commit
        // against the earlier token also succeeds.
        var cell = new CacheStateCell(CacheState.CacheClean);
        cell.Invalidate(CacheState.CacheCheck);

        var outer = cell.Generation;
        var inner = cell.BeginEvaluation();
        Assert.Equal(outer, inner);
    }

    [Fact]
    public void Force_AlwaysSetsState_AndBumpsGeneration()
    {
        // Constructor Dirty and the catch paths: unconditional, and counts as an invalidation
        // against any in-flight evaluation.
        var cell = new CacheStateCell(CacheState.CacheClean);
        var token = cell.BeginEvaluation();

        cell.Force(CacheState.CacheCheck);
        Assert.Equal(CacheState.CacheCheck, cell.State);
        Assert.False(cell.TryCommitClean(token));
        Assert.Equal(CacheState.CacheCheck, cell.State);
    }

    [Fact]
    public void TryCommitClean_IsIdempotent_ForTheSameToken()
    {
        // The double-commit pattern in Update (publish Clean early, re-confirm after the diamond
        // propagation) relies on a second commit against the same undisturbed token succeeding.
        var cell = new CacheStateCell(CacheState.CacheClean);
        cell.Invalidate(CacheState.CacheDirty);
        var token = cell.BeginEvaluation();

        Assert.True(cell.TryCommitClean(token));
        Assert.True(cell.TryCommitClean(token));
        Assert.Equal(CacheState.CacheClean, cell.State);
    }

    [Fact]
    public void Invalidate_OutGeneration_IsTheCommitThreshold()
    {
        // ADR 0007: a commit reflects an invalidation exactly when its token is >= the
        // invalidation's post-bump generation -- the wavefront-membership rule transitions
        // complete on.
        var cell = new CacheStateCell(CacheState.CacheClean);
        var preToken = cell.BeginEvaluation();

        Assert.True(cell.Invalidate(CacheState.CacheDirty, out var threshold));
        Assert.True(threshold > preToken);        // strictly above every pre-bump snapshot
        Assert.False(cell.TryCommitClean(preToken)); // a pre-invalidation evaluation can't satisfy it

        var postToken = cell.BeginEvaluation();
        Assert.True(postToken >= threshold);      // an evaluation started after the bump can
        Assert.True(cell.TryCommitClean(postToken));
    }

    [Fact]
    public void LastCleanCommitToken_TracksOnlySuccessfulCommits()
    {
        // The registration-race recovery read (ADR 0007): -1 before any commit, unchanged by a
        // refused commit, the committed token after a successful one.
        var cell = new CacheStateCell(CacheState.CacheClean);
        Assert.Equal(-1, cell.LastCleanCommitToken);

        var token = cell.BeginEvaluation();
        cell.Invalidate(CacheState.CacheDirty, out var threshold);
        Assert.False(cell.TryCommitClean(token));
        Assert.Equal(-1, cell.LastCleanCommitToken);
        Assert.True(cell.LastCleanCommitToken < threshold); // the recovery check would not fire

        var freshToken = cell.BeginEvaluation();
        Assert.True(cell.TryCommitClean(freshToken));
        Assert.Equal(freshToken, cell.LastCleanCommitToken);
        Assert.True(cell.LastCleanCommitToken >= threshold); // now it would
    }

    [Fact]
    public void Invalidate_AfterASilentMark_NotifiesTheObservers()
    {
        // A parent's mark dirties us without telling our observers, so being this dirty already
        // must not stop the cascade. It stops from the second invalidation on. That they were told
        // before the last commit does not count, they have settled since.
        var cell = new CacheStateCell(CacheState.CacheClean);
        cell.Invalidate(CacheState.CacheDirty);
        Assert.True(cell.TryCommitClean(cell.BeginEvaluation()));
        cell.InvalidateFromParent(CacheState.CacheDirty);

        Assert.True(cell.Invalidate(CacheState.CacheCheck));
        Assert.Equal(CacheState.CacheDirty, cell.State);
        Assert.False(cell.Invalidate(CacheState.CacheCheck));
    }

    [Fact]
    public void Invalidate_AfterAPullThatLeftUsDirty_NotifiesTheObservers()
    {
        // Below a faulted parent the pull ends without a commit, while the observer that pulled
        // commits Clean on the last good value.
        var cell = new CacheStateCell(CacheState.CacheClean);
        cell.Invalidate(CacheState.CacheCheck);
        cell.BeginPull();

        Assert.True(cell.Invalidate(CacheState.CacheCheck));
        Assert.False(cell.Invalidate(CacheState.CacheCheck));
    }

    [Fact]
    public void Invalidate_InANewRound_NotifiesTheObserversOnceMore()
    {
        // An observer whose run failed may have settled without asking us.
        var cell = new CacheStateCell(CacheState.CacheClean);
        Assert.True(cell.Invalidate(CacheState.CacheDirty, round: 1));
        Assert.False(cell.Invalidate(CacheState.CacheDirty, round: 1));
        Assert.True(cell.Invalidate(CacheState.CacheDirty, round: 2));
        Assert.False(cell.Invalidate(CacheState.CacheDirty, round: 2));
    }

    [Fact]
    public void Invalidate_AfterAFailedEvaluation_CallsForARecompute()
    {
        // The parent scan would compare with what the failed evaluation has read.
        var cell = new CacheStateCell(CacheState.CacheClean);
        cell.Fail(cell.BeginEvaluation(), CacheState.CacheCheck);
        Assert.True(cell.TryCommitClean(cell.BeginPull())); // back to the last good value
        Assert.Equal(CacheState.CacheClean, cell.State);
        cell.Invalidate(CacheState.CacheCheck);
        Assert.Equal(CacheState.CacheDirty, cell.State);

        Assert.True(cell.TryCommitClean(cell.BeginEvaluation()));
        cell.Invalidate(CacheState.CacheCheck);
        Assert.Equal(CacheState.CacheCheck, cell.State);
    }

    [Fact]
    public void RecordFault_IsOutdatedByTheNextValueOfTheSource_UntilTheNextEvaluation()
    {
        var source = new MemoFactory().CreateSignal(1);
        var cell = new CacheStateCell(CacheState.CacheClean);
        cell.RecordFault(source); // nobody is evaluating
        source.PublishValueWithCapturedStamps(source.Value, changed: false);
        Assert.False(cell.IsFaultOutdated);

        var token = cell.BeginEvaluation();
        cell.RecordFault(source);
        Assert.False(cell.IsFaultOutdated);

        source.PublishValueWithCapturedStamps(source.Value, changed: false);
        Assert.True(cell.IsFaultOutdated);
        cell.InvalidateFromParent(CacheState.CacheDirty);
        Assert.True(cell.TryCommitClean(token));
        Assert.Equal(CacheState.CacheDirty, cell.State);
        Assert.True(cell.IsFaultOutdated);

        cell.BeginEvaluation();
        Assert.False(cell.IsFaultOutdated);
    }

    [Fact]
    public void TryCommitClean_OverAReplacedRead_CountsButStaysDirty()
    {
        var source = new MemoFactory().CreateSignal(1);
        var cell = new CacheStateCell(CacheState.CacheClean);

        // The mark only announced the value the evaluation went on to read.
        var token = cell.BeginEvaluation();
        ChangeAndMark(source, cell);
        cell.RecordRead(source, source.ValueChanges);
        Assert.True(cell.TryCommitClean(token));
        Assert.Equal(CacheState.CacheClean, cell.State);

        // The value was replaced after it had been read. The evaluation is over for everyone who
        // waits for it, and the cascade behind the new value has to get through to the observers.
        cell.Invalidate(CacheState.CacheDirty);
        token = cell.BeginEvaluation();
        cell.RecordRead(source, source.ValueChanges);
        ChangeAndMark(source, cell);
        Assert.True(cell.TryCommitClean(token));
        Assert.Equal(CacheState.CacheDirty, cell.State);
        Assert.Equal(token, cell.LastCleanCommitToken);
        Assert.True(cell.Invalidate(CacheState.CacheCheck));

        // The next evaluation starts over. If the parent has published its next value but not yet
        // marked us when it commits, the mark is what makes it dirty.
        token = cell.BeginEvaluation();
        cell.RecordRead(source, source.ValueChanges);
        source.PublishValueWithCapturedStamps(source.Value + 1, changed: true);
        Assert.True(cell.TryCommitClean(token));
        Assert.Equal(CacheState.CacheClean, cell.State);
    }

    [Fact]
    public void TryCommitClean_WithoutAnEvaluation_KeepsAMark()
    {
        // The CacheCheck path resolved every parent as unchanged, then one of them changed.
        var cell = new CacheStateCell(CacheState.CacheClean);
        cell.Invalidate(CacheState.CacheCheck);
        AssertKeepsAMark(cell.BeginPull());

        // An evaluation that is over does not answer for later marks with its reads.
        var token = cell.BeginEvaluation();
        Assert.True(cell.TryCommitClean(token));
        AssertKeepsAMark(token);
        cell.Fail(cell.BeginEvaluation(), CacheState.CacheCheck);
        AssertKeepsAMark(cell.BeginPull());
        cell.BeginEvaluation();
        cell.Force(CacheState.CacheCheck);
        AssertKeepsAMark(cell.BeginPull());

        void AssertKeepsAMark(int committing)
        {
            cell.InvalidateFromParent(CacheState.CacheDirty);
            Assert.True(cell.TryCommitClean(committing));
            Assert.Equal(CacheState.CacheDirty, cell.State);
        }
    }

    [Fact]
    public void Fail_MovesToTheGivenState_UnlessTheInputsAreOutdated()
    {
        var source = new MemoFactory().CreateSignal(1);
        var cell = new CacheStateCell(CacheState.CacheClean);

        // The mark only announced the value it failed on. Nobody can commit against it any more.
        var token = cell.BeginEvaluation();
        ChangeAndMark(source, cell);
        cell.RecordRead(source, source.ValueChanges);
        cell.Fail(token, CacheState.CacheCheck);
        Assert.Equal(CacheState.CacheCheck, cell.State);
        Assert.False(cell.TryCommitClean(token));

        // An invalidation landed while the evaluation was failing.
        token = cell.BeginEvaluation();
        cell.Invalidate(CacheState.CacheCheck);
        cell.Fail(token, CacheState.CacheCheck);
        Assert.Equal(CacheState.CacheDirty, cell.State);

        // A parent replaced the value it failed on.
        token = cell.BeginEvaluation();
        cell.RecordRead(source, source.ValueChanges);
        ChangeAndMark(source, cell);
        cell.Fail(token, CacheState.CacheCheck);
        Assert.Equal(CacheState.CacheDirty, cell.State);
    }

    // What a parent does when it recomputes to a different value.
    private static void ChangeAndMark(Signal<int> parent, CacheStateCell cell)
    {
        parent.PublishValueWithCapturedStamps(parent.Value + 1, changed: true);
        cell.InvalidateFromParent(CacheState.CacheDirty);
    }
}
