/// The contract of the demo, one file compiled into all three programs: the server (WebAssembly GC on a host), the page (WebAssembly GC in a browser) and the
/// program on the desktop (.NET).  Changing it changes what each of them has to do, at compile time.
module TodoContract

open FSharp.Wasm.Api

type Todo = { Id: int; Text: string; Done: bool }

type Draft = { Text: string }

let todo : Codec<Todo> =
    Codec.record<Todo> {
        let! id = Codec.field "id" Codec.int _.Id
        and! text = Codec.field "text" Codec.string _.Text
        and! isDone = Codec.field "done" Codec.bool _.Done
        return { Id = id; Text = text; Done = isDone }
    }

let draft : Codec<Draft> =
    Codec.record<Draft> {
        let! text = Codec.field "text" (Codec.string |> Codec.refine "1 to 200 characters" (fun s -> s.Trim() <> "" && s.Length <= 200)) _.Text
        return { Text = text }
    }

let listTodos = Endpoint.get "listTodos" (Route.at "/api/todos") (Codec.list todo)
let addTodo = Endpoint.post "addTodo" (Route.at "/api/todos") draft todo |> Endpoint.status 201
let toggleTodo = Endpoint.post "toggleTodo" (Route.one "/api/todos/{id}/toggle" Param.int) Codec.unit todo
let removeTodo = Endpoint.delete "removeTodo" (Route.one "/api/todos/{id}" Param.int) Codec.unit
