# MemoizR Concurrency Architecture

This document is the deep dive into how MemoizR stays correct under concurrency: the
synchronization layers, the cache-state protocol, the lock-free read path, the cross-flow
lost-update guard, and the structured-concurrency fork/join model. It complements the two ADRs,
which record the *decisions*; this document explains the *mechanisms* and proves out the tricky
interleavings with diagrams.

- [ADR 0001 — Use of `volatile` fields](../adr/0001-volatile-field-usage.md)
- [ADR 0002 — Choosing a lock](../adr/0002-choosing-a-lock.md)
- [Performance Notes](performance.md) — the measured cost of these mechanisms and the
  optimizations applied on top of them.
- [Causality Trigger Clock](causality-trigger-clock.md) — the per-node causality stamps
  (issue #39) that piggyback on the evaluation windows described here; they add no new states
  or ordering requirements, only an extra field in the `ValueBox` publication (§7).

All diagrams are [Mermaid](https://mermaid.js.org/) and render on GitHub.

---

## 1. The shape of the system

MemoizR is a concurrent reactive graph with **push-pull** semantics: writes (`Set`) *push*
invalidation down the graph, reads (`Get`) *pull* recomputation up the graph lazily, and
reactions are *pushed* via debounced background updates.

```mermaid
classDiagram
    direction TB
    class SignalHandlR {
        <<abstract>>
        +Sources_upLinks
        +Observers_weakDownLinks
        #mutex_perNodeAsyncLock
        ~stateCell_CacheStateCell
        ~UpdateSourceAndObserverLinks()
        ~MarkObserversDirty()
        ~InvalidateAndPropagate()
        ~CommitCleanOrRenotify()
    }
    class MemoHandlR~T~ {
        <<abstract>>
        -valueBox_volatileTearFreeValue
    }
    class MemoBase~T~ {
        <<abstract>>
        +Get() fast path + locked slow path
        ~UpdateIfNecessary() CacheCheck scan
        ~Update() generation-guarded recompute
        ~ComputeAsync()* the only required hook
    }
    class Signal~T~ {
        +Set(value)
        +Get()
    }
    class EagerRelativeSignal~T~ {
        +Set(fn) relative update
    }
    class MemoizR~T~ {
        +Get() lazy memo
    }
    class ConcurrentMap~T~ {
        +Get() parallel children, list
    }
    class ConcurrentMapReduce~T~ {
        +Get() parallel children, folded
    }
    class ConcurrentRace~T~ {
        +Get() recomputes every Get
    }
    class ReactionBase {
        <<abstract>>
        +Pause()
        +Resume()
        ~Stale() asks for a debounced update
    }
    class Context {
        +ReactionScope per async flow
        ~GetOrCreateScope()
        ~ForceNewScope()
        ~CleanScope()
        ~CheckDependenciesTheSame()
        ~Mark() a write as one step
    }
    class ReactionScope {
        ~CurrentReaction volatile
        ~CurrentGets volatile
        ~CurrentGetsIndex volatile
        ~ContextLock AsyncAsymmetricLock
    }

    SignalHandlR <|-- MemoHandlR
    SignalHandlR <|-- ReactionBase
    MemoHandlR <|-- Signal
    MemoHandlR <|-- EagerRelativeSignal
    MemoHandlR <|-- MemoBase
    MemoBase <|-- MemoizR
    MemoBase <|-- ConcurrentMap
    MemoBase <|-- ConcurrentMapReduce
    MemoHandlR <|-- ConcurrentRace
    SignalHandlR --> Context
    Context --> ReactionScope : one per async flow
```

Graph edges are doubly linked: a node's `Sources` point up at what it reads, and each source's
`Observers` point down (as **weak** references, so dropped nodes are collected and pruned
lazily). Both arrays are only ever **swapped wholesale** — never mutated in place — which is what
makes their lock-free reads safe (§4, discipline 3).

A `MemoFactory` owns one `Context`; factories constructed with the same context key share a
`Context` through a static weak map, so independent factories are isolated by default. A node looks
for its reader in the scope of its *own* context, so it could never tell a computation of another one
about a change. So nobody may take the value of a memo, map, reduction or race that reads such a node out
of the graph (`Context.CheckReader`), unless the read is wrapped in `Untrack` of the reader's factory. The
computation runs to its end all the same, because something can wait for the rest of it, like another
child of a map, and is cached like any other. But its value carries an `InvalidOperationException` with the
stack trace of the read. A computation that reads this value goes on as well, and passes the exception on
with its own. Everybody else gets the exception instead of the value: a `Get` at the top level or in an
action, and a reaction. (Only what is read before the computation is over counts, and in a race before it
has a winner. So for a slow branch, and for work that nobody waits for, this can depend on the timing. And
a read on a flow that does not inherit the `ExecutionContext` slips through.)

If the computation fails after such a read, its reader gets that error, as always. But from then on the
exception takes the place of the last good value until the computation succeeds, because no write of the
other node would make it run again. A computation that gets the error takes the exception over as well,
even if it catches the error and returns a fallback, because that can be up to the other node, too. (A map
or a reduction does not always get the error: if that comes from another one, it can be canceled instead,
§10. Then it keeps its last good value, like after any other error.)

Only a reaction can depend on nodes of another factory: `CreateReaction` names them, so it registers with
them itself. What the body of an `AdvancedReaction` or the action of a `Reaction` reads there is a
snapshot, taken as in an `Untrack` (§2). (On the scope of the reaction, a memo of that factory that it is
computing in parallel would take it for a source of its own.)

---

## 2. Execution model: async flows and scopes

Concurrency in MemoizR is organized around **async flows**, not threads. A flow is the chain of
continuations descending from one logical operation; work hops threads freely across `await`.
Flow identity is carried by `AsyncLocal<double>` keys:

- `Context.GetOrCreateScope()` pins a scope to the current flow if it has none, so a nested `Get` shares
  that of the computation around it.
- `Context.ForceNewScope()` unconditionally mints a fresh scope — used by structured-concurrency
  children that must *not* share their parent's dependency capture (§10), and by every update of a
  reaction. That includes one that a computation resumes: the reaction is no part of that, and can write
  what it could write at the top level. **Only the creator cleans up** (`CleanScope`).
- `Context.ForgetScope()` leaves the flow without one — used by the body of an action, which is no part
  of the evaluation that has started it and can read in parallel.
- `Untrack` leaves the flow of its body without one, too (`Context.LeaveScope`): whatever that reads gets
  a scope of its own, as at the top level, and what the computation reads meanwhile stays tracked. But
  the body is still inside the computation. Until that is over, a scope that a read or a write creates in
  there gets its `ContextLock`, so a `Set` throws if the signal belongs to the same context (§8). That
  also holds in a memo of another context that the body reads, and in the body of an `Untrack` of that:
  a flow remembers the locks of all the scopes that it has left. (`Untrack` changes nothing if a
  computation of another context calls it: that needs its scope for its own reads, and what it reads of
  this context is not tracked anyway, §1.)
- What a computation has started can go on after it, with the key of the scope still on its flow. From
  then on, every read there forgets the scope (`Context.CheckReader`), even if another computation around
  it is still running: of two memos that are computed in parallel, one would take the other for a source.
  So a computation that waits for what an inner one has left behind does not hear of a change to what that
  reads. (A write keeps the scope, and throws while a computation around it is still running there. It can
  go through in an `Untrack`, or in a memo of another context that is read there.) An `async` lambda in
  `CreateReaction` is left behind, too: what it reads after the first `await` that has to wait is no part
  of the reaction. (A `Set` there still throws until the update has ended.)
- Until the computation is over, the reads of such work are like any other parallel reads of it (§9). And
  a memo that it has begun to read by then shares its scope: if the computation is a memo, race or
  reaction and ends first, that memo loses its sources and stays outdated for every reader. A reaction can
  lose some of its own, too. The usual case is an `async` lambda in `CreateReaction` that begins with
  `await memo.Get()`, if the memo has to wait for something. (On the thread pool, the rest of a lambda can
  even go on before the action has returned, if rarely.) Name the memo as a dependency instead, or use
  `CreateAdvancedReaction`, which waits for its body.
- The `Context.ReactionScope` getter is **lock-free**: it resolves the current flow's scope from
  a `ConcurrentDictionary` of weak references (resurrecting a collected scope atomically via a
  `GetOrAdd`/`TryUpdate` loop); a flow with no pinned key gets a throwaway scope per access.
  `Context.Lock` is *not* involved — nothing may assume scope resolution is serialized with
  `CheckDependenciesTheSame`. Because entries are only weakly held, every evaluation keeps its
  scope in a strong local (with `GC.KeepAlive`) for as long as it relies on the scope's — and
  thus its `ContextLock`'s — identity. The key of a flow is the same for all contexts, but each one
  registers its own scope under it.

Each `ReactionScope` carries the flow's **dependency-capture state** (`CurrentReaction`,
`CurrentGets`, `CurrentGetsIndex`) and the flow's **`ContextLock`**. The lock being *per-flow* is
the single most consequential design decision in the codebase (§5, §6):

```mermaid
flowchart LR
    subgraph FlowA["async flow A (scope kA)"]
        A1["Get() / Set()"] --> LA["ContextLock(kA)"]
        LA --> CA["CurrentGets / CurrentReaction (kA)"]
    end
    subgraph FlowB["async flow B (scope kB)"]
        B1["Get() / Set()"] --> LB["ContextLock(kB)"]
        LB --> CB["CurrentGets / CurrentReaction (kB)"]
    end
    subgraph Shared["shared, cross-flow state"]
        S1["node State (CacheStateCell)"]
        S2["node Value (ValueBox)"]
        S3["Sources / Observers arrays"]
    end
    CA -.reads/writes.-> Shared
    CB -.reads/writes.-> Shared
    style Shared fill:#fff3cd,stroke:#cc8b00
```

**Why per-flow, not one big lock?** Structured-concurrency children (`ConcurrentMap*`) fork onto
their own scopes and are awaited by the parent. With a single shared graph lock, the parent would
hold the lock across `await Task.WhenAll(children)` while every child blocks trying to acquire
it — a guaranteed deadlock. The per-flow lock dissolves that cycle, but it deliberately leaves the
highlighted *shared* state unserialized across flows. Everything in §4–§6 exists to make that
shared state correct anyway.

---

## 3. The five synchronization layers

| # | Mechanism | Protects | Held across `await`? | Where |
|---|-----------|----------|----------------------|-------|
| 1 | `System.Threading.Lock` monitors | short synchronous critical sections | no (compiler-enforced) | `Context.Lock` (dependency capture, and a whole write: §5), `SignalHandlR.Lock` (interface array setters), `CacheStateCell.gate`, `OwnedStructuredJob.Lock`, `Signal.Lock`, `ReactionBase.staleLock` |
| 2 | Nito `AsyncLock` (`mutex`, one per node) | "at most one evaluation of *this node* at a time" | yes | every node's `Get`/`IMemoizR.UpdateIfNecessary`; reactions' debounced update and `Resume` |
| 3 | `AsyncAsymmetricLock` (`ContextLock`, one per flow) | graph evaluation *within* a flow; write/read asymmetry | yes | `Set` (exclusive), `Get`/recompute (upgradeable) |
| 4 | `volatile` + immutable `ValueBox` | the lock-free `Get` fast path | n/a (lock-free) | `CacheStateCell.state`, `ReactionScope.CurrentReaction/CurrentGets/CurrentGetsIndex`, `MemoHandlR<T>.valueBox` |
| 5 | **Generation guard** (`CacheStateCell`) + renotify | cross-flow `State` transitions (optimistic concurrency) | n/a (monitor inside) | every cached node: `MemoizR`, `ConcurrentMap`, `ConcurrentMapReduce`, `ReactionBase` |

Layers 1–3 are pessimistic (mutual exclusion); layers 4–5 are the deliberate exceptions: a
lock-free read path (4) and an optimistic commit protocol (5) for the state no single lock covers.

Every shared field must be safe under exactly **one** publication discipline (ADR 0002):

1. **One consistent monitor** — all reads and writes under the same lock (`locksHeld`,
   `CacheStateCell` transitions under `gate`).
2. **`volatile`** — for fields read on paths no single monitor covers (the fast path, and
   `CurrentGets`/`CurrentGetsIndex`, which are used under `Context.Lock`, under the `Lock` of a
   structured job or under none — no common monitor, no happens-before edge without `volatile`).
3. **A coarser happens-before barrier** — the fork/join (`await Task.WhenAll`) for job results;
   whole-array swaps + per-flow serialization for `Sources`/`Observers`.

---

## 4. The cache state machine

```csharp
internal enum CacheState
{
    Evaluating = -1,   // lowest: any invalidation escalates over it
    CacheClean = 0,
    CacheCheck = 1,    // "a parent may have changed; verify before trusting"
    CacheDirty = 2,    // "a parent definitely changed; recompute"
}
```

The numeric ordering is load-bearing: invalidation only ever **escalates** (`newState > state`),
and `Evaluating` being the *minimum* means a `Stale` that lands during a recompute always
escalates past it (and therefore always bumps the generation — §6).

```mermaid
stateDiagram-v2
    direction LR
    [*] --> CacheDirty : constructor (Force)
    CacheClean --> CacheDirty : Stale from direct signal edge (Invalidate, gen++)
    CacheClean --> CacheCheck : Stale via transitive cascade (Invalidate, gen++)
    CacheCheck --> CacheDirty : parent's value changed (diamond down-link, InvalidateFromParent, NO gen++)
    CacheCheck --> Evaluating : recompute needed (BeginEvaluation, NO gen++)
    CacheDirty --> Evaluating : recompute (BeginEvaluation, NO gen++)
    Evaluating --> CacheDirty : Stale mid-recompute (Invalidate, gen++) — or paused (Force, gen++), Execute threw (Fail, gen++)
    Evaluating --> CacheCheck : recompute threw (Fail, gen++) — CacheDirty before the first success or on outdated inputs
    Evaluating --> CacheClean : TryCommitClean — ONLY if generation unchanged and no read replaced
    CacheCheck --> CacheClean : parent-check found no change — TryCommitClean, same condition
    CacheClean --> CacheClean : redundant commit (newer evaluation already committed)
```

The diamond down-link can hit a node in any state, the diagram shows the usual one. What it means
for a node that is Evaluating or already Clean is the subject of §6.5.

Who writes the state, and under what:

| Transition | API | Generation | Caller / lock context |
|---|---|---|---|
| escalate (Stale) | `Invalidate(s)` | **always `gen++`**, even when suppressed | `Set` cascade, renotify; under `Context.Lock` (§5), inside `gate` (and `staleLock` for reactions); straight to `CacheDirty` after a failed run (§6.4) |
| diamond down-link | `InvalidateFromParent(s)` | **no bump** | a parent's `MarkObserversDirty` after recomputing to a changed value, or once nobody gets its last good one any more (§1); the node's own parent scan, after certain faults of a parent (§6.5) |
| begin pull | `BeginPull()` | snapshot returned, no bump | a memo's `UpdateIfNecessary`; observers may settle on the answer from here on (§6.3) |
| begin recompute | `BeginEvaluation()` | snapshot returned, no bump | node's own `Update`, under mutex + ContextLock; starts the record of its reads (§6.5) |
| unconditional set | `Force(s)` | `gen++` | constructor, pause path |
| failed recompute | `Fail(token, s)` | `gen++` | catch paths; `CacheDirty` instead of `s` if the inputs are outdated (§6.5) |
| commit | `TryCommitClean(token)` | commits iff `gen == token`; stays dirty if a parent replaced a value the evaluation read (§6.5) | end of `Update` / `UpdateIfNecessary` |
| commit + recover | `CommitCleanOrRenotify(token)` | on refusal, re-propagates `Stale(CacheCheck)` to observers | final commits of cached nodes |

The current state is exposed through a single `volatile` read so the fast path never takes the
gate; only writers do.

---

## 5. The write path: `Set` and the invalidation cascade

`Signal.Set` takes its flow's `ContextLock` **exclusively** and does the write as **one step** under
`Context.Lock` (`Context.Mark`): it swaps the value (one `ValueBox` allocation — an atomic, tear-free
publish) and pushes a `Stale` cascade through the observer down-links: `CacheDirty` to direct
observers, decaying to `CacheCheck` for everything deeper (deeper nodes only know a parent *might*
have changed). Only then does it start the reactions it has reached.

```mermaid
sequenceDiagram
    autonumber
    participant W as Writer flow
    participant S as Signal s
    participant P as memo p (direct observer)
    participant C as memo c (observes p)
    participant R as reaction r (observes c)

    W->>S: Set(v)
    activate S
    Note over S: ContextLock(writer flow).Exclusive
    rect rgb(225, 245, 225)
        Note over S,R: lock (Context.Lock) — no captured read, no other write gets in between
        S->>S: Value = new ValueBox(v)  (volatile publish)
        S->>P: Stale(CacheDirty)
        activate P
        Note over P: Invalidate: gen++, state↑Dirty
        P->>C: Stale(CacheCheck)
        activate C
        Note over C: Invalidate: gen++, state↑Check
        C->>R: Stale(CacheCheck)
        activate R
        Note over R: Invalidate (gen++), ask for an update<br/>unless one is waiting already
        deactivate R
        deactivate C
        deactivate P
    end
    S--)R: RunDebouncedUpdateAsync
    deactivate S
    Note over P,C: cascade STOPS at any node whose observers were<br/>already told since its value was last asked for —<br/>but the generation is bumped regardless (§6.3)
```

Three properties matter later:

- **One step**: dependencies are captured under `Context.Lock` as well. So a tracked read of a signal or
  a clean memo either gets the old value and its reader is marked afterwards, or it gets the new one in
  a graph that has been marked already. A second write waits, so where its cascade stops, everybody
  further down does know, and whoever has awaited a `Set` reads its value. And a graph that is rewired
  meanwhile cannot lead the write past anybody, because a computation gets its new links (§6.4) before
  it gives up an old one. No user code runs under this lock. `Equals`, the function of a relative
  `Set` and the comparison of a memo come before it. After it, and after the lock of the signal, come
  the timers and the updates of the reactions and their registration with a transition, which can
  complete `Settled`.
- **Early termination**: if a node is already at least as dirty *and* its observers were notified
  since somebody last asked for its value (and since a run last failed), propagation stops there.
  This is the termination guarantee (no exponential re-walks of diamond-heavy DAGs) — and it is
  exactly what creates the suppressed-notification window that §6.3 closes. Why the first condition
  alone is not enough is part 3 of the same section. A write inside a transition
  ([ADR 0007](../adr/0007-transitions-pending-and-optimistic-state.md)) must reach every reaction, so
  it does not stop there. It passes every node it reaches for the first time (`Cascade.HasToPass`), and
  once more only if `Dirty` comes after `Check` or if a run has failed in between (§6.3).
- **Reactions are push targets**: their `Stale` asks for a debounced update, unless one is still
  waiting for its turn (§11); the state cell decides later whether the update actually needs to
  execute.

Two things are not part of that step. An evaluation that is under way when a write comes can have read
some of its sources before it and read the others afterwards. It has been marked, so its commit is
refused (§6.2) and it runs again. But the `Get` that ran it returns what it came to, and a reaction
shows it until the next run. And a plain `Get`, outside of a computation, takes no lock (§7): while a
write is marking the graph, a memo can still return its old value right after the signal has returned
the new one. That cannot happen in a memo that reads both, but it can if `CreateReaction` gets both as
dependencies. It reads them without a lock, too (`ReactionBuilder.EvaluateOnOwnScopeAsync`), but only
after the reaction has registered with them, so it runs again.

The step has a price: while a write is marking the graph, no other write of the context gets on, and no
computation that reads. And the lock is not fair. If a flow writes in a loop to a signal that hundreds of
memos read, the others hardly get it, unless the loop pauses for about as long as the marking takes.

Regression tests: `AtomicWriteTests`.

---

## 6. The heart: cross-flow correctness of `State`

### 6.1 Why a lock can't do it

A node's `State` is written by `Set` cascades on writer flows and by recomputes on reader flows.
The `ContextLock` is per-flow (§2), so **no lock orders these writers**. The naive protocol loses
updates:

```mermaid
sequenceDiagram
    autonumber
    participant G as Reader flow (Get → recompute m)
    participant M as memo m (shared state)
    participant W as Writer flow (Set s)

    G->>M: state = Evaluating
    G->>G: reads s == 1, computes fn(1)…
    W->>M: Stale: state = CacheDirty  (s is now 2!)
    Note over W: cascade done — m is marked dirty
    G->>M: state = CacheClean   ⟵ CLOBBERS the Dirty
    Note over M: ☠ m is Clean, caching fn(1) while s == 2.<br/>The next Set's cascade early-terminates at the<br/>already-notified path → m may stay stale forever.
```

This is a textbook lost update. It was reproduced deterministically
(`Memo_StaleDuringRecompute_IsNotClobbered`) and on ARM CI before the guard existed.

### 6.2 The generation guard (optimistic concurrency)

`CacheStateCell` resolves it with a monotonic **generation** — optimistic concurrency control on
the state transition, all under a tiny monitor (`gate`) that is never held across `await`:

- every **invalidation** bumps the generation;
- every **evaluation** snapshots the generation when it starts (`BeginPull`, or `Generation` for a
  reaction, for the parent-check phase, `BeginEvaluation` for the recompute itself);
- the final **commit** succeeds only if the generation is untouched (`TryCommitClean(token)`).

```mermaid
sequenceDiagram
    autonumber
    participant G as Reader flow
    participant M as memo m (CacheStateCell)
    participant W as Writer flow

    G->>M: token = BeginEvaluation()   (state=Evaluating, gen=G0)
    G->>G: reads s == 1, computes fn(1)…
    W->>M: Invalidate(Dirty)  → gen=G1, state=Dirty
    G->>M: TryCommitClean(G0) → REFUSED (G1 ≠ G0)
    Note over M: m stays Dirty — the next Get recomputes with s == 2.<br/>For a reaction, the Stale that bumped the generation<br/>also (re)scheduled the debounced update.
```

The fast path never takes the gate — it reads the `volatile` state — so reads stay lock-free;
only transitions pay the (uncontended, non-awaiting) monitor.

### 6.3 The suppressed-Stale hole and the three-part fix

The subtle failure mode: the cascade's early termination (§5) means a `Stale` that does **not**
escalate a node's state also used to leave **no generation trace**. A node parked in its
`CacheCheck` parent-scan could then commit Clean over a pending dirty parent — and because later
cascades *also* terminate at the already-dirty parent, **nothing would ever re-dirty it**:

```mermaid
sequenceDiagram
    autonumber
    participant G as Reader flow (Get c)
    participant C as memo c
    participant P as memo p (= s / 2)
    participant W as Writer flow

    Note over C: c is CacheCheck (from the first Set's cascade)
    G->>C: token = Generation (G0), then scan parents
    G->>P: p.UpdateIfNecessary() — recomputes, value UNCHANGED (s/2)
    Note over P: no value change → no diamond down-link to c
    W->>P: second Set's cascade: p.Invalidate(Dirty) → escalates, propagates…
    W->>C: c.Stale(CacheCheck) — c already CacheCheck → SUPPRESSED
    rect rgb(255, 230, 230)
        Note over C: pre-fix: suppressed ⇒ NO gen bump.<br/>c commits Clean(G0) ✓ over p's pending Dirty.<br/>a third Set's cascade stops at p (already Dirty) — c is stale FOREVER.
    end
    rect rgb(225, 245, 225)
        Note over C: post-fix part 1: Invalidate bumps gen even when suppressed →<br/>c's commit is refused — c stays CacheCheck and rechecks next Get.
    end
```

Regression test: `Memo_SuppressedStaleDuringParentCheck_IsNotClobbered` (uses `p = s/2` so
adjacent writes keep `p`'s value identical — the diamond down-link cannot mask the miss).

**Part 2 — renotify on refused commit.** Bumping the suppressed node protects *that node*, but
its **observers** may have committed Clean against its pre-invalidation value inside the same
window (their own cascade notification was suppressed one level up). So when a *final* commit is
refused, `CommitCleanOrRenotify` re-propagates `Stale(CacheCheck)` to observers — a reaction
then asks for another update, unless one is waiting already (§11):

```mermaid
flowchart TD
    A["TryCommitClean(token)"] -->|gen == token| B["state = CacheClean ✓"]
    A -->|gen ≠ token| C{"state already CacheClean?"}
    C -->|yes| D["a newer evaluation committed —<br/>observers are consistent, done"]
    C -->|no| E["re-propagate Stale(CacheCheck)<br/>to all observers"]
    E --> F["observer memos: gen++, recheck on next Get<br/>observer reactions: ask for an update<br/>unless one is waiting"]
    style E fill:#e1f5e1,stroke:#2e7d32
```

This only runs on actual commit failures (a race already happened), so it adds nothing to the
uncontended path, and it terminates: re-propagation recurses only through nodes whose observers
have not been told since their last pull, and telling them is what ends that.

**Part 3 — stop only where the observers were told.** Early termination used to look at the node's
own state: already this dirty, so its observers must know. Two paths break that inference:

- A parent recomputed for somebody *else* marks the node dirty silently (§6.5). A map, reduce or race
  gets such marks without any concurrency, because it stays subscribed to sources it no longer reads.
- A pull can end without a commit. Below a faulted parent a node serves its last good value and
  stays `CacheCheck`, and a caller can catch the exception and use a fallback. The observer that
  asked commits Clean, the node it asked stays dirty. This needs no concurrency: a single fault
  froze everything two levels below it.

Either way the observers were Clean, and since every later cascade stopped at the same node, they
stayed on the old value for good. The cell therefore keeps the fact itself (`notifiedInRound`): set
by the invalidation that propagates, cleared as soon as observers can settle on an answer
(`BeginPull` and the Clean commit).

An observer can also settle without an answer. A run that fails has not asked the sources it did not
get to, and whoever depends on it serves the last good value or a fallback until the next write. If
that write came through one of those sources, it would stop there, for good again. So a run that
fails starts a new *round* (`Context.NotificationRound`), in which every node tells its observers
once more. The run after a failed one does so as it begins, because it is likely to fail as well and
a write can arrive while it is still waiting. The round belongs to the context, because the sources
that were not asked can be any number of levels up, and a race does not even know its sources. The
price is that the first cascade of every round goes all the way.

One case is left: during the *first* failed run, a write can come through a source that this run has
not asked and that has told it about an earlier write already. It counts as a write before that run,
so the last good value stays until the next one.

Regression tests: `LostInvalidationTests`.

### 6.4 Subscription happens at capture time

Everything above presumes the invalidation cascade can *reach* a node — which requires the node
to be in its sources' observer lists. That wiring therefore happens **eagerly, at capture time**
(`CheckDependenciesTheSame`, the moment a new source is first read), not after the evaluation
completes. With deferred wiring there was a **first-evaluation subscription window**: a `Set`
landing between the read and the wiring saw no observer, notified nobody, and the node committed
a value computed from the pre-`Set` read with its generation never bumped — cached stale until
some later unrelated write. With capture-time subscription, that `Set` reaches the half-built
node mid-evaluation, escalates it past `Evaluating` (bumping the generation), and the commit is
refused — the standard recovery. The deferred `UpdateSourceAndObserverLinks` keeps its
merge/removal job, re-adding only links that its own pruning removed (add-if-absent).
Pinned by `Memo_FirstEvaluation_SetDuringSubscriptionWindow_IsNotLost`.

A memo whose run **fails** keeps these links (`MemoBase.failedReads`). The next write to one of them
can be the one it succeeds with, and an observer that settled on a fallback hears of that write only
through the memo. (It used to forget everything it had read for the first time, so whatever depended
on a memo that failed on its very first run never heard of it again.) It is only a subscription,
though: `Sources` stay those of the last good value, so whoever reads that value neither waits for
the source that failed nor runs it again. What only earlier failed runs have read goes when a failed
run reads something new, so a memo that keeps failing on nodes of its own does not collect them. The
next success drops the rest.

Two gaps remain. If the run that reads something new fails before it gets to a source that only an
earlier failed run had read, a write to that source goes unnoticed. And a memo whose very first run
fails or is canceled before it has read anything is subscribed to nothing, so only a `Get` can bring
it back.

After a failed run, a parent scan cannot tell any more whether the memo is up to date. It finds what
has changed since that run, but the value is from the one before, and it does not look at the links
above at all. So every invalidation makes such a memo `CacheDirty`, and the next `Get` runs the
computation again. (A memo that had failed on a new value of its source, because of a timeout, say,
used to miss that value for good if the next write left the source as it was.)

### 6.5 The diamond rule: absorption without a bump

One invalidation source deliberately does **not** bump the generation: the **diamond down-link**.
When a parent recomputes to a changed value, it marks its observers `CacheDirty` through the
`IMemoizR.State` setter → `InvalidateFromParent`:

```mermaid
flowchart LR
    S((s)) --> A["memo a"]
    S --> B["memo b"]
    A --> C["memo c = a + b"]
    B --> C
```

During `c`'s *own* evaluation, `c` reads `a`; if that read recomputes `a` (same flow!) and `a`'s
value changed, `a` marks `c` dirty mid-evaluation. That mark is **not** a concurrent
invalidation — `c` is literally consuming the new value right now. Bumping would force a
pointless second recompute of `c` on every diamond. So `InvalidateFromParent` escalates the state
but leaves the generation alone, and `c`'s commit (which transitions the absorbed `Dirty` back to
`Clean`) succeeds.

Absorbing the mark is only right if the evaluation has the value it announces. The parent can just
as well be recomputed by *another* flow. With a write behind it that does no harm: the write has
marked `c`, too, before anybody could work with the new value (§5), and that has bumped `c`'s
generation. But a parent also gets a new value when it recovers from a fault, or when it reads a race
again. If `c` had read the old value by then, absorbing would make it keep an outdated result for good.

The generation cannot tell the two apart, because the mark leaves it alone. The reads can: a node
publishes with its value how often it has changed under observers (`ValueChanges`), every read of a
memo during an evaluation records that count, and a commit over a mark leaves the node `Dirty` if one
of them has moved since. (It compares counts, not values, so a source that goes there and back in the
meantime costs one more run.) An evaluation that *fails* follows the same rule (`Fail`): it falls back
to the last good value only if its inputs were current. The record ends with the evaluation.

A fault that the computation catches is an input, too. The fallback is outdated by whatever the
source publishes next, even by the value it had before the fault, which counts as no change and marks
nobody. So the evaluation also records which source it got a fault from and how many values that one
has published by then (`RecordFault`), and this record outlives the commit: the parent scan consults
it as well. Only the node that got the fault is affected. To every other observer an equal value
remains no change. The first value a node ever publishes marks its observers in any case, `default(T)`
included: whoever has settled before it did so on a fault. The same goes for a value that a node of another
factory is behind (§1) if that did not hold for the last one, and the other way round.

A commit on outdated inputs still counts, so whoever waits for the evaluation is released, and it is
not treated like a refused one (§6.3) because there is nothing to announce: a write would have changed
the generation. No cascade follows, either. A memo that got the mark recomputes on its next `Get`, a
reaction leaves it at what it acted on, and whoever is further down hears of it once that memo is
read, or with the next write.

The values of two kinds of source are not recorded: signals, whose `Set` reaches every direct
observer with a bump, and races, which pass every invalidation on as `CacheDirty`, so that no parent
scan can resolve it away. As long as nothing is written, one result of a race is as good as another,
and a memo may keep the one it has. That is also why a race marks its observers only when a parent
scan finds that it brings something else than the last time, and not when it is read: the memos over a
race would outdate each other in turn, and one that reads two of them would never be cached. A fault
is no result, though, so the first run that succeeds after one marks them in any case.

Regression tests: `LostInvalidationTests`, and `ReplacedReadTests` for the other direction (a node
that is up to date is cached).

---

## 7. The read path: lock-free fast path and its memory model

```mermaid
flowchart TD
    G["Get()"] --> U{"State == CacheClean<br/>(volatile acquire)<br/>AND flow has NO pinned scope?"}
    U -->|yes| V0["return valueBox.Value —<br/>an unpinned flow's scope would be<br/>freshly minted with CurrentReaction == null,<br/>so: two volatile reads, no scope,<br/>no lock, zero allocation"]
    U -->|no| P["GetOrCreateScope()<br/>(lock-free dictionary resolve,<br/>mint + register only if unpinned)"]
    P --> F{"State == CacheClean<br/>(volatile acquire)<br/>AND CurrentReaction == null<br/>(volatile acquire)?"}
    F -->|yes| V["return valueBox.Value<br/>(volatile read of the box ref;<br/>readonly field — never torn)"]
    F -->|no| L["mutex.LockAsync()<br/>ContextLock.UpgradeableLockAsync()"]
    style V0 fill:#e1f5e1,stroke:#2e7d32
    L --> T["CheckDependenciesTheSame (dependency capture)"]
    T --> R{"State == CacheClean now?<br/>(someone else evaluated while we waited)"}
    R -->|yes| V2["return Value"]
    R -->|no| UP["UpdateIfNecessary():<br/>CacheCheck → scan parents<br/>CacheDirty → recompute (§6)"]
    UP --> V3["return Value"]
    style V fill:#e1f5e1,stroke:#2e7d32
```

The fast path reads three things with **no lock held** while writers run under locks elsewhere.
Its correctness is a release/acquire argument plus safe publication:

```mermaid
sequenceDiagram
    participant WR as Writer (Update, under locks)
    participant MEM as shared memory
    participant RD as Reader (fast path, lock-free)

    WR->>MEM: ① valueBox = new ValueBox(v)        — volatile store (RELEASE)
    WR->>MEM: ② state = CacheClean                — volatile store inside gate (RELEASE)
    Note over MEM: program order: ① happens-before ②
    RD->>MEM: ③ read state == CacheClean          — volatile load (ACQUIRE)
    RD->>MEM: ④ read valueBox (then its readonly field)
    Note over RD: ③ acquire forbids ④ from moving before it —<br/>observing ② guarantees seeing ① (or newer).<br/>⇒ a reader that sees Clean sees the box of<br/>that-or-a-newer clean generation: a linearizable snapshot.
```

- **No tearing for any `T`:** a generic `T` can be neither `volatile` nor `Volatile.Read` (the
  generic overload is class-constrained), and a wide struct could be read half-written. The
  `ValueBox` is an immutable class behind a `volatile` reference: writers swap fully-constructed
  boxes; readers dereference once. What has to match the value (its causality evidence, the change
  count of §6.5) travels in the same box. (Regression:
  `Memo_ConcurrentFastPathReads_NeverTearWideStruct`, a 16-byte struct whose halves must match.)
- **Point-in-time, not stale:** a writer may dirty the memo immediately *after* the read — that
  read simply linearizes before the write, which is correct. A caller that needs its own prior
  `Set` observed already has a program-order/`await` edge to it, which makes the dirty state
  visible and routes the read onto the locked path. (That takes a write that is one step, §5: `Set`
  returns only once everybody is marked, by this write or by the one before.)
- The cost is one small allocation per `Value` **write** (including `Signal.Set` — an accepted
  trade-off recorded in ADR 0001), and zero allocation on reads.

---

## 8. `AsyncAsymmetricLock`: the per-flow graph lock

The `ContextLock` is a custom async lock with two modes and *flow-scoped reentrancy*. Scope
identity is an `AsyncLocal<double>` key minted on first acquisition, so reentrancy follows the
async flow — not the thread (work hops threads across `await`).

| held \ requested | exclusive, same scope | exclusive, other scope | upgradeable, same scope | upgradeable, other scope |
|---|---|---|---|---|
| **nothing** | grant | grant | grant | grant |
| **exclusive** | ❌ throw ("recursive exclusive") | queue | ✅ grant (nested) | queue |
| **upgradeable** | ❌ throw ("exclusive in the scope of an upgradeable") | queue | ✅ grant (recursive) | queue |

The two ❌ cells are deliberate **deadlock-to-exception conversions**: an exclusive acquire that
would wait for a lock its own flow already holds can never be granted, so it throws immediately
instead of hanging. (This is why a reaction body must not call `Signal.Set` on its own flow.)

```mermaid
flowchart TD
    REQ["RequestExclusiveLockAsync(scope)"] --> C1{"same scope AND<br/>upgradeable held?"}
    C1 -->|yes| X1["throw: recursive exclusive<br/>in upgradeable scope"]
    C1 -->|no| C2{"same scope AND<br/>exclusive held?"}
    C2 -->|yes| X2["throw: recursive exclusive"]
    C2 -->|no| C3{"lock free AND no waiting/held<br/>upgradeables?"}
    C3 -->|yes| OK["grant: locksHeld++, LockScope = scope"]
    C3 -->|no| Q["enqueue waiter (TCS carries its scope)"]
    style X1 fill:#ffe1e1,stroke:#c62828
    style X2 fill:#ffe1e1,stroke:#c62828
    style OK fill:#e1f5e1,stroke:#2e7d32
```

Internals worth knowing:

- All bookkeeping (`locksHeld`, `upgradedLocksHeld`, `lockScope`, both waiter queues) is guarded
  by one monitor (`lock (Lock)`); the *waiting* happens on dequeued `TaskCompletionSource`s
  **after** the monitor is released — the lock never blocks a thread.
- `locksHeld` counts exclusive holds only; upgradeable holds live in `upgradedLocksHeld` (the
  counter never goes negative).
- **Handoff** (`ReleaseWaiters`): when the lock fully drains, the next waiter is granted —
  upgradeable waiters preferred — by completing its TCS and stamping `LockScope` with *the
  waiter's own scope*. Critically, the releaser must **not** touch the `AsyncLocal` (it runs on
  the releasing flow; `AsyncLocal` mutations never reach the suspended waiter), or it would
  corrupt its own flow's scope — a real historical bug, pinned by
  `ReleasingFlow_DoesNotCorruptScope_WhenHandingOffToWaiter`.

