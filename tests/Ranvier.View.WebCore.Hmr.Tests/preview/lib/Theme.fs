/// A named stylesheet in the last file of the project, after every component's file.
module PreviewLib.Theme

/// The page's background colour.
let background = "rgb(10, 20, 30)"

/// The page's background, as CSS text.
let sheet () : string =
    "body { background-color: " + background + "; }"
