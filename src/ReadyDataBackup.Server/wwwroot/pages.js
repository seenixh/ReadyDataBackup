/* Ready Data Backup web dashboard — Dashboard and Backup jobs pages. */
"use strict";

// ---- Dashboard ----------------------------------------------------------------------------------

RDB.pages.dashboard = {
  async render(main) {
    let data = null;
    const root = h("div");
    const load = async (refresh) => { data = await GET("/overview" + (refresh ? "?refresh=true" : "")); draw(); };

    function draw() {
      setPauseChip(data.pause);
      setUpdateChip(data.update);
      const anyRunning = data.jobs.some((j) => j.live);
      const problems = data.findings.filter((f) => f.level === "Warning" || f.level === "Error");
      const refreshBtn = h("button", { type: "button", onclick: async (e) => { busy(e, () => load(true)); } }, "↻ Check now");
      const pauseBtn = data.pause
        ? h("button", { type: "button", class: "primary", onclick: resume }, "▶ Resume backups")
        : h("button", { type: "button", onclick: pause }, "⏸ Pause backups");
      fill(root, 
        h("div", { class: "page-head" },
          h("div", { class: "grow" }, h("h1", null, "Dashboard"),
            h("div", { class: "muted small" }, `${data.machine} · health checked ${fmtRel(data.checkedUtc)}`)),
          refreshBtn, pauseBtn),
        data.pause ? h("div", { class: "banner s-warn" },
          h("strong", null, "⏸"),
          h("div", { class: "grow" }, h("strong", null, "Scheduled backups are paused " + data.pause.description + "."),
            h("div", { class: "small muted" }, `By ${data.pause.pausedBy} ${fmtRel(data.pause.pausedAtUtc)}` + (data.pause.reason ? ` — “${data.pause.reason}”` : "") + ". You can still run backups by hand.")),
          h("button", { type: "button", class: "primary", onclick: resume }, "Resume")) : null,
        !data.pause && problems.length === 0 && data.jobs.length > 0 && !anyRunning
          ? h("div", { class: "banner s-good" }, h("strong", null, "✓"), h("div", { class: "grow" }, h("strong", null, "All backups are healthy."))) : null,
        problems.length ? h("div", { class: "card", style: { marginBottom: "14px" } },
          h("div", { class: "card-head" }, h("h2", null, `Needs attention (${problems.length})`)),
          h("ul", { class: "findings" }, problems.map((f) => h("li", null,
            h("span", { class: "dot " + (f.level === "Error" ? "t-bad" : "t-warn") }),
            h("div", { class: "grow" }, h("strong", null, f.title), h("div", { class: "small muted" }, f.message)),
            h("button", { type: "button", class: "small", style: { alignSelf: "flex-start" }, title: "Turn off this warning",
              "aria-label": "Turn off this warning: " + f.title, onclick: (e) => busy(e, () => mute(f)) }, "Turn off"))))) : null,
        data.muted ? h("p", { class: "small muted" }, `${data.muted} warning${data.muted === 1 ? " is" : "s are"} turned off. `,
          h("a", { href: "#/settings" }, "Turn back on in Settings ›")) : null,
        data.jobs.length === 0
          ? h("div", { class: "card empty" }, h("p", null, "No backup jobs yet."), h("a", { class: "btn", href: "#/jobs/new" }, "Create a backup job"))
          : h("div", { class: "grid jobs" }, data.jobs.map(jobCard)),
        data.disks ? h("div", { class: "section" }, h("div", { class: "card-head" }, h("h2", { class: "grow" }, "Drives"), h("a", { href: "#/drives", class: "small" }, "Details ›")),
          h("div", { class: "grid two" }, data.disks.disks.map((d) => diskCard(d, data.disks.volumes, true)))) : null,
        data.drivesError ? h("p", { class: "t-warn small" }, "Drive health: " + data.drivesError) : null,
        h("div", { class: "section" }, h("div", { class: "card-head" }, h("h2", { class: "grow" }, "Recent activity"), h("a", { href: "#/diagnostics", class: "small" }, "All events ›")),
          eventsList(data.events)));
    }

    // A warning you don't need: not shown or sent any more, unless it gets worse.
    async function mute(f) {
      const back = f.kinds && f.kinds.length ? "It comes back if the disk gets a different problem or gets worse. "
        : f.level !== "Error" ? "It comes back if it gets worse. " : "";
      if (!(await confirmDlg("Turn off a warning", `Turn off “${f.title}”? It won't be shown on the dashboards or sent by e-mail or notification any more. ${back}You can turn it back on in Settings › Health monitor.`, "Turn off"))) return;
      await POST("/monitor/mute", { key: f.key });
      toast("Warning turned off.", "good");
      await load(false);
    }

    function jobCard(j) {
      const live = j.live;
      const hold = j.pendingHold;
      const pct = live && live.percent != null ? Math.max(0, Math.min(100, live.percent)) : null;
      const usedPct = j.destTotal ? 100 - (j.destFree / j.destTotal) * 100 : null;
      return h("div", { class: "card job" + (j.enabled ? "" : " disabled") },
        h("div", { class: "row" }, h("a", { class: "name grow", href: "#/jobs/" + enc(j.id) }, j.name), pill(j.statusText, HEALTH[j.health])),
        h("div", { class: "route" }, j.source, " → ", j.destination, j.mode === "Additive" ? h("span", { class: "faint" }, "  (never deletes)") : null),
        live ? h("div", { class: "live" },
          h("div", { class: "row" }, h("strong", { class: "grow" }, live.phaseText || live.phase), pct != null ? h("span", null, pct.toFixed(0) + "%") : null),
          h("div", { class: "bar" + (pct == null ? " indeterminate" : "") }, h("span", { style: { width: (pct || 0) + "%" } })),
          h("div", { class: "small" }, live.filesTotal ? `${fmtNum(live.filesDone)} of ${fmtNum(live.filesTotal)} files · ` : "",
            live.bytesTotal ? `${fmtBytes(live.bytesDone)} of ${fmtBytes(live.bytesTotal)} · ` : "", "started " + fmtRel(live.startedUtc)),
          live.currentItem ? h("div", { class: "current ellipsis", title: live.currentItem }, live.currentItem) : null)
          : h("div", { class: "summary" }, j.lastSummary || (j.lastRunUtc ? "" : "Never run")),
        hold ? h("div", { class: "banner s-bad", style: { margin: 0 } },
          h("div", { class: "grow small" }, h("strong", null, "The safety guard paused this backup. "), "Nothing was changed. ", hold.reason),
          h("button", { type: "button", class: "small", onclick: () => reviewHold(j) }, "Review…")) : null,
        h("div", { class: "meta" },
          h("div", null, h("span", { class: "k" }, "Last run"), j.lastRunUtc ? fmtRel(j.lastRunUtc) : "Never"),
          h("div", null, h("span", { class: "k" }, "Last success"), h("span", { class: j.overdue ? "t-warn" : "" }, j.lastSuccessUtc ? fmtRel(j.lastSuccessUtc) : "Never")),
          h("div", null, h("span", { class: "k" }, "Next run"), !j.enabled ? "Disabled" : data.pause && j.nextRunUtc ? "Paused" : j.nextRunUtc ? fmtTime(j.nextRunUtc) : "Not scheduled"),
          h("div", null, h("span", { class: "k" }, "Backup drive"), j.destTotal ? `${fmtBytes(j.destFree)} free of ${fmtBytes(j.destTotal)}` : "Not available",
            usedPct != null ? h("div", { class: "bar" + (usedPct > 95 ? " bad" : usedPct > 90 ? " warn" : ""), style: { marginTop: "4px" } }, h("span", { style: { width: usedPct + "%" } })) : null)),
        h("div", { class: "actions" },
          live ? h("button", { type: "button", class: "danger", onclick: () => stopJob(j) }, "■ Stop")
            : h("button", { type: "button", class: "primary", disabled: !j.enabled, onclick: (e) => busy(e, () => runJob(j)) }, "▶ Back up now"),
          h("button", { type: "button", disabled: !!live, onclick: () => runPreview(j) }, j.previewRunning ? "Preview running…" : "Preview"),
          h("a", { class: "btn", href: "#/history/" + enc(j.id) }, "History"),
          h("a", { class: "btn", href: "#/jobs/" + enc(j.id) }, "Edit")));
    }

    async function runJob(j) { await POST(`/jobs/${enc(j.id)}/run`); toast(`Backup of “${j.name}” started.`, "good"); setTimeout(() => load(false), 1200); }
    async function stopJob(j) {
      if (!(await confirmDlg("Stop backup", `Stop “${j.name}” now? Files already copied stay copied; the next run picks up the rest.`, "Stop", true))) return;
      try { await POST(`/jobs/${enc(j.id)}/stop`); toast("Stop requested.", "info"); setTimeout(() => load(false), 1500); } catch (e) { fail(e); }
    }
    async function pause() {
      const hours = h("select", null, [["4", "4 hours"], ["12", "12 hours"], ["24", "1 day"], ["72", "3 days"], ["168", "1 week"], ["", "Until I resume them"]].map(([v, t]) => h("option", { value: v }, t)));
      hours.value = "24";
      const reason = h("input", { type: "text", maxlength: "200", placeholder: "Optional, e.g. swapping a drive" });
      const ok = await dialog("Pause scheduled backups", h("div", { class: "stack" },
        h("p", { class: "muted" }, "Scheduled backups are skipped while paused. Backups you start by hand still run, and health alerts keep working."),
        h("div", { class: "field" }, h("label", null, "Pause for"), hours), h("div", { class: "field" }, h("label", null, "Reason"), reason)),
        [{ label: "Cancel", value: false }, { label: "Pause", primary: true, action: async () => { await POST("/pause", { hours: hours.value ? Number(hours.value) : null, reason: reason.value }); return true; } }]);
      if (ok) { toast("Scheduled backups paused.", "warn"); load(false); }
    }
    async function resume() {
      try { await POST("/resume"); toast("Scheduled backups resumed.", "good"); load(false); } catch (e) { fail(e); }
    }
    async function reviewHold(j) {
      const hd = j.pendingHold;
      const list = (title, items) => items && items.length ? h("div", null, h("h3", null, title), h("pre", { style: { maxHeight: "180px" } }, items.join("\n"))) : null;
      const ok = await dialog("Review safety hold — " + j.name, h("div", { class: "stack" },
        h("p", null, hd.reason),
        h("div", { class: "grid stats" },
          h("div", { class: "stat" }, h("div", { class: "k" }, "Would delete"), h("div", { class: "v t-bad" }, fmtNum(hd.deletes)), h("div", { class: "small muted" }, hd.deletePercent.toFixed(1) + "% of files")),
          h("div", { class: "stat" }, h("div", { class: "k" }, "Would overwrite"), h("div", { class: "v t-warn" }, fmtNum(hd.changes)), h("div", { class: "small muted" }, hd.changePercent.toFixed(1) + "% of files"))),
        list("Examples of deletions", hd.sampleDeletes), list("Examples of changed files", hd.sampleChanges),
        h("p", { class: "small muted" }, "Nothing has been changed on the backup. If you deleted or reorganised these files on purpose, approve to let the backup go ahead (replaced files are kept as versions). If not, keep it paused and check the source drive — this pattern can mean ransomware, a failing drive or the wrong drive under that letter.")),
        [{ label: "View full list", action: () => { showText("Changes — " + j.name, `/jobs/${enc(j.id)}/hold/changes`, `/jobs/${enc(j.id)}/hold/changes?download=true`); return false; } },
         { label: "Keep paused", value: false },
         { label: "Approve and back up", danger: true, action: async () => { await POST(`/jobs/${enc(j.id)}/approve`); return true; } }], { wide: true });
      if (ok) { toast("Approved. The backup is running.", "good"); setTimeout(() => load(false), 1200); }
    }

    await load(false);
    fill(main, root);
    const stop = poll(() => load(false), () => (data && data.jobs.some((j) => j.live || j.previewRunning) ? 3000 : 15000));
    return { dispose: stop };
  },
};

