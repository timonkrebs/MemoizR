# Analyzer rules

The analyzers in the MemoizR package report these rules at build time. The severity can be set per
rule in `.editorconfig`, for example `dotnet_diagnostic.MZR001.severity = error`. The design and its
limits are described in [ADR 0004](adr/0004-compile-time-data-race-diagnostics.md).

Each rule has an example that triggers it and the same program fixed. `DocumentationTests` compiles
them and checks that the first triggers exactly this rule and the second none.

## MZR001

**Value type shared by the reactive graph is not Sendable**

A node hands the same object to every flow that reads it. If the object can change, one flow can
write to it while another reads it, and the graph doesn't notice the change either.

```csharp before
var names = f.CreateSignal(new List<string>());

(await names.Get()).Add("Ada"); // no node is invalidated, and another flow may be reading the list
```

Use an immutable type and set a new value:

```csharp after
var names = f.CreateEagerRelativeSignal(ImmutableList<string>.Empty);

await names.Set(list => list.Add("Ada"));
```

If a type is thread-safe but the rule can't tell, mark it `[Sendable]`.

## MZR002

**Reactive computation mutates state shared with code outside it**

Computations run on other flows, at the same time as the code that created them. Writing a captured
local, a field or a static from a computation is a data race.

A common case is a reaction that remembers the previous value:

```csharp before
var temperature = f.CreateSignal(20);
var previous = 20;

var log = f.CreateReaction(temperature, value =>
{
    Console.WriteLine($"{previous} -> {value}");
    previous = value;
});

await temperature.Set(21);
```

Writing to a signal in the reaction instead would only trigger [MZR003](#mzr003). Let the signal
hold both values, so that one write updates them together:

```csharp after
var temperature = f.CreateEagerRelativeSignal((Previous: 20, Current: 20));

var log = f.CreateReaction(temperature, value => Console.WriteLine($"{value.Previous} -> {value.Current}"));

await temperature.Set(value => (value.Current, 21));
```

`Previous` is the value before the last write. A reaction can skip values when writes follow each
other quickly, so it isn't always the value that the reaction saw last.

## MZR003

**A graph write inside a reactive computation throws at runtime**

A computation already holds the evaluation lock of its graph, so a write to the same graph throws
an `InvalidOperationException`. If the task isn't awaited, nobody sees the exception and the signal
keeps its value:

```csharp before
var source = f.CreateSignal(1);
var copy = f.CreateSignal(1);

var r = f.CreateReaction(source, value => { _ = copy.Set(value); });
```

If the value only depends on other nodes, it doesn't need a signal. Use a memo:

```csharp after
var source = f.CreateSignal(1);
var copy = f.CreateMemoizR(async () => await source.Get());
```

If the write is a real side effect, give it to an action, which runs on its own flow. Await its
`Completion` in the reaction: the reaction doesn't start its next run before this one has completed,
so its writes stay in order. It can still skip values of the source in between:

```csharp after
var source = f.CreateSignal(1);
var copy = f.CreateSignal(1);
var setCopy = f.CreateAction<int>((value, _) => copy.Set(value));

var r = f.BuildReaction().CreateAdvancedReaction(async () =>
{
    var value = await source.Get();
    await setCopy.Run(value).Completion;
});
```

`Task.Run(() => copy.Set(value))` is not a replacement for the action. The task inherits the flow of
the computation, so if it starts before the computation has finished, its write throws as well.

This advice is for the lock engine. With actors, an action started inside an actor memo still belongs
to the evaluation, so `ActorSignal.Set` can throw there too. Return the value from the memo, and
write it from the caller after `await memo.Get()`.