Note what this lock does **not** do: two operations on *different* flows lock *different*
scopes' locks and are not ordered by it at all. Cross-flow correctness is layers 4–5 (§6, §7) —
the ContextLock's job is intra-flow serialization plus the write/read asymmetry within a flow.

---

## 9. Lock ordering and deadlock freedom

Every path acquires locks in the same global order:

```mermaid
flowchart LR
    NM["node mutex<br/>(child node first)"] --> CL["ContextLock<br/>(own flow; reentrant)"]
    CL --> PM["parent node mutex<br/>(via source.UpdateIfNecessary)"]
    PM --> CL2["ContextLock<br/>(same flow — reentrant grant)"]
    CL2 --> SL["Signal.Lock<br/>(Set only)"]
    SL --> CTX["Context.Lock"]
    CTX --> ST["staleLock"]
    ST --> GATE["CacheStateCell.gate"]
    CTX --> LEAF["SignalHandlR.Lock /<br/>PendingPublisher.gate"]
```

- **Mutex order is child → parent**, following `Sources` up-links, and *nothing* acquires a mutex
  while propagating *down*: `Stale` cascades and `MarkObserversDirty` touch only monitors. So no mutex
  cycle exists as long as what the computations wait for is a DAG. That is more than the up-links in use:
  a memo that takes an untracked snapshot of itself or of something that reads it hangs, and so does one
  that resumes a reaction which reads it, or that reads itself through a node of another context which has
  to be computed. And there are two gaps even without that. Both end in a deadlock, and whoever reads one
  of these nodes later hangs as well:
  - *A dependency changes direction.* If `a` reads `b` or `b` reads `a`, depending on a signal, one flow
    can still be evaluating `b` on the old value of the signal, while another evaluates `a` on the new
    one. Each waits for the mutex of the other.
  - *A computation reads in parallel* (`Task.WhenAll`, the branches of a `ConcurrentRace`, work that it
    does not wait for). These reads share one capture (§10), so a memo that one of them is computing can
    take what another reads for its own source. That can leave a cycle of up-links that is not in the
    user's graph, and a later parent scan along it waits for a mutex that its own flow holds.
