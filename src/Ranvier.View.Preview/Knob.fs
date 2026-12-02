namespace Ranvier.View.Preview

open System.Text
open Ranvier

/// <summary>
/// A knob of a previewed component: how a value is shown in the editor and how it travels as text.
/// </summary>
/// <remarks>
/// <c>Kind</c> is the kind the editor shows a control for. <c>Item</c> is the kind of the element of an
/// <c>option</c> or a <c>list</c>, and null for any other. <c>Choices</c> are the names of a <c>choice</c> knob. The
/// codec text is JSON.
/// </remarks>
type Knob<'T> =
    {
        Kind: string
        Item: string
        Choices: string[]
        Codec: JournalCodec<'T>
    }

/// <summary>The JSON text of knob values. It compiles on .NET and under Fable, so it uses no JSON library.</summary>
module internal KnobJson =
    let private hex = "0123456789abcdef"

    let private isSpace (c: char) =
        c = ' ' || c = '\t' || c = '\n' || c = '\r'

    let private isDigit (c: char) =
        c >= '0' && c <= '9'

    let private isHigh (c: char) =
        Operators.int c >= 0xD800
        && Operators.int c <= 0xDBFF

    let private isLow (c: char) =
        Operators.int c >= 0xDC00
        && Operators.int c <= 0xDFFF

    /// <summary>The text without its leading and trailing JSON whitespace.</summary>
    let trim (text: string) : string =
        let mutable first = 0
        let mutable last = text.Length

        while first < last && isSpace text.[first] do
            first <- first + 1

        while last > first && isSpace text.[last - 1] do
            last <- last - 1

        text.Substring (first, last - first)

    let private skipSpaces (text: string) (from: int) : int =
        let mutable i = from

        while i < text.Length && isSpace text.[i] do
            i <- i + 1

        i

    /// <summary>The JSON string of the text. A lone surrogate is escaped so that it survives a UTF-8 round trip.</summary>
    let quote (text: string) : string =
        let sb = StringBuilder (text.Length + 2)
        sb.Append '"' |> ignore
        let mutable i = 0

        while i < text.Length do
            let c = text.[i]
            let code = Operators.int c

            if c = '"' then
                sb.Append "\\\"" |> ignore
            elif c = '\\' then
                sb.Append "\\\\" |> ignore
            elif c = '\n' then
                sb.Append "\\n" |> ignore
            elif c = '\r' then
                sb.Append "\\r" |> ignore
            elif c = '\t' then
                sb.Append "\\t" |> ignore
            elif c = '\b' then
                sb.Append "\\b" |> ignore
            elif c = '\012' then
                sb.Append "\\f" |> ignore
            elif
                isHigh c
                && i + 1 < text.Length
                && isLow text.[i + 1]
            then
                sb.Append(c).Append(text.[i + 1]) |> ignore
                i <- i + 1
            elif code < 0x20 || isHigh c || isLow c then
                sb
                    .Append("\\u")
                    .Append(hex.[(code >>> 12) &&& 15])
                    .Append(hex.[(code >>> 8) &&& 15])
                    .Append(hex.[(code >>> 4) &&& 15])
                    .Append(hex.[code &&& 15])
                |> ignore
            else
                sb.Append c |> ignore

            i <- i + 1

        sb.Append '"' |> ignore
        sb.ToString ()

    let private hexValue (c: char) : int =
        if c >= '0' && c <= '9' then
            Operators.int c - Operators.int '0'
        elif c >= 'a' && c <= 'f' then
            Operators.int c - Operators.int 'a' + 10
        elif c >= 'A' && c <= 'F' then
            Operators.int c - Operators.int 'A' + 10
        else
            -1

    /// <summary>
    /// Reads the JSON string whose opening quote is at <c>start</c>, and returns its text and the index after the
    /// closing quote.
    /// </summary>
    let readString (text: string) (start: int) : Result<string * int, string> =
        let sb = StringBuilder ()
        let mutable i = start + 1
        let mutable failure: string = null
        let mutable finished = false

        while isNull failure && not finished do
            if i >= text.Length then
                failure <- "The string is not closed."
            else
                let c = text.[i]

                if c = '"' then
                    finished <- true
                    i <- i + 1
                elif c = '\\' then
                    if i + 1 >= text.Length then
                        failure <- "The string ends in a backslash."
                    else
                        let e = text.[i + 1]
                        i <- i + 2

                        match e with
                        | '"' -> sb.Append '"' |> ignore
                        | '\\' -> sb.Append '\\' |> ignore
                        | '/' -> sb.Append '/' |> ignore
                        | 'b' -> sb.Append '\b' |> ignore
                        | 'f' -> sb.Append '\012' |> ignore
                        | 'n' -> sb.Append '\n' |> ignore
                        | 'r' -> sb.Append '\r' |> ignore
                        | 't' -> sb.Append '\t' |> ignore
                        | 'u' ->
                            if i + 4 > text.Length then
                                failure <- "The \\u escape is short."
                            else
                                let h0 = hexValue text.[i]
                                let h1 = hexValue text.[i + 1]
                                let h2 = hexValue text.[i + 2]
                                let h3 = hexValue text.[i + 3]

                                if h0 < 0 || h1 < 0 || h2 < 0 || h3 < 0 then
                                    failure <- "The \\u escape is not four hex digits."
                                else
                                    sb.Append (Operators.char ((h0 <<< 12) ||| (h1 <<< 8) ||| (h2 <<< 4) ||| h3))
                                    |> ignore

                                    i <- i + 4
                        | _ -> failure <- "The escape \\" + string e + " is not JSON."
                elif Operators.int c < 0x20 then
                    failure <- "The string holds a control character."
                else
                    sb.Append c |> ignore
                    i <- i + 1

        if isNull failure then
            Result.Ok (sb.ToString (), i)
        else
            Result.Error failure

    /// <summary>The index after the JSON value that starts at <c>start</c>, which is not whitespace.</summary>
    let private skipValue (text: string) (start: int) : Result<int, string> =
        let c = text.[start]

        if c = '"' then
            readString text start |> Result.map snd
        elif c = '[' then
            let mutable depth = 0
            let mutable i = start
            let mutable failure: string = null
            let mutable finished = false

            while isNull failure && not finished do
                if i >= text.Length then
                    failure <- "The array is not closed."
                else
                    let d = text.[i]

                    if d = '"' then
                        match readString text i with
                        | Result.Ok (_, next) -> i <- next
                        | Result.Error m -> failure <- m
                    else
                        if d = '[' then
                            depth <- depth + 1
                        elif d = ']' then
                            depth <- depth - 1

                        i <- i + 1

                        if depth = 0 then
                            finished <- true

            if isNull failure then Result.Ok i else Result.Error failure
        elif c = '{' then
            Result.Error "The array holds a JSON object, which no knob takes."
        else
            let mutable i = start

            while i < text.Length
                  && text.[i] <> ','
                  && text.[i] <> ']'
                  && not (isSpace text.[i]) do
                i <- i + 1

            Result.Ok i

    /// <summary>The elements of a JSON array as their text, or why the text is not an array.</summary>
    let splitArray (text: string) : Result<string[], string> =
        let text = trim text

        if
            text.Length < 2
            || text.[0] <> '['
            || text.[text.Length - 1] <> ']'
        then
            Result.Error "The text is not a JSON array."
        else
            let items = ResizeArray<string>()
            let mutable i = skipSpaces text 1
            let mutable failure: string = null
            let mutable finished = false

            if i = text.Length - 1 then
                finished <- true

            while isNull failure && not finished do
                if i >= text.Length - 1 then
                    failure <- "The array has a missing element."
                else
                    match skipValue text i with
                    | Result.Error m -> failure <- m
                    | Result.Ok stop ->
                        if stop = i then
                            failure <- "The array has a missing element."
                        else
                            items.Add (text.Substring (i, stop - i))
                            let next = skipSpaces text stop

                            if next = text.Length - 1 then
                                finished <- true
                            elif next < text.Length - 1 && text.[next] = ',' then
                                i <- skipSpaces text (next + 1)
                            else
                                failure <- "The array elements are not separated by commas."

            if isNull failure then
                Result.Ok (items.ToArray ())
            else
                Result.Error failure

    /// <summary>The array text of the element texts.</summary>
    let joinArray (items: string seq) : string =
        "[" + String.concat "," items + "]"

    /// <summary>
    /// What a number token is: 0 for not a JSON number, 1 for an integer without a fraction or exponent, 2 for any
    /// other JSON number.
    /// </summary>
    let numberShape (token: string) : int =
        let mutable i = 0
        let n = token.Length

        if i < n && token.[i] = '-' then
            i <- i + 1

        if i >= n || not (isDigit token.[i]) then
            0
        else
            if token.[i] = '0' then
                i <- i + 1
            else
                while i < n && isDigit token.[i] do
                    i <- i + 1

            let mutable shape = 1
            let mutable valid = true

            if i < n && token.[i] = '.' then
                shape <- 2
                i <- i + 1

                if i >= n || not (isDigit token.[i]) then
                    valid <- false

                while i < n && isDigit token.[i] do
                    i <- i + 1

            if
                valid
                && i < n
                && (token.[i] = 'e' || token.[i] = 'E')
            then
                shape <- 2
                i <- i + 1

                if i < n && (token.[i] = '+' || token.[i] = '-') then
                    i <- i + 1

                if i >= n || not (isDigit token.[i]) then
                    valid <- false

                while i < n && isDigit token.[i] do
                    i <- i + 1

            if valid && i = n then shape else 0

    let intText (value: int) : string =
        Operators.string value

    let tryInt (text: string) : int voption =
        let token = trim text

        if numberShape token <> 1 then
            ValueNone
        else
