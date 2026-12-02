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
/// read. <c>Text</c> reads a file again only when its write time or length moved since; <c>Read</c> always reads it.
/// A file written less than <c>racy</c> before the read is read every time: a save of the same length within one tick
/// of the file system's clock keeps both. Not thread-safe.
/// </summary>
type internal ReadCache(racy: TimeSpan) =
    let known = Dictionary<string, struct (DateTime * int64 * string)>()

    // `now` and `info` are taken before the read: after a save during the read, the next `Text` reads the file again.
    let readAndKeep (path: string) (now: DateTime) (info: FileInfo) =
        if not info.Exists then
            known.Remove path |> ignore
            readText path
        else
            let written = info.LastWriteTimeUtc
            let length = info.Length
            let text = readText path

            if now - written >= racy then
                known[path] <- struct (written, length, text)
            else
                known.Remove path |> ignore

            text

    /// <summary>The text of the file <c>path</c>, as <c>readText</c> gives it.</summary>
    /// <exception cref="T:System.IO.FileNotFoundException">No file is at <c>path</c>.</exception>
    /// <exception cref="T:System.IO.DirectoryNotFoundException">The folder of <c>path</c> is not on disk.</exception>
    member _.Text(path: string) : string =
        let now = DateTime.UtcNow
        let info = FileInfo path

        match known.TryGetValue path with
        | true, struct (written, length, text) when
            info.Exists
            && info.LastWriteTimeUtc = written
            && info.Length = length
            ->
            text
        | _ -> readAndKeep path now info

    /// <summary>The text of the file <c>path</c>, read now as <c>readText</c> gives it, and kept as a read by <c>Text</c> is.</summary>
    /// <exception cref="T:System.IO.FileNotFoundException">No file is at <c>path</c>.</exception>
    /// <exception cref="T:System.IO.DirectoryNotFoundException">The folder of <c>path</c> is not on disk.</exception>
    member _.Read(path: string) : string =
        let now = DateTime.UtcNow
        readAndKeep path now (FileInfo path)
