/* Ready Data Backup web dashboard — Settings: beside the cards, a list of them that follows the scrolling and goes to
   the one clicked, under "Find a setting" (Ctrl+F), which finds a setting by its name, its help text or its choices.
   Enter or a click goes to a setting found and lights it up for a moment; the arrow keys go through the list, the page
   following; Esc clears. In a narrow window the list and the search box make way for the cards (.set-wrap in app.css).
   The desktop app's Settings page works the same way (Views/SettingsView.xaml.cs). */
"use strict";

/** The list beside the cards: a search box, a note for when nothing is found, and the list itself. */
function settingsIndex() {
  return h("aside", { class: "set-index" },
    h("div", { class: "set-find" },
      h("span", { class: "ic", "aria-hidden": "true" }),
      h("input", { type: "search", placeholder: "Find a setting", "aria-label": "Find a setting", autocomplete: "off", spellcheck: "false",
        title: "Type a word or two to find a setting (Ctrl+F). Enter goes to the first one found, the arrow keys go through them, and Esc clears the search." }),
      h("button", { type: "button", class: "set-find-x", hidden: true, title: "Clear the search (Esc)", "aria-label": "Clear the search" }, "✕")),
    h("div", { class: "set-none", hidden: true }, "No setting has those words. Try fewer words, or others."),
    h("div", { class: "set-list", role: "listbox", "aria-label": "Settings sections" }));
}

/**
 * index: from settingsIndex(); page: the element holding the .card sections. The window scrolls them, under the top
 * bar. Returns the page controller: dispose() removes what it added to the window and the document.
 */
