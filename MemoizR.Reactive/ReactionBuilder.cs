namespace MemoizR.Reactive;

public sealed class ReactionBuilder
{
    private readonly MemoFactory memoFactory;
    // The executor reaction side effects are marshalled to (a UI SynchronizationContext wrapped
    // in a SynchronizationContextExecutor, a DedicatedThreadExecutor, or a custom IExecutor) --
    // the SE-0392 custom-executor analog. Captured from the factory at build time; AddExecutor
    // overrides it for this builder's reactions. Mutable so that override can apply.
    private IExecutor? executor;

    private string label;
    private TimeSpan debounceTime = TimeSpan.FromMilliseconds(1);
    // Captured from the factory at build time (mirroring the executor contract): an
    // AddTimeProvider on the factory after BuildReaction does not affect this builder. Null
    // means TimeProvider.System.
    private TimeProvider? timeProvider;

    public ReactionBuilder(MemoFactory memoFactory, IExecutor? executor, string label)
    {
        this.memoFactory = memoFactory;
        this.executor = executor;
        this.label = label;
        this.timeProvider = memoFactory.TimeProvider;
    }

    /// <summary>
    /// Overrides the factory-level executor for the reactions built by THIS builder -- per-node
    /// executor selection, like a Swift actor declaring its own unownedExecutor (SE-0392).
    /// </summary>
    public ReactionBuilder AddExecutor(IExecutor executor)
    {
        this.executor = executor;
        return this;
    }

    /// <summary>
    /// How long a reaction waits after a write before it runs, so that one run covers all the writes
    /// until then (1 ms by default). Further writes do not extend the wait: as long as they keep
    /// coming, the reaction runs about once per <paramref name="debounceTime"/>. The run sees the
    /// <see cref="AsyncLocal{T}"/> values of the first of these writes.
    /// </summary>
    public ReactionBuilder AddDebounceTime(TimeSpan debounceTime)
    {
        this.debounceTime = debounceTime;
        return this;
    }

    // Per-reaction override of the factory-wide TimeProvider: the debounce delay of reactions
    // created from this builder runs on the given clock (e.g. a FakeTimeProvider in tests).
    public ReactionBuilder AddTimeProvider(TimeProvider timeProvider)
    {
        this.timeProvider = timeProvider;
        return this;
    }

    // The single construction path for every plain Reaction this builder creates: the eager
    // initial run is scheduled only AFTER the object initializer assigned Label/DebounceTime.
    // Kicking it off from the constructor raced the initializer -- a Set on a freshly captured
    // source reaches IMemoizR.Stale, which reads DebounceTime, and observed the unassigned
    // default. No SynchronizationContext is passed to the Reaction: a Reaction's marshalling is
    // owned by its composed body (the CreateReaction overloads evaluate the dependencies on the
    // thread pool and post only the user action through InvokeActionAsync) -- base-level
    // whole-Execute posting would put graph evaluation back on the context and nest a second
    // post around the action's own. CreateAdvancedReaction below is the path for bodies that
    // must run on the context as a whole.
    private Reaction Build(Func<Task> body)
    {
        lock (memoFactory.Lock)
        {
            var reaction = new Reaction(body, memoFactory.Context, timeProvider)
            {
                Label = label,
                DebounceTime = debounceTime
            };
            reaction.ScheduleInitialRun();
            return reaction;
        }
    }

    private class AsyncEnumerator<T> : IAsyncEnumerator<T>
    {
        internal required Task<T> GetNext { get; set; }

        internal Reaction? Reaction { get; set; }
        public T Current { get; set; } = default!;

        public ValueTask DisposeAsync()
        {
            Reaction?.Dispose();
            return ValueTask.CompletedTask;
        }

        public async ValueTask<bool> MoveNextAsync()
        {
            Current = await GetNext;
            return true;
        }
    }

    private class AsyncEnumerable<T> : IAsyncEnumerable<T>
    {
        private AsyncEnumerator<T> enumerator;

        public AsyncEnumerable(AsyncEnumerator<T> enumerator)
        {
            this.enumerator = enumerator;
        }

        public IAsyncEnumerator<T> GetAsyncEnumerator(CancellationToken cancellationToken = default)
        {
            return enumerator;
        }
    }

