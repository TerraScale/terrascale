import terrascale.*

fun main() = app {
    get("/") { html("<h1>Hello from Kotlin</h1>") }
    get("/hello/:name") { html("<h1>Hello " + escapeHtml(it.params.getValue("name")) + "</h1>") }
}
