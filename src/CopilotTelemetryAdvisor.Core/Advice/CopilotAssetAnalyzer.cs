using System.Globalization;
using System.Text;
using CopilotTelemetryAdvisor.Core.Analysis;
using CopilotTelemetryAdvisor.Core.Models;
using CopilotTelemetryAdvisor.Core.Options;

namespace CopilotTelemetryAdvisor.Core.Advice;

public sealed record AssetDiagnosticsReport
{
    public int TotalAssetCount { get; init; }
    public int TotalAssetChars { get; init; }
    public int EstimatedTotalAssetTokens { get; init; }
    public int AlwaysLoadedAssetCount { get; init; }
    public int AlwaysLoadedTotalChars { get; init; }
    public int EstimatedAlwaysLoadedTokens { get; init; }
    public bool IsAlwaysLoadedTotalBloated { get; init; }
    public bool HasFullSessionTelemetrySignals { get; init; }
    public int AnalyzedSessionsCount { get; init; }
    public IReadOnlyList<AssetAuditItem> Assets { get; init; } = [];
    public IReadOnlyList<AssetBloatFinding> BloatFindings { get; init; } = [];
    public IReadOnlyList<AssetOverlapFinding> OverlapFindings { get; init; } = [];
    public IReadOnlyList<AssetAuditItem> DormantAssets { get; init; } = [];
    public IReadOnlyList<AssetAuditItem> ActiveOnDemandAssets { get; init; } = [];
    public IReadOnlyList<AssetStructureWarning> StructureWarnings { get; init; } = [];
}

public sealed record AssetAuditItem
{
    public required string RelativePath { get; init; }
    public required string Kind { get; init; }
    public required string DisplayName { get; init; }
    public string? FrontmatterName { get; init; }
    public string? Description { get; init; }
    public string? ApplyTo { get; init; }
    public int FullLengthChars { get; init; }
    public int LineCount { get; init; }
    public int EstimatedTokens { get; init; }
    public int HeadingCount { get; init; }
    public IReadOnlyList<string> Headings { get; init; } = [];
    public required string DeliveryMode { get; init; } // "always_loaded" | "conditional_auto" | "on_demand"
    public required string UsageStatus { get; init; }  // "active" | "dormant" | "always_loaded" | "conditional_auto" | "unverified"
    public int ObservedInvocations { get; init; }
    public int ObservedSessions { get; init; }
    public int ObservedErrors { get; init; }
    public IReadOnlyList<string> MatchedSignals { get; init; } = [];
    public string? DormancyHint { get; init; }
    public IReadOnlyList<string> Warnings { get; init; } = [];
}

public sealed record AssetBloatFinding
{
    public required string RelativePath { get; init; }
    public required string Severity { get; init; } // "warning" | "high"
    public int Chars { get; init; }
    public int Lines { get; init; }
    public int EstimatedTokens { get; init; }
    public required string Reason { get; init; }
}

public sealed record AssetOverlapFinding
{
    public required string FileA { get; init; }
    public required string FileB { get; init; }
    public required string OverlapKind { get; init; } // "duplicate_skill_name" | "overlapping_apply_to" | "duplicated_rules" | "high_content_similarity" | "overlapping_headings"
    public double SimilarityScore { get; init; }
    public int DuplicateCount { get; init; }
    public required string EvidenceExcerpt { get; init; }
}

public sealed record AssetStructureWarning
{
    public required string RelativePath { get; init; }
    public required string WarningCode { get; init; }
    public required string Message { get; init; }
}

/// <summary>
/// Deterministic static &amp; telemetry-backed diagnostic analyzer for GitHub Copilot customization assets:
/// detects bloated instructions/skills, duplicated/overlapping rules (English &amp; Japanese),
/// structural issues (missing SKILL.md description, overly broad applyTo), and dormant/unused Skills.
/// </summary>
public static class CopilotAssetAnalyzer
{
    private static readonly HashSet<string> BroadApplyToGlobs = new(StringComparer.OrdinalIgnoreCase)
    {
        "*", "**", "**/*", "**/*.*", "./**", "./**/*"
    };

    private static readonly HashSet<string> GenericHeadings = new(StringComparer.OrdinalIgnoreCase)
    {
        "overview", "introduction", "usage", "notes", "note", "rules", "guidelines", "steps",
        "instructions", "summary", "references", "examples", "example", "checklist",
        "概要", "手順", "ルール", "注意", "注意事項", "目的", "前提", "例", "まとめ", "チェックリスト"
    };