    public IAsyncEnumerable<T> CreateAsyncEnumerableExperimental<T>(IStateGetR<T> memo)
    {
        var tcs = new TaskCompletionSource<T>();
        var enumerator = new AsyncEnumerator<T> { GetNext = tcs.Task };
        var reaction = Build(async () =>
        {
            var result = await ReadSingleDependencyAsync(memo);
            var oldTsc = tcs;
            var newTcs = new TaskCompletionSource<T>();
            tcs = newTcs;
            enumerator.GetNext = newTcs.Task;
            oldTsc.SetResult(result);
        });

        enumerator.Reaction = reaction;

        return new AsyncEnumerable<T>(enumerator);
    }

    // Run the already-composed UI action: inline when no executor is configured, otherwise
    // through the shared executor-hop protocol (ExecutorInvoke) -- and awaited, so the
    // reaction's update pipeline (link rewiring, state commit, fault handling) still observes
    // an exception the action throws.
    private async Task InvokeActionAsync(Action uiAction)
    {
        if (executor == null)
        {
            RunLast(uiAction);
            return;
        }

        await ExecutorInvoke.RunAsync(executor, () =>
        {
            RunLast(uiAction);
            return Task.CompletedTask;
        });
    }

    // What an async lambda reads after the first await that has to wait is no part of the update. On the
    // thread of a user interface, it nearly always goes on before that has ended.
    private static void RunLast(Action uiAction)
    {
        try
        {
            uiAction();
        }
        finally
        {
            if (LockEngineFlow.Reader.Value is { } reader)
            {
                reader.IsOver = true;
            }
        }
    }

    // Register one dependency in the reaction's capture: deterministic parameter-order tracking
    // plus the eager observer subscription a tracked Get would perform, minus the evaluation.
    // Performed for ALL parameters BEFORE the parallel evaluation starts, so a Set landing
    // mid-evaluation already sees this reaction as observer and refuses the stale commit, and a
    // faulting first run still leaves every parameter wired (the sequential composition only
    // wired the prefix read before the fault). Node-backed wrappers (OptimisticState) register
    // their backing node; other non-graph IStateGetR implementations are skipped, exactly as
    // their untracked Get would be. The params array costs one small allocation per update run,
    // dwarfed by the detached evaluation tasks that follow.
    private void RegisterDependencies(params object[] dependencies)
    {
        foreach (var dependency in dependencies)
        {
            if (Unwrap(dependency) is IMemoHandlR handler)
            {
                memoFactory.Context.CheckDependenciesTheSame(handler);
            }
        }
    }

    private static object Unwrap(object dependency) => dependency is INodeBackedGetR backed ? backed.Node : dependency;

    internal static bool IsOfAnotherFactory(object dependency, MemoFactory memoFactory) =>
        Unwrap(dependency) is SignalHandlR node && node.Context != memoFactory.Context;

    // A single dependency needs no scope of its own, so this is a plain tracked read. Only that a node
    // of another factory does not find us then (see Context.CheckReader): we have to register at it like
    // the overloads with several dependencies do.
    private Task<T> ReadSingleDependencyAsync<T>(IStateGetR<T> memo)
    {
        if (IsOfAnotherFactory(memo, memoFactory))
        {
            RegisterDependencies(memo);
            return EvaluateOnOwnScopeAsync(memo);
        }
        return memo.Get();
    }

