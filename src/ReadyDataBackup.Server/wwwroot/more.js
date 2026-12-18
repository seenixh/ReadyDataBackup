/* Ready Data Backup web dashboard — History, Restore, Drives & schedule, Diagnostics, Settings. */
"use strict";

// ---- History ------------------------------------------------------------------------------------

RDB.pages.history = {
  async render(main, jobId) {
    const [jobs, runs] = await Promise.all([GET("/jobs"), GET("/runs?limit=400" + (jobId ? "&job=" + enc(jobId) : ""))]);
    let onlyProblems = false;
    const jobSel = h("select", { "aria-label": "Job", onchange: (e) => go("#/history" + (e.target.value ? "/" + enc(e.target.value) : "")) },
      h("option", { value: "" }, "All jobs"), jobs.map((j) => h("option", { value: j.id }, j.name)));
    jobSel.value = jobId || "";
    const probBox = h("label", { class: "check" }, h("input", { type: "checkbox", onchange: (e) => { onlyProblems = e.target.checked; draw(); } }), "Problems only");
    const body = h("div");
    function draw() {
      const list = onlyProblems ? runs.filter((r) => !["Success", "Preview", "Skipped"].includes(r.outcome)) : runs;
      fill(body, list.length === 0 ? h("div", { class: "card empty" }, "No runs to show.") :
        h("div", { class: "table-wrap" }, h("table", null,
          h("thead", null, h("tr", null, h("th", null, "Started"), h("th", null, "Job"), h("th", { class: "hide-narrow" }, "How"), h("th", null, "Result"), h("th", { class: "hide-narrow" }, "Summary"), h("th", { class: "hide-narrow right" }, "Took"))),
          h("tbody", null, list.map((r) => h("tr", { class: "click", tabindex: "0", onclick: () => go("#/runs/" + enc(r.runId)), onkeydown: (e) => { if (e.key === "Enter") go("#/runs/" + enc(r.runId)); } },
            h("td", { class: "nowrap", title: new Date(r.startedUtc).toLocaleString() }, fmtTime(r.startedUtc)),
            h("td", null, r.jobName), h("td", { class: "hide-narrow small" }, r.trigger),
            h("td", null, outcomePill(r.outcome)),
            h("td", { class: "hide-narrow small" }, r.summary, r.errorCount ? h("span", { class: "t-bad" }, ` · ${r.errorCount} error(s)`) : null),
            h("td", { class: "hide-narrow right small nowrap" }, fmtDur(r.durationSeconds))))))));
    }
    fill(main, 
      h("div", { class: "page-head" }, h("div", { class: "grow" }, h("h1", null, "History"), h("div", { class: "muted small" }, "Every backup run, newest first. Select one for details and logs.")),
        h("div", { class: "row" }, jobSel, probBox)),
      body);
    draw();
  },
};

RDB.pages.runs = {
  nav: "history",
  async render(main, runId) {
    const d = await GET("/runs/" + enc(runId));
    const r = d.run, s = r.scan, c = r.copy, v = r.versions, vf = r.verify;
    const speed = c.seconds > 0 && c.bytesCopied > 0 ? fmtBytes(c.bytesCopied / c.seconds) + "/s" : null;
    const logBtn = (kind, label) => d.logs[kind] ? h("div", { class: "row tight" },
      h("button", { type: "button", onclick: () => showText(label + " — " + r.jobName, `/runs/${enc(r.runId)}/log/${kind}?maxKb=1024`, `/runs/${enc(r.runId)}/log/${kind}?download=true`) }, label),
      h("button", { type: "button", class: "ghost small", title: "Download", onclick: () => download(`/runs/${enc(r.runId)}/log/${kind}?download=true`) }, "⬇")) : null;
    fill(main, 
      h("div", { class: "page-head" }, h("div", { class: "grow" }, h("a", { href: "#/history/" + enc(r.jobId), class: "small" }, "‹ History"),
        h("h1", null, r.jobName, " ", outcomePill(r.outcome)), h("div", { class: "muted small" }, `${fmtTime(r.startedUtc)} · ${r.trigger} · took ${fmtDur(d.durationSeconds)} · ${r.machine} as ${r.runAs}`))),
      h("div", { class: "card" }, h("p", null, h("strong", null, r.summary || "")),
        h("div", { class: "small muted break" }, r.sourcePath, " → ", r.destinationPath),
        r.destFreeBytes != null ? h("div", { class: "small muted" }, `Backup drive: ${fmtBytes(r.destFreeBytes)} free of ${fmtBytes(r.destTotalBytes)}`) : null),
      r.hold ? h("div", { class: "banner s-bad", style: { marginTop: "14px" } }, h("div", { class: "grow" }, h("strong", null, "Safety hold: "), r.hold.reason)) : null,
      h("div", { class: "section" }, h("h2", null, "What happened"), h("div", { class: "grid stats" },
        stat("Source", fmtNum(s.sourceFiles) + " files", fmtBytes(s.sourceBytes) + (s.seconds ? " · compared in " + fmtDur(s.seconds) : "")),
        stat("New", fmtNum(s.newFiles), fmtBytes(s.newBytes)),
        stat("Changed", fmtNum(s.changedFiles), fmtBytes(s.changedBytes)),
        stat("Removed from backup", fmtNum(s.deletedFiles) + " files", fmtNum(s.deletedDirs) + " folders · " + fmtBytes(s.deletedBytes)),
        stat("Copied", fmtNum(c.filesCopied) + " files", fmtBytes(c.bytesCopied) + (speed ? " · " + speed : "")),
        stat("Failed", fmtNum(c.filesFailed) + " files", c.dirsFailed ? fmtNum(c.dirsFailed) + " folders" : ""),
        stat("Versioned", fmtNum(v.itemsVersioned), fmtBytes(v.bytesVersioned) + (v.snapshot ? " · " + v.snapshot : "")),
        stat("Old versions removed", fmtNum(v.snapshotsPruned), fmtBytes(v.bytesPruned)),
        stat("Verified", fmtNum(vf.filesChecked) + " files", (vf.mismatches ? vf.mismatches + " mismatch(es)" : "no mismatches") + " · " + fmtBytes(vf.bytesChecked)))),
      vf.mismatchPaths && vf.mismatchPaths.length ? h("div", { class: "section" }, h("h2", { class: "t-bad" }, "Verification mismatches"), h("pre", null, vf.mismatchPaths.join("\n"))) : null,
      h("div", { class: "section" }, listBlock("Errors", r.errors, "errors"), listBlock("Warnings", r.warnings, "warnings"), listBlock("Notes", r.notes, "muted")),
      r.copyErrors && r.copyErrors.length ? h("div", { class: "section" }, h("h2", null, `Files that could not be copied (${fmtNum(d.copyErrorTotal)})`),
        h("div", { class: "table-wrap" }, h("table", null, h("thead", null, h("tr", null, h("th", null, "Error"), h("th", null, "Path"), h("th", { class: "hide-narrow" }, "Reason"))),
          h("tbody", null, r.copyErrors.map((e) => h("tr", null, h("td", { class: "nowrap" }, e.code + " " + e.action), h("td", { class: "small break" }, e.path), h("td", { class: "hide-narrow small" }, e.message))))))) : null,
      h("div", { class: "section" }, h("h2", null, "Logs"),
        Object.values(d.logs).some(Boolean)
          ? h("div", { class: "row" }, logBtn("scan", "Comparison log"), logBtn("copy", "Copy log"), logBtn("changes", "List of changes"))
          : h("p", { class: "muted" }, "The detailed logs of this run have been cleaned up.")));
  },
};