#if FABLE_COMPILER
            match System.Int32.TryParse token with
            | true, value -> ValueSome value
            | _ -> ValueNone
#else
            match System.Int32.TryParse (token, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture) with
            | true, value -> ValueSome value
            | _ -> ValueNone
#endif

    /// <summary>A finite float is a JSON number. NaN and the infinities are the strings of their names.</summary>
    let floatText (value: float) : string =
        if System.Double.IsNaN value then
            quote "NaN"
        elif System.Double.IsPositiveInfinity value then
            quote "Infinity"
        elif System.Double.IsNegativeInfinity value then
            quote "-Infinity"
        else
#if FABLE_COMPILER
            Operators.string value
#else
            value.ToString ("R", System.Globalization.CultureInfo.InvariantCulture)
#endif

    let private tryFloatToken (token: string) : float voption =
        if numberShape token = 0 then
            ValueNone
        else
#if FABLE_COMPILER
            match System.Double.TryParse token with
            | true, value -> ValueSome value
            | _ -> ValueNone
#else
            match System.Double.TryParse (token, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture) with
            | true, value when not (System.Double.IsInfinity value) -> ValueSome value
            | _ -> ValueNone
#endif

    let tryFloat (text: string) : float voption =
        let token = trim text

        if token.Length > 0 && token.[0] = '"' then
            match readString token 0 with
            | Result.Ok ("NaN", stop) when stop = token.Length -> ValueSome nan
            | Result.Ok ("Infinity", stop) when stop = token.Length -> ValueSome infinity
            | Result.Ok ("-Infinity", stop) when stop = token.Length -> ValueSome -infinity
            | _ -> ValueNone
        else
            tryFloatToken token

    let decimalText (value: decimal) : string =
