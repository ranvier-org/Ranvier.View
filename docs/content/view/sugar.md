---
title: Sugar
---

`open Ranvier.View.Dsl` supplies lowercase tags (`button`, `div`, `span`, …) whose types double as their own attribute/event/prop accessors (`button.disabled`, `button.onClick`, `input.props.value`), plus `Part`, `Signal.map`, and typed helpers. It produces the same template tree, server HTML and mounted resources as the [explicit builder](templates.md#the-explicit-form).

The [view sugar README](https://github.com/ranvier-org/Ranvier.View.NET/blob/main/src/Ranvier.View/README.md) contains the full vocabulary, diagnostics and costs.

## Opening the DSL

```fsharp
open global.Ranvier
open Ranvier.View
open Ranvier.View.Dsl
```

`open Ranvier.View` brings in `TemplateBuilder` and `Component`, `open Ranvier.View.Dsl` brings in the element builders and helpers, and `global.Ranvier` brings in `Signal`, `Memo` and `Api`. Because attributes are static members on each tag type (`div.className "x"`) rather than top-level `Attrs`/`Props` bindings, `Ranvier.View.Dsl` does not collide with `Generated.Html.Authoring`:

- **A local value named like a tag shadows the tag.** `let p = "note"` followed by `p () { "x" }` fails with FS0003. One-letter tags (`a`, `b`, `i`, `p`, `q`, `s`, `u`) meet this most often.

`Ranvier.View.Dom.Generated.Html`, the [authored layer's](authored.md) module of the same tag
names, requires qualified access (`open` of it fails with FS0892). An alias,
`module H = Ranvier.View.Dom.Generated.Html`, compiles beside the sugar's tags.

See [Opening the sugar](https://github.com/ranvier-org/Ranvier.View.NET/blob/main/src/Ranvier.View/README.md#opening-the-sugar)
in the README.

## Tags

Each of the 112 HTML tags is a class named by its lowercase tag name. `base'` and `option'` take an
apostrophe, because `base` is an F# keyword and a generic `option` would shadow `'T option`.

| Form | Meaning |
| --- | --- |
| `div (parts) { children }` | An element. `()` for no parts, `{ }` for no children. |
| `input (parts)` | A void element. It takes no body: `input () { "x" }` fails with FS0708. |
| `"text"` in a body | Static text. |
| `fun i -> ...` in a body | A text binding; `text read` is the same. |
| `from (fun i -> i.Signal)` | A binding over one signal or memo, for text or a part. |
| `for`, `if` in a body | Static structure, evaluated once while the template is built. |

A tag's parts are typed by its DOM interface: `span (input.props.value "x")` fails with FS0041. A void
tag is yielded as it is inside a body; anywhere else that takes a view, such as a template root or the
content of `show`, write `(img (parts)).View`. A [component tag](components.md#a-component-as-a-tag)
is used the same way.
[Templates and bindings](templates.md) walks through each kind of part.

The 63 SVG tags `svg`, `g`, `path`, `circle`, `rect`, `filter`, `feGaussianBlur` and the others
create SVG elements under both commit modes. Eight take an apostrophe: `a'`, `script'`, `style'` and
`title'` beside the HTML tags, `text'` and `view'` beside the text and view slots, `set'` beside
FSharp.Core's `set`, and `use'`, an F# keyword. The obsolete `Ranvier.View.Sugar` keeps its first 20
SVG tags. See [SVG](motion-parts.md#svg) and [Element names](templates.md#element-names).

## The inference rule

Each lambda in a sugared template infers its instance type from its own body. A lambda that reads a
record field declared only by the instance's record needs no annotation; annotate the instance type on
a lambda that reads a class member (a `Signal`, a `Memo`, a class component) or a record label that a
later record also declares. A missing annotation is reported at the element (FS0001, FS0193 or FS0041).
The README's
[Inference rule](https://github.com/ranvier-org/Ranvier.View.NET/blob/main/src/Ranvier.View/README.md#inference-rule)
states the rule exactly, with a table of cases.

Inside `Component.define setup (fun t -> ...)`, `t.` members carry the instance type into their
lambdas and mix with free tags, which suits a view that would otherwise need many annotations.
`t.isolated`, `t.view`, `t.Unsafe` and `t.Document` are written the same way; see
[Explicit-only members](templates.md#explicit-only-members).

## Control flow and components

| Forms | Page |
| --- | --- |
| `forEach`, `forEachFixed`, `each` | [Lists and keyed rows](collections.md) |
| `show`, `showElse`, `matchWith`, `branch`, `armOf`, `arm` | [Conditional arms](arms.md) |
| `boundary` | [Boundaries](boundaries.md) |
| `Component.ofMembers`, `Component.template`, `Component.ofClass`, `Component.define` | [Components](components.md#declaration-styles) |
| `render`, `renderOf`, `ComponentTag` | [Components](components.md#child-components) |
| An `Mvu` per component | [Elmish components](elmish.md) |

Bind definitions with `let`; declaration helpers read `View` once, and row bindings receive only
the row instance. Follow the linked pages for examples and diagnostics.

## Costs

Every sugar form except `Component.ofClass` mounts the same owners, effects, listeners and DOM writes as
its explicit twin. The README's
[Costs](https://github.com/ranvier-org/Ranvier.View.NET/blob/main/src/Ranvier.View/README.md#costs)
section gives the bundle size of each style and the per-instance cost of `Component.ofClass`.