    // Evaluate one dependency on its own pinned scope. The parallel sibling evaluations and the
    // reaction's own update flow must not share a ReactionScope: concurrent evaluation on a
    // single scope corrupts dependency capture (see ReactionBase.RunDebouncedUpdateAsync), while
    // per-evaluation scopes make this exactly the supported concurrent-root-Gets pattern --
    // dirty dependencies recompute in isolation under the cross-flow rules (per-node mutex,
    // generation guards). The evaluation runs on a DETACHED task: ForceNewScope overwrites the
    // ambient scope key of whichever flow runs it, and the reaction's update flow re-resolves
    // its own scope by that key after Execute returns (UpdateSourceAndObserverLinks) -- pinning
    // on a detached flow keeps the overwrite structurally local instead of leaning on the async
    // method builder's ExecutionContext restore. It also starts the evaluations truly in
    // parallel: inline, the synchronous prefix of every Get would run sequentially on the
    // calling thread. The local is the weakly-registered scope's only strong root.
    private Task<T> EvaluateOnOwnScopeAsync<T>(IStateGetR<T> memo)
    {
        return Task.Run(async () =>
        {
            var context = memoFactory.Context;
            // The reaction this evaluation computes for, resolved from the inherited flow
            // BEFORE the scope is replaced: the isolated-scope read below is untracked by
            // design, so the causality evidence it observes must be carried into the reaction's
            // open capture explicitly (issue #39) -- the full evidence snapshot from the same
            // publication as the returned value, because a dependency whose evidence is
            // unverifiable must poison the reaction's capture like any tracked read would
            // (recording its empty stamp instead would launder it into an honest-looking
            // no-dependency claim).
            var evaluatingReaction = context.ReactionScope.CurrentReaction;
            var scope = context.ForceNewScope();
            try
            {
                // Node-backed wrappers (OptimisticState) delegate their Get to a real node;
                // evaluate THAT node so the stamped-read branch below records its evidence --
                // the wrapper itself matches neither pattern and would be read stampless.
                if (memo is INodeBackedGetR backed && backed.Node is IStateGetR<T> backingNode)
                {
                    memo = backingNode;
                }

                // Matched via the INTERFACE, not MemoHandlR<T>: a value-type Signal<int> enters
                // here as IStateGetR<int?> (T == int?), and the node is MemoHandlR<int> -- a
                // class pattern on T would silently miss it and drop the signal's stamp.
                if (memo is IStampedGetR<T> stamped && memo is SignalHandlR node)
                {
                    // A memo's read is recorded for the reaction like a tracked one, or it could
                    // commit on a value another flow has replaced in the meantime.
                    var (value, evidence) = await (memo is MemoBase<T> cached
                        ? cached.ReadWithEvidence(evaluatingReaction)
                        : stamped.GetWithEvidence());
                    if (evidence.Unverifiable)
                    {
                        context.MarkStampCaptureUnverifiable(evaluatingReaction);
                    }
                    else
                    {
                        context.RecordSourceStamp(evaluatingReaction, node.Id, evidence.Stamp);
                    }
                    return value;
                }

                return await memo.Get();
            }
            catch
            {
                // A faulted dependency read fed the reaction's control flow even if a composed
                // body were to swallow it; evidence omitting it would hide that (see
                // MemoBase.GetWithEvidence).
                context.MarkStampCaptureUnverifiable(evaluatingReaction);
                throw;
            }
            finally
            {
                context.CleanScope();
                GC.KeepAlive(scope);
            }
        });
    }

    // Dependencies are separate parameters (not reads inside one opaque body) so they can be
    // evaluated independently of each other and of the action (#13): every dependency is
    // registered up front in parameter order (RegisterDependencies), the values are then
    // computed IN PARALLEL on isolated scopes (EvaluateOnOwnScopeAsync) -- a dirty dependency
    // costs the slowest recompute instead of the sum -- and only action(v1, ..) is marshalled
    // to the SynchronizationContext when the factory carries one: with MemoizR.Wpf the UI
    // thread sees nothing but the action with the already-computed values. A body that must
    // run on the context as a whole belongs in CreateAdvancedReaction instead. After the
    // WhenAll every task has completed (a fault already threw there), so .Result is a
    // non-blocking read of the completed value.

    public Reaction CreateReaction<T>(IStateGetR<T> memo, Action<T> action)
    {
        return Build(async () =>
        {
            var v1 = await ReadSingleDependencyAsync(memo);
            await InvokeActionAsync(() => action(v1));
        });
    }

    public Reaction CreateReaction<T1, T2>(IStateGetR<T1> memo1, IStateGetR<T2> memo2, Action<T1, T2> action)
    {
        return Build(async () =>
        {
            RegisterDependencies(memo1, memo2);
            var t1 = EvaluateOnOwnScopeAsync(memo1);
            var t2 = EvaluateOnOwnScopeAsync(memo2);
            await Task.WhenAll(t1, t2);
            await InvokeActionAsync(() => action(t1.Result, t2.Result));
        });
    }

    public Reaction CreateReaction<T1, T2, T3>(IStateGetR<T1> memo1, IStateGetR<T2> memo2, IStateGetR<T3> memo3, Action<T1, T2, T3> action)
    {
        return Build(async () =>
        {
            RegisterDependencies(memo1, memo2, memo3);
            var t1 = EvaluateOnOwnScopeAsync(memo1);
            var t2 = EvaluateOnOwnScopeAsync(memo2);
            var t3 = EvaluateOnOwnScopeAsync(memo3);
            await Task.WhenAll(t1, t2, t3);
            await InvokeActionAsync(() => action(t1.Result, t2.Result, t3.Result));
        });
    }

