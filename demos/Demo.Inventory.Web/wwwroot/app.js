(function () {
  "use strict";

  let token = "";
  let lastKey = "";
  const $ = (id) => document.getElementById(id);
  function clear(el) { while (el.firstChild) el.removeChild(el.firstChild); }
  function cell(text, cls) { const td = document.createElement("td"); td.textContent = text == null ? "" : String(text); if (cls) td.className = cls; return td; }

  function banner(msg, isErr) {
    const b = $("banner");
    b.textContent = msg;
    b.className = isErr ? "banner banner-err" : "banner banner-ok";
  }

  async function mint(persona) {
    const r = await fetch("/demo/auth/token", { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify({ persona }) });
    return await r.json();
  }

  async function api(path, opts) {
    const headers = Object.assign({ "Content-Type": "application/json" }, (opts && opts.headers) || {});
    if (token) headers.Authorization = "Bearer " + token;
    const r = await fetch(path, Object.assign({}, opts, { headers }));
    const t = await r.text();
    let body = null;
    try { body = t ? JSON.parse(t) : null; } catch { body = t; }
    return { status: r.status, body };
  }

  async function loadDashboard() {
    const res = await api("/api/dashboard");
    $("dashJson").textContent = JSON.stringify(res, null, 2);
    if (res.status === 200 && res.body) {
      $("kpiWh").textContent = res.body.warehouses;
      $("kpiSkus").textContent = res.body.totalSkus;
      $("kpiLow").textContent = res.body.lowStockCount;
      $("kpiVal").textContent = "$" + Number(res.body.inventoryValue).toLocaleString();
      $("ctxTenant").textContent = "Tenant: " + res.body.tenant;
      $("ctxStatus").textContent = "Status: " + res.body.status;
      $("ctxStatus").className = res.body.status === "Active" ? "badge badge-ok" : "badge badge-err";
    } else {
      $("ctxStatus").textContent = "HTTP " + res.status;
      $("ctxStatus").className = "badge badge-err";
      banner("HTTP " + res.status + ": " + (res.body && res.body.detail ? res.body.detail : ""), true);
    }
  }

  async function loadProducts() {
    const res = await api("/api/products");
    const body = $("productsBody");
    clear(body);
    if (res.status !== 200 || !Array.isArray(res.body)) return;
    for (const p of res.body) {
      const tr = document.createElement("tr");
      tr.appendChild(cell(p.sku, "mono"));
      tr.appendChild(cell(p.name));
      tr.appendChild(cell(p.quantity));
      tr.appendChild(cell("$" + Number(p.unitPrice).toFixed(2)));
      body.appendChild(tr);
    }
  }

  async function loadJobs() {
    const res = await api("/api/jobs");
    const body = $("jobsBody");
    clear(body);
    if (res.status !== 200 || !Array.isArray(res.body)) return;
    for (const j of res.body) {
      const tr = document.createElement("tr");
      tr.appendChild(cell(j.idempotencyKey, "mono"));
      tr.appendChild(cell(j.status));
      tr.appendChild(cell(j.attemptCount + "/" + j.maxAttempts));
      tr.appendChild(cell("v" + j.enqueuedMetadataVersion, "mono"));
      tr.appendChild(cell(j.lastError || "-"));
      body.appendChild(tr);
    }
  }

  async function loadAudit() {
    const res = await api("/api/audit");
    const body = $("auditBody");
    clear(body);
    if (res.status !== 200 || !Array.isArray(res.body)) return;
    for (const a of res.body) {
      const tr = document.createElement("tr");
      tr.appendChild(cell(a.eventType, "mono"));
      tr.appendChild(cell(a.outcome));
      tr.appendChild(cell(a.detail));
      tr.appendChild(cell(new Date(a.occurredAtUtc).toISOString(), "mono small"));
      body.appendChild(tr);
    }
  }

  async function refreshAll() {
    await Promise.all([loadDashboard(), loadProducts(), loadJobs(), loadAudit()]);
  }

  document.querySelectorAll(".nav-btn").forEach((btn) => {
    btn.addEventListener("click", () => {
      document.querySelectorAll(".nav-btn").forEach((b) => b.classList.remove("active"));
      document.querySelectorAll(".tab").forEach((t) => t.classList.remove("active"));
      btn.classList.add("active");
      $("tab-" + btn.dataset.tab).classList.add("active");
      $("pageTitle").textContent = btn.textContent;
    });
  });

  $("loginBtn").addEventListener("click", async () => {
    const d = await mint($("personaSelect").value);
    token = d.token;
    $("jwtMeta").textContent = "sub=" + d.subject;
    banner("Switched JWT to " + d.subject, false);
    await refreshAll();
  });

  $("bulkRestockBtn").addEventListener("click", async () => {
    const res = await api("/api/products/bulk-restock", { method: "POST", body: JSON.stringify({ delta: 10 }) });
    banner("Bulk restock -> HTTP " + res.status + " " + JSON.stringify(res.body), res.status >= 400);
    await refreshAll();
  });

  $("bulkDeleteBtn").addEventListener("click", async () => {
    const res = await api("/api/products/bulk-delete-empty", { method: "POST" });
    banner("Bulk delete empty -> HTTP " + res.status + " " + JSON.stringify(res.body), res.status >= 400);
    await refreshAll();
  });

  $("jobForm").addEventListener("submit", async (e) => {
    e.preventDefault();
    lastKey = $("jobKey").value;
    const res = await api("/api/jobs/restock", {
      method: "POST",
      body: JSON.stringify({ sku: $("jobSku").value, delta: Number($("jobDelta").value), idempotencyKey: lastKey })
    });
    const out = $("jobActionOutput");
    out.textContent = JSON.stringify(res, null, 2);
    out.classList.remove("hidden");
    await refreshAll();
  });

  $("replayKeyBtn").addEventListener("click", async () => {
    if (!lastKey) { banner("Enqueue a job first.", true); return; }
    const res = await api("/api/jobs/restock", {
      method: "POST",
      body: JSON.stringify({ sku: $("jobSku").value, delta: Number($("jobDelta").value), idempotencyKey: lastKey })
    });
    const out = $("jobActionOutput");
    out.textContent = JSON.stringify(res, null, 2);
    out.classList.remove("hidden");
    await refreshAll();
  });

  $("processJobsBtn").addEventListener("click", async () => {
    const res = await api("/api/jobs/process-pending", { method: "POST" });
    const out = $("jobActionOutput");
    out.textContent = JSON.stringify(res, null, 2);
    out.classList.remove("hidden");
    await refreshAll();
  });

  $("fanoutBtn").addEventListener("click", async () => {
    const res = await api("/api/jobs/fanout", { method: "POST" });
    const out = $("jobActionOutput");
    out.textContent = JSON.stringify(res, null, 2);
    out.classList.remove("hidden");
    await refreshAll();
  });

  (async function init() {
    $("jobKey").value = "restock-" + Date.now();
    const d = await mint("alice@acme");
    token = d.token;
    $("jwtMeta").textContent = "sub=" + d.subject;
    await refreshAll();
  })();
})();
