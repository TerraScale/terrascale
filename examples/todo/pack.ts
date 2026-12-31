const html = await Bun.file("page.html").text()
const literal = JSON.stringify(html).replaceAll("$", () => "$$")
await Bun.write(".blood-build/page.blood", `namespace todo;
fn page() -> str { ${literal} }
`)
