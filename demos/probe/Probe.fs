/// The module that becomes Probe.wasm: what a module can ask of its host beyond the request and the store — requests of its own, random bytes, signatures, sealed secrets — as routes
/// that the checks of fsharp-wasm-edge read, on every platform (tests/platforms/probe.mjs, tests/host/outbound.mjs).  A POST body is one address a line
/// (`/verify`: algorithm, key, what was signed, signature; `/seal` and `/open`: name, value;
/// `/send-with`: address, header, prefix, name, sealed; `/sign`: name, sealed, text; `/check`: name, sealed, text, signature).  `/open` answers any caller with the plain text:
/// this module is for checks with keys of their own, never for a deployment that has real ones.
module Probe

open FSharp.Wasm.Data
open FSharp.Wasm.Server

/// One request to `url`, with a header and a body of its own; the answer as a line of text.
let private ask (url: string) (k: string -> unit) =
    Host.send "POST" url [ "x-probe", "yes"; "content-type", "text/plain" ] "ping" (function
        | Ok(status, body) -> k (string status + " " + body)
        | Error reason -> k ("unreachable " + reason))

/// One after the other: a request may need the answer of the one before.
let rec private inTurn (urls: string list) (lines: string list) (k: string list -> unit) =
    match urls with
    | [] -> k (List.rev lines)
    | url :: rest -> ask url (fun line -> inTurn rest (line :: lines) k)

/// All at once; `k` runs with the last answer, the lines in the order of the addresses.  An answer that is delivered twice must not count twice.
let private atOnce (urls: string list) (k: string list -> unit) =
    let lines : string option array = Array.create urls.Length None
    urls
    |> List.iteri (fun i url ->
        ask url (fun line ->
            lines.[i] <- Some line
            if Array.forall Option.isSome lines then k (lines |> Array.choose id |> List.ofArray)))

let private app (request: Request) (reply: Response -> unit) =
    let urls = request.Body.Split('\n') |> Array.filter (fun u -> u <> "") |> List.ofArray
    let answered (lines: string list) =
        // read and written after the answers: what a continuation stores is kept
        let count = 1 + (Host.store.Get "exchanges" |> Option.bind Numbers.parseInt |> Option.defaultValue 0)
        Host.store.Put "exchanges" (string count)
        reply (Http.text 200 (String.concat "\n" (string count :: lines)))
    match request.Path with
    | "/healthz" -> reply (Http.text 200 "ok")
    | "/random" -> reply (Http.text 200 (Hex.encode (Host.random 32)))
    | "/line-break" -> Host.send "GET" request.Body [ "x-probe", "yes\nauthorization: stolen" ] "" (fun _ -> reply (Http.text 200 "sent"))
    | "/verify" ->
        match request.Body.Split('\n') with
        | [| algorithm; jwk; signed; signature |] ->
            Host.verify algorithm jwk signed signature (function
                | Ok holds -> reply (Http.text 200 (if holds then "true" else "false"))
                | Error reason -> reply (Http.text 200 ("unreachable " + reason)))
        | _ -> reply Http.notFound
    | "/seal" | "/open" as path ->
        match request.Body.Split('\n') with
        | [| name; value |] ->
            (if path = "/seal" then Host.seal else Host.unseal) name value (function
                | Ok result -> reply (Http.text 200 result)
                | Error reason -> reply (Http.text 200 ("refused " + reason)))
        | _ -> reply Http.notFound
    | "/send-with" ->
        match request.Body.Split('\n') with
        | [| url; header; prefix; name; ``sealed`` |] ->
            Host.sendWith [ { Header = header; Prefix = prefix; Name = name; Sealed = ``sealed`` } ] "POST" url [ "content-type", "text/plain" ] "ping" (function
                | Ok(status, body) -> reply (Http.text 200 (string status + " " + body))
                | Error reason -> reply (Http.text 200 ("unreachable " + reason)))
        | _ -> reply Http.notFound
    | "/sign" ->
        match request.Body.Split('\n') with
        | [| name; ``sealed``; signed |] ->
            Host.secretSign name ``sealed`` signed (function
                | Ok signature -> reply (Http.text 200 signature)
                | Error reason -> reply (Http.text 200 ("refused " + reason)))
        | _ -> reply Http.notFound
    | "/check" ->
        match request.Body.Split('\n') with
        | [| name; ``sealed``; signed; signature |] ->
            Host.secretVerify name ``sealed`` signed signature (function
                | Ok holds -> reply (Http.text 200 (if holds then "true" else "false"))
                | Error reason -> reply (Http.text 200 ("refused " + reason)))
        | _ -> reply Http.notFound
    | "/in-turn" when not urls.IsEmpty -> inTurn urls [] answered
    | "/at-once" when not urls.IsEmpty -> atOnce urls answered
    | _ -> reply Http.notFound

[<CompiledName("handle")>]
let handle () : unit = Host.serve app

[<CompiledName("resume")>]
let resume (id: int) : unit = Host.resume id

[<CompiledName("forget")>]
let forget (id: int) : unit = Host.forget id
