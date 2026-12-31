using System.Collections.Concurrent;
using System.Diagnostics;
using MemoizR.Reactive;
using MemoizR.StructuredConcurrency;

namespace MemoizR.Tests;

// The other tests cover what somebody has thought of. This one builds small random graphs and lets
// several flows write to them and read them at the same time. Once a graph is at rest, every node must
// have the value that a computation from scratch gives, and every reaction must have seen it.
[Collection("SequentialStorms")]
public class RandomGraphTests
{
    // To repeat one graph only, set this variable to the seed from the message of the failure.
    private static readonly string? OnlySeed = Environment.GetEnvironmentVariable("MEMOIZR_TEST_SEED");

    [Fact(Timeout = 60000)]
    public async Task Graph_AtRest_EqualsAComputationFromScratch()
    {
        var time = Stopwatch.StartNew();
        var seed = OnlySeed is null ? Random.Shared.Next(int.MaxValue / 2) : int.Parse(OnlySeed);
        while (time.Elapsed < TimeSpan.FromSeconds(10))
        {
            await new RandomGraph(seed).Run();
            seed += OnlySeed is null ? 1 : 0;
        }
    }

    private enum Kind { Sum, Choice, Failing, Fallback, Race, Map, Reduce }

    // A and B are the nodes it reads, C is what a Choice reads instead of B. A value is one of 2 * Range.
    private sealed record Computation(Kind Kind, int A, int B, int C, int Range, bool Yields);

    // The seed determines the graph and everything that is done to it. Only the timing varies.
    private sealed class RandomGraph
    {
        private readonly int seed;
        private readonly Random random;
        private readonly MemoFactory f = new();
        // An odd value is a bad one: a Failing node throws, and all the others pass it on.
        private readonly long[] written;
        private readonly Signal<long>[] signals;
        private readonly Computation[] computations;
        private readonly IStateGetR<long>[] nodes; // the signals, then one for every computation
        private readonly bool canFail;
        // If nothing in the graph can fail, an exception from a read or a transition is a bug.
        private readonly ConfigureAwaitOptions ifItCanFail;
        private readonly bool hasOutages;
        private readonly bool[] isDown;
        private readonly List<(ReactionBase Reaction, int[] Sources, long[] Seen)> reactions = [];
        private readonly ConcurrentBag<Transition> transitions = [];
        private bool isStopping;

        public RandomGraph(int seed)
        {
            this.seed = seed;
            random = new(seed);
            // A map that fails cancels every other computation of its factory, so it has a graph
            // without failures.
            canFail = random.Next(3) > 0;
            ifItCanFail = canFail ? ConfigureAwaitOptions.SuppressThrowing : ConfigureAwaitOptions.None;
            hasOutages = canFail && random.Next(3) == 0;
            written = [.. Enumerable.Range(0, random.Next(1, 4)).Select(_ => 2L * random.Next(3))];
            signals = [.. written.Select(x => f.CreateSignal(x))];

            Kind[] kinds = canFail
                ? [Kind.Sum, Kind.Choice, Kind.Failing, Kind.Fallback, Kind.Race]
                : [Kind.Sum, Kind.Choice, Kind.Race, Kind.Map, Kind.Reduce];
            computations = [.. Enumerable.Range(signals.Length, random.Next(4, 14)).Select(node => new Computation(
                kinds[random.Next(kinds.Length)], random.Next(node), random.Next(node), random.Next(node),
                random.Next(3) == 0 ? 2 : 1_000_003, random.Next(5) == 0))];
            isDown = new bool[signals.Length + computations.Length];
            nodes = [.. signals, .. computations.Select((x, i) => CreateNode(signals.Length + i, x.Kind))];
        }

        public async Task Run()
        {
            try
            {
                await RunRounds().WaitAsync(TimeSpan.FromSeconds(20));
            }
            catch (Exception e)
            {
                var graph = computations.Select((x, i) => $"{signals.Length + i} = {x.Kind}({x.A}, {x.B}, {x.C}) % {x.Range}");
                throw new InvalidOperationException($"Seed {seed}, {signals.Length} signals: {string.Join("; ", graph)}", e);
            }
        }

        private async Task RunRounds()
        {
            foreach (var node in Computed)
            {
                await nodes[node].Get();
            }
            foreach (var _ in Enumerable.Range(0, random.Next(4)))
            {
                CreateReaction();
            }

            foreach (var _ in Enumerable.Range(0, 12))
            {
                await UnderLoad(Enumerable.Range(0, signals.Length).Select(x => (x, Seed: random.Next(), Count: random.Next(1, 7))));
                if (hasOutages)
                {
                    // Nobody tells a node that failed when it can go on. The next write does.
                    await AtRest();
                    Array.Clear(isDown);
                    await UnderLoad(Enumerable.Range(0, signals.Length).Select(x => (x, Seed: random.Next(), Count: 1)));
                }
                await AtRest();
                await AssertUpToDate();
            }

            foreach (var (reaction, _, _) in reactions)
            {
                reaction.Dispose();
            }
        }

        private IEnumerable<int> Computed => Enumerable.Range(signals.Length, computations.Length);

        private IStateGetR<long> CreateNode(int node, Kind kind)
        {
            switch (kind)
            {
                case Kind.Race:
                    return f.CreateConcurrentRace<long, long>(() => Compute(node, Read), async (_, x) =>
                    {
                        await Task.Yield();
                        return x;
                    });
                case Kind.Map:
                    var map = f.CreateConcurrentMap(_ => ComputePart(node, 0, Read), _ => ComputePart(node, 1, Read));
                    return f.CreateMemoizR(async () => (await map.Get()).Sum());
                case Kind.Reduce:
                    return f.CreateConcurrentMapReduce(_ => ComputePart(node, 0, Read), _ => ComputePart(node, 1, Read));
                default:
                    return f.CreateMemoizR(() => Compute(node, Read));
            }
        }