// ---- Restore ------------------------------------------------------------------------------------

RDB.pages.restore = {
  async render(main, jobId) {
    const jobs = await GET("/jobs");
    if (!jobs.length) { fill(main, h("h1", null, "Restore"), h("div", { class: "card empty" }, "No backup jobs yet.")); return; }
    const job = jobs.find((j) => j.id === jobId) || jobs[0];
    const snaps = await GET(`/jobs/${enc(job.id)}/snapshots`).catch((e) => { toast(e.message, "bad"); return []; });
    const selected = new Map(); // "snapshot|path" -> {snapshot, path}
    let manifest = null, current = null, filter = "";

    const jobSel = h("select", { onchange: (e) => go("#/restore/" + enc(e.target.value)) }, jobs.map((j) => h("option", { value: j.id }, j.name)));
    jobSel.value = job.id;
    const snapList = h("div", { class: "picker-list", style: { maxHeight: "60vh" } });
    const items = h("div");
    const selInfo = h("strong");
    const restoreBtn = h("button", { type: "button", class: "primary", disabled: true, onclick: (e) => busy(e, doRestore) }, "Restore selected");
    const targetMode = h("select", { onchange: () => { otherRow.classList.toggle("hidden", targetMode.value !== "other"); } },
      job.network ? null : h("option", { value: "original" }, "To the original location"), h("option", { value: "other" }, "To another folder…"));
    const otherInput = h("input", { type: "text", placeholder: "e.g. E:\\Restored" });
    const otherRow = h("div", { class: "input-row" + (job.network ? "" : " hidden") }, otherInput, h("button", { type: "button", onclick: async () => { const p = await pickFolder("Restore into", otherInput.value); if (p) otherInput.value = p; } }, "Browse…"));
    const conflict = h("select", null, h("option", { value: "KeepBoth" }, "If the file exists: keep both"), h("option", { value: "Overwrite" }, "If the file exists: overwrite it"), h("option", { value: "Skip" }, "If the file exists: skip it"));

    const updateSel = () => { selInfo.textContent = selected.size ? `${fmtNum(selected.size)} item(s) selected` : "Nothing selected"; restoreBtn.disabled = selected.size === 0; };

    function drawSnaps() {
      clear(snapList);
      if (!snaps.length) { snapList.append(h("div", { class: "empty" }, "No versions yet. They appear after a backup replaces or removes files.")); return; }
      for (const s of snaps) {
        snapList.append(h("div", { class: "it" + (current === s.name ? " sel" : ""), style: current === s.name ? { background: "var(--accent-soft)" } : null, tabindex: "0",
          onclick: () => openSnap(s.name), onkeydown: (e) => { if (e.key === "Enter") openSnap(s.name); } },
          h("div", { class: "grow" }, h("div", null, fmtTime(s.createdUtc)), h("div", { class: "small muted" }, s.itemCount >= 0 ? `${fmtNum(s.itemCount)} items · ${fmtBytes(s.totalBytes)}` : "no index"))));
      }
    }
    async function openSnap(name) {
      current = name; drawSnaps();
      fill(items, h("div", { class: "loading" }, h("span", { class: "spinner" })));
      try { manifest = await GET(`/jobs/${enc(job.id)}/snapshots/${enc(name)}`); drawItems(); } catch (e) { fill(items, h("p", { class: "t-bad" }, e.message)); }
    }
    function drawItems() {
      const q = filter.toLowerCase();
      const all = manifest.items.filter((i) => !q || i.path.toLowerCase().includes(q));
      const shown = all.slice(0, 2000);
      const key = (i) => current + "|" + i.path;
      const allBox = h("input", { type: "checkbox", "aria-label": "Select all shown", checked: shown.length > 0 && shown.every((i) => selected.has(key(i))), onchange: (e) => {
        for (const i of shown) e.target.checked ? selected.set(key(i), { snapshot: current, path: i.path }) : selected.delete(key(i));
        drawItems(); updateSel();
      } });
      const search = h("input", { type: "search", placeholder: "Filter by name or folder", value: filter, oninput: (e) => { filter = e.target.value; const pos = e.target.selectionStart; drawItems(); const s2 = items.querySelector("input[type=search]"); s2.focus(); s2.setSelectionRange(pos, pos); } });
      fill(items, 
        h("div", { class: "row", style: { marginBottom: "8px" } }, h("div", { class: "grow" }, search), h("span", { class: "small muted" }, `${fmtNum(all.length)} of ${fmtNum(manifest.items.length)}`)),
        h("div", { class: "table-wrap", style: { maxHeight: "55vh", overflow: "auto" } }, h("table", null,
          h("thead", null, h("tr", null, h("th", null, allBox), h("th", null, "Item"), h("th", null, "What happened"), h("th", { class: "right hide-narrow" }, "Size"), h("th", { class: "hide-narrow" }, "Modified"))),
          h("tbody", null, shown.map((i) => h("tr", null,
            h("td", null, h("input", { type: "checkbox", checked: selected.has(key(i)), "aria-label": "Select", onchange: (e) => { e.target.checked ? selected.set(key(i), { snapshot: current, path: i.path }) : selected.delete(key(i)); updateSel(); } })),
            h("td", { class: "small break" }, (i.isDir ? "📁 " : "") + i.path),
            h("td", { class: "small" }, i.kind === "Deleted" ? "Deleted from source" : "Replaced by a newer copy"),
            h("td", { class: "right small hide-narrow nowrap" }, i.isDir ? "" : fmtBytes(i.size)),
            h("td", { class: "small hide-narrow nowrap" }, fmtTime(i.lastWriteUtc))))))),
        all.length > shown.length ? h("p", { class: "small muted" }, "Showing the first 2,000. Use the filter to narrow down.") : null);
    }
    async function doRestore() {
      const target = targetMode.value === "other" ? otherInput.value.trim() : null;
      if (targetMode.value === "other" && !target) { toast("Choose a folder to restore into.", "warn"); return; }
      const where = target || job.sourcePath;
      if (!(await confirmDlg("Restore", `Restore ${fmtNum(selected.size)} item(s) into ${where}? ${conflict.options[conflict.selectedIndex].text}.`, "Restore"))) return;
      const r = await POST(`/jobs/${enc(job.id)}/restore`, { items: [...selected.values()], target, conflict: conflict.value });
      selected.clear(); updateSel(); if (manifest) drawItems();
      const msg = `Restored ${fmtNum(r.restored)} item(s) to ${r.target}` + (r.skipped ? `, skipped ${fmtNum(r.skipped)}` : "") + ".";
      if (r.errorCount) dialog("Restore finished with errors", h("div", null, h("p", null, msg), h("pre", null, r.errors.join("\n"))));
      else toast(msg, "good", 7000);
    }

    fill(main, 
      h("div", { class: "page-head" }, h("div", { class: "grow" }, h("h1", null, "Restore"),
        h("div", { class: "muted small" }, "Get back files that were deleted or replaced. Each version folder holds what a backup run removed or overwrote on the backup drive.")), jobSel),
      h("div", { class: "grid", style: { gridTemplateColumns: "minmax(220px, 300px) minmax(0, 1fr)", alignItems: "start" }, id: "restore-grid" },
        h("div", null, h("h3", null, "Versions"), snapList),
        h("div", null, h("h3", null, "Items"), items)),
      h("div", { class: "card", style: { marginTop: "14px", position: "sticky", bottom: "8px" } }, h("div", { class: "row" }, selInfo, h("span", { class: "grow" }), targetMode, conflict, restoreBtn), otherRow,
        h("div", { class: "small muted", style: { marginTop: "6px" } }, "Files currently on the backup drive (the latest copy) can be copied back with Explorer at " + job.destinationPath + ".")));
    if (matchMedia("(max-width: 860px)").matches) $("#restore-grid").style.gridTemplateColumns = "1fr";
    drawSnaps(); updateSel();
    fill(items, h("div", { class: "empty" }, snaps.length ? "Choose a version on the left." : ""));
    if (snaps.length) openSnap(snaps[0].name);
  },
};

