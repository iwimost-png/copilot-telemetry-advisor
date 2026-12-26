using System.Globalization;
using System.Text;
using CopilotTelemetryAdvisor.Core.Analysis;
using CopilotTelemetryAdvisor.Core.Models;
using Microsoft.Data.Sqlite;

namespace CopilotTelemetryAdvisor.Core.Storage;

public sealed record IngestFileState(
    string FilePath,
    string? FirstLineSha256,
    long LastByteOffset,
    long LastFileSize,
    int IngestedSpanCount,
    string LastIngestedAtUtc);

public sealed record BatchInsertResult(
    int InsertedCount,
    int DuplicateSkippedCount,
    int SessionsUpdatedCount,
    IReadOnlyCollection<string>? TouchedSessionIds = null);

public sealed record SessionAnalysisData(
    string SessionId,
    string SourceClient,
    string StartedAtUtc,
    string EndedAtUtc,
    IReadOnlyList<ChatSpanRecord> ChatSpans,
    IReadOnlyList<ToolCallRecord> ToolCalls,
    string? Repository = null);

public sealed record ChatSpanRecord(
    long RowId,
    string TraceId,
    string SpanId,
    string EffectiveModel,
    long StartTimeUnixNano,
    string StartTimeUtc,
    long DurationMs,
    long InputTokens,
    long OutputTokens,
    long CacheReadInputTokens,
    long CacheCreationInputTokens,
    string? InputMessages,
    string? OutputMessages);

public sealed record ToolCallRecord(
    long RowId,
    string SessionId,
    string ToolName,
    string? ToolCallId,
    bool IsError,
    string? ErrorType,
    long DurationMs,
    string? ArgumentsExcerpt,
    string? ResultExcerpt,
    long StartTimeUnixNano,
    string StartTimeUtc,
    string? AttributesJson = null,
    string? TraceId = null);

public sealed class TelemetryRepository
{
    private readonly string _connectionString;
    private readonly string _dbPath;

