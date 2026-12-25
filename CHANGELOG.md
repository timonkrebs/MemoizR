# Change Log
All notable changes to this project will be documented in this file.
 
The format is based on [Keep a Changelog](http://keepachangelog.com/)
and this project adheres to [Semantic Versioning](http://semver.org/).

## [Unreleased]

### Added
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
- Flows that share a factory get in each other's way less. Every `Get` that has to compute registers its
  flow with the context, and used to count all registered flows on that occasion, which takes every lock
  of the table. Four flows, each of which writes and reads a chain of ten memos of its own, now need
  about half the time.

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
    parent recomputed for somebody else marks a node silently: another flow does that in the middle
    of a write, and a `ConcurrentMap`, `ConcurrentMapReduce` or `ConcurrentRace` that no longer reads
    one of its sources gets such marks without any concurrency. A fault leaves a node dirty below
    observers that settled on the last good value or on a fallback, so a single exception froze
    everything two levels below it. The cascade now stops only where the observers were notified
    since the node was last asked for its value.
  - A run that failed before it had asked one of its sources could not be reached through that source
    any more, because the source had told it already. The first write after a failed run now goes all
    the way, and so does one that arrives while the next run is failing, too.
  - An evaluation committed Clean on a memo value that another flow had replaced while it was
    running. The node now stays dirty in that case, so the next read recomputes it and a reaction
    runs again when the write behind the new value reaches it. An evaluation that fails no longer
    discards a write that arrived in the meantime.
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
- The children of a `ConcurrentMapReduce` lost dependencies if they read memos. While one of them was
  computing a memo, what the others read counted as a source of that memo. The reduction then kept an
  outdated value, and memos could depend on each other in a circle. Every child now has a capture of
  its own, like the children of a `ConcurrentMap`. (Other reads that one computation does in parallel,
  with `Task.WhenAll` or in the branches of a `ConcurrentRace`, can still get mixed up like that.)
- The body of an action can read and write in parallel. Of two reads, one could need the memo that the
  other was computing; both then hung for good, and so did everybody else who read these memos. If a
  reaction had started the action, a write threw as long as another read or write of the body was still
  running.
- A reaction took a source for unchanged if that had been cut short while the reaction was checking it,
  by `Cancel()` or because another map had failed. `Transition.Settled` completed although the
  reaction was still showing the old value. It now faults, unless a memo in between still serves its
  last good value.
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