- **ContextLock acquisitions within one flow are reentrant** and therefore never self-block;
  cross-flow acquisitions target different lock instances entirely.
- **Monitors never wrap an `await`** (the compiler rejects `await` under `lock`), so they
  cannot participate in any cross-task cycle.
- **Whoever holds a `Context.Lock` takes no second one.** A write can reach a reaction of another
  context (§1). If that needed the lock of the reaction's context, two such writes could wait for each
  other. The reaction enters its evaluation scope when its update starts, which is after the write.
- The reaction mutex (§11) is acquired *before* the ContextLock, the same order as `Get`.

---

## 10. Structured concurrency: fork/join jobs

`ConcurrentMap` / `ConcurrentMapReduce` evaluate N child functions in parallel under a
**fork/join** discipline with resource scoping and cancel-on-failure:

```mermaid
sequenceDiagram
    autonumber
    participant U as Update (parent flow, holds mutex + ContextLock)
    participant J as StructuredJob
    participant C1 as child task 1
    participant C2 as child task 2

    U->>J: Run(token)
    J->>J: build one COLD task per fn (captures EC at creation)
    J->>C1: Start (thread pool)
    J->>C2: Start (thread pool)
    par children run in parallel
        C1->>C1: fn1 … reads signals → CheckDependenciesTheSame (Context.Lock)
        C1->>J: AccumulateSourcesAndObservers (job Lock)
        C2->>C2: fn2 … (throws? → cancellationTokenSource.Cancel(): siblings cancel)
        C2->>J: AccumulateSourcesAndObservers (job Lock)
    end
    J->>U: await Task.WhenAll  ⟵ THE JOIN BARRIER
    Note over U,J: after the join, results and allSources are read lock-free —<br/>task completion is the happens-before edge (discipline 3)
    U->>U: HandleSubscriptions: Sources = allSources.Distinct()
    U->>U: dispose resource group (finally)
```