    public TelemetryRepository(string dbPath)
    {
        if (string.IsNullOrWhiteSpace(dbPath))
            throw new ArgumentException("Database path cannot be empty.", nameof(dbPath));

        _dbPath = Path.GetFullPath(dbPath);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = true
        }.ToString();
    }

    public string DbPath => _dbPath;

    public async Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken = default)
    {
        var dir = Path.GetDirectoryName(_dbPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(cancellationToken);
        await SqliteSchema.ConfigureConnectionAsync(conn, cancellationToken);
        return conn;
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await using var conn = await OpenConnectionAsync(cancellationToken);
        await SqliteSchema.InitializeAsync(conn, cancellationToken);
    }

    public async Task<IngestFileState?> GetIngestFileStateAsync(string filePath, CancellationToken cancellationToken = default)
    {
        await using var conn = await OpenConnectionAsync(cancellationToken);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT file_path, first_line_sha256, last_byte_offset, last_file_size, ingested_span_count, last_ingested_at_utc
            FROM ingest_files
            WHERE file_path = $path;
            """;
        cmd.Parameters.AddWithValue("$path", filePath);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            return null;

        return ReadIngestFileState(reader);
    }

    public async Task<IngestFileState?> FindIngestFileByHashAsync(string firstLineSha256, CancellationToken cancellationToken = default)
    {
        await using var conn = await OpenConnectionAsync(cancellationToken);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT file_path, first_line_sha256, last_byte_offset, last_file_size, ingested_span_count, last_ingested_at_utc
            FROM ingest_files
            WHERE first_line_sha256 = $hash
            ORDER BY last_byte_offset DESC
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$hash", firstLineSha256);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            return null;

        return ReadIngestFileState(reader);
    }

    public async Task UpsertIngestFileStateAsync(IngestFileState state, CancellationToken cancellationToken = default)
    {
        await using var conn = await OpenConnectionAsync(cancellationToken);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO ingest_files (
                file_path, first_line_sha256, last_byte_offset, last_file_size, ingested_span_count, last_ingested_at_utc
            )
            VALUES (
                $path, $hash, $offset, $size, $count, $updated
            )
            ON CONFLICT(file_path) DO UPDATE SET
                first_line_sha256 = excluded.first_line_sha256,
                last_byte_offset = excluded.last_byte_offset,
                last_file_size = excluded.last_file_size,
                ingested_span_count = excluded.ingested_span_count,
                last_ingested_at_utc = excluded.last_ingested_at_utc;
            """;
        cmd.Parameters.AddWithValue("$path", state.FilePath);
        cmd.Parameters.AddWithValue("$hash", (object?)state.FirstLineSha256 ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$offset", state.LastByteOffset);
        cmd.Parameters.AddWithValue("$size", state.LastFileSize);
        cmd.Parameters.AddWithValue("$count", state.IngestedSpanCount);
        cmd.Parameters.AddWithValue("$updated", state.LastIngestedAtUtc);

        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<BatchInsertResult> InsertSpansBatchAsync(
        IReadOnlyList<ParsedSpan> spans,
        CancellationToken cancellationToken = default)
    {
        if (spans.Count == 0)
            return new BatchInsertResult(0, 0, 0);

        await using var conn = await OpenConnectionAsync(cancellationToken);
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken);

        var nowUtc = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
        var touchedSessions = new HashSet<string>(StringComparer.Ordinal);
        int inserted = 0;
        int skipped = 0;

        using var upsertSessionCmd = conn.CreateCommand();
        upsertSessionCmd.Transaction = tx;
        upsertSessionCmd.CommandText = """
            INSERT INTO sessions (session_id, source_client, started_at_utc, ended_at_utc, updated_at_utc)
            VALUES ($sid, $client, $start, $end, $updated)
            ON CONFLICT(session_id) DO UPDATE SET
                source_client = CASE
                    WHEN sessions.source_client = 'unknown' AND excluded.source_client != 'unknown'
                    THEN excluded.source_client
                    ELSE sessions.source_client
                END,
                started_at_utc = MIN(sessions.started_at_utc, excluded.started_at_utc),
                ended_at_utc = MAX(sessions.ended_at_utc, excluded.ended_at_utc),
                updated_at_utc = excluded.updated_at_utc
            WHERE excluded.started_at_utc < sessions.started_at_utc
               OR excluded.ended_at_utc > sessions.ended_at_utc
               OR (sessions.source_client = 'unknown' AND excluded.source_client != 'unknown');
            """;
        var pSid = upsertSessionCmd.Parameters.Add("$sid", SqliteType.Text);
        var pClient = upsertSessionCmd.Parameters.Add("$client", SqliteType.Text);
        var pSessStart = upsertSessionCmd.Parameters.Add("$start", SqliteType.Text);
        var pSessEnd = upsertSessionCmd.Parameters.Add("$end", SqliteType.Text);
        var pSessUpdated = upsertSessionCmd.Parameters.Add("$updated", SqliteType.Text);

        using var insertSpanCmd = conn.CreateCommand();
        insertSpanCmd.Transaction = tx;
        insertSpanCmd.CommandText = """
            INSERT OR IGNORE INTO spans (
                trace_id, span_id, parent_span_id, session_id, span_name,
                operation_name, provider_name, request_model, response_model,
                start_time_unix_nano, end_time_unix_nano, start_time_utc, duration_ms,
                status_code, status_message,
                input_tokens, output_tokens, cache_read_input_tokens, cache_creation_input_tokens,
                finish_reasons, input_messages, output_messages, attributes_json
            )
            VALUES (
                $traceId, $spanId, $parentSpanId, $sessionId, $spanName,
                $opName, $provider, $reqModel, $resModel,
                $startNs, $endNs, $startUtc, $durationMs,
                $statusCode, $statusMsg,
                $inTok, $outTok, $cacheReadTok, $cacheCreateTok,
                $finishReasons, $inMsg, $outMsg, $attrsJson
            );
            """;

        var pTraceId = insertSpanCmd.Parameters.Add("$traceId", SqliteType.Text);
        var pSpanId = insertSpanCmd.Parameters.Add("$spanId", SqliteType.Text);
        var pParentSpanId = insertSpanCmd.Parameters.Add("$parentSpanId", SqliteType.Text);
        var pSpanSessionId = insertSpanCmd.Parameters.Add("$sessionId", SqliteType.Text);
        var pSpanName = insertSpanCmd.Parameters.Add("$spanName", SqliteType.Text);
        var pOpName = insertSpanCmd.Parameters.Add("$opName", SqliteType.Text);
        var pProvider = insertSpanCmd.Parameters.Add("$provider", SqliteType.Text);
        var pReqModel = insertSpanCmd.Parameters.Add("$reqModel", SqliteType.Text);
        var pResModel = insertSpanCmd.Parameters.Add("$resModel", SqliteType.Text);
        var pStartNs = insertSpanCmd.Parameters.Add("$startNs", SqliteType.Integer);
        var pEndNs = insertSpanCmd.Parameters.Add("$endNs", SqliteType.Integer);
        var pStartUtc = insertSpanCmd.Parameters.Add("$startUtc", SqliteType.Text);
        var pDurationMs = insertSpanCmd.Parameters.Add("$durationMs", SqliteType.Integer);
        var pStatusCode = insertSpanCmd.Parameters.Add("$statusCode", SqliteType.Text);
        var pStatusMsg = insertSpanCmd.Parameters.Add("$statusMsg", SqliteType.Text);
        var pInTok = insertSpanCmd.Parameters.Add("$inTok", SqliteType.Integer);
        var pOutTok = insertSpanCmd.Parameters.Add("$outTok", SqliteType.Integer);
        var pCacheReadTok = insertSpanCmd.Parameters.Add("$cacheReadTok", SqliteType.Integer);
        var pCacheCreateTok = insertSpanCmd.Parameters.Add("$cacheCreateTok", SqliteType.Integer);
        var pFinishReasons = insertSpanCmd.Parameters.Add("$finishReasons", SqliteType.Text);
        var pInMsg = insertSpanCmd.Parameters.Add("$inMsg", SqliteType.Text);
        var pOutMsg = insertSpanCmd.Parameters.Add("$outMsg", SqliteType.Text);
        var pAttrsJson = insertSpanCmd.Parameters.Add("$attrsJson", SqliteType.Text);

        using var lastRowIdCmd = conn.CreateCommand();
        lastRowIdCmd.Transaction = tx;
        lastRowIdCmd.CommandText = "SELECT last_insert_rowid();";

        using var insertToolCmd = conn.CreateCommand();
        insertToolCmd.Transaction = tx;
        insertToolCmd.CommandText = """
            INSERT OR IGNORE INTO tool_calls (
                span_row_id, session_id, trace_id, span_id, tool_name, tool_call_id,
                is_error, error_type, duration_ms, arguments_excerpt, result_excerpt,
                start_time_unix_nano, start_time_utc
            )
            VALUES (
                $spanRowId, $sessionId, $traceId, $spanId, $toolName, $toolCallId,
                $isError, $errorType, $durationMs, $argsExcerpt, $resExcerpt,
                $startNs, $startUtc
            );
            """;

        var pToolSpanRowId = insertToolCmd.Parameters.Add("$spanRowId", SqliteType.Integer);
        var pToolSessionId = insertToolCmd.Parameters.Add("$sessionId", SqliteType.Text);
        var pToolTraceId = insertToolCmd.Parameters.Add("$traceId", SqliteType.Text);
        var pToolSpanId = insertToolCmd.Parameters.Add("$spanId", SqliteType.Text);
        var pToolName = insertToolCmd.Parameters.Add("$toolName", SqliteType.Text);
        var pToolCallId = insertToolCmd.Parameters.Add("$toolCallId", SqliteType.Text);
        var pToolIsError = insertToolCmd.Parameters.Add("$isError", SqliteType.Integer);
        var pToolErrorType = insertToolCmd.Parameters.Add("$errorType", SqliteType.Text);
        var pToolDurationMs = insertToolCmd.Parameters.Add("$durationMs", SqliteType.Integer);
        var pToolArgs = insertToolCmd.Parameters.Add("$argsExcerpt", SqliteType.Text);
        var pToolResult = insertToolCmd.Parameters.Add("$resExcerpt", SqliteType.Text);
        var pToolStartNs = insertToolCmd.Parameters.Add("$startNs", SqliteType.Integer);
        var pToolStartUtc = insertToolCmd.Parameters.Add("$startUtc", SqliteType.Text);

        foreach (var span in spans)
        {
            pSid.Value = span.SessionId;
            pClient.Value = span.SourceClient;
            pSessStart.Value = span.StartTimeUtc;
            pSessEnd.Value = span.EndTimeUtc;
            pSessUpdated.Value = nowUtc;
            await upsertSessionCmd.ExecuteNonQueryAsync(cancellationToken);

            pTraceId.Value = span.TraceId;
            pSpanId.Value = span.SpanId;
            pParentSpanId.Value = (object?)span.ParentSpanId ?? DBNull.Value;
            pSpanSessionId.Value = span.SessionId;
            pSpanName.Value = span.SpanName;
            pOpName.Value = (object?)span.OperationName ?? DBNull.Value;
            pProvider.Value = (object?)span.ProviderName ?? DBNull.Value;
            pReqModel.Value = (object?)span.RequestModel ?? DBNull.Value;
            pResModel.Value = (object?)span.ResponseModel ?? DBNull.Value;
            pStartNs.Value = span.StartTimeUnixNano;
            pEndNs.Value = span.EndTimeUnixNano;
            pStartUtc.Value = span.StartTimeUtc;
            pDurationMs.Value = span.DurationMs;
            pStatusCode.Value = span.StatusCode;
            pStatusMsg.Value = (object?)span.StatusMessage ?? DBNull.Value;
            pInTok.Value = (object?)span.InputTokens ?? DBNull.Value;
            pOutTok.Value = (object?)span.OutputTokens ?? DBNull.Value;
            pCacheReadTok.Value = (object?)span.CacheReadInputTokens ?? DBNull.Value;
            pCacheCreateTok.Value = (object?)span.CacheCreationInputTokens ?? DBNull.Value;
            pFinishReasons.Value = (object?)span.FinishReasons ?? DBNull.Value;
            pInMsg.Value = (object?)span.InputMessages ?? DBNull.Value;
            pOutMsg.Value = (object?)span.OutputMessages ?? DBNull.Value;
            pAttrsJson.Value = (object?)span.AttributesJson ?? DBNull.Value;

            var affected = await insertSpanCmd.ExecuteNonQueryAsync(cancellationToken);
            if (affected == 0)
            {
                skipped++;
                continue;
            }

            inserted++;
            touchedSessions.Add(span.SessionId);

            if (span.ToolCall is not null)
            {
                var rowId = (long)(await lastRowIdCmd.ExecuteScalarAsync(cancellationToken) ?? 0L);
                pToolSpanRowId.Value = rowId;
                pToolSessionId.Value = span.SessionId;
                pToolTraceId.Value = span.TraceId;
                pToolSpanId.Value = span.SpanId;
                pToolName.Value = span.ToolCall.ToolName;
                pToolCallId.Value = (object?)span.ToolCall.ToolCallId ?? DBNull.Value;
                pToolIsError.Value = span.ToolCall.IsError ? 1 : 0;
                pToolErrorType.Value = (object?)span.ToolCall.ErrorType ?? DBNull.Value;
                pToolDurationMs.Value = span.DurationMs;
                pToolArgs.Value = (object?)span.ToolCall.ArgumentsExcerpt ?? DBNull.Value;
                pToolResult.Value = (object?)span.ToolCall.ResultExcerpt ?? DBNull.Value;
                pToolStartNs.Value = span.StartTimeUnixNano;
                pToolStartUtc.Value = span.StartTimeUtc;
                await insertToolCmd.ExecuteNonQueryAsync(cancellationToken);
            }
        }

        // Recompute touched sessions strictly from v_chat_spans (gen_ai.operation.name == 'chat')
        // and tool_calls so invoke_agent parent spans are never double-counted.
        using var recalcCmd = conn.CreateCommand();
        recalcCmd.Transaction = tx;
        recalcCmd.CommandText = """
            UPDATE sessions
            SET
                chat_turns = COALESCE((SELECT COUNT(*) FROM v_chat_spans c WHERE c.session_id = sessions.session_id), 0),
                total_input_tokens = COALESCE((SELECT SUM(c.input_tokens) FROM v_chat_spans c WHERE c.session_id = sessions.session_id), 0),
                total_output_tokens = COALESCE((SELECT SUM(c.output_tokens) FROM v_chat_spans c WHERE c.session_id = sessions.session_id), 0),
                total_cache_read_tokens = COALESCE((SELECT SUM(c.cache_read_input_tokens) FROM v_chat_spans c WHERE c.session_id = sessions.session_id), 0),
                total_cache_creation_tokens = COALESCE((SELECT SUM(c.cache_creation_input_tokens) FROM v_chat_spans c WHERE c.session_id = sessions.session_id), 0),
                primary_model = (
                    SELECT c.effective_model
                    FROM v_chat_spans c
                    WHERE c.session_id = sessions.session_id
                    GROUP BY c.effective_model
                    ORDER BY COUNT(*) DESC, SUM(c.input_tokens) DESC, c.effective_model ASC
                    LIMIT 1
                ),
                tool_call_count = COALESCE((SELECT COUNT(*) FROM tool_calls t WHERE t.session_id = sessions.session_id), 0),
                tool_error_count = COALESCE((SELECT SUM(t.is_error) FROM tool_calls t WHERE t.session_id = sessions.session_id), 0),
                updated_at_utc = $updated
            WHERE session_id = $sid;
            """;
        var pRecalcSid = recalcCmd.Parameters.Add("$sid", SqliteType.Text);
        var pRecalcUpdated = recalcCmd.Parameters.Add("$updated", SqliteType.Text);
        pRecalcUpdated.Value = nowUtc;

        foreach (var sid in touchedSessions)
        {
            pRecalcSid.Value = sid;
            await recalcCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        await tx.CommitAsync(cancellationToken);
        return new BatchInsertResult(inserted, skipped, touchedSessions.Count, touchedSessions);
    }

    public async Task<IReadOnlyList<SessionAnalysisData>> GetSessionsForAnalysisAsync(
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        CancellationToken cancellationToken = default)
    {
        var fromStr = FormatUtc(fromUtc);
        var toStr = FormatUtc(toUtc);

        await using var conn = await OpenConnectionAsync(cancellationToken);

        var sessionMeta = new Dictionary<string, (string SourceClient, string StartedAtUtc, string EndedAtUtc)>(StringComparer.Ordinal);
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT s.session_id, s.source_client, s.started_at_utc, s.ended_at_utc
                FROM sessions s
                WHERE EXISTS (
                    SELECT 1 FROM spans sp
                    WHERE sp.session_id = s.session_id
                      AND sp.start_time_utc >= $from
                      AND sp.start_time_utc < $to
                )
                ORDER BY s.started_at_utc ASC;
                """;
            cmd.Parameters.AddWithValue("$from", fromStr);
            cmd.Parameters.AddWithValue("$to", toStr);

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

        var repoBySession = new Dictionary<string, string>(StringComparer.Ordinal);
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT session_id, attributes_json
                FROM spans
                WHERE start_time_utc >= $from
                  AND start_time_utc < $to
                  AND attributes_json IS NOT NULL
                ORDER BY start_time_unix_nano ASC, id ASC;
                """;
            cmd.Parameters.AddWithValue("$from", fromStr);
            cmd.Parameters.AddWithValue("$to", toStr);

            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var sid = reader.GetString(0);
                if (!sessionMeta.ContainsKey(sid) || repoBySession.ContainsKey(sid))
                    continue;

                var repo = ToolClassifier.ExtractRepository(reader.GetString(1));
                if (!string.IsNullOrEmpty(repo))
                    repoBySession[sid] = repo;
            }
        }

        var chatBySession = new Dictionary<string, List<ChatSpanRecord>>(StringComparer.Ordinal);
        using (var cmd = conn.CreateCommand())
        {
            // Strictly query v_chat_spans (operation_name = 'chat') to guarantee no double counting.
            cmd.CommandText = """
                SELECT
                    id, session_id, trace_id, span_id, effective_model,
                    start_time_unix_nano, start_time_utc, duration_ms,
                    input_tokens, output_tokens, cache_read_input_tokens, cache_creation_input_tokens,
                    input_messages, output_messages
                FROM v_chat_spans
                WHERE start_time_utc >= $from AND start_time_utc < $to
                ORDER BY session_id ASC, start_time_unix_nano ASC;
                """;
            cmd.Parameters.AddWithValue("$from", fromStr);
            cmd.Parameters.AddWithValue("$to", toStr);

            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var sid = reader.GetString(1);
                if (!chatBySession.TryGetValue(sid, out var list))
                {
                    list = [];
                    chatBySession[sid] = list;
                }

                list.Add(new ChatSpanRecord(
                    RowId: reader.GetInt64(0),
                    TraceId: reader.GetString(2),
                    SpanId: reader.GetString(3),
                    EffectiveModel: reader.GetString(4),
                    StartTimeUnixNano: reader.GetInt64(5),
                    StartTimeUtc: reader.GetString(6),
                    DurationMs: reader.GetInt64(7),
                    InputTokens: reader.GetInt64(8),
                    OutputTokens: reader.GetInt64(9),
                    CacheReadInputTokens: reader.GetInt64(10),
                    CacheCreationInputTokens: reader.GetInt64(11),
                    InputMessages: reader.IsDBNull(12) ? null : reader.GetString(12),
                    OutputMessages: reader.IsDBNull(13) ? null : reader.GetString(13)));
            }
        }

        var toolsBySession = new Dictionary<string, List<ToolCallRecord>>(StringComparer.Ordinal);
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT
                    tc.id, tc.session_id, tc.tool_name, tc.tool_call_id, tc.is_error, tc.error_type,
                    tc.duration_ms, tc.arguments_excerpt, tc.result_excerpt,
                    tc.start_time_unix_nano, tc.start_time_utc, sp.attributes_json, sp.trace_id
                FROM tool_calls tc
                LEFT JOIN spans sp ON sp.id = tc.span_row_id
                WHERE tc.start_time_utc >= $from AND tc.start_time_utc < $to
                ORDER BY tc.session_id ASC, tc.start_time_unix_nano ASC;
                """;
            cmd.Parameters.AddWithValue("$from", fromStr);
            cmd.Parameters.AddWithValue("$to", toStr);

            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var sid = reader.GetString(1);
                if (!toolsBySession.TryGetValue(sid, out var list))
                {
                    list = [];
                    toolsBySession[sid] = list;
                }

                list.Add(new ToolCallRecord(
                    RowId: reader.GetInt64(0),
                    SessionId: sid,
                    ToolName: reader.GetString(2),
                    ToolCallId: reader.IsDBNull(3) ? null : reader.GetString(3),
                    IsError: reader.GetInt64(4) != 0,
                    ErrorType: reader.IsDBNull(5) ? null : reader.GetString(5),
                    DurationMs: reader.GetInt64(6),
                    ArgumentsExcerpt: reader.IsDBNull(7) ? null : reader.GetString(7),
                    ResultExcerpt: reader.IsDBNull(8) ? null : reader.GetString(8),
                    StartTimeUnixNano: reader.GetInt64(9),
                    StartTimeUtc: reader.GetString(10),
                    AttributesJson: reader.IsDBNull(11) ? null : reader.GetString(11),
                    TraceId: reader.IsDBNull(12) ? null : reader.GetString(12)));
            }
        }

        var result = new List<SessionAnalysisData>(sessionMeta.Count);
        foreach (var (sid, meta) in sessionMeta)
        {
            chatBySession.TryGetValue(sid, out var chats);
            toolsBySession.TryGetValue(sid, out var tools);
            repoBySession.TryGetValue(sid, out var repo);
            result.Add(new SessionAnalysisData(
                SessionId: sid,
                SourceClient: meta.SourceClient,
                StartedAtUtc: meta.StartedAtUtc,
                EndedAtUtc: meta.EndedAtUtc,
                ChatSpans: chats ?? [],
                ToolCalls: tools ?? [],
                Repository: repo));
        }

        return result;
    }

    public async Task<PurgeResult> PurgeAsync(
        DateTimeOffset cutoffUtc,
        bool dryRun,
        bool vacuum,
        CancellationToken cancellationToken = default)
    {
        var cutoffStr = FormatUtc(cutoffUtc);
        await using var conn = await OpenConnectionAsync(cancellationToken);

        int sessionsCount;
        int spansCount;
        int toolCallsCount;

        using (var countCmd = conn.CreateCommand())
        {
            countCmd.CommandText = """
                SELECT
                    (SELECT COUNT(*) FROM sessions s
                     WHERE s.ended_at_utc < $cutoff
                        OR (EXISTS (SELECT 1 FROM spans sp WHERE sp.session_id = s.session_id AND sp.start_time_utc < $cutoff)
                            AND NOT EXISTS (SELECT 1 FROM spans sp WHERE sp.session_id = s.session_id AND sp.start_time_utc >= $cutoff))),
                    (SELECT COUNT(*) FROM spans WHERE start_time_utc < $cutoff OR session_id IN (SELECT session_id FROM sessions WHERE ended_at_utc < $cutoff)),
                    (SELECT COUNT(*) FROM tool_calls WHERE start_time_utc < $cutoff OR session_id IN (SELECT session_id FROM sessions WHERE ended_at_utc < $cutoff));
                """;
            countCmd.Parameters.AddWithValue("$cutoff", cutoffStr);
            await using var reader = await countCmd.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            sessionsCount = reader.GetInt32(0);
            spansCount = reader.GetInt32(1);
            toolCallsCount = reader.GetInt32(2);
        }

        if (dryRun)
        {
            return new PurgeResult
            {
                CutoffUtc = cutoffStr,
                DryRun = true,
                SessionsAffected = sessionsCount,
                SpansAffected = spansCount,
                ToolCallsAffected = toolCallsCount,
                VacuumExecuted = false
            };
        }

        await using (var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken))
        {
            // Identify sessions that straddle the cutoff so we can delete empty ones
            // or recompute aggregates for surviving sessions after partial span deletion.
            var partiallyAffectedSessions = new List<string>();
            using (var findStraddling = conn.CreateCommand())
            {
                findStraddling.Transaction = tx;
                findStraddling.CommandText = """
                    SELECT DISTINCT sp.session_id
                    FROM spans sp
                    INNER JOIN sessions s ON s.session_id = sp.session_id
                    WHERE sp.start_time_utc < $cutoff
                      AND s.ended_at_utc >= $cutoff;
                    """;
                findStraddling.Parameters.AddWithValue("$cutoff", cutoffStr);
                await using var reader = await findStraddling.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    partiallyAffectedSessions.Add(reader.GetString(0));
                }
            }

            // Explicitly delete child tables first so AFTER DELETE triggers on `spans`
            // fire reliably and keep `spans_fts` synchronized (SQLite ON DELETE CASCADE
            // does not fire child triggers).
            using (var delTools = conn.CreateCommand())
            {
                delTools.Transaction = tx;
                delTools.CommandText = """
                    DELETE FROM tool_calls
                    WHERE start_time_utc < $cutoff
                       OR session_id IN (SELECT session_id FROM sessions WHERE ended_at_utc < $cutoff);
                    """;
                delTools.Parameters.AddWithValue("$cutoff", cutoffStr);
                toolCallsCount = await delTools.ExecuteNonQueryAsync(cancellationToken);
            }

            using (var delSpans = conn.CreateCommand())
            {
                delSpans.Transaction = tx;
                delSpans.CommandText = """
                    DELETE FROM spans
                    WHERE start_time_utc < $cutoff
                       OR session_id IN (SELECT session_id FROM sessions WHERE ended_at_utc < $cutoff);
                    """;
                delSpans.Parameters.AddWithValue("$cutoff", cutoffStr);
                spansCount = await delSpans.ExecuteNonQueryAsync(cancellationToken);
            }

            using (var delSessions = conn.CreateCommand())
            {
                delSessions.Transaction = tx;
                delSessions.CommandText = "DELETE FROM sessions WHERE ended_at_utc < $cutoff;";
                delSessions.Parameters.AddWithValue("$cutoff", cutoffStr);
                sessionsCount = await delSessions.ExecuteNonQueryAsync(cancellationToken);
            }

            if (partiallyAffectedSessions.Count > 0)
            {
                var nowUtc = FormatUtc(DateTimeOffset.UtcNow);

                using var delEmptySessionCmd = conn.CreateCommand();
                delEmptySessionCmd.Transaction = tx;
                delEmptySessionCmd.CommandText = """
                    DELETE FROM sessions
                    WHERE session_id = $sid
                      AND NOT EXISTS (SELECT 1 FROM spans sp WHERE sp.session_id = $sid);
                    """;
                var pDelSid = delEmptySessionCmd.Parameters.Add("$sid", SqliteType.Text);

                using var recalcSurvivingCmd = conn.CreateCommand();
                recalcSurvivingCmd.Transaction = tx;
                recalcSurvivingCmd.CommandText = """
                    UPDATE sessions
                    SET
                        started_at_utc = COALESCE((SELECT MIN(sp.start_time_utc) FROM spans sp WHERE sp.session_id = sessions.session_id), started_at_utc),
                        chat_turns = COALESCE((SELECT COUNT(*) FROM v_chat_spans c WHERE c.session_id = sessions.session_id), 0),
                        total_input_tokens = COALESCE((SELECT SUM(c.input_tokens) FROM v_chat_spans c WHERE c.session_id = sessions.session_id), 0),
                        total_output_tokens = COALESCE((SELECT SUM(c.output_tokens) FROM v_chat_spans c WHERE c.session_id = sessions.session_id), 0),
                        total_cache_read_tokens = COALESCE((SELECT SUM(c.cache_read_input_tokens) FROM v_chat_spans c WHERE c.session_id = sessions.session_id), 0),
                        total_cache_creation_tokens = COALESCE((SELECT SUM(c.cache_creation_input_tokens) FROM v_chat_spans c WHERE c.session_id = sessions.session_id), 0),
                        primary_model = (
                            SELECT c.effective_model
                            FROM v_chat_spans c
                            WHERE c.session_id = sessions.session_id
                            GROUP BY c.effective_model
                            ORDER BY COUNT(*) DESC, SUM(c.input_tokens) DESC, c.effective_model ASC
                            LIMIT 1
                        ),
                        tool_call_count = COALESCE((SELECT COUNT(*) FROM tool_calls t WHERE t.session_id = sessions.session_id), 0),
                        tool_error_count = COALESCE((SELECT SUM(t.is_error) FROM tool_calls t WHERE t.session_id = sessions.session_id), 0),
                        updated_at_utc = $updated
                    WHERE session_id = $sid;
                    """;
                var pSurvSid = recalcSurvivingCmd.Parameters.Add("$sid", SqliteType.Text);
                var pSurvUpdated = recalcSurvivingCmd.Parameters.Add("$updated", SqliteType.Text);
                pSurvUpdated.Value = nowUtc;

                foreach (var sid in partiallyAffectedSessions)
                {
                    pDelSid.Value = sid;
                    var deletedEmpty = await delEmptySessionCmd.ExecuteNonQueryAsync(cancellationToken);
                    if (deletedEmpty > 0)
                    {
                        sessionsCount += deletedEmpty;
                    }
                    else
                    {
                        pSurvSid.Value = sid;
                        await recalcSurvivingCmd.ExecuteNonQueryAsync(cancellationToken);
                    }
                }
            }

            await tx.CommitAsync(cancellationToken);
        }

        bool vacuumed = false;
        if (vacuum)
        {
            using var vacCmd = conn.CreateCommand();
            vacCmd.CommandText = """
                PRAGMA wal_checkpoint(TRUNCATE);
                VACUUM;
                PRAGMA optimize;
                """;
            await vacCmd.ExecuteNonQueryAsync(cancellationToken);
            vacuumed = true;
        }
        else
        {
            using var optCmd = conn.CreateCommand();
            optCmd.CommandText = "PRAGMA optimize;";
            await optCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        return new PurgeResult
        {
            CutoffUtc = cutoffStr,
            DryRun = false,
            SessionsAffected = sessionsCount,
            SpansAffected = spansCount,
            ToolCallsAffected = toolCallsCount,
            VacuumExecuted = vacuumed
        };
    }

    public async Task<DatabaseStats> GetDatabaseStatsAsync(CancellationToken cancellationToken = default)
    {
        await using var conn = await OpenConnectionAsync(cancellationToken);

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

        var topModels = new List<ModelCountStat>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT effective_model, COUNT(*), SUM(input_tokens), SUM(cache_read_input_tokens)
                FROM v_chat_spans
                GROUP BY effective_model
                ORDER BY SUM(input_tokens) DESC, COUNT(*) DESC, effective_model ASC
                LIMIT 10;
                """;
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var inTok = reader.GetInt64(2);
                var cacheRead = reader.GetInt64(3);
                topModels.Add(new ModelCountStat(
                    Model: reader.GetString(0),
                    ChatTurns: reader.GetInt32(1),
                    InputTokens: inTok,
                    CacheReadInputTokens: cacheRead,
                    WeightedCacheHitRatePct: MetricsCalculator.ComputeWeightedCacheHitRatePct(cacheRead, inTok)));
            }
        }

        long dbSize = File.Exists(_dbPath) ? new FileInfo(_dbPath).Length : 0;
        var walPath = _dbPath + "-wal";
        long walSize = File.Exists(walPath) ? new FileInfo(walPath).Length : 0;

        return new DatabaseStats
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
    }

    public Task<IReadOnlyList<SearchHit>> SearchMessagesAsync(
        string query,
        int limit = 20,
        CancellationToken cancellationToken = default) =>
        SearchMessagesAsync(query, limit, filter: null, cancellationToken);

    public async Task<IReadOnlyList<SearchHit>> SearchMessagesAsync(
        string query,
        int limit,
        SearchFilter? filter,
        CancellationToken cancellationToken = default)
    {
        var trimmed = query.Trim();
        if (string.IsNullOrEmpty(trimmed))
            return [];

        limit = Math.Clamp(limit, 1, 200);
        await using var conn = await OpenConnectionAsync(cancellationToken);

        var tokens = trimmed
            .Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        // FTS5 trigram requires >= 3 Unicode scalar values per token; use SQL LIKE for shorter tokens.
        var ftsTokens = tokens.Where(t => CountRunes(t) >= 3).ToList();
        var shortTokens = tokens.Where(t => CountRunes(t) < 3).ToList();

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
            cmd.Parameters.AddWithValue("$q", BuildSafeTrigramQuery(ftsTokens));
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
            cmd.Parameters.AddWithValue(paramName, $"%{EscapeLike(shortTokens[i])}%");
        }

        if (filter is not null)
        {
            if (!string.IsNullOrWhiteSpace(filter.SessionId))
            {
                sql.AppendLine();
                sql.Append("  AND s.session_id = $filterSessionId");
                cmd.Parameters.AddWithValue("$filterSessionId", filter.SessionId.Trim());
            }

            if (!string.IsNullOrWhiteSpace(filter.OperationName))
            {
                sql.AppendLine();
                sql.Append("  AND s.operation_name = $filterOp");
                cmd.Parameters.AddWithValue("$filterOp", filter.OperationName.Trim().ToLowerInvariant());
            }

            if (filter.FromUtc.HasValue)
            {
                sql.AppendLine();
                sql.Append("  AND s.start_time_utc >= $filterFrom");
                cmd.Parameters.AddWithValue("$filterFrom", FormatUtc(filter.FromUtc.Value));
            }

            if (filter.ToUtc.HasValue)
            {
                sql.AppendLine();
                sql.Append("  AND s.start_time_utc < $filterTo");
                cmd.Parameters.AddWithValue("$filterTo", FormatUtc(filter.ToUtc.Value));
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
                MatchedExcerpt = ExtractSnippet(trimmed, tokens, inputMsg, outputMsg, statusMsg),
                SearchMode = searchMode
            });
        }

        return hits;
    }

    internal static string BuildSafeTrigramQuery(IReadOnlyList<string> validTokens)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < validTokens.Count; i++)
        {
            if (i > 0) sb.Append(" AND ");
            sb.Append('"').Append(validTokens[i].Replace("\"", "\"\"")).Append('"');
        }
        return sb.ToString();
    }

    internal static string EscapeLike(string value) =>
        value.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    internal static int CountRunes(string value)
    {
        int count = 0;
        foreach (var _ in value.EnumerateRunes())
            count++;
        return count;
    }

    internal static string ExtractSnippet(string fullNeedle, IReadOnlyList<string> tokens, params string?[] fields)
    {
        var candidates = new List<string> { fullNeedle };
        foreach (var token in tokens.OrderByDescending(t => t.Length))
        {
            if (!token.Equals(fullNeedle, StringComparison.OrdinalIgnoreCase))
                candidates.Add(token);
        }

        foreach (var needle in candidates)
        {
            foreach (var field in fields)
            {
                if (string.IsNullOrEmpty(field)) continue;
                var idx = field.IndexOf(needle, StringComparison.OrdinalIgnoreCase);
                if (idx >= 0)
                {
                    var start = Math.Max(0, idx - 60);
                    if (start > 0 && char.IsLowSurrogate(field[start]))
                        start++;

                    var remaining = field.Length - start;
                    var len = Math.Min(remaining, 180);
                    var slice = TextSafety.SafeSlice(field[start..], len);
                    var snippet = slice.Replace('\r', ' ').Replace('\n', ' ');
                    return (start > 0 ? "..." : "") + snippet + (start + slice.Length < field.Length ? "..." : "");
                }
            }
        }

        var fallback = fields.FirstOrDefault(f => !string.IsNullOrEmpty(f)) ?? string.Empty;
        fallback = fallback.Replace('\r', ' ').Replace('\n', ' ');
        return fallback.Length > 180 ? TextSafety.SafeSlice(fallback, 180) + "..." : fallback;
    }

    private static IngestFileState ReadIngestFileState(SqliteDataReader reader) =>
        new(
            FilePath: reader.GetString(0),
            FirstLineSha256: reader.IsDBNull(1) ? null : reader.GetString(1),
            LastByteOffset: reader.GetInt64(2),
            LastFileSize: reader.GetInt64(3),
            IngestedSpanCount: reader.GetInt32(4),
            LastIngestedAtUtc: reader.GetString(5));

    public static string FormatUtc(DateTimeOffset dto) =>
        dto.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
}
