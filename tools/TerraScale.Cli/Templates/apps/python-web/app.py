from html import escape
from terrascale_guest import App, Response, auto_update_script, db

app = App()


@app.get("/")
def home(request):
    notes = db.query(collection="notes", limit=50)["items"]
    items = "".join(f"<li>{escape(note['data']['title'])}</li>" for note in notes)
    return Response(
        f"<!doctype html><meta charset=utf-8><title>Notes</title>{auto_update_script(request)}<h1>Notes</h1>"
        "<form method=post><label>Title <input name=title required maxlength=120></label>"
        f"<button>Add note</button></form><ul>{items}</ul>",
        content_type="text/html; charset=utf-8",
    )


@app.post("/")
def add(request):
    title = request.form().get("title")
    if not title:
        return Response("Title required", 400)
    db.insert(collection="notes", data={"title": title})
    return home(request)