// ---- Drives & schedule ----------------------------------------------------------------------------

RDB.pages.drives = {
  async render(main) {
    const load = async (refresh) => {
      const [d, t] = await Promise.all([GET("/drives" + (refresh ? "?refresh=true" : "")), GET("/tasks")]);
      draw(d, t);
    };
    function draw(d, t) {
      fill(main, 
        h("div", { class: "page-head" }, h("div", { class: "grow" }, h("h1", null, "Drives & schedule"), h("div", { class: "muted small" }, "Read " + fmtRel(d.collectedUtc) + " from Windows storage and SMART data.")),
          h("button", { type: "button", onclick: (e) => busy(e, () => load(true)) }, "↻ Refresh")),
        d.error ? h("div", { class: "banner s-warn" }, h("div", { class: "grow" }, d.error)) : null,
        h("div", { class: "grid two" }, d.disks.map((x) => diskCard(x, d.volumes, false))),
        t.legacy.length ? h("div", { class: "section" }, legacyBanner(t.legacy), taskTable(t.legacy, true)) : null,
        h("div", { class: "section" }, h("div", { class: "card-head" }, h("h2", { class: "grow" }, "Scheduled tasks"),
          h("button", { type: "button", onclick: (e) => busy(e, async () => {
            const r = await POST("/tasks/sync");
            await dialog("Schedules repaired", h("pre", null, r.log.join("\n") || "Nothing to change."));
            load(false);
          }) }, "Repair schedules")),
          h("p", { class: "muted small" }, "Backups and the hourly health check run from Windows Task Scheduler (folder “Ready Data Backup”) as SYSTEM, independently of this dashboard."),
          t.tasks.length ? taskTable(t.tasks, false) : h("div", { class: "card empty" }, "No scheduled tasks. Use “Repair schedules”.")));
    }
    function legacyBanner(legacy) {
      const gaps = legacy.filter((x) => !x.enabled).flatMap((x) => x.uncovered || []);
      if (legacy.some((x) => x.enabled))
        return h("div", { class: "banner s-warn" }, h("div", { class: "grow" },
          h("strong", null, "Your old robocopy tasks are still active. "), "Running both copies the same data twice and they can get in each other's way. Disable them once your Ready Data Backup jobs are working."));
      if (gaps.length)
        return h("div", { class: "banner s-bad" }, h("div", { class: "grow" },
          h("strong", null, `Not backed up: ${gaps.join(", ")}. `), "The old tasks for these are turned off and no job here backs them up. In the desktop app, use Jobs › Import with the old script and save the job."));
      return h("div", { class: "banner s-good" }, h("div", { class: "grow" }, "Your old robocopy tasks are turned off, and jobs here back up what they copied."));
    }
    function taskTable(tasks, legacy) {
      return h("div", { class: "table-wrap" }, h("table", null,
        h("thead", null, h("tr", null, h("th", null, "Task"), h("th", null, "State"), h("th", { class: "hide-narrow" }, "Last run"), h("th", { class: "hide-narrow" }, "Result"), h("th", null, "Next run"), legacy ? h("th", null, "") : null)),
        h("tbody", null, tasks.map((x) => h("tr", null,
          h("td", null, h("div", null, x.name), legacy ? h("div", { class: "small muted break" }, x.action) : null,
            legacy && x.copies && x.copies.length ? h("div", { class: "small " + (x.uncovered.length ? "t-warn" : "t-good") },
              x.copies.map((c) => h("div", null, `${c.source} → ${c.destination}: ` + (c.job ? `backed up by the job “${c.job}”` : "no job here backs this up")))) : null),
          h("td", null, x.enabled ? pill(x.state || "Ready", "s-good") : pill("Disabled", "s-neutral")),
          h("td", { class: "hide-narrow small nowrap" }, fmtTime(x.lastRun)),
          h("td", { class: "hide-narrow small" }, x.lastResultText),
          h("td", { class: "small nowrap" }, x.enabled ? fmtTime(x.nextRun) : "—"),
          legacy ? h("td", { class: "right" }, x.enabled ? h("button", { type: "button", class: "small", onclick: (e) => busy(e, async () => {
            const gap = x.uncovered && x.uncovered.length
              ? ` No job here backs up ${x.uncovered.join(" or ")} yet, so once this task is disabled, ${x.uncovered.length === 1 ? "it isn't" : "they aren't"} backed up at all. Import the task's script in the desktop app (Jobs › Import) and save the job first.` : "";
            if (!(await confirmDlg("Disable old task", `Disable “${x.path}”?${gap} You can re-enable it in Task Scheduler.`, "Disable", !!gap))) return;
            await POST("/tasks/legacy/disable", { path: x.path }); toast("Disabled.", "good"); load(false);
          }) }, "Disable") : null) : null)))));
    }
    await load(false);
  },
};

