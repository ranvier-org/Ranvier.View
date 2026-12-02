namespace Ranvier.Css.View

open System.Collections.Generic
open Ranvier.Css
open Ranvier.View

/// <summary>
/// The definitions of the classes <c>CssView</c> has put on elements in this process, in order of first application, as
/// Ranvier.Css.View's <c>AppliedStyles</c>. Thread-safe.
/// </summary>
module AppliedStyles =
    let private gate = obj ()
    let private names = HashSet<string>()
    let private log = ResizeArray<StyleDefinition>()

    /// <summary>Adds <c>definition</c> to the log, unless a class of its name is there.</summary>
    let record (definition: StyleDefinition) =
        lock gate (fun () ->
            if names.Add definition.ClassName then
                log.Add definition)

    /// <summary>The number of distinct classes applied so far.</summary>
    let count () =
        lock gate (fun () -> log.Count)

    /// <summary>The definitions applied after the first <c>count</c>, in order of first application.</summary>
    let after (count: int) : StyleDefinition list =
        lock gate (fun () -> [ for index in count .. log.Count - 1 -> log[index] ])

/// <summary>Template parts that apply classes.</summary>
module CssView =
    /// <summary>The class attribute of <c>definition</c>, which enters the log where the template builds its parts.</summary>
    let className (definition: StyleDefinition) : Part<'native, 'inst> =
        AppliedStyles.record definition
        TemplateParts.composableClass (TemplateParts.attribute "class" definition.ClassName)