#if FABLE_COMPILER
        Operators.string value
#else
        value.ToString (System.Globalization.CultureInfo.InvariantCulture)
#endif

    let tryDecimal (text: string) : decimal voption =
        let token = trim text

        if numberShape token = 0 then
            ValueNone
        else
#if FABLE_COMPILER
            match System.Decimal.TryParse token with
            | true, value -> ValueSome value
            | _ -> ValueNone
#else
            match System.Decimal.TryParse (token, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture) with
            | true, value -> ValueSome value
            | _ -> ValueNone
#endif

    /// <summary>The string a JSON string literal holds, or why the text is not one.</summary>
    let tryString (text: string) : Result<string, string> =
        let token = trim text

        if token.Length = 0 || token.[0] <> '"' then
            Result.Error "The text is not a JSON string."
        else
            match readString token 0 with
            | Result.Ok (value, stop) when stop = token.Length -> Result.Ok value
            | Result.Ok _ -> Result.Error "The text has content after the string."
            | Result.Error m -> Result.Error m

/// <summary>The knobs of the previewed value kinds.</summary>
/// <remarks>
/// Their codec text is JSON: <c>3</c>, <c>"a"</c>, <c>true</c>, <c>null</c> for <c>None</c> and <c>[1,2]</c>. A
/// <c>float</c> that is NaN or an infinity is the string <c>"NaN"</c>, <c>"Infinity"</c> or <c>"-Infinity"</c>. An
/// <c>option</c> cannot tell <c>Some None</c> from <c>None</c>: both are <c>null</c>.
/// </remarks>
[<RequireQualifiedAccess>]
module Knob =
    let private make kind item choices name encode decode : Knob<'T> =
        {
            Kind = kind
            Item = item
            Choices = choices
            Codec =
                {
                    Name = name
                    Version = 1
                    Encode = encode
                    Decode = decode
                }
        }

    let private wrong (what: string) (text: string) : Result<'T, string> =
        Result.Error (
            "The text "
            + KnobJson.quote text
            + " is not "
            + what
            + "."
        )

    /// <summary>A <c>int</c> knob.</summary>
    let int: Knob<int> =
        make "int" null [||] "int" KnobJson.intText (fun text ->
            match KnobJson.tryInt text with
            | ValueSome value -> Result.Ok value
            | ValueNone -> wrong "an int" text)

    /// <summary>A <c>float</c> knob.</summary>
    let float: Knob<float> =
        make "float" null [||] "float" KnobJson.floatText (fun text ->
            match KnobJson.tryFloat text with
            | ValueSome value -> Result.Ok value
            | ValueNone -> wrong "a float" text)

    /// <summary>A <c>decimal</c> knob.</summary>
    let decimal: Knob<decimal> =
        make "decimal" null [||] "decimal" KnobJson.decimalText (fun text ->
            match KnobJson.tryDecimal text with
            | ValueSome value -> Result.Ok value
            | ValueNone -> wrong "a decimal" text)

    /// <summary>A <c>string</c> knob. Its text is a JSON string: <c>"red"</c> with its quotes, not <c>red</c>.</summary>
    let string: Knob<string> =
        make "string" null [||] "string" KnobJson.quote (fun text ->
            match KnobJson.tryString text with
            | Result.Ok value -> Result.Ok value
            | Result.Error reason ->
                let token = KnobJson.trim text

                if token.Length > 0 && token.[0] = '"' then
                    Result.Error (
                        "The text "
                        + KnobJson.quote text
                        + " is not a JSON string: "
                        + reason
                    )
                else
                    Result.Error (
                        "The text "
                        + KnobJson.quote text
                        + " is not a JSON string. A knob's value is JSON text, which for this text is "
                        + KnobJson.quote (KnobJson.quote token)
                        + "."
                    ))

    /// <summary>A <c>bool</c> knob.</summary>
    let bool: Knob<bool> =
        make "bool" null [||] "bool" (fun value -> if value then "true" else "false") (fun text ->
            match KnobJson.trim text with
            | "true" -> Result.Ok true
            | "false" -> Result.Ok false
            | _ -> wrong "a bool" text)

    /// <summary>A <c>char</c> knob. Its text is a JSON string of one character.</summary>
    let char: Knob<char> =
        make "char" null [||] "char" (fun value -> KnobJson.quote (System.String (value, 1))) (fun text ->
            match KnobJson.tryString text with
            | Result.Ok value when value.Length = 1 -> Result.Ok value.[0]
            | _ -> wrong "a one-character string" text)

    /// <summary>A knob of one of <c>names</c>, such as the cases of a union without fields. Its text is a JSON string.</summary>
    let cases (names: string[]) : Knob<string> =
        make "choice" null names "choice" KnobJson.quote (fun text ->
            match KnobJson.tryString text with
            | Result.Ok value when Array.contains value names -> Result.Ok value
            | _ -> wrong "one of the choices" text)

    /// <summary>A knob of an option of <c>item</c>. <c>None</c> is <c>null</c>.</summary>
    let option (item: Knob<'T>) : Knob<'T option> =
        make
            "option"
            item.Kind
            item.Choices
            ("option<" + item.Codec.Name + ">")
            (fun value ->
                match value with
                | Some inner -> item.Codec.Encode inner
                | None -> "null")
            (fun text ->
                if KnobJson.trim text = "null" then
                    Result.Ok None
                else
                    item.Codec.Decode text |> Result.map Some)

    let private decodeItems (item: Knob<'T>) (text: string) : Result<'T[], string> =
        match KnobJson.splitArray text with
        | Result.Error m -> Result.Error m
        | Result.Ok parts ->
            let values = ResizeArray<'T>()
            let mutable failure: string = null
            let mutable i = 0

            while isNull failure && i < parts.Length do
                match item.Codec.Decode parts.[i] with
                | Result.Ok value -> values.Add value
                | Result.Error m -> failure <- "Element " + Operators.string i + ": " + m

                i <- i + 1

            if isNull failure then
                Result.Ok (values.ToArray ())
            else
                Result.Error failure

    /// <summary>A knob of a list of <c>item</c>.</summary>
    let list (item: Knob<'T>) : Knob<'T list> =
        make
            "list"
            item.Kind
            item.Choices
            ("list<" + item.Codec.Name + ">")
            (fun values -> KnobJson.joinArray (List.map item.Codec.Encode values))
            (fun text -> decodeItems item text |> Result.map List.ofArray)

    /// <summary>A knob of an array of <c>item</c>. It shows as a <c>list</c>.</summary>
    let array (item: Knob<'T>) : Knob<'T[]> =
        make
            "list"
            item.Kind
            item.Choices
            ("array<" + item.Codec.Name + ">")
            (fun values -> KnobJson.joinArray (Array.map item.Codec.Encode values))
            (decodeItems item)

    /// <summary>
    /// A knob shown as text. Its encode is <c>sprintf "%A"</c>, which is not JSON and spans several lines for a large
    /// value, and its decode always fails, so the editor cannot set it.
    /// </summary>
    let readOnly<'T> () : Knob<'T> =
        make "readonly" null [||] "readonly" (fun value -> sprintf "%A" value) (fun text -> Result.Error "A read-only knob cannot be set.")
