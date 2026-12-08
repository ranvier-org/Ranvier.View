/// The rule registry, and one CLI and one editor entry per rule.
module Ranvier.Analyzers.Analyzers

open FSharp.Analyzers.SDK
open Ranvier.Analyzers.Rule

/// Every rule, in code order.
let rules: Rule list =
    [
        Rules.Fable.ran001
        Rules.Fable.ran002
        Rules.Core.ran010
        Rules.Core.ran011
        Rules.Core.ran012
        Rules.Core.ran013
        Rules.Core.ran015
        Rules.Core.ran016
        Rules.Core.ran017
        Rules.Core.ran018
        Rules.View.ran020
        Rules.View.ran021
        Rules.View.ran022
        Rules.View.ran023
        Rules.View.ran024
        Rules.View.ran025
    ]

/// Whether `rule` runs on `fileName`: a Fable rule runs when the project's Fable signals show Fable compiles it;
/// other rules run when the project references the rule's gate assembly, or, for a view rule, the file calls a member
/// of the view namespace.
let enabled (rule: Rule) (options: AnalyzerProjectOptions) (fileName: string) (index: Index.FileIndex) : bool =
    if rule.Gate = Symbols.Assemblies.Fable then
        (Symbols.Compilers.signal options fileName).CompilesWithFable
    else
        Symbols.references rule.Gate options
        || ((rule.Gate = Symbols.Assemblies.View
             || rule.Gate = Symbols.Assemblies.Dom)
            && index.Calls
               |> Array.exists (fun call -> Symbols.View.isViewMember call.Callee))

/// The findings of `rule` in a CLI context; empty when `enabled` refuses the file.
let runCli (rule: Rule) (context: CliContext) : Message list =
    match context.TypedTree with
    | Some tree ->
        let index = Index.ofFile tree

        if enabled rule context.ProjectOptions context.FileName index then
            rule.Run
                {
                    FileName = context.FileName
                    Source = context.SourceText
                    Tree = tree
                    Index = index
                    Options = context.ProjectOptions
                    Project = Some context.CheckProjectResults
                }
        else
            []
    | _ -> []

let private ignoresFile (code: string) (ranges: Map<string, AnalyzerIgnoreRange list>) =
    ranges
    |> Map.tryFind code
    |> Option.exists (
        List.exists (fun range ->
            match range with
            | AnalyzerIgnoreRange.File -> true
            | _ -> false)
    )

/// The findings of `rule` in an editor context; empty for a file that an `ignore-file` comment exempts.
let runEditor (rule: Rule) (context: EditorContext) : Message list =
    match context.TypedTree with
    | Some tree when not (ignoresFile rule.Code context.AnalyzerIgnoreRanges) ->
        let index = Index.ofFile tree

        if enabled rule context.ProjectOptions context.FileName index then
            rule.Run
                {
                    FileName = context.FileName
                    Source = context.SourceText
                    Tree = tree
                    Index = index
                    Options = context.ProjectOptions
                    Project = context.CheckProjectResults
                }
        else
            []
    | _ -> []

[<CliAnalyzer("RAN001", "Fable inlines a snapshot of a module mutable", "https://ranvier-org.github.io/Ranvier.View.NET/analyzers/ran001/")>]
let ran001Cli: Analyzer<CliContext> =
    fun context -> async { return runCli Rules.Fable.ran001 context }

[<EditorAnalyzer("RAN001", "Fable inlines a snapshot of a module mutable", "https://ranvier-org.github.io/Ranvier.View.NET/analyzers/ran001/")>]
let ran001Editor: Analyzer<EditorContext> =
    fun context -> async { return runEditor Rules.Fable.ran001 context }

[<CliAnalyzer("RAN002", "Generated union case tester in a Fable library", "https://ranvier-org.github.io/Ranvier.View.NET/analyzers/ran002/")>]
let ran002Cli: Analyzer<CliContext> =
    fun context -> async { return runCli Rules.Fable.ran002 context }

[<EditorAnalyzer("RAN002", "Generated union case tester in a Fable library", "https://ranvier-org.github.io/Ranvier.View.NET/analyzers/ran002/")>]
let ran002Editor: Analyzer<EditorContext> =
    fun context -> async { return runEditor Rules.Fable.ran002 context }