Every child runs on a scope of its own (`ForceNewScope()`), so each has a capture of its own. On a
shared one, a memo that one child is computing would take what the others read meanwhile for its own
sources (`ConcurrentMapReduce_KeepsWhatAChildReads_WhileAnotherOneComputesAMemo`). The two jobs differ
in the lock:

| | `StructuredResultsJob` (ConcurrentMap) | `StructuredReduceJob` (ConcurrentMapReduce) |
|---|---|---|
| `ContextLock` of a child | its own | **that of the parent flow** |
| result | `ConcurrentDictionary.TryAdd` (index-keyed, order preserved) | folded under the job `Lock` |
| consequence | children's `ContextLock` acquisitions are independent | children acquire the *parent's* ContextLock **reentrantly and concurrently** — the lock serializes nothing between them, but a `Set` in a child throws (§8), if the signal belongs to the same context |

What a child has started but not awaited stays on the scope of that child. So until the run is over,
everything it reads still subscribes the map or the reduction, which costs needless runs. And only the
registry still holds that scope, weakly: in a reduction, a garbage collection then ends the guard against
a `Set`.

The exception/cancellation rule: any child fault cancels the
whole resource group, the join is still awaited, and the faults are rethrown **aggregated**
(`AggregateException`), never half-observed. The group has the token of the context, so the fault also
reaches whatever else is being computed there: another map or reduction ends with a
`TaskCanceledException` if one of its functions has not started yet or looks at the token. Like after any
other error, it then serves its last good value until the next write.

