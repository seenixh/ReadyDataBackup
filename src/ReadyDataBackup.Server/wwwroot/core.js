/* Ready Data Backup web dashboard — core: API client, formatting, themes, dialogs, routing, sign-in, shell. */
"use strict";

const RDB = { pages: {}, session: null, page: null, timer: null };

// ---- DOM helper (never uses innerHTML for data) -------------------------------------------------
function h(tag, props, ...kids) {
  const el = document.createElement(tag);
  if (props) {
    for (const [k, v] of Object.entries(props)) {
      if (v == null || v === false) continue;
      if (k.startsWith("on") && typeof v === "function") el.addEventListener(k.slice(2), v);
      else if (k === "class") el.className = v;
      else if (k === "style" && typeof v === "object") Object.assign(el.style, v);
      else if (k === "value") el.value = v;
      else if (k === "checked") el.checked = !!v;
      else if (k === "html") throw new Error("no html");
      else if (v === true) el.setAttribute(k, "");
      else el.setAttribute(k, v);
    }
  }
  for (const c of kids.flat(Infinity)) {
    if (c == null || c === false) continue;
    el.append(c instanceof Node ? c : String(c));
  }
  return el;
}
const $ = (s, r = document) => r.querySelector(s);
function clear(el) { while (el.firstChild) el.firstChild.remove(); return el; }
/** Replaces the children of el, skipping null/false (Element.append would print them as text). */
function fill(el, ...kids) { clear(el); for (const c of kids.flat(Infinity)) if (c != null && c !== false) el.append(c); return el; }

// ---- API ----------------------------------------------------------------------------------------
class ApiError extends Error { constructor(msg, status, data) { super(msg); this.status = status; this.data = data; } }

async function api(method, path, body) {
  const opts = { method, headers: { "X-RDB": "1" }, credentials: "same-origin", cache: "no-store" };
  if (body !== undefined) { opts.headers["Content-Type"] = "application/json"; opts.body = JSON.stringify(body); }
  let r;
  try { r = await fetch("/api" + path, opts); }
  catch (e) { throw new ApiError("Can't reach the server. Check the connection and that the Ready Data Backup service is running.", 0); }
  const ct = r.headers.get("content-type") || "";
  const data = ct.includes("json") ? await r.json().catch(() => null) : await r.text();
  if (r.status === 401 && !path.startsWith("/auth")) { showLogin(); throw new ApiError("Please sign in.", 401); }
  if (!r.ok) throw new ApiError((data && data.error) || (typeof data === "string" && data) || r.statusText, r.status, data);
  return data;
}
const GET = (p) => api("GET", p);
const POST = (p, b) => api("POST", p, b === undefined ? {} : b);
const PUT = (p, b) => api("PUT", p, b);
const DEL = (p) => api("DELETE", p);
const enc = encodeURIComponent;
/** A job's source as people know it: "OFFICE-PC: C:\Users\Ann\Documents" for another PC's folder. */
const srcText = (j) => j.network ? `${j.network.computer}: ${j.network.localPath}` + (j.includeFiles && j.includeFiles.length ? ` (${j.includeFiles.length} file${j.includeFiles.length === 1 ? "" : "s"})` : "") : j.sourcePath;