    public Reaction CreateReaction<T1, T2, T3, T4>(IStateGetR<T1> memo1, IStateGetR<T2> memo2, IStateGetR<T3> memo3, IStateGetR<T4> memo4, Action<T1, T2, T3, T4> action)
    {
        return Build(async () =>
        {
            RegisterDependencies(memo1, memo2, memo3, memo4);
            var t1 = EvaluateOnOwnScopeAsync(memo1);
            var t2 = EvaluateOnOwnScopeAsync(memo2);
            var t3 = EvaluateOnOwnScopeAsync(memo3);
            var t4 = EvaluateOnOwnScopeAsync(memo4);
            await Task.WhenAll(t1, t2, t3, t4);
            await InvokeActionAsync(() => action(t1.Result, t2.Result, t3.Result, t4.Result));
        });
    }

    public Reaction CreateReaction<T1, T2, T3, T4, T5>(IStateGetR<T1> memo1, IStateGetR<T2> memo2, IStateGetR<T3> memo3, IStateGetR<T4> memo4, IStateGetR<T5> memo5, Action<T1, T2, T3, T4, T5> action)
    {
        return Build(async () =>
        {
            RegisterDependencies(memo1, memo2, memo3, memo4, memo5);
            var t1 = EvaluateOnOwnScopeAsync(memo1);
            var t2 = EvaluateOnOwnScopeAsync(memo2);
            var t3 = EvaluateOnOwnScopeAsync(memo3);
            var t4 = EvaluateOnOwnScopeAsync(memo4);
            var t5 = EvaluateOnOwnScopeAsync(memo5);
            await Task.WhenAll(t1, t2, t3, t4, t5);
            await InvokeActionAsync(() => action(t1.Result, t2.Result, t3.Result, t4.Result, t5.Result));
        });
    }

    public Reaction CreateReaction<T1, T2, T3, T4, T5, T6>(IStateGetR<T1> memo1, IStateGetR<T2> memo2, IStateGetR<T3> memo3, IStateGetR<T4> memo4, IStateGetR<T5> memo5, IStateGetR<T6> memo6, Action<T1, T2, T3, T4, T5, T6> action)
    {
        return Build(async () =>
        {
            RegisterDependencies(memo1, memo2, memo3, memo4, memo5, memo6);
            var t1 = EvaluateOnOwnScopeAsync(memo1);
            var t2 = EvaluateOnOwnScopeAsync(memo2);
            var t3 = EvaluateOnOwnScopeAsync(memo3);
            var t4 = EvaluateOnOwnScopeAsync(memo4);
            var t5 = EvaluateOnOwnScopeAsync(memo5);
            var t6 = EvaluateOnOwnScopeAsync(memo6);
            await Task.WhenAll(t1, t2, t3, t4, t5, t6);
            await InvokeActionAsync(() => action(t1.Result, t2.Result, t3.Result, t4.Result, t5.Result, t6.Result));
        });
    }

    public Reaction CreateReaction<T1, T2, T3, T4, T5, T6, T7>(IStateGetR<T1> memo1, IStateGetR<T2> memo2, IStateGetR<T3> memo3, IStateGetR<T4> memo4, IStateGetR<T5> memo5, IStateGetR<T6> memo6, IStateGetR<T7> memo7, Action<T1, T2, T3, T4, T5, T6, T7> action)
    {
        return Build(async () =>
        {
            RegisterDependencies(memo1, memo2, memo3, memo4, memo5, memo6, memo7);
            var t1 = EvaluateOnOwnScopeAsync(memo1);
            var t2 = EvaluateOnOwnScopeAsync(memo2);
            var t3 = EvaluateOnOwnScopeAsync(memo3);
            var t4 = EvaluateOnOwnScopeAsync(memo4);
            var t5 = EvaluateOnOwnScopeAsync(memo5);
            var t6 = EvaluateOnOwnScopeAsync(memo6);
            var t7 = EvaluateOnOwnScopeAsync(memo7);
            await Task.WhenAll(t1, t2, t3, t4, t5, t6, t7);
            await InvokeActionAsync(() => action(t1.Result, t2.Result, t3.Result, t4.Result, t5.Result, t6.Result, t7.Result));
        });
    }

