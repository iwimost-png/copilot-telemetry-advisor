using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using CopilotTelemetryAdvisor.Core.Models;

namespace CopilotTelemetryAdvisor.Core.Reporting;

/// <summary>
/// Generates a self-contained, 100% offline single-file HTML report for team sharing (Part A).
/// Embeds Chart.js (MIT) inline with zero external CDN references and strictly excludes
/// chat messages, tool payloads, session/trace IDs, and personal identifiers.
/// </summary>
public static class TeamHtmlReportRenderer
{
    // Default JavaScriptEncoder escapes '<', '>', '&', '\'', and '+' as \uXXXX,
    // preventing </script> breakout and HTML injection inside inline scripts.
    private static readonly JsonSerializerOptions SafeInlineJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.Default,
        WriteIndented = false
    };

    public static string Render(TeamHtmlReportModel model)
    {
        ArgumentNullException.ThrowIfNull(model);

        var inv = CultureInfo.InvariantCulture;
        var o = model.Overall;

        // Build strictly sanitized chart payload (contains ONLY aggregate numbers and labels)
        var chartPayload = new
        {
            daily = model.Daily.Select(d => new
            {
                dateUtc = d.DateUtc,
                chatTurns = d.ChatTurns,
                inputTokens = d.InputTokens,
                outputTokens = d.OutputTokens,
                cacheReadInputTokens = d.CacheReadInputTokens,
                weightedCacheHitRatePct = d.WeightedCacheHitRatePct,
                modelInputTokens = d.ModelInputTokens
            }).ToList(),
            models = model.Models.Select(m => new
            {
                model = m.Model,
                tier = m.Tier,
                chatTurns = m.ChatTurns,
                sessionCount = m.SessionCount,
                inputTokens = m.InputTokens,
                outputTokens = m.OutputTokens,
                cacheReadInputTokens = m.CacheReadInputTokens,
                weightedCacheHitRatePct = m.WeightedCacheHitRatePct,
                avgLatencyMs = m.AvgLatencyMs,
                p95LatencyMs = m.P95LatencyMs
            }).ToList(),
            tools = model.Tools.Take(15).Select(t => new
            {
                toolName = t.ToolName,
                category = t.Category,
                totalCalls = t.TotalCalls,
                errorCount = t.ErrorCount,
                errorRatePct = t.ErrorRatePct,
                avgDurationMs = t.AvgDurationMs
            }).ToList(),
            anomalyPatterns = model.AnomalyPatterns.Select(a => new
            {
                ruleId = a.RuleId,
                category = a.Category,
                sessionCount = a.SessionCount,
                sessionRatioPct = a.SessionRatioPct
            }).ToList()
        };

        var safeJson = JsonSerializer.Serialize(chartPayload, SafeInlineJsonOptions)
            .Replace("</", "<\\/", StringComparison.Ordinal);

        var chartJs = VendorAssets.GetChartJsScript();
        var renderedAdviceHtml = !string.IsNullOrWhiteSpace(model.AdviceMarkdown)
            ? SafeMarkdownRenderer.Render(model.AdviceMarkdown, allowExternalLinks: true)
            : string.Empty;

        var sb = new StringBuilder(chartJs.Length + 32_768);
        sb.AppendLine("<!DOCTYPE html>");
        sb.AppendLine("<html lang=\"ja\">");
        sb.AppendLine("<head>");
        sb.AppendLine("  <meta charset=\"utf-8\" />");
        sb.AppendLine("  <meta name=\"viewport\" content=\"width=device-width, initial-scale=1\" />");
        sb.AppendLine("  <meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; img-src data:; base-uri 'none'; form-action 'none';\" />");
        sb.AppendLine("  <title>GitHub Copilot 利用分析レポート（チーム共有用）</title>");
        sb.AppendLine("  <style>");
        sb.AppendLine(ReportCss);
        sb.AppendLine("  </style>");
        sb.AppendLine("</head>");
        sb.AppendLine("<body>");
        sb.AppendLine("  <div class=\"container\">");

        // Header
        sb.AppendLine("    <header class=\"report-header\">");
        sb.AppendLine("      <div class=\"header-top\">");
        sb.AppendLine("        <div>");
        sb.AppendLine("          <h1>GitHub Copilot 利用分析レポート</h1>");
        sb.AppendLine($"          <p class=\"subtitle\">集計期間 (UTC): <strong>{Enc(model.FromUtc)}</strong> 〜 <strong>{Enc(model.ToUtc)}</strong></p>");
        sb.AppendLine("        </div>");
        sb.AppendLine("        <div class=\"header-meta\">");
        sb.AppendLine($"          <div>生成日時 (UTC): {Enc(model.GeneratedAtUtc)}</div>");
        sb.AppendLine("          <div class=\"pill-row\">");
        sb.AppendLine("            <span class=\"pill pill-info\">集計対象: chat スパンのみ（二重計上除外）</span>");
        sb.AppendLine("            <span class=\"pill pill-safe\">プライバシー保護: 会話本文・ツール引数・個人識別子なし</span>");
        sb.AppendLine("          </div>");
        sb.AppendLine("        </div>");
        sb.AppendLine("      </div>");
        sb.AppendLine("    </header>");

        // Section 1: Summary KPI Cards
        sb.AppendLine("    <section class=\"section\">");
        sb.AppendLine("      <h2>1. サマリー KPI</h2>");
        sb.AppendLine("      <div class=\"kpi-grid\">");
        AppendKpiCard(sb, "総 LLM 呼び出し (chat)", string.Create(inv, $"{o.TotalChatTurns:N0}"), string.Create(inv, $"対象セッション: {o.TotalSessions:N0} 件"));
        AppendKpiCard(sb, "総入力トークン", FormatCompactNumber(o.TotalInputTokens), string.Create(inv, $"{o.TotalInputTokens:N0} tokens"));
        AppendKpiCard(sb, "総出力トークン", FormatCompactNumber(o.TotalOutputTokens), string.Create(inv, $"{o.TotalOutputTokens:N0} tokens"));
        AppendKpiCard(sb, "加重キャッシュヒット率", string.Create(inv, $"{o.WeightedCacheHitRatePct:F2}%"),
            string.Create(inv, $"読込 {FormatCompactNumber(o.TotalCacheReadInputTokens)} / 入力 {FormatCompactNumber(o.TotalInputTokens)}"),
            o.WeightedCacheHitRatePct >= 60 ? "kpi-good" : o.WeightedCacheHitRatePct >= 40 ? "kpi-warn" : "kpi-bad");
        AppendKpiCard(sb, "ツールエラー率", string.Create(inv, $"{model.ToolErrorRatePct:F2}%"),
            string.Create(inv, $"ツール {o.TotalToolErrors:N0} / {o.TotalToolCalls:N0} | LLMエラー {model.ChatErrorCount:N0} ({model.ChatErrorRatePct:F2}%)"),
            model.ToolErrorRatePct >= 20 ? "kpi-bad" : model.ToolErrorRatePct >= 10 ? "kpi-warn" : "kpi-good");
        AppendKpiCard(sb, "平均応答レイテンシ", string.Create(inv, $"{o.AvgChatLatencyMs:N0} ms"),
            string.Create(inv, $"非効率検知セッション: {model.FlaggedSessions:N0} / {model.AnalyzedSessions:N0} ({model.FlaggedSessionRatioPct:F1}%)"));
        sb.AppendLine("      </div>");
        sb.AppendLine("    </section>");

        // Section 2: Daily / Model Token Trend & Model Composition
        sb.AppendLine("    <section class=\"section\">");
        sb.AppendLine("      <h2>2. 日別／モデル別トークン消費推移・モデル構成比</h2>");
        sb.AppendLine("      <div class=\"chart-grid-2\">");
        sb.AppendLine("        <div class=\"card\">");
        sb.AppendLine("          <h3>日別トークン消費推移（モデル別積み上げ）＆ 加重キャッシュ率</h3>");
        if (model.Daily.Count == 0)
            sb.AppendLine("          <p class=\"empty-note\">対象期間内の chat スパンデータがありません。</p>");
        else
            sb.AppendLine("          <div class=\"chart-box\"><canvas id=\"dailyTrendChart\"></canvas></div>");
        sb.AppendLine("        </div>");
        sb.AppendLine("        <div class=\"card\">");
        sb.AppendLine("          <h3>モデル別 入力トークン構成比</h3>");
        if (model.Models.Count == 0)
            sb.AppendLine("          <p class=\"empty-note\">モデル別データがありません。</p>");
        else
            sb.AppendLine("          <div class=\"chart-box\"><canvas id=\"modelShareChart\"></canvas></div>");
        sb.AppendLine("        </div>");
        sb.AppendLine("      </div>");

        if (model.Models.Count > 0)
        {
            sb.AppendLine("      <div class=\"card mt-16\">");
            sb.AppendLine("        <h3>モデル別利用詳細</h3>");
            sb.AppendLine("        <div class=\"table-wrap\"><table>");
            sb.AppendLine("          <thead><tr><th>モデル</th><th>区分</th><th class=\"num\">呼出回数</th><th class=\"num\">セッション</th><th class=\"num\">入力トークン</th><th class=\"num\">出力トークン</th><th class=\"num\">キャッシュ読込</th><th class=\"num\">加重キャッシュ率</th><th class=\"num\">平均応答(ms)</th><th class=\"num\">P95応答(ms)</th></tr></thead>");
            sb.AppendLine("          <tbody>");
            foreach (var m in model.Models)
            {
                var tierClass = m.Tier.ToLowerInvariant() switch
                {
                    "high" => "badge-high",
                    "light" => "badge-light",
                    _ => "badge-std"
                };
                sb.AppendLine(string.Create(inv,
                    $"            <tr><td><code>{Enc(m.Model)}</code></td><td><span class=\"badge {tierClass}\">{Enc(m.Tier)}</span></td><td class=\"num\">{m.ChatTurns:N0}</td><td class=\"num\">{m.SessionCount:N0}</td><td class=\"num\">{m.InputTokens:N0}</td><td class=\"num\">{m.OutputTokens:N0}</td><td class=\"num\">{m.CacheReadInputTokens:N0}</td><td class=\"num\"><strong>{m.WeightedCacheHitRatePct:F2}%</strong></td><td class=\"num\">{m.AvgLatencyMs:N1}</td><td class=\"num\">{m.P95LatencyMs:N0}</td></tr>"));
            }
            sb.AppendLine("          </tbody></table></div>");
            sb.AppendLine("      </div>");
        }
        sb.AppendLine("    </section>");

        // Section 3: Weighted Cache Hit Rate by Model (+ Client breakdown)
        sb.AppendLine("    <section class=\"section\">");
        sb.AppendLine("      <h2>3. 加重キャッシュヒット率のモデル別比較</h2>");
        sb.AppendLine("      <div class=\"chart-grid-2\">");
        sb.AppendLine("        <div class=\"card\">");
        sb.AppendLine("          <h3>モデル別 加重キャッシュヒット率（SUM(cache_read) / SUM(input) × 100）</h3>");
        if (model.Models.Count == 0)
            sb.AppendLine("          <p class=\"empty-note\">対象データがありません。</p>");
        else
            sb.AppendLine("          <div class=\"chart-box\"><canvas id=\"modelCacheChart\"></canvas></div>");
        sb.AppendLine("        </div>");
        sb.AppendLine("        <div class=\"card\">");
        sb.AppendLine("          <h3>クライアント別利用状況</h3>");
        if (model.Clients.Count == 0)
        {
            sb.AppendLine("          <p class=\"empty-note\">クライアント別データがありません。</p>");
        }
        else
        {
            sb.AppendLine("          <div class=\"table-wrap\"><table>");
            sb.AppendLine("            <thead><tr><th>クライアント</th><th class=\"num\">セッション</th><th class=\"num\">chat呼出</th><th class=\"num\">ツール(エラー)</th><th class=\"num\">入力トークン</th><th class=\"num\">キャッシュ率</th></tr></thead>");
            sb.AppendLine("            <tbody>");
            foreach (var c in model.Clients)
            {
                sb.AppendLine(string.Create(inv,
                    $"              <tr><td><code>{Enc(c.SourceClient)}</code></td><td class=\"num\">{c.SessionCount:N0}</td><td class=\"num\">{c.ChatTurns:N0}</td><td class=\"num\">{c.ToolCalls:N0} ({c.ToolErrors:N0})</td><td class=\"num\">{c.InputTokens:N0}</td><td class=\"num\"><strong>{c.WeightedCacheHitRatePct:F2}%</strong></td></tr>"));
            }
            sb.AppendLine("            </tbody></table></div>");
        }
        sb.AppendLine("        </div>");
        sb.AppendLine("      </div>");
        sb.AppendLine("    </section>");

        // Section 4: Skill / MCP / Tool Usage & Error Rate Ranking
        sb.AppendLine("    <section class=\"section\">");
        sb.AppendLine("      <h2>4. Skill / MCP・ツール別の利用回数・エラー率ランキング</h2>");
        sb.AppendLine("      <div class=\"cat-grid\">");
        foreach (var cat in model.ToolCategories)
        {
            var catBadge = cat.Category switch
            {
                "MCP" => "badge-mcp",
                "Skill" => "badge-skill",
                _ => "badge-builtin"
            };
            sb.AppendLine("        <div class=\"card cat-card\">");
            sb.AppendLine($"          <div class=\"cat-title\"><span class=\"badge {catBadge}\">{Enc(cat.Category)}</span><span class=\"muted\">{cat.DistinctTools} 種類</span></div>");
            sb.AppendLine(string.Create(inv, $"          <div class=\"cat-val\">{cat.TotalCalls:N0} <span class=\"unit\">回</span></div>"));
            sb.AppendLine(string.Create(inv, $"          <div class=\"cat-sub\">エラー: {cat.ErrorCount:N0} 件（エラー率 {cat.ErrorRatePct:F2}%）</div>"));
            sb.AppendLine("        </div>");
        }
        sb.AppendLine("      </div>");

        sb.AppendLine("      <div class=\"chart-grid-2 mt-16\">");
        sb.AppendLine("        <div class=\"card\">");
        sb.AppendLine("          <h3>上位ツールの利用回数とエラー件数</h3>");
        if (model.Tools.Count == 0)
            sb.AppendLine("          <p class=\"empty-note\">対象期間内にツール呼び出しは記録されていません。</p>");
        else
            sb.AppendLine("          <div class=\"chart-box chart-box-tall\"><canvas id=\"toolUsageChart\"></canvas></div>");
        sb.AppendLine("        </div>");
        sb.AppendLine("        <div class=\"card\">");
        sb.AppendLine("          <h3>ランキング詳細（上位 25 件）</h3>");
        if (model.Tools.Count == 0)
        {
            sb.AppendLine("          <p class=\"empty-note\">ツール呼び出しデータがありません。</p>");
        }
        else
        {
            sb.AppendLine("          <div class=\"table-wrap\"><table>");
            sb.AppendLine("            <thead><tr><th>ツール / Skill / MCP</th><th>区分</th><th class=\"num\">利用回数</th><th class=\"num\">エラー</th><th class=\"num\">エラー率</th><th class=\"num\">平均(ms)</th></tr></thead>");
            sb.AppendLine("            <tbody>");
            foreach (var t in model.Tools)
            {
                var badgeClass = t.Category switch
                {
                    "MCP" => "badge-mcp",
                    "Skill" => "badge-skill",
                    _ => "badge-builtin"
                };
                var errClass = t.ErrorRatePct >= 30 ? "text-bad" : t.ErrorRatePct > 0 ? "text-warn" : "";
                sb.AppendLine(string.Create(inv,
                    $"              <tr><td><code>{Enc(t.ToolName)}</code></td><td><span class=\"badge {badgeClass}\">{Enc(t.Category)}</span></td><td class=\"num\">{t.TotalCalls:N0}</td><td class=\"num {errClass}\">{t.ErrorCount:N0}</td><td class=\"num {errClass}\">{t.ErrorRatePct:F2}%</td><td class=\"num\">{t.AvgDurationMs:N0}</td></tr>"));
            }
            sb.AppendLine("            </tbody></table></div>");
        }
        sb.AppendLine("        </div>");
        sb.AppendLine("      </div>");
        sb.AppendLine("    </section>");

        // Section 5: Inefficient Session 4-Pattern Aggregate (Counts & Ratios ONLY - NO message bodies or session IDs)
        sb.AppendLine("    <section class=\"section\">");
        sb.AppendLine("      <h2>5. 非効率セッション 4 パターンの発生件数・比率（集計のみ）</h2>");
        sb.AppendLine("      <p class=\"privacy-callout\">チーム共有時の心理的安全性と機密保護のため、個別セッション ID・会話本文・ツール入出力は一切掲載していません（パターン別発生件数と全体比率のみを集計）。</p>");
        sb.AppendLine("      <div class=\"pattern-grid\">");
        foreach (var p in model.AnomalyPatterns)
        {
            sb.AppendLine("        <div class=\"card pattern-card\">");
            sb.AppendLine($"          <div class=\"pattern-id\">{Enc(p.RuleId)}</div>");
            sb.AppendLine($"          <div class=\"pattern-name\">{Enc(p.Category)}</div>");
            sb.AppendLine(string.Create(inv, $"          <div class=\"pattern-count\">{p.SessionCount:N0} <span class=\"unit\">セッション</span></div>"));
            sb.AppendLine(string.Create(inv, $"          <div class=\"pattern-ratio\">全 {model.AnalyzedSessions:N0} セッション中 <strong>{p.SessionRatioPct:F1}%</strong></div>"));
            sb.AppendLine("        </div>");
        }
        sb.AppendLine("      </div>");
        sb.AppendLine("      <div class=\"card mt-16\">");
        sb.AppendLine("        <h3>非効率パターン別 発生比率 (%)</h3>");
        sb.AppendLine("        <div class=\"chart-box chart-box-short\"><canvas id=\"anomalyPatternChart\"></canvas></div>");
        sb.AppendLine("      </div>");
        sb.AppendLine("    </section>");

        // Section 6: Latest AI Improvement Advice
        sb.AppendLine("    <section class=\"section\">");
        sb.AppendLine("      <h2>6. AI 改善提案</h2>");
        sb.AppendLine("      <div class=\"card advice-card\">");
        if (!string.IsNullOrWhiteSpace(renderedAdviceHtml))
        {
            if (!string.IsNullOrWhiteSpace(model.AdviceSourceName))
            {
                sb.AppendLine($"        <div class=\"advice-meta\">参照ソース: <code>{Enc(model.AdviceSourceName)}</code></div>");
            }
            sb.AppendLine("        <div class=\"md-body\">");
            sb.AppendLine(renderedAdviceHtml);
            sb.AppendLine("        </div>");
        }
        else
        {
            sb.AppendLine("        <p class=\"empty-note\">AI 改善提案レポートは添付されていません。<code>advise</code> で生成した Markdown を <code>--advice &lt;path&gt;</code> で指定するか、<code>weekly --html-out</code> で一括生成するとここに掲載されます。</p>");
        }
        sb.AppendLine("      </div>");
        sb.AppendLine("    </section>");

        // Footer
        sb.AppendLine("    <footer class=\"report-footer\">");
        sb.AppendLine("      <div>Copilot Telemetry Advisor — 完全オフライン単一 HTML レポート（外部通信なし / Chart.js MIT 同梱）</div>");
        sb.AppendLine("    </footer>");
        sb.AppendLine("  </div>");

        // Inline Chart.js bundle (MIT)
        sb.AppendLine("  <script>");
        sb.AppendLine(chartJs);
        sb.AppendLine("  </script>");

        // Inline report data & chart bootstrapper
        sb.AppendLine("  <script>");
        sb.Append("  const REPORT_DATA = ");
        sb.Append(safeJson);
        sb.AppendLine(";");
        sb.AppendLine(ReportChartInitJs);
        sb.AppendLine("  </script>");
        sb.AppendLine("</body>");
        sb.AppendLine("</html>");

        return sb.ToString();
    }

    private static void AppendKpiCard(StringBuilder sb, string label, string value, string sub, string? toneClass = null)
    {
        var cls = string.IsNullOrEmpty(toneClass) ? "kpi-card" : $"kpi-card {toneClass}";
        sb.AppendLine($"        <div class=\"{cls}\">");
        sb.AppendLine($"          <div class=\"kpi-label\">{Enc(label)}</div>");
        sb.AppendLine($"          <div class=\"kpi-value\">{Enc(value)}</div>");
        sb.AppendLine($"          <div class=\"kpi-sub\">{Enc(sub)}</div>");
        sb.AppendLine("        </div>");
    }

    private static string FormatCompactNumber(long value)
    {
        var inv = CultureInfo.InvariantCulture;
        if (value >= 1_000_000_000L) return string.Create(inv, $"{value / 1_000_000_000.0:F2}B");
        if (value >= 1_000_000L) return string.Create(inv, $"{value / 1_000_000.0:F2}M");
        if (value >= 10_000L) return string.Create(inv, $"{value / 1_000.0:F1}K");
        return string.Create(inv, $"{value:N0}");
    }

    private static string Enc(string? value) => WebUtility.HtmlEncode(value ?? string.Empty);

    private const string ReportCss = """
        :root {
          --bg: #f5f7fb;
          --surface: #ffffff;
          --border: #e2e8f0;
          --text: #0f172a;
          --muted: #64748b;
          --accent: #2563eb;
          --good: #059669;
          --warn: #d97706;
          --bad: #dc2626;
          --code-bg: #f1f5f9;
        }
        * { box-sizing: border-box; }
        body {
          margin: 0;
          font-family: -apple-system, BlinkMacSystemFont, "Segoe UI", "Yu Gothic UI", "Meiryo", Roboto, sans-serif;
          background: var(--bg);
          color: var(--text);
          line-height: 1.55;
        }
        .container { max-width: 1240px; margin: 0 auto; padding: 24px 20px 48px; }
        .report-header {
          background: linear-gradient(135deg, #0f172a 0%, #1e3a8a 100%);
          color: #f8fafc;
          border-radius: 14px;
          padding: 24px 28px;
          margin-bottom: 24px;
          box-shadow: 0 4px 16px rgba(15, 23, 42, 0.12);
        }
        .header-top { display: flex; justify-content: space-between; align-items: flex-start; gap: 16px; flex-wrap: wrap; }
        .report-header h1 { margin: 0 0 6px; font-size: 1.65rem; letter-spacing: -0.01em; }
        .subtitle { margin: 0; color: #cbd5e1; font-size: 0.92rem; }
        .header-meta { text-align: right; font-size: 0.85rem; color: #cbd5e1; }
        .pill-row { display: flex; gap: 8px; flex-wrap: wrap; justify-content: flex-end; margin-top: 8px; }
        .pill { display: inline-block; padding: 3px 10px; border-radius: 999px; font-size: 0.76rem; font-weight: 600; }
        .pill-info { background: rgba(59, 130, 246, 0.25); color: #dbeafe; border: 1px solid rgba(147, 197, 253, 0.35); }
        .pill-safe { background: rgba(16, 185, 129, 0.25); color: #d1fae5; border: 1px solid rgba(110, 231, 183, 0.35); }
        .section { margin-bottom: 28px; }
        .section h2 {
          font-size: 1.2rem; margin: 0 0 14px; padding-left: 10px;
          border-left: 4px solid var(--accent); color: #0f172a;
        }
        .card {
          background: var(--surface); border: 1px solid var(--border); border-radius: 12px;
          padding: 18px 20px; box-shadow: 0 1px 3px rgba(15, 23, 42, 0.04);
        }
        .card h3 { margin: 0 0 12px; font-size: 0.98rem; color: #1e293b; }
        .mt-16 { margin-top: 16px; }
        .kpi-grid { display: grid; grid-template-columns: repeat(auto-fit, minmax(185px, 1fr)); gap: 14px; }
        .kpi-card {
          background: var(--surface); border: 1px solid var(--border); border-radius: 12px;
          padding: 16px 18px; border-top: 3px solid var(--accent);
          box-shadow: 0 1px 3px rgba(15, 23, 42, 0.04);
        }
        .kpi-card.kpi-good { border-top-color: var(--good); }
        .kpi-card.kpi-warn { border-top-color: var(--warn); }
        .kpi-card.kpi-bad { border-top-color: var(--bad); }
        .kpi-label { font-size: 0.8rem; color: var(--muted); font-weight: 600; }
        .kpi-value { font-size: 1.65rem; font-weight: 700; margin: 4px 0; letter-spacing: -0.02em; }
        .kpi-sub { font-size: 0.78rem; color: var(--muted); }
        .chart-grid-2 { display: grid; grid-template-columns: repeat(auto-fit, minmax(360px, 1fr)); gap: 16px; }
        .chart-box { position: relative; height: 290px; width: 100%; }
        .chart-box-tall { height: 340px; }
        .chart-box-short { height: 220px; }
        .cat-grid { display: grid; grid-template-columns: repeat(auto-fit, minmax(220px, 1fr)); gap: 14px; }
        .cat-title { display: flex; justify-content: space-between; align-items: center; margin-bottom: 8px; }
        .cat-val { font-size: 1.5rem; font-weight: 700; }
        .cat-sub { font-size: 0.82rem; color: var(--muted); margin-top: 2px; }
        .unit { font-size: 0.85rem; font-weight: 500; color: var(--muted); }
        .pattern-grid { display: grid; grid-template-columns: repeat(auto-fit, minmax(240px, 1fr)); gap: 14px; }
        .pattern-card { border-left: 4px solid #f59e0b; }
        .pattern-id { font-size: 0.74rem; color: var(--muted); font-family: ui-monospace, SFMono-Regular, Consolas, monospace; }
        .pattern-name { font-size: 0.95rem; font-weight: 700; margin: 4px 0 8px; }
        .pattern-count { font-size: 1.45rem; font-weight: 700; }
        .pattern-ratio { font-size: 0.84rem; color: var(--muted); margin-top: 2px; }
        .privacy-callout {
          background: #ecfdf5; border: 1px solid #a7f3d0; color: #065f46;
          padding: 10px 14px; border-radius: 8px; font-size: 0.86rem; margin: 0 0 14px;
        }
        .table-wrap { overflow-x: auto; }
        table { width: 100%; border-collapse: collapse; font-size: 0.86rem; }
        th, td { padding: 8px 10px; border-bottom: 1px solid var(--border); text-align: left; }
        th { background: #f8fafc; font-weight: 600; color: #334155; white-space: nowrap; }
        td.num, th.num { text-align: right; font-variant-numeric: tabular-nums; }
        tbody tr:hover { background: #f8fafc; }
        code {
          background: var(--code-bg); padding: 1px 5px; border-radius: 4px;
          font-family: ui-monospace, SFMono-Regular, Consolas, monospace; font-size: 0.86em;
        }
        .badge { display: inline-block; padding: 2px 8px; border-radius: 999px; font-size: 0.74rem; font-weight: 600; }
        .badge-high { background: #fee2e2; color: #991b1b; }
        .badge-std { background: #dbeafe; color: #1e40af; }
        .badge-light { background: #dcfce7; color: #166534; }
        .badge-mcp { background: #ede9fe; color: #5b21b6; }
        .badge-skill { background: #fef3c7; color: #92400e; }
        .badge-builtin { background: #f1f5f9; color: #334155; }
        .text-bad { color: var(--bad); font-weight: 600; }
        .text-warn { color: var(--warn); font-weight: 600; }
        .muted { color: var(--muted); font-size: 0.82rem; }
        .empty-note { color: var(--muted); font-style: italic; margin: 8px 0; }
        .advice-meta { font-size: 0.84rem; color: var(--muted); margin-bottom: 12px; padding-bottom: 10px; border-bottom: 1px solid var(--border); }
        .md-body h1 { font-size: 1.35rem; margin: 16px 0 10px; border-bottom: 1px solid var(--border); padding-bottom: 6px; }
        .md-body h2 { font-size: 1.12rem; margin: 18px 0 8px; border-left: none; padding-left: 0; color: #1e3a8a; }
        .md-body h3 { font-size: 1.0rem; margin: 14px 0 6px; }
        .md-body p { margin: 8px 0; }
        .md-body ul, .md-body ol { margin: 8px 0; padding-left: 22px; }
        .md-body li { margin: 4px 0; }
        .md-body li.md-task-item { list-style: none; margin-left: -18px; }
        .md-body .md-check { display: inline-block; margin-right: 4px; font-size: 1.05em; }
        .md-body .md-check-on { color: var(--good); }
        .md-body .md-check-off { color: var(--muted); }
        .md-body blockquote {
          margin: 10px 0; padding: 8px 14px; border-left: 3px solid #94a3b8;
          background: #f8fafc; color: #334155; border-radius: 0 6px 6px 0;
        }
        .md-body pre.md-code {
          background: #0f172a; color: #e2e8f0; padding: 12px 14px; border-radius: 8px;
          overflow-x: auto; font-size: 0.83rem; line-height: 1.45;
        }
        .md-body pre.md-code code { background: transparent; padding: 0; color: inherit; }
        .md-body .diff-add { display: inline-block; min-width: 100%; background: rgba(16, 185, 129, 0.22); color: #a7f3d0; }
        .md-body .diff-del { display: inline-block; min-width: 100%; background: rgba(239, 68, 68, 0.22); color: #fecaca; }
        .md-table-wrap { overflow-x: auto; margin: 10px 0; }
        .report-footer { text-align: center; color: var(--muted); font-size: 0.8rem; margin-top: 32px; padding-top: 16px; border-top: 1px solid var(--border); }
        @media print {
          body { background: #fff; }
          .container { max-width: 100%; padding: 0; }
          .card, .kpi-card { break-inside: avoid; box-shadow: none; }
        }
        """;

    private const string ReportChartInitJs = """
        (function () {
          if (typeof Chart === "undefined") return;
          const PALETTE = ["#2563eb", "#0891b2", "#7c3aed", "#d97706", "#059669", "#dc2626", "#4f46e5", "#0d9488", "#ea580c", "#64748b"];
          const d = REPORT_DATA;

          function fmtNum(n) {
            return Number(n || 0).toLocaleString("en-US");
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

          // 1. Daily token trend (stacked bar by model) + weighted cache hit rate line
          const dailyCanvas = document.getElementById("dailyTrendChart");
          if (dailyCanvas && d.daily && d.daily.length > 0) {
            const labels = d.daily.map(x => x.dateUtc);
            const modelNames = (d.models || []).slice(0, 6).map(m => m.model);
            const datasets = modelNames.map((name, idx) => ({
              type: "bar",
              label: name,
              data: d.daily.map(day => lookupModelTokens(day.modelInputTokens, name)),
              backgroundColor: PALETTE[idx % PALETTE.length],
              stack: "tokens",
              maxBarThickness: 56,
              yAxisID: "y"
            }));

            const trackedLower = new Set(modelNames.map(n => n.toLowerCase()));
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
                stack: "tokens",
                maxBarThickness: 56,
                yAxisID: "y"
              });
            }

            datasets.push({
              type: "line",
              label: "加重キャッシュヒット率 (%)",
              data: d.daily.map(day => day.weightedCacheHitRatePct),
              borderColor: "#059669",
              backgroundColor: "#059669",
              borderWidth: 2.5,
              tension: 0.25,
              pointRadius: 5,
              pointHoverRadius: 7,
              yAxisID: "y1"
            });

            new Chart(dailyCanvas, {
              data: { labels, datasets },
              options: {
                responsive: true,
                maintainAspectRatio: false,
                interaction: { mode: "index", intersect: false },
                plugins: {
                  legend: { position: "bottom", labels: { boxWidth: 12, font: { size: 11 } } },
                  tooltip: {
                    callbacks: {
                      label: ctx => ctx.dataset.yAxisID === "y1"
                        ? `${ctx.dataset.label}: ${ctx.parsed.y}%`
                        : `${ctx.dataset.label}: ${fmtNum(ctx.parsed.y)} tokens`
                    }
                  }
                },
                scales: {
                  x: { stacked: true },
                  y: { stacked: true, position: "left", title: { display: true, text: "入力トークン" } },
                  y1: { position: "right", min: 0, max: 100, grid: { drawOnChartArea: false }, title: { display: true, text: "キャッシュ率 (%)" } }
                }
              }
            });
          }

          // 2. Model share doughnut
          const shareCanvas = document.getElementById("modelShareChart");
          if (shareCanvas && d.models && d.models.length > 0) {
            const totalIn = d.models.reduce((acc, m) => acc + Number(m.inputTokens || 0), 0);
            new Chart(shareCanvas, {
              type: "doughnut",
              data: {
                labels: d.models.map(m => m.model),
                datasets: [{
                  data: d.models.map(m => m.inputTokens),
                  backgroundColor: d.models.map((_, i) => PALETTE[i % PALETTE.length]),
                  borderWidth: 2,
                  borderColor: "#ffffff"
                }]
              },
              options: {
                responsive: true,
                maintainAspectRatio: false,
                plugins: {
                  legend: { position: "right", labels: { boxWidth: 12, font: { size: 11 } } },
                  tooltip: {
                    callbacks: {
                      label: ctx => {
                        const val = Number(ctx.parsed || 0);
                        const pct = totalIn > 0 ? ((val / totalIn) * 100).toFixed(1) : "0.0";
                        return `${ctx.label}: ${fmtNum(val)} tokens (${pct}%)`;
                      }
                    }
                  }
                }
              }
            });
          }

          // 3. Model weighted cache hit rate comparison
          const cacheCanvas = document.getElementById("modelCacheChart");
          if (cacheCanvas && d.models && d.models.length > 0) {
            new Chart(cacheCanvas, {
              type: "bar",
              data: {
                labels: d.models.map(m => m.model),
                datasets: [{
                  label: "加重キャッシュヒット率 (%)",
                  data: d.models.map(m => m.weightedCacheHitRatePct),
                  backgroundColor: d.models.map(m =>
                    m.weightedCacheHitRatePct >= 60 ? "#059669" :
                    m.weightedCacheHitRatePct >= 40 ? "#d97706" : "#dc2626"),
                  borderRadius: 6,
                  maxBarThickness: 34
                }]
              },
              options: {
                indexAxis: "y",
                responsive: true,
                maintainAspectRatio: false,
                plugins: {
                  legend: { display: false },
                  tooltip: {
                    callbacks: {
                      label: ctx => {
                        const m = d.models[ctx.dataIndex];
                        return `${m.weightedCacheHitRatePct}% (cache_read ${fmtNum(m.cacheReadInputTokens)} / input ${fmtNum(m.inputTokens)}, ${fmtNum(m.chatTurns)} turns)`;
                      }
                    }
                  }
                },
                scales: {
                  x: { min: 0, max: 100, title: { display: true, text: "加重キャッシュヒット率 (%)" } }
                }
              }
            });
          }

          // 4. Tool / Skill / MCP usage & errors
          const toolCanvas = document.getElementById("toolUsageChart");
          if (toolCanvas && d.tools && d.tools.length > 0) {
            const topTools = d.tools.slice(0, 12);
            const toolBox = toolCanvas.parentElement;
            if (toolBox) {
              const targetH = Math.max(180, Math.min(380, topTools.length * 44 + 70));
              toolBox.style.height = `${targetH}px`;
            }
            new Chart(toolCanvas, {
              type: "bar",
              data: {
                labels: topTools.map(t => `[${t.category}] ${t.toolName}`),
                datasets: [
                  {
                    label: "成功",
                    data: topTools.map(t => Math.max(0, t.totalCalls - t.errorCount)),
                    backgroundColor: "#2563eb",
                    stack: "calls",
                    maxBarThickness: 32
                  },
                  {
                    label: "エラー",
                    data: topTools.map(t => t.errorCount),
                    backgroundColor: "#dc2626",
                    stack: "calls",
                    maxBarThickness: 32
                  }
                ]
              },
              options: {
                indexAxis: "y",
                responsive: true,
                maintainAspectRatio: false,
                plugins: {
                  legend: { position: "bottom" },
                  tooltip: {
                    callbacks: {
                      afterBody: items => {
                        if (!items || !items.length) return "";
                        const t = topTools[items[0].dataIndex];
                        return `合計: ${fmtNum(t.totalCalls)} 回 / エラー率: ${t.errorRatePct}%`;
                      }
                    }
                  }
                },
                scales: {
                  x: { stacked: true, ticks: { precision: 0 }, title: { display: true, text: "呼び出し回数" } },
                  y: { stacked: true }
                }
              }
            });
          }

          // 5. Anomaly 4-pattern ratio bar chart
          const patternCanvas = document.getElementById("anomalyPatternChart");
          if (patternCanvas && d.anomalyPatterns && d.anomalyPatterns.length > 0) {
            new Chart(patternCanvas, {
              type: "bar",
              data: {
                labels: d.anomalyPatterns.map(p => p.category),
                datasets: [{
                  label: "発生比率 (%)",
                  data: d.anomalyPatterns.map(p => p.sessionRatioPct),
                  backgroundColor: ["#f59e0b", "#ef4444", "#8b5cf6", "#ec4899"],
                  borderRadius: 6
                }]
              },
              options: {
                indexAxis: "y",
                responsive: true,
                maintainAspectRatio: false,
                plugins: {
                  legend: { display: false },
                  tooltip: {
                    callbacks: {
                      label: ctx => {
                        const p = d.anomalyPatterns[ctx.dataIndex];
                        return `${p.sessionCount} セッション (${p.sessionRatioPct}%)`;
                      }
                    }
                  }
                },
                scales: {
                  x: { min: 0, max: 100, title: { display: true, text: "全セッションに対する割合 (%)" } }
                }
              }
            });
          }
        })();
        """;
}
