using System.Security.Cryptography;
using System.Text;

namespace TerraScale.Server.Features.Hosting.Edge.Updates;

internal static class AppUpdateScript
{
    public const string ScriptPath = "/_ts/u.js";
    public const string VersionPath = "/_ts/v";
    public const string ContentType = "application/javascript; charset=utf-8";

    public const string Source = """
        (() => {
          "use strict";
          const me = document.currentScript;
          if (!me || window.tsUpdate || typeof fetch !== "function") return;
          const seconds = (name, fallback, least) => {
            const value = Number(me.dataset[name]);
            return (value > 0 ? Math.max(value, least) : fallback) * 1000;
          };
          const idleAfter = seconds("idle", 60, 5);
          const askEvery = seconds("every", 300, 30);
          const retryAfter = 120000;
          const versionUrl = new URL("v", me.src).href;
          const triedKey = "ts-update-tried:" + new URL(versionUrl).pathname;
          let mine = "", next = "", held = false, leaving = false, asking = false;
          let lastUse = Date.now(), lastAsked = 0;

          const unsaved = () => {
            for (const field of document.querySelectorAll("input, textarea, select")) {
              if (field.type === "hidden" || field.type === "search" || field.readOnly || field.disabled || field.closest("[data-ts-saved]")) continue;
              if (field instanceof HTMLSelectElement) {
                const options = [...field.options], chosen = options.some(option => option.defaultSelected);
                if (chosen ? options.some(option => option.selected !== option.defaultSelected) : !field.multiple && field.selectedIndex > 0) return true;
              } else if (field.type === "file" ? field.files.length > 0
                : field.type === "checkbox" || field.type === "radio" ? field.checked !== field.defaultChecked
                : field.type !== "range" && field.type !== "color" && field.value !== field.defaultValue) return true;
            }
            return false;
          };
          const playing = () => [...document.querySelectorAll("video, audio")].some(media => !media.paused && !media.ended);
          const editing = () => document.activeElement?.isContentEditable === true;
          const busy = () => document.querySelector("[data-ts-keep], dialog[open], [aria-busy=\"true\"]") !== null
            || playing() || editing() || String(getSelection() || "").length > 0 || unsaved();
          const triedLately = () => {
            try { return Date.now() - Number(sessionStorage.getItem(triedKey) || 0) < retryAfter; } catch { return true; }
          };
          const apply = () => {
            if (leaving) return;
            try { sessionStorage.setItem(triedKey, String(Date.now())); } catch { }
            leaving = true;
            location.reload();
          };
          const refreshIfIdle = () => {
            if (!next || held || leaving || triedLately() || busy()) return;
            if (!document.hidden && Date.now() - lastUse < idleAfter) return;
            apply();
          };
          const ask = async () => {
            if (asking || leaving || !navigator.onLine || lastAsked && Date.now() - lastAsked < askEvery) return;
            asking = true;
            lastAsked = Date.now();
            try {
              const response = await fetch(versionUrl, { cache: "no-store", credentials: "same-origin" });
              const served = response.ok ? (await response.text()).trim() : "";
              if (!/^[0-9a-f]{8,64}$/.test(served)) return;
              if (!mine) mine = served;
              if (served === mine) { next = ""; return; }
              if (served === next) return;
              next = served;
              held = !dispatchEvent(new CustomEvent("ts:update", { cancelable: true, detail: { version: served, apply } }));
            } catch { } finally { asking = false; }
          };

          window.tsUpdate = { get available() { return next !== ""; }, apply };
          const used = () => { lastUse = Date.now(); };
          for (const event of ["pointerdown", "pointermove", "keydown", "wheel", "touchstart", "input"]) {
            addEventListener(event, used, { capture: true, passive: true });
          }
          document.addEventListener("visibilitychange", () => { used(); ask(); refreshIfIdle(); });
          setInterval(() => { ask(); refreshIfIdle(); }, Math.min(15000, idleAfter));
          ask();
        })();
        """;

    public static readonly byte[] Bytes = Encoding.UTF8.GetBytes(Source);

    public static readonly string ETag = $"\"{Convert.ToHexStringLower(SHA256.HashData(Bytes).AsSpan(0, 8))}\"";
}
