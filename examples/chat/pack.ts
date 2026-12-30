const html = await Bun.file("page.html").text()
const code = await Bun.file("client.js").text()
const literal = (s: string) => JSON.stringify(s).replaceAll("$", () => "$$")
await Bun.write(".blood-build/page.blood", `namespace chat;
fn page() -> str {
 ${literal(html.replace("@@CODE@@", () => code))}
}
`)
