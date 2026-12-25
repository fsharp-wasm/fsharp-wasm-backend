module FSharp.Wasm.Tests.AuthTests

open System
open Xunit
open FSharp.Wasm.Auth
open FSharp.Wasm.Host
open FSharp.Wasm.Protocol

// ── Identity ────────────────────────────────────────────────────────────────

[<Fact>]
let ``Identity anonymous is not authenticated`` () =
    Assert.False(Identity.anonymous.IsAuthenticated)

[<Fact>]
let ``Identity create is authenticated`` () =
    let id = Identity.create "sub123" [] "jwt"
    Assert.True(id.IsAuthenticated)
    Assert.Equal("sub123", id.Subject)

[<Fact>]
let ``Identity hasRole returns true when role present`` () =
    let id = Identity.create "sub" [ { Type = ClaimTypes.Role; Value = "admin" } ] "jwt"
    Assert.True(Identity.hasRole "admin" id)

[<Fact>]
let ``Identity hasRole returns false when role absent`` () =
    let id = Identity.create "sub" [] "jwt"
    Assert.False(Identity.hasRole "admin" id)

[<Fact>]
let ``Identity getRoles returns all roles`` () =
    let id =
        Identity.create "sub"
            [ { Type = ClaimTypes.Role; Value = "admin" }
              { Type = ClaimTypes.Role; Value = "editor" } ]
            "jwt"
    let roles = Identity.getRoles id
    Assert.Contains("admin", roles)
    Assert.Contains("editor", roles)

[<Fact>]
let ``Identity hasClaim returns true for matching claim`` () =
    let id = Identity.create "sub" [ { Type = "email"; Value = "a@b.com" } ] "jwt"
    Assert.True(Identity.hasClaim "email" "a@b.com" id)

[<Fact>]
let ``Identity hasClaim returns false for non-matching claim`` () =
    let id = Identity.create "sub" [] "jwt"
    Assert.False(Identity.hasClaim "email" "a@b.com" id)

// ── CapabilityGuard ──────────────────────────────────────────────────────────

[<Fact>]
let ``CapabilityGuard check unauthenticated identity returns ChallengeRequired`` () =
    let result = CapabilityGuard.check (HasRole "admin") Identity.anonymous
    Assert.Equal(ChallengeRequired, result)

[<Fact>]
let ``CapabilityGuard check HasRole authorized when role present`` () =
    let id = Identity.create "sub" [ { Type = ClaimTypes.Role; Value = "admin" } ] "jwt"
    Assert.Equal(Authorized, CapabilityGuard.check (HasRole "admin") id)

[<Fact>]
let ``CapabilityGuard check HasRole denied when role absent`` () =
    let id = Identity.create "sub" [] "jwt"
    match CapabilityGuard.check (HasRole "admin") id with
    | Denied _ -> ()
    | other -> Assert.True(false, sprintf "Expected Denied but got %A" other)

[<Fact>]
let ``CapabilityGuard require shorthand works`` () =
    let id = Identity.create "sub" [ { Type = ClaimTypes.Role; Value = "editor" } ] "jwt"
    Assert.Equal(Authorized, CapabilityGuard.require "editor" id)

[<Fact>]
let ``CapabilityGuard requireAny authorized when any role present`` () =
    let id = Identity.create "sub" [ { Type = ClaimTypes.Role; Value = "editor" } ] "jwt"
    Assert.Equal(Authorized, CapabilityGuard.requireAny [ "admin"; "editor" ] id)

[<Fact>]
let ``CapabilityGuard requireAny denied when no roles present`` () =
    let id = Identity.create "sub" [] "jwt"
    match CapabilityGuard.requireAny [ "admin"; "editor" ] id with
    | Denied _ -> ()
    | other -> Assert.True(false, sprintf "Expected Denied but got %A" other)

[<Fact>]
let ``CapabilityGuard requireAll authorized when all roles present`` () =
    let id =
        Identity.create "sub"
            [ { Type = ClaimTypes.Role; Value = "admin" }
              { Type = ClaimTypes.Role; Value = "editor" } ]
            "jwt"
    Assert.Equal(Authorized, CapabilityGuard.requireAll [ "admin"; "editor" ] id)