// ---- Formatting ---------------------------------------------------------------------------------
function fmtBytes(n) {
  if (n == null || n < 0) return "—";
  const u = ["B", "KB", "MB", "GB", "TB", "PB"]; let i = 0;
  while (n >= 1024 && i < u.length - 1) { n /= 1024; i++; }
  return (i === 0 ? n : n.toFixed(n >= 100 ? 0 : n >= 10 ? 1 : 2)) + " " + u[i];
}
const fmtNum = (n) => n == null ? "—" : Number(n).toLocaleString();
function toDate(v) { if (!v) return null; const d = new Date(v); return isNaN(d) || d.getFullYear() > 9000 ? null : d; }
function fmtTime(v, opts) {
  const d = toDate(v); if (!d) return "—";
  const now = new Date(), y = new Date(now); y.setDate(now.getDate() - 1);
  const tm = d.toLocaleTimeString([], { hour: "numeric", minute: "2-digit" });
  if (d.toDateString() === now.toDateString()) return "Today " + tm;
  if (d.toDateString() === y.toDateString()) return "Yesterday " + tm;
  const t = new Date(now); t.setDate(now.getDate() + 1);
  if (d.toDateString() === t.toDateString()) return "Tomorrow " + tm;
  return d.toLocaleDateString([], { month: "short", day: "numeric", year: d.getFullYear() === now.getFullYear() ? undefined : "numeric", ...(opts || {}) }) + " " + tm;
}
function fmtRel(v) {
  const d = toDate(v); if (!d) return "never";
  const s = (Date.now() - d.getTime()) / 1000, a = Math.abs(s), fut = s < 0;
  const w = a < 45 ? "just now" : a < 5400 ? Math.round(a / 60) + " min" : a < 129600 ? Math.round(a / 3600) + " h" : Math.round(a / 86400) + " days";
  return w === "just now" ? w : fut ? "in " + w : w + " ago";
}
function fmtDur(sec) {
  if (sec == null) return "—"; sec = Math.round(sec);
  if (sec < 60) return sec + "s";
  const m = Math.floor(sec / 60), s = sec % 60;
  if (m < 60) return m + "m " + String(s).padStart(2, "0") + "s";
  return Math.floor(m / 60) + "h " + String(m % 60).padStart(2, "0") + "m";
}
const HEALTH = { Good: "s-good", Warning: "s-warn", Error: "s-bad", Running: "s-running", Info: "s-info", Neutral: "s-neutral" };
const OUTCOME = { Success: "s-good", Warning: "s-warn", Failed: "s-bad", SafetyHold: "s-bad", Cancelled: "s-warn", Skipped: "s-neutral", Running: "s-running", Preview: "s-info" };
const LEVEL = { Info: "s-info", Success: "s-good", Warning: "s-warn", Error: "s-bad" };
const OUTCOME_TEXT = { SafetyHold: "Safety hold" };
const pill = (text, cls, plain) => h("span", { class: "pill " + (cls || "s-neutral") + (plain ? " plain" : "") }, text);
const outcomePill = (o) => pill(OUTCOME_TEXT[o] || o || "—", OUTCOME[o]);

// ---- Themes -------------------------------------------------------------------------------------
const THEMES = [
  { id: "system", name: "Match device", sw: ["#ffffff", "#1d2024"] },
  { id: "light", name: "Light", sw: ["#ffffff", "#f4f6f8"] },
  { id: "grey", name: "Grey", sw: ["#eef0f2", "#e3e5e8"] },
  { id: "medium-grey", name: "Medium grey", sw: ["#bfc3c9", "#a9aeb5"] },
  { id: "dark-grey", name: "Dark grey", sw: ["#404349", "#34373c"] },
  { id: "dark", name: "Dark", sw: ["#1d2024", "#141619"] },
];
function themePref() { try { return localStorage.getItem("rdb.theme") || "system"; } catch { return "system"; } }
function applyTheme(pref) {
  pref = pref || themePref();
  const actual = pref === "system" ? (matchMedia("(prefers-color-scheme: dark)").matches ? "dark" : "light") : pref;
  document.documentElement.dataset.theme = actual;
  const meta = $('meta[name="theme-color"]');
  if (meta) meta.content = getComputedStyle(document.documentElement).getPropertyValue("--surface").trim() || "#1d2024";
}
function setTheme(pref) { try { localStorage.setItem("rdb.theme", pref); } catch { } applyTheme(pref); }
matchMedia("(prefers-color-scheme: dark)").addEventListener("change", () => applyTheme());
applyTheme();

function themePicker(onChange) {
  const wrap = h("div", { class: "themes", role: "radiogroup", "aria-label": "Theme" });
  const draw = () => {
    clear(wrap);
    const cur = themePref();
    for (const t of THEMES) {
      wrap.append(h("button", {
        class: "theme-opt" + (t.id === cur ? " on" : ""), role: "radio", "aria-checked": String(t.id === cur), type: "button",
        onclick: () => { setTheme(t.id); draw(); onChange && onChange(t.id); },
      },
        h("div", { class: "sw", style: t.id === "system" ? { background: `linear-gradient(135deg, ${t.sw[0]} 50%, ${t.sw[1]} 50%)` } : { background: t.sw[1] } },
          h("i", { style: { background: t.id === "system" ? "transparent" : t.sw[0], borderBottom: t.id === "system" ? "0" : "1px solid rgba(128,128,128,.35)" } })),
        h("span", null, t.name)));
    }
  };
  draw();
  return wrap;
}

// ---- Toasts and dialogs -------------------------------------------------------------------------
function toast(msg, kind = "info", ms = 4500) {
  const t = h("div", { class: "toast " + kind, role: kind === "bad" ? "alert" : "status" }, msg);
  $("#toasts").append(t);
  setTimeout(() => t.remove(), ms);
}
function fail(e) { if (e && e.status === 401) return; toast(e && e.message ? e.message : String(e), "bad", 7000); }