// ---- Diagnostics ----------------------------------------------------------------------------------

RDB.pages.diagnostics = {
  async render(main) {
    const [info, events] = await Promise.all([GET("/diag"), GET("/events?max=100")]);
    let level = "", follow = false, stopFollow = null;
    const fileSel = h("select", { "aria-label": "Log file", onchange: () => loadLog(true) },
      info.logFiles.map((f) => h("option", { value: f.name }, `${f.name} (${fmtBytes(f.size)})`)));
    const seg = h("div", { class: "seg", role: "group", "aria-label": "Level" });
    [["", "All"], ["INFO", "Info+"], ["WARN", "Warnings+"], ["ERROR", "Errors"]].forEach(([v, t]) =>
      seg.append(h("button", { type: "button", class: v === level ? "on" : "", onclick: (e) => { level = v; seg.querySelectorAll("button").forEach((b) => b.classList.remove("on")); e.currentTarget.classList.add("on"); loadLog(true); } }, t)));
    const search = h("input", { type: "search", placeholder: "Search", style: { maxWidth: "220px" } });
    let st = null; search.addEventListener("input", () => { clearTimeout(st); st = setTimeout(() => loadLog(true), 350); });
    const maxSel = h("select", { "aria-label": "Entries", onchange: () => loadLog(true) }, ["200", "500", "2000", "5000"].map((n) => h("option", { value: n }, "Last " + n)));
    maxSel.value = "500";
    const followBox = h("label", { class: "check" }, h("input", { type: "checkbox", onchange: (e) => setFollow(e.target.checked) }), "Follow");
    const logBox = h("div", { class: "log", role: "log", "aria-live": "off" });
    const status = h("span", { class: "small muted" });
    const debugBox = h("input", { type: "checkbox", checked: info.debugLogging, onchange: async (e) => {
      try { await POST("/diag/debug", { enabled: e.target.checked }); toast("Debug logging " + (e.target.checked ? "on. Reproduce the problem, then download the log or bundle." : "off."), "good"); }
      catch (ex) { e.target.checked = !e.target.checked; fail(ex); }
    } });

    async function loadLog(scrollEnd) {
      const atEnd = logBox.scrollTop + logBox.clientHeight >= logBox.scrollHeight - 30;
      try {
        const r = await GET(`/diag/log?file=${enc(fileSel.value || "")}&level=${enc(level)}&q=${enc(search.value)}&max=${maxSel.value}`);
        clear(logBox);
        if (!r.entries.length) logBox.append(h("div", { class: "empty" }, "No matching entries."));
        for (const e of r.entries) {
          logBox.append(h("div", { class: "e " + e.level },
            h("span", { class: "t faint" }, e.time ? e.time.replace("T", " ").slice(0, 19) : ""),
            h("span", { class: "r faint" }, (e.role || "?") + (e.processId ? " " + e.processId : "")),
            h("span", { class: "lvl-" + e.level }, e.level),
            h("span", { class: "m" }, e.message)));
        }
        status.textContent = `${r.entries.length} entries · ${r.file} · ${fmtBytes(r.size)} · updated ${new Date().toLocaleTimeString()}`;
        if (scrollEnd || atEnd) logBox.scrollTop = logBox.scrollHeight;
      } catch (e) { status.textContent = e.message; }
    }
    function setFollow(on) {
      follow = on;
      if (stopFollow) { stopFollow(); stopFollow = null; }
      if (on) stopFollow = poll(() => loadLog(false), 3000);
    }

    const w = info.web || {};
    fill(main, 
      h("div", { class: "page-head" }, h("div", { class: "grow" }, h("h1", null, "Diagnostics"), h("div", { class: "muted small" }, "Check what the program itself is doing. Save logs puts the logs in one file to send with a problem report; names, user names, e-mail and IP addresses and home folders are masked in it.")),
        h("button", { type: "button", class: "primary", onclick: () => { download("/diag/bundle"); toast("Preparing the logs… Your browser saves the file in its downloads folder.", "info"); } }, "⬇ Save logs")),
      h("div", { class: "grid two" },
        h("div", { class: "card" }, h("h2", null, "Program"), h("div", { class: "kv small" },
          [["Version", info.version], ["Computer", info.machine], ["Windows", info.os], ["Runtime", info.runtime],
          ["Service account", info.account + (info.elevated ? "" : " (not elevated!)")], ["Service running since", fmtTime(info.serviceStartedUtc) + " (" + fmtRel(info.serviceStartedUtc) + ")"],
          ["Memory", info.memoryMB + " MB"], ["System up", info.systemUptimeHours + " hours"], ["Program file", info.exePath], ["Data folder", info.dataFolder],
          ["Settings changed", fmtTime(info.configChangedUtc)], ["Time zone", info.timeZone]].map(([k, v]) => [h("span", { class: "k" }, k), h("span", { class: "v break" }, v)]))),
        h("div", { class: "card" }, h("h2", null, "Web dashboard"), h("div", { class: "kv small" },
          [["Listening", w.listening ? `port ${w.port} (${w.https ? "HTTPS" : "HTTP"})` : "no"], ["Addresses", (w.urls || []).join("  ")],
          ["Certificate", w.certificateExpiresUtc ? "valid until " + new Date(w.certificateExpiresUtc).toLocaleDateString() : "—"],
          ["Firewall", w.firewallRule || "—"], ["Signed-in browsers", String(info.sessions)], ["Problem", w.error || "none"]].map(([k, v]) => [h("span", { class: "k" }, k), h("span", { class: "v break" }, v)])),
          h("hr"), h("label", { class: "check" }, debugBox, h("span", null, h("strong", null, "Debug logging"),
            h("span", { class: "help muted small" }, "Records much more detail (robocopy command lines, web requests, scheduler calls) from every part of the program. Turn it on, reproduce the problem, then download the log. Turn it off afterwards."))))),
      h("div", { class: "section" }, h("div", { class: "card-head" }, h("h2", { class: "grow" }, "Program log"),
        h("button", { type: "button", onclick: () => fileSel.value && download("/diag/logs/" + enc(fileSel.value)) }, "⬇ Download log")),
        h("p", { class: "small muted" }, "All parts of Ready Data Backup write here: the service, each backup run (job), the health monitor and the desktop app (ui)."),
        h("div", { class: "row", style: { marginBottom: "8px" } }, fileSel, seg, search, maxSel, followBox, h("span", { class: "grow" }), status),
        logBox),
      h("div", { class: "section" }, h("h2", null, "Events"), eventsList(events)));
    await loadLog(true);
    return { dispose: () => { if (stopFollow) stopFollow(); } };
  },
};

