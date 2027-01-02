namespace FSharp.Wasm.Server

open Fable.Core

/// The functions the host (host/runtime/server.js of fsharp-wasm-edge) provides to a module: the request, the response, the store and a few facts.
/// Every function is an import of "runtime/server.js"; strings cross as JS strings (the engine's string builtins, or the polyfill the
/// host passes where an engine has none); numbers cross as numbers.  A module can send strings out but not receive them, so the
/// request is read by calling these, and a binary body leaves byte by byte.  Under .NET they are `nativeOnly` stubs: tests call the
/// handler of the application directly instead of `Host.run`.
module HostImports =
    [<Import("reqMethod", "runtime/server.js")>]
    let reqMethod () : string = nativeOnly
    [<Import("reqPath", "runtime/server.js")>]
    let reqPath () : string = nativeOnly
    /// The raw query string without the "?".
    [<Import("reqQuery", "runtime/server.js")>]
    let reqQuery () : string = nativeOnly
    /// "name\nvalue\nname\nvalue…" — all headers of the request, lower-case names.
    [<Import("reqHeaders", "runtime/server.js")>]
    let reqHeaders () : string = nativeOnly
    [<Import("reqBody", "runtime/server.js")>]
    let reqBody () : string = nativeOnly

    [<Import("resStatus", "runtime/server.js")>]
    let resStatus (code: int) : unit = nativeOnly
    [<Import("resHeader", "runtime/server.js")>]
    let resHeader (name: string) (value: string) : unit = nativeOnly
    [<Import("resText", "runtime/server.js")>]
    let resText (body: string) : unit = nativeOnly
    /// A binary body: resBytesBegin, one resByte per byte, resBytesEnd.
    [<Import("resBytesBegin", "runtime/server.js")>]
    let resBytesBegin (length: int) : unit = nativeOnly
    [<Import("resByte", "runtime/server.js")>]
    let resByte (b: int) : unit = nativeOnly
    [<Import("resBytesEnd", "runtime/server.js")>]
    let resBytesEnd () : unit = nativeOnly

    /// The value stored under `key`, or "" (a store never holds the empty string).
    [<Import("storeGet", "runtime/server.js")>]
    let storeGet (key: string) : string = nativeOnly
    [<Import("storePut", "runtime/server.js")>]
    let storePut (key: string) (value: string) : unit = nativeOnly
    [<Import("storeDelete", "runtime/server.js")>]
    let storeDelete (key: string) : unit = nativeOnly

    /// Ask the host to call the module's `idle` export once the response has gone out and the store is written (see `Host.requestIdle`).
    [<Import("requestIdle", "runtime/server.js")>]
    let requestIdle () : unit = nativeOnly

    /// A request of the module's own.  Headers as `reqHeaders` gives them.  The host sends it once `handle` or `resume` has returned, and calls `resume id` with the answer.
    [<Import("send", "runtime/server.js")>]
    let send (id: int) (verb: string) (url: string) (headers: string) (body: string) : unit = nativeOnly
    /// Whether a signature holds, by the platform's cryptography; answered like a `send`, with the body "true" or "false".
    [<Import("verify", "runtime/server.js")>]
    let verify (id: int) (algorithm: string) (jwk: string) (signed: string) (signature: string) : unit = nativeOnly
    /// A text sealed, and opened again, under the host's secret keys and bound to `name`; answered like a `send`, with the result as the body (status 0: why not).
    [<Import("secretSeal", "runtime/server.js")>]
    let secretSeal (id: int) (name: string) (plain: string) : unit = nativeOnly
    [<Import("secretOpen", "runtime/server.js")>]
    let secretOpen (id: int) (name: string) (``sealed``: string) : unit = nativeOnly
    /// As `send`, with headers whose values the host opens: `secrets` is "header\nprefix\nname\nsealed" once per secret.
    [<Import("sendSecret", "runtime/server.js")>]
    let sendSecret (id: int) (verb: string) (url: string) (headers: string) (body: string) (secrets: string) : unit = nativeOnly
    /// HMAC-SHA-256 with a sealed key that the host opens and keeps: the signature (base64url), and whether one holds ("true" or "false").
    [<Import("secretSign", "runtime/server.js")>]
    let secretSign (id: int) (name: string) (``sealed``: string) (signed: string) : unit = nativeOnly
    [<Import("secretVerify", "runtime/server.js")>]
    let secretVerify (id: int) (name: string) (``sealed``: string) (signed: string) (signature: string) : unit = nativeOnly
    /// The status of the answer being delivered; 0: nobody answered.
    [<Import("netStatus", "runtime/server.js")>]
    let netStatus () : int = nativeOnly
    /// The text of the answer being delivered; for status 0, why there is none.
    [<Import("netBody", "runtime/server.js")>]
    let netBody () : string = nativeOnly
    /// `count` bytes of the platform's cryptographic generator, as lower-case hexadecimal.
    [<Import("randomHex", "runtime/server.js")>]
    let randomHex (count: int) : string = nativeOnly

    /// Where this module runs: "node", "bun", "deno", "cloudflare-workers", "vercel-edge", …
    [<Import("hostName", "runtime/server.js")>]
    let hostName () : string = nativeOnly
    /// Milliseconds since the epoch.
    [<Import("nowMs", "runtime/server.js")>]
    let nowMs () : float = nativeOnly
    [<Import("log", "runtime/server.js")>]
    let log (message: string) : unit = nativeOnly

