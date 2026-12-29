const from = (process.env.TS_SDK ?? "../../sdk") + "/../src"
const vendor = await Bun.file(from + "/TerraScale.Ui/wwwroot/vendor/datastar/datastar.js").text()
const script = vendor.split("\n").filter(line => !line.startsWith("//")).join("\n")
const html = (await Bun.file("page.html").text()).replace("@@STAR@@", () => script)
const literal = (s: string) => JSON.stringify(s).replaceAll("$", () => "$$")
const [intro, outro] = html.split("@@BOARD@@")
await Bun.write(".blood-build/page.blood", `namespace kitchen;
fn page(content: str) -> str {
 let s = ${literal(intro)}
 s.push(content)
 s.push(${literal(outro)})
 s
}
`)