// ---- Settings ------------------------------------------------------------------------------------

RDB.pages.settings = {
  async render(main) {
    const [s, sessions, companions] = await Promise.all([GET("/settings"), GET("/sessions"), GET("/companions")]);
    const original = JSON.parse(JSON.stringify(s));
    let emailPassword = "";
    const get = (path) => path.split(".").reduce((o, k) => o[k], s);
    const set = (path, v) => { const ks = path.split("."), last = ks.pop(); ks.reduce((o, k) => o[k], s)[last] = v; };
    const text = (path, label, help, type = "text") => h("div", { class: "field" }, h("label", null, label),
      h("input", { type, value: get(path) ?? "", oninput: (e) => set(path, e.target.value) }), help ? h("div", { class: "help" }, help) : null);
    const num = (path, label, help, min, max) => h("div", { class: "field" }, h("label", null, label),
      h("input", { type: "number", value: get(path), min, max, oninput: (e) => set(path, Number(e.target.value)) }), help ? h("div", { class: "help" }, help) : null);
    const check = (path, label, help) => h("label", { class: "check" }, h("input", { type: "checkbox", checked: get(path), onchange: (e) => set(path, e.target.checked) }),
      h("span", null, h("strong", null, label), help ? h("span", { class: "help muted small" }, help) : null));
    const select = (path, label, options) => { const el = h("select", { onchange: (e) => set(path, e.target.value) }, options.map(([v, t]) => h("option", { value: v }, t))); el.value = get(path); return h("div", { class: "field" }, h("label", null, label), el); };
    const levels = [["Info", "Everything"], ["Success", "Successes and problems"], ["Warning", "Warnings and errors"], ["Error", "Errors only"]];
    const card = (title, help, ...kids) => h("div", { class: "card" }, h("h2", null, title), help ? h("p", { class: "muted small" }, help) : null, ...kids);

    const pwInput = h("input", { type: "password", autocomplete: "new-password", placeholder: s.hasEmailPassword ? "Saved — type to replace" : "", oninput: (e) => { emailPassword = e.target.value; } });
    const testBtn = (label, path) => h("button", { type: "button", onclick: (e) => busy(e, async () => { const r = await POST(path, { ...s, emailPassword }); toast(r.message, "good"); }) }, label);

    async function save() {
      const r0 = original.remote, r1 = s.remote;
      if (r0.enabled && !r1.enabled && !(await confirmDlg("Turn off web access", "This dashboard will stop working, for you too. Turn it back on in the desktop app on the server.", "Turn off", true))) return;
      const remoteChanged = r0.port !== r1.port || r0.useHttps !== r1.useHttps || r0.allowOutsideLocalNetwork !== r1.allowOutsideLocalNetwork || r0.enabled !== r1.enabled;
      const r = await PUT("/settings", { ...s, emailPassword });
      Object.assign(original, JSON.parse(JSON.stringify(s)));
      const errs = (r.schedule || []).filter((l) => l.startsWith("ERROR"));
      toast("Settings saved." + (errs.length ? " " + errs.join(" ") : ""), errs.length ? "warn" : "good");
      if (remoteChanged && r1.enabled) {
        const url = `${r1.useHttps ? "https" : "http"}://${location.hostname}:${r1.port}/`;
        dialog("Web access changed", h("div", null, h("p", null, "The dashboard restarts with the new settings within a few seconds. Continue at:"), h("p", null, h("a", { href: url }, url))),
          [{ label: "Open", primary: true, action: () => { location.href = url; } }]);
      }
    }

    const newPw = h("input", { type: "password", autocomplete: "new-password" }), newPw2 = h("input", { type: "password", autocomplete: "new-password" }), curPw = h("input", { type: "password", autocomplete: "current-password" });
    const sessTable = () => h("div", { class: "table-wrap" }, h("table", null,
      h("thead", null, h("tr", null, h("th", null, "Browser"), h("th", null, "Address"), h("th", { class: "hide-narrow" }, "Signed in"), h("th", null, "Last used"))),
      h("tbody", null, sessions.map((x) => h("tr", null, h("td", null, x.device, x.current ? h("span", { class: "small t-good" }, " (this one)") : null), h("td", { class: "small" }, x.address),
        h("td", { class: "hide-narrow small" }, fmtTime(x.createdUtc)), h("td", { class: "small" }, fmtRel(x.lastSeenUtc)))))));

    const saveBtn = () => h("button", { type: "button", class: "primary", onclick: (e) => busy(e, save) }, "Save settings");
    // Warnings turned off on the Dashboard; each can be turned back on here (applies right away, not with Save).
    const mutedBox = h("div", { class: "stack", style: { marginTop: "14px" } });
    function drawMuted() {
      const list = s.monitor.muted || [];
      fill(mutedBox, h("strong", null, "Turned-off warnings"),
        h("div", { class: "help muted small" }, "Turn off a warning you don't need with its button on the Dashboard. It isn't shown or sent any more, unless the problem gets worse."),
        list.length ? h("ul", { class: "findings" }, list.map((m) => h("li", null,
          h("div", { class: "grow" }, h("strong", null, m.title), h("div", { class: "small muted" }, "Turned off " + fmtRel(m.mutedUtc))),
          h("button", { type: "button", class: "small", style: { alignSelf: "flex-start" }, "aria-label": "Turn back on: " + m.title,
            onclick: (e) => busy(e, async () => {
              await POST("/monitor/unmute", { key: m.key });
              s.monitor.muted = list.filter((x) => x.key !== m.key);
              original.monitor.muted = JSON.parse(JSON.stringify(s.monitor.muted));
              toast("Warning turned back on.", "good");
              drawMuted();
            }) }, "Turn back on")))) : h("div", { class: "small muted" }, "No warnings are turned off."));
    }
    drawMuted();
    // The cards, beside a list of them and Find a setting (settings-index.js)
    const cards = h("div", { class: "set-cards" },
      card("Appearance", "Theme for this browser. The desktop app has its own setting.", themePicker()),
      card("E-mail alerts", null, h("div", { class: "stack" }, check("notifications.email.enabled", "Send e-mail alerts"),
        h("div", { class: "form-grid" }, text("notifications.email.smtpHost", "SMTP server", "e.g. smtp.gmail.com"), num("notifications.email.port", "Port", "587 (STARTTLS) or 465", 1, 65535),
          h("div", { class: "field" }, h("span", { class: "label" }, "\u00a0"), check("notifications.email.useSsl", "Use TLS/SSL")),
          text("notifications.email.username", "User name"), h("div", { class: "field" }, h("label", null, "Password"), pwInput, h("div", { class: "help" }, "For Gmail/Outlook use an app password.")),
          text("notifications.email.from", "From"), text("notifications.email.to", "To", "Separate several with commas."),
          select("notifications.email.minLevel", "Send", levels)),
        h("div", null, testBtn("Send test e-mail", "/settings/test-email")))),
      card("Phone notifications (webhook)", "ntfy works well: install the ntfy app, subscribe to a hard-to-guess topic, and enter https://ntfy.sh/your-topic here.",
        h("div", { class: "stack" }, check("notifications.webhook.enabled", "Send notifications"),
          h("div", { class: "form-grid" }, select("notifications.webhook.kind", "Service", [["Ntfy", "ntfy"], ["Discord", "Discord webhook"], ["GenericJson", "Other (JSON POST)"]]),
            h("div", { class: "field wide" }, h("label", null, "URL"), h("input", { type: "text", value: s.notifications.webhook.url, oninput: (e) => set("notifications.webhook.url", e.target.value) })),
            select("notifications.webhook.minLevel", "Send", levels)),
          h("div", null, testBtn("Send test notification", "/settings/test-webhook")))),
      card("Health monitor", "Runs every hour in the background: overdue backups, missing drives, disk health and free space.",
        h("div", { class: "form-grid" }, check("monitor.enabled", "Check health regularly"), num("monitor.intervalMinutes", "Every (minutes)", null, 5, 1440),
          num("monitor.diskTemperatureWarnC", "Warn above (°C)", null, 30, 90), num("monitor.freeSpaceWarnPercent", "Warn when free space below (%)", null, 1, 50),
          num("monitor.remindAfterHours", "Repeat an unresolved alert after (hours)", null, 1, 720)), mutedBox),
      card("General", null, h("div", { class: "form-grid" },
        check("general.runJobsSequentially", "One backup at a time", "Recommended when jobs share drives."),
        num("general.historyRetentionDays", "Keep run history (days)", null, 7, 3650),
        num("general.detailedLogRetentionDays", "Keep robocopy logs (days)", null, 1, 3650),
        check("general.debugLogging", "Debug logging", "Much more detail in the program log. Use while troubleshooting."),
        check("general.checkForUpdates", "Check for new versions", "Asks GitHub about twice a day; nothing about your backups is sent. Updates are installed from the desktop app on the server (Settings › Updates)."))),
      card("Web access", "How this dashboard is reached. Changes apply within a few seconds.",
        h("div", { class: "form-grid" }, check("remote.enabled", "Allow access from a browser"), num("remote.port", "Port", null, 1, 65535),
          check("remote.useHttps", "Encrypt (HTTPS)", "Strongly recommended. Uses the server's own certificate."),
          check("remote.allowOutsideLocalNetwork", "Allow outside the local network", "Off: only devices on your home network (and VPNs such as Tailscale). Never forward this port on your router."),
          num("remote.sessionDays", "Stay signed in for (days)", null, 1, 365))),
      companionCard(companions, card),
      card("Dashboard password", null, h("div", { class: "form-grid" },
        h("div", { class: "field" }, h("label", null, "Current password"), curPw), h("div", { class: "field" }, h("label", null, "New password"), newPw, h("div", { class: "help" }, "At least 8 characters.")),
        h("div", { class: "field" }, h("label", null, "New password again"), newPw2),
        h("div", { class: "field" }, h("span", { class: "label" }, "\u00a0"), h("button", { type: "button", onclick: (e) => busy(e, async () => {
          if (newPw.value !== newPw2.value) { toast("The new passwords don't match.", "warn"); return; }
          const r = await POST("/password", { current: curPw.value, new: newPw.value });
          curPw.value = newPw.value = newPw2.value = "";
          toast("Password changed." + (r.signedOut ? ` ${r.signedOut} other browser(s) signed out.` : ""), "good");
        }) }, "Change password")))),
      card("Signed-in browsers", null, sessTable(), h("div", { style: { marginTop: "10px" } }, h("button", { type: "button", onclick: (e) => busy(e, async () => {
        const r = await POST("/sessions/sign-out-others"); toast(`${r.signedOut} browser(s) signed out.`, "good"); go("#/settings");
      }) }, "Sign out all other browsers"))),
      card("Export and import settings", "Save every backup job and setting to a file: to keep a copy, move to a new server or undo a change. Passwords are never exported, and an import keeps the passwords and web access settings already set on the server. The server also keeps a copy of the configuration each day (last 30).",
        h("div", { class: "row" },
          h("button", { type: "button", onclick: () => download("/settings/export") }, "Export settings"),
          h("button", { type: "button", onclick: () => importSettings() }, "Import settings…"))),
      card("About", null, h("div", { class: "stack" },
        h("div", null, "Ready Data Backup " + (RDB.session?.version || "")),
        h("div", { class: "banner s-warn", style: { marginBottom: 0 } }, h("span", { class: "grow small" }, "This software has not been thoroughly tested. Use it at your own risk, and keep another copy of anything important.")),
        h("div", { class: "small muted" }, "Source code, new versions and problem reports: ", h("a", { href: REPO_URL, target: "_blank", rel: "noopener noreferrer" }, REPO_URL)))),
      h("div", { class: "row", style: { justifyContent: "flex-end", marginTop: "16px" } }, saveBtn()));
    const index = settingsIndex();
    fill(main,
      h("div", { class: "page-head" }, h("div", { class: "grow" }, h("h1", null, "Settings"), h("div", { class: "muted small" }, "Shared with the desktop app on the server.")), saveBtn()),
      h("div", { class: "set-wrap" }, h("div", { class: "set-page" }, index, cards)));
    return attachSettingsIndex({ index, page: cards });
  },
};