`ConcurrentRace` opts out of the commit protocol: it recomputes on every `Get`, so a clobbered
`Clean` can never produce a stale read — the simplest possible exemption from §6. All it keeps is
whether its observers were told (§6.3, part 3).

---

## 11. Reactions: the push pipeline

Reactions are leaf observers that *execute side effects*. Their pipeline decouples invalidation
from execution with a debounce, and serializes execution per node:

```mermaid
sequenceDiagram
    autonumber
    participant W as Set (writer flow)
    participant R as ReactionBase
    participant D as debounced task (inherits writer's flow)
    participant SC as Executor (optional — e.g. a UI SynchronizationContext)

    W->>R: Stale(CacheDirty)
    activate R
    Note over R: lock(staleLock): Invalidate (gen++),<br/>ask for an update unless one is waiting
    deactivate R
    W--)D: once the graph is marked (§5):<br/>fire-and-forget RunDebouncedUpdateAsync(debounce)
    Note over D: Task.Delay(debounce, TimeProvider, disposal)
    D->>D: ForceNewScope (its own, never that of the writer)
    D->>D: mutex.LockAsync  ⟵ serializes vs Resume() and<br/>other in-flight debounced updates of THIS reaction
    D->>D: ContextLock.Upgradeable (own flow)
    Note over D: its turn: every Stale until here<br/>relies on this update
    D->>D: UpdateIfNecessary: Clean? → no-op (coalesced)
    alt executor supplied (AddExecutor / AddSynchronizationContext)
        D->>SC: Enqueue(Execute)
        SC->>SC: Execute (user code on the executor)
        SC-->>D: TCS completed (RunContinuationsAsynchronously —<br/>bookkeeping does NOT run inline in the executor's slot)
    else none
        D->>D: Execute inline
    end
    D->>D: rewire links, TryCommitClean(token)
```