    public Reaction CreateReaction<T1, T2, T3, T4, T5, T6, T7, T8>(IStateGetR<T1> memo1, IStateGetR<T2> memo2, IStateGetR<T3> memo3, IStateGetR<T4> memo4, IStateGetR<T5> memo5, IStateGetR<T6> memo6, IStateGetR<T7> memo7, IStateGetR<T8> memo8, Action<T1, T2, T3, T4, T5, T6, T7, T8> action)
    {
        return Build(async () =>
        {
            RegisterDependencies(memo1, memo2, memo3, memo4, memo5, memo6, memo7, memo8);
            var t1 = EvaluateOnOwnScopeAsync(memo1);
            var t2 = EvaluateOnOwnScopeAsync(memo2);
            var t3 = EvaluateOnOwnScopeAsync(memo3);
            var t4 = EvaluateOnOwnScopeAsync(memo4);
            var t5 = EvaluateOnOwnScopeAsync(memo5);
            var t6 = EvaluateOnOwnScopeAsync(memo6);
            var t7 = EvaluateOnOwnScopeAsync(memo7);
            var t8 = EvaluateOnOwnScopeAsync(memo8);
            await Task.WhenAll(t1, t2, t3, t4, t5, t6, t7, t8);
            await InvokeActionAsync(() => action(t1.Result, t2.Result, t3.Result, t4.Result, t5.Result, t6.Result, t7.Result, t8.Result));
        });
    }

    public Reaction CreateReaction<T1, T2, T3, T4, T5, T6, T7, T8, T9>(IStateGetR<T1> memo1, IStateGetR<T2> memo2, IStateGetR<T3> memo3, IStateGetR<T4> memo4, IStateGetR<T5> memo5, IStateGetR<T6> memo6, IStateGetR<T7> memo7, IStateGetR<T8> memo8, IStateGetR<T9> memo9, Action<T1, T2, T3, T4, T5, T6, T7, T8, T9> action)
    {
        return Build(async () =>
        {
            RegisterDependencies(memo1, memo2, memo3, memo4, memo5, memo6, memo7, memo8, memo9);
            var t1 = EvaluateOnOwnScopeAsync(memo1);
            var t2 = EvaluateOnOwnScopeAsync(memo2);
            var t3 = EvaluateOnOwnScopeAsync(memo3);
            var t4 = EvaluateOnOwnScopeAsync(memo4);
            var t5 = EvaluateOnOwnScopeAsync(memo5);
            var t6 = EvaluateOnOwnScopeAsync(memo6);
            var t7 = EvaluateOnOwnScopeAsync(memo7);
            var t8 = EvaluateOnOwnScopeAsync(memo8);
            var t9 = EvaluateOnOwnScopeAsync(memo9);
            await Task.WhenAll(t1, t2, t3, t4, t5, t6, t7, t8, t9);
            await InvokeActionAsync(() => action(t1.Result, t2.Result, t3.Result, t4.Result, t5.Result, t6.Result, t7.Result, t8.Result, t9.Result));
        });
    }

    public Reaction CreateReaction<T1, T2, T3, T4, T5, T6, T7, T8, T9, T10>(IStateGetR<T1> memo1, IStateGetR<T2> memo2, IStateGetR<T3> memo3, IStateGetR<T4> memo4, IStateGetR<T5> memo5, IStateGetR<T6> memo6, IStateGetR<T7> memo7, IStateGetR<T8> memo8, IStateGetR<T9> memo9, IStateGetR<T10> memo10, Action<T1, T2, T3, T4, T5, T6, T7, T8, T9, T10> action)
    {
        return Build(async () =>
        {
            RegisterDependencies(memo1, memo2, memo3, memo4, memo5, memo6, memo7, memo8, memo9, memo10);
            var t1 = EvaluateOnOwnScopeAsync(memo1);
            var t2 = EvaluateOnOwnScopeAsync(memo2);
            var t3 = EvaluateOnOwnScopeAsync(memo3);
            var t4 = EvaluateOnOwnScopeAsync(memo4);
            var t5 = EvaluateOnOwnScopeAsync(memo5);
            var t6 = EvaluateOnOwnScopeAsync(memo6);
            var t7 = EvaluateOnOwnScopeAsync(memo7);
            var t8 = EvaluateOnOwnScopeAsync(memo8);
            var t9 = EvaluateOnOwnScopeAsync(memo9);
            var t10 = EvaluateOnOwnScopeAsync(memo10);
            await Task.WhenAll(t1, t2, t3, t4, t5, t6, t7, t8, t9, t10);
            await InvokeActionAsync(() => action(t1.Result, t2.Result, t3.Result, t4.Result, t5.Result, t6.Result, t7.Result, t8.Result, t9.Result, t10.Result));
        });
    }