/** Settings › Companion PCs: folder for their backups, pairing codes and the paired PCs. */
function companionCard(c, card) {
  const root = h("input", { type: "text", value: c.settings.destinationRoot || "", placeholder: c.suggestedRoot || "E:\\Companion PCs" });
  const time = h("input", { type: "text", value: c.settings.defaultTime || "12:30", inputmode: "numeric" });
  const stale = h("input", { type: "number", value: c.settings.staleAfterHours, min: 0, max: 1440 });
  const codeBox = h("div");
  const warn = !c.webEnabled ? "Turn on web access (below) first: other PCs connect through it." : c.notReady;

  function showCode(r) {
    fill(codeBox, h("div", { class: "banner s-info", style: { marginTop: "12px" } },
      h("span", { class: "mono", style: { fontSize: "26px", fontWeight: "600", letterSpacing: "1px" } }, r.code),
      h("div", { class: "grow small" }, "On the other PC, open Ready Data Backup Companion and enter the server address ", h("strong", null, r.server),
        ` and this code. It works once, until ${fmtTime(r.expiresUtc)}.`),
      h("button", { type: "button", onclick: (e) => busy(e, async () => { await DEL("/companions/pairing-code"); clear(codeBox); }) }, "Cancel code")));
  }

  async function removePc(pc) {
    const jobsBox = h("input", { type: "checkbox", checked: false });
    const body = h("div", { class: "stack" },
      h("p", null, `${pc.computer} will no longer be able to add folders until it is paired again. To stop sharing its folders, remove them in the companion app on ${pc.computer} (or uninstall it there).`),
      pc.items.length ? h("label", { class: "check" }, jobsBox, h("span", null, h("strong", null, `Also remove its ${pc.items.length} backup job(s)`),
        h("span", { class: "help muted small" }, "The files already backed up stay on the backup drive. Leave this off to keep backing up with the current sign-in."))) : null);
    await dialog(`Remove ${pc.computer}?`, body, [
      { label: "Cancel", value: null },
      { label: "Remove", danger: true, action: async () => {
        await DEL(`/companions/${enc(pc.id)}?deleteJobs=${jobsBox.checked}`);
        toast(`${pc.computer} removed.`, "good");
        go("#/settings");
      } }]);
  }

  const itemLine = (i) => h("li", null,
    h("span", { class: "break" }, i.localPath + (i.files && i.files.length ? ` (${i.files.length} file${i.files.length === 1 ? "" : "s"})` : "")), " ",
    pill(i.statusText, HEALTH[i.health]), " ",
    h("span", { class: "muted" }, i.running ? "backing up now" : i.lastSuccessUtc ? "last backup " + fmtRel(i.lastSuccessUtc) : "not backed up yet"),
    " · ", h("a", { href: "#/jobs/" + enc(i.jobId) }, "job"));

  const pcs = c.pcs.length ? c.pcs.map((pc) => h("div", { style: { borderTop: "1px solid var(--border)", paddingTop: "10px", marginTop: "10px" } },
    h("div", { class: "row" }, h("strong", null, "🖥 " + pc.computer), pill(pc.online ? "On the network" : "Not seen recently", pc.online ? "s-good" : "s-neutral"),
      h("span", { class: "grow" }), h("button", { type: "button", "aria-label": `Remove ${pc.computer}…`, onclick: () => removePc(pc) }, "Remove…")),
    h("div", { class: "small muted", style: { marginTop: "4px" } }, `Paired by ${pc.windowsUser} · last seen ${fmtRel(pc.lastSeenUtc)}` +
      (pc.addresses.length ? " · " + pc.addresses.join(", ") : "") + (pc.version ? " · companion " + pc.version : "")),
    pc.items.length ? h("ul", { class: "small", style: { margin: "6px 0 0" } }, pc.items.map(itemLine))
      : h("div", { class: "small muted", style: { marginTop: "4px" } }, "Nothing added yet. Right-click a folder or file on that PC and choose \u201cBack up with Ready Data Backup\u201d.")))
    : [h("p", { class: "small muted" }, "No PCs paired yet.")];

  return card("Companion PCs", "Back up folders and files from other PCs on your network. Install Ready Data Backup Companion on a PC, pair it with a code from here, then right-click any folder or file there and choose \u201cBack up with Ready Data Backup\u201d. The server copies them every day; a PC that is off is backed up when it is next on.",
    warn ? h("div", { class: "banner s-warn" }, h("span", { class: "grow" }, warn)) : null,
    h("div", { class: "form-grid" },
      h("div", { class: "field wide" }, h("label", null, "Back up other PCs into"),
        h("div", { class: "input-row" }, root, h("button", { type: "button", onclick: async () => { const p = await pickFolder("Folder for backups of other PCs", root.value || c.suggestedRoot); if (p) root.value = p; } }, "Browse…")),
        h("div", { class: "help" }, "Each PC gets a folder inside it, with old versions kept like every other backup. Don't use a drive another job mirrors to: that job would delete these backups." +
          (c.suggestedRoot && !c.settings.destinationRoot ? ` Suggested: ${c.suggestedRoot} (also copied by your main job).` : ""))),
      h("div", { class: "field" }, h("label", null, "Daily time for new items"), time, h("div", { class: "help" }, "24-hour HH:mm. Pick a time the PCs are usually on.")),
      h("div", { class: "field" }, h("label", null, "Alert when not backed up for (hours)"), stale, h("div", { class: "help" }, "0 = off. PCs are often off, so 72 is a good start."))),
    c.rootError ? h("div", { class: "banner s-bad", style: { marginTop: "12px" } }, h("span", { class: "grow" }, c.rootError)) : null,
    c.rootNote ? h("p", { class: "small muted" }, c.rootNote) : null,
    h("div", { class: "row", style: { marginTop: "12px" } },
      h("button", { type: "button", onclick: (e) => busy(e, async () => {
        await PUT("/companions/settings", { destinationRoot: root.value.trim(), defaultTime: time.value.trim(), staleAfterHours: Number(stale.value) });
        toast("Companion settings saved.", "good");
        go("#/settings");
      }) }, "Save companion settings"),
      h("button", { type: "button", class: "primary", onclick: (e) => busy(e, async () => showCode(await POST("/companions/pairing-code"))) }, "Pair a PC…")),
    codeBox,
    h("div", { style: { marginTop: "8px" } }, pcs));
}

