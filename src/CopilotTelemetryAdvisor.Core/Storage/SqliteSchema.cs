using Microsoft.Data.Sqlite;

namespace CopilotTelemetryAdvisor.Core.Storage;

public static class SqliteSchema
{
    private const string SchemaSql = """
        CREATE TABLE IF NOT EXISTS ingest_files (
            file_path            TEXT PRIMARY KEY,
            first_line_sha256    TEXT,
            last_byte_offset     INTEGER NOT NULL DEFAULT 0,
            last_file_size       INTEGER NOT NULL DEFAULT 0,
            ingested_span_count  INTEGER NOT NULL DEFAULT 0,
            last_ingested_at_utc TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS idx_ingest_files_hash ON ingest_files(first_line_sha256);

        CREATE TABLE IF NOT EXISTS sessions (
            session_id                  TEXT PRIMARY KEY,
            source_client               TEXT NOT NULL DEFAULT 'unknown',
            started_at_utc              TEXT NOT NULL,
            ended_at_utc                TEXT NOT NULL,
            primary_model               TEXT,
            chat_turns                  INTEGER NOT NULL DEFAULT 0,
            tool_call_count             INTEGER NOT NULL DEFAULT 0,
            tool_error_count            INTEGER NOT NULL DEFAULT 0,
            total_input_tokens          INTEGER NOT NULL DEFAULT 0,
            total_output_tokens         INTEGER NOT NULL DEFAULT 0,
            total_cache_read_tokens     INTEGER NOT NULL DEFAULT 0,
            total_cache_creation_tokens INTEGER NOT NULL DEFAULT 0,
            updated_at_utc              TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS idx_sessions_started_at ON sessions(started_at_utc);
        CREATE INDEX IF NOT EXISTS idx_sessions_ended_at   ON sessions(ended_at_utc);

        CREATE TABLE IF NOT EXISTS spans (
            id                          INTEGER PRIMARY KEY AUTOINCREMENT,
            trace_id                    TEXT NOT NULL,
            span_id                     TEXT NOT NULL,
            parent_span_id              TEXT,
            session_id                  TEXT NOT NULL REFERENCES sessions(session_id) ON DELETE CASCADE,
            span_name                   TEXT NOT NULL,
            operation_name              TEXT,
            provider_name               TEXT,
            request_model               TEXT,
            response_model              TEXT,
            start_time_unix_nano        INTEGER NOT NULL,
            end_time_unix_nano          INTEGER NOT NULL,
            start_time_utc              TEXT NOT NULL,
            duration_ms                 INTEGER NOT NULL,
            status_code                 TEXT NOT NULL DEFAULT 'UNSET',
            status_message              TEXT,
            input_tokens                INTEGER,
            output_tokens               INTEGER,
            cache_read_input_tokens     INTEGER,
            cache_creation_input_tokens INTEGER,
            finish_reasons              TEXT,
            input_messages              TEXT,
            output_messages             TEXT,
            attributes_json             TEXT,
            UNIQUE(trace_id, span_id)
        );
        CREATE INDEX IF NOT EXISTS idx_spans_session_time ON spans(session_id, start_time_unix_nano);
        CREATE INDEX IF NOT EXISTS idx_spans_op_time      ON spans(operation_name, start_time_utc);
        CREATE INDEX IF NOT EXISTS idx_spans_start_utc    ON spans(start_time_utc);

        CREATE TABLE IF NOT EXISTS tool_calls (
            id                   INTEGER PRIMARY KEY AUTOINCREMENT,
            span_row_id          INTEGER NOT NULL UNIQUE REFERENCES spans(id) ON DELETE CASCADE,
            session_id           TEXT NOT NULL REFERENCES sessions(session_id) ON DELETE CASCADE,
            trace_id             TEXT NOT NULL,
            span_id              TEXT NOT NULL,
            tool_name            TEXT NOT NULL,
            tool_call_id         TEXT,
            is_error             INTEGER NOT NULL DEFAULT 0,
            error_type           TEXT,
            duration_ms          INTEGER NOT NULL,
            arguments_excerpt    TEXT,
            result_excerpt       TEXT,
            start_time_unix_nano INTEGER NOT NULL,
            start_time_utc       TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS idx_tool_calls_session_seq ON tool_calls(session_id, start_time_unix_nano);
        CREATE INDEX IF NOT EXISTS idx_tool_calls_name_error  ON tool_calls(tool_name, is_error, start_time_utc);

        -- Full-text search index (FTS5 trigram tokenizer supports Japanese/English substring search natively)
        CREATE VIRTUAL TABLE IF NOT EXISTS spans_fts USING fts5(
            input_messages,
            output_messages,
            status_message,
            content='spans',
            content_rowid='id',
            tokenize='trigram'
        );

        CREATE TRIGGER IF NOT EXISTS trg_spans_ai AFTER INSERT ON spans BEGIN
            INSERT INTO spans_fts(rowid, input_messages, output_messages, status_message)
            VALUES (new.id, COALESCE(new.input_messages, ''), COALESCE(new.output_messages, ''), COALESCE(new.status_message, ''));
        END;

        CREATE TRIGGER IF NOT EXISTS trg_spans_ad AFTER DELETE ON spans BEGIN
            INSERT INTO spans_fts(spans_fts, rowid, input_messages, output_messages, status_message)
            VALUES ('delete', old.id, COALESCE(old.input_messages, ''), COALESCE(old.output_messages, ''), COALESCE(old.status_message, ''));
        END;

        CREATE TRIGGER IF NOT EXISTS trg_spans_au AFTER UPDATE OF input_messages, output_messages, status_message ON spans BEGIN
            INSERT INTO spans_fts(spans_fts, rowid, input_messages, output_messages, status_message)
            VALUES ('delete', old.id, COALESCE(old.input_messages, ''), COALESCE(old.output_messages, ''), COALESCE(old.status_message, ''));
            INSERT INTO spans_fts(rowid, input_messages, output_messages, status_message)
            VALUES (new.id, COALESCE(new.input_messages, ''), COALESCE(new.output_messages, ''), COALESCE(new.status_message, ''));
        END;

        -- Safety view: token/cache aggregations MUST target only gen_ai.operation.name == 'chat'
        -- to prevent double-counting with parent invoke_agent spans.
        CREATE VIEW IF NOT EXISTS v_chat_spans AS
        SELECT
            id,
            trace_id,
            span_id,
            parent_span_id,
            session_id,
            span_name,
            operation_name,
            provider_name,
            COALESCE(NULLIF(response_model, ''), NULLIF(request_model, ''), 'unknown') AS effective_model,
            request_model,
            response_model,
            start_time_unix_nano,
            end_time_unix_nano,
            start_time_utc,
            duration_ms,
            status_code,
            status_message,
            COALESCE(input_tokens, 0) AS input_tokens,
            COALESCE(output_tokens, 0) AS output_tokens,
            COALESCE(cache_read_input_tokens, 0) AS cache_read_input_tokens,
            COALESCE(cache_creation_input_tokens, 0) AS cache_creation_input_tokens,
            finish_reasons,
            input_messages,
            output_messages
        FROM spans
        WHERE operation_name = 'chat';
        """;

    public static async Task ConfigureConnectionAsync(SqliteConnection connection, CancellationToken cancellationToken = default)
    {
        using var pragma = connection.CreateCommand();
        pragma.CommandText = """
            PRAGMA synchronous = NORMAL;
            PRAGMA foreign_keys = ON;
            PRAGMA busy_timeout = 5000;
            """;
        await pragma.ExecuteNonQueryAsync(cancellationToken);
    }

    public static async Task InitializeAsync(SqliteConnection connection, CancellationToken cancellationToken = default)
    {
        await ConfigureConnectionAsync(connection, cancellationToken);
        using var walCmd = connection.CreateCommand();
        walCmd.CommandText = "PRAGMA journal_mode = WAL;";
        await walCmd.ExecuteNonQueryAsync(cancellationToken);

        using var cmd = connection.CreateCommand();
        cmd.CommandText = SchemaSql;
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }
}
