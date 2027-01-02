# Change Log
All notable changes to this project will be documented in this file.
 
The format is based on [Keep a Changelog](http://keepachangelog.com/)
and this project adheres to [Semantic Versioning](http://semver.org/).

## [Unreleased]

### Added
- `docs/diagnostics.md` explains each analyzer rule with an example that triggers it and the same
  program fixed, and the rules' help links point there. A test compiles these examples and the ones
  in the READMEs, four of which did not compile.
- First data-race safety layer for the user boundary (issue #36, see ADR 0003): a `[Sendable]`
  attribute, structural verification via `SendableChecker`, and an opt-in
  `MemoFactoryOptions.StrictSendableChecks` factory mode that rejects, at node creation,
  value types that are not verifiably immutable or thread-safe.
- Dynamic isolation assertions (the runtime analog of Swift's `preconditionIsolated`):
  `AsyncAsymmetricLock.IsHeldByCurrentFlow`, `Context.IsEvaluationIsolated`,
  `MemoFactory.AssertEvaluationIsolated()`, and a DEBUG-only assert that graph rewiring only
  ever happens inside a ContextLock-serialized evaluation.
- Compile-time data-race diagnostics (issue #36 second layer, see ADR 0004): a
  `MemoizR.Analyzers` Roslyn package bundled inside the MemoizR NuGet package — MZR001
  (non-Sendable value type at a factory creation site, mirroring strict mode), MZR002 (a
  reactive computation writes captured/shared state; lift it into a Signal), MZR003
  (`Signal.Set` inside a computation, which throws at runtime, reported at build time).
  Reference types with a non-private settable (non-init) property now count as non-Sendable
  in both the analyzer and `SendableChecker`, and a visible get-only property's type must
  itself be Sendable (with `System.Type` green-listed on both sides so non-sealed records'
  synthesized `EqualityContract` is not falsely rejected). MZR002/MZR003 also analyze
  computations passed as method groups or local functions declared in the same file, MZR002
  flattens nested deconstruction targets (`(a, (b, c)) = ...`), and MZR003 inspects only the
  computation's direct execution path, so a deferred callback the computation merely builds
  (its own documented escape) is not flagged. The collection green-list matches known framework
  definitions rather than namespaces (user types declared inside `System.Collections.*` are not
  blessed), which also makes the deliberately-abstract `FrozenDictionary`/`FrozenSet` verify
  correctly on both sides.
- Custom executors for reactive side effects (issue #36, the Swift SE-0392 analog, see ADR
  0005): `IExecutor` (`Enqueue`/`IsCurrent`) with `executor.AssertIsolated()`,
  `SynchronizationContextExecutor`, a `DedicatedThreadExecutor` whose installed
  SynchronizationContext keeps async continuations on its thread (a true serial isolation
  seat), `MemoFactory.AddExecutor(...)`, and a per-builder `ReactionBuilder.AddExecutor(...)`
  override. Reaction marshalling now routes through `IExecutor`: `AddSynchronizationContext`
  and `MemoizR.Wpf`'s `AddWpfDispatcher` wrap the context in a `SynchronizationContextExecutor`.
- EXPERIMENTAL actor engine (issue #36 layer 5, see ADR 0006): `CreateActorSignal` /
  `CreateActorMemoizR` nodes whose graph bookkeeping runs as synchronous turns of a per-context
  `GraphActor` (a serial channel loop that also implements `IExecutor`) instead of under locks —
  same observable semantics (lazy memoization, generation-guarded commits, diamond absorption,
  dynamic rewiring, lock-free clean fast path), no monitors, no deadlock surface, plus a
  read-evidence guard (`(source, generation)` pairs re-verified at commit) that closes the
  late-wired-observer staleness hole. Failure paths record the caller's read evidence before
  bumping the generation, so a computation that catches a dependency's failure cannot cache its
  fallback Clean over the still-dirty dependency; cycles are detected via the evaluation chain
  (unawaited sibling reads of one memo from a single computation wait instead of throwing);
  cross-context actor reads and actor reads from inside lock-engine computations (of any
  context) are rejected at the read; evaluation frames expire at commit so deferred writes
  scheduled inside a computation are not falsely rejected; equal-value `ActorSignal.Set` is a
  complete no-op, matching the lock engine. Lock-engine reads inside actor computations are
  rejected symmetrically (gated on the actor engine being in use, so lock-only processes pay a
  single static-bool branch per read), scan-crossed dependency cycles surface as the new
  `CyclicDependencyException` instead of hiding behind a stale serve, and
  `EagerRelativeSignal.Set` pins the scope it locks so `AssertEvaluationIsolated` recognizes
  its callbacks. `GraphActor` turns install a SynchronizationContext that posts continuations
  back as fresh turns, so async work pinned to the actor as its executor stays on the actor
  across awaits, and `ConcurrentMap` publishes its materialized results read-only so the shared
  value cannot be cast back to the backing array and mutated.
- `CreateReaction(...)` convenience overloads directly on the factory — sugar for `BuildReaction().CreateReaction(...)` with the default label and debounce
- MemoizR.Wpf package: `AddWpfDispatcher` routes reaction actions to the WPF UI thread (via `Application.Current.Dispatcher` or an explicit `Dispatcher`) while the dependency graph keeps evaluating on the thread pool (#13)
- Causality Trigger Clock (#39, see docs/architecture/causality-trigger-clock.md): every node
  carries a causality stamp recording exactly which signal versions its current value reflects
  — per-signal trigger counters bumped on value-changing Sets, per-node stamps (own + one per
  source) captured at source-read time and published atomically with the value (the stamp rides
  in the value box, so a (value, stamp) pair can never tear). Stamps are ITC-inspired canonical
  event trees (uniform regions collapse — 64 fresh contiguous signals serialize to a handful of
  bytes; joins share subtrees; equal maps have identical representations) with a frozen,
  deterministic binary wire format (v2), incarnation epochs for reset resilience (a restarted
  graph's stamps are never equal/consistent with, and refuse to join, their pre-reset
  incarnation), and the read surface for a distributed sync layer:
  `IStampedGetR<T>.GetWithStamp()` on all value nodes, public `Stamp`/`SourceStamps`/`Id` on
  every node, `CausalityStamp` (`Epoch`, `Join`, `IsConsistentWith`, `IsDominatedBy`,
  `Serialize`/`Deserialize`; creation stays internal), plus per-context node-id slices
  (`MemoFactory(contextKey, idRangeStart, idRangeEnd)`) so distributed peers' merged stamps can
  never collide on an id. A runnable two-peer bridge sample (stale/pull protocol, glitch
  barrier, late-delivery dropping, reset detection) lives in samples/DistributedGraphSample.

### Changed
- Reactions now evaluate their separate-parameter dependencies in parallel on the thread pool; with an executor registered (e.g. via `AddSynchronizationContext`/`AddWpfDispatcher`/`AddExecutor`), only the action (with the already-evaluated values) is marshalled to it, and `CreateAdvancedReaction` keeps running its whole body on the executor (#13)
- `ReactionBuilder`'s public constructor takes `IExecutor?` instead of
  `SynchronizationContext?`. `BuildReaction()` / `AddSynchronizationContext` callers are
  unaffected (the context is wrapped in a `SynchronizationContextExecutor`).
- Reading a `ConcurrentRace` no longer outdates the memos that hold an earlier result of it. If the
  results differed (another winner, a new object), two memos over the same race, read in turn,
  outdated each other and ran the race again on every `Get`. Both are cached now.
- Further writes no longer extend the debounce of a reaction (`ReactionBuilder.AddDebounceTime`). As
  long as they kept coming, a reaction on a signal did not run at all, nor did one with a memo in
  between if they were part of a transition or an action. Now every reaction runs about once per
  debounce time. This has three consequences:
  - `IsPending` of a reaction goes off after such a run, unless another write has come during it. So do
    `IsPending` and `Pending` of a transition that is still open. (`IsPending` of an action stays on
    until the action is over.)
  - What one transition or action writes can show up bit by bit: if it takes longer than the debounce,
    or if an earlier write has opened the debounce. So let an action write the confirmed value at the
    very end: its patches stay until then, and both would be visible.
  - The run sees the `AsyncLocal` values (`CultureInfo.CurrentCulture`, `Activity.Current`, the current
    user) of the write that has opened the debounce, no longer those of the last one.
- `Get` of a memo, `ConcurrentMap`, `ConcurrentMapReduce` or `ConcurrentRace` that reads a node of another
  `MemoFactory` throws an `InvalidOperationException` (its stack trace shows that read). The node cannot
  tell its reader about a change, so a memo kept an outdated value until something else made it run again.
  A race runs on every `Get` and was up to date, but whoever cached its result was not. The computation
  itself still runs to its end, and so does another one that reads its value, but the `Get` of that throws
  as well. (In a race, only what is read before it has a winner counts, so whether it throws can depend on
  the timing.) If the computation fails after that read, its reader gets the error and not this exception.
  `CreateOptimistic` throws right away if its source belongs to another factory. Share a context by key
  (`new MemoFactory("sharedKey")`), or wrap the read in `Untrack` of the reader's factory if a snapshot is
  enough. `CreateReaction` can depend on nodes of other factories, now also on a single one. (What the
  body of a `CreateAdvancedReaction` reads there is only a snapshot.) But the action of a `CreateReaction`
  does not run on a memo whose `Get` throws, and the body of a `CreateAdvancedReaction` gets the exception
  from its read. `Resume` passes the exception on, and so does `Transition.Settled` if a write of the
  transition reaches the reaction. (`CreateAsyncEnumerableExperimental` over such a memo just waits, as
  over any memo whose `Get` throws.)
- `Transition.Settled` can throw where it used to complete, and with it `ActionRun.Settled` and
  `await using (factory.BeginTransition())`: if the run of a memo, map or reduction that a reaction reads
  ends with an `OperationCanceledException`. That can come from `Cancel()`, from another map, reduction or
  race of the factory that has failed, or from the computation itself, like a timeout of `HttpClient`
  (see below).
- `Untrack` of an async body without a result covers all of it, no longer only what comes before its
  first `await`. A memo that depended on something only through the rest no longer does.
- Flows that share a factory get in each other's way less once that has been busy. Every `Get` that has
  to compute registers its flow with the context, and used to count all registered flows on that
  occasion, which takes every lock of the table. After some thousand of them, four flows that each write
  and read a chain of ten memos of their own needed about twice as long as now.

### Fixed
- A latent permanent-staleness hole in the lock-based engine — surfaced by the actor-engine work
  (ADR 0006) — where a memo that wired its observer link to an already-dirty source only at the
  end of an un-primed evaluation could commit Clean over that source and never be re-dirtied. It
  is closed by eager capture-time subscription (the observer link is in place before the source
  recomputes, so an in-flight Set bumps the generation and the commit is refused) and guarded by
  `LockEngineStormTests.LockEngine_UnprimedChainUnderStorm_NeverStrandsStale`. The actor engine reaches
  the same guarantee via read-evidence pairs.
- Lost invalidations in the lock-based engine that left memos and reactions on an outdated value
  after everything had settled, in many cases for good (see docs/architecture/concurrency.md §6.3
  to §6.5):
  - A cascade stopped at a node that was already dirty although its observers had not been told. A
    parent recomputed for somebody else marks a node silently: another flow could do that in the middle
    of a write, and a `ConcurrentMap`, `ConcurrentMapReduce` or `ConcurrentRace` that no longer reads
    one of its sources gets such marks without any concurrency. A fault leaves a node dirty below
    observers that settled on the last good value or on a fallback, so a single exception froze
    everything two levels below it. The cascade now stops only where the observers were notified
    since the node was last asked for its value.
  - A run that failed before it had asked one of its sources could not be reached through that source
    any more, because the source had told it already. The first write after a failed run now goes all
    the way, and so does one that arrives while the next run is failing, too.
  - An evaluation committed Clean on a memo value that another flow had replaced while it was
    running. The node now stays dirty in that case, so the next read recomputes it, and the write
    behind the new value makes a reaction run again. An evaluation that fails no longer discards a
    write that arrived in the meantime.
  - A memo whose run failed forgot everything it had read for the first time. If its very first run
    failed, a reaction on it did not run again and a memo that had caught the fault kept its fallback,
    whatever was written later, until somebody else read the memo. It now stays subscribed to what
    the failed run has read.
  - A memo that failed on a new value of its source missed that value for good if the next write
    left the source as it was. After a failed run, every write that reaches a memo now makes it
    recompute.
  - A memo or reaction that had caught a fault kept its fallback if the source recovered to the value
    it had before, or to `default(T)` if it never had one, because that is no change.
  - After such a mark or a fault, `ConcurrentRace` did not pass the next invalidation on.
- A write to a signal is now one step (see docs/architecture/concurrency.md §5). Other flows could get
  in while it was still marking the graph:
  - Whoever had awaited a `Set` could still read the value from before it, if the write of another flow
    had just come through the same memo.
  - A reaction without a debounce, or with a short one, could start too early and show one half of the
    write.
  - `Transition.Settled` could complete before a reaction had shown the write, if a memo that the
    reaction depends on changed its sources in the meantime.

  A plain `Get` outside of a computation still takes no lock, and `CreateReaction` reads several
  dependencies like that, too. While a write is marking the graph, a memo can return its old value
  right after the signal has returned the new one. (Such a reaction then runs once more.)

  The price: while a write is marking the graph (up to 1 ms for 10,000 memos), other writes of the
  factory and computations that read have to wait. If a flow writes in a loop to a signal that hundreds
  of memos read, it nearly stops them, unless it pauses for about as long as the marking takes.
- A write inside a transition or an action went through the graph once per path, which takes twice as
  long with every further level of diamonds. If reads in parallel had left a cycle in the graph, it
  ended in a stack overflow. It now passes a node once, rarely twice.
- The children of a `ConcurrentMapReduce` lost dependencies if they read memos. While one of them was
  computing a memo, what the others read counted as a source of that memo. The reduction then kept an
  outdated value, and memos could depend on each other in a cycle. Every child now has a scope of its
  own, like the children of a `ConcurrentMap`. (Other reads that one computation does in parallel, with
  `Task.WhenAll` or in the branches of a `ConcurrentRace`, can still get mixed up like that. Then a value
  can stay outdated, and a cycle can make a later `Get` hang.)
- While an `Untrack` was running, whatever the computation read in parallel was not tracked either. After
  two that overlapped, the rest of it was not tracked at all. And a memo that was being computed meanwhile
  could take what the body read for a source of its own. The body now reads as if it was outside of the
  computation. What it leaves behind can also write as soon as the computation is over.
- If the body of a reaction reads several nodes of another factory in parallel, a memo among them no
  longer takes the others for sources of its own, which could end in a cycle as well.
- The same happened to work that a computation had started and left behind. As soon as the computation is
  over, that now reads for nobody. A `Set` there no longer throws just because a memo is being computed
  next to it, unless a memo, map, reduction or race has left the work behind, and the memo next to it has
  begun before that was over. The other side of it: a computation that waits for what an inner one has
  left behind no longer hears of a change to what that reads, so its value stays outdated.
- An `async` lambda in `CreateReaction` is like that after the first `await` that has to wait, because the
  reaction does not wait for it. (Only a `Set` there still throws until the update has ended. On a UI
  thread, one right after `await Task.Yield()` nearly always comes too early. Let an action write instead.)
  So far, the reaction followed some of what the lambda read after that by chance, above all on a UI
  thread, and a memo that was read there could lose its sources. A memo that the lambda has begun to read
  before that still does if the reaction ends first, see docs/architecture/concurrency.md §2.
- A reaction of `CreateAdvancedReaction` that was resumed by a computation, or by what one had left behind,
  shared the scope of that. If two were resumed at the same time, or if the computation went on reading
  meanwhile, one of them lost sources: a memo then kept an outdated value, and a reaction did not run
  again.
- With every run of a reaction that depends on nodes of another factory, that factory kept about 100
  bytes per such node for good.
- Memos that had been dropped stayed among the observers of their sources. If a memo creates others
  whenever it runs, that list grew with every run, and every write walked over all of it.
- The body of an action can read and write in parallel. Of two reads, one could need the memo that the
  other was computing; both then hung for good, and so did everybody else who read these memos. If a
  reaction had started the action, a write threw as long as another read or write of the body was still
  running.
- A reaction took a source for unchanged if its run had ended with an `OperationCanceledException` while
  the reaction was checking it. `Transition.Settled` completed although the reaction was still showing the
  old value. It now faults with that exception. (But if there is a memo in between that reads nothing else
  that was written, this one goes on serving its last good value, and `Settled` completes.)
- A reaction missed a write if its clock (`AddTimeProvider`) refused the timer of the debounce, and all of
  them if the debounce was too long for a timer (over 49 days). It now runs without the debounce.
- Debounced reaction updates no longer capture the scheduling thread's SynchronizationContext for their continuation, so creating a reaction (or setting a signal) on a UI thread no longer evaluates the dependency graph on that thread (#13)

## [0.1.0] - 2023-10-06
 
### Added
- Added Structured Concurrency primitives
   
### Changed
- Made MemoizR async
 
### Fixed

## [0.0.4] - 2023-09-18
 
### Added
- Added Reactive MemoizR
   
### Changed
- 
 
### Fixed

## [0.0.3] - 2023-09-15
 
### Added
- Context override
   
### Changed
- 
 
### Fixed

## [0.0.2] - 2023-08-30
 
### Added
- possibility to override default equality
   
### Changed
 
### Fixed
- possible concurrency problem when evaluating the graph

## [0.0.1] - 2023-08-29
 
### Added
- Initial Implementation

### Changed
 
### Fixed