        private void CreateReaction()
        {
            int[] sources = [.. Enumerable.Range(0, random.Next(1, 4)).Select(_ => random.Next(nodes.Length))];
            var seen = new long[sources.Length];
            var builder = f.BuildReaction().AddDebounceTime(TimeSpan.FromMilliseconds(random.Next(10) == 0 ? 1 : 0));
            ReactionBase reaction = (random.Next(2), sources.Length) switch
            {
                (0, 1) => builder.CreateReaction(nodes[sources[0]], x => Volatile.Write(ref seen[0], x)),
                (0, 2) => builder.CreateReaction(nodes[sources[0]], nodes[sources[1]], (x, y) => (seen[0], seen[1]) = (x, y)),
                _ => builder.CreateAdvancedReaction(async () =>
                {
                    foreach (var i in Enumerable.Range(0, sources.Length))
                    {
                        Volatile.Write(ref seen[i], await Read(sources[i]));
                    }
                })
            };
            reactions.Add((reaction, sources, seen));
        }

        private Task<long> Read(int node) => nodes[node].Get();

        private Task<long> FromScratch(int node) => node < signals.Length ? Task.FromResult(written[node]) : Compute(node, FromScratch);

        private async Task<long> Compute(int node, Func<int, Task<long>> read)
        {
            var (kind, a, b, c, _, yields) = computations[node - signals.Length];
            switch (kind)
            {
                case Kind.Map or Kind.Reduce:
                    return await ComputePart(node, 0, read) + await ComputePart(node, 1, read);
                case Kind.Fallback:
                    try
                    {
                        return Mix(node, await read(a), 0);
                    }
                    catch (InvalidOperationException)
                    {
                        return 1;
                    }
            }

            var x = await read(a);
            if (Volatile.Read(ref isDown[node]) || kind == Kind.Failing && x % 2 == 1)
            {
                throw new InvalidOperationException("boom");
            }
            if (yields)
            {
                await Task.Yield();
            }
            return kind is Kind.Sum or Kind.Choice
                ? Mix(node, x, await read(kind == Kind.Choice && x % 4 < 2 ? c : b))
                : Mix(node, x, 0);
        }

        private async Task<long> ComputePart(int node, int part, Func<int, Task<long>> read)
        {
            var (_, a, b, _, _, _) = computations[node - signals.Length];
            return Mix(node, await read(part == 0 ? a : b), 2 * part);
        }

        private long Mix(int node, long x, long y)
            => (x / 2 * 31 + y / 2 * 7 + node) % computations[node - signals.Length].Range * 2 + (x | y) % 2;

        // One writer for every signal, and three readers until the writers are done.
        private async Task UnderLoad(IEnumerable<(int Signal, int Seed, int Count)> writers)
        {
            Volatile.Write(ref isStopping, false);
            Task[] writing = [.. writers.Select(x => Task.Run(() => Write(x.Signal, x.Count, new(x.Seed))))];
            Task[] reading = [.. Enumerable.Range(0, 3).Select(_ => new Random(random.Next())).Select(x => Task.Run(() => ReadUntilStopped(x)))];
            await Task.WhenAll(writing);
            Volatile.Write(ref isStopping, true);
            await Task.WhenAll(reading);
        }

        // Every write changes the value, and the last one is good.
        private async Task Write(int signal, int count, Random random)
        {
            foreach (var left in Enumerable.Range(1, count).Reverse())
            {
                if (hasOutages && left > 1 && random.Next(2) == 0)
                {
                    var node = random.Next(isDown.Length);
                    Volatile.Write(ref isDown[node], !isDown[node]);
                }
                var isBad = canFail && left > 1 && random.Next(3) == 0;
                written[signal] = (written[signal] / 2 + random.Next(1, 3)) % 3 * 2 + (isBad ? 1 : 0);
                using var transition = random.Next(4) == 0 ? f.BeginTransition() : null;
                if (transition != null)
                {
                    transitions.Add(transition);
                }
                await signals[signal].Set(written[signal]);
                if (random.Next(3) == 0)
                {
                    await Task.Yield();
                }
            }
        }

        private async Task ReadUntilStopped(Random random)
        {
            while (!Volatile.Read(ref isStopping))
            {
                await ((Task)Read(random.Next(nodes.Length))).ConfigureAwait(ifItCanFail);
            }
        }

        private async Task AtRest()
        {
            foreach (var transition in transitions)
            {
                await transition.Settled.ConfigureAwait(ifItCanFail);
            }
            transitions.Clear();
            while (reactions.Any(x => x.Reaction.IsPendingSnapshot))
            {
                await Task.Yield();
            }
        }

        // The reactions come first: a Get could bring a node up to date that nobody has told them about.
        private async Task AssertUpToDate()
        {
            foreach (var (_, sources, seen) in reactions)
            {
                foreach (var (node, value) in sources.Zip(seen))
                {
                    Assert.Equal((node, await FromScratch(node)), (node, value));
                }
            }
            // Some stay as they are, so that the next round begins with nodes in different states.
            foreach (var node in Computed.OrderBy(_ => random.Next()).Where(_ => random.Next(4) > 0).ToArray())
            {
                Assert.Equal((node, await FromScratch(node)), (node, await nodes[node].Get()));
            }
        }
    }
}
