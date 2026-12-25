namespace FSharp.Wasm.Server

open FSharp.Wasm.Store

/// A way to the others of one name: what one posts they hear, later and in its order.
type Link =
    { Post: byte[] -> unit
      Close: unit -> unit }

module Link =

    /// The way over a channel that carries text (a `BroadcastChannel`, a socket of text): the bytes as hexadecimal.  `join` gives the post and the close of the channel of a name.
    let overText (join: string -> (string -> unit) -> (string -> unit) * (unit -> unit)) (name: string) (hear: byte[] -> unit) : Link =
        let post, close = join name (fun text -> Hex.decode text |> Option.iter hear)
        { Post = Hex.encode >> post; Close = close }

/// What a workspace needs to know of a kind of document.
type DocumentKind<'doc> =
    { /// the places of a document meet under "<Room>/<id>"
      Room: string
      /// a document grown from its text by one place (`actor`, 1 to 1023): every place grows it from the same text, so that all name its nodes alike
      Open: int -> string -> Result<'doc, string>
      /// what is shown until the first document of the store is there
      Blank: int -> 'doc
      Encode: 'doc -> string
      /// a number that changes when the document does
      Version: 'doc -> int
      Replicated: 'doc -> Replicated
      /// what the list of documents says of it: its name ("" keeps the one in the list), a line about it, and its size
      Describe: 'doc -> string * string * int
      /// the first document of a person who has none: its name, and its text under the name it gets
      Welcome: string * (string -> string) }

