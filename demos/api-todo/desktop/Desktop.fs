/// The API demo from the desktop: `dotnet run -- http://127.0.0.1:8080`.  The same contract, over HttpClient.
module ApiTodoDesktop

open FSharp.Wasm.Api
open FSharp.Wasm.Store.Files
open TodoContract

/// The answer of a call that answers before it returns.
let private call (client: Client) (endpoint: Endpoint<'A, 'I, 'O>) (args: 'A) (input: 'I) : 'O =
    let mutable answer = Error(Fault.create 0 "no answer")
    Client.call client endpoint args input (fun a -> answer <- a)
    match answer with
    | Ok v -> v
    | Error fault -> failwithf "%s: %d %s %s" endpoint.Name fault.Status fault.Message (Codec.describe fault.Issues)

[<EntryPoint>]
let main argv =
    let api = Client.create Http.callBlocking (Array.tryHead argv |> Option.defaultValue "http://127.0.0.1:8080")
    let added = call api addTodo () { Text = "from the desktop" }
    call api toggleTodo added.Id () |> ignore
    printfn "%s" (Codec.print (Codec.list todo) (call api listTodos () ()))
    0
