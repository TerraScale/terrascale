from terrascale_guest import App, Field, db, queues

app = App()


@app.post("/notes")
def notes(request):
    owner = request.require_user()["id"]
    page = db.query(collection="notes", where=Field("owner").eq(owner), limit=20)
    queues.send(queue="inbox", payload={"owner": owner, "count": len(page["items"])})
    return page["items"]


@app.on("on_queue_message")
def audit(event):
    db.upsert(collection="views", id=event.meta["id"], data=event.meta["payload"])
