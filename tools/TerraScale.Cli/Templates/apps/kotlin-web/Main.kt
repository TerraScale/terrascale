import terrascale.*
import kotlinx.serialization.Serializable

@Serializable
data class Note(val title: String)

fun main() = app {
    val notes = collection<Note>("notes")
    fun home(request: Request): Response {
        val items = notes.query(limit = 50).items.joinToString("") { "<li>" + escapeHtml(it.data.title) + "</li>" }
        return html("""
            <!doctype html><meta charset=utf-8><title>Notes</title>${autoUpdateScript(request)}<h1>Notes</h1>
            <form method=post><label>Title <input name=title required maxlength=120></label>
            <button>Add note</button></form><ul>$items</ul>
        """)
    }
    get("/") { home(it) }
    post("/") {
        val title = it.form("title").orEmpty()
        if (title.isEmpty()) return@post text("Title required", 400)
        notes.insert(Note(title))
        home(it)
    }
}