[<CliAnalyzer("RAN010", "Owned node created in a pure derivation", "https://ranvier-org.github.io/Ranvier.View.NET/analyzers/ran010/")>]
let ran010Cli: Analyzer<CliContext> =
    fun context -> async { return runCli Rules.Core.ran010 context }

[<EditorAnalyzer("RAN010", "Owned node created in a pure derivation", "https://ranvier-org.github.io/Ranvier.View.NET/analyzers/ran010/")>]
let ran010Editor: Analyzer<EditorContext> =
    fun context -> async { return runEditor Rules.Core.ran010 context }

[<CliAnalyzer("RAN011",
              "Async value created and read in the owner that replaces it",
              "https://ranvier-org.github.io/Ranvier.View.NET/analyzers/ran011/")>]
let ran011Cli: Analyzer<CliContext> =
    fun context -> async { return runCli Rules.Core.ran011 context }

[<EditorAnalyzer("RAN011",
                 "Async value created and read in the owner that replaces it",
                 "https://ranvier-org.github.io/Ranvier.View.NET/analyzers/ran011/")>]
let ran011Editor: Analyzer<EditorContext> =
    fun context -> async { return runEditor Rules.Core.ran011 context }

[<CliAnalyzer("RAN012", "Reactive read after the first await of an async memo", "https://ranvier-org.github.io/Ranvier.View.NET/analyzers/ran012/")>]
let ran012Cli: Analyzer<CliContext> =
    fun context -> async { return runCli Rules.Core.ran012 context }

[<EditorAnalyzer("RAN012", "Reactive read after the first await of an async memo", "https://ranvier-org.github.io/Ranvier.View.NET/analyzers/ran012/")>]
let ran012Editor: Analyzer<EditorContext> =
    fun context -> async { return runEditor Rules.Core.ran012 context }

[<CliAnalyzer("RAN013", "Signal write or Pump on a thread-pool callback", "https://ranvier-org.github.io/Ranvier.View.NET/analyzers/ran013/")>]
let ran013Cli: Analyzer<CliContext> =
    fun context -> async { return runCli Rules.Core.ran013 context }

[<EditorAnalyzer("RAN013", "Signal write or Pump on a thread-pool callback", "https://ranvier-org.github.io/Ranvier.View.NET/analyzers/ran013/")>]
let ran013Editor: Analyzer<EditorContext> =
    fun context -> async { return runEditor Rules.Core.ran013 context }

[<CliAnalyzer("RAN020", "Reactive read at template build time", "https://ranvier-org.github.io/Ranvier.View.NET/analyzers/ran020/")>]
let ran020Cli: Analyzer<CliContext> =
    fun context -> async { return runCli Rules.View.ran020 context }

[<EditorAnalyzer("RAN020", "Reactive read at template build time", "https://ranvier-org.github.io/Ranvier.View.NET/analyzers/ran020/")>]
let ran020Editor: Analyzer<EditorContext> =
    fun context -> async { return runEditor Rules.View.ran020 context }

[<CliAnalyzer("RAN021", "Unstable list key", "https://ranvier-org.github.io/Ranvier.View.NET/analyzers/ran021/")>]
let ran021Cli: Analyzer<CliContext> =
    fun context -> async { return runCli Rules.View.ran021 context }

[<EditorAnalyzer("RAN021", "Unstable list key", "https://ranvier-org.github.io/Ranvier.View.NET/analyzers/ran021/")>]
let ran021Editor: Analyzer<EditorContext> =
    fun context -> async { return runEditor Rules.View.ran021 context }

[<CliAnalyzer("RAN022", "Definition created on every region read", "https://ranvier-org.github.io/Ranvier.View.NET/analyzers/ran022/")>]
let ran022Cli: Analyzer<CliContext> =
    fun context -> async { return runCli Rules.View.ran022 context }

[<EditorAnalyzer("RAN022", "Definition created on every region read", "https://ranvier-org.github.io/Ranvier.View.NET/analyzers/ran022/")>]
let ran022Editor: Analyzer<EditorContext> =
    fun context -> async { return runEditor Rules.View.ran022 context }

