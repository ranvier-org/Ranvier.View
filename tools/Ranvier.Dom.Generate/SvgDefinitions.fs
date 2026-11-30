/// The SVG 2 element and attribute definitions of w3c/svgwg, resolved as the SVG 2 build resolves them
/// (tools/svg2-build/svgdefs.py at the pinned commit).
module RanvierSvgDefinitions

open System
open System.Collections.Generic
open System.IO
open System.Security.Cryptography
open System.Text
open System.Text.Json
open System.Text.RegularExpressions
open System.Xml.Linq

/// An attribute of an element and the attribute category that supplies it, if any.
type Attribute =
    {
        Name: string
        Category: string option
    }

type Element =
    {
        Name: string
        /// The category, element-scoped common, named common and specific attributes, in that order, each once.
        Attributes: Attribute list
        /// The element's own presentation attributes for the geometry properties.
        Geometry: string list
        /// True for an element in the presentation attribute category.
        Presentation: bool
        /// Referenced attribute categories and named common attributes without a definition in the files, as (kind, name).
        Unresolved: (string * string) list
    }

type Definitions =
    {
        Commit: string
        /// Each file's upstream path and SHA-256, in the build's order.
        Files: (string * string) list
        Elements: IReadOnlyDictionary<string, Element>
        /// The presentation attribute names shared by every element in the presentation category. A property presented
        /// by a common attribute (path-length by pathLength) is left to the elements that take that attribute.
        Presentation: string list
    }

let private local = XNamespace.Get "http://mcc.id.au/ns/local"

/// Splits a comma-separated list as utils.splitList does, dropping the empty name left by a trailing comma.
let private splitList (value: string) =
    if String.IsNullOrEmpty value then
        []
    else
        Regex.Split (value, @",\s*")
        |> Array.filter (fun name -> name <> "")
        |> List.ofArray

let private value (name: string) (node: XElement) =
    match node.Attribute (XName.Get name) with
    | null -> null
    | attribute -> attribute.Value

let private gitBlob (bytes: byte array) =
    let header = Encoding.ASCII.GetBytes $"blob {bytes.Length}\000"

    SHA1.HashData (Array.append header bytes)
    |> Convert.ToHexStringLower

type private Raw =
    {
        Categories: string list
        Common: string list
        Geometry: string list
        Specific: string list
    }

/// Loads the files listed in <c>sources.json</c> of the directory, rejecting any file whose bytes differ from the pinned
/// upstream blob.
let load (directory: string) : Definitions =
    use manifest =
        JsonDocument.Parse (File.ReadAllBytes (Path.Combine (directory, "sources.json")))

    let root = manifest.RootElement

    if root.GetProperty("schemaVersion").GetInt32() <> 1 then
        invalidOp "Unsupported SVG definitions manifest schema"

    let files =
        [
            for entry in root.GetProperty("files").EnumerateArray() ->
                entry.GetProperty("file").GetString(),
                entry.GetProperty("path").GetString(),
                entry.GetProperty("blob").GetString(),
                entry.GetProperty("sha256").GetString()
        ]

    let elements = Dictionary<string, Raw>()
    let categories = Dictionary<string, string list * string list>()
    let scoped = ResizeArray<string * Set<string>>()
    let common = HashSet<string>()
    let presentedBy = HashSet<string>()

    // A name defined in two files takes the first listed file's definition, as in definitions.js.
    for file, path, blob, sha256 in List.rev files do
        let bytes = File.ReadAllBytes (Path.Combine (directory, file))

        if
            Convert.ToHexStringLower (SHA256.HashData bytes)
            <> sha256
            || gitBlob bytes <> blob
        then
            invalidOp $"SVG definitions hash mismatch: {path}"

        use stream = new MemoryStream (bytes)
        let document = XDocument.Load stream

        for element in document.Root.Elements (local + "element") do
            elements[value "name" element] <-
                {
                    Categories = splitList (value "attributecategories" element)
                    Common = splitList (value "attributes" element)
                    Geometry = splitList (value "geometryproperties" element)
                    Specific =
                        [
                            for attribute in element.Elements (local + "attribute") -> value "name" attribute
                        ]
                }

        for attribute in document.Root.Elements (local + "attribute") do
            match value "elements" attribute with
            | null -> common.Add (value "name" attribute) |> ignore
            | names -> scoped.Add (value "name" attribute, set (splitList names))

            match value "presentationattribute" attribute with
            | null -> ()
            | property -> presentedBy.Add property |> ignore

        for category in document.Root.Elements (local + "attributecategory") do
            categories[value "name" category] <-
                [
                    for attribute in category.Elements (local + "attribute") -> value "name" attribute
                ],
                splitList (value "presentationattributes" category)

    let presentation =
        match categories.TryGetValue "presentation" with
        | true, (_, names) when not names.IsEmpty -> names |> List.filter (presentedBy.Contains >> not)
        | _ -> invalidOp "The SVG definitions define no presentation attributes"

    let resolve (name: string) (raw: Raw) =
        let attributes = ResizeArray<Attribute>()
        let unresolved = ResizeArray<string * string>()

        let add attribute category =
            if not (attributes.Exists (fun existing -> existing.Name = attribute)) then
                attributes.Add
                    {
                        Name = attribute
                        Category = category
                    }

        for category in raw.Categories do
            match categories.TryGetValue category with
            | true, (names, _) ->
                for attribute in names do
                    add attribute (Some category)
            | false, _ -> unresolved.Add ("category", category)

        for attribute, owners in scoped do
            if owners.Contains name then
                add attribute None

        // A named common attribute already supplied by an element-scoped attribute is resolved (text's lengthAdjust,
        // feBlend's in).
        for attribute in raw.Common do
            if common.Contains attribute then
                add attribute None
            elif not (attributes.Exists (fun existing -> existing.Name = attribute)) then
                unresolved.Add ("attribute", attribute)

        for attribute in raw.Specific do
            add attribute None

        {
            Name = name
            Attributes = List.ofSeq attributes
            Geometry = raw.Geometry
            Presentation = List.contains "presentation" raw.Categories
            Unresolved = List.ofSeq unresolved
        }

    {
        Commit = root.GetProperty("commit").GetString()
        Files =
            files
            |> List.map (fun (_, path, _, sha256) -> path, sha256)
        Elements =
            elements
            |> Seq.map (fun pair -> KeyValuePair (pair.Key, resolve pair.Key pair.Value))
            |> Dictionary
        Presentation = presentation
    }