Design points, each pinned by a test:

- **Coalescing**: the first `Set` opens the debounce window, and the ones inside it rely on the update
  that is waiting already; exactly one Execute runs with the final value
  (`DebounceCoalescesRapidUpdates`), in the `ExecutionContext` of the first one. They do not extend the
  window, or a steady stream of writes would
  put the reaction off for good
  (`Reaction_DuringASeriesOfWrites_RunsOnceTheDebounceOfTheFirstOneIsOver`). An update that has to
  wait for an earlier run stands for everything that is written meanwhile, so there is never more than
  one behind it (`Reaction_DuringALongRun_IsScheduledOnlyOnceMore`).
- **Injectable clock**: the debounce delay runs on a `TimeProvider` — registered factory-wide
  via `AddTimeProvider` or per builder, defaulting to `TimeProvider.System` — so tests drive
  the window with a `FakeTimeProvider` instead of racing wall-clock time. The eager initial
  run's zero delay completes without the clock advancing on any provider
  (`Reaction_FactoryFakeTimeProvider_DebounceElapsesOnlyWhenAdvanced`). An update that gets no timer
  does without the debounce (`Reaction_WhoseTimerFails_ShowsTheWritesAnyway`).
- **Per-node mutex**: two debounced updates run on scopes of their own, so their ContextLocks order
  nothing between them, and the generation guard protects only the `State` commit — not the
  ordering of `Execute`'s side effects. The node mutex is what prevents a stale in-flight
  `Execute` from applying its effects after a newer one finished
  (`Reaction_ExecutionsNeverOverlap_UnderConcurrentSets`).
