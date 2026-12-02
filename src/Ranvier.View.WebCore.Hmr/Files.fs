/// <summary>Reads of the files an editor saves while the host runs.</summary>
module internal Ranvier.View.WebCore.Hmr.Files

open System
open System.Collections.Generic
open System.IO
open System.Threading

/// <summary>
/// The text of the file <c>path</c>. The read shares the file with writers, with a rename and with a delete, so it
/// leaves an editor's save through; a read that another process's lock refuses is tried again for up to 100 ms.
/// </summary>
/// <exception cref="T:System.IO.FileNotFoundException">No file is at <c>path</c>.</exception>
/// <exception cref="T:System.IO.DirectoryNotFoundException">The folder of <c>path</c> is not on disk.</exception>
let readText (path: string) : string =
    let rec attempt (left: int) =
        try
            use stream =
                new FileStream (path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite ||| FileShare.Delete)

            use reader = new StreamReader (stream)
            reader.ReadToEnd ()
        with
        | :? FileNotFoundException
        | :? DirectoryNotFoundException -> reraise ()
        | :? IOException when left > 0 ->
            Thread.Sleep 5
            attempt (left - 1)

    attempt 20

/// <summary>
/// The texts of files as <c>readText</c> last read them, each with the write time and length the file had before the
/// read. A file whose write time and length are unchanged since then is not read again. A file written less than
/// <c>racy</c> before the read is read every time: a save of the same length within one tick of the file system's
/// clock keeps both. Not thread-safe.
/// </summary>
type internal ReadCache(racy: TimeSpan) =
    let known = Dictionary<string, struct (DateTime * int64 * string)>()

    /// <summary>The text of the file <c>path</c>, as <c>readText</c> gives it.</summary>
    /// <exception cref="T:System.IO.FileNotFoundException">No file is at <c>path</c>.</exception>
    /// <exception cref="T:System.IO.DirectoryNotFoundException">The folder of <c>path</c> is not on disk.</exception>
    member _.Text(path: string) : string =
        let now = DateTime.UtcNow
        let info = FileInfo path

        if not info.Exists then
            known.Remove path |> ignore
            readText path
        else
            let written = info.LastWriteTimeUtc
            let length = info.Length

            match known.TryGetValue path with
            | true, struct (w, l, text) when w = written && l = length -> text
            | _ ->
                let text = readText path

                if now - written >= racy then
                    known[path] <- struct (written, length, text)
                else
                    known.Remove path |> ignore

                text
