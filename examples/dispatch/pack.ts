const from = (process.env.TS_SDK ?? "../../sdk") + "/../src"
const vendor = await Bun.file(from + "/TerraScale.Ui/wwwroot/vendor/datastar/datastar.js").text()
const script = vendor.split("\n").filter(line => !line.startsWith("//")).join("\n")
const html = (await Bun.file("page.html").text()).replace("@@STAR@@", () => script)
const client = await Bun.file("client.js").text()
const styles = await Bun.file("style.css").text()
const literal = (s: string) => JSON.stringify(s).replaceAll("$", () => "$$")
const [intro, outro] = html.replace("@@CLIENT@@", () => client).replace("@@STYLE@@", () => styles).split("@@BOARD@@")
await Bun.write(".blood-build/page.blood", `namespace dispatch;
fn page(content: str) -> str {
 let s = ${literal(intro)}
 s.push(content)
 s.push(${literal(outro)})
 s
}
`)
