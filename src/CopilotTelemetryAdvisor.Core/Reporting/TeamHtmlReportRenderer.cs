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

        // Full-width Sanrio Pastel Hero Header
        sb.AppendLine("  <header class=\"hero\">");
        sb.AppendLine("    <div class=\"hero-inner\">");
        sb.AppendLine("      <div class=\"header-top\">");
        sb.AppendLine("        <div class=\"header-main\">");
        sb.AppendLine("          <span class=\"role-badge\">PHASE 4 &#8212; OFFLINE TEAM REPORT</span>");
        sb.AppendLine("          <h1>GitHub Copilot 利用分析レポート</h1>");
        sb.AppendLine($"          <p class=\"subtitle\">集計期間 (UTC): <strong>{Enc(model.FromUtc)}</strong> 〜 <strong>{Enc(model.ToUtc)}</strong></p>");
        sb.AppendLine("        </div>");
        sb.AppendLine("        <div class=\"header-meta\">");
        sb.AppendLine($"          <div class=\"meta-date\">生成日時 (UTC): {Enc(model.GeneratedAtUtc)}</div>");
        sb.AppendLine("        </div>");
        sb.AppendLine("      </div>");
        sb.AppendLine("      <div class=\"pill-row\">");
        sb.AppendLine("        <span class=\"pill pill-cyan\">集計対象: chat スパンのみ（二重計上除外）</span>");
        sb.AppendLine("        <span class=\"pill pill-green\">プライバシー保護: 会話本文・ツール引数・個人識別子なし</span>");
        sb.AppendLine("      </div>");
        sb.AppendLine("    </div>");
        sb.AppendLine("  </header>");

        sb.AppendLine("  <div class=\"container\">");

        // Section 1: Summary KPI Cards (Character Cyan)
        sb.AppendLine("    <section class=\"section card\" data-theme=\"cyan\">");
        sb.AppendLine("      <div class=\"sec-head\">");
        sb.AppendLine("        <span class=\"step-num\">1</span>");
        sb.AppendLine("        <div class=\"sec-title-group\">");
        sb.AppendLine("          <span class=\"sub-en\">Summary KPI Overview</span>");
        sb.AppendLine("          <h2>サマリー KPI</h2>");
        sb.AppendLine("        </div>");
        sb.AppendLine("      </div>");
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

        // Section 2: Daily / Model Token Trend & Model Composition (Movie Purple)
        sb.AppendLine("    <section class=\"section card\" data-theme=\"purple\">");
        sb.AppendLine("      <div class=\"sec-head\">");
        sb.AppendLine("        <span class=\"step-num\">2</span>");
        sb.AppendLine("        <div class=\"sec-title-group\">");
        sb.AppendLine("          <span class=\"sub-en\">Token Trends &amp; Model Share</span>");
        sb.AppendLine("          <h2>日別／モデル別トークン消費推移・モデル構成比</h2>");
        sb.AppendLine("        </div>");
        sb.AppendLine("      </div>");
        sb.AppendLine("      <div class=\"chart-grid-2\">");
        sb.AppendLine("        <div class=\"sub-card\">");
        sb.AppendLine("          <h3>日別トークン消費推移（モデル別積み上げ）＆ 加重キャッシュ率</h3>");
        if (model.Daily.Count == 0)
            sb.AppendLine("          <p class=\"empty-note\">対象期間内の chat スパンデータがありません。</p>");
        else
            sb.AppendLine("          <div class=\"chart-box\"><canvas id=\"dailyTrendChart\"></canvas></div>");
        sb.AppendLine("        </div>");
        sb.AppendLine("        <div class=\"sub-card\">");
        sb.AppendLine("          <h3>モデル別 入力トークン構成比</h3>");
        if (model.Models.Count == 0)
            sb.AppendLine("          <p class=\"empty-note\">モデル別データがありません。</p>");
        else
            sb.AppendLine("          <div class=\"chart-box\"><canvas id=\"modelShareChart\"></canvas></div>");
        sb.AppendLine("        </div>");
        sb.AppendLine("      </div>");

        if (model.Models.Count > 0)
        {
            sb.AppendLine("      <div class=\"sub-card mt-16\">");
            sb.AppendLine("        <h3>モデル別利用詳細</h3>");
            sb.AppendLine("        <div class=\"table-wrap table-compact\"><table>");
            sb.AppendLine("          <thead><tr><th>モデル</th><th>区分</th><th class=\"num\">呼出<br>回数</th><th class=\"num\">セッ<br>ション</th><th class=\"num\">入力<br>トークン</th><th class=\"num\">出力<br>トークン</th><th class=\"num\">キャッシュ<br>読込</th><th class=\"num\">加重<br>キャッシュ率</th><th class=\"num\">平均<br>(ms)</th><th class=\"num\">P95<br>(ms)</th></tr></thead>");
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

        // Section 3: Weighted Cache Hit Rate by Model (+ Client breakdown) (Spot Green)
        sb.AppendLine("    <section class=\"section card\" data-theme=\"green\">");
        sb.AppendLine("      <div class=\"sec-head\">");
        sb.AppendLine("        <span class=\"step-num\">3</span>");
        sb.AppendLine("        <div class=\"sec-title-group\">");
        sb.AppendLine("          <span class=\"sub-en\">Cache Efficiency &amp; Clients</span>");
        sb.AppendLine("          <h2>加重キャッシュヒット率のモデル別比較</h2>");
        sb.AppendLine("        </div>");
        sb.AppendLine("      </div>");
        sb.AppendLine("      <div class=\"chart-grid-2\">");
        sb.AppendLine("        <div class=\"sub-card\">");
        sb.AppendLine("          <h3>モデル別 加重キャッシュヒット率（SUM(cache_read) / SUM(input) × 100）</h3>");
        if (model.Models.Count == 0)
            sb.AppendLine("          <p class=\"empty-note\">対象データがありません。</p>");
        else
            sb.AppendLine("          <div class=\"chart-box\"><canvas id=\"modelCacheChart\"></canvas></div>");
        sb.AppendLine("        </div>");
        sb.AppendLine("        <div class=\"sub-card\">");
        sb.AppendLine("          <h3>クライアント別利用状況</h3>");
        if (model.Clients.Count == 0)
        {
            sb.AppendLine("          <p class=\"empty-note\">クライアント別データがありません。</p>");
        }
        else
        {
            sb.AppendLine("          <div class=\"table-wrap table-compact\"><table>");
            sb.AppendLine("            <thead><tr><th>クライアント</th><th class=\"num\">セッション</th><th class=\"num\">chat<br>呼出</th><th class=\"num\">ツール<br>(エラー)</th><th class=\"num\">入力<br>トークン</th><th class=\"num\">キャッシュ<br>率</th></tr></thead>");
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

        // Section 4: Skill / MCP / Tool Usage & Error Rate Ranking (Digital Yellow)
        sb.AppendLine("    <section class=\"section card\" data-theme=\"yellow\">");
        sb.AppendLine("      <div class=\"sec-head\">");
        sb.AppendLine("        <span class=\"step-num\">4</span>");
        sb.AppendLine("        <div class=\"sec-title-group\">");
        sb.AppendLine("          <span class=\"sub-en\">Tools, Skills &amp; MCP Ranking</span>");
        sb.AppendLine("          <h2>Skill / MCP・ツール別の利用回数・エラー率ランキング</h2>");
        sb.AppendLine("        </div>");
        sb.AppendLine("      </div>");
        sb.AppendLine("      <div class=\"cat-grid\">");
        foreach (var cat in model.ToolCategories)
        {
            var catBadge = cat.Category switch
            {
                "MCP" => "badge-mcp",
                "Skill" => "badge-skill",
                _ => "badge-builtin"
            };
            sb.AppendLine("        <div class=\"sub-card cat-card\">");
            sb.AppendLine($"          <div class=\"cat-title\"><span class=\"badge {catBadge}\">{Enc(cat.Category)}</span><span class=\"muted\">{cat.DistinctTools} 種類</span></div>");
            sb.AppendLine(string.Create(inv, $"          <div class=\"cat-val\">{cat.TotalCalls:N0} <span class=\"unit\">回</span></div>"));
            sb.AppendLine(string.Create(inv, $"          <div class=\"cat-sub\">エラー: {cat.ErrorCount:N0} 件（エラー率 {cat.ErrorRatePct:F2}%）</div>"));
            sb.AppendLine("        </div>");
        }
        sb.AppendLine("      </div>");

        sb.AppendLine("      <div class=\"chart-grid-2 mt-16\">");
        sb.AppendLine("        <div class=\"sub-card\">");
        sb.AppendLine("          <h3>上位ツールの利用回数とエラー件数</h3>");
        if (model.Tools.Count == 0)
            sb.AppendLine("          <p class=\"empty-note\">対象期間内にツール呼び出しは記録されていません。</p>");
        else
            sb.AppendLine("          <div class=\"chart-box chart-box-tall\"><canvas id=\"toolUsageChart\"></canvas></div>");
        sb.AppendLine("        </div>");
        sb.AppendLine("        <div class=\"sub-card\">");
        sb.AppendLine("          <h3>ランキング詳細（上位 25 件）</h3>");
        if (model.Tools.Count == 0)
        {
            sb.AppendLine("          <p class=\"empty-note\">ツール呼び出しデータがありません。</p>");
        }
        else
        {
            sb.AppendLine("          <div class=\"table-wrap table-compact\"><table>");
            sb.AppendLine("            <thead><tr><th>ツール / Skill / MCP</th><th>区分</th><th class=\"num\">利用<br>回数</th><th class=\"num\">エラー</th><th class=\"num\">エラー率</th><th class=\"num\">平均<br>(ms)</th></tr></thead>");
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

        // Section 5: Inefficient Session 4-Pattern Aggregate (News Coral)
        sb.AppendLine("    <section class=\"section card\" data-theme=\"coral\">");
        sb.AppendLine("      <div class=\"sec-head\">");
        sb.AppendLine("        <span class=\"step-num\">5</span>");
        sb.AppendLine("        <div class=\"sec-title-group\">");
        sb.AppendLine("          <span class=\"sub-en\">Anomaly Pattern Breakdown</span>");
        sb.AppendLine("          <h2>非効率セッション 4 パターンの発生件数・比率（集計のみ）</h2>");
        sb.AppendLine("        </div>");
        sb.AppendLine("      </div>");
        sb.AppendLine("      <div class=\"privacy-callout\">チーム共有時の心理的安全性と機密保護のため、個別セッション ID・会話本文・ツール入出力は一切掲載していません（パターン別発生件数と全体比率のみを集計）。</div>");
        sb.AppendLine("      <div class=\"pattern-grid\">");
        foreach (var p in model.AnomalyPatterns)
        {
            sb.AppendLine("        <div class=\"sub-card pattern-card\">");
            sb.AppendLine($"          <div class=\"pattern-id\">{Enc(p.RuleId)}</div>");
            sb.AppendLine($"          <div class=\"pattern-name\">{Enc(p.Category)}</div>");
            sb.AppendLine(string.Create(inv, $"          <div class=\"pattern-count\">{p.SessionCount:N0} <span class=\"unit\">セッション</span></div>"));
            sb.AppendLine(string.Create(inv, $"          <div class=\"pattern-ratio\">全 {model.AnalyzedSessions:N0} セッション中 <strong>{p.SessionRatioPct:F1}%</strong></div>"));
            sb.AppendLine("        </div>");
        }
        sb.AppendLine("      </div>");
        sb.AppendLine("      <div class=\"sub-card mt-16\">");
        sb.AppendLine("        <h3>非効率パターン別 発生比率 (%)</h3>");
        sb.AppendLine("        <div class=\"chart-box chart-box-short\"><canvas id=\"anomalyPatternChart\"></canvas></div>");
        sb.AppendLine("      </div>");
        sb.AppendLine("    </section>");

        int nextSectionNum = 6;
        if (model.RuleAttribution is { TotalRules: > 0 } ra)
        {
            sb.AppendLine("    <section class=\"section card\" data-theme=\"purple\">");
            sb.AppendLine("      <div class=\"sec-head\">");
            sb.AppendLine(string.Create(inv, $"        <span class=\"step-num\">{nextSectionNum++}</span>"));
            sb.AppendLine("        <div class=\"sec-title-group\">");
            sb.AppendLine("          <span class=\"sub-en\">Rule &amp; Skill Line Attribution</span>");
            sb.AppendLine("          <h2>指示書・Skill の行別効き目サマリー（決定論的集計・本文/ID 非掲載）</h2>");
            sb.AppendLine("        </div>");
            sb.AppendLine("      </div>");
            sb.AppendLine(string.Create(inv,
                $"      <div class=\"privacy-callout\">対象リポジトリの指示書・Skill（{ra.ScannedAssetFiles:N0} ファイル / {ra.TotalRules:N0} ルール行）を全 {ra.AnalyzedSessions:N0} セッションのテレメトリと決定論的に照合した集計結果です。個別セッション ID・トレース ID・ツール入出力本文は一切含みません。</div>"));
            sb.AppendLine("      <div class=\"kpi-grid\">");
            AppendKpiCard(sb, "総ルール行数", string.Create(inv, $"{ra.TotalRules:N0}"), string.Create(inv, $"{ra.ScannedAssetFiles:N0} ファイル"));
            AppendKpiCard(sb, "効いた (followed)", string.Create(inv, $"{ra.FollowedRules:N0}"), "遵守エビデンスあり", "kpi-good");
            AppendKpiCard(sb, "違反・混在", string.Create(inv, $"{ra.ViolatedRules + ra.MixedRules:N0}"), string.Create(inv, $"違反 {ra.ViolatedRules:N0} / 混在 {ra.MixedRules:N0}"), (ra.ViolatedRules + ra.MixedRules) > 0 ? "kpi-bad" : null);
            AppendKpiCard(sb, "未観測 / 抽象(LLM)", string.Create(inv, $"{ra.UnobservedRules:N0} / {ra.SemanticOnlyRules:N0}"), "未観測 / 意味判定対象");
            sb.AppendLine("      </div>");

            if (ra.Assets.Count > 0)
            {
                sb.AppendLine("      <div class=\"sub-card mt-16\">");
                sb.AppendLine("        <h3>ファイル別ルール効き目集計</h3>");
                sb.AppendLine("        <div class=\"table-wrap table-compact\"><table>");
                sb.AppendLine("          <thead><tr><th>ファイル</th><th>種別</th><th class=\"num\">総ルール</th><th class=\"num\">効いた</th><th class=\"num\">違反</th><th class=\"num\">混在</th><th class=\"num\">未観測</th><th class=\"num\">抽象(LLM)</th></tr></thead>");
                sb.AppendLine("          <tbody>");
                foreach (var a in ra.Assets)
                {
                    var ngClass = (a.ViolatedCount + a.MixedCount) > 0 ? "text-bad" : "";
                    sb.AppendLine(string.Create(inv,
                        $"            <tr><td><code>{Enc(a.RelativePath)}</code></td><td><span class=\"badge badge-builtin\">{Enc(a.AssetKind)}</span></td><td class=\"num\">{a.TotalRules:N0}</td><td class=\"num\">{a.FollowedCount:N0}</td><td class=\"num {ngClass}\">{a.ViolatedCount:N0}</td><td class=\"num {ngClass}\">{a.MixedCount:N0}</td><td class=\"num\">{a.UnobservedCount:N0}</td><td class=\"num\">{a.SemanticOnlyCount:N0}</td></tr>"));
                }
                sb.AppendLine("          </tbody></table></div>");
                sb.AppendLine("      </div>");
            }

            if (ra.HighlightedRules.Count > 0)
            {
                sb.AppendLine("      <div class=\"sub-card mt-16\">");
                sb.AppendLine("        <h3>注目ルール行（違反・混在・遵守確認済み上位）</h3>");
                sb.AppendLine("        <div class=\"table-wrap table-compact\"><table>");
                sb.AppendLine("          <thead><tr><th>箇所</th><th>極性</th><th>判定</th><th class=\"num\">遵守</th><th class=\"num\">違反</th><th class=\"num\">該当セッション</th><th>ルール抜粋</th></tr></thead>");
                sb.AppendLine("          <tbody>");
                foreach (var r in ra.HighlightedRules)
                {
                    var (statusLabel, statusBadge) = r.Status switch
                    {
                        "followed" => ("効いた", "badge-light"),
                        "violated" => ("違反", "badge-high"),
                        "mixed" => ("混在", "badge-skill"),
                        "semantic_only" => ("抽象(LLM)", "badge-mcp"),
                        _ => ("未観測", "badge-builtin")
                    };
                    var polarityLabel = r.Polarity switch
                    {
                        "mandatory" => "必須",
                        "prohibited" => "禁止",
                        _ => "指針"
                    };
                    sb.AppendLine(string.Create(inv,
                        $"            <tr><td><code>{Enc(r.RelativePath)}:L{r.LineNumber}</code></td><td><span class=\"badge badge-builtin\">{Enc(polarityLabel)}</span></td><td><span class=\"badge {statusBadge}\">{Enc(statusLabel)}</span></td><td class=\"num\">{r.FollowedHits:N0}</td><td class=\"num {(r.ViolatedHits > 0 ? "text-bad" : "")}\">{r.ViolatedHits:N0}</td><td class=\"num\">{r.MatchedSessionCount:N0}</td><td>{Enc(r.RulePreview)}</td></tr>"));
                }
                sb.AppendLine("          </tbody></table></div>");
                sb.AppendLine("      </div>");
            }

            sb.AppendLine("    </section>");
        }

        // Section 6 (or 7): Latest AI Improvement Advice (Goods Pink)
        sb.AppendLine("    <section class=\"section card\" data-theme=\"pink\">");
        sb.AppendLine("      <div class=\"sec-head\">");
        sb.AppendLine(string.Create(inv, $"        <span class=\"step-num\">{nextSectionNum}</span>"));
        sb.AppendLine("        <div class=\"sec-title-group\">");
        sb.AppendLine("          <span class=\"sub-en\">AI Improvement Advice</span>");
        sb.AppendLine("          <h2>AI 改善提案</h2>");
        sb.AppendLine("        </div>");
        sb.AppendLine("      </div>");
        sb.AppendLine("      <div class=\"advice-card\">");
        if (!string.IsNullOrWhiteSpace(renderedAdviceHtml))
        {
            if (!string.IsNullOrWhiteSpace(model.AdviceSourceName))
            {
                sb.AppendLine($"        <div class=\"advice-meta\"><span class=\"pill pill-pink\">参照ソース</span> <code>{Enc(model.AdviceSourceName)}</code></div>");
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
        sb.AppendLine("  </div>");

        // Full-width Footer
        sb.AppendLine("  <footer class=\"report-footer\">");
        sb.AppendLine("    <div class=\"footer-inner\">");
        sb.AppendLine("      <span>Copilot Telemetry Advisor &#8212; 完全オフライン単一 HTML レポート</span>");
        sb.AppendLine("      <span>外部通信なし / Chart.js (MIT) 同梱 / チャット本文・個人識別子なし</span>");
        sb.AppendLine("    </div>");
        sb.AppendLine("  </footer>");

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
          --c-bg: #ffffff;
          --c-primary: #8bd0dd;
          --c-dial-primary: #71c6d6;
          --c-pagetheme-sub: #e383a8;
          --c-sanrio-plus: #e83767;
          --c-sanrio-plus-a: #ec7996;

          --c-primary-c: #f0f9fa;
          --c-primary-b: #e2f2f7;
          --c-primary-a: #b5e5ef;
          --c-surface-pink: #fdf5fa;
          --c-surface-pink-border: #f5c6da;
          --c-surface-gray-light: #f7f7f7;
          --c-surface-gray: #dddddd;

          --c-text-main: #777777;

          --cat-cyan: #8bd0dd;
          --cat-pink: #e383a8;
          --cat-purple: #cda1dc;
          --cat-yellow: #f2d36b;
          --cat-green: #91dea9;
          --cat-coral: #f08080;

          --shadow-1: 0 2px 6px rgba(0, 0, 0, 0.06);
          --shadow-2: 0 4px 12px rgba(0, 0, 0, 0.10);
          --radius-card: 20px;
          --radius-card-lg: 24px;
          --radius-pill: 80px;
        }
        * { box-sizing: border-box; margin: 0; padding: 0; }
        body {
          margin: 0;
          font-family: "Noto Sans JP", sans-serif;
          font-size: 15px;
          font-weight: 400;
          line-height: 1.8;
          letter-spacing: 0.125em;
          color: var(--c-text-main);
          background: var(--c-bg);
          font-feature-settings: normal;
          overflow-wrap: break-word;
          word-break: normal;
        }

        /* Full-width Pastel Hero */
        .hero {
          width: 100%;
          background: linear-gradient(135deg, var(--c-primary-c) 0%, var(--c-primary-b) 55%, var(--c-surface-pink) 100%);
          border-bottom: 3px solid var(--c-primary-a);
          padding: 32px 24px 36px;
        }
        .hero-inner {
          max-width: 1200px;
          margin: 0 auto;
          background: var(--c-bg);
          border: 1px solid var(--c-primary-a);
          border-radius: var(--radius-card-lg);
          padding: 26px 30px;
          box-shadow: var(--shadow-1);
        }
        .header-top {
          display: flex;
          justify-content: space-between;
          align-items: flex-start;
          gap: 18px;
          flex-wrap: wrap;
        }
        .role-badge {
          display: inline-flex;
          align-items: center;
          background: var(--c-primary-c);
          border: 1px solid var(--c-primary);
          color: var(--c-dial-primary);
          padding: 6px 16px;
          border-radius: var(--radius-pill);
          font-size: 11px;
          font-weight: 700;
          line-height: 1.2;
          letter-spacing: 0.05em;
          margin-bottom: 10px;
        }
        .hero h1 {
          font-size: 24px;
          font-weight: 700;
          line-height: 1.25;
          letter-spacing: 0.083em;
          color: var(--c-text-main);
          margin: 0 0 8px;
        }
        .subtitle {
          margin: 0;
          color: var(--c-text-main);
          font-size: 14px;
          line-height: 1.6;
          letter-spacing: 0.05em;
        }
        .header-meta {
          text-align: right;
          font-size: 12px;
          line-height: 1.5;
          letter-spacing: normal;
          color: var(--c-text-main);
          flex-shrink: 0;
        }
        .meta-date { font-weight: 700; background: var(--c-surface-gray-light); border: 1px solid var(--c-surface-gray); padding: 6px 14px; border-radius: var(--radius-pill); }
        .pill-row { display: flex; gap: 8px; flex-wrap: wrap; justify-content: flex-start; margin-top: 14px; }
        .pill {
          display: inline-flex;
          align-items: center;
          padding: 5px 14px;
          border-radius: var(--radius-pill);
          font-size: 11px;
          font-weight: 700;
          line-height: 1.2;
          letter-spacing: normal;
        }
        .pill-cyan { background: var(--c-primary-c); color: var(--c-dial-primary); border: 1px solid var(--c-primary-a); }
        .pill-green { background: #f3fcf6; color: #5cb57a; border: 1px solid #bfeccf; }
        .pill-pink { background: var(--c-surface-pink); color: var(--c-pagetheme-sub); border: 1px solid var(--c-surface-pink-border); }

        .container {
          max-width: 1200px;
          margin: 40px auto 64px;
          padding: 0 24px;
          display: flex;
          flex-direction: column;
          gap: 36px;
        }

        /* Theme Sections (6 Sanrio Category Colors) */
        section.card {
          --theme: var(--cat-cyan);
          --theme-soft: var(--c-primary-c);
          --theme-border: var(--c-primary-a);
          --theme-label: var(--c-dial-primary);
          --theme-badge-fg: #ffffff;

          background: var(--c-bg);
          border: 1px solid var(--c-surface-gray);
          border-top: 6px solid var(--theme);
          border-radius: var(--radius-card);
          padding: 28px;
          box-shadow: var(--shadow-1);
        }
        section.card[data-theme="cyan"]   { --theme: var(--cat-cyan);   --theme-soft: #f0f9fa; --theme-border: #b5e5ef; --theme-label: #71c6d6; --theme-badge-fg: #ffffff; }
        section.card[data-theme="pink"]   { --theme: var(--cat-pink);   --theme-soft: #fdf5fa; --theme-border: #f5c6da; --theme-label: #e383a8; --theme-badge-fg: #ffffff; }
        section.card[data-theme="purple"] { --theme: var(--cat-purple); --theme-soft: #faf5fc; --theme-border: #e6cef0; --theme-label: #b07cc4; --theme-badge-fg: #ffffff; }
        section.card[data-theme="yellow"] { --theme: var(--cat-yellow); --theme-soft: #fefcf2; --theme-border: #f5e29e; --theme-label: #777777; --theme-badge-fg: #777777; }
        section.card[data-theme="green"]  { --theme: var(--cat-green);  --theme-soft: #f3fcf6; --theme-border: #bfeccf; --theme-label: #5cb57a; --theme-badge-fg: #ffffff; }
        section.card[data-theme="coral"]  { --theme: var(--cat-coral);  --theme-soft: #fdf5fa; --theme-border: #f6bebe; --theme-label: #e67272; --theme-badge-fg: #ffffff; }

        .sec-head {
          display: flex;
          align-items: center;
          gap: 16px;
          margin-bottom: 22px;
          padding-bottom: 14px;
          border-bottom: 2px solid var(--theme-soft);
        }
        .step-num {
          display: inline-flex;
          align-items: center;
          justify-content: center;
          min-width: 44px;
          height: 44px;
          padding: 0 14px;
          border-radius: var(--radius-pill);
          background: var(--theme);
          color: var(--theme-badge-fg);
          font-weight: 700;
          font-size: 16px;
          line-height: 1.2;
          letter-spacing: normal;
          flex-shrink: 0;
        }
        .sec-title-group { display: flex; flex-direction: column; gap: 4px; }
        .sub-en {
          font-size: 11px;
          font-weight: 700;
          line-height: 1.2;
          letter-spacing: normal;
          color: var(--theme-label);
          text-transform: uppercase;
        }
        .sec-head h2 {
          font-size: 22.5px;
          font-weight: 700;
          line-height: 1.2;
          letter-spacing: 0.083em;
          color: var(--c-text-main);
          margin: 0;
        }
        .sub-card {
          background: var(--c-bg);
          border: 1px solid var(--c-surface-gray);
          border-radius: var(--radius-card);
          padding: 20px;
          box-shadow: var(--shadow-1);
        }
        .sub-card h3 {
          margin: 0 0 14px;
          font-size: 16px;
          font-weight: 700;
          line-height: 1.3;
          letter-spacing: 0.08em;
          color: var(--c-text-main);
          padding-left: 12px;
          border-left: 4px solid var(--theme);
        }
        .mt-16 { margin-top: 20px; }

        /* KPI Cards */
        .kpi-grid { display: grid; grid-template-columns: repeat(auto-fit, minmax(170px, 1fr)); gap: 14px; }
        .kpi-card {
          background: var(--c-primary-c);
          border: 1px solid var(--c-primary-a);
          border-top: 4px solid var(--cat-cyan);
          border-radius: var(--radius-card);
          padding: 16px 18px;
          box-shadow: var(--shadow-1);
        }
        .kpi-card.kpi-good { background: #f3fcf6; border-color: #bfeccf; border-top-color: var(--cat-green); }
        .kpi-card.kpi-warn { background: #fefcf2; border-color: #f5e29e; border-top-color: var(--cat-yellow); }
        .kpi-card.kpi-bad  { background: var(--c-surface-pink); border-color: #f6bebe; border-top-color: var(--cat-coral); }
        .kpi-label { font-size: 12px; color: var(--theme-label); font-weight: 700; line-height: 1.2; letter-spacing: normal; }
        .kpi-card.kpi-good .kpi-label { color: #5cb57a; }
        .kpi-card.kpi-warn .kpi-label { color: #777777; }
        .kpi-card.kpi-bad  .kpi-label { color: #e67272; }
        .kpi-value { font-size: 24px; font-weight: 700; line-height: 1.3; letter-spacing: normal; margin: 6px 0 4px; color: var(--c-text-main); }
        .kpi-sub { font-size: 11px; color: var(--c-text-main); line-height: 1.4; letter-spacing: normal; }

        .chart-grid-2 { display: grid; grid-template-columns: repeat(auto-fit, minmax(360px, 1fr)); gap: 18px; }
        .chart-box { position: relative; height: 290px; width: 100%; }
        .chart-box-tall { height: 340px; }
        .chart-box-short { height: 220px; }

        .cat-grid { display: grid; grid-template-columns: repeat(auto-fit, minmax(220px, 1fr)); gap: 14px; }
        .cat-card { background: var(--theme-soft); border-color: var(--theme-border); }
        .cat-title { display: flex; justify-content: space-between; align-items: center; margin-bottom: 8px; }
        .cat-val { font-size: 22px; font-weight: 700; line-height: 1.3; letter-spacing: normal; color: var(--c-text-main); }
        .cat-sub { font-size: 12px; color: var(--c-text-main); margin-top: 4px; letter-spacing: normal; }
        .unit { font-size: 12px; font-weight: 500; color: var(--c-text-main); }

        .pattern-grid { display: grid; grid-template-columns: repeat(auto-fit, minmax(220px, 1fr)); gap: 14px; }
        .pattern-card {
          background: var(--theme-soft);
          border-color: var(--theme-border);
          border-left: 5px solid var(--cat-coral);
        }
        .pattern-id { font-size: 11px; font-weight: 700; color: #e67272; font-family: ui-monospace, "Cascadia Mono", Consolas, monospace; letter-spacing: normal; }
        .pattern-name { font-size: 15px; font-weight: 700; line-height: 1.3; margin: 6px 0 8px; letter-spacing: 0.05em; color: var(--c-text-main); }
        .pattern-count { font-size: 22px; font-weight: 700; line-height: 1.3; letter-spacing: normal; color: var(--c-text-main); }
        .pattern-ratio { font-size: 12px; color: var(--c-text-main); margin-top: 4px; letter-spacing: normal; }

        .privacy-callout {
          background: #f3fcf6;
          border: 1px solid #bfeccf;
          border-left: 6px solid var(--cat-green);
          color: var(--c-text-main);
          padding: 12px 18px;
          border-radius: var(--radius-card);
          font-size: 13px;
          line-height: 1.7;
          letter-spacing: 0.05em;
          margin: 0 0 18px;
          box-shadow: var(--shadow-1);
        }

        /* Tables */
        .table-wrap {
          overflow-x: auto;
          border: 1px solid var(--c-surface-gray);
          border-radius: var(--radius-card);
          box-shadow: var(--shadow-1);
        }
        table { width: 100%; border-collapse: collapse; font-size: 13px; line-height: 1.6; letter-spacing: 0.02em; color: var(--c-text-main); }
        th, td {
          padding: 10px 12px;
          border-bottom: 1px solid var(--c-surface-gray);
          border-right: 1px solid var(--c-surface-gray);
          text-align: left;
          vertical-align: top;
        }
        th:last-child, td:last-child { border-right: none; }
        tr:last-child td { border-bottom: none; }
        th { background: var(--theme-soft); font-weight: 700; color: var(--c-text-main); white-space: nowrap; }
        .table-compact th { white-space: normal; line-height: 1.35; padding: 9px 9px; font-size: 12px; }
        .table-compact td { padding: 9px 9px; font-size: 12.5px; }
        .table-compact td code { white-space: nowrap; }
        tr:nth-child(even) td { background: var(--c-surface-gray-light); }
        td.num, th.num { text-align: right; font-variant-numeric: tabular-nums; }

        code {
          font-family: ui-monospace, "Cascadia Mono", Consolas, monospace;
          background: var(--theme-soft);
          border: 1px solid var(--theme-border);
          color: var(--c-text-main);
          padding: 2px 8px;
          border-radius: 10px;
          font-size: 12.5px;
          letter-spacing: normal;
        }
        a { color: var(--c-dial-primary); font-weight: 700; }

        .badge {
          display: inline-flex;
          align-items: center;
          padding: 3px 10px;
          border-radius: var(--radius-pill);
          font-size: 11px;
          font-weight: 700;
          line-height: 1.2;
          letter-spacing: normal;
        }
        .badge-high    { background: var(--c-surface-pink); color: #e67272; border: 1px solid #f6bebe; }
        .badge-std     { background: var(--c-primary-c); color: var(--c-dial-primary); border: 1px solid var(--c-primary-a); }
        .badge-light   { background: #f3fcf6; color: #5cb57a; border: 1px solid #bfeccf; }
        .badge-mcp     { background: #faf5fc; color: #b07cc4; border: 1px solid #e6cef0; }
        .badge-skill   { background: #fefcf2; color: var(--c-text-main); border: 1px solid #f5e29e; }
        .badge-builtin { background: var(--c-surface-gray-light); color: var(--c-text-main); border: 1px solid var(--c-surface-gray); }
        .text-bad { color: #e67272; font-weight: 700; }
        .text-warn { color: var(--c-pagetheme-sub); font-weight: 700; }
        .muted { color: var(--c-text-main); font-size: 12px; letter-spacing: normal; }
        .empty-note { color: var(--c-text-main); font-style: italic; margin: 8px 0; }

        /* Advice Markdown Body (DESIGN.md Soft Pink Theme) */
        .advice-card { padding: 4px 2px; }
        .advice-meta {
          font-size: 12px;
          color: var(--c-text-main);
          letter-spacing: normal;
          margin-bottom: 16px;
          padding: 12px 16px;
          background: var(--c-surface-pink);
          border: 1px solid var(--c-surface-pink-border);
          border-left: 6px solid var(--cat-pink);
          border-radius: var(--radius-card);
          display: flex;
          align-items: center;
          gap: 8px;
          flex-wrap: wrap;
        }
        .md-body h1 {
          font-size: 20px;
          font-weight: 700;
          line-height: 1.3;
          letter-spacing: 0.08em;
          color: var(--c-text-main);
          margin: 18px 0 12px;
          padding-bottom: 8px;
          border-bottom: 2px solid var(--c-surface-pink-border);
        }
        .md-body h2 {
          font-size: 17.55px;
          font-weight: 700;
          line-height: 1.25;
          letter-spacing: 0.107em;
          color: var(--c-text-main);
          margin: 22px 0 10px;
          padding-left: 12px;
          border-left: 4px solid var(--cat-pink);
        }
        .md-body h3 {
          font-size: 15px;
          font-weight: 700;
          line-height: 1.3;
          letter-spacing: 0.08em;
          color: var(--c-pagetheme-sub);
          margin: 16px 0 8px;
          border-left: none;
          padding-left: 0;
        }
        .md-body p { margin: 8px 0 14px; }
        .md-body ul, .md-body ol { margin: 8px 0 14px 24px; }
        .md-body li { margin: 6px 0; }
        .md-body li.md-task-item { list-style: none; margin-left: -18px; }
        .md-body .md-check { display: inline-block; margin-right: 4px; font-size: 1.05em; }
        .md-body .md-check-on { color: #5cb57a; }
        .md-body .md-check-off { color: var(--c-pagetheme-sub); }
        .md-body blockquote {
          margin: 12px 0 16px;
          padding: 12px 18px;
          border: 1px solid var(--c-surface-pink-border);
          border-left: 6px solid var(--cat-pink);
          background: var(--c-surface-pink);
          color: var(--c-text-main);
          border-radius: var(--radius-card);
          font-size: 14px;
        }
        .md-body blockquote p { margin: 0; }
        .md-body pre.md-code {
          background: var(--c-surface-gray-light);
          color: var(--c-text-main);
          border: 1px solid var(--c-surface-pink-border);
          padding: 16px 20px;
          border-radius: var(--radius-card);
          overflow-x: auto;
          font-family: ui-monospace, "Cascadia Mono", Consolas, monospace;
          font-size: 13px;
          line-height: 1.6;
          letter-spacing: normal;
          margin: 12px 0 18px;
          box-shadow: var(--shadow-1);
        }
        .md-body pre.md-code code { background: transparent; border: none; padding: 0; color: inherit; }
        .md-body .diff-add { display: inline-block; min-width: 100%; background: #f3fcf6; border-left: 3px solid var(--cat-green); padding: 1px 6px; font-weight: 700; color: var(--c-text-main); }
        .md-body .diff-del { display: inline-block; min-width: 100%; background: var(--c-surface-pink); border-left: 3px solid var(--cat-coral); padding: 1px 6px; color: var(--c-text-main); }
        .md-table-wrap { overflow-x: auto; margin: 12px 0 18px; border: 1px solid var(--c-surface-gray); border-radius: var(--radius-card); box-shadow: var(--shadow-1); }

        /* Full-width Pastel Footer */
        .report-footer {
          width: 100%;
          background: var(--c-primary-c);
          border-top: 2px solid var(--c-primary-a);
          padding: 24px;
        }
        .footer-inner {
          max-width: 1200px;
          margin: 0 auto;
          font-size: 12px;
          line-height: 1.5;
          letter-spacing: normal;
          color: var(--c-text-main);
          display: flex;
          justify-content: space-between;
          flex-wrap: wrap;
          gap: 12px;
        }

        @media (max-width: 767px) {
          .hero-inner { padding: 20px; }
          .hero h1 { font-size: 20px; }
          .sec-head h2 { font-size: 20.5px; }
          body { font-size: 14px; }
          .header-meta { text-align: left; }
          .pill-row { justify-content: flex-start; }
          .chart-grid-2 { grid-template-columns: 1fr; }
        }
        @media print {
          body { background: #ffffff; }
          .hero { background: var(--c-bg); border-bottom: 2px solid var(--c-primary-a); padding: 12px 0; }
          .container { max-width: 100%; padding: 0; margin: 16px auto; }
          section.card, .sub-card, .kpi-card { break-inside: avoid; box-shadow: none; }
        }
        """;

    private const string ReportChartInitJs = """
        (function () {
          if (typeof Chart === "undefined") return;
          Chart.defaults.color = "#777777";
          Chart.defaults.font.family = '"Noto Sans JP", sans-serif';
          const PALETTE = ["#8bd0dd", "#e383a8", "#cda1dc", "#f2d36b", "#91dea9", "#f08080", "#71c6d6", "#ec7996", "#b5e5ef", "#b07cc4"];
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
                backgroundColor: "#dddddd",
                stack: "tokens",
                maxBarThickness: 56,
                yAxisID: "y"
              });
            }

            datasets.push({
              type: "line",
              label: "加重キャッシュヒット率 (%)",
              data: d.daily.map(day => day.weightedCacheHitRatePct),
              borderColor: "#5cb57a",
              backgroundColor: "#91dea9",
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
                    m.weightedCacheHitRatePct >= 60 ? "#91dea9" :
                    m.weightedCacheHitRatePct >= 40 ? "#f2d36b" : "#f08080"),
                  borderRadius: 10,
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
                    backgroundColor: "#8bd0dd",
                    borderRadius: 8,
                    stack: "calls",
                    maxBarThickness: 32
                  },
                  {
                    label: "エラー",
                    data: topTools.map(t => t.errorCount),
                    backgroundColor: "#f08080",
                    borderRadius: 8,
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
                  backgroundColor: ["#8bd0dd", "#f08080", "#cda1dc", "#e383a8"],
                  borderRadius: 10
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
