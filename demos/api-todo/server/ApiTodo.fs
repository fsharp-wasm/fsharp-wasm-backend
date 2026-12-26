/// The module that becomes ApiTodo.wasm: the handlers of the contract over the store of the host.
module ApiTodo

open FSharp.Wasm.Api
open FSharp.Wasm.Server
open TodoContract

let private todos = Codec.list todo

let private load (store: Store) : Todo list =
    match store.Get "todos" with
    | None -> []
    | Some text ->
        match Codec.parse todos text with
        | Ok saved -> saved
        | Error issues -> failwith ("the stored list does not fit: " + Codec.describe issues)

let private save (store: Store) (all: Todo list) = store.Put "todos" (Codec.print todos all)

let private one (id: int) (all: Todo list) : Result<Todo, Fault> =
    match List.tryFind (fun t -> t.Id = id) all with
    | Some t -> Ok t
    | None -> Error Fault.notFound

let handlers : Handler<Store> list =
    [ Api.on listTodos (fun store () () -> Ok(load store))
      Api.on addTodo (fun store () draft ->
        let all = load store
        let added = { Id = 1 + List.fold (fun top t -> max top t.Id) 0 all; Text = draft.Text.Trim(); Done = false }
        save store (all @ [ added ])
        Ok added)
      Api.on toggleTodo (fun store id () ->
        let all = load store
        one id all
        |> Result.map (fun found ->
            let toggled = { found with Done = not found.Done }
            save store (all |> List.map (fun t -> if t.Id = id then toggled else t))
            toggled))
      Api.on removeTodo (fun store id () ->
        let all = load store
        one id all |> Result.map (fun _ -> save store (all |> List.filter (fun t -> t.Id <> id)))) ]

[<CompiledName("handle")>]
let handle () : unit = Host.run (ApiHost.app "Todos" "1" handlers Host.store)
