namespace FSharp.Wasm.Server

open System.Collections.Generic
open FSharp.Wasm.Graph

/// A document whose changes are patches of the data layer.
type Replicated =
    { /// How many steps it has taken, its own and those from elsewhere.
      Steps: unit -> int
      /// The patches of its own steps from that step on.
      Since: int -> Patch list
      /// Takes a patch made elsewhere.
      Receive: Patch -> unit }

/// What a message meant for the place that got it.
type Heard =
    | Quiet
    /// The document changed.
    | Changed
    /// Another place had the document open already.  Make it anew from `start`, with an actor that is not among `taken`, and a replica of it with this `history`.
    | Adopt of start: string * history: byte[] list * taken: int list

/// The messages between replicas.  A change is a Ghost patch behind the epoch of the start it belongs to.
module private Frame =
    [<Literal>]
    let Hello = 1uy
    [<Literal>]
    let Welcome = 2uy
    [<Literal>]
    let Change = 3uy

    let make (tag: byte) (write: ByteWriter -> unit) : byte[] =
        let w = ByteWriter()
        w.Byte tag
        write w
        w.ToArray()

    let blob (w: ByteWriter) (data: byte[]) =
        w.UInt32(uint32 data.Length)
        w.Bytes data

    let readBlob (r: ByteReader) : byte[] = r.Bytes(int (r.UInt32()))

    /// `count` items; what claims more than there is bytes fails the reader without allocating.
    let many (r: ByteReader) (read: ByteReader -> 'T) : 'T list =
        let count = r.Varint()
        if count < 0 || count > r.Remaining then
            r.Bytes(r.Remaining + 1) |> ignore
            []
        else
            let out = ResizeArray<'T>()
            for _ in 1 .. count do out.Add(read r)
            List.ofSeq out

/// One of the places that have a document open, kept in step with the others by the patches of its data layer.
///
/// All places grow from one `start` (the text of the document as the first of them had it) by the same patches, so that they name its nodes alike.  A place that comes later asks (`Join`) and is told
/// the start and every patch since (`Adopt`).  Changes of the same field converge by their stamps, the later one wins; give the document a wall clock so that "later" is what a person would call so.
///
/// It knows no transport: what it has to say goes to `send`, what arrives is given to `Receive`.  `actor` is the one of the document (1 to 1023); `history` is what `Adopt` handed over, and is applied
/// to the document here.
type Replica(actor: int, start: string, document: Replicated, send: byte[] -> unit, history: byte[] list) =
    let epoch = Ggbp.fieldHash start
    let log = ResizeArray<byte[]>()
    let actors = HashSet<int>()
    /// changes heard before an answer to `Join`: they belong on top of the history that the answer brings
    let early = ResizeArray<uint32 * byte[]>()
    let mutable joining = false
    let mutable joinedAt = 0
    let mutable cursor = 0
    let mutable failure : string option = None

    let apply (data: byte[]) : bool =
        match GraphGhost.decode data with
        | Ok patch ->
            actors.Add patch.Actor |> ignore
            log.Add data
            document.Receive patch
            true
        | Error _ -> false

    do
        actors.Add actor |> ignore
        for data in history do apply data |> ignore
        cursor <- document.Steps()

    /// Send what the document did since the last time.  What cannot travel is noted for `Publish`; the others are sent.
    let publish () =
        if document.Steps() <> cursor then
            for patch in document.Since cursor do
                match GraphGhost.encode (uint32 log.Count) patch with
                | Ok data ->
                    log.Add data
                    send (Frame.make Frame.Change (fun w -> w.UInt32 epoch; w.Bytes data))
                | Error why -> failure <- Some why
            cursor <- document.Steps()

    let welcome (from: int) =
        send (
            Frame.make Frame.Welcome (fun w ->
                w.Varint from
                w.Varint actor
                Frame.blob w (Utf8.encode start)
                w.Varint actors.Count
                for a in actors do w.Varint a
                w.Varint log.Count
                for data in log do Frame.blob w data))

    /// The first actor from `preferred` on that is not taken.
    static member Free(preferred: int, taken: int list) : int =
        let mutable actor = preferred
        while List.contains actor taken do actor <- actor % 1023 + 1
        actor

    /// Ask whether another place has this document open.  Until an answer arrives this one is a place like any other; an answer counts while nothing was changed here.
    member _.Join() : unit =
        joining <- true
        joinedAt <- document.Steps()
        send (Frame.make Frame.Hello (fun w -> w.Varint actor))

    /// Call it when the document may have changed: what it did since the last call goes out.  An error when a change cannot travel.
    member _.Publish() : Result<unit, string> =
        publish ()
        match failure with
        | Some why ->
            failure <- None
            Error why
        | None -> Ok()

    /// A message of another place; garbage is ignored.
    member _.Receive(message: byte[]) : Heard =
        let r = ByteReader message
        match r.Byte() with
        | Frame.Hello ->
            let from = r.Varint()
            if not r.Failed then
                publish ()
                // it answers, so it is what the newcomer takes over: it asks no more
                joining <- false
                early.Clear()
                welcome from
                actors.Add from |> ignore
            Quiet
        | Frame.Welcome ->
            let target = r.Varint()
            let from = r.Varint()
            let theirs = Utf8.decode (Frame.readBlob r)
            let taken = Frame.many r (fun r -> r.Varint())
            let patches = Frame.many r Frame.readBlob
            if r.Failed || target <> actor || not joining || not (List.isEmpty (document.Since joinedAt)) then Quiet
            else
                joining <- false
                let theirEpoch = Ggbp.fieldHash theirs
                let since = [ for e, data in early do if e = theirEpoch then yield data ]
                Adopt(theirs, patches @ since, from :: taken)
        | Frame.Change ->
            let theirEpoch = r.UInt32()
            let data = r.Bytes r.Remaining
            if r.Failed then Quiet
            else
                publish ()
                if theirEpoch <> epoch then
                    if joining then early.Add((theirEpoch, data))
                    Quiet
                elif apply data then
                    if joining then early.Add((theirEpoch, data))
                    cursor <- document.Steps()
                    Changed
                else Quiet
        | _ -> Quiet
