(function () {
  "use strict";

  let token = "";
  const $ = (id) => document.getElementById(id);

  function clearChildren(el) { while (el.firstChild) el.removeChild(el.firstChild); }
  function cell(text, cls) { const td = document.createElement("td"); td.textContent = text == null ? "" : String(text); if (cls) td.className = cls; return td; }

  function showBanner(msg, isError) {
    const b = $("banner");
    b.textContent = msg;
    b.className = isError ? "banner banner-err" : "banner banner-ok";
  }

  async function mint(persona) {
    const r = await fetch("/demo/auth/token", {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ persona })
    });
    const d = await r.json();
    return d;
  }

  async function rawApi(path, opts, overrideToken, extraHeaders) {
    const headers = Object.assign({ "Content-Type": "application/json" }, extraHeaders || {});
    const activeToken = overrideToken !== undefined ? overrideToken : token;
    if (activeToken) headers.Authorization = "Bearer " + activeToken;
    const resp = await fetch(path, Object.assign({}, opts, { headers }));
    const text = await resp.text();
    let body = null;
    try { body = text ? JSON.parse(text) : null; } catch { body = text; }
    return {
      status: resp.status,
      correlationId: resp.headers.get("X-Correlation-Id"),
      retryAfter: resp.headers.get("Retry-After"),
      body
    };
  }

  async function loadDashboard() {
    const res = await rawApi("/api/dashboard");
    $("dashboardJson").textContent = JSON.stringify(res, null, 2);
    if (res.status === 200 && res.body) {
      $("kpiAccounts").textContent = res.body.accountCount;
      $("kpiDeals").textContent = res.body.dealCount;
      $("kpiPipeline").textContent = "$" + Number(res.body.pipelineValue).toLocaleString();
      $("kpiCache").textContent = res.body.cacheUsage.entryCount + " items / " + res.body.cacheUsage.serializedBytes + " B";
      $("ctxTenant").textContent = "Tenant: " + res.body.tenant;
      $("ctxStatus").textContent = "Status: " + res.body.status;
      $("ctxStatus").className = res.body.status === "Active" ? "badge badge-ok" : "badge badge-warn";
      $("ctxTier").textContent = "Tier: " + res.body.tier + " (v" + res.body.metadataVersion + ")";
    } else {
      $("ctxStatus").textContent = "Status: HTTP " + res.status;
      $("ctxStatus").className = "badge badge-err";
      showBanner("Dashboard returned HTTP " + res.status + ": " + (res.body && res.body.detail ? res.body.detail : ""), true);
    }
  }

  async function loadAccounts() {
    const includeDel = $("includeDeletedToggle").checked;
    const res = await rawApi("/api/accounts?includeDeleted=" + includeDel);
    const body = $("accountsBody");
    clearChildren(body);
    const dealSel = $("dealAccount");
    clearChildren(dealSel);

    if (res.status !== 200 || !Array.isArray(res.body)) {
      const tr = document.createElement("tr");
      const td = cell("HTTP " + res.status + ": " + (res.body && res.body.detail ? res.body.detail : "denied"));
      td.colSpan = 6;
      tr.appendChild(td);
      body.appendChild(tr);
      return;
    }

    for (const a of res.body) {
      if (!a.isDeleted) {
        const opt = document.createElement("option");
        opt.value = a.id;
        opt.textContent = a.name;
        dealSel.appendChild(opt);
      }
      const tr = document.createElement("tr");
      tr.appendChild(cell(a.name));
      tr.appendChild(cell(a.industry));
      tr.appendChild(cell("$" + Number(a.annualRevenue).toLocaleString()));
      tr.appendChild(cell(a.status));
      tr.appendChild(cell(a.isDeleted ? "Yes" : "No"));

      const act = document.createElement("td");
      const btn = document.createElement("button");
      btn.className = "btn-chip";
      btn.textContent = a.isDeleted ? "Restore" : "Soft Delete";
      btn.addEventListener("click", async () => {
        const r = a.isDeleted
          ? await rawApi("/api/accounts/" + a.id + "/restore", { method: "POST" })
          : await rawApi("/api/accounts/" + a.id, { method: "DELETE" });
        showBanner("HTTP " + r.status + (r.body && r.body.detail ? ": " + r.body.detail : " OK"), r.status >= 400);
        await refreshAll();
      });
      act.appendChild(btn);
      tr.appendChild(act);
      body.appendChild(tr);
    }
  }

  async function loadDeals() {
    const res = await rawApi("/api/deals");
    const body = $("dealsBody");
    clearChildren(body);
    if (res.status !== 200 || !Array.isArray(res.body)) return;
    for (const d of res.body) {
      const tr = document.createElement("tr");
      tr.appendChild(cell(d.title));
      tr.appendChild(cell(d.stage));
      tr.appendChild(cell("$" + Number(d.amount).toLocaleString()));
      tr.appendChild(cell(new Date(d.createdAtUtc).toISOString().slice(0, 10), "mono"));
      body.appendChild(tr);
    }
  }

  async function loadCache() {
    const res = await rawApi("/api/cache/status");
    $("cacheOutput").textContent = JSON.stringify(res, null, 2);
  }

  async function loadTelemetry() {
    const res = await rawApi("/api/telemetry");
    $("telemetryOutput").textContent = JSON.stringify(res, null, 2);
  }

  async function refreshAll() {
    await Promise.all([loadDashboard(), loadAccounts(), loadDeals(), loadCache(), loadTelemetry()]);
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
    $("jwtMeta").textContent = "sub=" + d.subject + "\nrole=" + d.role;
    showBanner("Minted fresh HS256 JWT for " + d.subject + ".", false);
    await refreshAll();
  });

  $("includeDeletedToggle").addEventListener("change", loadAccounts);

  $("accountForm").addEventListener("submit", async (e) => {
    e.preventDefault();
    const res = await rawApi("/api/accounts", {
      method: "POST",
      body: JSON.stringify({
        name: $("accName").value,
        industry: $("accIndustry").value,
        annualRevenue: Number($("accRevenue").value)
      })
    });
    showBanner("POST /api/accounts -> HTTP " + res.status + (res.body && res.body.detail ? ": " + res.body.detail : ""), res.status >= 400);
    if (res.status < 300) { $("accName").value = ""; $("accIndustry").value = ""; }
    await refreshAll();
  });

  $("bulkArchiveBtn").addEventListener("click", async () => {
    const res = await rawApi("/api/accounts/bulk-archive", { method: "POST" });
    showBanner("Bulk archive -> HTTP " + res.status + " " + JSON.stringify(res.body), res.status >= 400);
    await refreshAll();
  });

  $("dealForm").addEventListener("submit", async (e) => {
    e.preventDefault();
    const res = await rawApi("/api/deals", {
      method: "POST",
      body: JSON.stringify({
        accountId: $("dealAccount").value,
        title: $("dealTitle").value,
        amount: Number($("dealAmount").value),
        stage: $("dealStage").value
      })
    });
    showBanner("POST /api/deals -> HTTP " + res.status, res.status >= 400);
    if (res.status < 300) $("dealTitle").value = "";
    await refreshAll();
  });

  $("refreshCacheBtn").addEventListener("click", loadCache);
  $("invalidateCacheBtn").addEventListener("click", async () => {
    const res = await rawApi("/api/cache/invalidate", { method: "POST" });
    showBanner("Cache invalidated (HTTP " + res.status + ").", res.status >= 400);
    await loadCache();
  });
  $("refreshTelemetryBtn").addEventListener("click", loadTelemetry);

  document.querySelectorAll(".lab-btn").forEach((btn) => {
    btn.addEventListener("click", async () => {
      const s = btn.dataset.scenario;
      let res;
      if (s === "spoof-header") {
        const d = await mint("alice@acme");
        res = await rawApi("/api/accounts", {}, d.token, { "X-Tenant-Id": "northstar-io" });
      } else if (s === "malformed-header") {
        const d = await mint("alice@acme");
        res = await rawApi("/api/accounts", {}, d.token, { "X-Tenant-Id": "admin" });
      } else if (s === "missing-tenant") {
        res = await rawApi("/api/accounts", {}, "", {});
      } else if (s === "forged-claim") {
        const d = await mint("forged@northstar");
        res = await rawApi("/api/accounts", {}, d.token, {});
      } else if (s === "expired-jwt") {
        const d = await mint("expired@acme");
        res = await rawApi("/api/accounts", {}, d.token, {});
      } else if (s === "platform-admin") {
        const d = await mint("ops@platform");
        res = await rawApi("/api/accounts", {}, d.token, {});
      } else if (s === "cache-flood") {
        res = await rawApi("/api/cache/flood", { method: "POST" });
      } else if (s === "rate-burst") {
        const results = [];
        for (let i = 0; i < 8; i++) results.push((await rawApi("/api/dashboard")).status);
        res = { scenario: "rate-burst", statuses: results };
      }
      $("labOutput").textContent = JSON.stringify(res, null, 2);
    });
  });

  (async function init() {
    const d = await mint("alice@acme");
    token = d.token;
    $("jwtMeta").textContent = "sub=" + d.subject + "\nrole=" + d.role;
    await refreshAll();
  })();
})();
