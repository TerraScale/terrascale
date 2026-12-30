from terrascale_guest import App, html

app = App()


@app.get("/")
def home(request):
    return html("<h1>Hello, {name}!</h1>", name="TerraScale")
