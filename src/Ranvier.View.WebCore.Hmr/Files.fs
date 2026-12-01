/// <summary>Reads of the files an editor saves while the host runs.</summary>
module internal Ranvier.View.WebCore.Hmr.Files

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
                new FileStream (
                    path,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite
                    ||| FileShare.Delete
                )

            use reader = new StreamReader (stream)
            reader.ReadToEnd ()
        with
        | :? FileNotFoundException
        | :? DirectoryNotFoundException -> reraise ()
        | :? IOException when left > 0 ->
            Thread.Sleep 5
            attempt (left - 1)

    attempt 20
