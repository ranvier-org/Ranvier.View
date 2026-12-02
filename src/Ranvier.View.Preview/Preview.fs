namespace Ranvier.View.Preview

open Ranvier
open Ranvier.View.Template

/// <summary>A component and the props to mount it with.</summary>
type PreviewView =
    {
        Definition: TemplateComponent
        Props: obj
    }

/// <summary>What a preview's build function registers its knobs, logs and stylesheets with.</summary>
[<AbstractClass>]
type PreviewContext() =
    /// <summary>
    /// The signal of the knob at <c>path</c>, created from <c>initial</c> on first use. Writes by the editor reach it,
    /// and writes by the component reach the editor.
    /// </summary>
    abstract Signal<'T> : path: string * knob: Knob<'T> * initial: 'T -> Signal<'T>

    /// <summary>
    /// The value of the knob at <c>path</c>: <c>initial</c> until the editor sets it. A new value rebuilds the
    /// preview.
    /// </summary>
    abstract Value<'T> : path: string * knob: Knob<'T> * initial: 'T -> 'T

    /// <summary>
    /// Records a call of the function argument at <c>path</c>. The editor shows each of <c>args</c> as text in F#'s
    /// <c>%A</c> format.
    /// </summary>
    abstract Log: path: string * args: obj[] -> unit

    /// <summary>Registers the stylesheet <c>name</c>. <c>css</c> is read after each run.</summary>
    abstract Stylesheet: name: string * css: (unit -> string) -> unit

/// <summary>A previewable component: its key and the function that builds its view from a context.</summary>
type Preview =
    {
        Key: string
        Build: PreviewContext -> PreviewView
    }

module Preview =
    /// <summary>
    /// A preview of the component <c>key</c>, which <c>build</c> renders. A host opens a preview by its key.
    /// </summary>
    /// <remarks>
    /// The key of a module-level component or function is <c>Namespace.Module.name</c>, with the module's compiled name:
    /// <c>CounterModule</c> for a module that shares its scope with a type <c>Counter</c>. The key of a component type
    /// is the type's full name.
    /// </remarks>
    let create (key: string) (build: PreviewContext -> PreviewView) : Preview =
        { Key = key; Build = build }

    /// <summary>The view of <c>definition</c> mounted with <c>props</c>.</summary>
    let render (definition: Component<'props>) (props: 'props) : PreviewView =
        {
            Definition = definition :> TemplateComponent
            Props = box props
        }

    /// <summary>The view of an untyped <c>definition</c> mounted with <c>props</c>.</summary>
    let renderUntyped (definition: TemplateComponent) (props: obj) : PreviewView =
        {
            Definition = definition
            Props = props
        }