[<CliAnalyzer("RAN023", "Invalid content parts on an element", "https://ranvier-org.github.io/Ranvier.View.NET/analyzers/ran023/")>]
let ran023Cli: Analyzer<CliContext> =
    fun context -> async { return runCli Rules.View.ran023 context }

[<EditorAnalyzer("RAN023", "Invalid content parts on an element", "https://ranvier-org.github.io/Ranvier.View.NET/analyzers/ran023/")>]
let ran023Editor: Analyzer<EditorContext> =
    fun context -> async { return runEditor Rules.View.ran023 context }

[<CliAnalyzer("RAN024", "Markup the server render refuses", "https://ranvier-org.github.io/Ranvier.View.NET/analyzers/ran024/")>]
let ran024Cli: Analyzer<CliContext> =
    fun context -> async { return runCli Rules.View.ran024 context }

[<EditorAnalyzer("RAN024", "Markup the server render refuses", "https://ranvier-org.github.io/Ranvier.View.NET/analyzers/ran024/")>]
let ran024Editor: Analyzer<EditorContext> =
    fun context -> async { return runEditor Rules.View.ran024 context }

[<CliAnalyzer("RAN025", "hydrateWith with queued commits", "https://ranvier-org.github.io/Ranvier.View.NET/analyzers/ran025/")>]
let ran025Cli: Analyzer<CliContext> =
    fun context -> async { return runCli Rules.View.ran025 context }

[<EditorAnalyzer("RAN025", "hydrateWith with queued commits", "https://ranvier-org.github.io/Ranvier.View.NET/analyzers/ran025/")>]
let ran025Editor: Analyzer<EditorContext> =
    fun context -> async { return runEditor Rules.View.ran025 context }

[<CliAnalyzer("RAN015", "CancelPrevious with a body that ignores its token", "https://ranvier-org.github.io/Ranvier.View.NET/analyzers/ran015/")>]
let ran015Cli: Analyzer<CliContext> =
    fun context -> async { return runCli Rules.Core.ran015 context }

[<EditorAnalyzer("RAN015", "CancelPrevious with a body that ignores its token", "https://ranvier-org.github.io/Ranvier.View.NET/analyzers/ran015/")>]
let ran015Editor: Analyzer<EditorContext> =
    fun context -> async { return runEditor Rules.Core.ran015 context }

[<CliAnalyzer("RAN016", "Reactive read inside an untracked compute phase", "https://ranvier-org.github.io/Ranvier.View.NET/analyzers/ran016/")>]
let ran016Cli: Analyzer<CliContext> =
    fun context -> async { return runCli Rules.Core.ran016 context }

[<EditorAnalyzer("RAN016", "Reactive read inside an untracked compute phase", "https://ranvier-org.github.io/Ranvier.View.NET/analyzers/ran016/")>]
let ran016Editor: Analyzer<EditorContext> =
    fun context -> async { return runEditor Rules.Core.ran016 context }

[<CliAnalyzer("RAN017",
              "Independent sequential let! in a reactive computation expression",
              "https://ranvier-org.github.io/Ranvier.View.NET/analyzers/ran017/")>]
let ran017Cli: Analyzer<CliContext> =
    fun context -> async { return runCli Rules.Core.ran017 context }

[<EditorAnalyzer("RAN017",
                 "Independent sequential let! in a reactive computation expression",
                 "https://ranvier-org.github.io/Ranvier.View.NET/analyzers/ran017/")>]
let ran017Editor: Analyzer<EditorContext> =
    fun context -> async { return runEditor Rules.Core.ran017 context }

[<CliAnalyzer("RAN018",
              "Reactive read in a computation expression with no let! bindings",
              "https://ranvier-org.github.io/Ranvier.View.NET/analyzers/ran018/")>]
let ran018Cli: Analyzer<CliContext> =
    fun context -> async { return runCli Rules.Core.ran018 context }

[<EditorAnalyzer("RAN018",
                 "Reactive read in a computation expression with no let! bindings",
                 "https://ranvier-org.github.io/Ranvier.View.NET/analyzers/ran018/")>]
let ran018Editor: Analyzer<EditorContext> =
    fun context -> async { return runEditor Rules.Core.ran018 context }
