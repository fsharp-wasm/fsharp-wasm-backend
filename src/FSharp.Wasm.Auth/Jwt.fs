namespace FSharp.Wasm.Auth

open System
open System.Buffers.Text
open System.IO
open System.Security.Cryptography
open System.Text
open System.Text.Json

/// <summary>
/// HS256 JSON Web Tokens (RFC 7515, RFC 7519).  A token is taken only when its signature is the one of this key, its header names HS256 and nothing it must be
/// understood by (<c>crit</c>), it has a subject and has not expired, and issuer and audience are the expected ones where they are configured.  Custom claims are
/// those with a text value.
/// </summary>
type JwtTokenProvider(key: byte[], issuer: string option, audience: string option) =
    do
        if key.Length < 32 then
            invalidArg "key" "HS256 needs a key of at least 32 bytes (RFC 7518, 3.2)"

    static let registered = set [ "sub"; "iss"; "aud"; "exp"; "nbf"; "iat"; "jti" ]

    let sign (signed: string) = HMACSHA256.HashData(key, Encoding.ASCII.GetBytes signed)

    let encode (write: Utf8JsonWriter -> unit) =
        use stream = new MemoryStream()
        (use writer = new Utf8JsonWriter(stream)
         writer.WriteStartObject()
         write writer
         writer.WriteEndObject())
        Base64Url.EncodeToString(ReadOnlySpan(stream.ToArray()))

    let read (part: string) (take: JsonElement -> Result<'a, string>) : Result<'a, string> =
        use json = JsonDocument.Parse(ReadOnlyMemory(Base64Url.DecodeFromChars(part.AsSpan())))
        if json.RootElement.ValueKind = JsonValueKind.Object then take json.RootElement
        else Error "Not a token"

    let property (name: string) (o: JsonElement) =
        match o.TryGetProperty name with
        | true, value -> Some value
        | _ -> None

    let text (name: string) (o: JsonElement) =
        property name o |> Option.filter (fun v -> v.ValueKind = JsonValueKind.String) |> Option.map (fun v -> v.GetString())

    let time (name: string) (o: JsonElement) =
        property name o
        |> Option.filter (fun v -> v.ValueKind = JsonValueKind.Number)
        |> Option.map (fun v -> DateTimeOffset.FromUnixTimeSeconds(int64 (v.GetDouble())))

    /// `aud` is one text or a list of them.
    let audiences (o: JsonElement) =
        match property "aud" o with
        | Some v when v.ValueKind = JsonValueKind.String -> [ v.GetString() ]
        | Some v when v.ValueKind = JsonValueKind.Array -> [ for a in v.EnumerateArray() do if a.ValueKind = JsonValueKind.String then a.GetString() ]
        | _ -> []

    let claims (o: JsonElement) : Result<TokenPayload, string> =
        let now = DateTimeOffset.UtcNow
        match text "sub" o, time "exp" o with
        | None, _ -> Error "Token has no subject"
        | _, None -> Error "Token has no expiry"
        | _, Some expires when expires <= now -> Error "Token has expired"
        | _ when time "nbf" o |> Option.exists (fun from -> from > now) -> Error "Token is not valid yet"
        | _ when issuer.IsSome && text "iss" o <> issuer -> Error "Token is of another issuer"
        | _ when audience |> Option.exists (fun a -> not (List.contains a (audiences o))) -> Error "Token is for another audience"
        | Some subject, Some expires ->
            Ok
                { Subject = subject
                  Claims =
                    Map.ofList
                        [ for p in o.EnumerateObject() do
                              if p.Value.ValueKind = JsonValueKind.String && not (registered.Contains p.Name) then
                                  p.Name, p.Value.GetString() ]
                  IssuedAt = time "iat" o |> Option.defaultValue DateTimeOffset.UnixEpoch
                  ExpiresAt = expires
                  Issuer = text "iss" o
                  TokenId = text "jti" o |> Option.defaultValue "" }

    interface ITokenProvider with

        member _.Validate(token: string) =
            try
                match token.Split('.') with
                | [| header; payload; signature |] ->
                    // the signature first: nothing of the payload is looked at before it is known to be ours
                    let given = Base64Url.DecodeFromChars(signature.AsSpan())
                    if not (CryptographicOperations.FixedTimeEquals(ReadOnlySpan(given), ReadOnlySpan(sign (header + "." + payload)))) then
                        Error "Wrong signature"
                    else
                        read header (fun h ->
                            if text "alg" h <> Some "HS256" || (property "crit" h).IsSome then Error "Token is not HS256"
                            else read payload claims)
                | _ -> Error "Not a token"
            with
            | :? FormatException | :? JsonException | :? ArgumentOutOfRangeException | :? InvalidOperationException -> Error "Not a token"

        member _.Generate(payload: TokenPayload) =
            let header =
                encode (fun w ->
                    w.WriteString("alg", "HS256")
                    w.WriteString("typ", "JWT"))
            let body =
                encode (fun w ->
                    w.WriteString("sub", payload.Subject)
                    w.WriteNumber("iat", payload.IssuedAt.ToUnixTimeSeconds())
                    w.WriteNumber("exp", payload.ExpiresAt.ToUnixTimeSeconds())
                    payload.Issuer |> Option.orElse issuer |> Option.iter (fun i -> w.WriteString("iss", i))
                    audience |> Option.iter (fun a -> w.WriteString("aud", a))
                    if payload.TokenId <> "" then w.WriteString("jti", payload.TokenId)
                    // a custom claim never stands in for a registered one
                    for KeyValue(name, value) in payload.Claims do
                        if not (registered.Contains name) then w.WriteString(name, value))
            let signed = header + "." + body
            signed + "." + Base64Url.EncodeToString(ReadOnlySpan(sign signed))
