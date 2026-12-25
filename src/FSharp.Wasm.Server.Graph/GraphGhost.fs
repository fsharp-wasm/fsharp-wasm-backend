namespace FSharp.Wasm.Server

open System
open FSharp.Wasm.Graph

/// The patches of the data layer in the Ghost wire format (GGBP), and back.
///
/// Every edit of a graph is one operation of the format, under the operation that means the same there, so that what reads Ghost patches (an inspector, a filter by node) reads these:
///
///   Create, Revive            ReplaceBranch
///   Delete                    DeleteNode
///   Set, Put                  UpdateLeaf     field 0 (register) / 1 (entry of a map); the type of the value is the WasmType byte
///   Insert, Drop, Restore     ListMutation   field 0 (list);   Insert / Remove / Update
///   Append, Truncate, Write   ListMutation   field 1 (column); Insert / Remove / Update, at the index
///
/// A graph names its fields by text and orders its edits by stamps; both travel in the value.  The version of the header is the actor (a graph is versioned by its stamps, not by a counter).
module GraphGhost =

    /// What the two bytes of a length hold.
    [<Literal>]
    let private Longest = 65535

    [<Literal>]
    let private Register = 0

    [<Literal>]
    let private Entry = 1

    [<Literal>]
    let private Sequence = 0

    [<Literal>]
    let private Column = 1

    // ---- writing ----

    let private blob (write: ByteWriter -> unit) : byte[] =
        let w = ByteWriter()
        write w
        w.ToArray()

    let private text (w: ByteWriter) (s: string) =
        let bytes = Utf8.encode s
        w.Varint bytes.Length
        w.Bytes bytes

    let private long (w: ByteWriter) (v: int64) =
        w.UInt32(uint32 (v &&& 0xFFFFFFFFL))
        w.UInt32(uint32 ((v >>> 32) &&& 0xFFFFFFFFL))

    let private numbers (w: ByteWriter) (values: float[]) =
        w.Varint values.Length
        for x in values do long w (BitConverter.DoubleToInt64Bits x)

    let private atomType (a: Atom) : byte =
        match a with
        | Nil -> Ggbp.WasmType.RefAny
        | Bool _ -> Ggbp.WasmType.I32
        | Num _ -> Ggbp.WasmType.F64
        | Text _ -> Ggbp.WasmType.RefString
        | Ref _ -> Ggbp.WasmType.RefStruct

    let private atom (w: ByteWriter) (a: Atom) =
        match a with
        | Nil -> ()
        | Bool b -> w.Byte(if b then 1uy else 0uy)
        | Num x -> long w (BitConverter.DoubleToInt64Bits x)
        | Text s -> text w s
        | Ref id -> w.Varint id

    let private toGhost (op: Op) : Ggbp.PatchOp =
        /// an operation on a field of a list or a column: its name, and what the edit adds to it
        let list (id: int) (part: int) (how: byte) (index: int) (field: string) (rest: ByteWriter -> unit) =
            Ggbp.ListMutation(id, part, how, index, blob (fun w -> text w field; rest w))
        match op with
        | Create(id, kind) -> Ggbp.ReplaceBranch(id, blob (fun w -> w.Byte 0uy; text w kind))
        | Revive id -> Ggbp.ReplaceBranch(id, [| 1uy |])
        | Delete id -> Ggbp.DeleteNode id
        | Set(id, field, value, stamp) -> Ggbp.UpdateLeaf(id, Register, atomType value, blob (fun w -> text w field; long w stamp; atom w value))
        | Put(id, field, key, value, stamp) -> Ggbp.UpdateLeaf(id, Entry, atomType value, blob (fun w -> text w field; text w key; long w stamp; atom w value))
        | Insert(id, field, after, item, value) -> list id Sequence Ggbp.ListOp.Insert 0 field (fun w -> long w after; long w item; w.Byte(atomType value); atom w value)
        | Drop(id, field, item) -> list id Sequence Ggbp.ListOp.Remove 0 field (fun w -> long w item)
        | Restore(id, field, item) -> list id Sequence Ggbp.ListOp.Update 0 field (fun w -> long w item)
        | Append(id, field, values) -> list id Column Ggbp.ListOp.Insert 0 field (fun w -> numbers w values)
        | Truncate(id, field, length) -> list id Column Ggbp.ListOp.Remove length field ignore
        | Write(id, field, at, values) -> list id Column Ggbp.ListOp.Update at field (fun w -> numbers w values)

    let private length (op: Ggbp.PatchOp) : int =
        match op with
        | Ggbp.UpdateLeaf(_, _, _, value) -> value.Length
        | Ggbp.ReplaceBranch(_, payload) -> payload.Length
        | Ggbp.ListMutation(_, _, _, _, value) -> value.Length
        | Ggbp.DeleteNode _ -> 0

    /// The bytes of a patch.  An error when a value is longer than an operation of the format holds.
    let encode (transaction: uint32) (patch: Patch) : Result<byte[], string> =
        let ops = patch.Ops |> List.map toGhost
        if ops |> List.exists (fun o -> length o > Longest) then Error "a value is longer than an operation of the Ghost format holds (64 KiB)"
        else Ok(Ggbp.encode { Version = uint32 patch.Actor; TransactionId = transaction; Ops = ops })

    // ---- reading ----

    let private readText (r: ByteReader) : string =
        let n = r.Varint()
        Utf8.decode (r.Bytes n)

    let private readLong (r: ByteReader) : int64 =
        let low = int64 (r.UInt32())
        let high = int64 (r.UInt32())
        low ||| (high <<< 32)

    let private readNumber (r: ByteReader) : float = BitConverter.Int64BitsToDouble(readLong r)

    let private readNumbers (r: ByteReader) : float[] =
        let n = r.Varint()
        // a count beyond what is there is corrupt, and must not allocate
        if n < 0 || n > r.Remaining / 8 then
            r.Bytes(r.Remaining + 1) |> ignore
            [||]
        else Array.init n (fun _ -> readNumber r)

    let private readAtom (kind: byte) (r: ByteReader) : Atom option =
        match kind with
        | Ggbp.WasmType.RefAny -> Some Nil
        | Ggbp.WasmType.I32 -> Some(Bool(r.Byte() <> 0uy))
        | Ggbp.WasmType.F64 -> Some(Num(readNumber r))
        | Ggbp.WasmType.RefString -> Some(Text(readText r))
        | Ggbp.WasmType.RefStruct -> Some(Ref(r.Varint()))
        | _ -> None

    /// What `read` makes of a value, when it takes all of it and nothing more.
    let private value (data: byte[]) (read: ByteReader -> Op option) : Op option =
        let r = ByteReader data
        match read r with
        | Some op when not r.Failed && r.Remaining = 0 -> Some op
        | _ -> None

    let private ofGhost (op: Ggbp.PatchOp) : Op option =
        match op with
        | Ggbp.DeleteNode id -> Some(Delete id)
        | Ggbp.ReplaceBranch(id, payload) ->
            value payload (fun r ->
                match r.Byte() with
                | 0uy -> Some(Create(id, readText r))
                | 1uy -> Some(Revive id)
                | _ -> None)
        | Ggbp.UpdateLeaf(id, part, kind, data) ->
            value data (fun r ->
                let field = readText r
                let key = if part = Entry then readText r else ""
                let stamp = readLong r
                match readAtom kind r with
                | Some v when part = Register -> Some(Set(id, field, v, stamp))
                | Some v when part = Entry -> Some(Put(id, field, key, v, stamp))
                | _ -> None)
        | Ggbp.ListMutation(id, part, how, index, data) ->
            value data (fun r ->
                let field = readText r
                if part = Sequence then
                    if how = Ggbp.ListOp.Insert then
                        let after = readLong r
                        let item = readLong r
                        let kind = r.Byte()
                        readAtom kind r |> Option.map (fun v -> Insert(id, field, after, item, v))
                    elif how = Ggbp.ListOp.Remove then Some(Drop(id, field, readLong r))
                    elif how = Ggbp.ListOp.Update then Some(Restore(id, field, readLong r))
                    else None
                elif part = Column then
                    if how = Ggbp.ListOp.Insert then Some(Append(id, field, readNumbers r))
                    elif how = Ggbp.ListOp.Remove then Some(Truncate(id, field, index))
                    elif how = Ggbp.ListOp.Update then Some(Write(id, field, index, readNumbers r))
                    else None
                else None)

    /// The patch in the bytes: whole, or an error.  The label of a patch does not travel.
    let decode (data: byte[]) : Result<Patch, string> =
        match Ggbp.decode data with
        | Ggbp.InvalidMagic -> Error "not a Ghost patch"
        | Ggbp.Corrupted why -> Error why
        | Ggbp.Decoded patch ->
            let ops = patch.Ops |> List.choose ofGhost
            if ops.Length <> patch.Ops.Length then Error "an operation that is no edit of a graph"
            else Ok { Actor = int patch.Version; Label = "remote"; Ops = ops }
