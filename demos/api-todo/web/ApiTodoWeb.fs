/// The page of the API demo: the calls are those of the contract, over `fetch`.
module ApiTodoWeb

open Browser
open Browser.Elmish.Core
open Browser.Html
open FSharp.Wasm.Api
open TodoContract

let private api = Client.create Stores.http ""

type Model = { Todos: Todo list; Draft: string; Problem: string }

type Msg =
    | Loaded of Result<Todo list, Fault>
    | Typed of string
    | Add
    | Added of Result<Todo, Fault>
    | Toggle of int
    | Remove of int
    | Changed of Result<unit, Fault>

let private send (endpoint: Endpoint<'A, 'I, 'O>) (args: 'A) (input: 'I) (msg: Result<'O, Fault> -> Msg) : Cmd<Msg> =
    [ fun dispatch -> Client.call api endpoint args input (msg >> dispatch) ]

let private reload = send listTodos () () Loaded

let private init () = { Todos = []; Draft = ""; Problem = "" }, reload

let private update (msg: Msg) (model: Model) : Model * Cmd<Msg> =
    match msg with
    | Loaded(Ok todos) -> { model with Todos = todos; Problem = "" }, Cmd.none
    | Added(Ok _) -> { model with Draft = "" }, reload
    | Changed(Ok()) -> model, reload
    | Loaded(Error fault)
    | Added(Error fault)
    | Changed(Error fault) -> { model with Problem = fault.Message + " " + Codec.describe fault.Issues }, Cmd.none
    | Typed text -> { model with Draft = text }, Cmd.none
    | Add -> model, send addTodo () { Text = model.Draft } Added
    | Toggle id -> model, send toggleTodo id () (Result.map ignore >> Changed)
    | Remove id -> model, send removeTodo id () Changed

let private item (dispatch: Dispatch<Msg>) (t: Todo) =
    li {
        key' (string t.Id)
        span {
            onClick (fun () -> dispatch (Toggle t.Id))
            (if t.Done then "☑ " else "☐ ") + t.Text
        }
        button {
            onClick (fun () -> dispatch (Remove t.Id))
            "×"
        }
    }

let private view (model: Model) (dispatch: Dispatch<Msg>) =
    article {
        input {
            id' "draft"
            type' "text"
            value' model.Draft
            placeholder "What is to be done?"
            onInput (fun text -> dispatch (Typed text))
        }
        button {
            id' "add"
            onClick (fun () -> dispatch Add)
            "Add"
        }
        ul {
            for t in model.Todos do
                item dispatch t
        }
        el "p" {
            id' "problem"
            model.Problem
        }
    }

[<CompiledName("start")>]
let start () : unit = run "app" { Init = init; Update = update; View = view }
