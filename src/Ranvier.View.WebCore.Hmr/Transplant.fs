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

let private signalFields (t: Type) =
    t.GetFields inst
    |> Array.filter (fun f -> isSignal f.FieldType)

let private signalProperties (t: Type) =
    t.GetProperties inst
    |> Array.filter (fun p ->
        isSignal p.PropertyType
        && p.CanRead
        && p.GetIndexParameters().Length = 0)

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
            let olds = Collections.Generic.Dictionary<string, Type * obj>()

            for f in signalFields ot do
                olds.TryAdd (memberName f.Name, (f.FieldType, f.GetValue oldInst))
                |> ignore

            // A signal reached by a field and by its property is one signal: copy it once.
            let written = Collections.Generic.HashSet<obj> HashIdentity.Reference
            let paired = Collections.Generic.HashSet<string>()

            let copyPair name (oldType, oldSignal) (t: Type) (v: obj) =
                if
                    not (isNull v)
                    && not (isNull oldSignal)
                    && written.Add v
                then
                    copySignal outcome nt name oldType oldSignal t v

            for f in signalFields nt do
                let name = memberName f.Name

                match olds.TryGetValue name with
                | true, old ->
                    paired.Add name |> ignore
                    copyPair name old f.FieldType (f.GetValue fresh)
                | _ -> ()

            // Getters are user code: read one only when no field carried its name, and let a throwing one skip.
            let oldProps =
                signalProperties ot
                |> Array.map (fun p -> memberName p.Name, p)
                |> dict

            for p in signalProperties nt do
                let name = memberName p.Name

                if not (paired.Contains name) then
                    match oldProps.TryGetValue name with
                    | true, op ->
                        try
                            copyPair name (op.PropertyType, op.GetValue oldInst) p.PropertyType (p.GetValue fresh)
                        with _ ->
                            outcome.Skipped.Add $"{nt.Name}.{name}"
                    | _ -> ()
