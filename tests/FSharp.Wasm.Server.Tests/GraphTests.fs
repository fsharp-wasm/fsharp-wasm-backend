/// The patches of the data layer over Ghost: every edit there and back, readable by the .NET reference of the format, and replicas that come to the same document.
module GraphTests

open System.Collections.Generic
open Xunit
open FSharp.Wasm.Graph
open FSharp.Wasm.Persist
open FSharp.Wasm.Server
open FSharp.Wasm.Protocol
open FSharp.Wasm.Store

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

// ---- the documents of a person: kept, listed, and shared between the places that have one open ----

/// A document that is one value of a graph: enough to see what the workspace keeps and shares.
type private Note(actor: int, text: string) =
    let doc = Doc(actor)
    let timeline = Timeline(doc)
    // every place grows the document by the same patch, so that all name its node alike
    let node = 1025
    do
        timeline.Receive
            ({ Actor = 1; Label = "start"; Ops = [ Create(node, "note"); Set(node, "text", Atom.Text text, 1L) ] } : FSharp.Wasm.Graph.Patch)
        |> ignore

    member _.Text = match doc.Get(node, "text") with Atom.Text t -> t | _ -> ""
    member _.Write(value: string) = timeline.Do("write", fun tx -> tx.Set(node, "text", Atom.Text value)) |> ignore
    member _.Steps = Journal.count timeline.Journal
    member _.Replicated =
        { Steps = fun () -> Journal.count timeline.Journal
          Since = fun n -> [ for e in Journal.since n timeline.Journal do if not e.Remote then yield e.Patch ]
          Receive = fun p -> timeline.Receive p |> ignore }

let private kind : DocumentKind<Note> =
    { Room = "notes"
      Open = fun actor text -> Ok(Note(actor, text))
      Blank = fun actor -> Note(actor, "")
      Encode = fun n -> n.Text
      Version = fun n -> n.Steps
      Replicated = fun n -> n.Replicated
      Describe = fun n -> "", n.Text, n.Text.Length
      Welcome = "Welcome", fun _ -> "hello" }

[<Fact>]
let ``documents are kept, listed, numbered and shared`` () =
    let store = Store.memory ()
    let queue = Queue<(int * string * byte[])>()
    let ears = Dictionary<int * string, byte[] -> unit>()
    let mutable clock = 0L
    let failures = List<string>()
    let place (who: int) =
        let join (room: string) (hear: byte[] -> unit) =
            ears.[(who, room)] <- hear
            { Post = fun data -> queue.Enqueue((who, room, data))
              Close = fun () -> ears.Remove((who, room)) |> ignore }
        Workspace<Note>(kind, store, (fun () -> clock <- clock + 997L; clock), join, ignore, ignore, failures.Add)
    let deliver () =
        while queue.Count > 0 do
            let from, room, data = queue.Dequeue()
            for KeyValue((who, r), hear) in Seq.toList ears do
                if who <> from && r = room then hear data
    let settle (places: Workspace<Note> list) (at: float) =
        for p in places do p.Tick at
        deliver ()
    let left = place 1
    left.Start()
    Assert.Equal("hello", left.Document.Text)
    Assert.Equal<string list>([ "Welcome" ], [ for d in left.Documents -> d.Name ])
    left.Create("Welcome", fun name -> name + "!")
    Assert.Equal("Welcome 2!", left.Document.Text)
    settle [ left ] 0.0
    settle [ left ] 1000.0
    let right = place 2
    right.Start()
    deliver ()
    Assert.Equal("Welcome 2!", right.Document.Text)
    left.Document.Write "changed here"
    settle [ left; right ] 2000.0
    Assert.Equal("changed here", right.Document.Text)
    settle [ left; right ] 8000.0
    Assert.Equal(2, left.Documents.Length)
    left.Remove left.Current
    Assert.Equal("hello", left.Document.Text)
    Assert.Empty failures

