struct Note: Codable {
    let title: String
}

func handle(_ request: Request) throws -> Response {
    let notes = Documents<Note>("notes")
    func home() throws -> Response {
        let items = try notes.query(limit: 50).items.map { "<li>" + escapeHTML($0.data.title) + "</li>" }.joined()
        return .html("""
        <!doctype html><meta charset=utf-8><title>Notes</title>\(autoUpdateScript(request))<h1>Notes</h1>
        <form method=post><label>Title <input name=title required maxlength=120></label>
        <button>Add note</button></form><ul>\(items)</ul>
        """)
    }
    var router = Router()
    router.route("GET", "/") { _, _ in try home() }
    router.route("POST", "/") { request, _ in
        guard let title = request.form["title"], !title.isEmpty else { return .text("Title required", status: 400) }
        _ = try notes.insert(Note(title: title))
        return try home()
    }
    return try router(request)
}