/// The documents of a person and the one that is open: kept in a `Store` by itself, and kept in step with whoever else has it open (Ghost patches, see `Replica`).
///
/// `changed` is told when the open document is another one (it was loaded, made, removed, or taken over from another place), `remoted` when another place changed it, and `failed` what went
/// wrong.  `join` opens the way to the others of a name.
type Workspace<'doc>
    (kind: DocumentKind<'doc>, store: Store, now: unit -> int64, join: string -> (byte[] -> unit) -> Link, changed: 'doc -> unit, remoted: 'doc -> unit, failed: string -> unit) =
    /// who this place is among those of a document: another one takes a free number when it comes later
    let mutable actor = 1 + int (now () % 1023L)
    let mutable index = Projects.empty
    let mutable document = kind.Blank actor
    let mutable saver : Autosaver option = None
    let mutable replica : Replica option = None
    let mutable link : Link option = None
    /// counts the ways opened: what is still under way on an earlier one is not for this document
    let mutable opened = 0

    let report (what: string) (r: Result<unit, string>) =
        match r with
        | Ok() -> ()
        | Error e -> failed (what + ": " + e)

    let saveIndex () = Projects.save store index (report "The list of documents was not saved")

    /// The list as the store has it now (another tab may have written it), with the document that is open here.
    let fresh (answer: Projects -> unit) =
        Projects.load store (fun r ->
            match r with
            | Ok disk when not disk.Items.IsEmpty -> answer { disk with Current = index.Current }
            | _ -> answer index)

    /// What the list says of the open document.
    let describe () =
        fresh (fun list ->
            match Projects.find list.Current list with
            | Some meta ->
                let name, info, size = kind.Describe document
                let name = if name = "" then meta.Name else name
                index <- Projects.upsert { meta with Name = name; Info = info; Size = size; Modified = now () } list
                saveIndex ()
            | None -> index <- list)

    let encode () =
        describe ()
        kind.Encode document

    let flush () = saver |> Option.iter (fun s -> s.Flush encode)

    let publish () =
        match replica with
        | Some r -> report "Not shared with the other tabs" (r.Publish())
        | None -> ()

    let autosave (id: string) (next: 'doc) (saved: bool) =
        // a document that is not in the store yet starts one version behind, so that the first frame writes it
        saver <- Some(Autosaver(store, Projects.key id, 700.0, 5000.0, (if saved then kind.Version next else kind.Version next - 1)))

    let leave () =
        opened <- opened + 1
        link |> Option.iter (fun l -> l.Close())
        link <- None
        replica <- None

    /// Another place had the document already: it becomes what they have (their start, and their patches since).
    let adopt (way: Link) (start: string) (history: byte[] list) (taken: int list) =
        let free = Replica.Free(actor, taken)
        match kind.Open free start with
        | Ok next ->
            actor <- free
            replica <- Some(Replica(actor, start, kind.Replicated next, way.Post, history))
            document <- next
            autosave index.Current next false
            changed next
        | Error e -> failed ("The document of the other tab could not be read: " + e)

    let share (id: string) (start: string) =
        leave ()
        let generation = opened
        let mutable way : Link option = None
        let hear (message: byte[]) =
            match replica, way with
            | Some r, Some w when generation = opened ->
                match r.Receive message with
                | Changed -> remoted document
                | Adopt(theirs, history, taken) -> adopt w theirs history taken
                | Quiet -> ()
            | _ -> ()
        let joined = join (kind.Room + "/" + id) hear
        way <- Some joined
        link <- way
        let r = Replica(actor, start, kind.Replicated document, joined.Post, [])
        replica <- Some r
        r.Join()

    let bind (id: string) (start: string) (next: 'doc) (saved: bool) =
        document <- next
        index <- { index with Current = id }
        autosave id next saved
        saveIndex ()
        share id start
        changed next

    let create (name: string) (textOf: string -> string) =
        flush ()
        fresh (fun list ->
            let id = Projects.nextId list.Items
            let name = Projects.numbered name list.Items
            let start = textOf name
            match kind.Open actor start with
            | Ok next ->
                let time = now ()
                let _, info, size = kind.Describe next
                index <- Projects.upsert { Id = id; Name = name; Info = info; Size = size; Created = time; Modified = time } list
                bind id start next false
            | Error e -> failed ("The document could not be made: " + e))

    let load (id: string) (otherwise: unit -> unit) =
        store.Load (Projects.key id) (fun r ->
            match r with
            | Ok(Some text) ->
                match kind.Open actor text with
                | Ok next -> bind id text next true
                | Error e ->
                    failed ("The document could not be read: " + e)
                    otherwise ()
            | Ok None -> otherwise ()
            | Error e ->
                failed ("The document could not be loaded: " + e)
                otherwise ())

    let welcome () = create (fst kind.Welcome) (snd kind.Welcome)

    /// The newest document, or the first one when there is none.
    let openNewest () =
        match List.tryHead (Projects.visible "" index) with
        | Some meta -> load meta.Id welcome
        | None -> welcome ()

    /// Read the list of documents and open the one that was open.
    member _.Start() : unit =
        Projects.load store (fun r ->
            match r with
            | Ok p ->
                index <- p
                match Projects.find p.Current p with
                | Some meta -> load meta.Id welcome
                | None -> openNewest ()
            | Error e ->
                failed ("The list of documents could not be read: " + e)
                welcome ())

    member _.Document : 'doc = document
    member _.Current : string = index.Current
    member _.Documents : ProjectMeta list = Projects.visible "" index
    member _.State : SaveState = match saver with Some s -> s.State | None -> Clean

    member _.Open(id: string) : unit =
        if id <> index.Current then
            flush ()
            publish ()
            load id ignore

    /// A new document: `textOf` gives its text under the name it gets (one that is taken gets a number).
    member _.Create(name: string, textOf: string -> string) : unit = create name textOf

    member _.Remove(id: string) : unit =
        store.Remove (Projects.key id) (report "The document was not removed")
        fresh (fun list ->
            let was = index.Current
            index <- Projects.remove id list
            saveIndex ()
            if id = was then
                saver <- None
                leave ()
                openNewest ())

    /// Call it on every frame: what was done goes to the others, and the document is saved when it has been quiet.
    member _.Tick(nowMs: float) : unit =
        publish ()
        saver |> Option.iter (fun s -> s.Observe(kind.Version document, nowMs, encode))

    /// Send and save now (the page is being left).
    member _.Flush() : unit =
        publish ()
        flush ()