/** Import: pick a file, show what will change, then apply. */
function importSettings() {
  const input = h("input", { type: "file", accept: ".json,application/json", style: { display: "none" } });
  input.addEventListener("change", async () => {
    const f = input.files && input.files[0];
    input.remove();
    if (!f) return;
    if (f.size > 2 * 1024 * 1024) { toast("That file is too big to be a settings file.", "bad"); return; }
    try {
      const text = await f.text();
      const p = await POST("/settings/import", { text, dryRun: true });
      const jobsBox = h("input", { type: "checkbox", checked: true }), settingsBox = h("input", { type: "checkbox", checked: true });
      const from = [p.machine ? "from " + p.machine : null, p.exportedUtc ? "on " + fmtTime(p.exportedUtc) : null].filter(Boolean).join(" ");
      const body = h("div", { class: "stack" },
        h("p", null, h("strong", null, f.name), from ? ` was exported ${from}.` : "."),
        h("label", { class: "check" }, jobsBox, h("span", null, h("strong", null, "Backup jobs"),
          h("span", { class: "help muted small" }, (p.currentJobs.length ? `Replace the ${p.currentJobs.length} current job(s) with ` : "Add ") +
            (p.jobs.length ? `${p.jobs.length} job(s): ${p.jobs.join(", ")}.` : "no jobs (the file has none)."))) ),
        h("label", { class: "check" }, settingsBox, h("span", null, h("strong", null, "Settings"),
          h("span", { class: "help muted small" }, "Notifications, health monitor and general settings."))),
        h("p", { class: "muted small" }, "Not changed: web access settings and all passwords. A copy of the current configuration is saved on the server first."),
        p.runningJobs.length ? h("div", { class: "banner s-warn" }, h("span", { class: "grow" }, "Running now: " + p.runningJobs.join(", ") + ". Jobs can't be replaced until they finish.")) : null,
        p.warnings.length ? h("div", null, h("strong", null, "Check after importing"), h("ul", { class: "small" }, p.warnings.slice(0, 15).map((w) => h("li", null, w)),
          p.warnings.length > 15 ? h("li", null, `…and ${p.warnings.length - 15} more`) : null)) : null);
      await dialog("Import settings", body, [
        { label: "Cancel", value: null },
        { label: "Import", primary: true, action: async () => {
          if (!jobsBox.checked && !settingsBox.checked) { toast("Tick the jobs, the settings, or both.", "warn"); return false; }
          const r = await POST("/settings/import", { text, jobs: jobsBox.checked, settings: settingsBox.checked });
          const errs = (r.schedule || []).filter((l) => l.startsWith("ERROR"));
          toast(`Imported. ${r.jobs} job(s) configured.` + (r.backup ? ` Previous configuration saved as ${r.backup}.` : "") + (errs.length ? " " + errs.join(" ") : ""), errs.length ? "warn" : "good", 9000);
          go("#/settings");
        } },
      ], { wide: true });
    } catch (e) { fail(e); }
  });
  document.body.append(input);
  input.click();
}