[<Fact>]
let ``CapabilityGuard requireAll denied when one role missing`` () =
    let id = Identity.create "sub" [ { Type = ClaimTypes.Role; Value = "admin" } ] "jwt"
    match CapabilityGuard.requireAll [ "admin"; "editor" ] id with
    | Denied _ -> ()
    | other -> Assert.True(false, sprintf "Expected Denied but got %A" other)

[<Fact>]
let ``CapabilityGuard All combinator passes when all pass`` () =
    let id =
        Identity.create "sub"
            [ { Type = ClaimTypes.Role; Value = "r1" }
              { Type = ClaimTypes.Role; Value = "r2" } ]
            "jwt"
    let check = All [ HasRole "r1"; HasRole "r2" ]
    Assert.Equal(Authorized, CapabilityGuard.check check id)

[<Fact>]
let ``CapabilityGuard Any combinator passes when at least one passes`` () =
    let id = Identity.create "sub" [ { Type = ClaimTypes.Role; Value = "r2" } ] "jwt"
    let check = Any [ HasRole "r1"; HasRole "r2" ]
    Assert.Equal(Authorized, CapabilityGuard.check check id)

[<Fact>]
let ``CapabilityGuard Custom predicate works`` () =
    let id = Identity.create "alice" [] "jwt"
    let check = Custom(fun i -> i.Subject = "alice")
    Assert.Equal(Authorized, CapabilityGuard.check check id)

// ── PatchFilter ───────────────────────────────────────────────────────────────

[<Fact>]
let ``PatchFilter filter removes ops that fail predicate`` () =
    let patch =
        { Magic = GhostPatch.MagicByte
          Version = ModelVersion 0u
          TransactionId = TransactionId 0u
          Ops =
            [ PatchOp.DeleteNode(NodeId 1)
              PatchOp.DeleteNode(NodeId 2) ] }
    let filtered = PatchFilter.filter (fun op ->
        match op with
        | PatchOp.DeleteNode(NodeId id) -> id = 1
        | _ -> true) patch
    Assert.Single(filtered.Ops) |> ignore

[<Fact>]
let ``PatchFilter filterByNodeIds keeps only allowed nodes`` () =
    let patch =
        { Magic = GhostPatch.MagicByte
          Version = ModelVersion 0u
          TransactionId = TransactionId 0u
          Ops =
            [ PatchOp.DeleteNode(NodeId 1)
              PatchOp.DeleteNode(NodeId 2)
              PatchOp.DeleteNode(NodeId 3) ] }
    let filtered = PatchFilter.filterByNodeIds (Set.ofList [ 1; 3 ]) patch
    Assert.Equal(2, filtered.Ops.Length)

// ── Tokens and the middleware ─────────────────────────────────────────────────

let private secret = "0123456789abcdef0123456789abcdef"
let private jwt (key: string) (issuer: string option) (audience: string option) =
    JwtTokenProvider(Text.Encoding.UTF8.GetBytes key, issuer, audience) :> ITokenProvider

let private claimsOf (role: string) (minutes: float) =
    { Subject = "ada"
      Claims = Map.ofList [ ClaimTypes.Role, role; "exp", "9999999999" ]
      IssuedAt = DateTimeOffset.UtcNow
      ExpiresAt = DateTimeOffset.UtcNow.AddMinutes minutes
      Issuer = None
      TokenId = "t1" }

let private base64url (text: string) =
    Convert.ToBase64String(Text.Encoding.UTF8.GetBytes text).TrimEnd('=').Replace('+', '-').Replace('/', '_')

let private refused (result: Result<TokenPayload, string>) =
    match result with
    | Error _ -> ()
    | Ok payload -> failwithf "accepted: %A" payload

