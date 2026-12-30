using System.Collections.Immutable;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace MemoizR.Analyzers.Tests;

// Compiles every C# example of the READMEs and of docs/diagnostics.md. A fence marked
// ```cs uncompiled is skipped: the WPF examples need a Windows-only package.
public class DocumentationTests
{
    private const string DiagnosticsPage = "diagnostics.md";
    private const string HelpUri = "https://github.com/timonkrebs/MemoizR/blob/main/docs/diagnostics.md";

    // The names the examples use without declaring them, because the text around them or an
    // earlier example does. An example that declares one itself shadows it.
    private const string OpenNames = """
        global using System;
        global using System.Collections.Generic;
        global using System.Collections.Immutable;
        global using System.Linq;
        global using System.Threading;
        global using System.Threading.Tasks;
        global using MemoizR;
        global using MemoizR.Reactive;
        global using MemoizR.StructuredConcurrency;
        global using Microsoft.Extensions.Time.Testing;

        public abstract class OpenNames : MemoizRComponentBase
        {
            protected MemoFactory f = default!;
            protected Signal<int> v1 = default!;
            protected MemoizR<int> m1 = default!;
            protected MemoizR<int> m2 = default!;
            protected Reaction r1 = default!;
            protected CausalityStamp otherStamp = default!;
            protected Resource myDisposableResource = default!;
            protected TodoApi api = default!;
            protected AppBuilder builder = default!;
            protected Microsoft.AspNetCore.Components.Dispatcher dispatcher = default!;
            protected OptimisticState<ImmutableList<string>> optimistic = default!;
            protected ReactiveAction<string> addTodo = default!;
            protected ImmutableList<string> todos = default!;
            protected bool submitDisabled;
        }

        public sealed class Resource : IDisposable
        {
            public Task<int> DoWorkAsync(CancellationToken token) => Task.FromResult(1);
            public void Dispose() { }
        }

        public sealed class TodoApi
        {
            public Task<string> SaveAsync(string todo, CancellationToken token) => Task.FromResult(todo);
        }

        public static class Api
        {
            public static Task<string> SaveAsync(string todo, CancellationToken token) => Task.FromResult(todo);
        }

        public sealed record AppBuilder(Microsoft.Extensions.DependencyInjection.IServiceCollection Services);
        """;

    private static readonly Regex Fence = new(
        @"^```(?:cs|csharp)\b[ \t]*(?<marker>\w*)[ \t]*\r?\n(?<code>.*?)^```",
        RegexOptions.Multiline | RegexOptions.Singleline);

    private static readonly ImmutableArray<DiagnosticAnalyzer> Analyzers =
        [.. typeof(CapturedMutationAnalyzer).Assembly.GetTypes()
            .Where(type => type.IsSubclassOf(typeof(DiagnosticAnalyzer)) && !type.IsAbstract)
            .Select(type => (DiagnosticAnalyzer)Activator.CreateInstance(type)!)];

    private static readonly ImmutableArray<DiagnosticDescriptor> Rules =
        [.. Analyzers.SelectMany(analyzer => analyzer.SupportedDiagnostics).DistinctBy(rule => rule.Id)];

    public static TheoryData<string, int> CompiledExamples() =>
        [.. Directory.EnumerateFiles(DocumentationPath, "*.md")
            .Select(path => Path.GetFileName(path))
            .SelectMany(ExamplesOf)
            .Where(example => example.Marker != "uncompiled")
            .Select(example => (example.File, example.Line))];

    public static TheoryData<string> RuleIds() => [.. Rules.Select(rule => rule.Id)];

    [Theory]
    [MemberData(nameof(CompiledExamples))]
    public void Example_Compiles(string file, int line)
    {
        AnalyzerTestHarness.Compile(OpenNames, ToSource(ExamplesOf(file).Single(example => example.Line == line)));
    }

