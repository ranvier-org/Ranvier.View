namespace Ranvier.Css

/// <summary>A rule: a selector and its declarations, in order.</summary>
type Rule =
    {
        Selector: string
        Declarations: (string * string) list
    }

/// <summary>A class and its rules, as Ranvier.Css's <c>StyleDefinition</c>.</summary>
type StyleDefinition = { ClassName: string; Rules: Rule list }

/// <summary>The CSS text of rules, as Ranvier.Css's <c>Stylesheet</c> renders it.</summary>
module Stylesheet =
    /// <summary>The CSS text of <c>rules</c>: one line per rule, <c>selector { property: value; }</c>.</summary>
    let render (rules: Rule seq) : string =
        rules
        |> Seq.map (fun rule ->
            let body =
                rule.Declarations
                |> List.map (fun (property, value) -> $"{property}: {value};")
                |> String.concat " "

            $"{rule.Selector} {{ {body} }}")
        |> String.concat "\n"

/// <summary>Classes named by their content, as a <c>styles { }</c> application names one.</summary>
module Style =
    /// <summary>The class of <c>declarations</c>, named <c>s</c> and the FNV-1a hash of their text in hexadecimal.</summary>
    let create (declarations: (string * string) list) : StyleDefinition =
        let text =
            declarations
            |> List.map (fun (property, value) -> $"{property}:{value}")
            |> String.concat ";"

        let mutable hash = 2166136261u

        for c in text do
            hash <- (hash ^^^ uint32 c) * 16777619u

        let name = $"s{hash:x8}"

        {
            ClassName = name
            Rules =
                [
                    {
                        Selector = "." + name
                        Declarations = declarations
                    }
                ]
        }
