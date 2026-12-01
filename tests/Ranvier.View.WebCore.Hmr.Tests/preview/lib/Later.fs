/// A later file whose type uses the counter's props type.
module PreviewLib.Later

open PreviewLib.Counter

type Pair =
    {
        Left: CounterProps
        Right: CounterProps
    }

let labels (pair: Pair) =
    pair.Left.Label + "/" + pair.Right.Label
