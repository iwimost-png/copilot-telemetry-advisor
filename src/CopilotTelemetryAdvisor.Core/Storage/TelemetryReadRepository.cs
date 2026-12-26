using System.Globalization;
using System.Text;
using CopilotTelemetryAdvisor.Core.Analysis;
using CopilotTelemetryAdvisor.Core.Models;
using CopilotTelemetryAdvisor.Core.Options;
using CopilotTelemetryAdvisor.Core.Security;
using Microsoft.Data.Sqlite;

namespace CopilotTelemetryAdvisor.Core.Storage;

/// <summary>
/// Strictly read-only SQLite query repository (Mode=ReadOnly + PRAGMA query_only=ON)
/// used by single-file HTML report generation (Part A) and the local Web UI (Part B)
/// so reads never contend with background ingest or purge writers under WAL mode.
/// </summary>
public sealed class TelemetryReadRepository
{
    private readonly string _dbPath;
    private readonly string _connectionString;

    public TelemetryReadRepository(string dbPath)
    {
        if (string.IsNullOrWhiteSpace(dbPath))
            throw new ArgumentException("Database path cannot be empty.", nameof(dbPath));

        _dbPath = Path.GetFullPath(dbPath);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _dbPath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = true
        }.ToString();
    }

    public string DbPath => _dbPath;
    internal string ConnectionString => _connectionString;

    public async Task<SqliteConnection> OpenReadOnlyConnectionAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(_dbPath))
            throw new FileNotFoundException($"SQLite database file not found: {_dbPath}", _dbPath);

        var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(cancellationToken);

        using var pragma = conn.CreateCommand();
        pragma.CommandText = """
            PRAGMA query_only = ON;
            PRAGMA busy_timeout = 5000;
            """;
        await pragma.ExecuteNonQueryAsync(cancellationToken);

        return conn;
    }

    public async Task<WebMetadataResponse> GetMetadataAsync(
        CancellationToken cancellationToken = default,
        IReadOnlyList<string>? allowedRepositories = null)
    {
        await using var conn = await OpenReadOnlyConnectionAsync(cancellationToken);

        string journalMode = "unknown";
        using (var jmCmd = conn.CreateCommand())
        {
            jmCmd.CommandText = "PRAGMA journal_mode;";
            journalMode = (string?)await jmCmd.ExecuteScalarAsync(cancellationToken) ?? "unknown";
        }

        int trackedFiles = 0;
        int totalSessions = 0;
        int totalSpans = 0;
        int totalChatSpans = 0;
        int totalToolCalls = 0;
        int totalToolErrors = 0;
        string? earliestSpanUtc = null;
        string? latestSpanUtc = null;
        long totalChatIn = 0;
        long totalChatOut = 0;
        long totalChatCacheRead = 0;
        long totalChatCacheCreate = 0;

        using (var cmd = conn.CreateCommand())
        {
            // Token/cache totals strictly come from v_chat_spans (operation_name = 'chat')
            cmd.CommandText = """
                SELECT
                    (SELECT COUNT(*) FROM ingest_files),
                    (SELECT COUNT(*) FROM sessions),
                    (SELECT COUNT(*) FROM spans),
                    (SELECT COUNT(*) FROM v_chat_spans),
                    (SELECT COUNT(*) FROM tool_calls),
                    (SELECT COALESCE(SUM(is_error), 0) FROM tool_calls),
                    (SELECT MIN(start_time_utc) FROM spans),
                    (SELECT MAX(start_time_utc) FROM spans),
                    (SELECT COALESCE(SUM(input_tokens), 0) FROM v_chat_spans),
                    (SELECT COALESCE(SUM(output_tokens), 0) FROM v_chat_spans),
                    (SELECT COALESCE(SUM(cache_read_input_tokens), 0) FROM v_chat_spans),
                    (SELECT COALESCE(SUM(cache_creation_input_tokens), 0) FROM v_chat_spans);
                """;
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                trackedFiles = reader.GetInt32(0);
                totalSessions = reader.GetInt32(1);
                totalSpans = reader.GetInt32(2);
                totalChatSpans = reader.GetInt32(3);
                totalToolCalls = reader.GetInt32(4);
                totalToolErrors = reader.GetInt32(5);
                earliestSpanUtc = reader.IsDBNull(6) ? null : reader.GetString(6);
                latestSpanUtc = reader.IsDBNull(7) ? null : reader.GetString(7);
                totalChatIn = reader.GetInt64(8);
                totalChatOut = reader.GetInt64(9);
                totalChatCacheRead = reader.GetInt64(10);
                totalChatCacheCreate = reader.GetInt64(11);
            }
        }

        var clients = new List<ClientCountStat>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT source_client, COUNT(*)
                FROM sessions
                GROUP BY source_client
                ORDER BY COUNT(*) DESC, source_client ASC;
                """;
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                clients.Add(new ClientCountStat(reader.GetString(0), reader.GetInt32(1)));
            }
        }

        var availableModels = new List<string>();
        var topModels = new List<ModelCountStat>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT effective_model, COUNT(*), SUM(input_tokens), SUM(cache_read_input_tokens)
                FROM v_chat_spans
                GROUP BY effective_model
                ORDER BY SUM(input_tokens) DESC, COUNT(*) DESC, effective_model ASC;
                """;
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var model = reader.GetString(0);
                var turns = reader.GetInt32(1);
                var inTok = reader.GetInt64(2);
                var cacheRead = reader.GetInt64(3);
                availableModels.Add(model);
                if (topModels.Count < 10)
                {
                    topModels.Add(new ModelCountStat(
                        Model: model,
                        ChatTurns: turns,
                        InputTokens: inTok,
                        CacheReadInputTokens: cacheRead,
                        WeightedCacheHitRatePct: MetricsCalculator.ComputeWeightedCacheHitRatePct(cacheRead, inTok)));
                }
            }
        }

        var repoSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT DISTINCT attributes_json FROM spans WHERE attributes_json IS NOT NULL;";
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var repo = ToolClassifier.ExtractRepository(reader.GetString(0));
                if (!string.IsNullOrEmpty(repo) &&
                    ToolClassifier.MatchesAllowedRepositories(repo, allowedRepositories))
                {
                    repoSet.Add(repo);
                }
            }
        }

        long dbSize = File.Exists(_dbPath) ? new FileInfo(_dbPath).Length : 0;
        var walPath = _dbPath + "-wal";
        long walSize = File.Exists(walPath) ? new FileInfo(walPath).Length : 0;

        var stats = new DatabaseStats
        {
            DbPath = _dbPath,
            DbSizeBytes = dbSize,
            WalSizeBytes = walSize,
            JournalMode = journalMode,
            TrackedIngestFiles = trackedFiles,
            TotalSessions = totalSessions,
            TotalSpans = totalSpans,
            TotalChatSpans = totalChatSpans,
            TotalToolCalls = totalToolCalls,
            TotalToolErrors = totalToolErrors,
            EarliestSpanUtc = earliestSpanUtc,
            LatestSpanUtc = latestSpanUtc,
            TotalChatInputTokens = totalChatIn,
            TotalChatOutputTokens = totalChatOut,
            TotalChatCacheReadTokens = totalChatCacheRead,
            TotalChatCacheCreationTokens = totalChatCacheCreate,
            WeightedCacheHitRatePct = MetricsCalculator.ComputeWeightedCacheHitRatePct(totalChatCacheRead, totalChatIn),
            Clients = clients,
            TopModels = topModels
        };

        return new WebMetadataResponse
        {
            Stats = stats,
            AvailableModels = availableModels.OrderBy(m => m, StringComparer.OrdinalIgnoreCase).ToList(),
            AvailableClients = clients.Select(c => c.SourceClient).OrderBy(c => c, StringComparer.OrdinalIgnoreCase).ToList(),
            AvailableRepositories = repoSet.OrderBy(r => r, StringComparer.OrdinalIgnoreCase).ToList()
        };
    }

    public async Task<TeamHtmlReportModel> GetTeamReportModelAsync(
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        AnalysisOptions? analysisOptions = null,
        string? adviceMarkdown = null,
        string? adviceSourceName = null,
        CancellationToken cancellationToken = default,
        TeamHtmlRuleAttributionSummary? ruleAttribution = null)
    {
        var overview = await GetOverviewAsync(
            new TelemetryQueryFilter { FromUtc = fromUtc, ToUtc = toUtc },
            analysisOptions,
            cancellationToken);

        var safeAdvice = string.IsNullOrWhiteSpace(adviceMarkdown)
            ? null
            : SecretRedactor.Redact(adviceMarkdown);

        return new TeamHtmlReportModel
        {
            GeneratedAtUtc = TelemetryRepository.FormatUtc(DateTimeOffset.UtcNow),
            FromUtc = overview.FromUtc,
            ToUtc = overview.ToUtc,
            Overall = overview.Overall,
            ChatErrorCount = overview.ChatErrorCount,
            ChatErrorRatePct = overview.ChatErrorRatePct,
            ToolErrorRatePct = overview.ToolErrorRatePct,
            Daily = overview.Daily,
            Models = overview.Models,
            Clients = overview.Clients,
            Tools = overview.Tools,
            ToolCategories = overview.ToolCategories,
            AnalyzedSessions = overview.AnalyzedSessions,
            FlaggedSessions = overview.FlaggedSessions,
            FlaggedSessionRatioPct = overview.FlaggedSessionRatioPct,
            AnomalyPatterns = overview.AnomalyPatterns,
            AdviceMarkdown = safeAdvice,
            AdviceSourceName = string.IsNullOrWhiteSpace(adviceSourceName) ? null : Path.GetFileName(adviceSourceName),
            RuleAttribution = ruleAttribution
        };
    }

    public async Task<(string FromUtc, string ToUtc, IReadOnlyList<SessionAnalysisData> Sessions)> GetSessionsForRuleAttributionAsync(
        TelemetryQueryFilter filter,
        CancellationToken cancellationToken = default)
    {
        var loaded = await LoadFilteredSessionsAsync(filter, cancellationToken);
        var (fromStr, toStr) = ResolveDisplayBounds(filter, loaded);
        var sessions = loaded
            .Select(s => s.ToAnalysisData())
            .ToList();
        return (fromStr, toStr, sessions);
    }

    public async Task<OverviewResponse> GetOverviewAsync(
        TelemetryQueryFilter filter,
        AnalysisOptions? analysisOptions = null,
        CancellationToken cancellationToken = default)
    {
        var options = analysisOptions ?? new AnalysisOptions();
        var effectiveFilter = ApplyAllowedRepositories(filter, options);
        var loaded = await LoadFilteredSessionsAsync(effectiveFilter, cancellationToken);
        var (fromStr, toStr) = ResolveDisplayBounds(filter, loaded);

        int totalChatTurns = 0;
        int chatErrorCount = 0;
        int totalToolCalls = 0;
        int totalToolErrors = 0;
        long totalInput = 0;
        long totalOutput = 0;
        long totalCacheRead = 0;
        long totalCacheCreate = 0;
        long totalChatDurationMs = 0;
        long totalToolDurationMs = 0;

        var dailyBuckets = new Dictionary<string, DailyAccumulator>(StringComparer.Ordinal);
        var modelBuckets = new Dictionary<string, ModelAccumulator>(StringComparer.OrdinalIgnoreCase);
        var clientBuckets = new Dictionary<string, ClientAccumulator>(StringComparer.OrdinalIgnoreCase);
        var toolBuckets = new Dictionary<string, ToolAccumulator>(StringComparer.OrdinalIgnoreCase);

        var evaluator = new SessionAnalyzer(options);
        var patternSessionCounts = SessionAnalyzer.CanonicalAnomalyPatterns
            .ToDictionary(p => p.RuleId, _ => 0, StringComparer.Ordinal);
        int flaggedSessions = 0;

        foreach (var sess in loaded)
        {
            if (!clientBuckets.TryGetValue(sess.SourceClient, out var cAcc))
            {
                cAcc = new ClientAccumulator(sess.SourceClient);
                clientBuckets[sess.SourceClient] = cAcc;
            }
            cAcc.SessionCount++;

            // Strictly iterate v_chat_spans records (operation_name = 'chat') to prevent invoke_agent double-counting.
            foreach (var chat in sess.ChatSpans)
            {
                totalChatTurns++;
                if (string.Equals(chat.StatusCode, "ERROR", StringComparison.OrdinalIgnoreCase))
                    chatErrorCount++;

                totalInput += chat.Record.InputTokens;
                totalOutput += chat.Record.OutputTokens;
                totalCacheRead += chat.Record.CacheReadInputTokens;
                totalCacheCreate += chat.Record.CacheCreationInputTokens;
                totalChatDurationMs += Math.Max(0, chat.Record.DurationMs);

                cAcc.ChatTurns++;
                cAcc.InputTokens += chat.Record.InputTokens;
                cAcc.OutputTokens += chat.Record.OutputTokens;
                cAcc.CacheReadInputTokens += chat.Record.CacheReadInputTokens;

                if (!modelBuckets.TryGetValue(chat.Record.EffectiveModel, out var mAcc))
                {
                    mAcc = new ModelAccumulator(chat.Record.EffectiveModel);
                    modelBuckets[chat.Record.EffectiveModel] = mAcc;
                }
                mAcc.ChatTurns++;
                mAcc.SessionIds.Add(sess.SessionId);
                mAcc.InputTokens += chat.Record.InputTokens;
                mAcc.OutputTokens += chat.Record.OutputTokens;
                mAcc.CacheReadInputTokens += chat.Record.CacheReadInputTokens;
                mAcc.CacheCreationInputTokens += chat.Record.CacheCreationInputTokens;
                mAcc.DurationsMs.Add(Math.Max(0, chat.Record.DurationMs));

                var dateKey = ExtractDateKey(chat.Record.StartTimeUtc);
                if (!dailyBuckets.TryGetValue(dateKey, out var dAcc))
                {
                    dAcc = new DailyAccumulator(dateKey);
                    dailyBuckets[dateKey] = dAcc;
                }
                dAcc.ChatTurns++;
                dAcc.InputTokens += chat.Record.InputTokens;
                dAcc.OutputTokens += chat.Record.OutputTokens;
                dAcc.CacheReadInputTokens += chat.Record.CacheReadInputTokens;
                dAcc.ModelInputTokens.TryGetValue(mAcc.Model, out var existingModelTok);
                dAcc.ModelInputTokens[mAcc.Model] = existingModelTok + chat.Record.InputTokens;
            }

            foreach (var tc in sess.ToolCalls)
            {
                totalToolCalls++;
                var dur = Math.Max(0, tc.Record.DurationMs);
                totalToolDurationMs += dur;
                cAcc.ToolCalls++;
                if (tc.Record.IsError)
                {
                    totalToolErrors++;
                    cAcc.ToolErrors++;
                }

                if (!toolBuckets.TryGetValue(tc.Record.ToolName, out var tAcc))
                {
                    tAcc = new ToolAccumulator(tc.Record.ToolName, tc.Category);
                    toolBuckets[tc.Record.ToolName] = tAcc;
                }
                else if (tAcc.Category == ToolClassifier.CategoryBuiltIn && tc.Category != ToolClassifier.CategoryBuiltIn)
                {
                    tAcc.Category = tc.Category;
                }

                tAcc.TotalCalls++;
                tAcc.TotalDurationMs += dur;
                if (tc.Record.IsError) tAcc.ErrorCount++;
            }

            var evaluated = evaluator.EvaluateSession(sess.ToAnalysisData());
            if (evaluated.InefficiencyScore > 0)
            {
                flaggedSessions++;
                foreach (var rule in evaluated.TriggeredRules)
                {
                    if (patternSessionCounts.ContainsKey(rule.RuleId))
                        patternSessionCounts[rule.RuleId]++;
                }
            }
        }

        var overall = new OverallMetrics
        {
            TotalSessions = loaded.Count,
            TotalChatTurns = totalChatTurns,
            TotalToolCalls = totalToolCalls,
            TotalToolErrors = totalToolErrors,
            TotalInputTokens = totalInput,
            TotalOutputTokens = totalOutput,
            TotalCacheReadInputTokens = totalCacheRead,
            TotalCacheCreationInputTokens = totalCacheCreate,
            WeightedCacheHitRatePct = MetricsCalculator.ComputeWeightedCacheHitRatePct(totalCacheRead, totalInput),
            TotalChatDurationMs = totalChatDurationMs,
            AvgChatLatencyMs = totalChatTurns > 0 ? Math.Round((double)totalChatDurationMs / totalChatTurns, 1) : 0.0,
            TotalToolDurationMs = totalToolDurationMs
        };

        var daily = dailyBuckets.Values
            .OrderBy(d => d.DateUtc, StringComparer.Ordinal)
            .Select(d => new DailyTokenMetrics
            {
                DateUtc = d.DateUtc,
                ChatTurns = d.ChatTurns,
                InputTokens = d.InputTokens,
                OutputTokens = d.OutputTokens,
                CacheReadInputTokens = d.CacheReadInputTokens,
                WeightedCacheHitRatePct = MetricsCalculator.ComputeWeightedCacheHitRatePct(d.CacheReadInputTokens, d.InputTokens),
                ModelInputTokens = new Dictionary<string, long>(d.ModelInputTokens, StringComparer.OrdinalIgnoreCase)
            })
            .ToList();

        var models = modelBuckets.Values
            .OrderByDescending(m => m.InputTokens)
            .ThenByDescending(m => m.ChatTurns)
            .ThenBy(m => m.Model, StringComparer.OrdinalIgnoreCase)
            .Select(m => new ModelMetrics
            {
                Model = m.Model,
                Tier = MetricsCalculator.ResolveModelTier(m.Model, options.ModelTiers),
                ChatTurns = m.ChatTurns,
                SessionCount = m.SessionIds.Count,
                InputTokens = m.InputTokens,
                OutputTokens = m.OutputTokens,
                CacheReadInputTokens = m.CacheReadInputTokens,
                CacheCreationInputTokens = m.CacheCreationInputTokens,
                WeightedCacheHitRatePct = MetricsCalculator.ComputeWeightedCacheHitRatePct(m.CacheReadInputTokens, m.InputTokens),
                AvgInputTokensPerTurn = m.ChatTurns > 0 ? Math.Round((double)m.InputTokens / m.ChatTurns, 1) : 0.0,
                AvgOutputTokensPerTurn = m.ChatTurns > 0 ? Math.Round((double)m.OutputTokens / m.ChatTurns, 1) : 0.0,
                AvgLatencyMs = m.DurationsMs.Count > 0 ? Math.Round(m.DurationsMs.Average(), 1) : 0.0,
                P95LatencyMs = ComputePercentile(m.DurationsMs, 0.95)
            })
            .ToList();

        var clients = clientBuckets.Values
            .OrderByDescending(c => c.InputTokens)
            .ThenByDescending(c => c.SessionCount)
            .ThenBy(c => c.SourceClient, StringComparer.OrdinalIgnoreCase)
            .Select(c => new ClientMetrics
            {
                SourceClient = c.SourceClient,
                SessionCount = c.SessionCount,
                ChatTurns = c.ChatTurns,
                ToolCalls = c.ToolCalls,
                ToolErrors = c.ToolErrors,
                InputTokens = c.InputTokens,
                OutputTokens = c.OutputTokens,
                CacheReadInputTokens = c.CacheReadInputTokens,
                WeightedCacheHitRatePct = MetricsCalculator.ComputeWeightedCacheHitRatePct(c.CacheReadInputTokens, c.InputTokens)
            })
            .ToList();

        var tools = toolBuckets.Values
            .OrderByDescending(t => t.TotalCalls)
            .ThenByDescending(t => t.ErrorCount)
            .ThenBy(t => t.ToolName, StringComparer.OrdinalIgnoreCase)
            .Take(25)
            .Select(t => new ToolUsageSummary
            {
                ToolName = t.ToolName,
                Category = t.Category,
                TotalCalls = t.TotalCalls,
                ErrorCount = t.ErrorCount,
                ErrorRatePct = ComputeRatePct(t.ErrorCount, t.TotalCalls),
                AvgDurationMs = t.TotalCalls > 0 ? Math.Round((double)t.TotalDurationMs / t.TotalCalls, 1) : 0.0
            })
            .ToList();

        var toolCategories = new[] { ToolClassifier.CategoryMcp, ToolClassifier.CategorySkill, ToolClassifier.CategoryBuiltIn }
            .Select(cat =>
            {
                var inCat = toolBuckets.Values.Where(t => t.Category == cat).ToList();
                var calls = inCat.Sum(t => t.TotalCalls);
                var errs = inCat.Sum(t => t.ErrorCount);
                return new ToolCategorySummary
                {
                    Category = cat,
                    DistinctTools = inCat.Count,
                    TotalCalls = calls,
                    ErrorCount = errs,
                    ErrorRatePct = ComputeRatePct(errs, calls)
                };
            })
            .ToList();

        var patterns = SessionAnalyzer.CanonicalAnomalyPatterns
            .Select(p =>
            {
                var count = patternSessionCounts[p.RuleId];
                return new AnomalyPatternSummary
                {
                    RuleId = p.RuleId,
                    Category = p.Category,
                    SessionCount = count,
                    SessionRatioPct = ComputeRatePct(count, loaded.Count)
                };
            })
            .ToList();

        return new OverviewResponse
        {
            FromUtc = fromStr,
            ToUtc = toStr,
            Overall = overall,
            ChatErrorCount = chatErrorCount,
            ChatErrorRatePct = ComputeRatePct(chatErrorCount, totalChatTurns),
            ToolErrorRatePct = ComputeRatePct(totalToolErrors, totalToolCalls),
            Daily = daily,
            Models = models,
            Clients = clients,
            Tools = tools,
            ToolCategories = toolCategories,
            AnalyzedSessions = loaded.Count,
            FlaggedSessions = flaggedSessions,
            FlaggedSessionRatioPct = ComputeRatePct(flaggedSessions, loaded.Count),
            AnomalyPatterns = patterns
        };
    }

    public async Task<AnomaliesResponse> GetAnomaliesAsync(
        TelemetryQueryFilter filter,
        AnalysisOptions? analysisOptions = null,
        string? ruleFilter = null,
        string? sortBy = null,
        bool descending = true,
        CancellationToken cancellationToken = default)
    {
        var options = analysisOptions ?? new AnalysisOptions();
        var effectiveFilter = ApplyAllowedRepositories(filter, options);
        var loaded = await LoadFilteredSessionsAsync(effectiveFilter, cancellationToken);
        var (fromStr, toStr) = ResolveDisplayBounds(filter, loaded);

        var evaluator = new SessionAnalyzer(options);
        var patternSessionCounts = SessionAnalyzer.CanonicalAnomalyPatterns
            .ToDictionary(p => p.RuleId, _ => 0, StringComparer.Ordinal);
        var items = new List<AnomalySessionItem>();
        int totalFlagged = 0;

        foreach (var sess in loaded)
        {
            var eval = evaluator.EvaluateSession(sess.ToAnalysisData());
            if (eval.InefficiencyScore <= 0)
                continue;

            totalFlagged++;
            foreach (var r in eval.TriggeredRules)
            {
                if (patternSessionCounts.ContainsKey(r.RuleId))
                    patternSessionCounts[r.RuleId]++;
            }

            if (!string.IsNullOrWhiteSpace(ruleFilter) &&
                !eval.TriggeredRules.Any(r => r.RuleId.Equals(ruleFilter.Trim(), StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            items.Add(new AnomalySessionItem
            {
                SessionId = eval.SessionId,
                PrimaryTraceId = sess.TraceIds.FirstOrDefault(),
                TraceIds = sess.TraceIds,
                SourceClient = eval.SourceClient,
                Repository = sess.Repository,
                StartedAtUtc = eval.StartedAtUtc,
                EndedAtUtc = eval.EndedAtUtc,
                PrimaryModel = eval.PrimaryModel,
                PrimaryModelTier = eval.PrimaryModelTier,
                InefficiencyScore = eval.InefficiencyScore,
                ChatTurns = eval.ChatTurns,
                ToolCallCount = eval.ToolCallCount,
                ToolErrorCount = eval.ToolErrorCount,
                TotalInputTokens = eval.TotalInputTokens,
                TotalOutputTokens = eval.TotalOutputTokens,
                TotalCacheReadInputTokens = eval.TotalCacheReadInputTokens,
                WeightedCacheHitRatePct = eval.WeightedCacheHitRatePct,
                TotalDurationMs = eval.TotalDurationMs,
                TriggeredRules = eval.TriggeredRules
            });
        }

        IEnumerable<AnomalySessionItem> sorted = (sortBy?.Trim().ToLowerInvariant()) switch
        {
            "tokens" or "inputtokens" => descending
                ? items.OrderByDescending(i => i.TotalInputTokens).ThenByDescending(i => i.InefficiencyScore)
                : items.OrderBy(i => i.TotalInputTokens).ThenByDescending(i => i.InefficiencyScore),
            "turns" or "chatturns" => descending
                ? items.OrderByDescending(i => i.ChatTurns).ThenByDescending(i => i.InefficiencyScore)
                : items.OrderBy(i => i.ChatTurns).ThenByDescending(i => i.InefficiencyScore),
            "errors" or "toolerrors" => descending
                ? items.OrderByDescending(i => i.ToolErrorCount).ThenByDescending(i => i.InefficiencyScore)
                : items.OrderBy(i => i.ToolErrorCount).ThenByDescending(i => i.InefficiencyScore),
            "cache" or "cacherate" => descending
                ? items.OrderByDescending(i => i.WeightedCacheHitRatePct).ThenByDescending(i => i.InefficiencyScore)
                : items.OrderBy(i => i.WeightedCacheHitRatePct).ThenByDescending(i => i.InefficiencyScore),
            "time" or "startedat" => descending
                ? items.OrderByDescending(i => i.StartedAtUtc, StringComparer.Ordinal)
                : items.OrderBy(i => i.StartedAtUtc, StringComparer.Ordinal),
            _ => descending
                ? items.OrderByDescending(i => i.InefficiencyScore).ThenByDescending(i => i.TotalInputTokens).ThenByDescending(i => i.StartedAtUtc, StringComparer.Ordinal)
                : items.OrderBy(i => i.InefficiencyScore).ThenBy(i => i.TotalInputTokens)
        };

        var patterns = SessionAnalyzer.CanonicalAnomalyPatterns
            .Select(p => new AnomalyPatternSummary
            {
                RuleId = p.RuleId,
                Category = p.Category,
                SessionCount = patternSessionCounts[p.RuleId],
                SessionRatioPct = ComputeRatePct(patternSessionCounts[p.RuleId], loaded.Count)
            })
            .ToList();

        return new AnomaliesResponse
        {
            FromUtc = fromStr,
            ToUtc = toStr,
            AnalyzedSessions = loaded.Count,
            FlaggedSessions = totalFlagged,
            AnomalyPatterns = patterns,
            Sessions = sorted.ToList()
        };
    }

    public async Task<IReadOnlyList<TraceSummaryItem>> GetTracesAsync(
        string? sessionId = null,
        DateTimeOffset? fromUtc = null,
        DateTimeOffset? toUtc = null,
        int limit = 50,
        CancellationToken cancellationToken = default,
        IReadOnlyList<string>? allowedRepositories = null)
    {
        limit = Math.Clamp(limit, 1, 200);
        await using var conn = await OpenReadOnlyConnectionAsync(cancellationToken);

        var sql = new StringBuilder("""
            SELECT
                sp.trace_id,
                sp.session_id,
                COALESCE(se.source_client, 'unknown') AS source_client,
                MIN(sp.start_time_utc) AS started_at_utc,
                MIN(sp.start_time_unix_nano) AS min_start_ns,
                MAX(sp.end_time_unix_nano) AS max_end_ns,
                MAX(sp.duration_ms) AS max_dur_ms,
                COUNT(*) AS span_count,
                SUM(CASE WHEN sp.operation_name = 'chat' THEN 1 ELSE 0 END) AS chat_turns,
                COUNT(tc.id) AS tool_calls,
                SUM(CASE WHEN sp.status_code = 'ERROR' OR COALESCE(tc.is_error, 0) != 0 THEN 1 ELSE 0 END) AS error_count,
                SUM(CASE WHEN sp.operation_name = 'chat' THEN COALESCE(sp.input_tokens, 0) ELSE 0 END) AS chat_input_tokens,
                SUM(CASE WHEN sp.operation_name = 'chat' THEN COALESCE(sp.output_tokens, 0) ELSE 0 END) AS chat_output_tokens,
                SUM(CASE WHEN sp.operation_name = 'chat' THEN COALESCE(sp.cache_read_input_tokens, 0) ELSE 0 END) AS chat_cache_read_tokens
            FROM spans sp
            LEFT JOIN sessions se ON se.session_id = sp.session_id
            LEFT JOIN tool_calls tc ON tc.span_row_id = sp.id
            WHERE 1 = 1
            """);

        using var cmd = conn.CreateCommand();
        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            sql.AppendLine().Append("  AND sp.session_id = $sessionId");
            cmd.Parameters.AddWithValue("$sessionId", sessionId.Trim());
        }
        if (fromUtc.HasValue)
        {
            sql.AppendLine().Append("  AND sp.start_time_utc >= $from");
            cmd.Parameters.AddWithValue("$from", TelemetryRepository.FormatUtc(fromUtc.Value));
        }
        if (toUtc.HasValue)
        {
            sql.AppendLine().Append("  AND sp.start_time_utc < $to");
            cmd.Parameters.AddWithValue("$to", TelemetryRepository.FormatUtc(toUtc.Value));
        }

        bool hasAllowlist = ToolClassifier.HasConfiguredRepositoryAllowlist(allowedRepositories);
        sql.AppendLine()
           .AppendLine("GROUP BY sp.trace_id, sp.session_id")
           .AppendLine("ORDER BY min_start_ns DESC");
        if (!hasAllowlist)
        {
            sql.Append("LIMIT $limit;");
            cmd.Parameters.AddWithValue("$limit", limit);
        }
        else
        {
            sql.Append(';');
        }
        cmd.CommandText = sql.ToString();

        var rawTraces = new List<(
            string TraceId, string SessionId, string SourceClient, string StartedAtUtc,
            long DurationMs, int SpanCount, int ChatTurns, int ToolCalls, int Errors,
            long InTok, long OutTok, long CacheRead)>();

        await using (var reader = await cmd.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                long minStartNs = reader.GetInt64(4);
                long maxEndNs = reader.GetInt64(5);
                long maxDurMs = reader.GetInt64(6);
                long wallMs = maxEndNs > minStartNs ? (maxEndNs - minStartNs) / 1_000_000L : maxDurMs;

                rawTraces.Add((
                    TraceId: reader.GetString(0),
                    SessionId: reader.GetString(1),
                    SourceClient: reader.GetString(2),
                    StartedAtUtc: reader.GetString(3),
                    DurationMs: Math.Max(0, wallMs),
                    SpanCount: reader.GetInt32(7),
                    ChatTurns: reader.GetInt32(8),
                    ToolCalls: reader.GetInt32(9),
                    Errors: reader.GetInt32(10),
                    InTok: reader.GetInt64(11),
                    OutTok: reader.GetInt64(12),
                    CacheRead: reader.GetInt64(13)));
            }
        }

        if (rawTraces.Count == 0)
            return [];

        // Enrich root span name, primary chat model, and optional repository attribute
        var traceIds = rawTraces.Select(t => t.TraceId).ToList();
        var metaByTrace = await LoadTraceMetaLookupAsync(conn, traceIds, cancellationToken);

        IEnumerable<TraceSummaryItem> traceItems = rawTraces.Select(t =>
        {
            metaByTrace.TryGetValue(t.TraceId, out var meta);
            return new TraceSummaryItem
            {
                TraceId = t.TraceId,
                SessionId = t.SessionId,
                SourceClient = t.SourceClient,
                Repository = meta?.Repository,
                RootSpanName = meta?.RootSpanName ?? "trace",
                PrimaryModel = meta?.PrimaryModel,
                StartedAtUtc = t.StartedAtUtc,
                DurationMs = t.DurationMs,
                SpanCount = t.SpanCount,
                ChatTurns = t.ChatTurns,
                ToolCallCount = t.ToolCalls,
                ErrorCount = t.Errors,
                TotalInputTokens = t.InTok,
                TotalOutputTokens = t.OutTok,
                TotalCacheReadInputTokens = t.CacheRead,
                WeightedCacheHitRatePct = MetricsCalculator.ComputeWeightedCacheHitRatePct(t.CacheRead, t.InTok)
            };
        });

        if (hasAllowlist)
        {
            traceItems = traceItems
                .Where(item => ToolClassifier.MatchesAllowedRepositories(item.Repository, allowedRepositories))
                .Take(limit);
        }

        return traceItems.ToList();
    }

    public async Task<TraceDetailResponse?> GetTraceDetailAsync(
        string traceId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(traceId))
            return null;

        var trimmedTraceId = traceId.Trim();
        await using var conn = await OpenReadOnlyConnectionAsync(cancellationToken);

        var rawSpans = new List<RawSpanRow>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT
                    sp.id, sp.trace_id, sp.span_id, sp.parent_span_id, sp.session_id,
                    COALESCE(se.source_client, 'unknown') AS source_client,
                    sp.span_name, sp.operation_name, sp.provider_name,
                    sp.request_model, sp.response_model,
                    sp.start_time_unix_nano, sp.end_time_unix_nano, sp.start_time_utc, sp.duration_ms,
                    sp.status_code, sp.status_message,
                    sp.input_tokens, sp.output_tokens, sp.cache_read_input_tokens, sp.cache_creation_input_tokens,
                    sp.finish_reasons, sp.input_messages, sp.output_messages, sp.attributes_json
                FROM spans sp
                LEFT JOIN sessions se ON se.session_id = sp.session_id
                WHERE sp.trace_id = $traceId
                ORDER BY sp.start_time_unix_nano ASC, sp.id ASC;
                """;
            cmd.Parameters.AddWithValue("$traceId", trimmedTraceId);

            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                rawSpans.Add(new RawSpanRow(
                    RowId: reader.GetInt64(0),
                    TraceId: reader.GetString(1),
                    SpanId: reader.GetString(2),
                    ParentSpanId: reader.IsDBNull(3) ? null : reader.GetString(3),
                    SessionId: reader.GetString(4),
                    SourceClient: reader.GetString(5),
                    SpanName: reader.GetString(6),
                    OperationName: reader.IsDBNull(7) ? null : reader.GetString(7),
                    ProviderName: reader.IsDBNull(8) ? null : reader.GetString(8),
                    RequestModel: reader.IsDBNull(9) ? null : reader.GetString(9),
                    ResponseModel: reader.IsDBNull(10) ? null : reader.GetString(10),
                    StartTimeUnixNano: reader.GetInt64(11),
                    EndTimeUnixNano: reader.GetInt64(12),
                    StartTimeUtc: reader.GetString(13),
                    DurationMs: reader.GetInt64(14),
                    StatusCode: reader.GetString(15),
                    StatusMessage: reader.IsDBNull(16) ? null : reader.GetString(16),
                    InputTokens: reader.IsDBNull(17) ? null : reader.GetInt64(17),
                    OutputTokens: reader.IsDBNull(18) ? null : reader.GetInt64(18),
                    CacheReadInputTokens: reader.IsDBNull(19) ? null : reader.GetInt64(19),
                    CacheCreationInputTokens: reader.IsDBNull(20) ? null : reader.GetInt64(20),
                    FinishReasons: reader.IsDBNull(21) ? null : reader.GetString(21),
                    InputMessages: reader.IsDBNull(22) ? null : reader.GetString(22),
                    OutputMessages: reader.IsDBNull(23) ? null : reader.GetString(23),
                    AttributesJson: reader.IsDBNull(24) ? null : reader.GetString(24)));
            }
        }

        if (rawSpans.Count == 0)
            return null;

        var toolPayloadBySpanRowId = new Dictionary<long, ToolPayloadDetail>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT
                    tc.span_row_id, tc.tool_name, tc.tool_call_id, tc.is_error, tc.error_type,
                    tc.duration_ms, tc.arguments_excerpt, tc.result_excerpt, sp.attributes_json
                FROM tool_calls tc
                INNER JOIN spans sp ON sp.id = tc.span_row_id
                WHERE tc.trace_id = $traceId;
                """;
            cmd.Parameters.AddWithValue("$traceId", trimmedTraceId);

            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var spanRowId = reader.GetInt64(0);
                var toolName = reader.GetString(1);
                var attrsJson = reader.IsDBNull(8) ? null : reader.GetString(8);
                toolPayloadBySpanRowId[spanRowId] = new ToolPayloadDetail
                {
                    ToolName = toolName,
                    Category = ToolClassifier.ClassifyTool(toolName, attrsJson),
                    ToolCallId = reader.IsDBNull(2) ? null : reader.GetString(2),
                    IsError = reader.GetInt64(3) != 0,
                    ErrorType = reader.IsDBNull(4) ? null : reader.GetString(4),
                    DurationMs = reader.GetInt64(5),
                    ArgumentsExcerpt = reader.IsDBNull(6) ? null : reader.GetString(6),
                    ResultExcerpt = reader.IsDBNull(7) ? null : reader.GetString(7)
                };
            }
        }

        long traceStartNs = rawSpans.Min(s => s.StartTimeUnixNano);
        long traceEndNs = rawSpans.Max(s => s.EndTimeUnixNano);
        long totalDurationMs = traceEndNs > traceStartNs
            ? (traceEndNs - traceStartNs) / 1_000_000L
            : rawSpans.Max(s => Math.Max(0L, s.DurationMs));

        var orderedTree = BuildSpanTree(rawSpans, toolPayloadBySpanRowId, traceStartNs);

        // Strictly aggregate token metrics from operation_name == 'chat' spans only.
        long totalChatIn = 0;
        long totalChatOut = 0;
        long totalChatCacheRead = 0;
        int chatTurns = 0;
        int toolCallCount = toolPayloadBySpanRowId.Count;
        int errorCount = 0;
        string? repo = null;
        var conversations = new List<ConversationTurnItem>();

        foreach (var sp in rawSpans)
        {
            repo ??= ToolClassifier.ExtractRepository(sp.AttributesJson);
            bool hasToolError = toolPayloadBySpanRowId.TryGetValue(sp.RowId, out var tp) && tp.IsError;
            if (string.Equals(sp.StatusCode, "ERROR", StringComparison.OrdinalIgnoreCase) || hasToolError)
                errorCount++;

            if (string.Equals(sp.OperationName, "chat", StringComparison.OrdinalIgnoreCase))
            {
                chatTurns++;
                long inTok = sp.InputTokens ?? 0;
                long outTok = sp.OutputTokens ?? 0;
                long cacheRead = sp.CacheReadInputTokens ?? 0;
                totalChatIn += inTok;
                totalChatOut += outTok;
                totalChatCacheRead += cacheRead;

                var effectiveModel = ResolveEffectiveModel(sp.ResponseModel, sp.RequestModel);
                conversations.Add(new ConversationTurnItem
                {
                    SpanId = sp.SpanId,
                    TurnIndex = chatTurns,
                    StartTimeUtc = sp.StartTimeUtc,
                    Model = effectiveModel,
                    DurationMs = Math.Max(0, sp.DurationMs),
                    InputTokens = inTok,
                    OutputTokens = outTok,
                    CacheReadInputTokens = cacheRead,
                    WeightedCacheHitRatePct = MetricsCalculator.ComputeWeightedCacheHitRatePct(cacheRead, inTok),
                    StatusCode = sp.StatusCode,
                    InputMessages = ChatMessageParser.Parse(sp.InputMessages, isInput: true),
                    OutputMessages = ChatMessageParser.Parse(sp.OutputMessages, isInput: false)
                });
            }
        }

        var firstSpan = rawSpans[0];
        var endedAtUtc = FormatUnixNanoToUtc(traceEndNs, firstSpan.StartTimeUtc);

        return new TraceDetailResponse
        {
            TraceId = trimmedTraceId,
            SessionId = firstSpan.SessionId,
            SourceClient = firstSpan.SourceClient,
            Repository = repo,
            StartedAtUtc = firstSpan.StartTimeUtc,
            EndedAtUtc = endedAtUtc,
            TotalDurationMs = Math.Max(0, totalDurationMs),
            ChatTurns = chatTurns,
            ToolCallCount = toolCallCount,
            ErrorCount = errorCount,
            TotalInputTokens = totalChatIn,
            TotalOutputTokens = totalChatOut,
            TotalCacheReadInputTokens = totalChatCacheRead,
            WeightedCacheHitRatePct = MetricsCalculator.ComputeWeightedCacheHitRatePct(totalChatCacheRead, totalChatIn),
            Spans = orderedTree,
            Conversations = conversations
        };
    }

    public async Task<SearchApiResponse> SearchMessagesAsync(
        string query,
        int limit = 30,
        SearchFilter? filter = null,
        CancellationToken cancellationToken = default)
    {
        var trimmed = (query ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return new SearchApiResponse
            {
                Query = string.Empty,
                SearchMode = "empty",
                Count = 0,
                Hits = []
            };
        }

        limit = Math.Clamp(limit, 1, 200);
        await using var conn = await OpenReadOnlyConnectionAsync(cancellationToken);

        var tokens = trimmed
            .Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        // FTS5 trigram requires >= 3 Unicode scalar values per token; <= 2 chars auto-fallback to LIKE.
        var ftsTokens = tokens.Where(t => TelemetryRepository.CountRunes(t) >= 3).ToList();
        var shortTokens = tokens.Where(t => TelemetryRepository.CountRunes(t) < 3).ToList();

        string searchMode;
        using var cmd = conn.CreateCommand();
        var sql = new StringBuilder();

        if (ftsTokens.Count > 0)
        {
            searchMode = shortTokens.Count == 0 ? "fts5-trigram" : "fts5+like";
            sql.Append("""
                SELECT
                    s.id, s.session_id, s.trace_id, s.span_id, s.operation_name,
                    COALESCE(NULLIF(s.response_model, ''), NULLIF(s.request_model, ''), '') AS model,
                    s.start_time_utc,
                    s.input_messages, s.output_messages, s.status_message
                FROM spans_fts f
                INNER JOIN spans s ON s.id = f.rowid
                WHERE spans_fts MATCH $q
                """);
            cmd.Parameters.AddWithValue("$q", TelemetryRepository.BuildSafeTrigramQuery(ftsTokens));
        }
        else
        {
            searchMode = "like-fallback";
            sql.Append("""
                SELECT
                    s.id, s.session_id, s.trace_id, s.span_id, s.operation_name,
                    COALESCE(NULLIF(s.response_model, ''), NULLIF(s.request_model, ''), '') AS model,
                    s.start_time_utc,
                    s.input_messages, s.output_messages, s.status_message
                FROM spans s
                WHERE 1 = 1
                """);
        }

        for (int i = 0; i < shortTokens.Count; i++)
        {
            var paramName = $"$like{i}";
            sql.AppendLine();
            sql.Append($"  AND (COALESCE(s.input_messages, '') LIKE {paramName} ESCAPE '\\' OR COALESCE(s.output_messages, '') LIKE {paramName} ESCAPE '\\' OR COALESCE(s.status_message, '') LIKE {paramName} ESCAPE '\\')");
            cmd.Parameters.AddWithValue(paramName, $"%{TelemetryRepository.EscapeLike(shortTokens[i])}%");
        }

        if (filter is not null)
        {
            if (!string.IsNullOrWhiteSpace(filter.SessionId))
            {
                sql.AppendLine().Append("  AND s.session_id = $filterSessionId");
                cmd.Parameters.AddWithValue("$filterSessionId", filter.SessionId.Trim());
            }

            if (!string.IsNullOrWhiteSpace(filter.OperationName))
            {
                sql.AppendLine().Append("  AND s.operation_name = $filterOp");
                cmd.Parameters.AddWithValue("$filterOp", filter.OperationName.Trim().ToLowerInvariant());
            }

            if (filter.FromUtc.HasValue)
            {
                sql.AppendLine().Append("  AND s.start_time_utc >= $filterFrom");
                cmd.Parameters.AddWithValue("$filterFrom", TelemetryRepository.FormatUtc(filter.FromUtc.Value));
            }

            if (filter.ToUtc.HasValue)
            {
                sql.AppendLine().Append("  AND s.start_time_utc < $filterTo");
                cmd.Parameters.AddWithValue("$filterTo", TelemetryRepository.FormatUtc(filter.ToUtc.Value));
            }
        }

        sql.AppendLine();
        sql.AppendLine("ORDER BY s.start_time_unix_nano DESC");
        sql.Append("LIMIT $limit;");
        cmd.CommandText = sql.ToString();
        cmd.Parameters.AddWithValue("$limit", limit);

        var hits = new List<SearchHit>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var inputMsg = reader.IsDBNull(7) ? null : reader.GetString(7);
            var outputMsg = reader.IsDBNull(8) ? null : reader.GetString(8);
            var statusMsg = reader.IsDBNull(9) ? null : reader.GetString(9);

            hits.Add(new SearchHit
            {
                SpanRowId = reader.GetInt64(0),
                SessionId = reader.GetString(1),
                TraceId = reader.GetString(2),
                SpanId = reader.GetString(3),
                OperationName = reader.IsDBNull(4) ? null : reader.GetString(4),
                Model = string.IsNullOrEmpty(reader.GetString(5)) ? null : reader.GetString(5),
                StartTimeUtc = reader.GetString(6),
                MatchedExcerpt = TelemetryRepository.ExtractSnippet(trimmed, tokens, inputMsg, outputMsg, statusMsg),
                SearchMode = searchMode
            });
        }

        return new SearchApiResponse
        {
            Query = trimmed,
            SearchMode = searchMode,
            Count = hits.Count,
            Hits = hits
        };
    }

    private async Task<List<LoadedSessionData>> LoadFilteredSessionsAsync(
        TelemetryQueryFilter filter,
        CancellationToken cancellationToken)
    {
        await using var conn = await OpenReadOnlyConnectionAsync(cancellationToken);

        string? fromStr = filter.FromUtc.HasValue ? TelemetryRepository.FormatUtc(filter.FromUtc.Value) : null;
        string? toStr = filter.ToUtc.HasValue ? TelemetryRepository.FormatUtc(filter.ToUtc.Value) : null;
        string? clientFilter = string.IsNullOrWhiteSpace(filter.Client) ? null : filter.Client.Trim();
        string? modelFilter = string.IsNullOrWhiteSpace(filter.Model) ? null : filter.Model.Trim();
        string? repoFilter = string.IsNullOrWhiteSpace(filter.Repository) ? null : filter.Repository.Trim();

        // 1. Load sessions that have spans in the period
        var sessionMeta = new Dictionary<string, (string SourceClient, string StartedAtUtc, string EndedAtUtc)>(StringComparer.Ordinal);
        using (var cmd = conn.CreateCommand())
        {
            var sb = new StringBuilder("""
                SELECT s.session_id, s.source_client, s.started_at_utc, s.ended_at_utc
                FROM sessions s
                WHERE EXISTS (
                    SELECT 1 FROM spans sp
                    WHERE sp.session_id = s.session_id
                """);
            if (fromStr is not null)
            {
                sb.Append(" AND sp.start_time_utc >= $from");
                cmd.Parameters.AddWithValue("$from", fromStr);
            }
            if (toStr is not null)
            {
                sb.Append(" AND sp.start_time_utc < $to");
                cmd.Parameters.AddWithValue("$to", toStr);
            }
            sb.Append(")");
            if (clientFilter is not null)
            {
                sb.Append(" AND LOWER(s.source_client) = LOWER($client)");
                cmd.Parameters.AddWithValue("$client", clientFilter);
            }
            sb.Append(" ORDER BY s.started_at_utc ASC;");
            cmd.CommandText = sb.ToString();

            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                sessionMeta[reader.GetString(0)] = (
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetString(3));
            }
        }

        if (sessionMeta.Count == 0)
            return [];

        // 2. Load trace IDs and optional repository metadata per session from spans in period
        var tracesBySession = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var repoBySession = new Dictionary<string, string>(StringComparer.Ordinal);
        using (var cmd = conn.CreateCommand())
        {
            var sb = new StringBuilder("""
                SELECT session_id, trace_id, attributes_json
                FROM spans
                WHERE 1 = 1
                """);
            if (fromStr is not null)
            {
                sb.Append(" AND start_time_utc >= $from");
                cmd.Parameters.AddWithValue("$from", fromStr);
            }
            if (toStr is not null)
            {
                sb.Append(" AND start_time_utc < $to");
                cmd.Parameters.AddWithValue("$to", toStr);
            }
            sb.Append(" ORDER BY start_time_unix_nano ASC, id ASC;");
            cmd.CommandText = sb.ToString();

            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var sid = reader.GetString(0);
                if (!sessionMeta.ContainsKey(sid)) continue;

                var tid = reader.GetString(1);
                if (!tracesBySession.TryGetValue(sid, out var tList))
                {
                    tList = [];
                    tracesBySession[sid] = tList;
                }
                if (!tList.Contains(tid, StringComparer.Ordinal))
                    tList.Add(tid);

                if (!repoBySession.ContainsKey(sid) && !reader.IsDBNull(2))
                {
                    var repo = ToolClassifier.ExtractRepository(reader.GetString(2));
                    if (!string.IsNullOrEmpty(repo))
                        repoBySession[sid] = repo;
                }
            }
        }

        // 3. Strictly query v_chat_spans (operation_name = 'chat') to guarantee no double-counting
        var chatBySession = new Dictionary<string, List<EnrichedChatSpan>>(StringComparer.Ordinal);
        using (var cmd = conn.CreateCommand())
        {
            var sb = new StringBuilder("""
                SELECT
                    id, session_id, trace_id, span_id, effective_model,
                    start_time_unix_nano, start_time_utc, duration_ms, status_code,
                    input_tokens, output_tokens, cache_read_input_tokens, cache_creation_input_tokens,
                    input_messages, output_messages
                FROM v_chat_spans
                WHERE 1 = 1
                """);
            if (fromStr is not null)
            {
                sb.Append(" AND start_time_utc >= $from");
                cmd.Parameters.AddWithValue("$from", fromStr);
            }
            if (toStr is not null)
            {
                sb.Append(" AND start_time_utc < $to");
                cmd.Parameters.AddWithValue("$to", toStr);
            }
            if (modelFilter is not null)
            {
                sb.Append(" AND LOWER(effective_model) = LOWER($model)");
                cmd.Parameters.AddWithValue("$model", modelFilter);
            }
            sb.Append(" ORDER BY session_id ASC, start_time_unix_nano ASC;");
            cmd.CommandText = sb.ToString();

            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var sid = reader.GetString(1);
                if (!sessionMeta.ContainsKey(sid)) continue;

                if (!chatBySession.TryGetValue(sid, out var list))
                {
                    list = [];
                    chatBySession[sid] = list;
                }

                var rec = new ChatSpanRecord(
                    RowId: reader.GetInt64(0),
                    TraceId: reader.GetString(2),
                    SpanId: reader.GetString(3),
                    EffectiveModel: reader.GetString(4),
                    StartTimeUnixNano: reader.GetInt64(5),
                    StartTimeUtc: reader.GetString(6),
                    DurationMs: reader.GetInt64(7),
                    InputTokens: reader.GetInt64(9),
                    OutputTokens: reader.GetInt64(10),
                    CacheReadInputTokens: reader.GetInt64(11),
                    CacheCreationInputTokens: reader.GetInt64(12),
                    InputMessages: reader.IsDBNull(13) ? null : reader.GetString(13),
                    OutputMessages: reader.IsDBNull(14) ? null : reader.GetString(14));

                list.Add(new EnrichedChatSpan(rec, reader.GetString(8)));
            }
        }

        // 4. Load tool_calls joined with spans.attributes_json for MCP / Skill / Built-in classification
        var toolsBySession = new Dictionary<string, List<EnrichedToolCall>>(StringComparer.Ordinal);
        using (var cmd = conn.CreateCommand())
        {
            var sb = new StringBuilder("""
                SELECT
                    tc.id, tc.session_id, tc.tool_name, tc.tool_call_id, tc.is_error, tc.error_type,
                    tc.duration_ms, tc.arguments_excerpt, tc.result_excerpt,
                    tc.start_time_unix_nano, tc.start_time_utc, sp.attributes_json, sp.trace_id
                FROM tool_calls tc
                LEFT JOIN spans sp ON sp.id = tc.span_row_id
                WHERE 1 = 1
                """);
            if (fromStr is not null)
            {
                sb.Append(" AND tc.start_time_utc >= $from");
                cmd.Parameters.AddWithValue("$from", fromStr);
            }
            if (toStr is not null)
            {
                sb.Append(" AND tc.start_time_utc < $to");
                cmd.Parameters.AddWithValue("$to", toStr);
            }
            sb.Append(" ORDER BY tc.session_id ASC, tc.start_time_unix_nano ASC;");
            cmd.CommandText = sb.ToString();

            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var sid = reader.GetString(1);
                if (!sessionMeta.ContainsKey(sid)) continue;

                if (!toolsBySession.TryGetValue(sid, out var list))
                {
                    list = [];
                    toolsBySession[sid] = list;
                }

                var toolName = reader.GetString(2);
                var attrsJson = reader.IsDBNull(11) ? null : reader.GetString(11);
                var rec = new ToolCallRecord(
                    RowId: reader.GetInt64(0),
                    SessionId: sid,
                    ToolName: toolName,
                    ToolCallId: reader.IsDBNull(3) ? null : reader.GetString(3),
                    IsError: reader.GetInt64(4) != 0,
                    ErrorType: reader.IsDBNull(5) ? null : reader.GetString(5),
                    DurationMs: reader.GetInt64(6),
                    ArgumentsExcerpt: reader.IsDBNull(7) ? null : reader.GetString(7),
                    ResultExcerpt: reader.IsDBNull(8) ? null : reader.GetString(8),
                    StartTimeUnixNano: reader.GetInt64(9),
                    StartTimeUtc: reader.GetString(10),
                    AttributesJson: attrsJson,
                    TraceId: reader.IsDBNull(12) ? null : reader.GetString(12));

                list.Add(new EnrichedToolCall(rec, ToolClassifier.ClassifyTool(toolName, attrsJson)));
            }
        }

        var result = new List<LoadedSessionData>(sessionMeta.Count);
        foreach (var (sid, meta) in sessionMeta)
        {
            repoBySession.TryGetValue(sid, out var repo);
            if (!ToolClassifier.MatchesAllowedRepositories(repo, filter.AllowedRepositories))
                continue;
            if (repoFilter is not null && !string.Equals(repo, repoFilter, StringComparison.OrdinalIgnoreCase))
                continue;

            chatBySession.TryGetValue(sid, out var chats);
            chats ??= [];
            if (modelFilter is not null && chats.Count == 0)
                continue;

            toolsBySession.TryGetValue(sid, out var tools);
            tracesBySession.TryGetValue(sid, out var traces);

            result.Add(new LoadedSessionData(
                SessionId: sid,
                SourceClient: meta.SourceClient,
                Repository: repo,
                StartedAtUtc: meta.StartedAtUtc,
                EndedAtUtc: meta.EndedAtUtc,
                TraceIds: traces ?? [],
                ChatSpans: chats,
                ToolCalls: tools ?? []));
        }

        return result;
    }

    private static async Task<Dictionary<string, TraceMetaInfo>> LoadTraceMetaLookupAsync(
        SqliteConnection conn,
        List<string> traceIds,
        CancellationToken cancellationToken)
    {
        var map = new Dictionary<string, TraceMetaInfo>(StringComparer.Ordinal);
        if (traceIds.Count == 0) return map;

        using var cmd = conn.CreateCommand();
        var paramNames = new List<string>(traceIds.Count);
        for (int i = 0; i < traceIds.Count; i++)
        {
            var p = $"$t{i}";
            paramNames.Add(p);
            cmd.Parameters.AddWithValue(p, traceIds[i]);
        }

        cmd.CommandText = $"""
            SELECT trace_id, parent_span_id, span_name, operation_name, request_model, response_model, attributes_json
            FROM spans
            WHERE trace_id IN ({string.Join(", ", paramNames)})
            ORDER BY trace_id ASC, start_time_unix_nano ASC, id ASC;
            """;

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var tid = reader.GetString(0);
            if (!map.TryGetValue(tid, out var info))
            {
                info = new TraceMetaInfo();
                map[tid] = info;
            }

            var parentId = reader.IsDBNull(1) ? null : reader.GetString(1);
            var spanName = reader.GetString(2);
            var opName = reader.IsDBNull(3) ? null : reader.GetString(3);
            var reqModel = reader.IsDBNull(4) ? null : reader.GetString(4);
            var resModel = reader.IsDBNull(5) ? null : reader.GetString(5);
            var attrsJson = reader.IsDBNull(6) ? null : reader.GetString(6);

            if (string.IsNullOrEmpty(parentId))
            {
                if (!info.HasExplicitRoot)
                {
                    info.RootSpanName = spanName;
                    info.HasExplicitRoot = true;
                }
            }
            else if (info.RootSpanName is null)
            {
                info.RootSpanName = spanName;
            }

            if (info.PrimaryModel is null && string.Equals(opName, "chat", StringComparison.OrdinalIgnoreCase))
            {
                info.PrimaryModel = ResolveEffectiveModel(resModel, reqModel);
            }

            if (info.Repository is null && !string.IsNullOrWhiteSpace(attrsJson))
            {
                info.Repository = ToolClassifier.ExtractRepository(attrsJson);
            }
        }

        return map;
    }

    private static List<TraceSpanNode> BuildSpanTree(
        List<RawSpanRow> rawSpans,
        Dictionary<long, ToolPayloadDetail> toolPayloadBySpanRowId,
        long traceStartNs)
    {
        var bySpanId = new Dictionary<string, RawSpanRow>(StringComparer.Ordinal);
        foreach (var sp in rawSpans)
        {
            bySpanId.TryAdd(sp.SpanId, sp);
        }

        var childrenByParent = new Dictionary<string, List<RawSpanRow>>(StringComparer.Ordinal);
        var roots = new List<RawSpanRow>();

        foreach (var sp in rawSpans)
        {
            if (!string.IsNullOrEmpty(sp.ParentSpanId) &&
                !string.Equals(sp.ParentSpanId, sp.SpanId, StringComparison.Ordinal) &&
                bySpanId.ContainsKey(sp.ParentSpanId))
            {
                if (!childrenByParent.TryGetValue(sp.ParentSpanId, out var children))
                {
                    children = [];
                    childrenByParent[sp.ParentSpanId] = children;
                }
                children.Add(sp);
            }
            else
            {
                roots.Add(sp);
            }
        }

        var ordered = new List<TraceSpanNode>(rawSpans.Count);
        var visited = new HashSet<long>();

        void Visit(RawSpanRow sp, int depth)
        {
            if (!visited.Add(sp.RowId))
                return;

            toolPayloadBySpanRowId.TryGetValue(sp.RowId, out var toolPayload);
            long offsetMs = Math.Max(0, (sp.StartTimeUnixNano - traceStartNs) / 1_000_000L);
            double? cachePct = sp.InputTokens.HasValue && sp.InputTokens.Value > 0
                ? MetricsCalculator.ComputeWeightedCacheHitRatePct(sp.CacheReadInputTokens ?? 0, sp.InputTokens.Value)
                : null;
            string? effectiveModel = !string.IsNullOrWhiteSpace(sp.ResponseModel) ? sp.ResponseModel
                : !string.IsNullOrWhiteSpace(sp.RequestModel) ? sp.RequestModel
                : null;

            ordered.Add(new TraceSpanNode
            {
                RowId = sp.RowId,
                SpanId = sp.SpanId,
                ParentSpanId = sp.ParentSpanId,
                Depth = depth,
                SpanName = sp.SpanName,
                OperationName = sp.OperationName,
                ProviderName = sp.ProviderName,
                EffectiveModel = effectiveModel,
                StartTimeUtc = sp.StartTimeUtc,
                OffsetMs = offsetMs,
                DurationMs = Math.Max(0, sp.DurationMs),
                StatusCode = sp.StatusCode,
                StatusMessage = sp.StatusMessage,
                InputTokens = sp.InputTokens,
                OutputTokens = sp.OutputTokens,
                CacheReadInputTokens = sp.CacheReadInputTokens,
                CacheCreationInputTokens = sp.CacheCreationInputTokens,
                WeightedCacheHitRatePct = cachePct,
                FinishReasons = sp.FinishReasons,
                ToolPayload = toolPayload,
                Attributes = ToolClassifier.ParseAttributesMap(sp.AttributesJson)
            });

            if (childrenByParent.TryGetValue(sp.SpanId, out var children))
            {
                foreach (var child in children.OrderBy(c => c.StartTimeUnixNano).ThenBy(c => c.RowId))
                {
                    Visit(child, depth + 1);
                }
            }
        }

        foreach (var root in roots.OrderBy(r => r.StartTimeUnixNano).ThenBy(r => r.RowId))
        {
            Visit(root, 0);
        }

        // Guard against disconnected cycles in malformed OTLP traces
        foreach (var sp in rawSpans)
        {
            if (!visited.Contains(sp.RowId))
                Visit(sp, 0);
        }

        return ordered;
    }

    private static (string FromUtc, string ToUtc) ResolveDisplayBounds(TelemetryQueryFilter filter, List<LoadedSessionData> sessions)
    {
        var nowStr = TelemetryRepository.FormatUtc(DateTimeOffset.UtcNow);
        var fromStr = filter.FromUtc.HasValue
            ? TelemetryRepository.FormatUtc(filter.FromUtc.Value)
            : sessions.Count > 0 ? sessions.Min(s => s.StartedAtUtc) ?? nowStr : nowStr;
        var toStr = filter.ToUtc.HasValue
            ? TelemetryRepository.FormatUtc(filter.ToUtc.Value)
            : sessions.Count > 0 ? sessions.Max(s => s.EndedAtUtc) ?? nowStr : nowStr;
        return (fromStr, toStr);
    }

    private static string ExtractDateKey(string startTimeUtc) =>
        startTimeUtc.Length >= 10 ? startTimeUtc[..10] : "unknown";

    private static string ResolveEffectiveModel(string? responseModel, string? requestModel) =>
        !string.IsNullOrWhiteSpace(responseModel) ? responseModel.Trim()
        : !string.IsNullOrWhiteSpace(requestModel) ? requestModel.Trim()
        : "unknown";

    private static string FormatUnixNanoToUtc(long unixNano, string fallbackUtc)
    {
        if (unixNano <= 0) return fallbackUtc;
        var maxTicks = DateTimeOffset.MaxValue.Ticks - DateTimeOffset.UnixEpoch.Ticks;
        var ticks = Math.Min(unixNano / 100L, maxTicks);
        return DateTimeOffset.UnixEpoch.AddTicks(ticks).ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
    }

    private static double ComputeRatePct(int numerator, int denominator) =>
        denominator > 0
            ? Math.Round((double)numerator / denominator * 100.0, 2, MidpointRounding.AwayFromZero)
            : 0.0;

    private static long ComputePercentile(List<long> values, double percentile)
    {
        if (values.Count == 0) return 0;
        var sorted = values.OrderBy(v => v).ToList();
        int idx = Math.Clamp((int)Math.Ceiling(percentile * sorted.Count) - 1, 0, sorted.Count - 1);
        return sorted[idx];
    }

    private sealed record EnrichedChatSpan(ChatSpanRecord Record, string StatusCode);
    private sealed record EnrichedToolCall(ToolCallRecord Record, string Category);

    private sealed record LoadedSessionData(
        string SessionId,
        string SourceClient,
        string? Repository,
        string StartedAtUtc,
        string EndedAtUtc,
        IReadOnlyList<string> TraceIds,
        IReadOnlyList<EnrichedChatSpan> ChatSpans,
        IReadOnlyList<EnrichedToolCall> ToolCalls)
    {
        public SessionAnalysisData ToAnalysisData() => new(
            SessionId: SessionId,
            SourceClient: SourceClient,
            StartedAtUtc: StartedAtUtc,
            EndedAtUtc: EndedAtUtc,
            ChatSpans: ChatSpans.Select(c => c.Record).ToList(),
            ToolCalls: ToolCalls.Select(t => t.Record).ToList(),
            Repository: Repository);
    }

    private static TelemetryQueryFilter ApplyAllowedRepositories(
        TelemetryQueryFilter filter,
        AnalysisOptions options)
    {
        if (ToolClassifier.HasConfiguredRepositoryAllowlist(filter.AllowedRepositories) ||
            !ToolClassifier.HasConfiguredRepositoryAllowlist(options.AllowedRepositories))
        {
            return filter;
        }

        return filter with { AllowedRepositories = options.AllowedRepositories };
    }

    private sealed record RawSpanRow(
        long RowId,
        string TraceId,
        string SpanId,
        string? ParentSpanId,
        string SessionId,
        string SourceClient,
        string SpanName,
        string? OperationName,
        string? ProviderName,
        string? RequestModel,
        string? ResponseModel,
        long StartTimeUnixNano,
        long EndTimeUnixNano,
        string StartTimeUtc,
        long DurationMs,
        string StatusCode,
        string? StatusMessage,
        long? InputTokens,
        long? OutputTokens,
        long? CacheReadInputTokens,
        long? CacheCreationInputTokens,
        string? FinishReasons,
        string? InputMessages,
        string? OutputMessages,
        string? AttributesJson);

    private sealed class TraceMetaInfo
    {
        public bool HasExplicitRoot { get; set; }
        public string? RootSpanName { get; set; }
        public string? PrimaryModel { get; set; }
        public string? Repository { get; set; }
    }

    private sealed class DailyAccumulator(string dateUtc)
    {
        public string DateUtc { get; } = dateUtc;
        public int ChatTurns { get; set; }
        public long InputTokens { get; set; }
        public long OutputTokens { get; set; }
        public long CacheReadInputTokens { get; set; }
        public Dictionary<string, long> ModelInputTokens { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private sealed class ModelAccumulator(string model)
    {
        public string Model { get; } = model;
        public int ChatTurns { get; set; }
        public HashSet<string> SessionIds { get; } = new(StringComparer.Ordinal);
        public long InputTokens { get; set; }
        public long OutputTokens { get; set; }
        public long CacheReadInputTokens { get; set; }
        public long CacheCreationInputTokens { get; set; }
        public List<long> DurationsMs { get; } = [];
    }

    private sealed class ClientAccumulator(string sourceClient)
    {
        public string SourceClient { get; } = sourceClient;
        public int SessionCount { get; set; }
        public int ChatTurns { get; set; }
        public int ToolCalls { get; set; }
        public int ToolErrors { get; set; }
        public long InputTokens { get; set; }
        public long OutputTokens { get; set; }
        public long CacheReadInputTokens { get; set; }
    }

    private sealed class ToolAccumulator(string toolName, string category)
    {
        public string ToolName { get; } = toolName;
        public string Category { get; set; } = category;
        public int TotalCalls { get; set; }
        public int ErrorCount { get; set; }
        public long TotalDurationMs { get; set; }
    }
}
