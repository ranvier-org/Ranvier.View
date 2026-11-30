module Ranvier.View.Dom.DomEvents

open Ranvier.View
#if FABLE_COMPILER
open Fable.Core
#endif

/// <summary>Adds a direct event listener and returns its removal.</summary>
#if FABLE_COMPILER
[<Emit("((node, name, handler) => { node.addEventListener(name, handler); return () => node.removeEventListener(name, handler); })($0, $1, $2)")>]
let listenDirect (node: obj) (eventName: string) (handler: obj -> unit) : unit -> unit = jsNative
#else
let listenDirect (node: obj) (eventName: string) (handler: obj -> unit) : unit -> unit =
    Native.listen node eventName handler
#endif