/** Shows a dialog. buttons: [{label, value, primary, danger}]; resolves with the clicked value (or null). */
function dialog(title, body, buttons, opts = {}) {
  return new Promise((resolve) => {
    const close = (v) => { ov.remove(); document.removeEventListener("keydown", onKey); resolve(v); };
    const onKey = (e) => { if (e.key === "Escape") close(null); };
    const foot = h("div", { class: "df" }, (buttons || [{ label: "Close", value: null }]).map((b) =>
      h("button", { type: "button", class: b.primary ? "primary" : b.danger ? "danger" : "", onclick: async (ev) => {
        if (b.action) {
          const btn = ev.currentTarget; btn.disabled = true; btn.classList.add("busy");
          try { const r = await b.action(); if (r === false) { btn.disabled = false; btn.classList.remove("busy"); return; } close(r === undefined ? b.value : r); }
          catch (e) { fail(e); btn.disabled = false; btn.classList.remove("busy"); }
        } else close(b.value);
      } }, b.label)));
    const ov = h("div", { class: "overlay", onclick: (e) => { if (e.target === ov && !opts.modal) close(null); } },
      h("div", { class: "dialog" + (opts.wide ? " wide" : ""), role: "dialog", "aria-modal": "true", "aria-label": title },
        h("div", { class: "dh" }, title), h("div", { class: "db" }, body), foot));
    document.addEventListener("keydown", onKey);
    document.body.append(ov);
    const f = ov.querySelector("input, select, textarea") || ov.querySelector(".df button.primary");
    if (f) setTimeout(() => f.focus(), 30);
  });
}
const confirmDlg = (title, text, ok = "OK", danger = false) =>
  dialog(title, h("p", null, text), [{ label: "Cancel", value: false }, { label: ok, value: true, primary: !danger, danger }]).then((v) => v === true);

async function showText(title, path, downloadPath) {
  const pre = h("pre", null, "Loading…");
  const btns = [{ label: "Close", value: null }];
  if (downloadPath) btns.unshift({ label: "Download", action: () => { download(downloadPath); return false; } });
  dialog(title, pre, btns, { wide: true });
  try { pre.textContent = (await GET(path)) || "(empty)"; } catch (e) { pre.textContent = e.message; }
}
function download(path) { const a = h("a", { href: "/api" + path, download: "" }); document.body.append(a); a.click(); a.remove(); }

/** Server-side folder browser. Resolves with the chosen full path, or null. */
function pickFolder(title, start) {
  return new Promise((resolve) => {
    let cur = "";
    const input = h("input", { type: "text", placeholder: "Type a path, e.g. E:\\Photos", value: start || "" });
    const crumbs = h("div", { class: "crumbs" });
    const list = h("div", { class: "picker-list" }, h("div", { class: "loading" }, h("span", { class: "spinner" })));
    const note = h("div", { class: "small muted", style: { marginTop: "6px" } });
    async function go(path) {
      try {
        const r = await GET("/fs?path=" + enc(path || ""));
        cur = r.path; input.value = r.path;
        fill(crumbs, h("button", { class: "ghost small", type: "button", onclick: () => go("") }, "This PC"));
        if (r.path) {
          const parts = r.path.replace(/\\$/, "").split("\\"); let acc = "";
          parts.forEach((p, i) => { acc += (i === 0 ? p + "\\" : (i > 1 ? "\\" : "") + p); const target = acc; crumbs.append(h("span", { class: "faint" }, "›"), h("button", { class: "ghost small", type: "button", onclick: () => go(target) }, p)); });
        }
        clear(list);
        if (!r.entries.length) list.append(h("div", { class: "empty" }, r.path ? "No folders here." : "No drives found."));
        for (const e of r.entries) {
          list.append(h("div", { class: "it" + (e.hidden ? " hiddenf" : ""), tabindex: "0", onclick: () => go(e.path), onkeydown: (ev) => { if (ev.key === "Enter") go(e.path); } },
            h("span", null, e.isDrive ? "🖴" : "📁"), h("span", { class: "grow ellipsis" }, e.name + (e.label ? `  (${e.label})` : "")),
            e.isDrive && e.total ? h("span", { class: "small muted nowrap" }, fmtBytes(e.free) + " free of " + fmtBytes(e.total)) : null));
        }
        note.textContent = r.truncated ? "Showing the first 5,000 folders." : "";
      } catch (e) { fail(e); }
    }
    const body = h("div", { class: "stack" }, h("div", { class: "input-row" }, input, h("button", { type: "button", onclick: () => go(input.value) }, "Go")), crumbs, list, note,
      h("div", { class: "small muted" }, "Folders on the server (" + (RDB.session?.machine || "") + "). Click to open; then choose “Use this folder”."));
    input.addEventListener("keydown", (e) => { if (e.key === "Enter") go(input.value); });
    dialog(title, body, [{ label: "Cancel", value: null }, { label: "Use this folder", primary: true, action: () => { const v = input.value.trim(); if (!v) { toast("Open a folder first.", "warn"); return false; } return v; } }], { wide: true })
      .then(resolve);
    go(start || "");
  });
}