- **Pause/Resume**: `isPaused` is a `volatile bool` checked twice in `Update` (before and after
  `BeginEvaluation`, because it can flip between them); a paused update parks the state at
  `Dirty`. `Resume` runs the pending update inline under mutex + ContextLock, on a scope of its own: a
  computation that calls it keeps its scope
  (`Reaction_ResumeInsideActiveEvaluation_DoesNotDestroyEnclosingScope`), and what it reads meanwhile does
  not get mixed up with what the reaction reads (`Memo_ReadingWhileItResumesAReaction_KeepsItsSource`).
- **Executor marshalling**: `Execute` is enqueued to the supplied `IExecutor` (a UI
  `SynchronizationContext` wrapped by `AddSynchronizationContext`, a `DedicatedThreadExecutor`,
  or a custom seat — the SE-0392 analog, [ADR 0005](../adr/0005-custom-executors.md)); its
  completion TCS uses `RunContinuationsAsynchronously` so commit/cleanup never runs inside the
  executor's slot, and the callback completes the TCS **exactly once** — a `SetResult` after
  `SetException` would escape the `async void` and crash the process
  (`Reaction_ActionThrowsUnderSynchronizationContext_FaultsResumeWithoutCrashingContext`).
- **Error semantics**: a throwing `Execute` re-marks the reaction `Dirty` (`Fail`) and the
  exception propagates to `Resume` callers / is swallowed by the fire-and-forget debounce; the
  next `Set` retriggers normally.