function attachSettingsIndex({ index, page }) {
  /** How far below the top bar a section's title has to be scrolled to count as the one showing. */
  const SHOWING_FROM = 24;
  const RANK = { TITLE: 0, PHRASE: 1, WORDS: 2, WITH_PATH: 3, INSIDE: 4, MORE: 8, TEXT: 9 };
  const input = index.querySelector(".set-find input");
  const clearBtn = index.querySelector(".set-find-x");
  const none = index.querySelector(".set-none");
  const list = index.querySelector(".set-list");
  let sections = [];      // { title, target, flash }
  let shown = [];         // what the list shows: the sections, or the settings found
  let selected = -1;
  // The section last chosen in the list, and where that scrolled to: it stays chosen while the page is still there,
  // even for a short section near the end that can't scroll up to the top.
  let goal = null, goalTop = 0, goalUntil = 0;
  let ring = null, ringTimer = 0, spyFrame = 0;

  const searching = () => input.value.trim().length > 0;
  const visible = (el) => !!el && el.getClientRects().length > 0;
  const words = (el) => (el?.textContent || "").replace(/\s+/g, " ").trim();
  const barHeight = () => $(".topbar")?.offsetHeight || 0;
  const topOf = (el) => el.getBoundingClientRect().top + window.scrollY;
  const maxScroll = () => Math.max(0, document.documentElement.scrollHeight - window.innerHeight);
  const smooth = () => matchMedia("(prefers-reduced-motion: reduce)").matches ? "auto" : "smooth";

  // ------------------------------------------------------------------ the list of sections

  function build() {
    sections = [...page.querySelectorAll(":scope > .card")].filter(visible).map((card) => {
      const title = card.querySelector(":scope > h2");
      return { title: words(title), target: card, flash: title || card };
    }).filter((s) => s.title);
    if (searching()) search(); else showSections();
  }

  function showSections() {
    shown = sections;
    none.hidden = true;
    list.setAttribute("aria-label", "Settings sections");
    draw();
    sync();
  }

  function draw() {
    fill(list, shown.map((e, i) => h("button", {
      type: "button", class: "set-item" + (e.result ? " found" : ""), role: "option", "aria-selected": "false", tabindex: "-1",
      title: e.tip || e.title, "data-i": String(i),
    }, h("span", { class: "tt" }, e.title), e.hint ? h("span", { class: "hint" }, e.hint) : null)));
    selected = -1;
  }

  function select(i, { scrollList = true } = {}) {
    selected = i;
    [...list.children].forEach((b, j) => { b.classList.toggle("on", j === i); b.setAttribute("aria-selected", String(j === i)); });
    const b = list.children[i];
    if (b && scrollList) b.scrollIntoView({ block: "nearest" });
    return b;
  }

  /** Marks the section showing at the top of the page (the last one, at the very end). */
  function sync() {
    if (searching() || !sections.length) return;
    const offset = window.scrollY;
    let current = null;
    if (goal) {
      if (Math.abs(offset - goalTop) < 2) current = goal;
      else if (Date.now() < goalUntil) return;      // still scrolling there
      else goal = null;
    }
    if (!current) {
      const max = maxScroll();
      if (max > 0 && offset >= max - 2) current = sections[sections.length - 1];
      else {
        const line = barHeight() + SHOWING_FROM;
        current = sections[0];
        for (const s of sections) { if (s.target.getBoundingClientRect().top > line) break; current = s; }
      }
    }
    const i = shown.indexOf(current);
    if (i !== selected) select(i);
  }

  const onScroll = () => { cancelAnimationFrame(spyFrame); spyFrame = requestAnimationFrame(sync); };
  window.addEventListener("scroll", onScroll, { passive: true });
  window.addEventListener("resize", onScroll, { passive: true });

  /** Scrolls to a section or a setting found; a setting found lights up for a moment. */
  function goTo(e) {
    if (!e || !visible(e.target)) return;
    const heading = !e.result || e.kind === "title";
    // A section goes to the top, under the top bar; a setting a little way down, with what's above it in view.
    const top = Math.max(0, topOf(e.target) - barHeight() - (heading ? 14 : 96));
    goal = e.result ? null : e;
    goalTop = Math.min(top, maxScroll());
    goalUntil = Date.now() + 900;
    window.scrollTo({ top, behavior: smooth() });
    if (e.result) flash(e.flash || e.target);
  }

  list.addEventListener("click", (ev) => {
    const b = ev.target.closest(".set-item");
    if (!b) return;
    const i = Number(b.dataset.i);
    select(i, { scrollList: false });
    goTo(shown[i]);
  });

  list.addEventListener("keydown", (ev) => {
    const i = selected;
    if (ev.key === "ArrowDown" || ev.key === "ArrowUp") {
      ev.preventDefault();
      if (ev.key === "ArrowUp" && i <= 0 && searching()) { input.focus(); return; }
      const next = Math.max(0, Math.min(shown.length - 1, i + (ev.key === "ArrowDown" ? 1 : -1)));
      select(next)?.focus();
      goTo(shown[next]);
    } else if (ev.key === "Home" || ev.key === "End") {
      ev.preventDefault();
      const next = ev.key === "Home" ? 0 : shown.length - 1;
      select(next)?.focus();
      goTo(shown[next]);
    } else if (ev.key === "Escape" && searching()) {
      ev.preventDefault();
      setQuery("");
      input.focus();
    } else if ((ev.key === "Enter" || ev.key === " ") && shown[i]) {
      ev.preventDefault();
      goTo(shown[i]);
    }
  });

  // ------------------------------------------------------------------ search

  function setQuery(q) {
    input.value = q;
    onInput();
  }

  function onInput() {
    clearBtn.hidden = input.value.length === 0;
    if (searching()) search(); else showSections();
  }

  function search() {
    shown = find(input.value);
    draw();
    list.setAttribute("aria-label", "Settings found");
    none.hidden = shown.length > 0;
  }

  input.addEventListener("input", onInput);
  input.addEventListener("keydown", (ev) => {
    if (ev.key === "Escape" && input.value) { ev.preventDefault(); ev.stopPropagation(); setQuery(""); }
    else if (ev.key === "Enter" && searching() && shown.length) { ev.preventDefault(); goTo(shown[selected >= 0 ? selected : 0]); }
    else if (ev.key === "ArrowDown" && shown.length) {
      ev.preventDefault();
      // Into the list: the first setting found, or the section showing.
      const i = searching() || selected < 0 ? 0 : selected;
      select(i)?.focus();
      if (searching()) goTo(shown[i]);
    }
  });
  clearBtn.addEventListener("click", () => { setQuery(""); input.focus(); });

  const onKey = (ev) => {
    if ((ev.ctrlKey || ev.metaKey) && !ev.altKey && !ev.shiftKey && ev.key.toLowerCase() === "f" && visible(index) && !$(".overlay")) {
      ev.preventDefault();
      input.focus();
      input.select();
    }
  };
  document.addEventListener("keydown", onKey);

  /**
   * Everything the search can find, in page order: card titles; settings (a field by its label, with its choices,
   * buttons and tooltips; a check box; the theme picker; a button); the help under them; and other text (notes,
   * statuses, the rows of a table), which is found as its card.
   */
  function findables() {
    const all = [];
    for (const s of sections) {
      all.push({ kind: "title", label: s.title, target: s.target, flash: s.flash });
      collect(s.target, s.title, all);
    }
    return all;
  }

  /** What makes an element more than a line of text: the walk goes into it. */
  const PARTS = "button, input, select, textarea, label, table, p, li, ul, div";

  function collect(el, path, out) {
    for (const c of el.children) {
      if (!visible(c) || c.tagName === "H2") continue;   // the card's title: found as the card
      if (c.matches(".field")) {
        const label = words(c.querySelector(":scope > label, :scope > .label"));
        if (label) { setting(c, label, path, out, true); continue; }
      } else if (c.matches("label.check")) {
        setting(c, words(c.querySelector("strong")) || words(c), path, out, false);
        continue;
      } else if (c.matches(".themes")) {
        setting(c, c.getAttribute("aria-label") || "Theme", path, out, true);
        continue;
      } else if (c.matches("button")) {
        const label = c.getAttribute("aria-label") || words(c);
        if (label) out.push({ kind: "setting", label, path, target: c, more: [c.title].filter(Boolean) });
        continue;
      } else if (c.matches("input, select, textarea")) {
        continue;
      } else if (c.matches("table")) {
        for (const tr of c.querySelectorAll("tbody tr")) place(tr, path, out);
        continue;
      } else if (!c.querySelector(PARTS)) {
        place(c, path, out);
        continue;
      }
      collect(c, path, out);
    }
  }

  /** A setting, found by its label and by its other words; its help says more about it. */
  function setting(el, label, path, out, withControls) {
    if (!label) return;
    const more = [];
    if (withControls) {
      el.querySelectorAll("option, button").forEach((x) => more.push(words(x)));
    }
    el.querySelectorAll("[title], [placeholder], [aria-label]").forEach((x) => {
      for (const k of ["title", "placeholder", "aria-label"]) { const v = x.getAttribute(k); if (v && v !== label) more.push(v); }
    });
    out.push({ kind: "setting", label, path, target: el, more: more.filter(Boolean) });
    for (const help of el.querySelectorAll(".help")) {
      const d = words(help);
      if (d) out.push({ kind: "text", label, path, target: el, more: [d] });
    }
  }

  /** Text that isn't one setting's: found as its card, saying where the words are. */
  function place(el, path, out) {
    const t = el.tagName === "TR" ? [...el.cells].map(words).filter(Boolean).join(" · ") : words(el);
    if (t) out.push({ kind: "text", label: path, path, target: el, more: [t], labelIsPlace: true });
  }

  /** Text to look in, or words looked for: lower case, without hyphens ("email" finds "E-mail"). */
  const plain = (s) => s.toLowerCase().replace(/[-‑]/g, "");

  /** A word looked for begins a word of the text (not only inside one). */
  function startsWord(text, w) {
    for (let at = text.indexOf(w); at >= 0; at = text.indexOf(w, at + 1)) if (at === 0 || !/[\p{L}\p{N}]/u.test(text[at - 1])) return true;
    return false;
  }

  /**
   * The settings that have every word typed, the best first: card titles, then settings named by the words as typed,
   * then by the words in any order, then by the words and their card; then the same again for words found inside
   * longer words ("port" in "Export"); then settings found by their choices or tooltips, then by their help and other
   * text. A card's name alone doesn't find its settings: the card is found.
   */
  function find(query) {
    const ws = plain(query).split(/\s+/).filter(Boolean);
    const phrase = ws.join(" ");
    const ranked = [];
    let order = 0;
    for (const f of findables()) {
      order++;
      const label = f.labelIsPlace ? "" : plain(f.label), path = plain(f.path || "");
      const inLabel = ws.every((w) => label.includes(w));
      let rank, said = null;
      if (f.kind === "title") {
        if (!inLabel) continue;
        rank = RANK.TITLE;
      } else if (f.kind === "setting" && label.includes(phrase)) rank = RANK.PHRASE;
      else if (f.kind === "setting" && inLabel) rank = RANK.WORDS;
      else if (f.kind === "setting" && ws.every((w) => label.includes(w) || path.includes(w)) && ws.some((w) => label.includes(w))) rank = RANK.WITH_PATH;
      else {
        // Every word somewhere in it, one at least in its own words. What's said is the choice, tooltip or text with the
        // most of the words that aren't in its name or card (for other text, of all the words); ties: the shortest.
        const more = plain((f.more || []).join(" "));
        if (!ws.every((w) => label.includes(w) || path.includes(w) || more.includes(w))) continue;
        if (!ws.some((w) => label.includes(w) || more.includes(w))) continue;
        const missing = ws.filter((w) => !label.includes(w) && !path.includes(w));
        const want = missing.length ? missing : f.labelIsPlace ? ws : [];
        let best = 0;
        for (const m of want.length ? f.more || [] : []) {
          const low = plain(m), n = want.filter((w) => low.includes(w)).length;
          if (n > best || (n && n === best && m.length < said.length)) { best = n; said = m; }
        }
        rank = f.kind === "setting" ? RANK.MORE : RANK.TEXT;
      }
      // Named by the words, but one of them only inside a longer word: after the settings named by them.
      if (rank < RANK.INSIDE && !ws.every((w) => startsWord(label, w) || startsWord(path, w))) rank += RANK.INSIDE;
      const hint = f.kind === "title" ? null
        : said == null ? f.path
        : f.kind === "setting" && said.length <= 40 ? `${f.path} · ${said}` : snippet(said, ws);
      ranked.push({ rank, order, e: { result: true, kind: f.kind, title: f.label, hint, tip: f.label, target: f.target, flash: f.flash || f.target } });
    }
    // One line for each place on the page, the best reason it was found.
    const places = new Set(), results = [];
    for (const { e } of ranked.sort((a, b) => a.rank - b.rank || a.order - b.order)) {
      if (places.has(e.flash) || results.length >= 60) continue;
      places.add(e.flash);
      results.push(e);
    }
    return results;
  }

  /** A few words of a long text around the first word looked for. */
  function snippet(text, ws) {
    const low = plain(text);
    const at = Math.min(...ws.map((w) => low.indexOf(w)).filter((i) => i >= 0), Infinity);
    const from = !isFinite(at) || at <= 30 ? 0 : text.lastIndexOf(" ", at - 24) + 1;
    let part = text.slice(from);
    if (part.length > 110) {
      const cut = part.lastIndexOf(" ", 110);
      part = part.slice(0, cut > 40 ? cut : 110) + "…";
    }
    return (from > 0 ? "…" : "") + part;
  }

  // ------------------------------------------------------------------ lighting up what the search went to

  /** A rounded outline in the accent colour, faintly filled, around a setting, fading after a moment. */
  function flash(el) {
    ring?.remove();
    clearTimeout(ringTimer);
    const pr = page.getBoundingClientRect(), r = el.getBoundingClientRect();
    ring = h("div", { class: "find-ring", style: {
      left: `${r.left - pr.left - 8}px`, top: `${r.top - pr.top - 5}px`, width: `${r.width + 16}px`, height: `${r.height + 10}px`,
    } });
    page.append(ring);
    const mine = ring;
    ringTimer = setTimeout(() => { mine.remove(); if (ring === mine) ring = null; }, 2300);
  }

  build();
  return {
    dispose() {
      window.removeEventListener("scroll", onScroll);
      window.removeEventListener("resize", onScroll);
      document.removeEventListener("keydown", onKey);
      cancelAnimationFrame(spyFrame);
      clearTimeout(ringTimer);
    },
  };
}