    public Reaction CreateReaction<T1, T2, T3, T4, T5, T6, T7, T8, T9, T10, T11>(IStateGetR<T1> memo1, IStateGetR<T2> memo2, IStateGetR<T3> memo3, IStateGetR<T4> memo4, IStateGetR<T5> memo5, IStateGetR<T6> memo6, IStateGetR<T7> memo7, IStateGetR<T8> memo8, IStateGetR<T9> memo9, IStateGetR<T10> memo10, IStateGetR<T11> memo11, Action<T1, T2, T3, T4, T5, T6, T7, T8, T9, T10, T11> action)
    {
        return Build(async () =>
        {
            RegisterDependencies(memo1, memo2, memo3, memo4, memo5, memo6, memo7, memo8, memo9, memo10, memo11);
            var t1 = EvaluateOnOwnScopeAsync(memo1);
            var t2 = EvaluateOnOwnScopeAsync(memo2);
            var t3 = EvaluateOnOwnScopeAsync(memo3);
            var t4 = EvaluateOnOwnScopeAsync(memo4);
            var t5 = EvaluateOnOwnScopeAsync(memo5);
            var t6 = EvaluateOnOwnScopeAsync(memo6);
            var t7 = EvaluateOnOwnScopeAsync(memo7);
            var t8 = EvaluateOnOwnScopeAsync(memo8);
            var t9 = EvaluateOnOwnScopeAsync(memo9);
            var t10 = EvaluateOnOwnScopeAsync(memo10);
            var t11 = EvaluateOnOwnScopeAsync(memo11);
            await Task.WhenAll(t1, t2, t3, t4, t5, t6, t7, t8, t9, t10, t11);
            await InvokeActionAsync(() => action(t1.Result, t2.Result, t3.Result, t4.Result, t5.Result, t6.Result, t7.Result, t8.Result, t9.Result, t10.Result, t11.Result));
        });
    }

    public Reaction CreateReaction<T1, T2, T3, T4, T5, T6, T7, T8, T9, T10, T11, T12>(IStateGetR<T1> memo1, IStateGetR<T2> memo2, IStateGetR<T3> memo3, IStateGetR<T4> memo4, IStateGetR<T5> memo5, IStateGetR<T6> memo6, IStateGetR<T7> memo7, IStateGetR<T8> memo8, IStateGetR<T9> memo9, IStateGetR<T10> memo10, IStateGetR<T11> memo11, IStateGetR<T12> memo12, Action<T1, T2, T3, T4, T5, T6, T7, T8, T9, T10, T11, T12> action)
    {
        return Build(async () =>
        {
            RegisterDependencies(memo1, memo2, memo3, memo4, memo5, memo6, memo7, memo8, memo9, memo10, memo11, memo12);
            var t1 = EvaluateOnOwnScopeAsync(memo1);
            var t2 = EvaluateOnOwnScopeAsync(memo2);
            var t3 = EvaluateOnOwnScopeAsync(memo3);
            var t4 = EvaluateOnOwnScopeAsync(memo4);
            var t5 = EvaluateOnOwnScopeAsync(memo5);
            var t6 = EvaluateOnOwnScopeAsync(memo6);
            var t7 = EvaluateOnOwnScopeAsync(memo7);
            var t8 = EvaluateOnOwnScopeAsync(memo8);
            var t9 = EvaluateOnOwnScopeAsync(memo9);
            var t10 = EvaluateOnOwnScopeAsync(memo10);
            var t11 = EvaluateOnOwnScopeAsync(memo11);
            var t12 = EvaluateOnOwnScopeAsync(memo12);
            await Task.WhenAll(t1, t2, t3, t4, t5, t6, t7, t8, t9, t10, t11, t12);
            await InvokeActionAsync(() => action(t1.Result, t2.Result, t3.Result, t4.Result, t5.Result, t6.Result, t7.Result, t8.Result, t9.Result, t10.Result, t11.Result, t12.Result));
        });
    }