async function busy(e, fn) {
  const b = e.currentTarget; b.disabled = true; b.classList.add("busy");
  try { await fn(); } catch (ex) { fail(ex); } finally { b.disabled = false; b.classList.remove("busy"); }
}

function eventsList(events) {
  if (!events || !events.length) return h("div", { class: "card empty" }, "Nothing yet.");
  return h("div", { class: "card flat", style: { padding: "4px 16px" } }, h("ul", { class: "findings" }, events.map((e) => h("li", null,
    h("span", { class: "dot " + ({ Error: "t-bad", Warning: "t-warn", Success: "t-good" }[e.level] || "t-info") }),
    h("div", { class: "grow" }, h("strong", null, e.title), h("div", { class: "small muted" }, e.message)),
    h("span", { class: "small faint nowrap", title: new Date(e.timeUtc).toLocaleString() }, fmtRel(e.timeUtc))))));
}

function diskCard(d, volumes, compact) {
  const lvl = { Good: "s-good", Warning: "s-warn", Critical: "s-bad", Bad: "s-bad", Error: "s-bad", Unknown: "s-neutral", Info: "s-info" }[d.level] || "s-neutral";
  const vols = (volumes || []).filter((v) => v.diskNumber === d.number || (d.letters || []).includes(v.letter));
  const facts = [
    d.temperature ? ["Temperature", d.temperature + " °C"] : null,
    d.powerOnHours != null ? ["Powered on", fmtNum(d.powerOnHours) + " h (" + (d.powerOnHours / 8766).toFixed(1) + " years)"] : null,
    d.reallocatedSectors != null ? ["Reallocated sectors", fmtNum(d.reallocatedSectors)] : null,
    d.pendingSectors != null ? ["Pending sectors", fmtNum(d.pendingSectors)] : null,
    d.wear != null ? ["Wear", d.wear + "%"] : null,
    !compact && d.readErrorsUncorrected != null ? ["Uncorrected read errors", fmtNum(d.readErrorsUncorrected)] : null,
    !compact && d.writeErrorsUncorrected != null ? ["Uncorrected write errors", fmtNum(d.writeErrorsUncorrected)] : null,
    !compact && d.startStopCycles != null ? ["Start/stop cycles", fmtNum(d.startStopCycles)] : null,
    !compact && d.serial ? ["Serial", d.serial] : null,
  ].filter(Boolean);
  return h("div", { class: "card" },
    h("div", { class: "card-head" }, h("div", { class: "grow" }, h("h3", { style: { margin: 0 } }, d.name || "Disk " + d.number),
      h("div", { class: "small muted" }, [d.busType, d.mediaType, fmtBytes(d.size)].filter(Boolean).join(" · "))), pill(d.level === "Good" ? "Healthy" : d.level, lvl)),
    d.issues && d.issues.length ? h("ul", { class: "findings small" }, d.issues.map((i) => h("li", null, h("span", { class: "dot t-warn" }), h("div", null, i)))) : null,
    facts.length ? h("div", { class: "kv small", style: { marginBottom: "10px" } }, facts.map(([k, v]) => [h("span", { class: "k" }, k), h("span", { class: "v" }, v)])) : null,
    vols.map((v) => h("div", { style: { marginTop: "6px" } },
      h("div", { class: "row small" }, h("strong", null, v.letter + ":"), h("span", { class: "grow ellipsis" }, v.label || ""), h("span", { class: "muted" }, `${fmtBytes(v.free)} free of ${fmtBytes(v.size)}`)),
      h("div", { class: "bar" + (v.freePercent < 5 ? " bad" : v.freePercent < 10 ? " warn" : ""), style: { marginTop: "3px" } }, h("span", { style: { width: (100 - v.freePercent) + "%" } })))));
}

