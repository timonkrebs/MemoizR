using Xunit;
using System.Linq;
using System.Reflection;
using System.Collections.Generic;
using System.Threading.Tasks;
using MemoizR;
using Microsoft.Coyote;
using Microsoft.Coyote.SystematicTesting;

namespace MemoizR.Tests;

public class CoyoteTests
{
    [Fact]
    public void TestThreadSafetyWithCoyote()
    {
        // Coyote can only control scheduling when the assemblies under test have been
        // instrumented with `coyote rewrite` (CI does this before running this test).
        // On a plain `dotnet test` the assemblies are not rewritten, so the engine runs only
        // partially-controlled and reports false deadlocks -- skip rather than fail spuriously.
        if (!IsCoyoteRewritten(typeof(MemoFactory).Assembly))
        {
            return;
        }

        var configuration = Configuration.Create()
            .WithTestingIterations(100);
        var engine = TestingEngine.Create(configuration, TestThreadSafety3Iteration);
        engine.Run();
        if (engine.TestReport.NumOfFoundBugs > 0)
        {
            var bug = engine.TestReport.BugReports.First();
            throw new Exception($"Coyote found a bug: {bug}");
        }
    }

    // Rewritten assemblies carry Coyote's RewritingSignatureAttribute. Match by name so we
    // don't take a compile-time dependency on the (internal) attribute type.
    private static bool IsCoyoteRewritten(Assembly assembly) =>
        assembly.GetCustomAttributesData()
            .Any(a => a.AttributeType.FullName == "Microsoft.Coyote.Rewriting.RewritingSignatureAttribute");

    private async Task TestThreadSafety3Iteration()
    {
        var f = new MemoFactory();

        var v1 = f.CreateSignal(4);

        var m1 = f.CreateMemoizR(async () => await v1.Get() * 2);

        var tasks = new List<Task>();
        for (var i = 0; i < 10; i++)
        {
            var j = i;
            tasks.Add(Task.Run(async () => await v1.Set(j)));
        }
        await Task.WhenAll(tasks);
        await v1.Set(41);

        if (await m1.Get() != 82) throw new Exception($"m1.Get() expected 82, but got {await m1.Get()}");
    }

    // Systematic exploration of the cross-flow lost-update class on a two-level chain: Sets on
    // one flow race Gets (which pull recomputes through p into c) on others. This is the shape
    // where a Stale suppressed at an already-dirty node, or a Clean commit racing a concurrent
    // invalidation, can leave a node cached-stale -- p = s/2 keeps p's value identical across
    // adjacent writes so the diamond down-link cannot mask a missed invalidation of c.
    [Fact]
    public void TestChainLostUpdateWithCoyote()
    {
        if (!IsCoyoteRewritten(typeof(MemoFactory).Assembly))
        {
            return;
        }

        // Potential-deadlock reporting stays disabled: the Coyote fork in use models
        // System.Threading.Lock (CacheStateCell's gate), which is now fully scheduler
        // controlled, but MemoHandlR's mutex is Nito.AsyncEx's AsyncLock, whose async
        // coordination lives in an unrewritten third-party assembly. With that machinery
        // uncontrolled, Coyote's periodic heuristic monitor still engages and fires
        // spuriously under the heavy interleaving of this chain workload (rewriting the
        // Nito assemblies as well was tried and breaks their semantics). The bug this test
        // hunts -- a node cached-stale after the race -- is caught by the value assertion
        // in the iteration, and real hangs still fail the suite via the CI job timeout.
        var configuration = Configuration.Create()
            .WithTestingIterations(100)
            .WithDeadlockTimeout(100)
            .WithPotentialDeadlocksReportedAsBugs(false);
        var engine = TestingEngine.Create(configuration, TestChainLostUpdateIteration);
        engine.Run();
        if (engine.TestReport.NumOfFoundBugs > 0)
        {
            var bug = engine.TestReport.BugReports.First();
            throw new Exception($"Coyote found a bug: {bug}");
        }
    }

    private async Task TestChainLostUpdateIteration()
    {
        var f = new MemoFactory();
        var s = f.CreateSignal(0);
        var p = f.CreateMemoizR(async () => await s.Get() / 2);
        var c = f.CreateMemoizR(async () => await p.Get());
        await c.Get(); // prime the chain so the links exist before the race starts

        var tasks = new List<Task>();
        for (var i = 1; i <= 3; i++)
        {
            var j = i;
            tasks.Add(Task.Run(async () => await s.Set(j)));
            tasks.Add(Task.Run(async () => await c.Get()));
        }
        await Task.WhenAll(tasks);

        // After the race quiesces, a fresh write must propagate through both levels: a node
        // wrongly committed Clean over a pending invalidation would serve the stale value here.
        await s.Set(40);
        var result = await c.Get();
        if (result != 20) throw new Exception($"c.Get() expected 20, but got {result}");
    }

