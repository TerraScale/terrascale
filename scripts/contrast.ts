import { readdirSync, readFileSync } from "node:fs";
import { join, relative } from "node:path";

type Color = readonly [red: number, green: number, blue: number, alpha: number];
type Theme = "dark" | "light";
type Block = { file: string; selector: string; tokens: Map<string, string> };
type Rules = {
  grounds: readonly string[];
  overlays: readonly string[];
  states: readonly string[];
  quiet: readonly string[];
  text: readonly string[];
  tints: Readonly<Record<string, string>>;
  labels: readonly (readonly [text: string, fill: string])[];
  labelGrounds: readonly string[];
  onFill: readonly (readonly [text: string, fill: string])[];
  fills: readonly string[];
  apart: readonly string[];
  hovers: readonly (readonly [rest: string, hover: string])[];
  decorative: RegExp;
};

const minimum = 4.5;
const minimumFill = 3;
const minimumHoverDistance = 0.03;
const colorSyntax = /^(#|(rgba?|hsla?|hwb|lab|lch|oklab|oklch|color|color-mix|light-dark)\()/i;
const minimumDistance = 0.07;
const minimumWeakSightDistance = 0.08;
const labelTint = 0.14;
const selectedLabelTint = 0.1;
const root = join(import.meta.dir, "..");
const themes: readonly Theme[] = ["dark", "light"];

const site: Rules = {
  grounds: ["--ts-bg", "--ts-bg-alt", "--ts-surface", "--ts-surface-raised", "--ts-surface-hover", "--ts-sidebar-bg", "--ts-subnav-bg"],
  overlays: ["--ts-hover", "--ts-selected"],
  states: ["--ts-sidebar-bg", "--ts-surface-raised", "--ts-surface-hover"],
  quiet: ["--ts-subtle", "--ts-tok-com", "--ts-link"],
  text: [
    "--ts-ink", "--ts-ink-body", "--ts-muted", "--ts-subtle", "--ts-link", "--ts-accent", "--ts-accent-hover",
    "--ts-ok", "--ts-warn", "--ts-danger", "--ts-info",
    "--ts-cat-cobalt", "--ts-cat-sky", "--ts-cat-teal", "--ts-cat-emerald", "--ts-cat-slate",
    "--ts-tone-blue", "--ts-tone-teal", "--ts-tone-amber", "--ts-tone-rose", "--ts-tone-emerald", "--ts-tone-sky", "--ts-tone-slate",
    "--ts-tok-kw", "--ts-tok-str", "--ts-tok-num", "--ts-tok-type", "--ts-tok-fn", "--ts-tok-com", "--ts-chart-axis",
  ],
  tints: {
    "--ts-accent-soft": "--ts-accent",
    "--ts-ok-soft": "--ts-ok",
    "--ts-warn-soft": "--ts-warn",
    "--ts-danger-soft": "--ts-danger",
    "--ts-info-soft": "--ts-info",
  },
  labels: [
    ["--ts-ok", "--ts-fill-ok"], ["--ts-warn", "--ts-fill-warn"], ["--ts-danger", "--ts-fill-danger"], ["--ts-info", "--ts-fill-info"],
    ["--ts-cat-cobalt", "--ts-fill-cobalt"], ["--ts-cat-sky", "--ts-fill-sky"], ["--ts-cat-teal", "--ts-fill-teal"], ["--ts-cat-emerald", "--ts-fill-emerald"], ["--ts-cat-slate", "--ts-fill-slate"],
  ],
  labelGrounds: ["--ts-bg", "--ts-surface"],
  onFill: [
    ["--ts-accent-ink", "--ts-accent-fill"],
    ["--ts-accent-ink", "--ts-accent-fill-hover"],
    ["--ts-accent-ink", "--ts-danger-solid"],
    ["--ts-panel-ink", "--ts-panel-sand"],
    ["--ts-panel-ink", "--ts-panel-sky"],
    ["--ts-panel-ink", "--ts-panel-sage"],
  ],
  fills: ["accent", "ok", "warn", "danger", "info", "cobalt", "sky", "teal", "emerald", "slate"].map(name => `--ts-fill-${name}`),
  apart: ["--ts-fill-ok", "--ts-fill-warn", "--ts-fill-danger", "--ts-fill-info"],
  hovers: [["--ts-accent-fill", "--ts-accent-fill-hover"], ["--ts-accent", "--ts-accent-hover"]],
  decorative: /^--ts-(line|line-strong|control-line|control-line-hover|scrim|chart-grid|chart-baseline|chart-cursor)$/,
};

const apps: Rules = {
  grounds: ["--canvas", "--paper", "--surface-raised"],
  overlays: [],
  states: [],
  quiet: [],
  text: ["--ink", "--ink-body", "--muted", "--accent", "--accent-hover", "--success", "--warning", "--danger"],
  tints: {},
  labels: [],
  labelGrounds: [],
  onFill: [["--on-accent", "--ts-accent-fill"], ["--on-accent", "--ts-accent-fill-hover"]],
  fills: ["--fill-accent", "--fill-success", "--fill-warning", "--fill-danger"],
  apart: ["--fill-success", "--fill-warning", "--fill-danger"],
  hovers: [["--ts-accent-fill", "--ts-accent-fill-hover"], ["--accent", "--accent-hover"]],
  decorative: /^--(line|line-strong|control|control-hover)$/,
};

const listStyles = (directory: string): string[] =>
  readdirSync(directory, { recursive: true, withFileTypes: true })
    .filter(entry => entry.isFile() && entry.name.endsWith(".css"))
    .map(entry => join(entry.parentPath, entry.name))
    .filter(file => !/[\\/](node_modules|bin|obj|dist|vendor)[\\/]/.test(file))
    .sort();

const readBlocks = (file: string): Block[] =>
  [...readFileSync(file, "utf8").matchAll(/([^{};]+)\{([^{}]*)\}/g)]
    .map(match => ({
      file,
      selector: match[1]!.replace(/\s+/g, " ").trim(),
      tokens: new Map([...match[2]!.matchAll(/(--[\w-]+)\s*:\s*([^;]+)/g)].map(token => [token[1]!, token[2]!.trim()])),
    }))
    .filter(block => block.tokens.size > 0);

const splitArguments = (value: string): string[] => {
  const parts: string[] = [];
  let depth = 0;
  let start = 0;
  for (let index = 0; index < value.length; index++) {
    if (value[index] === "(") depth++;
    else if (value[index] === ")") depth--;
    else if (value[index] === "," && depth === 0) {
      parts.push(value.slice(start, index).trim());
      start = index + 1;
    }
  }
  return [...parts, value.slice(start).trim()];
};

const readColor = (value: string | undefined, tokens: ReadonlyMap<string, string>, theme: Theme): Color | undefined => {
  if (value === undefined) return undefined;
  const reference = /^var\((--[\w-]+)\)$/.exec(value);
  if (reference) return readColor(tokens.get(reference[1]!), tokens, theme);
  if (value.startsWith("light-dark(") && value.endsWith(")")) {
    const [light, dark] = splitArguments(value.slice("light-dark(".length, -1));
    return readColor(theme === "light" ? light : dark, tokens, theme);
  }
  const hex = /^#([0-9a-f]{3}|[0-9a-f]{6})$/i.exec(value)?.[1];
  if (hex) {
    const pairs = hex.length === 3 ? [...hex].map(digit => digit + digit) : hex.match(/../g)!;
    return [parseInt(pairs[0]!, 16) / 255, parseInt(pairs[1]!, 16) / 255, parseInt(pairs[2]!, 16) / 255, 1];
  }
  const rgb = /^rgba?\(\s*(\d+)[\s,]+(\d+)[\s,]+(\d+)(?:\s*[/,]\s*([\d.]+))?\s*\)$/.exec(value);
  return rgb ? [Number(rgb[1]) / 255, Number(rgb[2]) / 255, Number(rgb[3]) / 255, Number(rgb[4] ?? 1)] : undefined;
};

const over = (top: Color, ground: Color): Color => [
  top[0] * top[3] + ground[0] * (1 - top[3]),
  top[1] * top[3] + ground[1] * (1 - top[3]),
  top[2] * top[3] + ground[2] * (1 - top[3]),
  1,
];

const linear = (channel: number): number => (channel <= 0.04045 ? channel / 12.92 : ((channel + 0.055) / 1.055) ** 2.4);
const luminance = (color: Color): number => 0.2126 * linear(color[0]) + 0.7152 * linear(color[1]) + 0.0722 * linear(color[2]);

const contrast = (text: Color, ground: Color): number => {
  const first = luminance(over(text, ground));
  const second = luminance(ground);
  return (Math.max(first, second) + 0.05) / (Math.min(first, second) + 0.05);
};

const oklab = (color: Color): readonly [number, number, number] => {
  const [red, green, blue] = [linear(color[0]), linear(color[1]), linear(color[2])];
  const long = Math.cbrt(0.4122214708 * red + 0.5363325363 * green + 0.0514459929 * blue);
  const medium = Math.cbrt(0.2119034982 * red + 0.6806995451 * green + 0.1073969566 * blue);
  const short = Math.cbrt(0.0883024619 * red + 0.2817188376 * green + 0.6299787005 * blue);
  return [
    0.2104542553 * long + 0.793617785 * medium - 0.0040720468 * short,
    1.9779984951 * long - 2.428592205 * medium + 0.4505937099 * short,
    0.0259040371 * long + 0.7827717662 * medium - 0.808675766 * short,
  ];
};

const distance = (first: Color, second: Color): number => {
  const [a, b] = [oklab(first), oklab(second)];
  return Math.hypot(a[0] - b[0], a[1] - b[1], a[2] - b[2]);
};

const weakSights = {
  "red-blind": [[0.152286, 1.052583, -0.204868], [0.114503, 0.786281, 0.099216], [-0.003882, -0.048116, 1.051998]],
  "green-blind": [[0.367322, 0.860646, -0.227968], [0.280085, 0.672501, 0.047413], [-0.01182, 0.04294, 0.968881]],
} as const;

const encode = (channel: number): number => {
  const value = Math.min(1, Math.max(0, channel));
  return value <= 0.0031308 ? value * 12.92 : 1.055 * value ** (1 / 2.4) - 0.055;
};

const seenBy = (color: Color, sight: (typeof weakSights)[keyof typeof weakSights]): Color => {
  const [red, green, blue] = [linear(color[0]), linear(color[1]), linear(color[2])];
  const mix = (row: readonly [number, number, number]): number => encode(row[0] * red + row[1] * green + row[2] * blue);
  return [mix(sight[0]), mix(sight[1]), mix(sight[2]), 1];
};

const problems = new Set<string>();
let pairs = 0;

const check = (scope: string, theme: Theme, tokens: ReadonlyMap<string, string>, rules: Rules): void => {
  const color = (name: string): Color | undefined => {
    const value = readColor(tokens.get(name), tokens, theme);
    if (value === undefined) problems.add(`${scope} (${theme}): ${name} is ${tokens.get(name) ?? "missing"}, which this check cannot read; write it as #rrggbb or rgb()`);
    return value;
  };
  const known = new Set([...rules.grounds, ...rules.overlays, ...rules.text, ...rules.fills, ...Object.keys(rules.tints), ...rules.onFill.flat()]);
  for (const [name] of tokens) {
    if (known.has(name) || rules.decorative.test(name) || !colorSyntax.test(tokens.get(name)!)) continue;
    if (rules === site && !name.startsWith("--ts-")) continue;
    if (tokens.get(name)!.startsWith("var(")) continue;
    problems.add(`${scope}: ${name} is a color without a role; add it to scripts/contrast.ts`);
  }
  const expect = (text: string, ground: Color, where: string, needed = minimum): void => {
    const value = color(text);
    if (value === undefined) return;
    pairs++;
    const ratio = contrast(value, ground);
    if (ratio < needed) problems.add(`${scope} (${theme}): ${text} on ${where} is ${ratio.toFixed(2)}:1, needed ${needed}:1`);
  };
  for (const groundName of rules.grounds) {
    const ground = color(groundName);
    if (ground === undefined) continue;
    for (const text of rules.text) expect(text, ground, groundName);
    for (const fill of rules.fills) expect(fill, ground, groundName, minimumFill);
    if (rules.states.includes(groundName)) continue;
    for (const overlayName of rules.overlays) {
      const overlay = color(overlayName);
      if (overlay === undefined) continue;
      for (const text of rules.text.filter(name => !rules.quiet.includes(name))) expect(text, over(overlay, ground), `${overlayName} over ${groundName}`);
    }
    for (const [tintName, text] of Object.entries(rules.tints)) {
      const tint = color(tintName);
      if (tint !== undefined) expect(text, over(tint, ground), `${tintName} over ${groundName}`);
    }
  }
  for (const groundName of rules.labelGrounds) {
    const ground = color(groundName);
    const selected = color("--ts-selected");
    if (ground === undefined) continue;
    for (const [label, fill] of rules.labels) {
      const value = color(fill);
      if (value === undefined) continue;
      expect(label, over([value[0], value[1], value[2], labelTint], ground), `${fill} tint over ${groundName}`);
      if (selected !== undefined) expect(label, over([value[0], value[1], value[2], selectedLabelTint], over(selected, ground)), `${fill} tint over a selected row on ${groundName}`);
    }
  }
  for (const [text, fillName] of rules.onFill) {
    const fill = color(fillName);
    if (fill !== undefined) expect(text, fill, fillName);
  }
  for (const [restName, hoverName] of rules.hovers) {
    const rest = color(restName);
    const hover = color(hoverName);
    if (rest === undefined || hover === undefined) continue;
    pairs++;
    const apart = distance(rest, hover);
    if (apart < minimumHoverDistance) problems.add(`${scope} (${theme}): ${hoverName} is only ${apart.toFixed(3)} away from ${restName}, needed ${minimumHoverDistance}`);
  }
  for (const [index, firstName] of rules.apart.entries()) {
    for (const secondName of rules.apart.slice(index + 1)) {
      const [first, second] = [color(firstName), color(secondName)];
      if (first === undefined || second === undefined) continue;
      pairs++;
      const apart = distance(first, second);
      for (const [sight, matrix] of Object.entries(weakSights)) {
        const seen = distance(seenBy(first, matrix), seenBy(second, matrix));
        if (seen < minimumWeakSightDistance) problems.add(`${scope} (${theme}): ${firstName} and ${secondName} look alike to ${sight} people (${seen.toFixed(3)}, needed ${minimumWeakSightDistance})`);
      }
      if (apart < minimumDistance) problems.add(`${scope} (${theme}): ${firstName} and ${secondName} look alike (${apart.toFixed(3)}, needed ${minimumDistance})`);
    }
  }
};

const merge = (...maps: ReadonlyMap<string, string>[]): Map<string, string> => new Map(maps.flatMap(map => [...map]));
const isLight = (selector: string): boolean => selector.includes('[data-theme="light"]');
const followsBrowser = (selector: string): boolean => selector.includes('[data-theme="system"]');
const withoutTheme = (selector: string): string => selector.replace(/:root(\[data-theme="(light|dark)"\])?/g, "").trim();
const rootSelector = (selector: string): boolean => selector.split(",").every(part => withoutTheme(part) === "" && part.includes(":root"));
const define = (blocks: readonly Block[], names: ReadonlySet<string>): Block[] => blocks.filter(block => [...block.tokens.keys()].some(name => names.has(name)));

const styles = listStyles(join(root, "src")).filter(file => !file.endsWith("apps.css"));
const siteBlocks = styles.flatMap(readBlocks);
const roots = siteBlocks.filter(block => rootSelector(block.selector));
const darkRoot = merge(...roots.filter(block => !isLight(block.selector)).map(block => block.tokens));
const lightRoot = merge(darkRoot, ...roots.filter(block => isLight(block.selector)).map(block => block.tokens));
const siteTokens: Readonly<Record<Theme, Map<string, string>>> = { dark: darkRoot, light: lightRoot };
for (const theme of themes) check("shared tokens", theme, siteTokens[theme], site);

const siteNames = new Set([...site.grounds, ...site.text, ...site.fills, ...Object.keys(site.tints), ...site.onFill.flat()]);
const scoped = define(siteBlocks.filter(block => !rootSelector(block.selector)), siteNames);
const browserLightRoot = merge(lightRoot, ...scoped.filter(block => block.selector === ':root[data-theme="system"]').map(block => block.tokens));
for (const block of scoped.filter(candidate => !isLight(candidate.selector))) {
  const scope = `${relative(root, block.file)} ${block.selector}`;
  if (followsBrowser(block.selector)) {
    check(scope, "light", merge(browserLightRoot, block.tokens), site);
    continue;
  }
  const light = scoped.filter(candidate => isLight(candidate.selector) && withoutTheme(candidate.selector) === withoutTheme(block.selector));
  check(scope, "dark", merge(darkRoot, block.tokens), site);
  check(scope, "light", merge(lightRoot, block.tokens, ...light.map(candidate => candidate.tokens)), site);
}

const appNames = new Set([...apps.grounds, ...apps.text, ...apps.fills, "--ts-accent-fill"]);
const appStyles = join(root, "src/TerraScale.Ui/wwwroot/apps.css");
const appBlocks = define(readBlocks(appStyles), appNames);
const appBase = appBlocks.find(block => block.tokens.has("--canvas"));
if (appBase === undefined) {
  problems.add(`${relative(root, appStyles)}: no base colors found`);
} else {
  for (const theme of themes) {
    for (const block of appBlocks) check(`${relative(root, appStyles)} ${block.selector}`, theme, merge(appBase.tokens, block.tokens), apps);
  }
}

const graphic = /((svg|icon|dot|spinner|spark|glyph|caret|chevron|swatch|chart-tone|chart-zero-line|region-pin)[\w-]*(\[[^\]]*\]|\.[\w-]+|:{1,2}[\w-]+)*|\[data-icon[^\]]*\])$/i;
for (const file of listStyles(join(root, "src"))) {
  for (const [, selector, body] of readFileSync(file, "utf8").matchAll(/([^{};]+)\{([^{}]*)\}/g)) {
    const used = /(?:^|[;\s])color\s*:\s*(var\(--(?:ts-)?(?:fill-[\w-]+|tone-fill)\b[^;]*)/.exec(body!);
    if (used === null) continue;
    const names = selector!.trim().replace(/^:is\((.*)\)$/s, "$1").replace(/:(is|not|has|where)\([^()]*\)/g, "");
    for (const part of names.split(",").map(name => name.trim()).filter(name => !graphic.test(name))) {
      problems.add(`${relative(root, file)} ${part}: ${used[1]} is for bars, lines, dots and icons; text needs the darker color`);
    }
  }
}

if (problems.size > 0) {
  console.error([...problems].join("\n"));
  console.error(`contrast: ${problems.size} problem(s) in ${pairs} pairs`);
  process.exit(1);
}
console.log(`ok (${pairs} pairs)`);