/// The key-value store a handler persists its state in.  `Get` gives None for a missing key.
type Store =
    { Get: string -> string option
      Put: string -> string -> unit
      Delete: string -> unit }

/// What became of a request the module sent: the status and the text of the answer, or why there is none.
type Answer = Result<int * string, string>

/// A header whose value the program does not see: `Header: Prefix` followed by what is sealed under `Name`, opened by the host for the origin that
/// the name carries (`SecretName.forSending` of `FSharp.Wasm.Secrets`).
type SecretHeader =
    { Header: string
      Prefix: string
      Name: string
      Sealed: string }

module Host =
    /// The continuations of what was sent and whose exchange is not over, by the number the host answers with.
    let mutable private waiting : Map<int, Answer -> unit> = Map.empty
    let mutable private sent : int = 0

    /// The store of the host: what the platform provides (Durable Object storage, Deno KV, a file, memory).
    let store : Store =
        { Get = fun key -> (match HostImports.storeGet key with | "" -> None | v -> Some v)
          Put = fun key value -> HostImports.storePut key value
          Delete = fun key -> HostImports.storeDelete key }

    /// Ask the host to call the module's `idle` export after this request: work that need not make the request wait, such as folding what was persisted into a checkpoint.
    /// The host runs it after the response, one task at a time with the requests (the module has one state); a host that cannot (an older one) simply does not.
    let requestIdle () : unit = HostImports.requestIdle ()

    /// Hand something to the host, under a number of its own, with what to do with its answer.
    let private later (issue: int -> unit) (continue': Answer -> unit) : unit =
        sent <- sent + 1
        waiting <- Map.add sent continue' waiting
        issue sent

    // one line a part: a break inside would make a second part of the rest
    let private lines (parts: string list) : string =
        let line (text: string) = if text.IndexOf('\n') < 0 && text.IndexOf('\r') < 0 then text else failwith "a header holds a line break"
        parts |> List.map line |> String.concat "\n"

    let private packed (headers: (string * string) list) : string = lines [ for name, value in headers do name; value ]

    /// A request of the module's own: `verb`, `url`, headers, body, and what to do with the answer.  It has the shape of a transport (`FSharp.Wasm.Api.Transport`),
    /// so what takes one runs in a module.  A module is synchronous: the continuation runs in a later turn, so the handler must be a `serve` handler that replies
    /// from inside it, and the module must export `resume` (and `forget`).  A redirect is not followed.  What it reads from the store it reads in the
    /// continuation: other requests ran in between.  A continuation runs again when the write of its turn lost against another instance, so what it keeps
    /// between two answers must not count the calls.  What is sent by the turn that replies does not leave.
    let send (verb: string) (url: string) (headers: (string * string) list) (body: string) (continue': Answer -> unit) : unit =
        let plain = packed headers
        later (fun id -> HostImports.send id verb url plain body) continue'

    /// `send` with headers that the host fills from sealed values: the program passes them on and never holds the plain text.  A secret goes to the
    /// origin of its name over https, or the request does not leave; why it did not never holds anything of a value.
    let sendWith (secrets: SecretHeader list) (verb: string) (url: string) (headers: (string * string) list) (body: string) (continue': Answer -> unit) : unit =
        let plain = packed headers
        let hidden = lines [ for s in secrets do s.Header; s.Prefix; s.Name; s.Sealed ]
        later (fun id -> HostImports.sendSecret id verb url plain body hidden) continue'

    /// Whether `signature` (base64url) over the text `signed` is that of the public key `jwk` under `algorithm` (`RS256`, `ES256`); `Error`: it could not be asked.
    /// The platform's Web Crypto does it, and it is asynchronous: what `send` says about continuations holds here too.  It has the shape of
    /// `Verify` of `FSharp.Wasm.Auth`.
    let verify (algorithm: string) (jwk: string) (signed: string) (signature: string) (continue': Result<bool, string> -> unit) : unit =
        later
            (fun id -> HostImports.verify id algorithm jwk signed signature)
            (fun answer -> continue' (answer |> Result.map (fun (_, body) -> body = "true")))

    let private text (issue: int -> unit) (continue': Result<string, string> -> unit) : unit =
        later issue (fun answer -> continue' (answer |> Result.map snd))

    /// `plain` sealed under the host's secret keys (`FW_SECRET_KEYS`) and bound to `name`: what the program stores instead of the value.  Answered like a `send`, and
    /// counted with them against what one request may send.  With `unseal` the `Cipher` of `FSharp.Wasm.Secrets` (fsharp-wasm-core docs/sealing.md).
    let seal (name: string) (plain: string) (continue': Result<string, string> -> unit) : unit =
        text (fun id -> HostImports.secretSeal id name plain) continue'

    /// The plain text of what `seal` made under the same `name`, for the use at hand: do not store it, log it or put it in a response.
    let unseal (name: string) (``sealed``: string) (continue': Result<string, string> -> unit) : unit =
        text (fun id -> HostImports.secretOpen id name ``sealed``) continue'

    /// The HMAC-SHA-256 signature (base64url) of `signed` with the key sealed under `name` (`SecretName.forSigning`), which stays in the host.
    let secretSign (name: string) (``sealed``: string) (signed: string) (continue': Result<string, string> -> unit) : unit =
        text (fun id -> HostImports.secretSign id name ``sealed`` signed) continue'

    /// Whether `signature` is that of `signed` under the same key.
    let secretVerify (name: string) (``sealed``: string) (signed: string) (signature: string) (continue': Result<bool, string> -> unit) : unit =
        text (fun id -> HostImports.secretVerify id name ``sealed`` signed signature) (Result.map ((=) "true") >> continue')

    /// The answer to what was sent as `id` has arrived — what the exported `resume` of a module does.
    let resume (id: int) : unit =
        match Map.tryFind id waiting with
        | Some continue' ->
            match HostImports.netStatus () with
            | 0 -> continue' (Error(HostImports.netBody ()))
            | status -> continue' (Ok(status, HostImports.netBody ()))
        | None -> ()

    /// The exchange that sent `id` is over — what the exported `forget` of a module does.  The continuation stays until then: a turn whose write lost runs again.
    let forget (id: int) : unit = waiting <- Map.remove id waiting

    /// `count` (at most 65536) random bytes fit for keys, states and nonces.
    let random (count: int) : byte[] =
        match Hex.decode (HostImports.randomHex count) with
        | Some bytes when bytes.Length = count -> bytes
        | _ -> failwith "the host gave no random bytes"

    let private parseHeaders (raw: string) : (string * string) list =
        let parts = raw.Split('\n')
        [ for i in 0 .. 2 .. parts.Length - 2 -> parts.[i], parts.[i + 1] ]

    /// The request the host is delivering.
    let request () : Request =
        { Method = HostImports.reqMethod ()
          Path = HostImports.reqPath ()
          Query = Http.parseQuery (HostImports.reqQuery ())
          Headers = parseHeaders (HostImports.reqHeaders ())
          Body = HostImports.reqBody () }

    /// Hand a response to the host.
    let respond (res: Response) : unit =
        HostImports.resStatus res.Status
        for (name, value) in res.Headers do HostImports.resHeader name value
        match res.Body with
        | Text s -> HostImports.resText s
        | Bytes b ->
            HostImports.resBytesBegin b.Length
            for x in b do HostImports.resByte (int x)
            HostImports.resBytesEnd ()

    /// Read the request and run an application that replies when it is ready, after what it has to `send` — what the exported `handle` of such a module does.
    let serve (app: Request -> (Response -> unit) -> unit) : unit = app (request ()) respond

    /// Read the request, run the application, hand over the response — what the exported `handle` of a module does.
    let run (app: Request -> Response) : unit = serve (fun request reply -> reply (app request))
