using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CopilotTelemetryAdvisor.Core.Models;
using CopilotTelemetryAdvisor.Core.Options;
using CopilotTelemetryAdvisor.Core.Storage;

namespace CopilotTelemetryAdvisor.Core.Ingest;

public sealed class JsonlIngestService
{
    private readonly TelemetryRepository _repository;
    private readonly OtlpJsonlParser _parser;
    private readonly IngestOptions _options;

    public JsonlIngestService(TelemetryRepository repository, IngestOptions? options = null)
    {
        _repository = repository;
        _options = options ?? new IngestOptions();
        _parser = new OtlpJsonlParser(_options);
    }

    public async Task<IngestSummary> IngestDirectoryAsync(string rawDir, CancellationToken cancellationToken = default)
    {
        await _repository.InitializeAsync(cancellationToken);

        var fullDir = Path.GetFullPath(rawDir);
        if (!Directory.Exists(fullDir))
        {
            return new IngestSummary
            {
                Warnings = [$"Raw telemetry directory does not exist: {fullDir}"]
            };
        }

        // Order rotated archive files first (by last write time ascending), active traces.jsonl last
        var files = Directory.EnumerateFiles(fullDir, "*.jsonl", SearchOption.TopDirectoryOnly)
            .Concat(Directory.EnumerateFiles(fullDir, "*.json", SearchOption.TopDirectoryOnly))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(p => new FileInfo(p))
            .OrderBy(fi => fi.Name.Equals("traces.jsonl", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
            .ThenBy(fi => fi.LastWriteTimeUtc)
            .ThenBy(fi => fi.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        int filesWithNewData = 0;
        int linesProcessed = 0;
        int spansParsed = 0;
        int spansInserted = 0;
        int spansSkipped = 0;
        int malformedLines = 0;
        int sessionsUpdated = 0;
        var warnings = new List<string>();

        foreach (var fileInfo in files)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var fileResult = await IngestFileAsync(fileInfo.FullName, cancellationToken);
            if (fileResult.HadNewBytes) filesWithNewData++;
            linesProcessed += fileResult.LinesProcessed;
            spansParsed += fileResult.SpansParsed;
            spansInserted += fileResult.SpansInserted;
            spansSkipped += fileResult.SpansSkipped;
            malformedLines += fileResult.MalformedLines;
            sessionsUpdated += fileResult.SessionsUpdated;
            warnings.AddRange(fileResult.Warnings);
        }

        return new IngestSummary
        {
            FilesScanned = files.Count,
            FilesWithNewData = filesWithNewData,
            LinesProcessed = linesProcessed,
            SpansParsed = spansParsed,
            SpansInserted = spansInserted,
            SpansSkippedDuplicate = spansSkipped,
            MalformedLines = malformedLines,
            SessionsUpdated = sessionsUpdated,
            Warnings = warnings
        };
    }

    private sealed record FileIngestResult(
        bool HadNewBytes,
        int LinesProcessed,
        int SpansParsed,
        int SpansInserted,
        int SpansSkipped,
        int MalformedLines,
        int SessionsUpdated,
        List<string> Warnings);

    private async Task<FileIngestResult> IngestFileAsync(string filePath, CancellationToken cancellationToken)
    {
        var warnings = new List<string>();

        using var fs = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);

        var fileSize = fs.Length;
        if (fileSize == 0)
        {
            return new FileIngestResult(false, 0, 0, 0, 0, 0, 0, warnings);
        }

        var firstLine = ReadFirstCompleteLineBytes(fs);
        if (firstLine is null)
        {
            // File is still mid-write on its very first line; wait for newline on next ingest
            return new FileIngestResult(false, 0, 0, 0, 0, 0, 0, warnings);
        }

        var firstLineHash = ComputeSha256Hex(firstLine);
        var existingState = await _repository.GetIngestFileStateAsync(filePath, cancellationToken);

        long startOffset = 0;
        int priorSpanCount = 0;

        if (existingState is not null)
        {
            // Detect file rotation/truncation: either size shrank or first line hash changed
            if (existingState.FirstLineSha256 == firstLineHash && existingState.LastByteOffset <= fileSize)
            {
                startOffset = existingState.LastByteOffset;
                priorSpanCount = existingState.IngestedSpanCount;
            }
            else
            {
                startOffset = 0;
                priorSpanCount = 0;
            }
        }
        else
        {
            // Rotated file renamed from traces.jsonl -> traces-YYYY...jsonl: inherit offset if hash matches
            var rotatedMatch = await _repository.FindIngestFileByHashAsync(firstLineHash, cancellationToken);
            if (rotatedMatch is not null && rotatedMatch.LastByteOffset <= fileSize)
            {
                startOffset = rotatedMatch.LastByteOffset;
                priorSpanCount = rotatedMatch.IngestedSpanCount;
            }
        }

        if (startOffset >= fileSize)
        {
            // Ensure rotated path is recorded even when 0 additional bytes remain
            if (existingState is null)
            {
                await _repository.UpsertIngestFileStateAsync(
                    new IngestFileState(
                        FilePath: filePath,
                        FirstLineSha256: firstLineHash,
                        LastByteOffset: fileSize,
                        LastFileSize: fileSize,
                        IngestedSpanCount: priorSpanCount,
                        LastIngestedAtUtc: DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture)),
                    cancellationToken);
            }
            return new FileIngestResult(false, 0, 0, 0, 0, 0, 0, warnings);
        }

        fs.Seek(startOffset, SeekOrigin.Begin);

        int linesProcessed = 0;
        int spansParsed = 0;
        int spansInserted = 0;
        int spansSkipped = 0;
        int malformedLines = 0;
        int sessionsUpdated = 0;
        long committedOffset = startOffset;

        var pendingBatch = new List<ParsedSpan>(_options.BatchCommitSize);

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var lineBytes = ReadNextCompleteLineBytes(fs, out var nextOffset);
            if (lineBytes is null)
                break;

            committedOffset = nextOffset;
            var lineText = Encoding.UTF8.GetString(lineBytes).Trim();
            if (string.IsNullOrEmpty(lineText))
                continue;

            linesProcessed++;
            try
            {
                var parsed = _parser.ParseLine(lineText);
                spansParsed += parsed.Count;
                pendingBatch.AddRange(parsed);
            }
            catch (JsonException ex)
            {
                malformedLines++;
                warnings.Add($"Malformed JSON line in '{Path.GetFileName(filePath)}' near byte {committedOffset}: {ex.Message}");
            }

            if (pendingBatch.Count >= _options.BatchCommitSize)
            {
                var res = await _repository.InsertSpansBatchAsync(pendingBatch, cancellationToken);
                spansInserted += res.InsertedCount;
                spansSkipped += res.DuplicateSkippedCount;
                sessionsUpdated += res.SessionsUpdatedCount;
                pendingBatch.Clear();
            }
        }