    // Systematic exploration of Invalidate (ADR 0007) racing Gets: an Invalidate landing
    // mid-recompute must refuse that recompute's Clean commit, or the memo caches a value
    // computed from pre-refresh out-of-band state with nothing ever re-dirtying it.
    [Fact]
    public void TestInvalidateWithCoyote()
    {
        if (!IsCoyoteRewritten(typeof(MemoFactory).Assembly))
        {
            return;
        }

        // Same uncontrolled Nito.AsyncEx caveat as TestChainLostUpdateWithCoyote.
        var configuration = Configuration.Create()
            .WithTestingIterations(100)
            .WithDeadlockTimeout(100)
            .WithPotentialDeadlocksReportedAsBugs(false);
        var engine = TestingEngine.Create(configuration, TestInvalidateIteration);
        engine.Run();
        if (engine.TestReport.NumOfFoundBugs > 0)
        {
            var bug = engine.TestReport.BugReports.First();
            throw new Exception($"Coyote found a bug: {bug}");
        }
    }

    private async Task TestInvalidateIteration()
    {
        var f = new MemoFactory();
        var external = 0;
        var m = f.CreateMemoizR(() => Task.FromResult(Volatile.Read(ref external)));
        await m.Get(); // prime so the race starts from a committed Clean value

        var tasks = new List<Task>();
        for (var i = 1; i <= 3; i++)
        {
            var j = i;
            tasks.Add(Task.Run(async () =>
            {
                Volatile.Write(ref external, j);
                await m.Invalidate();
            }));
            tasks.Add(Task.Run(async () => await m.Get()));
        }
        await Task.WhenAll(tasks);

        // After the race quiesces, a final refresh must always surface the latest out-of-band
        // state: a recompute that wrongly committed Clean over a racing Invalidate serves the
        // pre-refresh value here.
        Volatile.Write(ref external, 40);
        await m.Invalidate();
        var result = await m.Get();
        if (result != 40) throw new Exception($"m.Get() expected 40, but got {result}");
    }

    // The two ways a write got lost between nodes when another flow recomputed a parent before the
    // cascade had passed it on (see LostInvalidationTests): the parent's silent mark stopped the
    // cascade, or an evaluation committed Clean over it. Unlike the scenarios above, these check the
    // graph as it settled, because one more write can heal a stranded node and hide the loss.
    [Fact]
    public void TestCascadeBehindSilentMarkWithCoyote() => ExploreUntilSettled(TestCascadeBehindSilentMarkIteration);

    [Fact]
    public void TestSilentMarkDuringEvaluationWithCoyote() => ExploreUntilSettled(TestSilentMarkDuringEvaluationIteration);

    private static void ExploreUntilSettled(Func<Task> iteration)
    {
        if (!IsCoyoteRewritten(typeof(MemoFactory).Assembly))
        {
            return;
        }

        // Same uncontrolled Nito.AsyncEx caveat as TestChainLostUpdateWithCoyote. Both races need a
        // few preemptions at exact places. Delay bounding hits the rarer one about once in 300
        // schedules, the random walk and prioritized scheduling only about once in 2,000.
        var configuration = Configuration.Create()
            .WithTestingIterations(2000)
            .WithDelayBoundingStrategy(false, 3)
            .WithDeadlockTimeout(100)
            .WithPotentialDeadlocksReportedAsBugs(false);
        var engine = TestingEngine.Create(configuration, iteration);
        engine.Run();
        if (engine.TestReport.NumOfFoundBugs > 0)
        {
            var bug = engine.TestReport.BugReports.First();
            throw new Exception($"Coyote found a bug: {bug}");
        }
    }

    private static async Task TestCascadeBehindSilentMarkIteration()
    {
        var f = new MemoFactory();
        var s = f.CreateSignal(1);
        var p = f.CreateMemoizR(async () => await s.Get());
        var c = f.CreateMemoizR(async () => await p.Get());
        var d = f.CreateMemoizR(async () => await c.Get()); // the mark on c is invisible from here
        await d.Get();

        await Task.WhenAll(
            Task.Run(async () => await s.Set(2)),
            Task.Run(async () => await p.Get()));

        var result = await d.Get();
        if (result != 2) throw new Exception($"d.Get() expected 2, but got {result}");
    }

    private static async Task TestSilentMarkDuringEvaluationIteration()
    {
        var f = new MemoFactory();
        var s = f.CreateSignal(1);
        var t = f.CreateSignal(0);
        var p = f.CreateMemoizR(async () => await s.Get());
        var c = f.CreateMemoizR(async () => await p.Get() * 10 + await t.Get());
        await c.Get();
        await t.Set(1); // c has to recompute while p is still clean

        await Task.WhenAll(
            Task.Run(async () => await c.Get()),
            Task.Run(async () => await s.Set(2)),
            Task.Run(async () => { await p.Get(); await p.Get(); }));

        var result = await c.Get();
        if (result != 21) throw new Exception($"c.Get() expected 21, but got {result}");
    }
}