    public static AssetDiagnosticsReport Analyze(
        IReadOnlyList<CopilotAssetFile> assets,
        AnalysisReport report,
        AssetAuditOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(assets);
        ArgumentNullException.ThrowIfNull(report);

        var opts = options ?? new AssetAuditOptions();
        var inv = CultureInfo.InvariantCulture;

        bool hasFullSignals = report.CrossSession is not null;
        int analyzedSessions = Math.Max(report.Overall.TotalSessions, report.Selection.AnalyzedSessions);
        var signals = ResolveTelemetrySignals(report);

        var parsedAssets = new List<ParsedAsset>(assets.Count);
        var bloatFindings = new List<AssetBloatFinding>();
        var structureWarnings = new List<AssetStructureWarning>();
        var overlapFindings = new List<AssetOverlapFinding>();

        int totalChars = 0;
        int alwaysLoadedCount = 0;
        int alwaysLoadedChars = 0;

        foreach (var asset in assets)
        {
            var normalizedContent = NormalizeNewlines(asset.Content);
            var (frontmatter, body) = ParseFrontmatter(normalizedContent);

            frontmatter.TryGetValue("name", out var fmName);
            frontmatter.TryGetValue("description", out var fmDesc);
            frontmatter.TryGetValue("applyto", out var fmApplyTo);
            if (string.IsNullOrWhiteSpace(fmApplyTo))
                frontmatter.TryGetValue("apply_to", out fmApplyTo);

            var displayName = DeriveDisplayName(asset.RelativePath, asset.Kind, fmName);
            var lines = string.IsNullOrEmpty(normalizedContent) ? [] : normalizedContent.Split('\n');
            int lineCount = string.IsNullOrWhiteSpace(normalizedContent) ? 0 : lines.Length;
            int estTokens = EstimateTokens(asset.FullLengthChars);
            var headings = ExtractHeadings(body);
            var deliveryMode = ResolveDeliveryMode(asset.Kind, fmApplyTo);

            var warnings = new List<string>();

            totalChars += asset.FullLengthChars;
            if (deliveryMode == "always_loaded")
            {
                alwaysLoadedCount++;
                alwaysLoadedChars += asset.FullLengthChars;
            }

            if (string.IsNullOrWhiteSpace(normalizedContent))
            {
                warnings.Add("空ファイル");
                structureWarnings.Add(new AssetStructureWarning
                {
                    RelativePath = asset.RelativePath,
                    WarningCode = "EMPTY_ASSET_FILE",
                    Message = "ファイル内容が空です。不要であれば削除してください。"
                });
            }

            // Bloat detection
            if (deliveryMode == "always_loaded")
            {
                bool charBloat = asset.FullLengthChars >= opts.AlwaysLoadedFileWarningChars;
                bool lineBloat = lineCount >= opts.AlwaysLoadedFileWarningLines;
                if (charBloat || lineBloat)
                {
                    bool isHigh = asset.FullLengthChars >= opts.AlwaysLoadedFileWarningChars * 2 ||
                                  lineCount >= opts.AlwaysLoadedFileWarningLines * 2;
                    warnings.Add(isHigh ? "重度肥大化(常時注入)" : "肥大化(常時注入)");
                    bloatFindings.Add(new AssetBloatFinding
                    {
                        RelativePath = asset.RelativePath,
                        Severity = isHigh ? "high" : "warning",
                        Chars = asset.FullLengthChars,
                        Lines = lineCount,
                        EstimatedTokens = estTokens,
                        Reason = string.Create(inv,
                            $"常時注入ファイルが {asset.FullLengthChars:N0} 文字 / {lineCount:N0} 行（推定約 {estTokens:N0} tokens）と大きく、全ターンのコンテキスト消費と指示無視を誘発します（目安: {opts.AlwaysLoadedFileWarningChars:N0} 文字 / {opts.AlwaysLoadedFileWarningLines} 行未満）。")
                    });
                }
            }
            else
            {
                bool charBloat = asset.FullLengthChars >= opts.SkillFileWarningChars;
                bool lineBloat = lineCount >= opts.SkillFileWarningLines;
                if (charBloat || lineBloat)
                {
                    bool isHigh = asset.FullLengthChars >= opts.SkillFileWarningChars * 2 ||
                                  lineCount >= opts.SkillFileWarningLines * 2;
                    warnings.Add(isHigh ? "重度肥大化" : "肥大化");
                    bloatFindings.Add(new AssetBloatFinding
                    {
                        RelativePath = asset.RelativePath,
                        Severity = isHigh ? "high" : "warning",
                        Chars = asset.FullLengthChars,
                        Lines = lineCount,
                        EstimatedTokens = estTokens,
                        Reason = string.Create(inv,
                            $"{asset.Kind} ファイルが {asset.FullLengthChars:N0} 文字 / {lineCount:N0} 行（推定約 {estTokens:N0} tokens）に達しています（目安: {opts.SkillFileWarningChars:N0} 文字 / {opts.SkillFileWarningLines} 行未満。責務分割または参照ファイル切り出し候補）。")
                    });
                }
            }

            // Structure checks
            if (asset.Kind == "skill")
            {
                if (string.IsNullOrWhiteSpace(fmName))
                {
                    warnings.Add("name未設定");
                    structureWarnings.Add(new AssetStructureWarning
                    {
                        RelativePath = asset.RelativePath,
                        WarningCode = "MISSING_SKILL_NAME",
                        Message = "SKILL.md の YAML frontmatter に `name` が設定されていません。"
                    });
                }
                if (string.IsNullOrWhiteSpace(fmDesc) || fmDesc.Trim().Length < 12)
                {
                    warnings.Add("description不備");
                    structureWarnings.Add(new AssetStructureWarning
                    {
                        RelativePath = asset.RelativePath,
                        WarningCode = "MISSING_SKILL_DESCRIPTION",
                        Message = "SKILL.md の YAML frontmatter に十分な `description`（起動条件）がなく、Copilot が自動発火できない原因になります。"
                    });
                }
            }
            else if (asset.Kind == "instructions")
            {
                if (string.IsNullOrWhiteSpace(fmApplyTo))
                {
                    warnings.Add("applyTo未設定");
                    structureWarnings.Add(new AssetStructureWarning
                    {
                        RelativePath = asset.RelativePath,
                        WarningCode = "MISSING_APPLY_TO",
                        Message = "`.instructions.md` に `applyTo` frontmatter が未設定のため適用範囲が不明確です。"
                    });
                }
                else if (IsBroadApplyTo(fmApplyTo))
                {
                    warnings.Add("applyTo広域(**)");
                    structureWarnings.Add(new AssetStructureWarning
                    {
                        RelativePath = asset.RelativePath,
                        WarningCode = "BROAD_APPLY_TO",
                        Message = $"`applyTo: \"{fmApplyTo.Trim()}\"` が全ファイル対象となっており実質的に常時注入コストを増やしています。対象拡張子・ディレクトリへ限定してください。"
                    });
                }
            }

            var ruleLines = ExtractNormalizedRuleLines(body, opts.MinDuplicateLineLength);
            var shingles = ExtractCharNGrams(body, n: 4);
            var specificHeadings = headings
                .Select(NormalizeHeading)
                .Where(h => !string.IsNullOrEmpty(h) && !GenericHeadings.Contains(h))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            parsedAssets.Add(new ParsedAsset(
                Asset: asset,
                DisplayName: displayName,
                FrontmatterName: string.IsNullOrWhiteSpace(fmName) ? null : fmName.Trim(),
                Description: string.IsNullOrWhiteSpace(fmDesc) ? null : fmDesc.Trim(),
                ApplyTo: string.IsNullOrWhiteSpace(fmApplyTo) ? null : fmApplyTo.Trim(),
                LineCount: lineCount,
                EstimatedTokens: estTokens,
                Headings: headings,
                SpecificNormalizedHeadings: specificHeadings,
                DeliveryMode: deliveryMode,
                NormalizedRuleLines: ruleLines,
                CharShingles: shingles,
                Warnings: warnings));
        }

        // Combined always-loaded bloat check
        bool isAlwaysLoadedTotalBloated = alwaysLoadedChars >= opts.AlwaysLoadedTotalWarningChars;
        if (isAlwaysLoadedTotalBloated)
        {
            int totalAlwaysTok = EstimateTokens(alwaysLoadedChars);
            bool isHigh = alwaysLoadedChars >= opts.AlwaysLoadedTotalWarningChars * 2;
            bloatFindings.Insert(0, new AssetBloatFinding
            {
                RelativePath = "(常時注入指示書 合計)",
                Severity = isHigh ? "high" : "warning",
                Chars = alwaysLoadedChars,
                Lines = parsedAssets.Where(a => a.DeliveryMode == "always_loaded").Sum(a => a.LineCount),
                EstimatedTokens = totalAlwaysTok,
                Reason = string.Create(inv,
                    $"常時注入資産 {alwaysLoadedCount} ファイルの合計が {alwaysLoadedChars:N0} 文字（推定約 {totalAlwaysTok:N0} tokens / 毎ターン消費）に達しています（推奨上限 {opts.AlwaysLoadedTotalWarningChars:N0} 文字）。詳細手順は `applyTo` 付き `.instructions.md` や `SKILL.md` へ分離してください。")
            });
        }

        // Check coexistence of .github/copilot-instructions.md and AGENTS.md
        bool hasCopilotInstructions = parsedAssets.Any(a => a.Asset.Kind == "copilot-instructions");
        bool hasAgentsMd = parsedAssets.Any(a => a.Asset.Kind == "agents-instructions");
        if (hasCopilotInstructions && hasAgentsMd)
        {
            structureWarnings.Add(new AssetStructureWarning
            {
                RelativePath = ".github/copilot-instructions.md & AGENTS.md",
                WarningCode = "DUPLICATE_GLOBAL_INSTRUCTIONS",
                Message = "`.github/copilot-instructions.md` と `AGENTS.md` の双方が存在します。ルール二重管理・矛盾を防ぐため役割分担（または片方への集約参照）を明確にしてください。"
            });
        }

        // Pairwise duplication & overlap analysis
        var overlappingFilePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < parsedAssets.Count; i++)
        {
            for (int j = i + 1; j < parsedAssets.Count; j++)
            {
                var a = parsedAssets[i];
                var b = parsedAssets[j];

                // 1. Duplicate frontmatter skill name
                if (a.Asset.Kind == "skill" && b.Asset.Kind == "skill" &&
                    !string.IsNullOrWhiteSpace(a.FrontmatterName) &&
                    string.Equals(a.FrontmatterName, b.FrontmatterName, StringComparison.OrdinalIgnoreCase))
                {
                    overlappingFilePaths.Add(a.Asset.RelativePath);
                    overlappingFilePaths.Add(b.Asset.RelativePath);
                    overlapFindings.Add(new AssetOverlapFinding
                    {
                        FileA = a.Asset.RelativePath,
                        FileB = b.Asset.RelativePath,
                        OverlapKind = "duplicate_skill_name",
                        SimilarityScore = 1.0,
                        DuplicateCount = 1,
                        EvidenceExcerpt = $"同一の Skill 名 `name: {a.FrontmatterName}` が競合しています。"
                    });
                }

                // 2. Overlapping applyTo globs
                if (a.Asset.Kind == "instructions" && b.Asset.Kind == "instructions" &&
                    TryDescribeApplyToOverlap(a.ApplyTo, b.ApplyTo, out var applyToEvidence))
                {
                    overlappingFilePaths.Add(a.Asset.RelativePath);
                    overlappingFilePaths.Add(b.Asset.RelativePath);
                    overlapFindings.Add(new AssetOverlapFinding
                    {
                        FileA = a.Asset.RelativePath,
                        FileB = b.Asset.RelativePath,
                        OverlapKind = "overlapping_apply_to",
                        SimilarityScore = 1.0,
                        DuplicateCount = 1,
                        EvidenceExcerpt = applyToEvidence
                    });
                }

                // 3. Exact duplicated normalized rules / lines
                var sharedLines = a.NormalizedRuleLines.Keys
                    .Intersect(b.NormalizedRuleLines.Keys, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                bool hasSignificantDupLines = sharedLines.Count >= 2 ||
                    sharedLines.Any(l => l.Length >= 30 || (ContainsCjk(l) && l.Length >= 18));

                double jaccard = ComputeJaccard(a.CharShingles, b.CharShingles);
                bool hasHighSimilarity = a.CharShingles.Count >= 40 && b.CharShingles.Count >= 40 &&
                                         jaccard >= opts.OverlapSimilarityThreshold;

                if (hasSignificantDupLines)
                {
                    overlappingFilePaths.Add(a.Asset.RelativePath);
                    overlappingFilePaths.Add(b.Asset.RelativePath);
                    int unionLines = a.NormalizedRuleLines.Count + b.NormalizedRuleLines.Count - sharedLines.Count;
                    double lineJaccard = unionLines > 0 ? Math.Round((double)sharedLines.Count / unionLines, 2) : 0.0;
                    double reportedSim = Math.Max(lineJaccard, Math.Round(jaccard, 2));
                    var samples = sharedLines
                        .OrderByDescending(l => l.Length)
                        .Take(3)
                        .Select(l => TextSafety.Truncate(a.NormalizedRuleLines[l], 80, "..."))
                        .ToList();

                    overlapFindings.Add(new AssetOverlapFinding
                    {
                        FileA = a.Asset.RelativePath,
                        FileB = b.Asset.RelativePath,
                        OverlapKind = "duplicated_rules",
                        SimilarityScore = reportedSim,
                        DuplicateCount = sharedLines.Count,
                        EvidenceExcerpt = $"重複ルール行 {sharedLines.Count} 件: " + string.Join(" / ", samples.Select(s => $"「{s}」"))
                    });
                }
                else if (hasHighSimilarity)
                {
                    overlappingFilePaths.Add(a.Asset.RelativePath);
                    overlappingFilePaths.Add(b.Asset.RelativePath);
                    var sharedHeadings = a.SpecificNormalizedHeadings
                        .Intersect(b.SpecificNormalizedHeadings, StringComparer.OrdinalIgnoreCase)
                        .Take(3)
                        .ToList();
                    var extra = sharedHeadings.Count > 0
                        ? $"（共通見出し: {string.Join(", ", sharedHeadings)}）"
                        : string.Empty;

                    overlapFindings.Add(new AssetOverlapFinding
                    {
                        FileA = a.Asset.RelativePath,
                        FileB = b.Asset.RelativePath,
                        OverlapKind = "high_content_similarity",
                        SimilarityScore = Math.Round(jaccard, 2),
                        DuplicateCount = sharedHeadings.Count,
                        EvidenceExcerpt = string.Create(inv, $"本文の 4-gram 類似度 {jaccard * 100.0:F0}%{extra}")
                    });
                }
                else
                {
                    var sharedHeadings = a.SpecificNormalizedHeadings
                        .Intersect(b.SpecificNormalizedHeadings, StringComparer.OrdinalIgnoreCase)
                        .ToList();
                    if (sharedHeadings.Count >= 2)
                    {
                        overlappingFilePaths.Add(a.Asset.RelativePath);
                        overlappingFilePaths.Add(b.Asset.RelativePath);
                        overlapFindings.Add(new AssetOverlapFinding
                        {
                            FileA = a.Asset.RelativePath,
                            FileB = b.Asset.RelativePath,
                            OverlapKind = "overlapping_headings",
                            SimilarityScore = Math.Round(jaccard, 2),
                            DuplicateCount = sharedHeadings.Count,
                            EvidenceExcerpt = $"共通見出し {sharedHeadings.Count} 件: {string.Join(", ", sharedHeadings.Take(4))}"
                        });
                    }
                }
            }
        }

        // Cross-reference assets against telemetry usage signals (Dormant / Active Skill visibility)
        var auditItems = new List<AssetAuditItem>(parsedAssets.Count);
        foreach (var pa in parsedAssets)
        {
            var matched = MatchTelemetrySignals(pa, signals);
            int invocations = matched.Sum(m => m.InvocationCount);
            int maxMatchedSessions = matched.Count > 0 ? matched.Max(m => m.SessionCount) : 0;
            int sessions = analyzedSessions > 0
                ? Math.Min(analyzedSessions, maxMatchedSessions)
                : maxMatchedSessions;
            int errors = matched.Sum(m => m.ErrorCount);
            var matchedLabels = matched
                .Select(m => $"{m.SignalKind}:{m.Identifier}({m.InvocationCount})")
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(5)
                .ToList();

            string usageStatus;
            string? dormancyHint = null;
            if (pa.DeliveryMode == "always_loaded")
            {
                usageStatus = "always_loaded";
            }
            else if (pa.DeliveryMode == "conditional_auto")
            {
                usageStatus = "conditional_auto";
            }
            else if (invocations > 0)
            {
                usageStatus = "active";
            }
            else if (hasFullSignals && analyzedSessions > 0)
            {
                usageStatus = "dormant";
                pa.Warnings.Add("死蔵候補(観測0回)");
                if (pa.Asset.Kind == "skill" && (string.IsNullOrWhiteSpace(pa.Description) || pa.Description.Length < 12))
                {
                    dormancyHint = "frontmatter の `description` 未設定/不足により Copilot が自動起動できていない可能性が高い";
                }
                else if (overlappingFilePaths.Contains(pa.Asset.RelativePath))
                {
                    dormancyHint = "他の指示書・Skill と内容が重複しており統合・廃止候補";
                }
                else
                {
                    dormancyHint = string.Create(inv, $"対象期間の全 {analyzedSessions:N0} セッションで観測 0 回（起動条件の見直し・周知・または廃止候補）");
                }
            }
            else
            {
                usageStatus = "unverified";
            }

            if (overlappingFilePaths.Contains(pa.Asset.RelativePath) && !pa.Warnings.Contains("重複候補"))
            {
                pa.Warnings.Add("重複候補");
            }

            auditItems.Add(new AssetAuditItem
            {
                RelativePath = pa.Asset.RelativePath,
                Kind = pa.Asset.Kind,
                DisplayName = pa.DisplayName,
                FrontmatterName = pa.FrontmatterName,
                Description = pa.Description,
                ApplyTo = pa.ApplyTo,
                FullLengthChars = pa.Asset.FullLengthChars,
                LineCount = pa.LineCount,
                EstimatedTokens = pa.EstimatedTokens,
                HeadingCount = pa.Headings.Count,
                Headings = pa.Headings.Take(12).ToList(),
                DeliveryMode = pa.DeliveryMode,
                UsageStatus = usageStatus,
                ObservedInvocations = invocations,
                ObservedSessions = sessions,
                ObservedErrors = errors,
                MatchedSignals = matchedLabels,
                DormancyHint = dormancyHint,
                Warnings = pa.Warnings.ToList()
            });
        }

        var orderedOverlaps = overlapFindings
            .OrderByDescending(o => o.OverlapKind is "duplicate_skill_name" or "overlapping_apply_to" ? 2 : o.OverlapKind == "duplicated_rules" ? 1 : 0)
            .ThenByDescending(o => o.SimilarityScore)
            .ThenByDescending(o => o.DuplicateCount)
            .Take(20)
            .ToList();

        var dormantAssets = auditItems
            .Where(a => a.UsageStatus == "dormant")
            .OrderByDescending(a => a.FullLengthChars)
            .ThenBy(a => a.RelativePath, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var activeOnDemand = auditItems
            .Where(a => a.UsageStatus == "active")
            .OrderByDescending(a => a.ObservedSessions)
            .ThenByDescending(a => a.ObservedInvocations)
            .ThenBy(a => a.RelativePath, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new AssetDiagnosticsReport
        {
            TotalAssetCount = assets.Count,
            TotalAssetChars = totalChars,
            EstimatedTotalAssetTokens = EstimateTokens(totalChars),
            AlwaysLoadedAssetCount = alwaysLoadedCount,
            AlwaysLoadedTotalChars = alwaysLoadedChars,
            EstimatedAlwaysLoadedTokens = EstimateTokens(alwaysLoadedChars),
            IsAlwaysLoadedTotalBloated = isAlwaysLoadedTotalBloated,
            HasFullSessionTelemetrySignals = hasFullSignals,
            AnalyzedSessionsCount = analyzedSessions,
            Assets = auditItems,
            BloatFindings = bloatFindings,
            OverlapFindings = orderedOverlaps,
            DormantAssets = dormantAssets,
            ActiveOnDemandAssets = activeOnDemand,
            StructureWarnings = structureWarnings
        };
    }

    private static IReadOnlyList<ObservedAssetSignal> ResolveTelemetrySignals(AnalysisReport report)
    {
        if (report.CrossSession?.ObservedAssetSignals is { } crossSignals)
            return crossSignals;

        // Graceful fallback for legacy AnalysisReport JSON (without CrossSession)
        var fallback = new Dictionary<string, (string Id, string Kind, int Count, HashSet<string> Sessions, int Errors)>(StringComparer.OrdinalIgnoreCase);

        void Add(string id, string kind, int count, string? sessionId, int errors)
        {
            var key = $"{kind}\0{id}";
            if (!fallback.TryGetValue(key, out var item))
                item = (id, kind, 0, new HashSet<string>(StringComparer.Ordinal), 0);
            item.Count += count;
            item.Errors += errors;
            if (!string.IsNullOrEmpty(sessionId))
                item.Sessions.Add(sessionId);
            fallback[key] = item;
        }

        foreach (var ft in report.TopFailedTools)
        {
            if (ToolClassifier.ClassifyTool(ft.ToolName) == ToolClassifier.CategorySkill)
            {
                var slug = CrossSessionSignalExtractor.ExtractSkillSlugFromToolName(ft.ToolName) ?? ft.ToolName;
                Add(slug, "skill_tool", ft.TotalCalls, null, ft.ErrorCount);
            }
        }

        foreach (var sess in report.InefficientSessions)
        {
            foreach (var ft in sess.FailedTools)
            {
                if (!string.IsNullOrWhiteSpace(ft.ArgumentsExcerpt))
                {
                    foreach (var p in CrossSessionSignalExtractor.ExtractAssetPaths(ft.ArgumentsExcerpt))
                    {
                        Add(p, "file_read", 1, sess.SessionId, 1);
                    }
                }
            }
        }

        return fallback.Values
            .Select(v => new ObservedAssetSignal
            {
                Identifier = v.Id,
                SignalKind = v.Kind,
                InvocationCount = v.Count,
                SessionCount = Math.Max(v.Sessions.Count, v.Count > 0 ? 1 : 0),
                ErrorCount = v.Errors
            })
            .ToList();
    }

    private static List<ObservedAssetSignal> MatchTelemetrySignals(
        ParsedAsset asset,
        IReadOnlyList<ObservedAssetSignal> signals)
    {
        if (signals.Count == 0)
            return [];

        var relPath = asset.Asset.RelativePath.Replace('\\', '/');
        var pathSuffixes = BuildPathMatchSuffixes(relPath);
        var slugs = BuildSlugMatchKeys(asset);

        var matched = new List<ObservedAssetSignal>();
        foreach (var sig in signals)
        {
            var id = sig.Identifier.Trim();
            if (string.IsNullOrEmpty(id)) continue;

            bool isMatch = sig.SignalKind switch
            {
                "file_read" or "path_mention" => MatchesAssetPath(id, relPath, pathSuffixes),
                "skill_tool" => asset.Asset.Kind == "skill" && MatchesSlug(id, slugs),
                "slash_command" => (asset.Asset.Kind is "skill" or "prompt-file" or "custom-agent") &&
                                   MatchesSlug(id.TrimStart('/'), slugs),
                "agent_mention" => asset.Asset.Kind == "custom-agent" &&
                                   MatchesSlug(id.TrimStart('@'), slugs),
                _ => false
            };

            if (isMatch)
            {
                matched.Add(sig);
            }
        }

        return matched;
    }

    private static List<string> BuildPathMatchSuffixes(string relPath)
    {
        var suffixes = new List<string> { relPath };
        if (relPath.StartsWith(".github/", StringComparison.OrdinalIgnoreCase))
            suffixes.Add(relPath[".github/".Length..]);
        if (relPath.StartsWith(".agents/", StringComparison.OrdinalIgnoreCase))
            suffixes.Add(relPath[".agents/".Length..]);

        // For nested skills (e.g. .github/skills/dotnet-test/SKILL.md -> dotnet-test/SKILL.md)
        var parts = relPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2 && parts[^1].Equals("SKILL.md", StringComparison.OrdinalIgnoreCase))
        {
            suffixes.Add($"{parts[^2]}/{parts[^1]}");
        }
        else if (parts.Length >= 1 &&
                 (parts[^1].EndsWith(".prompt.md", StringComparison.OrdinalIgnoreCase) ||
                  parts[^1].EndsWith(".agent.md", StringComparison.OrdinalIgnoreCase) ||
                  parts[^1].EndsWith(".instructions.md", StringComparison.OrdinalIgnoreCase)))
        {
            suffixes.Add(parts[^1]);
        }

        return suffixes;
    }

    private static bool MatchesAssetPath(string signalPath, string relPath, List<string> suffixes)
    {
        var norm = CrossSessionSignalExtractor.NormalizeExtractedAssetPath(signalPath);
        if (norm.Equals(relPath, StringComparison.OrdinalIgnoreCase))
            return true;

        foreach (var suffix in suffixes)
        {
            if (norm.Equals(suffix, StringComparison.OrdinalIgnoreCase) ||
                norm.EndsWith("/" + suffix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static HashSet<string> BuildSlugMatchKeys(ParsedAsset asset)
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddSlug(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return;
            var norm = NormalizeSlug(raw);
            if (!string.IsNullOrEmpty(norm))
                keys.Add(norm);
        }

        AddSlug(asset.FrontmatterName);
        AddSlug(asset.DisplayName);

        var relPath = asset.Asset.RelativePath.Replace('\\', '/');
        var parts = relPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (asset.Asset.Kind == "skill" && parts.Length >= 2)
        {
            AddSlug(parts[^2]);
        }
        else if (parts.Length >= 1)
        {
            var fileName = parts[^1];
            AddSlug(StripKnownAssetSuffix(fileName));
        }

        return keys;
    }

    private static bool MatchesSlug(string candidate, HashSet<string> targetSlugs)
    {
        if (targetSlugs.Count == 0 || string.IsNullOrWhiteSpace(candidate))
            return false;

        var norm = NormalizeSlug(candidate);
        if (targetSlugs.Contains(norm))
            return true;

        var stripped = CrossSessionSignalExtractor.ExtractSkillSlugFromToolName(candidate);
        if (!string.IsNullOrEmpty(stripped) && targetSlugs.Contains(NormalizeSlug(stripped)))
            return true;

        return false;
    }

    private static string NormalizeSlug(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (char ch in value.Trim().ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(ch))
                sb.Append(ch);
            else if (ch is '-' or '_' or ' ' or '.')
                sb.Append('-');
        }
        // Collapse repeated hyphens
        var collapsed = sb.ToString();
        while (collapsed.Contains("--", StringComparison.Ordinal))
            collapsed = collapsed.Replace("--", "-", StringComparison.Ordinal);
        return collapsed.Trim('-');
    }

    internal static (Dictionary<string, string> Frontmatter, string Body) ParseFrontmatter(string normalizedContent)
    {
        var fm = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(normalizedContent))
            return (fm, string.Empty);

        var text = normalizedContent.TrimStart('\uFEFF');
        var lines = text.Split('\n');
        if (lines.Length < 3 || lines[0].Trim() != "---")
            return (fm, text);

        int closeIdx = -1;
        for (int i = 1; i < lines.Length; i++)
        {
            var trimmed = lines[i].Trim();
            if (trimmed is "---" or "...")
            {
                closeIdx = i;
                break;
            }
        }

        if (closeIdx < 0)
            return (fm, text);

        string? currentKey = null;
        var multilineBuf = new List<string>();
        bool isBlockScalar = false;

        void FlushCurrent()
        {
            if (currentKey is null) return;
            var joined = string.Join(" ", multilineBuf.Select(l => l.Trim()).Where(l => l.Length > 0));
            if (!string.IsNullOrEmpty(joined))
                fm[currentKey] = StripWrappingQuotes(joined);
            currentKey = null;
            multilineBuf.Clear();
            isBlockScalar = false;
        }

        for (int i = 1; i < closeIdx; i++)
        {
            var rawLine = lines[i];
            if (currentKey is not null && (rawLine.StartsWith(' ') || rawLine.StartsWith('\t') || (isBlockScalar && string.IsNullOrWhiteSpace(rawLine))))
            {
                if (!string.IsNullOrWhiteSpace(rawLine))
                    multilineBuf.Add(rawLine);
                continue;
            }

            FlushCurrent();

            var trimmed = rawLine.Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith('#'))
                continue;

            int colon = trimmed.IndexOf(':');
            if (colon <= 0)
                continue;

            var key = trimmed[..colon].Trim();
            var val = trimmed[(colon + 1)..].Trim();

            if (val is "|" or ">" or "|-" or ">-" or "|+" or ">+")
            {
                currentKey = key;
                isBlockScalar = true;
            }
            else if (string.IsNullOrEmpty(val))
            {
                currentKey = key;
                isBlockScalar = false;
            }
            else
            {
                fm[key] = StripWrappingQuotes(val);
            }
        }

        FlushCurrent();

        var body = closeIdx + 1 < lines.Length
            ? string.Join('\n', lines[(closeIdx + 1)..])
            : string.Empty;

        return (fm, body);
    }

    private static string StripWrappingQuotes(string val)
    {
        var t = val.Trim();
        if (t.Length >= 2 &&
            ((t.StartsWith('"') && t.EndsWith('"')) || (t.StartsWith('\'') && t.EndsWith('\''))))
        {
            return t[1..^1].Trim();
        }
        return t;
    }

    private static string DeriveDisplayName(string relativePath, string kind, string? frontmatterName)
    {
        if (!string.IsNullOrWhiteSpace(frontmatterName))
            return frontmatterName.Trim();

        var norm = relativePath.Replace('\\', '/');
        var parts = norm.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (kind == "skill" && parts.Length >= 2 && parts[^1].Equals("SKILL.md", StringComparison.OrdinalIgnoreCase))
            return parts[^2];

        return parts.Length > 0 ? StripKnownAssetSuffix(parts[^1]) : relativePath;
    }

    private static string StripKnownAssetSuffix(string fileName)
    {
        string[] suffixes = [".instructions.md", ".prompt.md", ".agent.md", ".md"];
        foreach (var s in suffixes)
        {
            if (fileName.EndsWith(s, StringComparison.OrdinalIgnoreCase) && fileName.Length > s.Length)
                return fileName[..^s.Length];
        }
        return fileName;
    }

    private static string ResolveDeliveryMode(string kind, string? applyTo)
    {
        if (kind is "copilot-instructions" or "agents-instructions")
            return "always_loaded";

        if (kind == "instructions")
            return string.IsNullOrWhiteSpace(applyTo) || IsBroadApplyTo(applyTo) ? "always_loaded" : "conditional_auto";

        return "on_demand";
    }

    private static bool IsBroadApplyTo(string? applyTo)
    {
        if (string.IsNullOrWhiteSpace(applyTo))
            return false;

        foreach (var part in applyTo.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var cleaned = StripWrappingQuotes(part);
            if (BroadApplyToGlobs.Contains(cleaned))
                return true;
        }

        return false;
    }

    private static bool TryDescribeApplyToOverlap(string? applyToA, string? applyToB, out string evidence)
    {
        evidence = string.Empty;
        if (string.IsNullOrWhiteSpace(applyToA) || string.IsNullOrWhiteSpace(applyToB))
            return false;

        var globsA = applyToA.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(StripWrappingQuotes)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var globsB = applyToB.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(StripWrappingQuotes)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var exact = globsA.Intersect(globsB, StringComparer.OrdinalIgnoreCase).ToList();
        if (exact.Count > 0)
        {
            evidence = $"同一の `applyTo` パターン重複: {string.Join(", ", exact.Select(g => $"`{g}`"))}";
            return true;
        }

        if (globsA.Any(BroadApplyToGlobs.Contains) || globsB.Any(BroadApplyToGlobs.Contains))
        {
            evidence = $"広域 `applyTo` (`{applyToA}` vs `{applyToB}`) により適用対象が重複しています。";
            return true;
        }

        return false;
    }

    private static List<string> ExtractHeadings(string body)
    {
        var headings = new List<string>();
        bool inCodeFence = false;
        foreach (var rawLine in body.Split('\n'))
        {
            var trimmed = rawLine.Trim();
            if (trimmed.StartsWith("```", StringComparison.Ordinal) || trimmed.StartsWith("~~~", StringComparison.Ordinal))
            {
                inCodeFence = !inCodeFence;
                continue;
            }
            if (inCodeFence) continue;

            if (trimmed.StartsWith('#'))
            {
                int level = 0;
                while (level < trimmed.Length && trimmed[level] == '#') level++;
                if (level is >= 1 and <= 3 && level < trimmed.Length && char.IsWhiteSpace(trimmed[level]))
                {
                    var title = trimmed[level..].Trim();
                    if (!string.IsNullOrEmpty(title))
                        headings.Add(title);
                }
            }
        }
        return headings;
    }

    private static string NormalizeHeading(string heading)
    {
        var trimmed = heading.Trim();
        // Strip leading section numbering like "1. ", "2.1 ", "#1: "
        int idx = 0;
        while (idx < trimmed.Length && (char.IsDigit(trimmed[idx]) || trimmed[idx] is '.' or ')' or ':' or '#' or ' '))
            idx++;
        return trimmed[idx..].Trim().ToLowerInvariant();
    }

    private static Dictionary<string, string> ExtractNormalizedRuleLines(string body, int minAsciiLength)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        bool inCodeFence = false;
        int minCjkLen = Math.Max(10, Math.Min(14, minAsciiLength));

        foreach (var rawLine in body.Split('\n'))
        {
            var trimmed = rawLine.Trim();
            if (trimmed.StartsWith("```", StringComparison.Ordinal) || trimmed.StartsWith("~~~", StringComparison.Ordinal))
            {
                inCodeFence = !inCodeFence;
                continue;
            }
            if (inCodeFence || string.IsNullOrEmpty(trimmed)) continue;
            if (trimmed.StartsWith('#') || trimmed.StartsWith('|') || trimmed is "---" or "***" or "___") continue;

            var cleaned = StripListPrefix(trimmed);
            var normalized = NormalizeRuleText(cleaned);
            int requiredLen = ContainsCjk(normalized) ? minCjkLen : Math.Max(12, minAsciiLength);
            if (normalized.Length >= requiredLen)
            {
                map.TryAdd(normalized, cleaned);
            }
        }

        return map;
    }