[<Fact>]
let ``A signed token is read back, and a claim does not stand in for the expiry`` () =
    let provider = jwt secret (Some "issuer") (Some "api")
    match provider.Validate(provider.Generate(claimsOf "admin" 5.0)) with
    | Ok payload ->
        Assert.Equal("ada", payload.Subject)
        Assert.Equal<Map<string, string>>(Map.ofList [ ClaimTypes.Role, "admin" ], payload.Claims)
        Assert.Equal(Some "issuer", payload.Issuer)
        Assert.True(payload.ExpiresAt < DateTimeOffset.UtcNow.AddMinutes 6.0)
    | Error reason -> failwith reason

[<Fact>]
let ``A token that was changed, unsigned or signed by another is refused`` () =
    let provider = jwt secret None None
    let parts = (provider.Generate(claimsOf "reader" 5.0)).Split('.')
    let admin = base64url (sprintf "{\"sub\":\"ada\",\"role\":\"admin\",\"exp\":%d}" (DateTimeOffset.UtcNow.AddMinutes(5.0).ToUnixTimeSeconds()))
    refused (provider.Validate(parts.[0] + "." + admin + "." + parts.[2]))
    refused (provider.Validate(base64url "{\"alg\":\"none\"}" + "." + admin + "."))
    refused (provider.Validate((jwt (String('k', 32)) None None).Generate(claimsOf "admin" 5.0)))
    refused (provider.Validate((SimpleTokenProvider() :> ITokenProvider).Generate(claimsOf "admin" 5.0)))
    for junk in [ ""; "a"; "a.b"; "a.b.c"; "!.!.!"; "a.b.c.d" ] do
        refused (provider.Validate junk)

[<Fact>]
let ``A token out of its time, issuer or audience is refused`` () =
    let provider = jwt secret (Some "issuer") (Some "api")
    refused (provider.Validate(provider.Generate(claimsOf "admin" -1.0)))
    refused (provider.Validate((jwt secret (Some "other") (Some "api")).Generate(claimsOf "admin" 5.0)))
    refused (provider.Validate((jwt secret (Some "issuer") (Some "other")).Generate(claimsOf "admin" 5.0)))
    refused (provider.Validate((jwt secret (Some "issuer") None).Generate(claimsOf "admin" 5.0)))

[<Fact>]
let ``A key below 32 bytes is no key`` () =
    Assert.Throws<ArgumentException>(fun () -> jwt "short" None None |> ignore) |> ignore

let private config (secretKey: string option) (policy: CapabilityCheck option) : AuthConfig =
    { TokenConfig =
        { Strategy = Jwt
          PublicKey = None
          SecretKey = secretKey
          Issuer = None
          Audience = None
          ExpirationMinutes = 60
          CacheTokens = true }
      DefaultPolicy = policy
      TokenExtractor = Auth.extractBearerToken }

let private status (token: string option) =
    let request =
        { Method = HttpMethod.GET
          Url = "/"
          Headers = [ for t in Option.toList token -> { Name = "Authorization"; Value = "Bearer " + t } ]
          Body = None
          QueryParams = Map.empty
          PathParams = Map.empty }
    let ok (_: AuthContext) = async { return { StatusCode = 200; Headers = []; Body = None; ContentType = None } }
    (Auth.withAuth ok request |> Async.RunSynchronously).StatusCode

[<Fact>]
let ``The middleware takes only signed tokens and applies its default policy`` () =
    let provider = jwt secret None None
    let forged = (SimpleTokenProvider() :> ITokenProvider).Generate(claimsOf "admin" 5.0)
    Auth.configure (config (Some secret) None)
    Assert.Equal(401, status (Some forged))
    Assert.Equal(200, status (Some(provider.Generate(claimsOf "reader" 5.0))))
    Assert.Equal(200, status None)
    Auth.configure (config (Some secret) (Some(HasRole "admin")))
    Assert.Equal(401, status None)
    Assert.Equal(403, status (Some(provider.Generate(claimsOf "reader" 5.0))))
    Assert.Equal(200, status (Some(provider.Generate(claimsOf "admin" 5.0))))
    // a configuration that cannot verify is not taken: the one before stays
    Assert.Throws<ArgumentException>(fun () -> Auth.configure (config None None)) |> ignore
    Assert.Equal(401, status None)