    public Reaction CreateReaction<T1, T2, T3, T4, T5, T6, T7, T8, T9, T10, T11, T12, T13>(IStateGetR<T1> memo1, IStateGetR<T2> memo2, IStateGetR<T3> memo3, IStateGetR<T4> memo4, IStateGetR<T5> memo5, IStateGetR<T6> memo6, IStateGetR<T7> memo7, IStateGetR<T8> memo8, IStateGetR<T9> memo9, IStateGetR<T10> memo10, IStateGetR<T11> memo11, IStateGetR<T12> memo12, IStateGetR<T13> memo13, Action<T1, T2, T3, T4, T5, T6, T7, T8, T9, T10, T11, T12, T13> action)
    {
        return Build(async () =>
        {
            RegisterDependencies(memo1, memo2, memo3, memo4, memo5, memo6, memo7, memo8, memo9, memo10, memo11, memo12, memo13);
            var t1 = EvaluateOnOwnScopeAsync(memo1);
            var t2 = EvaluateOnOwnScopeAsync(memo2);
            var t3 = EvaluateOnOwnScopeAsync(memo3);
            var t4 = EvaluateOnOwnScopeAsync(memo4);
            var t5 = EvaluateOnOwnScopeAsync(memo5);
            var t6 = EvaluateOnOwnScopeAsync(memo6);
            var t7 = EvaluateOnOwnScopeAsync(memo7);
            var t8 = EvaluateOnOwnScopeAsync(memo8);
            var t9 = EvaluateOnOwnScopeAsync(memo9);
            var t10 = EvaluateOnOwnScopeAsync(memo10);
            var t11 = EvaluateOnOwnScopeAsync(memo11);
            var t12 = EvaluateOnOwnScopeAsync(memo12);
            var t13 = EvaluateOnOwnScopeAsync(memo13);
            await Task.WhenAll(t1, t2, t3, t4, t5, t6, t7, t8, t9, t10, t11, t12, t13);
            await InvokeActionAsync(() => action(t1.Result, t2.Result, t3.Result, t4.Result, t5.Result, t6.Result, t7.Result, t8.Result, t9.Result, t10.Result, t11.Result, t12.Result, t13.Result));
        });
    }

    public Reaction CreateReaction<T1, T2, T3, T4, T5, T6, T7, T8, T9, T10, T11, T12, T13, T14>(IStateGetR<T1> memo1, IStateGetR<T2> memo2, IStateGetR<T3> memo3, IStateGetR<T4> memo4, IStateGetR<T5> memo5, IStateGetR<T6> memo6, IStateGetR<T7> memo7, IStateGetR<T8> memo8, IStateGetR<T9> memo9, IStateGetR<T10> memo10, IStateGetR<T11> memo11, IStateGetR<T12> memo12, IStateGetR<T13> memo13, IStateGetR<T14> memo14, Action<T1, T2, T3, T4, T5, T6, T7, T8, T9, T10, T11, T12, T13, T14> action)
    {
        return Build(async () =>
        {
            RegisterDependencies(memo1, memo2, memo3, memo4, memo5, memo6, memo7, memo8, memo9, memo10, memo11, memo12, memo13, memo14);
            var t1 = EvaluateOnOwnScopeAsync(memo1);
            var t2 = EvaluateOnOwnScopeAsync(memo2);
            var t3 = EvaluateOnOwnScopeAsync(memo3);
            var t4 = EvaluateOnOwnScopeAsync(memo4);
            var t5 = EvaluateOnOwnScopeAsync(memo5);
            var t6 = EvaluateOnOwnScopeAsync(memo6);
            var t7 = EvaluateOnOwnScopeAsync(memo7);
            var t8 = EvaluateOnOwnScopeAsync(memo8);
            var t9 = EvaluateOnOwnScopeAsync(memo9);
            var t10 = EvaluateOnOwnScopeAsync(memo10);
            var t11 = EvaluateOnOwnScopeAsync(memo11);
            var t12 = EvaluateOnOwnScopeAsync(memo12);
            var t13 = EvaluateOnOwnScopeAsync(memo13);
            var t14 = EvaluateOnOwnScopeAsync(memo14);
            await Task.WhenAll(t1, t2, t3, t4, t5, t6, t7, t8, t9, t10, t11, t12, t13, t14);
            await InvokeActionAsync(() => action(t1.Result, t2.Result, t3.Result, t4.Result, t5.Result, t6.Result, t7.Result, t8.Result, t9.Result, t10.Result, t11.Result, t12.Result, t13.Result, t14.Result));
        });
    }