        if (pendingBatch.Count > 0)
        {
            var res = await _repository.InsertSpansBatchAsync(pendingBatch, cancellationToken);
            spansInserted += res.InsertedCount;
            spansSkipped += res.DuplicateSkippedCount;
            sessionsUpdated += res.SessionsUpdatedCount;
            pendingBatch.Clear();
        }

        await _repository.UpsertIngestFileStateAsync(
            new IngestFileState(
                FilePath: filePath,
                FirstLineSha256: firstLineHash,
                LastByteOffset: committedOffset,
                LastFileSize: fileSize,
                IngestedSpanCount: priorSpanCount + spansInserted,
                LastIngestedAtUtc: DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture)),
            cancellationToken);

        return new FileIngestResult(
            HadNewBytes: committedOffset > startOffset,
            LinesProcessed: linesProcessed,
            SpansParsed: spansParsed,
            SpansInserted: spansInserted,
            SpansSkipped: spansSkipped,
            MalformedLines: malformedLines,
            SessionsUpdated: sessionsUpdated,
            Warnings: warnings);
    }

    /// <summary>
    /// Reads up to the first '\n' byte so we never hash a partial line.
    /// </summary>
    private static byte[]? ReadFirstCompleteLineBytes(FileStream fs)
    {
        fs.Seek(0, SeekOrigin.Begin);
        return ReadNextCompleteLineBytes(fs, out _);
    }

    /// <summary>
    /// Reads the next complete '\n'-terminated line from current stream position.
    /// Returns null if EOF is reached before encountering '\n' (leaves partial line uncommitted).
    /// </summary>
    private static byte[]? ReadNextCompleteLineBytes(FileStream fs, out long endOffset)
    {
        endOffset = fs.Position;
        using var ms = new MemoryStream(4096);
        int b;
        while ((b = fs.ReadByte()) != -1)
        {
            if (b == '\n')
            {
                endOffset = fs.Position;
                var bytes = ms.ToArray();
                // Strip trailing '\r' if CRLF
                if (bytes.Length > 0 && bytes[^1] == '\r')
                {
                    return bytes[..^1];
                }
                return bytes;
            }
            ms.WriteByte((byte)b);
        }

        // Reached EOF without '\n' — incomplete line; roll back position
        fs.Seek(endOffset, SeekOrigin.Begin);
        return null;
    }

    private static string ComputeSha256Hex(byte[] data)
    {
        var hash = SHA256.HashData(data);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}