---

## 12. Invariants, at a glance

| # | Invariant | Enforced by | Guarded by (tests) |
|---|---|---|---|
| I1 | At most one evaluation of a node at a time | node `mutex` | overlap gauge, lock stress |
| I2 | A committed `Clean` reflects every invalidation that preceded it, a parent's silent mark included (after a failed recompute: the last good value) | generation snapshot/commit (§6.2), recorded reads (§6.5) | `Memo_StaleDuringRecompute…`, `LostInvalidationTests`, `RandomGraphTests`, Coyote |
| I3 | A suppressed `Stale` still blocks racing commits | unconditional `gen++` (§6.3) | `Memo_SuppressedStaleDuringParentCheck…` |
| I4 | Neither a refused commit nor a stopped cascade can strand a descendant Clean-but-stale | renotify, `notifiedInRound` (§6.3) | chain stress, `LostInvalidationTests`, Coyote |
| I5 | Same-flow diamond marks don't force redundant recomputes | `InvalidateFromParent`, no bump (§6.5) | `TestDiamondInvocations` |
| I6 | Fast-path reads are linearizable snapshots, never torn | volatile + `ValueBox` release/acquire (§7) | wide-struct + monotonicity stress |
| I7 | A flow never deadlocks on its own ContextLock | flow-scoped reentrancy; impossible waits throw (§8) | recursion tests |
| I8 | Lock handoff never corrupts the releasing flow's scope | `ReleaseWaiters` leaves `AsyncLocal` alone (§8) | `ReleasingFlow_DoesNotCorruptScope…` |
| I9 | No lock-order cycles, except for the ones in §9 | child→parent mutexes, down-paths take monitors only and never two `Context.Lock`s, monitors never await (§9) | Coyote, suite under load, `Reactions_OnEachOthersFactory…` |
| I10 | Join is the barrier: post-`WhenAll` reads need no locks | fork/join (§10) | structured suite |
| I11 | Scopes are cleaned up only by their creator | `CleanScope` only after `ForceNewScope` (§2) | `Reaction_ResumeInsideActiveEvaluation…` |
| I12 | Reaction side effects are ordered per node | reaction mutex (§11) | `Reaction_ExecutionsNeverOverlap…` |
| I13 | Without further writes the graph comes to rest | a replaced read keeps a node dirty but schedules nothing (§6.5) | `ReplacedReadTests` |
| I14 | No captured read, no other write and no reaction it starts meets a write halfway | `Context.Mark` (§5) | `AtomicWriteTests` |

## 13. The user boundary: Sendable values and dynamic isolation checks

Everything above makes MemoizR's *own* state race-free — but the graph also shares **user
values** across flows: `Value` hands the same `T` reference to every consumer, including
lock-free fast-path readers, while any flow may be mutating the object behind it. That gap (and
the runtime checks that close it, modeled on Swift's `Sendable` + `preconditionIsolated`) is
recorded in [ADR 0003](../adr/0003-sendable-checking-and-isolation-assertions.md):

- `SendableChecker` structurally verifies that a type is deeply immutable or internally
  synchronized; `[Sendable]` is the trusted opt-in for types it cannot prove.
- `MemoFactoryOptions.StrictSendableChecks` enforces the check when value-bearing nodes are
  created (signals, memos, the concurrent nodes — including `ConcurrentRace`'s resolver result,
  which is handed to every racing child in parallel).
- `AsyncAsymmetricLock.IsHeldByCurrentFlow` + `Context.AssertEvaluationIsolated()` let code
  assert "I am inside a serialized graph evaluation"; a DEBUG-only assert in
  `UpdateSourceAndObserverLinks` mechanically pins its documented "only inside a
  ContextLock-serialized evaluation" contract on every recompute of every Debug test run.

These are boundary checks, not new synchronization: they change nothing in layers 1–5. The same
discipline is enforced at build time by the bundled `MemoizR.Analyzers` rules — MZR001
(non-Sendable creation type), MZR002 (computation writes captured/shared state), MZR003 (`Set`
inside a computation) — see [ADR 0004](../adr/0004-compile-time-data-race-diagnostics.md).

An experimental **actor engine** (`CreateActorSignal`/`CreateActorMemoizR`,
[ADR 0006](../adr/0006-actor-engine-prototype.md)) replaces layers 1–3 wholesale for its nodes:
all bookkeeping runs as synchronous turns of a per-context `GraphActor`, leaving only the
generation guard (§6, inherent to lazy memoization) and the two-volatile-field fast path (§7).
Its read-evidence commit guard does the job of §6.5's recorded reads, but it compares generations
instead of value changes.

## 14. How this is verified

Four complementary techniques, because no single one can prove a memory model:

1. **Deterministic interleaving tests** — `TaskCompletionSource` gates (created with
   `RunContinuationsAsynchronously`) park an evaluation at the exact instruction where a race
   matters, inject the conflicting operation, then resume. These reproduce I2 and I3 *exactly*,
   and each was verified to fail with its fix reverted.
2. **Stress tests** — fast-path reader storms (tearing, monotonicity), multi-level chain
   convergence under concurrent Sets/Gets, 100-acquirer lock storms with leak/drain assertions.
   Probabilistic, but they sweep interleavings no one thought to gate. Convergence is always
   asserted by *polling* (`TestHelpers.WaitForConvergenceAsync`); fixed delays are reserved for
   negative assertions ("nothing further may happen"), which cannot be polled.
3. **Random graphs** — `RandomGraphTests` plays small random graphs for ten seconds: one writer per
   signal, several readers, reactions, transitions, nodes that fail. Whenever a graph is at rest, every
   node must have the value of a computation from scratch. A failure names the seed that brings the same
   graph and the same operations again.
4. **Coyote systematic testing** — CI rewrites the assemblies and explores schedules exhaustively
   (within iteration budgets) for the single-memo storm, the two-level chain race, `Invalidate`
   against a recompute, two writes that meet in the same memos (§5), and two races of a write with a
   parent that is recomputed for somebody else (§6.5). Those two come back only if a write is no longer
   one step, too, so `LostInvalidationTests` checks the cells on their own. Nito.AsyncEx is rewritten as
   well, so a deadlock in its `AsyncLock` is reported too. The static release/acquire arguments in §7
   remain the authority for pure memory-model claims, as tests cannot prove visibility on a relaxed
   model.