    public Reaction CreateReaction<T1, T2, T3, T4, T5, T6, T7, T8, T9, T10, T11, T12, T13, T14, T15>(IStateGetR<T1> memo1, IStateGetR<T2> memo2, IStateGetR<T3> memo3, IStateGetR<T4> memo4, IStateGetR<T5> memo5, IStateGetR<T6> memo6, IStateGetR<T7> memo7, IStateGetR<T8> memo8, IStateGetR<T9> memo9, IStateGetR<T10> memo10, IStateGetR<T11> memo11, IStateGetR<T12> memo12, IStateGetR<T13> memo13, IStateGetR<T14> memo14, IStateGetR<T15> memo15, Action<T1, T2, T3, T4, T5, T6, T7, T8, T9, T10, T11, T12, T13, T14, T15> action)
    {
        return Build(async () =>
        {
            RegisterDependencies(memo1, memo2, memo3, memo4, memo5, memo6, memo7, memo8, memo9, memo10, memo11, memo12, memo13, memo14, memo15);
            var t1 = EvaluateOnOwnScopeAsync(memo1);
            var t2 = EvaluateOnOwnScopeAsync(memo2);
            var t3 = EvaluateOnOwnScopeAsync(memo3);
            var t4 = EvaluateOnOwnScopeAsync(memo4);
            var t5 = EvaluateOnOwnScopeAsync(memo5);
            var t6 = EvaluateOnOwnScopeAsync(memo6);
            var t7 = EvaluateOnOwnScopeAsync(memo7);
            var t8 = EvaluateOnOwnScopeAsync(memo8);
            var t9 = EvaluateOnOwnScopeAsync(memo9);
            var t10 = EvaluateOnOwnScopeAsync(memo10);
            var t11 = EvaluateOnOwnScopeAsync(memo11);
            var t12 = EvaluateOnOwnScopeAsync(memo12);
            var t13 = EvaluateOnOwnScopeAsync(memo13);
            var t14 = EvaluateOnOwnScopeAsync(memo14);
            var t15 = EvaluateOnOwnScopeAsync(memo15);
            await Task.WhenAll(t1, t2, t3, t4, t5, t6, t7, t8, t9, t10, t11, t12, t13, t14, t15);
            await InvokeActionAsync(() => action(t1.Result, t2.Result, t3.Result, t4.Result, t5.Result, t6.Result, t7.Result, t8.Result, t9.Result, t10.Result, t11.Result, t12.Result, t13.Result, t14.Result, t15.Result));
        });
    }

    public Reaction CreateReaction<T1, T2, T3, T4, T5, T6, T7, T8, T9, T10, T11, T12, T13, T14, T15, T16>(IStateGetR<T1> memo1, IStateGetR<T2> memo2, IStateGetR<T3> memo3, IStateGetR<T4> memo4, IStateGetR<T5> memo5, IStateGetR<T6> memo6, IStateGetR<T7> memo7, IStateGetR<T8> memo8, IStateGetR<T9> memo9, IStateGetR<T10> memo10, IStateGetR<T11> memo11, IStateGetR<T12> memo12, IStateGetR<T13> memo13, IStateGetR<T14> memo14, IStateGetR<T15> memo15, IStateGetR<T16> memo16, Action<T1, T2, T3, T4, T5, T6, T7, T8, T9, T10, T11, T12, T13, T14, T15, T16> action)
    {
        return Build(async () =>
        {
            RegisterDependencies(memo1, memo2, memo3, memo4, memo5, memo6, memo7, memo8, memo9, memo10, memo11, memo12, memo13, memo14, memo15, memo16);
            var t1 = EvaluateOnOwnScopeAsync(memo1);
            var t2 = EvaluateOnOwnScopeAsync(memo2);
            var t3 = EvaluateOnOwnScopeAsync(memo3);
            var t4 = EvaluateOnOwnScopeAsync(memo4);
            var t5 = EvaluateOnOwnScopeAsync(memo5);
            var t6 = EvaluateOnOwnScopeAsync(memo6);
            var t7 = EvaluateOnOwnScopeAsync(memo7);
            var t8 = EvaluateOnOwnScopeAsync(memo8);
            var t9 = EvaluateOnOwnScopeAsync(memo9);
            var t10 = EvaluateOnOwnScopeAsync(memo10);
            var t11 = EvaluateOnOwnScopeAsync(memo11);
            var t12 = EvaluateOnOwnScopeAsync(memo12);
            var t13 = EvaluateOnOwnScopeAsync(memo13);
            var t14 = EvaluateOnOwnScopeAsync(memo14);
            var t15 = EvaluateOnOwnScopeAsync(memo15);
            var t16 = EvaluateOnOwnScopeAsync(memo16);
            await Task.WhenAll(t1, t2, t3, t4, t5, t6, t7, t8, t9, t10, t11, t12, t13, t14, t15, t16);
            await InvokeActionAsync(() => action(t1.Result, t2.Result, t3.Result, t4.Result, t5.Result, t6.Result, t7.Result, t8.Result, t9.Result, t10.Result, t11.Result, t12.Result, t13.Result, t14.Result, t15.Result, t16.Result));
        });
    }

    public AdvancedReaction CreateAdvancedReaction(Func<Task> fn)
    {
        lock (memoFactory.Lock)
        {
            var reaction = new AdvancedReaction(fn, memoFactory.Context, executor, timeProvider)
            {
                Label = label,
                DebounceTime = debounceTime
            };
            reaction.ScheduleInitialRun();
            return reaction;
        }
    }
}