/** Runs a dry run on the server and shows what a backup would do. */
async function runPreview(j) {
  const body = h("div", { class: "stack" }, h("div", { class: "loading" }, h("span", { class: "spinner" }), " Starting preview…"));
  let open = true;
  dialog("Preview — " + j.name, body, [{ label: "Close", value: null }], { wide: true }).then(() => { open = false; });
  try { await POST(`/jobs/${enc(j.id)}/preview`); } catch (e) { if (!/already running/i.test(e.message)) { fill(body, h("p", { class: "t-bad" }, e.message)); return; } }
  while (open) {
    let p;
    try { p = await GET(`/jobs/${enc(j.id)}/preview`); } catch (e) { fill(body, h("p", { class: "t-bad" }, e.message)); return; }
    if (p.done) { showPreviewResult(body, j, p); return; }
    const l = p.live;
    fill(body, h("div", { class: "live" }, h("strong", null, l ? l.phaseText || l.phase : "Starting…"),
      h("div", { class: "bar indeterminate" }, h("span")), h("div", { class: "small muted" }, "Comparing the source and the backup. Nothing is copied or deleted.")));
    await new Promise((r) => setTimeout(r, 1500));
  }
}
function showPreviewResult(body, j, p) {
  clear(body);
  if (p.error) { body.append(h("p", { class: "t-bad" }, p.error)); return; }
  const r = p.result, s = r.scan;
  fill(body,
    h("p", null, h("strong", null, r.summary || "Done.")),
    h("div", { class: "grid stats" },
      stat("New files", fmtNum(s.newFiles), fmtBytes(s.newBytes)),
      stat("Changed files", fmtNum(s.changedFiles), fmtBytes(s.changedBytes)),
      stat("Would delete", fmtNum(s.deletedFiles) + " files", fmtNum(s.deletedDirs) + " folders · " + fmtBytes(s.deletedBytes)),
      stat("Source", fmtNum(s.sourceFiles) + " files", fmtBytes(s.sourceBytes))),
    r.hold ? h("div", { class: "banner s-bad" }, h("div", { class: "grow" }, h("strong", null, "A real backup would be paused by the safety guard: "), r.hold.reason)) : null,
    listBlock("Warnings", r.warnings, "warnings"), listBlock("Errors", r.errors, "errors"), listBlock("Notes", r.notes, "muted"),
    r.hasChanges ? h("button", { type: "button", onclick: () => showText("Changes — " + j.name, `/jobs/${enc(j.id)}/preview/changes`, `/jobs/${enc(j.id)}/preview/changes?download=true`) }, "View the list of changes") : null);
}
const stat = (k, v, sub) => h("div", { class: "stat" }, h("div", { class: "k" }, k), h("div", { class: "v" }, v), sub ? h("div", { class: "small muted" }, sub) : null);
const listBlock = (title, items, cls) => items && items.length ? h("div", null, h("h3", null, title), h("ul", { class: cls }, items.map((i) => h("li", null, i)))) : null;

