(function () {
  "use strict";

  let token = "";
  let activePersona = "control-plane-admin";
  let tenantsCache = [];

  const $ = (id) => document.getElementById(id);

  function showBanner(message, isError) {
    const banner = $("banner");
    banner.textContent = message;
    banner.className = isError ? "banner banner-err" : "banner banner-ok";
  }

  function clearChildren(el) {
    while (el.firstChild) el.removeChild(el.firstChild);
  }

  function makeCell(text, className) {
    const td = document.createElement("td");
    td.textContent = text == null ? "" : String(text);
    if (className) td.className = className;
    return td;
  }

  function makeBadge(text) {
    const span = document.createElement("span");
    const lower = String(text).toLowerCase();
    let cls = "badge badge-neutral";
    if (lower === "active" || lower === "delivered" || lower === "allowed" || lower === "intact") cls = "badge badge-active";
    else if (lower === "readonly" || lower === "retrying" || lower === "pending") cls = "badge badge-readonly";
    else if (lower === "suspended" || lower === "deadletter" || lower === "failed" || lower === "revoked") cls = "badge badge-suspended";
    else if (lower === "archived") cls = "badge badge-archived";
    span.className = cls;
    span.textContent = text;
    return span;
  }

  async function api(path, options) {
    const headers = Object.assign({ "Content-Type": "application/json" }, (options && options.headers) || {});
    if (token) headers.Authorization = "Bearer " + token;
    const resp = await fetch(path, Object.assign({}, options, { headers }));
    const text = await resp.text();
    let data = null;
    try { data = text ? JSON.parse(text) : null; } catch { data = text; }
    if (!resp.ok) {
      const detail = (data && (data.detail || data.title)) ? (data.title + ": " + (data.detail || "")) : ("HTTP " + resp.status);
      const err = new Error(detail);
      err.status = resp.status;
      throw err;
    }
    return data;
  }

  async function mintToken(persona) {
    const res = await fetch("/demo/auth/token", {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ persona })
    });
    const data = await res.json();
    token = data.token;
    activePersona = data.role;
    $("personaStatus").textContent = "Role: " + data.role + " | Sub: " + data.subject;
  }

  async function loadControls() {
    try {
      const c = await api("/platform/controls");
      $("toggleAuditOutage").checked = !!c.simulateAuditOutage;
      $("toggleDisableWebhook").checked = !!c.disableWebhookDelivery;
    } catch (e) {
      showBanner(e.message, true);
    }
  }

  async function loadTenants() {
    const body = $("tenantsBody");
    clearChildren(body);
    try {
      tenantsCache = await api("/platform/tenants");
      const sel = $("bypassTenant");
      clearChildren(sel);

      for (const t of tenantsCache) {
        const opt = document.createElement("option");
        opt.value = t.tenantId;
        opt.textContent = t.slug + " (" + t.status + ")";
        sel.appendChild(opt);

        const tr = document.createElement("tr");
        const nameTd = document.createElement("td");
        const strong = document.createElement("strong");
        strong.textContent = t.displayName;
        const sub = document.createElement("div");
        sub.className = "muted small mono";
        sub.textContent = t.slug;
        nameTd.appendChild(strong);
        nameTd.appendChild(sub);
        tr.appendChild(nameTd);

        const statusTd = document.createElement("td");
        statusTd.appendChild(makeBadge(t.status));
        tr.appendChild(statusTd);

        tr.appendChild(makeCell(t.tier + " / " + t.isolationMode));
        tr.appendChild(makeCell("v" + t.metadataVersion, "mono"));

        // Backend-driven allowedNextTransitions (ZERO state-machine duplication in JS).
        const actTd = document.createElement("td");
        if (!t.allowedNextTransitions || t.allowedNextTransitions.length === 0) {
          const none = document.createElement("span");
          none.className = "muted small";
          none.textContent = "Terminal state";
          actTd.appendChild(none);
        } else {
          for (const nextStatus of t.allowedNextTransitions) {
            const btn = document.createElement("button");
            btn.className = "btn-chip";
            btn.textContent = "-> " + nextStatus;
            btn.addEventListener("click", async () => {
              try {
                await api("/platform/tenants/" + t.tenantId + "/status", {
                  method: "POST",
                  body: JSON.stringify({
                    targetStatus: nextStatus,
                    expectedVersion: t.metadataVersion,
                    reason: "Operator transition via Portal"
                  })
                });
                showBanner("Transitioned " + t.slug + " to " + nextStatus + ".", false);
                await refreshAll();
              } catch (err) {
                showBanner(err.message, true);
              }
            });
            actTd.appendChild(btn);
          }
        }
        tr.appendChild(actTd);
        body.appendChild(tr);
      }
    } catch (e) {
      const tr = document.createElement("tr");
      const td = makeCell("Denied: " + e.message);
      td.colSpan = 5;
      tr.appendChild(td);
      body.appendChild(tr);
      showBanner(e.message, true);
    }
  }

  async function loadAudit() {
    const body = $("auditBody");
    clearChildren(body);
    try {
      const items = await api("/platform/audit");
      for (const a of items) {
        const tr = document.createElement("tr");
        tr.appendChild(makeCell("#" + a.sequenceNumber, "mono"));
        tr.appendChild(makeCell(a.eventType, "mono"));
        tr.appendChild(makeCell(a.actorId));
        const outTd = document.createElement("td");
        outTd.appendChild(makeBadge(a.outcome));
        tr.appendChild(outTd);
        tr.appendChild(makeCell(a.reason));
        tr.appendChild(makeCell((a.eventHash || "").slice(0, 14) + "...", "mono"));
        body.appendChild(tr);
      }
    } catch (e) {
      const tr = document.createElement("tr");
      const td = makeCell("Denied: " + e.message);
      td.colSpan = 6;
      tr.appendChild(td);
      body.appendChild(tr);
    }
  }

  async function loadOutbox() {
    const body = $("outboxBody");
    clearChildren(body);
    try {
      const items = await api("/platform/outbox");
      for (const o of items) {
        const tr = document.createElement("tr");
        tr.appendChild(makeCell(o.eventType + " (v" + o.metadataVersion + ")", "mono"));
        tr.appendChild(makeCell(o.targetUrl, "mono small"));
        const stTd = document.createElement("td");
        stTd.appendChild(makeBadge(o.status));
        tr.appendChild(stTd);
        tr.appendChild(makeCell(o.attemptCount + " / " + o.maxAttempts));
        tr.appendChild(makeCell(o.lastError || "-"));
        body.appendChild(tr);
      }
    } catch (e) {
      const tr = document.createElement("tr");
      const td = makeCell("Denied: " + e.message);
      td.colSpan = 5;
      tr.appendChild(td);
      body.appendChild(tr);
    }
  }

  async function loadBypass() {
    const body = $("bypassBody");
    clearChildren(body);
    try {
      const items = await api("/platform/bypass");
      for (const g of items) {
        const tr = document.createElement("tr");
        tr.appendChild(makeCell(g.grantId.slice(0, 8) + "...", "mono"));
        tr.appendChild(makeCell(g.actorId));
        tr.appendChild(makeCell(g.reason));
        tr.appendChild(makeCell(new Date(g.expiresAtUtc).toISOString(), "mono small"));
        tr.appendChild(makeCell(g.useCount));

        const actTd = document.createElement("td");
        if (g.revokedAtUtc) {
          actTd.appendChild(makeBadge("Revoked"));
        } else {
          const targets = JSON.parse(g.targetTenantIdsJson || "[]");
          const useBtn = document.createElement("button");
          useBtn.className = "btn-chip";
          useBtn.textContent = "Record Use";
          useBtn.addEventListener("click", async () => {
            try {
              await api("/platform/bypass/" + g.grantId + "/use", {
                method: "POST",
                body: JSON.stringify({ targetTenantId: targets[0], operation: "support.inspect" })
              });
              showBanner("Recorded audited break-glass use.", false);
              await refreshAll();
            } catch (err) {
              showBanner(err.message, true);
            }
          });
          const revBtn = document.createElement("button");
          revBtn.className = "btn-chip";
          revBtn.textContent = "Revoke";
          revBtn.addEventListener("click", async () => {
            try {
              await api("/platform/bypass/" + g.grantId, { method: "DELETE" });
              showBanner("Revoked bypass grant.", false);
              await refreshAll();
            } catch (err) {
              showBanner(err.message, true);
            }
          });
          actTd.appendChild(useBtn);
          actTd.appendChild(revBtn);
        }
        tr.appendChild(actTd);
        body.appendChild(tr);
      }
    } catch (e) {
      const tr = document.createElement("tr");
      const td = makeCell("Denied: " + e.message);
      td.colSpan = 6;
      tr.appendChild(td);
      body.appendChild(tr);
    }
  }

  async function refreshAll() {
    await Promise.all([loadControls(), loadTenants(), loadAudit(), loadOutbox(), loadBypass()]);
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

  $("switchPersonaBtn").addEventListener("click", async () => {
    await mintToken($("personaSelect").value);
    showBanner("Switched active JWT to role '" + activePersona + "'. Backend enforces RBAC.", false);
    await refreshAll();
  });

  $("refreshBtn").addEventListener("click", refreshAll);

  $("toggleAuditOutage").addEventListener("change", async (e) => {
    try {
      await api("/platform/controls", { method: "POST", body: JSON.stringify({ simulateAuditOutage: e.target.checked }) });
      showBanner("SimulateAuditOutage = " + e.target.checked, false);
    } catch (err) {
      showBanner(err.message, true);
    }
  });

  $("toggleDisableWebhook").addEventListener("change", async (e) => {
    try {
      await api("/platform/controls", { method: "POST", body: JSON.stringify({ disableWebhookDelivery: e.target.checked }) });
      showBanner("DisableWebhookDelivery = " + e.target.checked, false);
    } catch (err) {
      showBanner(err.message, true);
    }
  });

  $("provisionForm").addEventListener("submit", async (e) => {
    e.preventDefault();
    try {
      await api("/platform/tenants", {
        method: "POST",
        body: JSON.stringify({
          slug: $("provSlug").value,
          displayName: $("provName").value,
          tier: $("provTier").value,
          isolationMode: $("provIsolation").value,
          idempotencyKey: "ui-" + Date.now()
        })
      });
      $("provSlug").value = "";
      $("provName").value = "";
      showBanner("Tenant provisioned and audit-chained.", false);
      await refreshAll();
    } catch (err) {
      showBanner(err.message, true);
    }
  });

  $("verifyChainBtn").addEventListener("click", async () => {
    try {
      const res = await api("/platform/audit/verify");
      const box = $("verifyResult");
      box.textContent = JSON.stringify(res, null, 2);
      box.classList.remove("hidden");
      const badge = $("chainBadge");
      badge.className = res.isValid ? "badge badge-active" : "badge badge-suspended";
      badge.textContent = res.isValid ? "Chain: INTACT (#" + res.latestSequenceNumber + ")" : "Chain: BROKEN (" + res.failureType + ")";
    } catch (err) {
      showBanner(err.message, true);
    }
  });

  $("processOutboxBtn").addEventListener("click", async () => {
    try {
      const res = await api("/platform/outbox/process-now", { method: "POST" });
      showBanner("Processed " + res.processed + " outbox message(s).", false);
      await refreshAll();
    } catch (err) {
      showBanner(err.message, true);
    }
  });

  $("bypassForm").addEventListener("submit", async (e) => {
    e.preventDefault();
    try {
      await api("/platform/bypass", {
        method: "POST",
        body: JSON.stringify({
          targetTenantIds: [$("bypassTenant").value],
          reason: $("bypassReason").value,
          durationMinutes: parseInt($("bypassMinutes").value, 10)
        })
      });
      $("bypassReason").value = "";
      showBanner("Break-glass grant issued with durable audit record.", false);
      await refreshAll();
    } catch (err) {
      showBanner(err.message, true);
    }
  });

  (async function init() {
    await mintToken("control-plane-admin");
    await refreshAll();
  })();
})();
