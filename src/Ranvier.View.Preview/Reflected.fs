namespace Ranvier.View.Preview

// .NET only. Under Fable the file is its namespace declaration alone, which every file of a library needs.
#if !FABLE_COMPILER
open System
open System.Reflection
open System.Runtime.ExceptionServices
open System.Text.RegularExpressions
open Microsoft.FSharp.Reflection
open Ranvier
open Ranvier.View
open Ranvier.View.Template

/// <summary>
/// Reaches components, props types and values that a generated props file cannot name because they are private or
/// internal, through the type's full name.
/// </summary>
/// <remarks>
/// The preview host replaces <c>resolver</c> with one that sees the newest FSI interaction. Each function's
/// <c>typeName</c> is the full name of a compiled type or module, with <c>.</c> between a namespace, a module and its
/// members: <c>App.Cards.CardProps</c> for the type <c>CardProps</c> of the module <c>App.Cards</c>, and
/// <c>App.Cards</c> for that module's own values and functions. A module that shares its name with a type compiles with
/// the <c>Module</c> suffix, so its name is <c>App.CounterModule</c> beside a type <c>App.Counter</c>. A generic type
/// definition is refused: <c>Reflected</c> builds closed types only.
/// </remarks>
module Reflected =
    let private statics =
        BindingFlags.Static
        ||| BindingFlags.Public
        ||| BindingFlags.NonPublic

    let private instances =
        BindingFlags.Instance
        ||| BindingFlags.Public
        ||| BindingFlags.NonPublic

    let private shadowSuffix = Regex @"__hmr\d+"

    let private fsiPrefix = Regex @"^FSI_(\d+)\."

    let private shadowIndex = Regex @"__hmr(\d+)"

    /// <summary>
    /// The name of a type with what differs between compilations of the same source removed: nesting becomes
    /// <c>.</c>, a <c>__hmrN</c> shadow suffix goes, and so does a leading <c>FSI_nnnn.</c>.
    /// </summary>
    /// <remarks>Agrees with the host's <c>Reflect.normalizeTypeName</c>, which this package cannot reference.</remarks>
    let normalizeTypeName (name: string) =
        let name = shadowSuffix.Replace (name.Replace ('+', '.'), "")

        if name.StartsWith "FSI_" then
            match name.IndexOf '.' with
            | -1 -> name
            | i -> name.Substring (i + 1)
        else
            name

    let private safeTypes (assembly: Assembly) : Type[] =
        try
            assembly.GetTypes ()
        with
        | :? ReflectionTypeLoadException as e -> e.Types |> Array.filter (fun t -> not (isNull t))
        | _ -> [||]

    /// The FSI interaction number, then the shadow number; a compiled type with neither ranks below both.
    let private rank (t: Type) =
        let number (m: Match) =
            if m.Success then int m.Groups.[1].Value else -1

        number (fsiPrefix.Match t.FullName), number (shadowIndex.Match t.FullName)

    let private defaultResolver (name: string) : Type =
        let wanted = normalizeTypeName name
        let tail = wanted.Substring (wanted.LastIndexOf '.' + 1)

        let matches =
            AppDomain.CurrentDomain.GetAssemblies ()
            |> Array.mapi (fun index assembly ->
                safeTypes assembly
                |> Array.filter (fun t ->
                    not (isNull t.FullName)
                    && t.FullName.Contains tail
                    && normalizeTypeName t.FullName = wanted)
                |> Array.map (fun t -> t, index))
            |> Array.concat

        // The higher interaction wins whichever assembly holds it; the later-loaded assembly breaks ties.
        match matches with
        | [||] -> null
        | found ->
            found
            |> Array.maxBy (fun (t, index) -> rank t, index)
            |> fst

    /// <summary>
    /// The type with a full name, or <c>null</c> when no loaded type has it. By default it scans every loaded assembly
    /// for the types whose normalised name matches, and takes the one of the highest FSI interaction, then of the highest
    /// shadow number, then of the assembly loaded last. A compiled type has neither number and ranks below both.
    /// </summary>
    let mutable resolver: string -> Type = defaultResolver

    let private typeOf (typeName: string) : Type =
        match resolver typeName with
        | null -> raise (InvalidOperationException (sprintf "No loaded type is named %s" typeName))
        | t when t.ContainsGenericParameters ->
            raise (InvalidOperationException (sprintf "%s is generic, and Reflected builds only closed types" typeName))
        | t -> t

    /// Runs the member and raises its own exception rather than a TargetInvocationException.
    let private invoke (run: unit -> obj) : obj =
        try
            run ()
        with :? TargetInvocationException as e when not (isNull e.InnerException) ->
            ExceptionDispatchInfo.Capture(e.InnerException).Throw()
            null

    /// <summary>
    /// The value of the module-level value or static property <c>property</c> of the module or type <c>typeName</c>,
    /// public or not.
    /// </summary>
    let value (typeName: string) (property: string) : obj =
        let t = typeOf typeName

        match t.GetProperty (property, statics) with
        | null ->
            match t.GetField (property, statics) with
            | null -> raise (InvalidOperationException (sprintf "%s has no static value %s" typeName property))
            | field -> field.GetValue null
        | p -> invoke (fun () -> p.GetValue null)

    let private kindOf (value: obj) : string =
        if isNull value then "null" else value.GetType().Name

    [<Sealed; AbstractClass>]
    type private Probe =
        static member Take<'T>(_: 'T) : unit = ()

    /// Whether an argument of the type `t` takes `value` in a reflection call, as the members FSharp.Reflection calls take
    /// their arguments: a number that widens to `t`, and null, are taken.
    let private takes (t: Type) (value: obj) : bool =
        isNull value
        || t.IsInstanceOfType value
        || (try
                typeof<Probe>.GetMethod("Take", statics).MakeGenericMethod([| t |]).Invoke(null, [| value |])
                |> ignore

                true
            with _ ->
                false)

    /// What `make` builds from `values` for `fields`, the fields of `what`. FSharp.Reflection decides which values a
    /// field takes: a number that widens to the field's type, and null for a value type, are taken. Raises
    /// InvalidOperationException with the fields when their number differs, and with the first field that refuses its
    /// value when `make` throws.
    let private built (what: string) (fields: PropertyInfo[]) (values: obj[]) (make: unit -> obj) : obj =
        let listed =
            String.Join (
                ", ",
                fields
                |> Array.map (fun f -> sprintf "%s: %s" f.Name f.PropertyType.Name)
            )

        if fields.Length <> values.Length then
            raise (InvalidOperationException (sprintf "%s takes %d fields (%s), not %d" what fields.Length listed values.Length))

        try
            make ()
        with e ->
            let e =
                match e with
                | :? TargetInvocationException when not (isNull e.InnerException) -> e.InnerException
                | _ -> e

            match
                Array.zip fields values
                |> Array.tryFind (fun (field, value) -> not (takes field.PropertyType value))
            with
            | Some (field, value) ->
                raise (
                    InvalidOperationException (
                        sprintf "%s: the field %s is a %s, and the value given for it is a %s" what field.Name field.PropertyType.Name (kindOf value),
                        e
                    )
                )
            | None -> raise (InvalidOperationException (sprintf "%s takes the fields (%s): %s" what listed e.Message, e))

    /// <summary>
    /// The result of the function <c>name</c> of the module <c>typeName</c>, or of the static method of that name of a
    /// type, applied to <c>args</c>.
    /// </summary>
    let call (typeName: string) (name: string) (args: obj[]) : obj =
        let t = typeOf typeName

        let fits (m: MethodInfo) =
            let ps = m.GetParameters ()

            ps.Length = args.Length
            && Array.forall2 (fun (p: ParameterInfo) (a: obj) -> isNull a || p.ParameterType.IsInstanceOfType a) ps args

        match
            t.GetMethods statics
            |> Array.filter (fun m -> m.Name = name)
        with
        | [||] -> raise (InvalidOperationException (sprintf "%s has no static function %s" typeName name))
        | candidates ->
            match candidates |> Array.tryFind fits with
            | Some m -> invoke (fun () -> m.Invoke (null, args))
            | None ->
                let given = String.Join (", ", args |> Array.map kindOf)

                let signatures =
                    String.Join (
                        "; ",
                        candidates
                        |> Array.map (fun m ->
                            sprintf
                                "%s(%s)"
                                name
                                (String.Join (
                                    ", ",
                                    m.GetParameters ()
                                    |> Array.map (fun p -> p.ParameterType.Name)
                                )))
                    )

                raise (InvalidOperationException (sprintf "%s has no %s(%s); it has %s" typeName name given signatures))

    /// <summary>A record of the record type <c>typeName</c> with the field values <c>fields</c>, in declaration order.</summary>
    /// <exception cref="T:System.InvalidOperationException">
    /// No loaded type has the name, the type is not a record, or <c>fields</c> do not fit its fields; the message lists
    /// the fields the record takes.
    /// </exception>
    let record (typeName: string) (fields: obj[]) : obj =
        let t = typeOf typeName

        if not (FSharpType.IsRecord (t, true)) then
            raise (InvalidOperationException (sprintf "%s is not a record type" typeName))

        built typeName (FSharpType.GetRecordFields (t, true)) fields (fun () -> FSharpValue.MakeRecord (t, fields, true))

    /// <summary>The case <c>case</c> of the union type <c>typeName</c> with the field values <c>fields</c>.</summary>
    /// <exception cref="T:System.InvalidOperationException">
    /// No loaded type has the name, the type is not a union or has no such case, or <c>fields</c> do not fit the case's
    /// fields; the message lists the cases, or the fields the case takes.
    /// </exception>
    let union (typeName: string) (case: string) (fields: obj[]) : obj =
        let t = typeOf typeName

        if not (FSharpType.IsUnion (t, true)) then
            raise (InvalidOperationException (sprintf "%s is not a union type" typeName))

        let cases = FSharpType.GetUnionCases (t, true)

        match cases |> Array.tryFind (fun c -> c.Name = case) with
        | Some c -> built (sprintf "the case %s of %s" case typeName) (c.GetFields ()) fields (fun () -> FSharpValue.MakeUnion (c, fields, true))
        | None ->
            let listed = String.Join (", ", cases |> Array.map (fun c -> c.Name))
            raise (InvalidOperationException (sprintf "%s has no case %s; its cases are %s" typeName case listed))

    [<Sealed; AbstractClass>]
    type private Maker<'T> =
        static member Signal(initial: obj) : obj =
            box (Api.createSignal (unbox<'T> initial))

    /// <summary>
    /// A signal holding <c>initial</c> whose value type is the type <c>typeName</c>. Call it inside a graph and an
    /// owner.
    /// </summary>
    let signal (typeName: string) (initial: obj) : obj =
        let maker = typedefof<Maker<_>>.MakeGenericType(typeOf typeName)
        invoke (fun () -> maker.GetMethod("Signal", statics).Invoke(null, [| initial |]))

    [<Sealed; AbstractClass>]
    type private Definer<'props, 'inst> =
        static member Define(create: Func<Setup, obj, obj>, view: obj) : TemplateComponent =
            Component.define (fun setup (props: 'props) -> unbox<'inst>(create.Invoke (setup, box props))) (fun _ -> unbox<TemplateView<'inst>> view)
            :> TemplateComponent

    let private viewOf (t: Type) : obj =
        match t.GetProperty ("View", statics) with
        | null -> raise (InvalidOperationException (sprintf "%s has no static View" t.FullName))
        | p ->
            if
                p.PropertyType
                <> typedefof<TemplateView<_>>.MakeGenericType t
            then
                raise (InvalidOperationException (sprintf "%s.View is a %s, not a TemplateView<%s>" t.FullName p.PropertyType.Name t.Name))

            invoke (fun () -> p.GetValue null)

    let private define (t: Type) (propsType: Type) (create: Func<Setup, obj, obj>) : TemplateComponent =
        let definer = typedefof<Definer<_, _>>.MakeGenericType(propsType, t)
        let view = viewOf t
        invoke (fun () -> definer.GetMethod("Define", statics).Invoke(null, [| box create; view |])) :?> TemplateComponent

    let private takesSetup (ps: ParameterInfo[]) =
        ps.Length = 2
        && ps.[0].ParameterType = typeof<Setup>

    /// <summary>
    /// The component of the type <c>typeName</c>, which has a static <c>Create</c> from a setup and props and a static
    /// <c>View</c>, built as <c>Component.ofMembers</c> builds it.
    /// </summary>
    let ofMembers (typeName: string) : TemplateComponent =
        let t = typeOf typeName

        match
            t.GetMethods statics
            |> Array.tryFind (fun m ->
                m.Name = "Create"
                && takesSetup (m.GetParameters ()))
        with
        | None -> raise (InvalidOperationException (sprintf "%s has no static Create (Setup, props)" typeName))
        | Some create ->
            let make (setup: Setup) (props: obj) =
                invoke (fun () -> create.Invoke (null, [| box setup; props |]))

            define t (create.GetParameters().[1].ParameterType) (Func<_, _, _> make)

    /// <summary>
    /// The component of the type <c>typeName</c>, which has a constructor from a setup and props and a static
    /// <c>View</c>, built as <c>Component.ofClass</c> builds it.
    /// </summary>
    let ofClass (typeName: string) : TemplateComponent =
        let t = typeOf typeName

        match
            t.GetConstructors instances
            |> Array.tryFind (fun c -> takesSetup (c.GetParameters ()))
        with
        | None -> raise (InvalidOperationException (sprintf "%s has no constructor (Setup, props)" typeName))
        | Some ctor ->
            let make (setup: Setup) (props: obj) =
                invoke (fun () -> ctor.Invoke [| box setup; props |])

            define t (ctor.GetParameters().[1].ParameterType) (Func<_, _, _> make)
#endif
