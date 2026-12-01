/// Moves state from an old instance into a fresh one: Signal values by name, out of records and class instances.
module Ranvier.View.WebCore.Hmr.Transplant

open System
open System.Reflection
open Microsoft.FSharp.Reflection
open Ranvier

let private signalDef = typedefof<Signal<int>>

let isSignal (t: Type) =
    not (isNull t)
    && t.IsGenericType
    && t.GetGenericTypeDefinition () = signalDef

type Outcome =
    {
        mutable Copied: int
        mutable Converted: int
        Skipped: ResizeArray<string>
    }

    static member Create() =
        {
            Copied = 0
            Converted = 0
            Skipped = ResizeArray ()
        }

let private inst =
    BindingFlags.Instance
    ||| BindingFlags.Public
    ||| BindingFlags.NonPublic

let private peek (signalType: Type) (signal: obj) =
    match signalType.GetProperty ("Peek", inst) with
    | null -> signalType.GetProperty("Value", inst).GetValue signal
    | p -> p.GetValue signal

let private write (signalType: Type) (signal: obj) (value: obj) =
    signalType.GetProperty("Value", inst).SetValue(signal, value)

/// A value whose type came from another load context (or another FSI interaction) crosses as JSON.
let private convert (value: obj) (target: Type) : obj voption * bool =
    if isNull value then
        ValueSome null, false
    elif target.IsInstanceOfType value then
        ValueSome value, false
    else
        try
            let json = Text.Json.JsonSerializer.Serialize (value, value.GetType ())
            ValueSome (Text.Json.JsonSerializer.Deserialize (json, target)), true
        with _ ->
            ValueNone, false

/// A compiled `let count` or auto property is stored as `count@12` or `Total@`; the number is a line and changes across a reload.
let private memberName (name: string) =
    match name.IndexOf '@' with
    | -1 -> name
    | i -> name.Substring (0, i)

let private copySignal (outcome: Outcome) (owner: Type) (name: string) (oldType: Type) (oldSignal: obj) (nt: Type) (freshSignal: obj) =
    let value = peek oldType oldSignal

    match convert value (nt.GetGenericArguments().[0]) with
    | ValueSome v, converted ->
        write nt freshSignal v
        outcome.Copied <- outcome.Copied + 1

        if converted then
            outcome.Converted <- outcome.Converted + 1
    | ValueNone, _ -> outcome.Skipped.Add $"{owner.Name}.{name}"

/// Signal-typed fields (backing fields of `let` bindings included) and then properties, as name, type and reader.
let private signalMembers (t: Type) (instance: obj) =
    [
        for f in t.GetFields inst do
            if isSignal f.FieldType then
                yield memberName f.Name, f.FieldType, f.GetValue instance

        for p in t.GetProperties inst do
            if isSignal p.PropertyType && p.CanRead && p.GetIndexParameters().Length = 0 then
                yield memberName p.Name, p.PropertyType, p.GetValue instance
    ]

let copyInto (outcome: Outcome) (oldInst: obj) (fresh: obj) =
    if not (isNull oldInst || isNull fresh) then
        let ot, nt = oldInst.GetType (), fresh.GetType ()

        if
            FSharpType.IsRecord (ot, true)
            && FSharpType.IsRecord (nt, true)
        then
            let olds =
                FSharpType.GetRecordFields (ot, true)
                |> Array.map (fun p -> p.Name, p)
                |> dict

            for nf in FSharpType.GetRecordFields (nt, true) do
                if isSignal nf.PropertyType then
                    match olds.TryGetValue nf.Name with
                    | true, ofield when isSignal ofield.PropertyType ->
                        copySignal outcome nt nf.Name ofield.PropertyType (ofield.GetValue oldInst) nf.PropertyType (nf.GetValue fresh)
                    | _ -> ()
        else
            let olds = Collections.Generic.Dictionary<string, Type * obj> ()

            for name, t, v in signalMembers ot oldInst do
                olds.TryAdd (name, (t, v)) |> ignore

            // A signal reached by a field and by its property is one signal: copy it once.
            let written = Collections.Generic.HashSet<obj> HashIdentity.Reference

            for name, t, v in signalMembers nt fresh do
                match olds.TryGetValue name with
                | true, (oldType, oldSignal) when not (isNull v) && not (isNull oldSignal) && written.Add v ->
                    copySignal outcome nt name oldType oldSignal t v
                | _ -> ()