// ---- Shell and routing --------------------------------------------------------------------------
const NAV = [
  { id: "dashboard", label: "Dashboard", ico: "◉" },
  { id: "jobs", label: "Backup jobs", short: "Jobs", ico: "⇄" },
  { id: "history", label: "History", ico: "☰" },
  { id: "restore", label: "Restore", ico: "↺" },
  { id: "drives", label: "Drives & schedule", short: "Drives", ico: "🖴" },
  { id: "diagnostics", label: "Diagnostics", ico: "⚙" },
  { id: "settings", label: "Settings", ico: "✎" },
];

function route() {
  const parts = (location.hash.replace(/^#\/?/, "") || "dashboard").split("/").map(decodeURIComponent);
  return { name: parts[0], args: parts.slice(1) };
}
const go = (hash) => { if (location.hash === hash) render(); else location.hash = hash; };

function shell() {
  // Narrow screens show the short label.
  const nav = h("nav", { class: "nav", "aria-label": "Main" }, NAV.map((n) =>
    h("a", { href: "#/" + n.id, "data-id": n.id }, h("span", { class: "ico", "aria-hidden": "true" }, n.ico),
      h("span", { class: "label-long" }, n.label), h("span", { class: "short-label" }, n.short || n.label))));
  const pauseChip = h("span", { id: "pausechip" });
  const updateChip = h("span", { id: "updatechip" });
  return h("div", null,
    h("header", { class: "topbar" },
      h("a", { class: "brand", href: "#/dashboard" }, h("img", { src: "/icon.png", alt: "" }), h("span", null, "Ready Data Backup"),
        h("span", { class: "machine" }, "· " + (RDB.session?.machine || ""))),
      h("span", { class: "spacer" }), updateChip, pauseChip,
      h("button", { class: "ghost", type: "button", title: "Theme", "aria-label": "Theme", onclick: quickTheme }, "◐"),
      h("button", { class: "ghost", type: "button", onclick: signOut }, "Sign out")),
    h("div", { class: "layout" }, nav, h("main", { id: "main" })));
}
// Short labels only on narrow screens.
document.head.append(h("style", null, ".short-label{display:none}@media (max-width:860px){.short-label{display:inline}}"));

function quickTheme() {
  dialog("Theme", h("div", { class: "stack" }, h("p", { class: "muted" }, "Applies to this browser only."), themePicker()), [{ label: "Done", value: null, primary: true }]);
}

/** Where the project lives: source code, versions and problem reports. */
const REPO_URL = "https://github.com/seenixh/ReadyDataBackup";

function setUpdateChip(update) {
  const el = $("#updatechip"); if (!el) return;
  clear(el);
  if (update) el.append(h("a", { href: update.url, target: "_blank", rel: "noopener noreferrer", class: "pill s-info",
    title: "A new version is on GitHub. Install it from the desktop app on the server: Settings › Updates." }, "Update " + update.version));
}

function setPauseChip(pause) {
  const el = $("#pausechip"); if (!el) return;
  clear(el);
  if (pause) el.append(h("a", { href: "#/dashboard", class: "pill s-warn", title: "Scheduled backups are paused " + pause.description }, "Paused"));
}

async function render() {
  if (RDB.timer) { clearTimeout(RDB.timer); RDB.timer = null; }
  if (RDB.page && RDB.page.dispose) { try { RDB.page.dispose(); } catch { } }
  RDB.page = null;
  if (!RDB.session) return;
  if (!$("#main")) { fill($("#app"), shell()); }
  const r = route();
  const page = RDB.pages[r.name] || RDB.pages.dashboard;
  document.querySelectorAll(".nav a").forEach((a) => a.classList.toggle("active", a.dataset.id === (RDB.pages[r.name] ? (page.nav || r.name) : "dashboard")));
  const main = clear($("#main"));
  main.append(h("div", { class: "loading" }, h("span", { class: "spinner" })));
  const token = {};
  RDB.page = token;
  try {
    const ctl = await page.render(main, ...r.args);
    if (RDB.page !== token) { ctl && ctl.dispose && ctl.dispose(); return; }
    RDB.page = ctl || token;
    window.scrollTo(0, 0);
  } catch (e) {
    if (RDB.page !== token) return;
    fill(main, h("div", { class: "card" }, h("h2", null, "Couldn't load this page"), h("p", { class: "t-bad" }, e.message),
      h("button", { type: "button", onclick: () => render() }, "Try again")));
  }
}

/** Runs fn now and then every ms while the page is shown; returns a disposer. */
function poll(fn, ms) {
  let stopped = false, t = null;
  const tick = async () => { if (stopped) return; try { await fn(); } catch (e) { if (e.status !== 401) console.warn(e); } if (!stopped) t = setTimeout(tick, typeof ms === "function" ? ms() : ms); };
  t = setTimeout(tick, typeof ms === "function" ? ms() : ms);
  return () => { stopped = true; clearTimeout(t); };
}

// ---- Sign-in ------------------------------------------------------------------------------------
function showLogin(info) {
  RDB.session = null;
  if (RDB.page && RDB.page.dispose) { try { RDB.page.dispose(); } catch { } }
  RDB.page = null;
  const pw = h("input", { type: "password", id: "pw", autocomplete: "current-password", placeholder: "Password", "aria-label": "Password" });
  const err = h("div", { class: "errors small", role: "alert" });
  const btn = h("button", { class: "primary", type: "submit", style: { width: "100%" } }, "Sign in");
  const form = h("form", { class: "stack", onsubmit: async (e) => {
    e.preventDefault(); err.textContent = ""; btn.disabled = true; btn.classList.add("busy");
    try { await api("POST", "/auth/login", { password: pw.value }); await start(); }
    catch (ex) { err.textContent = ex.message; pw.select(); }
    finally { btn.disabled = false; btn.classList.remove("busy"); }
  } }, pw, btn, err);
  const machine = info?.machine || document.title;
  fill($("#app"), h("div", { class: "login-wrap" }, h("div", { class: "card login" },
    h("div", { class: "logo" }, h("img", { src: "/icon.png", alt: "" }), h("div", null, h("h1", { style: { fontSize: "20px", margin: 0 } }, "Ready Data Backup"), h("div", { class: "muted" }, machine))),
    form,
    info && info.https ? h("details", { class: "small muted", style: { marginTop: "14px" } },
      h("summary", null, "Browser says the connection isn't private?"),
      h("p", { style: { marginTop: "8px" } }, "The dashboard uses its own certificate. The connection is encrypted either way. To make the warning go away, install this server's certificate on this device once:"),
      h("p", null, h("a", { href: "/ca.cer", download: "" }, "Download the certificate")),
      h("ul", { style: { paddingLeft: "18px", margin: 0 } },
        h("li", null, "Windows: open it › Install Certificate › Local Machine › “Trusted Root Certification Authorities”."),
        h("li", null, "iPhone/iPad: open it, install the profile in Settings, then turn it on under General › About › Certificate Trust Settings."),
        h("li", null, "Android: Settings › Security › Encryption & credentials › Install a certificate › CA certificate."))) : null,
    h("div", { class: "row", style: { marginTop: "14px", justifyContent: "space-between" } },
      h("span", { class: "small faint" }, info?.version ? "Version " + info.version + " · " : "",
        h("a", { href: REPO_URL, target: "_blank", rel: "noopener noreferrer", class: "faint" }, "GitHub")),
      h("button", { class: "ghost small", type: "button", onclick: quickTheme }, "◐ Theme")))));
  setTimeout(() => pw.focus(), 30);
}

async function signOut() {
  try { await POST("/auth/logout"); } catch { }
  showLogin(await GET("/auth/session").catch(() => null));
}

async function start() {
  let s;
  try { s = await GET("/auth/session"); }
  catch (e) { fill($("#app"), h("div", { class: "login-wrap" }, h("div", { class: "card login" }, h("h2", null, "Can't reach Ready Data Backup"), h("p", null, e.message), h("button", { onclick: start }, "Retry")))); return; }
  document.title = "Ready Data Backup · " + s.machine;
  if (!s.authenticated) { showLogin(s); return; }
  RDB.session = s;
  fill($("#app"), shell());
  render();
}

window.addEventListener("hashchange", render);
document.addEventListener("DOMContentLoaded", start);