// ---- Backup jobs --------------------------------------------------------------------------------

RDB.pages.jobs = {
  async render(main, id) {
    if (id) return editJob(main, id === "new" ? null : id);
    const [jobs, ov] = await Promise.all([GET("/jobs"), GET("/overview")]);
    const byId = Object.fromEntries(ov.jobs.map((j) => [j.id, j]));
    const draw = (list) => fill(main, 
      h("div", { class: "page-head" }, h("div", { class: "grow" }, h("h1", null, "Backup jobs"), h("div", { class: "muted small" }, "Each job copies one source folder or drive to one backup location on a schedule.")),
        h("a", { class: "btn primary", href: "#/jobs/new" }, "+ New job")),
      list.length === 0 ? h("div", { class: "card empty" }, "No jobs yet.") :
        h("div", { class: "table-wrap" }, h("table", null,
          h("thead", null, h("tr", null, h("th", null, "Enabled"), h("th", null, "Name"), h("th", { class: "hide-narrow" }, "Source → Backup"), h("th", { class: "hide-narrow" }, "Schedule"), h("th", null, "Status"), h("th", null, ""))),
          h("tbody", null, list.map((j) => {
            const o = byId[j.id] || {};
            const toggle = h("input", { type: "checkbox", checked: j.enabled, "aria-label": "Enabled", onchange: async (e) => {
              const on = e.target.checked; e.target.disabled = true;
              try { await POST(`/jobs/${enc(j.id)}/enabled`, { enabled: on }); j.enabled = on; toast(`“${j.name}” ${on ? "enabled" : "disabled"}.`, "good"); }
              catch (ex) { e.target.checked = !on; fail(ex); } finally { e.target.disabled = false; }
            } });
            return h("tr", null, h("td", null, toggle), h("td", null, h("a", { href: "#/jobs/" + enc(j.id) }, h("strong", null, j.name))),
              h("td", { class: "hide-narrow small break" }, srcText(j), " → ", j.destinationPath),
              h("td", { class: "hide-narrow small" }, j.schedule.enabled && j.schedule.times.length ? j.schedule.times.join(", ") + (j.schedule.days.length < 7 ? " (" + j.schedule.days.map((d) => d.slice(0, 3)).join(" ") + ")" : " daily") : "Manual only"),
              h("td", null, o.statusText ? pill(o.statusText, HEALTH[o.health]) : ""),
              h("td", { class: "right nowrap" }, h("a", { class: "btn small", href: "#/jobs/" + enc(j.id) }, "Edit")));
          })))));
    draw(jobs);
  },
};

