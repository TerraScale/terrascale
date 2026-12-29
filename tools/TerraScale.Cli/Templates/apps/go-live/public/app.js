const pill = document.getElementById("live-state");
const feed = document.getElementById("feed");

function setState(state, text) {
  if (!pill) return;
  pill.dataset.state = state;
  const label = pill.querySelector("span:last-child");
  if (label) label.textContent = text;
}

if (typeof EventSource !== "undefined" && feed) {
  const source = new EventSource("/live");
  source.addEventListener("open", () => setState("connected", "Live"));
  source.addEventListener("error", () => setState("offline", "Reconnecting"));
  source.addEventListener("elements", (event) => {
    try {
      const payload = JSON.parse(event.data);
      if (payload && typeof payload.html === "string") {
        const template = document.createElement("template");
        template.innerHTML = payload.html;
        const next = template.content.querySelector("#feed");
        const current = document.getElementById("feed");
        if (next && current) current.replaceWith(next);
      }
    } catch {
      setState("offline", "Reconnecting");
    }
  });
}

const form = document.getElementById("pulse-form");
if (form) {
  form.addEventListener("submit", async (event) => {
    event.preventDefault();
    const data = new URLSearchParams(new FormData(form));
    const response = await fetch("/pulse", {
      method: "POST",
      headers: { accept: "application/json", "content-type": "application/x-www-form-urlencoded" },
      body: data.toString(),
    });
    if (response.ok) {
      const msg = form.querySelector("textarea[name=message]");
      if (msg) msg.value = "";
      return;
    }
    window.location.assign("/?error=save");
  });
}
