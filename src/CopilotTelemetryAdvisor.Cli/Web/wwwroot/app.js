(function () {
  "use strict";

  const PALETTE = ["#2563eb", "#0891b2", "#7c3aed", "#d97706", "#059669", "#dc2626", "#4f46e5", "#0d9488", "#ea580c", "#64748b"];

  const state = {
    activeView: "overview",
    charts: {},
    anomalyRule: "",
    ruleStatus: "",
    ruleFile: "",
    ruleExpandedIds: new Set(),
    latestAdviceForRules: null,
    traceSessionFilter: "",
    currentTrace: null,
    selectedSpanId: null,
    currentReport: null,
    showRawMd: false,
    metaDateRange: { from: "", to: "" },
    reqSeq: { overview: 0, anomalies: 0, rules: 0, traces: 0, traceDetail: 0, search: 0, report: 0 }
  };

  // ---------- Safe DOM Helpers (strictly textContent; NO raw HTML interpolation) ----------

  function el(tag, className, text) {
    const node = document.createElement(tag);
    if (className) node.className = className;
    if (text !== undefined && text !== null) node.textContent = String(text);
    return node;
  }

  function clear(node) {
    while (node.firstChild) node.removeChild(node.firstChild);
  }

  function fmtNum(n) {
    return Number(n || 0).toLocaleString("en-US");
  }

  function fmtCompact(n) {
    const v = Number(n || 0);
    if (v >= 1_000_000_000) return `${(v / 1_000_000_000).toFixed(2)}B`;
    if (v >= 1_000_000) return `${(v / 1_000_000).toFixed(2)}M`;
    if (v >= 10_000) return `${(v / 1_000).toFixed(1)}K`;
    return fmtNum(v);
  }

  function fmtBytes(b) {
    const v = Number(b || 0);
    if (v < 1024) return `${v} B`;
    if (v < 1024 * 1024) return `${(v / 1024).toFixed(1)} KB`;
    return `${(v / (1024 * 1024)).toFixed(2)} MB`;
  }

  function lookupModelTokens(map, modelName) {
    if (!map) return 0;
    if (Object.prototype.hasOwnProperty.call(map, modelName)) return Number(map[modelName] || 0);
    const target = String(modelName || "").toLowerCase();
    for (const [k, v] of Object.entries(map)) {
      if (k.toLowerCase() === target) return Number(v || 0);
    }
    return 0;
  }

  function setChartEmpty(canvasId, isEmpty, message) {
    const canvas = document.getElementById(canvasId);
    if (!canvas || !canvas.parentElement) return;
    const box = canvas.parentElement;
    let emptyEl = box.querySelector(".chart-empty");
    if (isEmpty) {
      if (!emptyEl) {
        emptyEl = el("div", "chart-empty", message);
        box.appendChild(emptyEl);
      } else {
        emptyEl.textContent = message;
      }
      canvas.classList.add("hidden");
    } else {
      if (emptyEl) emptyEl.remove();
      canvas.classList.remove("hidden");
    }
  }

  function showError(msg) {
    const b = document.getElementById("globalBanner");
    if (!msg) {
      b.classList.add("hidden");
      b.textContent = "";
      return;
    }
    b.textContent = msg;
    b.classList.remove("hidden");
  }

  async function apiGet(path) {
    const res = await fetch(path, { headers: { Accept: "application/json" } });
    if (!res.ok) {
      let detail = `HTTP ${res.status}`;
      try {
        const body = await res.json();
        if (body && body.error) detail = body.error;
      } catch (_) {}
      throw new Error(detail);
    }
    return res.json();
  }

  // Defense-in-depth client sanitizer for server-rendered SafeMarkdownRenderer HTML.
  // Rebuilds DOM nodes via an explicit tag/attribute allowlist so no script/event handler can ever execute.
  const ALLOWED_MD_TAGS = new Set([
    "H1", "H2", "H3", "H4", "H5", "H6", "P", "BR", "HR",
    "UL", "OL", "LI", "BLOCKQUOTE", "PRE", "CODE", "SPAN",
    "STRONG", "EM", "DEL", "A", "DIV", "TABLE", "THEAD", "TBODY", "TR", "TH", "TD"
  ]);

  function renderSanitizedMarkdownHtml(container, htmlText) {
    clear(container);
    if (!htmlText) return;
    const doc = new DOMParser().parseFromString(htmlText, "text/html");
    const frag = document.createDocumentFragment();
    for (const child of Array.from(doc.body.childNodes)) {
      const cloned = sanitizeNode(child);
      if (cloned) frag.appendChild(cloned);
    }
    container.appendChild(frag);
  }

  function sanitizeNode(node) {
    if (node.nodeType === Node.TEXT_NODE) {
      return document.createTextNode(node.textContent || "");
    }
    if (node.nodeType !== Node.ELEMENT_NODE) {
      return null;
    }
    const tag = node.tagName.toUpperCase();
    if (!ALLOWED_MD_TAGS.has(tag)) {
      return document.createTextNode(node.textContent || "");
    }

    const clean = document.createElement(tag.toLowerCase());
    if (node.className && typeof node.className === "string") {
      const safeClasses = node.className.split(/\s+/).filter(c => /^[a-z0-9_-]+$/i.test(c));
      if (safeClasses.length) clean.className = safeClasses.join(" ");
    }
    if (tag === "A") {
      const href = (node.getAttribute("href") || "").trim();
      if (/^https?:\/\//i.test(href)) {
        clean.setAttribute("href", href);
        clean.setAttribute("target", "_blank");
        clean.setAttribute("rel", "noopener noreferrer");
      }
    }
    if ((tag === "TH" || tag === "TD") && node.style && node.style.textAlign) {
      const align = node.style.textAlign;
      if (align === "left" || align === "right" || align === "center") {
        clean.style.textAlign = align;
      }
    }
    for (const child of Array.from(node.childNodes)) {
      const cloned = sanitizeNode(child);
      if (cloned) clean.appendChild(cloned);
    }
    return clean;
  }

  function buildFilterQueryParams() {
    const params = new URLSearchParams();
    const preset = document.getElementById("ovPreset").value;
    if (preset === "7" || preset === "30") {
      params.set("days", preset);
    } else if (preset === "custom") {
      const f = document.getElementById("ovFrom").value;
      const t = document.getElementById("ovTo").value;
      if (f) params.set("from", f);
      if (t) params.set("to", t);
    }
    const model = document.getElementById("ovModel").value;
    const client = document.getElementById("ovClient").value;
    const repo = document.getElementById("ovRepo").value;
    if (model) params.set("model", model);
    if (client) params.set("client", client);
    if (repo) params.set("repo", repo);
    return params;
  }

  function describeActiveFilters() {
    const tags = [];
    const preset = document.getElementById("ovPreset").value;
    if (preset === "7") tags.push("期間: 直近7日");
    else if (preset === "30") tags.push("期間: 直近30日");
    else if (preset === "custom") {
      const f = document.getElementById("ovFrom").value || "...";
      const t = document.getElementById("ovTo").value || "...";
      tags.push(`期間: ${f}〜${t}`);
    }
    const model = document.getElementById("ovModel").value;
    const client = document.getElementById("ovClient").value;
    const repo = document.getElementById("ovRepo").value;
    if (model) tags.push(`モデル: ${model}`);
    if (client) tags.push(`クライアント: ${client}`);
    if (repo) tags.push(`リポジトリ: ${repo}`);
    return tags;
  }

  function resetGlobalFilters() {
    document.getElementById("ovPreset").value = "all";
    document.getElementById("ovFrom").value = "";
    document.getElementById("ovTo").value = "";
    document.getElementById("ovCustomFromWrap").classList.add("hidden");
    document.getElementById("ovCustomToWrap").classList.add("hidden");
    document.getElementById("ovModel").value = "";
    document.getElementById("ovClient").value = "";
    document.getElementById("ovRepo").value = "";
  }

  // ---------- View Navigation ----------

  function switchView(viewName, opts) {
    const skipAutoLoad = opts && opts.skipAutoLoad;
    state.activeView = viewName;
    document.querySelectorAll(".nav-btn").forEach(btn => {
      btn.classList.toggle("active", btn.dataset.view === viewName);
    });
    document.querySelectorAll(".view").forEach(v => {
      v.classList.toggle("active", v.id === `view-${viewName}`);
    });

    if (skipAutoLoad) return;

    if (viewName === "overview") loadOverview();
    else if (viewName === "anomalies") loadAnomalies();
    else if (viewName === "trace") loadTraceListIfNeeded();
    else if (viewName === "search") loadReportsList();
    else if (viewName === "rules") loadRuleAttribution();
  }

  function destroyChart(id) {
    if (state.charts[id]) {
      state.charts[id].destroy();
      delete state.charts[id];
    }
  }

  // ---------- Metadata ----------

  async function loadMetadata() {
    try {
      const meta = await apiGet("/api/meta");
      const s = meta.stats;
      document.getElementById("metaSessions").textContent = `セッション: ${fmtNum(s.totalSessions)}`;
      document.getElementById("metaSpans").textContent = `スパン: ${fmtNum(s.totalSpans)} (chat: ${fmtNum(s.totalChatSpans)})`;
      document.getElementById("metaCache").textContent = `全体キャッシュ率: ${s.weightedCacheHitRatePct.toFixed(2)}%`;
      const earliest = s.earliestSpanUtc ? s.earliestSpanUtc.slice(0, 10) : "";
      const latest = s.latestSpanUtc ? s.latestSpanUtc.slice(0, 10) : "";
      state.metaDateRange = { from: earliest, to: latest };
      document.getElementById("metaRange").textContent = earliest ? `${earliest} .. ${latest}` : "データなし";

      const repoEl = document.getElementById("metaRuleRepo");
      if (repoEl) {
        if (meta.hasRuleAttributionRepo && meta.ruleAttributionRepoLabel) {
          repoEl.textContent = `指示書対象: ${meta.ruleAttributionRepoLabel}`;
          repoEl.classList.remove("hidden");
        } else {
          repoEl.classList.add("hidden");
        }
      }

      populateSelect("ovModel", meta.availableModels, "すべて");
      populateSelect("ovClient", meta.availableClients, "すべて");
      populateSelect("ovRepo", meta.availableRepositories,
        meta.availableRepositories.length > 0 ? "すべて" : "すべて（属性未記録）");
    } catch (err) {
      showError(`メタデータ取得エラー: ${err.message}`);
    }
  }

  function populateSelect(id, items, defaultLabel) {
    const sel = document.getElementById(id);
    const current = sel.value;
    clear(sel);
    const defOpt = el("option", "", defaultLabel);
    defOpt.value = "";
    sel.appendChild(defOpt);
    for (const item of items || []) {
      const opt = el("option", "", item);
      opt.value = item;
      sel.appendChild(opt);
    }
    if (current && (items || []).includes(current)) sel.value = current;
  }

  // ---------- 1. OVERVIEW ----------

  async function loadOverview() {
    showError("");
    const seq = ++state.reqSeq.overview;
    try {
      const params = buildFilterQueryParams();
      const data = await apiGet(`/api/overview?${params.toString()}`);
      if (seq !== state.reqSeq.overview) return;
      renderOverview(data);
    } catch (err) {
      if (seq !== state.reqSeq.overview) return;
      showError(`Overview 取得エラー: ${err.message}`);
    }
  }

  function renderOverview(data) {
    const o = data.overall;
    const grid = document.getElementById("ovKpiGrid");
    clear(grid);

    const cacheTone = o.weightedCacheHitRatePct >= 60 ? "good" : o.weightedCacheHitRatePct >= 40 ? "warn" : "bad";
    const errTone = data.toolErrorRatePct >= 20 ? "bad" : data.toolErrorRatePct >= 10 ? "warn" : "good";

    const kpis = [
      { label: "総 LLM 呼び出し (chat)", value: fmtNum(o.totalChatTurns), sub: `対象セッション: ${fmtNum(o.totalSessions)} 件` },
      { label: "総入力トークン", value: fmtCompact(o.totalInputTokens), sub: `${fmtNum(o.totalInputTokens)} tokens` },
      { label: "総出力トークン", value: fmtCompact(o.totalOutputTokens), sub: `${fmtNum(o.totalOutputTokens)} tokens` },
      { label: "加重キャッシュヒット率", value: `${o.weightedCacheHitRatePct.toFixed(2)}%`, sub: `読込 ${fmtCompact(o.totalCacheReadInputTokens)} / 入力 ${fmtCompact(o.totalInputTokens)}`, tone: cacheTone },
      { label: "ツールエラー率", value: `${data.toolErrorRatePct.toFixed(2)}%`, sub: `ツール ${fmtNum(o.totalToolErrors)}/${fmtNum(o.totalToolCalls)} | chatエラー ${fmtNum(data.chatErrorCount)}`, tone: errTone },
      { label: "平均応答レイテンシ", value: `${Math.round(o.avgChatLatencyMs)} ms`, sub: `非効率検知: ${fmtNum(data.flaggedSessions)}/${fmtNum(data.analyzedSessions)} (${data.flaggedSessionRatioPct.toFixed(1)}%)` }
    ];

    for (const k of kpis) {
      const card = el("div", k.tone ? `kpi-card ${k.tone}` : "kpi-card");
      card.appendChild(el("div", "kpi-label", k.label));
      card.appendChild(el("div", "kpi-value", k.value));
      card.appendChild(el("div", "kpi-sub", k.sub));
      grid.appendChild(card);
    }

    renderOverviewCharts(data);
    renderOverviewTables(data);
    renderOverviewAnomalyCards(data);
  }

  function renderOverviewCharts(d) {
    // 1. Daily trend (top 6 models + Other models bucket + weighted cache line)
    destroyChart("ovDaily");
    const hasDaily = Boolean(d.daily && d.daily.length > 0 && typeof Chart !== "undefined");
    setChartEmpty("ovDailyChart", !hasDaily, "対象条件の chat スパンデータがありません。");
    if (hasDaily) {
      const dailyCanvas = document.getElementById("ovDailyChart");
      const labels = d.daily.map(x => x.dateUtc);
      const topModels = (d.models || []).slice(0, 6).map(m => m.model);
      const datasets = topModels.map((mName, idx) => ({
        type: "bar",
        label: mName,
        data: d.daily.map(day => lookupModelTokens(day.modelInputTokens, mName)),
        backgroundColor: PALETTE[idx % PALETTE.length],
        stack: "tok",
        maxBarThickness: 56,
        yAxisID: "y"
      }));
      const trackedLower = new Set(topModels.map(n => n.toLowerCase()));
      const otherData = d.daily.map(day => {
        let sum = 0;
        if (day.modelInputTokens) {
          for (const [k, v] of Object.entries(day.modelInputTokens)) {
            if (!trackedLower.has(k.toLowerCase())) sum += Number(v || 0);
          }
        }
        return sum;
      });
      if (otherData.some(v => v > 0)) {
        datasets.push({
          type: "bar",
          label: "その他モデル",
          data: otherData,
          backgroundColor: "#94a3b8",
          stack: "tok",
          maxBarThickness: 56,
          yAxisID: "y"
        });
      }
      datasets.push({
        type: "line",
        label: "加重キャッシュ率 (%)",
        data: d.daily.map(day => day.weightedCacheHitRatePct),
        borderColor: "#059669",
        backgroundColor: "#059669",
        borderWidth: 2.5,
        tension: 0.25,
        pointRadius: 5,
        yAxisID: "y1"
      });
      state.charts.ovDaily = new Chart(dailyCanvas, {
        data: { labels, datasets },
        options: {
          responsive: true,
          maintainAspectRatio: false,
          interaction: { mode: "index", intersect: false },
          plugins: { legend: { position: "bottom", labels: { boxWidth: 11, font: { size: 11 } } } },
          scales: {
            x: { stacked: true },
            y: { stacked: true, position: "left", title: { display: true, text: "入力トークン" } },
            y1: { position: "right", min: 0, max: 100, grid: { drawOnChartArea: false }, title: { display: true, text: "キャッシュ率(%)" } }
          }
        }
      });
    }

    // 2. Model share doughnut
    destroyChart("ovShare");
    const hasModels = Boolean(d.models && d.models.length > 0 && typeof Chart !== "undefined");
    setChartEmpty("ovModelShareChart", !hasModels, "モデル別データがありません。");
    if (hasModels) {
      const shareCanvas = document.getElementById("ovModelShareChart");
      state.charts.ovShare = new Chart(shareCanvas, {
        type: "doughnut",
        data: {
          labels: d.models.map(m => m.model),
          datasets: [{
            data: d.models.map(m => m.inputTokens),
            backgroundColor: d.models.map((_, i) => PALETTE[i % PALETTE.length]),
            borderColor: "#ffffff",
            borderWidth: 2
          }]
        },
        options: {
          responsive: true,
          maintainAspectRatio: false,
          plugins: { legend: { position: "right", labels: { boxWidth: 11, font: { size: 11 } } } }
        }
      });
    }

    // 3. Model cache hit rate
    destroyChart("ovCache");
    setChartEmpty("ovCacheChart", !hasModels, "キャッシュ率データがありません。");
    if (hasModels) {
      const cacheCanvas = document.getElementById("ovCacheChart");
      state.charts.ovCache = new Chart(cacheCanvas, {
        type: "bar",
        data: {
          labels: d.models.map(m => m.model),
          datasets: [{
            label: "加重キャッシュ率 (%)",
            data: d.models.map(m => m.weightedCacheHitRatePct),
            backgroundColor: d.models.map(m => m.weightedCacheHitRatePct >= 60 ? "#059669" : m.weightedCacheHitRatePct >= 40 ? "#d97706" : "#dc2626"),
            borderRadius: 5,
            maxBarThickness: 32
          }]
        },
        options: {
          indexAxis: "y",
          responsive: true,
          maintainAspectRatio: false,
          plugins: { legend: { display: false } },
          scales: { x: { min: 0, max: 100 } }
        }
      });
    }

    // 4. Tools chart + category pills
    const catWrap = document.getElementById("ovToolCatSummary");
    clear(catWrap);
    for (const c of d.toolCategories || []) {
      const cls = c.category === "MCP" ? "badge-mcp" : c.category === "Skill" ? "badge-skill" : "badge-builtin";
      catWrap.appendChild(el("span", `badge ${cls}`, `${c.category}: ${fmtNum(c.totalCalls)}回 (Err ${c.errorCount}, ${c.errorRatePct.toFixed(1)}%)`));
    }

    destroyChart("ovTool");
    const hasTools = Boolean(d.tools && d.tools.length > 0 && typeof Chart !== "undefined");
    setChartEmpty("ovToolChart", !hasTools, "対象条件のツール呼び出しがありません。");
    if (hasTools) {
      const toolCanvas = document.getElementById("ovToolChart");
      const top = d.tools.slice(0, 10);
      state.charts.ovTool = new Chart(toolCanvas, {
        type: "bar",
        data: {
          labels: top.map(t => `[${t.category}] ${t.toolName}`),
          datasets: [
            { label: "成功", data: top.map(t => Math.max(0, t.totalCalls - t.errorCount)), backgroundColor: "#2563eb", stack: "t", maxBarThickness: 28 },
            { label: "エラー", data: top.map(t => t.errorCount), backgroundColor: "#dc2626", stack: "t", maxBarThickness: 28 }
          ]
        },
        options: {
          indexAxis: "y",
          responsive: true,
          maintainAspectRatio: false,
          plugins: { legend: { position: "bottom" } },
          scales: { x: { stacked: true, ticks: { precision: 0 } }, y: { stacked: true } }
        }
      });
    }
  }

  function renderOverviewTables(d) {
    const mb = document.getElementById("ovModelTableBody");
    clear(mb);
    if (!d.models || d.models.length === 0) {
      const tr = el("tr");
      const td = el("td", "muted", "データがありません");
      td.colSpan = 7;
      tr.appendChild(td);
      mb.appendChild(tr);
    } else {
      for (const m of d.models) {
        const tr = el("tr");
        const tdM = el("td");
        tdM.appendChild(el("code", "", m.model));
        tr.appendChild(tdM);
        const tdT = el("td");
        const tierCls = m.tier === "high" ? "badge-high" : m.tier === "light" ? "badge-light" : "badge-std";
        tdT.appendChild(el("span", `badge ${tierCls}`, m.tier));
        tr.appendChild(tdT);
        tr.appendChild(el("td", "num", fmtNum(m.chatTurns)));
        tr.appendChild(el("td", "num", fmtNum(m.inputTokens)));
        tr.appendChild(el("td", "num", fmtNum(m.outputTokens)));
        tr.appendChild(el("td", "num", `${m.weightedCacheHitRatePct.toFixed(2)}%`));
        tr.appendChild(el("td", "num", fmtNum(m.p95LatencyMs)));
        mb.appendChild(tr);
      }
    }

    const tb = document.getElementById("ovToolTableBody");
    clear(tb);
    if (!d.tools || d.tools.length === 0) {
      const tr = el("tr");
      const td = el("td", "muted", "ツール呼び出しがありません");
      td.colSpan = 6;
      tr.appendChild(td);
      tb.appendChild(tr);
    } else {
      for (const t of d.tools) {
        const tr = el("tr");
        const tdN = el("td");
        tdN.appendChild(el("code", "", t.toolName));
        tr.appendChild(tdN);
        const tdC = el("td");
        const cCls = t.category === "MCP" ? "badge-mcp" : t.category === "Skill" ? "badge-skill" : "badge-builtin";
        tdC.appendChild(el("span", `badge ${cCls}`, t.category));
        tr.appendChild(tdC);
        tr.appendChild(el("td", "num", fmtNum(t.totalCalls)));
        tr.appendChild(el("td", "num", fmtNum(t.errorCount)));
        tr.appendChild(el("td", "num", `${t.errorRatePct.toFixed(1)}%`));
        tr.appendChild(el("td", "num", fmtNum(Math.round(t.avgDurationMs))));
        tb.appendChild(tr);
      }
    }
  }

  function renderOverviewAnomalyCards(d) {
    const wrap = document.getElementById("ovAnomalyCards");
    clear(wrap);
    for (const p of d.anomalyPatterns || []) {
      const btn = el("button", "pattern-card");
      btn.type = "button";
      btn.appendChild(el("div", "pattern-id", p.ruleId));
      btn.appendChild(el("div", "pattern-title", p.category));
      btn.appendChild(el("div", "pattern-stat", `${fmtNum(p.sessionCount)} 件 (${p.sessionRatioPct.toFixed(1)}%)`));
      btn.addEventListener("click", () => {
        state.anomalyRule = p.ruleId;
        switchView("anomalies");
      });
      wrap.appendChild(btn);
    }
  }

  // ---------- 2. ANOMALIES ----------

  async function loadAnomalies() {
    showError("");
    const seq = ++state.reqSeq.anomalies;
    renderAnomaliesActiveFilters();
    try {
      const params = buildFilterQueryParams();
      if (state.anomalyRule) params.set("rule", state.anomalyRule);
      params.set("sort", document.getElementById("anSort").value);
      params.set("dir", document.getElementById("anDir").value);

      const data = await apiGet(`/api/anomalies?${params.toString()}`);
      if (seq !== state.reqSeq.anomalies) return;
      renderAnomalies(data);
    } catch (err) {
      if (seq !== state.reqSeq.anomalies) return;
      showError(`Anomalies 取得エラー: ${err.message}`);
    }
  }

  function renderAnomaliesActiveFilters() {
    const wrap = document.getElementById("anActiveFilters");
    if (!wrap) return;
    clear(wrap);
    const tags = describeActiveFilters();
    if (tags.length === 0) return;

    for (const tag of tags) {
      wrap.appendChild(el("span", "badge badge-std", tag));
    }
    const resetBtn = el("button", "btn btn-sm", "フィルタ解除");
    resetBtn.type = "button";
    resetBtn.addEventListener("click", () => {
      resetGlobalFilters();
      loadAnomalies();
    });
    wrap.appendChild(resetBtn);
  }

  function renderAnomalies(data) {
    const chips = document.getElementById("anRuleChips");
    clear(chips);

    const allBtn = el("button", state.anomalyRule === "" ? "chip active" : "chip", `すべて (${fmtNum(data.flaggedSessions)})`);
    allBtn.type = "button";
    allBtn.addEventListener("click", () => { state.anomalyRule = ""; loadAnomalies(); });
    chips.appendChild(allBtn);

    for (const p of data.anomalyPatterns || []) {
      const active = state.anomalyRule === p.ruleId;
      const btn = el("button", active ? "chip active" : "chip", `${p.category} (${fmtNum(p.sessionCount)})`);
      btn.type = "button";
      btn.addEventListener("click", () => { state.anomalyRule = p.ruleId; loadAnomalies(); });
      chips.appendChild(btn);
    }

    document.getElementById("anSummaryText").textContent =
      `分析対象 ${fmtNum(data.analyzedSessions)} セッション中、検知 ${fmtNum(data.flaggedSessions)} 件（表示 ${fmtNum(data.sessions.length)} 件）`;

    const tbody = document.getElementById("anTableBody");
    clear(tbody);
    if (!data.sessions || data.sessions.length === 0) {
      const tr = el("tr");
      const td = el("td", "muted", "該当する非効率セッションはありません。");
      td.colSpan = 10;
      tr.appendChild(td);
      tbody.appendChild(tr);
      return;
    }

    for (const s of data.sessions) {
      const tr = el("tr");
      const tdScore = el("td", "num");
      const sCls = s.inefficiencyScore >= 60 ? "badge-err" : s.inefficiencyScore >= 35 ? "badge-warn" : "badge-std";
      tdScore.appendChild(el("span", `badge ${sCls}`, String(s.inefficiencyScore)));
      tr.appendChild(tdScore);

      const tdSid = el("td");
      tdSid.appendChild(el("code", "", s.sessionId));
      tr.appendChild(tdSid);

      const tdRules = el("td");
      const tags = el("div", "rule-tags");
      for (const r of s.triggeredRules || []) {
        const badge = el("span", "badge badge-warn", r.category);
        badge.title = `${r.ruleId} (+${r.score}): ${r.reason}`;
        tags.appendChild(badge);
      }
      tdRules.appendChild(tags);
      tr.appendChild(tdRules);

      const tdMod = el("td");
      tdMod.appendChild(el("code", "", s.primaryModel));
      tr.appendChild(tdMod);

      tr.appendChild(el("td", "num", fmtNum(s.chatTurns)));
      tr.appendChild(el("td", "num", `${fmtNum(s.toolCallCount)} (${fmtNum(s.toolErrorCount)})`));
      tr.appendChild(el("td", "num", fmtNum(s.totalInputTokens)));
      tr.appendChild(el("td", "num", `${s.weightedCacheHitRatePct.toFixed(1)}%`));
      tr.appendChild(el("td", "muted", (s.startedAtUtc || "").replace("T", " ").slice(0, 19)));

      const tdAct = el("td");
      const openBtn = el("button", "btn btn-sm", "詳細");
      openBtn.type = "button";
      openBtn.addEventListener("click", ev => {
        ev.stopPropagation();
        openTraceFromAnomaly(s);
      });
      tdAct.appendChild(openBtn);
      tr.appendChild(tdAct);

      tr.addEventListener("click", () => openTraceFromAnomaly(s));
      tbody.appendChild(tr);
    }
  }

  function openTraceFromAnomaly(session) {
    state.traceSessionFilter = session.sessionId;
    switchView("trace", { skipAutoLoad: true });
    loadTraceList(session.sessionId, session.primaryTraceId);
  }

  // ---------- 3. TRACE & CHAT VIEWER ----------

  async function loadTraceListIfNeeded() {
    const sel = document.getElementById("trSelect");
    if (sel.options.length === 0) {
      await loadTraceList(state.traceSessionFilter, null);
    }
  }

  async function loadTraceList(sessionId, autoOpenTraceId) {
    showError("");
    const seq = ++state.reqSeq.traces;
    const clearBtn = document.getElementById("btnClearSessionFilter");
    clearBtn.classList.toggle("hidden", !sessionId);

    try {
      const params = new URLSearchParams();
      if (sessionId) params.set("sessionId", sessionId);
      params.set("limit", "100");
      const traces = await apiGet(`/api/traces?${params.toString()}`);
      if (seq !== state.reqSeq.traces) return;

      const sel = document.getElementById("trSelect");
      clear(sel);
      if (!traces || traces.length === 0) {
        const opt = el("option", "", "トレースがありません");
        opt.value = "";
        sel.appendChild(opt);
      } else {
        for (const t of traces) {
          const timeShort = (t.startedAtUtc || "").replace("T", " ").slice(0, 19);
          const errTag = t.errorCount > 0 ? ` [ERR:${t.errorCount}]` : "";
          const label = `${timeShort} | ${t.sessionId} | ${t.primaryModel || t.rootSpanName} | ${fmtNum(t.totalInputTokens)} tok${errTag}`;
          const opt = el("option", "", label);
          opt.value = t.traceId;
          sel.appendChild(opt);
        }
      }

      const targetId = autoOpenTraceId || (traces && traces.length > 0 ? traces[0].traceId : null);
      if (targetId) {
        // Ensure dropdown reflects targetId even when opening an older trace not in top 100
        if (!Array.from(sel.options).some(o => o.value === targetId)) {
          const extra = el("option", "", `trace: ${targetId}`);
          extra.value = targetId;
          sel.insertBefore(extra, sel.firstChild);
        }
        sel.value = targetId;
        await loadTraceDetail(targetId);
      }
    } catch (err) {
      if (seq !== state.reqSeq.traces) return;
      showError(`トレース一覧取得エラー: ${err.message}`);
    }
  }

  async function loadTraceDetail(traceId) {
    if (!traceId) return;
    showError("");
    const seq = ++state.reqSeq.traceDetail;
    document.getElementById("trInputId").value = traceId;

    try {
      const detail = await apiGet(`/api/traces/${encodeURIComponent(traceId)}`);
      if (seq !== state.reqSeq.traceDetail) return;
      state.currentTrace = detail;
      state.selectedSpanId = detail.spans && detail.spans.length > 0 ? detail.spans[0].spanId : null;
      renderTraceDetail(detail);
    } catch (err) {
      if (seq !== state.reqSeq.traceDetail) return;
      showError(`トレース詳細取得エラー: ${err.message}`);
    }
  }

  function renderTraceDetail(detail) {
    document.getElementById("trEmptyState").classList.add("hidden");
    document.getElementById("trWorkspace").classList.remove("hidden");

    const strip = document.getElementById("trHeaderStrip");
    clear(strip);
    strip.classList.remove("hidden");

    const items = [
      ["Trace", detail.traceId],
      ["Session", detail.sessionId],
      ["Client", detail.sourceClient],
      ["所要時間", `${fmtNum(detail.totalDurationMs)} ms`],
      ["Chat", `${fmtNum(detail.chatTurns)} turns`],
      ["Tool", `${fmtNum(detail.toolCallCount)} calls`],
      ["Errors", fmtNum(detail.errorCount)],
      ["入力/出力 (chatのみ)", `${fmtNum(detail.totalInputTokens)} / ${fmtNum(detail.totalOutputTokens)}`],
      ["加重キャッシュ率", `${detail.weightedCacheHitRatePct.toFixed(2)}%`]
    ];
    if (detail.repository) items.splice(3, 0, ["Repo", detail.repository]);

    for (const [k, v] of items) {
      const span = el("span");
      span.appendChild(document.createTextNode(`${k}: `));
      span.appendChild(el("code", "", v));
      strip.appendChild(span);
    }

    document.getElementById("trSpanCountBadge").textContent = `${detail.spans.length} spans`;
    document.getElementById("trConvCountBadge").textContent = `${detail.conversations.length} turns`;

    renderSpanTree(detail);
    renderSpanInspector(detail);
    renderConversations(detail);
  }

  function renderSpanTree(detail) {
    const list = document.getElementById("trSpanList");
    clear(list);
    const totalMs = Math.max(1, detail.totalDurationMs || 1);

    for (const sp of detail.spans || []) {
      const isErr = (sp.statusCode || "").toUpperCase() === "ERROR" || (sp.toolPayload && sp.toolPayload.isError);
      const isSel = sp.spanId === state.selectedSpanId;
      const row = el("div", `span-row${isSel ? " selected" : ""}${isErr ? " error" : ""}`);
      row.style.marginLeft = `${Math.min(sp.depth, 6) * 16}px`;

      const top = el("div", "span-top");
      const nameWrap = el("div", "span-name-wrap");
      const op = (sp.operationName || "span").toLowerCase();
      const opCls = op === "invoke_agent" ? "badge-agent"
        : op === "chat" ? "badge-chat"
        : op === "execute_tool" ? "badge-tool"
        : "badge-muted";
      nameWrap.appendChild(el("span", `badge ${opCls}`, op));
      if (isErr) nameWrap.appendChild(el("span", "badge badge-err", "ERROR"));
      nameWrap.appendChild(el("span", "span-name", sp.spanName));
      top.appendChild(nameWrap);
      top.appendChild(el("span", "span-dur", `${fmtNum(sp.durationMs)} ms`));
      row.appendChild(top);

      const sub = el("div", "span-sub");
      if (sp.effectiveModel) sub.appendChild(el("span", "", `model: ${sp.effectiveModel}`));
      if (sp.inputTokens !== null && sp.inputTokens !== undefined) {
        const cStr = sp.weightedCacheHitRatePct !== null && sp.weightedCacheHitRatePct !== undefined
          ? ` (cache ${sp.weightedCacheHitRatePct.toFixed(1)}%)`
          : "";
        sub.appendChild(el("span", "", `in:${fmtNum(sp.inputTokens)} out:${fmtNum(sp.outputTokens || 0)}${cStr}`));
      }
      if (sp.toolPayload) {
        sub.appendChild(el("span", "", `tool: [${sp.toolPayload.category}] ${sp.toolPayload.toolName}`));
      }
      if (sub.childNodes.length > 0) row.appendChild(sub);

      // Waterfall timeline bar
      const track = el("div", "timeline-track");
      const bar = el("div", `timeline-bar op-${op}${isErr ? " status-err" : ""}`);
      const leftPct = Math.min(98, Math.max(0, (sp.offsetMs / totalMs) * 100));
      const widthPct = Math.min(100 - leftPct, Math.max(1.5, (sp.durationMs / totalMs) * 100));
      bar.style.left = `${leftPct}%`;
      bar.style.width = `${widthPct}%`;
      track.appendChild(bar);
      row.appendChild(track);

      row.addEventListener("click", () => {
        state.selectedSpanId = sp.spanId;
        renderSpanTree(detail);
        renderSpanInspector(detail);
        highlightConversationTurn(sp.spanId);
      });

      list.appendChild(row);
    }
  }

  function renderSpanInspector(detail) {
    const wrap = document.getElementById("trSpanInspector");
    clear(wrap);
    const sp = (detail.spans || []).find(s => s.spanId === state.selectedSpanId);
    const badge = document.getElementById("trSelectedSpanBadge");

    if (!sp) {
      badge.textContent = "スパン未選択";
      wrap.appendChild(el("p", "empty-note", "左ツリーからスパンを選択してください。"));
      return;
    }

    badge.textContent = `${sp.operationName || "span"} / ${sp.spanId}`;
    const kv = el("div", "inspector-kv");
    const pairs = [
      ["Span Name", sp.spanName],
      ["Operation", sp.operationName || "-"],
      ["Status", sp.statusMessage ? `${sp.statusCode} — ${sp.statusMessage}` : sp.statusCode],
      ["Start (UTC)", `${sp.startTimeUtc} (+${fmtNum(sp.offsetMs)} ms)`],
      ["Duration", `${fmtNum(sp.durationMs)} ms`],
      ["Model", sp.effectiveModel || "-"]
    ];
    if (sp.inputTokens !== null && sp.inputTokens !== undefined) {
      pairs.push(["Tokens", `input=${fmtNum(sp.inputTokens)}, output=${fmtNum(sp.outputTokens || 0)}, cache_read=${fmtNum(sp.cacheReadInputTokens || 0)}`]);
    }
    if (sp.weightedCacheHitRatePct !== null && sp.weightedCacheHitRatePct !== undefined) {
      pairs.push(["Cache Hit Rate", `${sp.weightedCacheHitRatePct.toFixed(2)}%`]);
    }
    if (sp.finishReasons) pairs.push(["Finish Reasons", sp.finishReasons]);

    for (const [k, v] of pairs) {
      kv.appendChild(el("div", "inspector-k", k));
      kv.appendChild(el("div", "inspector-v", v));
    }
    wrap.appendChild(kv);

    // Tool Payload (collapsed by default)
    if (sp.toolPayload) {
      const tp = sp.toolPayload;
      wrap.appendChild(createCollapsiblePayload(
        `ツール引数 (${tp.toolName} / ${tp.category}) — クリックで展開`,
        tp.argumentsExcerpt || "(引数なし)"));
      wrap.appendChild(createCollapsiblePayload(
        `ツール実行結果 (${tp.isError ? "ERROR: " + (tp.errorType || "failed") : "OK"}) — クリックで展開`,
        tp.resultExcerpt || "(結果なし)"));
    }

    // All tool payloads in trace if viewing parent invoke_agent
    if (sp.operationName === "invoke_agent") {
      const toolSpans = (detail.spans || []).filter(x => x.toolPayload);
      if (toolSpans.length > 0) {
        const heading = el("div", "muted mt-16", `このトレース内のツール実行 (${toolSpans.length} 件、デフォルト折りたたみ):`);
        wrap.appendChild(heading);
        for (const ts of toolSpans) {
          const tp = ts.toolPayload;
          const summary = `[${tp.category}] ${tp.toolName} (${fmtNum(tp.durationMs)} ms)${tp.isError ? " [ERROR]" : ""}`;
          const combined = `--- Arguments ---\n${tp.argumentsExcerpt || "(none)"}\n\n--- Result ---\n${tp.resultExcerpt || "(none)"}`;
          wrap.appendChild(createCollapsiblePayload(summary, combined));
        }
      }
    }

    // Attributes (collapsed by default)
    if (sp.attributes && Object.keys(sp.attributes).length > 0) {
      wrap.appendChild(createCollapsiblePayload(
        `Span Attributes (${Object.keys(sp.attributes).length} keys) — クリックで展開`,
        JSON.stringify(sp.attributes, null, 2)));
    }
  }

  function createCollapsiblePayload(summaryText, bodyText) {
    const details = el("details", "payload-box");
    details.appendChild(el("summary", "", summaryText));
    details.appendChild(el("pre", "payload-pre", bodyText));
    return details;
  }

  function renderConversations(detail) {
    const wrap = document.getElementById("trConversations");
    const toggleBtn = document.getElementById("btnToggleLongMsgs");
    clear(wrap);
    if (!detail.conversations || detail.conversations.length === 0) {
      if (toggleBtn) toggleBtn.classList.add("hidden");
      wrap.appendChild(el("p", "empty-note", "このトレースには chat メッセージが記録されていません。"));
      return;
    }

    let hasCollapsed = false;
    for (const turn of detail.conversations) {
      const card = el("div", `turn-card${turn.spanId === state.selectedSpanId ? " highlight" : ""}`);
      card.dataset.spanId = turn.spanId;

      const header = el("div", "turn-header");
      header.appendChild(el("strong", "", `Turn #${turn.turnIndex} — ${turn.model}`));
      header.appendChild(el("span", "", `${turn.startTimeUtc} | ${fmtNum(turn.durationMs)} ms | in:${fmtNum(turn.inputTokens)} out:${fmtNum(turn.outputTokens)} cache:${turn.weightedCacheHitRatePct.toFixed(1)}%`));
      card.appendChild(header);

      const allMsgs = [
        ...(turn.inputMessages || []),
        ...(turn.outputMessages || [])
      ];

      if (allMsgs.length === 0) {
        card.appendChild(el("p", "empty-note", "(メッセージ本文なし)"));
      } else {
        for (const msg of allMsgs) {
          if (msg.collapseByDefault) hasCollapsed = true;
          card.appendChild(createMessageBubble(msg));
        }
      }

      wrap.appendChild(card);
    }

    if (toggleBtn) {
      toggleBtn.classList.toggle("hidden", !hasCollapsed);
      toggleBtn.dataset.expanded = "false";
      toggleBtn.textContent = "折りたたみをすべて展開";
    }
  }

  function createMessageBubble(msg) {
    const role = (msg.role || "unknown").toLowerCase();
    const bubble = el("div", `msg-bubble msg-role-${role}`);
    bubble.appendChild(el("div", "msg-role-label", role));

    if (msg.collapseByDefault) {
      const details = el("details", "payload-box msg-collapsible");
      const preview = msg.content.length > 90 ? `${msg.content.slice(0, 90).replace(/\s+/g, " ")}...` : msg.content;
      details.appendChild(el("summary", "", `長い ${role} メッセージ (${fmtNum(msg.content.length)} 文字) — クリックで展開: ${preview}`));
      details.appendChild(el("pre", "msg-text", msg.content));
      bubble.appendChild(details);
    } else {
      bubble.appendChild(el("pre", "msg-text", msg.content));
    }

    return bubble;
  }

  function highlightConversationTurn(spanId) {
    document.querySelectorAll(".turn-card").forEach(card => {
      const match = card.dataset.spanId === spanId;
      card.classList.toggle("highlight", match);
      if (match) card.scrollIntoView({ behavior: "smooth", block: "nearest" });
    });
  }

  // ---------- 4. SEARCH & ADVICE ----------

  async function runSearch(ev) {
    if (ev) ev.preventDefault();
    showError("");

    const q = document.getElementById("srQuery").value.trim();
    const op = document.getElementById("srOp").value;
    const session = document.getElementById("srSession").value.trim();

    if (!q) {
      const meta = document.getElementById("srMetaRow");
      clear(meta);
      const box = document.getElementById("srResults");
      clear(box);
      box.appendChild(el("p", "empty-note", "キーワードを入力してください。"));
      return;
    }

    const seq = ++state.reqSeq.search;
    try {
      const params = new URLSearchParams({ q, limit: "50" });
      if (op) params.set("op", op);
      if (session) params.set("session", session);
      const data = await apiGet(`/api/search?${params.toString()}`);
      if (seq !== state.reqSeq.search) return;
      renderSearchResults(data);
    } catch (err) {
      if (seq !== state.reqSeq.search) return;
      showError(`検索エラー: ${err.message}`);
    }
  }

  function renderSearchResults(data) {
    const meta = document.getElementById("srMetaRow");
    clear(meta);
    const modeCls = data.searchMode === "fts5-trigram" ? "badge-ok"
      : data.searchMode === "like-fallback" ? "badge-warn"
      : "badge-std";
    meta.appendChild(el("span", `badge ${modeCls}`, `mode: ${data.searchMode}`));
    meta.appendChild(el("span", "muted", `${fmtNum(data.count)} 件ヒット`));

    const box = document.getElementById("srResults");
    clear(box);
    if (!data.hits || data.hits.length === 0) {
      box.appendChild(el("p", "empty-note", "一致するメッセージが見つかりませんでした。"));
      return;
    }

    const tokens = data.query.split(/\s+/).filter(Boolean);
    for (const h of data.hits) {
      const item = el("div", "search-hit");
      const top = el("div", "search-hit-top");
      const m = el("div", "search-hit-meta");
      m.appendChild(el("span", "", (h.startTimeUtc || "").replace("T", " ").slice(0, 19)));
      m.appendChild(el("span", "badge badge-std", h.operationName || "span"));
      if (h.model) m.appendChild(el("code", "", h.model));
      m.appendChild(el("code", "", h.sessionId));
      top.appendChild(m);

      const jumpBtn = el("button", "btn btn-sm btn-primary", "Trace Viewer で開く");
      jumpBtn.type = "button";
      jumpBtn.addEventListener("click", () => {
        state.traceSessionFilter = h.sessionId;
        switchView("trace", { skipAutoLoad: true });
        loadTraceList(h.sessionId, h.traceId);
      });
      top.appendChild(jumpBtn);
      item.appendChild(top);

      const exc = el("div", "search-excerpt");
      appendHighlightedText(exc, h.matchedExcerpt || "", tokens);
      item.appendChild(exc);
      box.appendChild(item);
    }
  }

  function appendHighlightedText(container, text, tokens) {
    if (!tokens.length || !text) {
      container.textContent = text || "";
      return;
    }
    const escaped = tokens
      .map(t => t.replace(/[.*+?^${}()|[\]\\]/g, "\\$&"))
      .sort((a, b) => b.length - a.length);
    const re = new RegExp(`(${escaped.join("|")})`, "gi");
    const parts = text.split(re);
    for (let i = 0; i < parts.length; i++) {
      if (!parts[i]) continue;
      if (i % 2 === 1) container.appendChild(el("mark", "", parts[i]));
      else container.appendChild(document.createTextNode(parts[i]));
    }
  }

  async function loadReportsList() {
    try {
      const list = await apiGet("/api/reports");
      const wrap = document.getElementById("repList");
      clear(wrap);
      if (!list || list.length === 0) {
        wrap.appendChild(el("p", "empty-note", "Markdown レポートが見つかりません（--reports-dir に advice-*.md 等を配置してください）。"));
        return;
      }

      for (const r of list) {
        const btn = el("button", `report-file-btn${state.currentReport && state.currentReport.fileName === r.fileName ? " active" : ""}`);
        btn.type = "button";
        btn.appendChild(el("div", "report-file-name", r.fileName));
        const meta = el("div", "report-file-meta");
        const kCls = r.kind === "advice" ? "badge-ok" : r.kind === "summary" ? "badge-std" : "badge-muted";
        meta.appendChild(el("span", `badge ${kCls}`, r.kind));
        meta.appendChild(el("span", "", `${(r.lastModifiedUtc || "").slice(0, 10)} · ${fmtBytes(r.sizeBytes)}`));
        btn.appendChild(meta);
        btn.addEventListener("click", () => loadReportDetail(r.fileName));
        wrap.appendChild(btn);
      }

      if (!state.currentReport && list.length > 0) {
        await loadReportDetail(list[0].fileName);
      }
    } catch (err) {
      showError(`レポート一覧取得エラー: ${err.message}`);
    }
  }

  async function loadReportDetail(fileName) {
    showError("");
    const seq = ++state.reqSeq.report;
    try {
      const detail = await apiGet(`/api/reports/${encodeURIComponent(fileName)}`);
      if (seq !== state.reqSeq.report) return;
      state.currentReport = detail;
      state.showRawMd = false;

      document.getElementById("repViewerTitle").textContent = detail.fileName;
      document.getElementById("repViewerMeta").textContent =
        `更新日時 (UTC): ${detail.lastModifiedUtc} | サイズ: ${fmtBytes(detail.sizeBytes)}`;
      document.getElementById("btnToggleRawMd").classList.remove("hidden");
      document.getElementById("btnToggleRawMd").textContent = "生 Markdown 表示";

      const body = document.getElementById("repRenderedBody");
      const raw = document.getElementById("repRawBody");
      renderSanitizedMarkdownHtml(body, detail.renderedHtml);
      raw.textContent = detail.rawMarkdown || "";
      body.classList.remove("hidden");
      raw.classList.add("hidden");

      document.querySelectorAll(".report-file-btn").forEach(btn => {
        const nameEl = btn.querySelector(".report-file-name");
        btn.classList.toggle("active", nameEl && nameEl.textContent === fileName);
      });
    } catch (err) {
      if (seq !== state.reqSeq.report) return;
      showError(`レポート読込エラー: ${err.message}`);
    }
  }

  // ---------- 5. RULES & SKILLS (LINE ATTRIBUTION) ----------

  async function loadRuleAttribution() {
    showError("");
    const seq = ++state.reqSeq.rules;
    renderRulesActiveFilters();
    try {
      const params = buildFilterQueryParams();
      if (state.ruleFile) params.set("file", state.ruleFile);
      if (state.ruleStatus) params.set("status", state.ruleStatus);
      const polarity = document.getElementById("ruPolarity").value;
      if (polarity) params.set("polarity", polarity);
      const q = document.getElementById("ruSearch").value.trim();
      if (q) params.set("q", q);

      const data = await apiGet(`/api/rule-attribution?${params.toString()}`);
      if (seq !== state.reqSeq.rules) return;
      renderRuleAttribution(data);
    } catch (err) {
      if (seq !== state.reqSeq.rules) return;
      showError(`Rules & Skills 取得エラー: ${err.message}`);
    }
  }

  function renderRulesActiveFilters() {
    const wrap = document.getElementById("ruActiveFilters");
    if (!wrap) return;
    clear(wrap);
    const tags = describeActiveFilters();
    if (tags.length === 0) return;

    for (const tag of tags) {
      wrap.appendChild(el("span", "badge badge-std", tag));
    }
    const resetBtn = el("button", "btn btn-sm", "期間/モデル解除");
    resetBtn.type = "button";
    resetBtn.addEventListener("click", () => {
      resetGlobalFilters();
      loadRuleAttribution();
    });
    wrap.appendChild(resetBtn);
  }

  function ruleStatusMeta(status) {
    switch (status) {
      case "followed": return { label: "効いた", cls: "badge-followed" };
      case "violated": return { label: "違反", cls: "badge-violated" };
      case "mixed": return { label: "混在", cls: "badge-mixed" };
      case "semantic_only": return { label: "抽象(LLM)", cls: "badge-semantic" };
      default: return { label: "未観測", cls: "badge-unobserved" };
    }
  }

  function rulePolarityMeta(polarity) {
    switch (polarity) {
      case "mandatory": return { label: "必須", cls: "badge-mandatory" };
      case "prohibited": return { label: "禁止", cls: "badge-prohibited" };
      default: return { label: "指針", cls: "badge-guidance" };
    }
  }

  function renderRuleAttribution(data) {
    const sourceBar = document.getElementById("ruSourceBar");
    const unavailableCard = document.getElementById("ruUnavailableCard");
    const contentWrap = document.getElementById("ruContentWrap");
    const adviceBtn = document.getElementById("btnOpenAdviceFromRules");

    state.latestAdviceForRules = data.latestAdviceFileName || null;
    if (adviceBtn) {
      adviceBtn.classList.toggle("hidden", !state.latestAdviceForRules);
      if (state.latestAdviceForRules) {
        adviceBtn.title = state.latestAdviceForRules;
      }
    }

    clear(sourceBar);
    if (data.source === "unavailable") {
      sourceBar.classList.add("hidden");
      contentWrap.classList.add("hidden");
      unavailableCard.classList.remove("hidden");
      document.getElementById("ruUnavailableMsg").textContent =
        data.sourceDetail || "対象リポジトリが指定されていないため、行別効き目分析を実行できません。";
      return;
    }

    unavailableCard.classList.add("hidden");
    contentWrap.classList.remove("hidden");
    sourceBar.classList.remove("hidden");

    const modeBadge = data.source === "live-repo"
      ? el("span", "badge badge-ok", "ライブ照合 (--repo)")
      : el("span", "badge badge-std", "キャッシュ JSON");
    sourceBar.appendChild(modeBadge);
    if (data.sourceDetail) {
      sourceBar.appendChild(el("code", "", data.sourceDetail));
    }
    if (data.fromUtc && data.toUtc) {
      sourceBar.appendChild(el("span", "muted", `期間: ${data.fromUtc.slice(0, 10)} 〜 ${data.toUtc.slice(0, 10)}`));
    }
    sourceBar.appendChild(el("span", "muted", `対象セッション: ${fmtNum(data.analyzedSessions)} 件 / 資産ファイル: ${fmtNum(data.scannedAssetFiles)} 件`));
    if (data.source === "cached-analysis-json") {
      sourceBar.appendChild(el("span", "muted", "（※ライブ期間・モデル絞込を使うには serve --repo <dir> で起動してください）"));
    }

    // KPI Cards
    const grid = document.getElementById("ruKpiGrid");
    clear(grid);
    const issueCount = (data.violatedRules || 0) + (data.mixedRules || 0);
    const kpis = [
      { label: "総ルール行数", value: fmtNum(data.totalRules), sub: `${fmtNum(data.scannedAssetFiles)} ファイルから抽出` },
      { label: "効いた (followed)", value: fmtNum(data.followedRules), sub: "遵守エビデンス確認済み", tone: "good" },
      { label: "違反・混在", value: fmtNum(issueCount), sub: `違反 ${fmtNum(data.violatedRules)} / 混在 ${fmtNum(data.mixedRules)}`, tone: issueCount > 0 ? "bad" : "good" },
      { label: "未観測 (unobserved)", value: fmtNum(data.unobservedRules), sub: "該当コマンド・ツール未出現", tone: "warn" },
      { label: "抽象方針 (semantic_only)", value: fmtNum(data.semanticOnlyRules), sub: "AI 改善提案で意味判定" }
    ];
    for (const k of kpis) {
      const card = el("div", k.tone ? `kpi-card ${k.tone}` : "kpi-card");
      card.appendChild(el("div", "kpi-label", k.label));
      card.appendChild(el("div", "kpi-value", k.value));
      card.appendChild(el("div", "kpi-sub", k.sub));
      grid.appendChild(card);
    }

    // Populate file dropdown
    const assetPaths = (data.assets || []).map(a => a.relativePath);
    populateSelect("ruFile", assetPaths, "すべて");
    if (state.ruleFile && assetPaths.includes(state.ruleFile)) {
      document.getElementById("ruFile").value = state.ruleFile;
    } else if (state.ruleFile) {
      state.ruleFile = "";
    }
    document.getElementById("btnClearRuleFile").classList.toggle("hidden", !state.ruleFile);

    // Per-file summary table
    const assetBody = document.getElementById("ruAssetTableBody");
    clear(assetBody);
    if (!data.assets || data.assets.length === 0) {
      const tr = el("tr");
      const td = el("td", "muted", "対象リポジトリから Copilot 指示書・Skill ファイルが検出されませんでした。");
      td.colSpan = 10;
      tr.appendChild(td);
      assetBody.appendChild(tr);
    } else {
      for (const a of data.assets) {
        const tr = el("tr", state.ruleFile === a.relativePath ? "rule-row-selected" : "");
        const tdPath = el("td");
        tdPath.appendChild(el("code", "", a.relativePath));
        tr.appendChild(tdPath);

        const tdKind = el("td");
        tdKind.appendChild(el("span", "badge badge-builtin", a.assetKind));
        tr.appendChild(tdKind);

        const tdMode = el("td");
        const modeCls = a.deliveryMode === "always_loaded" ? "badge-warn" : "badge-std";
        const modeText = a.deliveryMode === "always_loaded" ? "常時" : a.deliveryMode === "conditional" ? "条件付" : "必要時";
        tdMode.appendChild(el("span", `badge ${modeCls}`, modeText));
        tr.appendChild(tdMode);

        const tdBar = el("td");
        const bar = el("div", "rule-bar");
        const denom = Math.max(1, a.totalRules || 1);
        const segs = [
          ["followed", a.followedCount],
          ["violated", a.violatedCount],
          ["mixed", a.mixedCount],
          ["unobserved", a.unobservedCount],
          ["semantic", a.semanticOnlyCount]
        ];
        for (const [cls, cnt] of segs) {
          if (!cnt) continue;
          const seg = el("div", `rule-bar-seg rule-bar-${cls}`);
          seg.style.width = `${(cnt / denom) * 100}%`;
          bar.appendChild(seg);
        }
        tdBar.appendChild(bar);
        tr.appendChild(tdBar);

        tr.appendChild(el("td", "num", fmtNum(a.totalRules)));
        tr.appendChild(el("td", "num", fmtNum(a.followedCount)));
        tr.appendChild(el("td", "num", fmtNum(a.violatedCount)));
        tr.appendChild(el("td", "num", fmtNum(a.mixedCount)));
        tr.appendChild(el("td", "num", fmtNum(a.unobservedCount)));
        tr.appendChild(el("td", "num", fmtNum(a.semanticOnlyCount)));

        tr.addEventListener("click", () => {
          state.ruleFile = state.ruleFile === a.relativePath ? "" : a.relativePath;
          document.getElementById("ruFile").value = state.ruleFile;
          loadRuleAttribution();
        });
        assetBody.appendChild(tr);
      }
    }

    // Status filter chips
    const chips = document.getElementById("ruStatusChips");
    clear(chips);
    const chipDefs = [
      { key: "", label: `すべて (${fmtNum(data.totalRules)})` },
      { key: "issues", label: `違反・混在 (${fmtNum(issueCount)})` },
      { key: "followed", label: `効いた (${fmtNum(data.followedRules)})` },
      { key: "unobserved", label: `未観測 (${fmtNum(data.unobservedRules)})` },
      { key: "semantic_only", label: `抽象(LLM) (${fmtNum(data.semanticOnlyRules)})` }
    ];
    for (const c of chipDefs) {
      const btn = el("button", state.ruleStatus === c.key ? "chip active" : "chip", c.label);
      btn.type = "button";
      btn.addEventListener("click", () => {
        state.ruleStatus = c.key;
        loadRuleAttribution();
      });
      chips.appendChild(btn);
    }

    document.getElementById("ruSummaryText").textContent =
      `全 ${fmtNum(data.totalRules)} ルール中、表示 ${fmtNum((data.rules || []).length)} 行`;

    renderRuleTable(data.rules || []);
  }

  function renderRuleTable(rules) {
    const tbody = document.getElementById("ruTableBody");
    clear(tbody);
    if (!rules || rules.length === 0) {
      const tr = el("tr");
      const td = el("td", "muted", "条件に一致するルール行はありません。");
      td.colSpan = 7;
      tr.appendChild(td);
      tbody.appendChild(tr);
      return;
    }

    for (const r of rules) {
      const isExpanded = state.ruleExpandedIds.has(r.ruleId);
      const tr = el("tr", isExpanded ? "rule-row-selected" : "");

      const tdLoc = el("td");
      tdLoc.appendChild(el("code", "", `${r.relativePath}:L${r.lineNumber}`));
      tr.appendChild(tdLoc);

      const tdPol = el("td");
      const pm = rulePolarityMeta(r.polarity);
      tdPol.appendChild(el("span", `badge ${pm.cls}`, pm.label));
      tr.appendChild(tdPol);

      const tdSt = el("td");
      const sm = ruleStatusMeta(r.status);
      tdSt.appendChild(el("span", `badge ${sm.cls}`, sm.label));
      tr.appendChild(tdSt);

      tr.appendChild(el("td", "num", `${fmtNum(r.followedHits)} / ${fmtNum(r.violatedHits)}`));
      tr.appendChild(el("td", "num", fmtNum(r.matchedSessionCount)));

      const tdBody = el("td");
      if (r.sectionHeading) {
        tdBody.appendChild(el("div", "rule-heading-tag", r.sectionHeading));
      }
      tdBody.appendChild(el("div", "rule-raw-text", r.rawLine));
      if (r.anchors && r.anchors.length > 0) {
        const aRow = el("div", "anchor-row");
        for (const anc of r.anchors) {
          const flags = anc.requiredFlags && anc.requiredFlags.length > 0 ? ` [${anc.requiredFlags.join(" ")}]` : "";
          aRow.appendChild(el("span", "anchor-pill", `${anc.kind}:${anc.value}${flags}`));
        }
        tdBody.appendChild(aRow);
      }
      tr.appendChild(tdBody);

      const tdAct = el("td");
      const evCount = (r.evidenceSamples || []).length;
      const toggleBtn = el("button", "btn btn-sm", isExpanded ? "閉じる" : `根拠 (${evCount})`);
      toggleBtn.type = "button";
      toggleBtn.addEventListener("click", ev => {
        ev.stopPropagation();
        toggleRuleDetail(r.ruleId, rules);
      });
      tdAct.appendChild(toggleBtn);
      tr.appendChild(tdAct);

      tr.addEventListener("click", () => toggleRuleDetail(r.ruleId, rules));
      tbody.appendChild(tr);

      if (isExpanded) {
        tbody.appendChild(createRuleDetailRow(r));
      }
    }
  }

  function toggleRuleDetail(ruleId, rules) {
    if (state.ruleExpandedIds.has(ruleId)) state.ruleExpandedIds.delete(ruleId);
    else state.ruleExpandedIds.add(ruleId);
    renderRuleTable(rules);
  }

  function createRuleDetailRow(rule) {
    const tr = el("tr", "rule-detail-row");
    const td = el("td");
    td.colSpan = 7;

    const box = el("div", "rule-detail-box");
    if (rule.diagnosticNote) {
      box.appendChild(el("div", "rule-diag-note", rule.diagnosticNote));
    }

    const samples = rule.evidenceSamples || [];
    if (samples.length === 0) {
      const note = rule.isSemanticOnly
        ? "具体的な機械照合アンカーがない抽象方針です。右上の「AI 意味判定レポートを開く」から LLM による意味判定結果を確認してください。"
        : "対象期間・条件のテレメトリ内でこのルール行に一致するイベントは観測されませんでした。";
      box.appendChild(el("div", "empty-note", note));
    } else {
      const list = el("div", "evidence-list");
      for (const ev of samples) {
        const card = el("div", `evidence-card ev-${ev.kind}`);
        const top = el("div", "evidence-top");
        const meta = el("div", "evidence-meta");
        meta.appendChild(el("span", ev.kind === "violated" ? "badge badge-violated" : "badge badge-followed", ev.kind === "violated" ? "違反根拠" : "遵守根拠"));
        meta.appendChild(el("span", "badge badge-builtin", ev.source));
        meta.appendChild(el("code", "", ev.matchedAnchor));
        meta.appendChild(el("span", "", (ev.startTimeUtc || "").replace("T", " ").slice(0, 19)));
        meta.appendChild(el("code", "", ev.sessionId));
        top.appendChild(meta);

        const jumpBtn = el("button", "btn btn-sm btn-primary", "Trace Viewer で開く");
        jumpBtn.type = "button";
        jumpBtn.addEventListener("click", () => {
          state.traceSessionFilter = ev.sessionId;
          switchView("trace", { skipAutoLoad: true });
          loadTraceList(ev.sessionId, ev.traceId || null);
        });
        top.appendChild(jumpBtn);
        card.appendChild(top);
        card.appendChild(el("pre", "evidence-excerpt", ev.excerpt || ""));
        list.appendChild(card);
      }
      box.appendChild(list);
    }

    td.appendChild(box);
    tr.appendChild(td);
    return tr;
  }

  async function openAdviceFromRules() {
    if (!state.latestAdviceForRules) return;
    const targetFile = state.latestAdviceForRules;
    switchView("search", { skipAutoLoad: true });
    document.querySelectorAll(".subtab-btn").forEach(b => b.classList.toggle("active", b.dataset.subtab === "advice"));
    document.querySelectorAll(".subtab-panel").forEach(p => p.classList.toggle("active", p.id === "subtab-advice"));
    await loadReportsList();
    await loadReportDetail(targetFile);
  }

  // ---------- Event Wiring & Boot ----------

  function wireEvents() {
    document.querySelectorAll(".nav-btn").forEach(btn => {
      btn.addEventListener("click", () => switchView(btn.dataset.view));
    });

    document.getElementById("ovPreset").addEventListener("change", () => {
      const isCustom = document.getElementById("ovPreset").value === "custom";
      document.getElementById("ovCustomFromWrap").classList.toggle("hidden", !isCustom);
      document.getElementById("ovCustomToWrap").classList.toggle("hidden", !isCustom);
      if (isCustom) {
        const fromEl = document.getElementById("ovFrom");
        const toEl = document.getElementById("ovTo");
        if (!fromEl.value && state.metaDateRange.from) fromEl.value = state.metaDateRange.from;
        if (!toEl.value && state.metaDateRange.to) toEl.value = state.metaDateRange.to;
      }
      loadOverview();
    });

    ["ovFrom", "ovTo", "ovModel", "ovClient", "ovRepo"].forEach(id => {
      document.getElementById(id).addEventListener("change", loadOverview);
    });
    document.getElementById("btnRefreshOverview").addEventListener("click", () => {
      loadMetadata();
      loadOverview();
    });

    document.getElementById("anSort").addEventListener("change", loadAnomalies);
    document.getElementById("anDir").addEventListener("change", loadAnomalies);
    document.getElementById("btnRefreshAnomalies").addEventListener("click", loadAnomalies);

    document.getElementById("btnRefreshRules").addEventListener("click", loadRuleAttribution);
    document.getElementById("btnOpenAdviceFromRules").addEventListener("click", openAdviceFromRules);
    document.getElementById("btnClearRuleFile").addEventListener("click", () => {
      state.ruleFile = "";
      document.getElementById("ruFile").value = "";
      loadRuleAttribution();
    });
    document.getElementById("ruFile").addEventListener("change", ev => {
      state.ruleFile = ev.target.value;
      loadRuleAttribution();
    });
    document.getElementById("ruPolarity").addEventListener("change", loadRuleAttribution);
    let ruSearchTimer = null;
    document.getElementById("ruSearch").addEventListener("input", () => {
      if (ruSearchTimer) clearTimeout(ruSearchTimer);
      ruSearchTimer = setTimeout(loadRuleAttribution, 220);
    });
    document.getElementById("ruSearch").addEventListener("keydown", ev => {
      if (ev.key === "Enter") {
        if (ruSearchTimer) clearTimeout(ruSearchTimer);
        loadRuleAttribution();
      }
    });

    document.getElementById("trSelect").addEventListener("change", ev => {
      loadTraceDetail(ev.target.value);
    });
    document.getElementById("btnLoadTrace").addEventListener("click", () => {
      const id = document.getElementById("trInputId").value.trim();
      if (id) loadTraceDetail(id);
    });
    document.getElementById("trInputId").addEventListener("keydown", ev => {
      if (ev.key === "Enter") {
        const id = ev.target.value.trim();
        if (id) loadTraceDetail(id);
      }
    });
    document.getElementById("btnClearSessionFilter").addEventListener("click", () => {
      state.traceSessionFilter = "";
      loadTraceList("", null);
    });

    const toggleLongBtn = document.getElementById("btnToggleLongMsgs");
    if (toggleLongBtn) {
      toggleLongBtn.addEventListener("click", () => {
        const expand = toggleLongBtn.dataset.expanded !== "true";
        document.querySelectorAll("#trConversations details.msg-collapsible").forEach(d => {
          d.open = expand;
        });
        toggleLongBtn.dataset.expanded = expand ? "true" : "false";
        toggleLongBtn.textContent = expand ? "折りたたみをすべて閉じる" : "折りたたみをすべて展開";
      });
    }

    document.getElementById("searchForm").addEventListener("submit", runSearch);
    document.getElementById("srOp").addEventListener("change", () => {
      if (document.getElementById("srQuery").value.trim()) runSearch();
    });
    document.querySelectorAll(".subtab-btn").forEach(btn => {
      btn.addEventListener("click", () => {
        const tab = btn.dataset.subtab;
        document.querySelectorAll(".subtab-btn").forEach(b => b.classList.toggle("active", b.dataset.subtab === tab));
        document.querySelectorAll(".subtab-panel").forEach(p => p.classList.toggle("active", p.id === `subtab-${tab}`));
        if (tab === "advice") loadReportsList();
      });
    });

    document.getElementById("btnRefreshReports").addEventListener("click", loadReportsList);
    document.getElementById("btnToggleRawMd").addEventListener("click", () => {
      state.showRawMd = !state.showRawMd;
      document.getElementById("repRenderedBody").classList.toggle("hidden", state.showRawMd);
      document.getElementById("repRawBody").classList.toggle("hidden", !state.showRawMd);
      document.getElementById("btnToggleRawMd").textContent = state.showRawMd ? "HTML プレビュー表示" : "生 Markdown 表示";
    });
  }

  async function boot() {
    wireEvents();
    await loadMetadata();
    await loadOverview();
  }

  document.addEventListener("DOMContentLoaded", boot);
})();
