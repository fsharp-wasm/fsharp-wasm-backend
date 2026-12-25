/// The patches of the data layer over Ghost: every edit there and back, readable by the .NET reference of the format, and replicas that come to the same document.
module GraphTests

open System.Collections.Generic
open Xunit
open FSharp.Wasm.Graph
open FSharp.Wasm.Persist
open FSharp.Wasm.Server
open FSharp.Wasm.Protocol

let private every : Op list =
    [ Create(2049, "line"); Delete 2049; Revive 2049
      Set(2049, "text", Atom.Text "ünïcode 🚀 \"quoted\"", Stamp.make 123456789012345L 1023)
      Set(2049, "n", Num -2.5e-300, 7L); Set(2049, "b", Bool true, 8L); Set(2049, "r", Ref 3073, 9L); Set(2049, "none", Nil, 10L)
      Put(1024, "map", "key", Atom.Text "", 11L)
      Insert(1024, "lines", 0L, 12L, Ref 2049); Drop(1024, "lines", 12L); Restore(1024, "lines", 12L)
      Append(1024, "col", [| 0.0; 1.5; infinity |]); Truncate(1024, "col", 2); Write(1024, "col", 1, [| 4.0 |]) ]

let private patch (ops: Op list) : FSharp.Wasm.Graph.Patch = { Actor = 5; Label = "remote"; Ops = ops }

let private bytes (ops: Op list) =
    match GraphGhost.encode 42u (patch ops) with
    | Ok b -> b
    | Error e -> failwith e

[<Fact>]
let ``every edit of a graph comes back as it went`` () =
    Assert.Equal<Result<FSharp.Wasm.Graph.Patch, string>>(Ok(patch every), GraphGhost.decode (bytes every))

[<Fact>]
let ``the reference of the format reads the bytes, operation by operation`` () =
    match GhostPatch.decode (bytes every) with
    | PatchResult.Ok p ->
        Assert.Equal(every.Length, p.Ops.Length)
        Assert.Equal(TransactionId 42u, p.TransactionId)
        Assert.Equal(PatchOp.DeleteNode(NodeId 2049), p.Ops.[1])
    | other -> failwithf "%A" other

[<Fact>]
let ``what does not fit is an error, and so is what is cut off`` () =
    Assert.True((GraphGhost.encode 0u (patch [ Set(1, "text", Atom.Text(String.replicate 70000 "x"), 1L) ])).IsError)
    let whole = bytes every
    for length in 0 .. whole.Length - 1 do
        Assert.True((GraphGhost.decode whole.[.. length - 1]).IsError, sprintf "cut at %d" length)

// ---- replicas over a channel that delivers later, like a BroadcastChannel ----

type private Place(actor: int, history: byte[] list, start: string, bus: Queue<Place option * byte[]>, places: List<Place>) as this =
    let doc = Doc(actor)
    let timeline = Timeline(doc)

    let replica =
        Replica(
            actor, start,
            { Steps = fun () -> Journal.count timeline.Journal
              Since = fun n -> [ for e in Journal.since n timeline.Journal do if not e.Remote then yield e.Patch ]
              Receive = fun p -> timeline.Receive p |> ignore },
            (fun data -> bus.Enqueue((Some this, data))),
            history)

    let mutable adopted : (string * byte[] list * int list) option = None

    member _.Doc = doc
    member _.Replica = replica
    member _.Adopted = adopted
    member _.Set(node: int, value: string) = timeline.Do("set", fun tx -> tx.Set(node, "text", Atom.Text value)) |> ignore
    member _.Undo() = timeline.Undo() |> ignore
    member _.Text(node: int) = Atom.toText (doc.Get(node, "text"))
    member _.Hear(data: byte[]) =
        match replica.Receive data with
        | Adopt(start, history, taken) -> adopted <- Some(start, history, taken)
        | _ -> ()

let private session () =
    let bus = Queue<Place option * byte[]>()
    let places = List<Place>()
    let add (actor: int) (history: byte[] list) =
        let p = Place(actor, history, "the start", bus, places)
        places.Add p
        p
    let deliver () =
        for p in places do p.Replica.Publish() |> ignore
        while bus.Count > 0 do
            let from, data = bus.Dequeue()
            for p in places do
                if Some p <> from then p.Hear data
    add, deliver

[<Fact>]
let ``changes and undo travel, and two changes of one field end the same everywhere`` () =
    let add, deliver = session ()
    let a, b = add 1 [], add 2 []
    a.Set(1024, "from a")
    deliver ()
    Assert.Equal("from a", b.Text 1024)
    a.Set(1024, "a again")
    b.Set(1024, "b at once")
    deliver ()
    Assert.Equal(a.Text 1024, b.Text 1024)
    b.Set(2048, "one")
    b.Set(2048, "two")
    deliver ()
    b.Undo()
    deliver ()
    Assert.Equal("one", a.Text 2048)

[<Fact>]
let ``a place that comes later takes over the history and goes on with the others`` () =
    let add, deliver = session ()
    let a = add 1 []
    a.Set(1024, "written before the second came")
    let b = add 1 []
    b.Replica.Join()
    deliver ()
    match b.Adopted with
    | None -> failwith "nothing to adopt"
    | Some(start, history, taken) ->
        Assert.Equal("the start", start)
        let actor = Replica.Free(1, taken)
        Assert.NotEqual(1, actor)
        let c = add actor history
        Assert.Equal("written before the second came", c.Text 1024)
        c.Set(1024, "answered")
        deliver ()
        Assert.Equal("answered", a.Text 1024)

[<Fact>]
let ``garbage on the channel is ignored`` () =
    let add, deliver = session ()
    let a = add 1 []
    for message in [ [||]; [| 9uy |]; [| 1uy |]; [| 2uy; 1uy |]; [| 3uy; 0uy; 0uy; 0uy; 0uy; 0x47uy; 0xFFuy |] ] do
        Assert.Equal(Quiet, a.Replica.Receive message)
    deliver ()