    private static string StripListPrefix(string line)
    {
        var s = line.TrimStart();
        if (s.StartsWith("- [ ] ", StringComparison.Ordinal) || s.StartsWith("- [x] ", StringComparison.OrdinalIgnoreCase))
            return s[6..].Trim();
        if (s.Length >= 2 && (s[0] is '-' or '*' or '+' or '・') && char.IsWhiteSpace(s[1]))
            return s[2..].Trim();

        // Ordered list "1. " or "1) "
        int i = 0;
        while (i < s.Length && char.IsDigit(s[i])) i++;
        if (i > 0 && i + 1 < s.Length && (s[i] is '.' or ')') && char.IsWhiteSpace(s[i + 1]))
            return s[(i + 2)..].Trim();

        return s;
    }

    private static string NormalizeRuleText(string text)
    {
        var sb = new StringBuilder(text.Length);
        bool prevSpace = false;
        foreach (char ch in text.ToLowerInvariant())
        {
            if (ch is '`' or '*' or '_')
                continue;
            if (char.IsWhiteSpace(ch))
            {
                if (!prevSpace)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }
            }
            else
            {
                sb.Append(ch);
                prevSpace = false;
            }
        }
        return sb.ToString().Trim();
    }

    private static HashSet<string> ExtractCharNGrams(string body, int n)
    {
        var sb = new StringBuilder(body.Length);
        bool inCodeFence = false;
        foreach (var rawLine in body.Split('\n'))
        {
            var trimmed = rawLine.Trim();
            if (trimmed.StartsWith("```", StringComparison.Ordinal) || trimmed.StartsWith("~~~", StringComparison.Ordinal))
            {
                inCodeFence = !inCodeFence;
                continue;
            }
            if (inCodeFence) continue;

            foreach (char ch in trimmed.ToLowerInvariant())
            {
                if (char.IsLetterOrDigit(ch))
                    sb.Append(ch);
            }
        }

        var compact = sb.ToString();
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (compact.Length < n)
            return set;

        // Cap at 4000 chars per file to keep pairwise comparison O(1) bounded even for huge files
        int limit = Math.Min(compact.Length, 4000);
        for (int i = 0; i <= limit - n; i++)
        {
            set.Add(compact.Substring(i, n));
        }

        return set;
    }

    private static double ComputeJaccard(HashSet<string> a, HashSet<string> b)
    {
        if (a.Count == 0 || b.Count == 0)
            return 0.0;

        int intersect = 0;
        var (smaller, larger) = a.Count <= b.Count ? (a, b) : (b, a);
        foreach (var item in smaller)
        {
            if (larger.Contains(item))
                intersect++;
        }

        int union = a.Count + b.Count - intersect;
        return union > 0 ? (double)intersect / union : 0.0;
    }

    private static bool ContainsCjk(string text)
    {
        foreach (char ch in text)
        {
            if ((ch >= '\u3040' && ch <= '\u30FF') || // Hiragana & Katakana
                (ch >= '\u4E00' && ch <= '\u9FFF') || // CJK Unified Ideographs
                (ch >= '\uFF66' && ch <= '\uFF9D'))   // Halfwidth Katakana
            {
                return true;
            }
        }
        return false;
    }

    private static string NormalizeNewlines(string content) =>
        content.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');

    private static int EstimateTokens(int chars) => (int)Math.Ceiling(chars / 2.5);

    private sealed record ParsedAsset(
        CopilotAssetFile Asset,
        string DisplayName,
        string? FrontmatterName,
        string? Description,
        string? ApplyTo,
        int LineCount,
        int EstimatedTokens,
        IReadOnlyList<string> Headings,
        HashSet<string> SpecificNormalizedHeadings,
        string DeliveryMode,
        Dictionary<string, string> NormalizedRuleLines,
        HashSet<string> CharShingles,
        List<string> Warnings);
}