    [Fact]
    public void Example_WithAStatementAfterAType_IsRejected()
    {
        var example = new Example("example.md", 0, 1, "", "record Person;\nvar x = 1;");

        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => ToSource(example));
    }

    [Theory]
    [MemberData(nameof(RuleIds))]
    public async Task Rule_IsDocumented_WithBeforeAndAfterExamples(string id)
    {
        var rule = Rules.Single(rule => rule.Id == id);
        Assert.Equal($"{HelpUri}#{id.ToLowerInvariant()}", rule.HelpLinkUri);

        var section = Regex.Match(Read(DiagnosticsPage), $@"^## {id}\r?\n.*?(?=^## |\z)", RegexOptions.Multiline | RegexOptions.Singleline);
        Assert.True(section.Success, $"{DiagnosticsPage} has no '## {id}' section");

        var examples = ExamplesOf(DiagnosticsPage)
            .Where(example => example.Index > section.Index && example.Index < section.Index + section.Length)
            .ToLookup(example => example.Marker);
        Assert.NotEmpty(examples["before"]);
        Assert.NotEmpty(examples["after"]);

        var before = await Task.WhenAll(examples["before"].Select(ReportedRulesAsync));
        Assert.All(before, reported => Assert.Equal([id], reported));

        var after = await Task.WhenAll(examples["after"].Select(ReportedRulesAsync));
        Assert.All(after, Assert.Empty);
    }

    private sealed record Example(string File, int Index, int Line, string Marker, string Code);

    private static string DocumentationPath => Path.Combine(AppContext.BaseDirectory, "documentation");

    private static string Read(string file) => File.ReadAllText(Path.Combine(DocumentationPath, file));

    private static IEnumerable<Example> ExamplesOf(string file)
    {
        var text = Read(file);
        return Fence.Matches(text).Select(match => new Example(
            file,
            match.Index,
            text.AsSpan(0, match.Groups["code"].Index).Count('\n') + 1,
            match.Groups["marker"].Value,
            match.Groups["code"].Value));
    }

    private static async Task<IEnumerable<string>> ReportedRulesAsync(Example example)
    {
        var diagnostics = await AnalyzerTestHarness.AnalyzeAsync([OpenNames, ToSource(example)], Analyzers);
        return diagnostics.Select(diagnostic => diagnostic.Id).Distinct();
    }

    // An example may mix statements with type and method declarations. Its statements become the
    // body of a method, so that a type can stand between them.
    private static string ToSource(Example example)
    {
        var root = CSharpSyntaxTree
            .ParseText(example.Code, new CSharpParseOptions(LanguageVersion.Latest))
            .GetCompilationUnitRoot();

        // Pasted into Program.cs, a statement after a type is error CS8803. Moving the types to
        // the end of the class below would hide that.
        var misplaced = root.Members
            .SkipWhile(member => member is not BaseTypeDeclarationSyntax)
            .OfType<GlobalStatementSyntax>()
            .FirstOrDefault();
        Assert.False(misplaced is not null, $"{example.File}:{example.Line}: a statement follows a type: {misplaced}");

        var members = root.Members
            .ToLookup(member => member switch
            {
                BaseTypeDeclarationSyntax => "type",
                MethodDeclarationSyntax => "method",
                _ => "statement",
            });

        return $$"""
            {{Lines(root.Usings)}}
            public class Example : OpenNames
            {
                public async Task Run()
                {
                    await Task.CompletedTask;
            {{Text("statement")}}
                }
            {{Text("method")}}
            }
            {{Text("type")}}
            """;

        // #line makes a compile error point at the line in the Markdown file.
        string Text(string kind) => Lines(members[kind]);

        string Lines(IEnumerable<SyntaxNode> nodes) => string.Concat(nodes.Select(member =>
            $"\n#line {example.Line + member.SyntaxTree.GetLineSpan(member.FullSpan).StartLinePosition.Line} \"{example.File}\"\n{member.ToFullString()}"));
    }
}