const DAYS = ["Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday", "Sunday"];

async function editJob(main, id) {
  const isNew = !id;
  const job = isNew ? await GET("/job-template") : await GET("/jobs/" + enc(id));
  const original = JSON.stringify(job);
  let dirty = false;
  const markDirty = () => { dirty = JSON.stringify(job) !== original; saveBtn.disabled = false; validateSoon(); };

  // Field builders bound to the job object.
  const get = (path) => path.split(".").reduce((o, k) => o[k], job);
  const set = (path, v) => { const ks = path.split("."), last = ks.pop(); ks.reduce((o, k) => o[k], job)[last] = v; markDirty(); };
  const text = (path, label, help, extra = {}) => h("div", { class: "field" + (extra.wide ? " wide" : "") }, h("label", null, label),
    h("input", { type: "text", value: get(path) ?? "", placeholder: extra.placeholder, oninput: (e) => set(path, e.target.value.trim() === "" && extra.nullable ? null : e.target.value) }),
    help ? h("div", { class: "help" }, help) : null);
  const num = (path, label, help, min = 0, max = 100000, step = 1) => h("div", { class: "field" }, h("label", null, label),
    h("input", { type: "number", value: get(path), min, max, step, oninput: (e) => { const v = Number(e.target.value); if (!isNaN(v)) set(path, v); } }),
    help ? h("div", { class: "help" }, help) : null);
  const check = (path, label, help) => h("label", { class: "check" },
    h("input", { type: "checkbox", checked: get(path), onchange: (e) => set(path, e.target.checked) }),
    h("span", null, h("strong", null, label), help ? h("span", { class: "help muted small" }, help) : null));
  const lines = (path, label, help) => h("div", { class: "field" }, h("label", null, label),
    h("textarea", { rows: "4", oninput: (e) => set(path, e.target.value.split(/\r?\n/).map((s) => s.trim()).filter(Boolean)) }, get(path).join("\n")),
    help ? h("div", { class: "help" }, help) : null);
  const folder = (path, label, help, source) => {
    const input = h("input", { type: "text", value: get(path), placeholder: source ? "e.g. E:\\" : "e.g. G:\\", oninput: (e) => set(path, e.target.value) });
    return h("div", { class: "field wide" }, h("label", null, label),
      h("div", { class: "input-row" }, input, h("button", { type: "button", onclick: async () => { const p = await pickFolder(label, input.value); if (p) { input.value = p; set(path, p); } } }, "Browse…")),
      help ? h("div", { class: "help" }, help) : null);
  };
  const marker = (path, label, source) => {
    const input = h("input", { type: "text", value: get(path) ?? "", placeholder: "No marker", oninput: (e) => set(path, e.target.value.trim() || null) });
    return h("div", { class: "field" }, h("label", null, label),
      h("div", { class: "input-row" }, input, h("button", { type: "button", onclick: async (e) => busy(e, async () => {
        const r = await POST("/markers", { folder: source ? job.sourcePath : job.destinationPath, source, jobName: job.name });
        input.value = r.name; set(path, r.name); toast("Marker file created: " + r.name, "good");
      }) }, "Create")),
      h("div", { class: "help" }, "A small file the backup checks for, so it never runs against the wrong drive."));
  };

  const days = h("div", { class: "row" }, DAYS.map((d) => h("label", { class: "check", style: { marginRight: "8px" } },
    h("input", { type: "checkbox", checked: job.schedule.days.includes(d), onchange: (e) => {
      const s = new Set(job.schedule.days); e.target.checked ? s.add(d) : s.delete(d); set("schedule.days", DAYS.filter((x) => s.has(x)));
    } }), d.slice(0, 3))));
  const times = h("input", { type: "text", value: job.schedule.times.join(", "), placeholder: "05:30, 17:30",
    oninput: (e) => set("schedule.times", e.target.value.split(/[,;\s]+/).map((s) => s.trim()).filter(Boolean)) });
  const mode = h("select", { onchange: (e) => set("mode", e.target.value) },
    h("option", { value: "Mirror" }, "Mirror — make the backup an exact copy (deleted files move to versions)"),
    h("option", { value: "Additive" }, "Add only — copy new and changed files, never remove anything"));
  mode.value = job.mode;

  const errorsBox = h("div");
  let vt = null;
  const validateSoon = () => { clearTimeout(vt); vt = setTimeout(validate, 500); };
  async function validate() {
    try {
      const v = await POST("/jobs/validate", job);
      clear(errorsBox);
      if (v.errors.length) errorsBox.append(h("ul", { class: "errors" }, v.errors.map((x) => h("li", null, x))));
      if (v.warnings.length) errorsBox.append(h("ul", { class: "warnings" }, v.warnings.map((x) => h("li", null, x))));
      return v;
    } catch (e) { return null; }
  }

  const saveBtn = h("button", { type: "button", class: "primary", disabled: !isNew, onclick: (e) => busy(e, save) }, isNew ? "Create job" : "Save changes");
  async function save() {
    try {
      const r = isNew ? await POST("/jobs", job) : await PUT("/jobs/" + enc(job.id), job);
      dirty = false;
      const errs = (r.schedule || []).filter((l) => l.startsWith("ERROR"));
      toast(`“${r.job.name}” saved.` + (errs.length ? " Schedule problem: " + errs.join(" ") : ""), errs.length ? "warn" : "good", errs.length ? 9000 : 4000);
      go("#/jobs");
    } catch (e) {
      if (e.data && e.data.errors) { fill(errorsBox, h("ul", { class: "errors" }, e.data.errors.map((x) => h("li", null, x)))); errorsBox.scrollIntoView({ behavior: "smooth", block: "center" }); }
      throw e;
    }
  }
  async function remove() {
    if (!(await confirmDlg("Delete job", `Delete “${job.name}”? Its schedule is removed. Files already on the backup drive, old versions and history are kept.`, "Delete", true))) return;
    try { await DEL("/jobs/" + enc(job.id)); toast("Job deleted.", "good"); dirty = false; go("#/jobs"); } catch (e) { fail(e); }
  }

  const section = (title, help, ...kids) => h("div", { class: "card" }, h("h2", null, title), help ? h("p", { class: "muted small" }, help) : null, ...kids);
  fill(main, 
    h("div", { class: "page-head" }, h("div", { class: "grow" }, h("a", { href: "#/jobs", class: "small" }, "‹ Backup jobs"), h("h1", null, isNew ? "New backup job" : job.name)),
      !isNew ? h("button", { type: "button", class: "danger", onclick: remove }, "Delete") : null,
      h("a", { class: "btn", href: "#/jobs" }, "Cancel"), saveBtn),
    errorsBox,
    section("What to back up", null, h("div", { class: "form-grid" },
      text("name", "Name"), h("div", { class: "field" }, h("span", { class: "label" }, "\u00a0"), check("enabled", "Enabled", "Disabled jobs never run on schedule.")),
      job.network
        ? h("div", { class: "field wide" }, h("label", null, "Source (on another PC)"),
            h("div", { class: "mono break" }, `${job.network.localPath} on ${job.network.computer}` + (job.includeFiles && job.includeFiles.length ? ": " + job.includeFiles.join(", ") : "")),
            h("div", { class: "help" }, `Shared read-only by Ready Data Backup Companion on ${job.network.computer}. Change or remove it there. If ${job.network.computer} is off at the scheduled time, the run is skipped and catches up when it is back on.`))
        : folder("sourcePath", "Source (your data)", "The drive or folder to protect.", true),
      folder("destinationPath", "Backup location", "The drive or folder that receives the copy. Must not be inside the source.", false),
      h("div", { class: "field wide" }, h("label", null, "Mode"), mode),
      job.network ? null : marker("sourceMarker", "Source marker file", true), marker("destinationMarker", "Backup marker file", false))),
    section("Schedule", "Runs as the SYSTEM account through Windows Task Scheduler, whether or not anyone is signed in.",
      h("div", { class: "form-grid" },
        check("schedule.enabled", "Run on a schedule"),
        h("div", { class: "field" }, h("label", null, "Times (24-hour)"), times, h("div", { class: "help" }, "Separate with commas, e.g. 05:30, 17:30.")),
        h("div", { class: "field wide" }, h("span", { class: "label" }, "Days"), days),
        check("schedule.runMissedOnStartup", "Catch up after downtime", "Run as soon as possible if a scheduled time was missed."),
        check("schedule.wakeComputer", "Wake the computer", "Wake from sleep to run."))),
    section("Exclusions", null, h("div", { class: "form-grid" },
      lines("excludeDirs", "Folders to skip", "One per line. Names (e.g. $RECYCLE.BIN) or full paths."),
      lines("excludeFiles", "Files to skip", "One per line. Wildcards allowed, e.g. *.tmp"))),
    section("Versions (deleted and replaced files)", "Before a file on the backup is overwritten or removed, the old copy is moved to a dated version folder on the backup drive.",
      h("div", { class: "form-grid" },
        check("versioning.enabled", "Keep versions"),
        num("versioning.keepDays", "Keep for (days)", null, 1, 3650),
        num("versioning.minimumKeepDays", "Always keep at least (days)", "Even when space runs low.", 0, 3650),
        num("versioning.maxSizeGB", "Size limit (GB)", "0 = no limit.", 0, 1000000),
        num("versioning.minFreeSpacePercent", "Keep free on backup drive (%)", "Oldest versions are removed to keep this much free.", 0, 50))),
    section("Safety guard", "Stops a backup before it makes unusually large deletions or changes (failing drive, ransomware, wrong drive) and waits for your approval.",
      h("div", { class: "form-grid" },
        check("safety.enabled", "Use the safety guard"),
        num("safety.maxDeletePercent", "Pause if more than this % would be deleted", null, 0, 100, 0.5),
        num("safety.maxChangePercent", "Pause if more than this % would be overwritten", null, 0, 100, 0.5),
        num("safety.minAffectedFiles", "Ignore runs touching fewer files than", null, 0, 10000000),
        num("safety.maxDeletedFiles", "Pause above this many deletions", "0 = only use the percentage.", 0, 100000000))),
    section("Verification", "After copying, a sample of files is read back and compared (SHA-256).",
      h("div", { class: "form-grid" },
        check("verify.enabled", "Verify copies"),
        num("verify.newFileSamples", "New/changed files to check", null, 0, 100000),
        num("verify.existingFileSamples", "Existing files to spot-check", "Catches silent corruption on the backup drive.", 0, 100000),
        num("verify.maxGBPerRun", "Read at most (GB per run)", null, 0, 100000))),
    section("Copying", null, h("div", { class: "form-grid" },
      num("copy.threads", "Threads", "1–4 is best for hard drives.", 1, 128),
      num("copy.retries", "Retries for locked files", null, 0, 1000),
      num("copy.retryWaitSeconds", "Wait between retries (seconds)", null, 0, 3600),
      check("copy.useBackupMode", "Backup mode", "Reads files regardless of permissions (needs administrator rights)."),
      check("copy.copySecurity", "Copy NTFS permissions"),
      check("copy.skipJunctions", "Skip junctions and symbolic links"),
      text("copy.extraArguments", "Extra robocopy options", "Advanced. Logging options are ignored.", { wide: true, placeholder: "e.g. /XA:T" }))),
    section("Alerts", null, h("div", { class: "form-grid" },
      num("alerts.staleAfterHours", "Warn when no successful backup for (hours)", "0 = never.", 0, 100000),
      check("alerts.alertWhenDriveMissing", "Alert when a drive is missing"))),
    h("div", { class: "row", style: { marginTop: "16px", justifyContent: "flex-end" } }, h("a", { class: "btn", href: "#/jobs" }, "Cancel"), saveBtn.cloneNode(true)));
  // The bottom save button mirrors the top one.
  const bottom = main.querySelectorAll("button.primary"); const b2 = bottom[bottom.length - 1];
  b2.addEventListener("click", (e) => busy(e, save));
  const syncBtn = () => { b2.disabled = saveBtn.disabled; };
  new MutationObserver(syncBtn).observe(saveBtn, { attributes: true, attributeFilter: ["disabled"] });
  if (!isNew) validate();

  const beforeUnload = (e) => { if (dirty) { e.preventDefault(); e.returnValue = ""; } };
  window.addEventListener("beforeunload", beforeUnload);
  return { dispose: () => window.removeEventListener("beforeunload", beforeUnload) };
}
