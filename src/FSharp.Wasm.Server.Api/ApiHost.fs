namespace FSharp.Wasm.Server

open FSharp.Wasm.Api

/// An API of FSharp.Wasm.Api as part of an application `Request -> Response`.
module ApiHost =
    let private response (reply: Reply) : Response =
        if reply.Body = "" then { Status = reply.Status; Headers = []; Body = Text "" }
        else Http.respond reply.Status "application/json; charset=utf-8" (Text reply.Body)

    /// The answer of the handlers; None when the path is none of theirs (the application has more to serve, or answers `Http.notFound`).
    /// The path and the query go in as the host delivers them, percent-encoded.
    let serve (handlers: Handler<'C> list) (context: 'C) (req: Request) : Response option =
        Api.serve handlers context { Method = req.Method; Path = req.Path; Query = req.Query; Body = req.Body } |> Option.map response

    /// The API and its OpenAPI document at `/openapi.json`; 404 for the rest.
    let app (title: string) (version: string) (handlers: Handler<'C> list) (context: 'C) (req: Request) : Response =
        match serve handlers context req with
        | Some res -> res
        | None when req.Method = "GET" && Http.segments req.Path = [ "openapi.json" ] ->
            Http.json 200 (Describe.openApi title version (handlers |> List.map (fun h -> h.Info)))
        | None -> Http.notFound
