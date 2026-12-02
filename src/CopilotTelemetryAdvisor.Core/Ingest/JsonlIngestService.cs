using System.Globalization;
using System.IO.Compression;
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
            .Concat(Directory.EnumerateFiles(fullDir, "*.jsonl.gz", SearchOption.TopDirectoryOnly))
            .Concat(Directory.EnumerateFiles(fullDir, "*.json.gz", SearchOption.TopDirectoryOnly))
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
        var touchedSessionIds = new HashSet<string>(StringComparer.Ordinal);
        var warnings = new List<string>();

        foreach (var fileInfo in files)
        {
            cancellationToken.ThrowIfCancellationRequested();

            FileIngestResult fileResult;
            try
            {
                fileResult = fileInfo.Name.EndsWith(".gz", StringComparison.OrdinalIgnoreCase)
                    ? await IngestGzipFileAsync(fileInfo.FullName, cancellationToken)
                    : await IngestFileAsync(fileInfo.FullName, cancellationToken);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or IOException or UnauthorizedAccessException or InvalidDataException)
            {
                warnings.Add($"Skipped '{fileInfo.Name}' due to file access/archive error (possibly rotated, compressed, or removed during ingest): {ex.Message}");
                continue;
            }

            if (fileResult.HadNewBytes) filesWithNewData++;
            linesProcessed += fileResult.LinesProcessed;
            spansParsed += fileResult.SpansParsed;
            spansInserted += fileResult.SpansInserted;
            spansSkipped += fileResult.SpansSkipped;
            malformedLines += fileResult.MalformedLines;
            touchedSessionIds.UnionWith(fileResult.TouchedSessionIds);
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
            SessionsUpdated = touchedSessionIds.Count,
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
        HashSet<string> TouchedSessionIds,
        List<string> Warnings);

    private async Task<FileIngestResult> IngestGzipFileAsync(string filePath, CancellationToken cancellationToken)
    {
        var warnings = new List<string>();
        var touchedSessionIds = new HashSet<string>(StringComparer.Ordinal);

        using var fs = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 65536);

        var compressedSize = fs.Length;
        if (compressedSize == 0)
        {
            return new FileIngestResult(false, 0, 0, 0, 0, 0, touchedSessionIds, warnings);
        }

        var existingState = await _repository.GetIngestFileStateAsync(filePath, cancellationToken);
        if (existingState is not null && existingState.LastFileSize == compressedSize && existingState.LastByteOffset > 0)
        {
            return new FileIngestResult(false, 0, 0, 0, 0, 0, touchedSessionIds, warnings);
        }

        using var gzip = new GZipStream(fs, CompressionMode.Decompress, leaveOpen: true);
        var lineReader = new BufferedLineReader(gzip, startOffset: 0);

        int batchCommitSize = Math.Max(1, _options.BatchCommitSize);
        int linesProcessed = 0;
        int spansParsed = 0;
        int spansInserted = 0;
        int spansSkipped = 0;
        int malformedLines = 0;
        long committedOffset = 0;
        long skipBeforeOffset = 0;
        int priorSpanCount = existingState?.IngestedSpanCount ?? 0;
        string? firstLineHash = null;
        bool rotatedChecked = false;

        var pendingBatch = new List<ParsedSpan>(batchCommitSize);

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var lineBytes = lineReader.ReadNextCompleteLineBytes(out var nextOffset, allowEofWithoutNewline: true);
            if (lineBytes is null)
                break;

            committedOffset = nextOffset;
            if (IsAllAsciiWhitespace(StripUtf8Bom(lineBytes)))
                continue;

            if (!rotatedChecked)
            {
                rotatedChecked = true;
                firstLineHash = ComputeSha256Hex(StripUtf8Bom(lineBytes).ToArray());
                if (existingState is not null && existingState.FirstLineSha256 == firstLineHash)
                {
                    skipBeforeOffset = existingState.LastByteOffset;
                }
                else if (existingState is null)
                {
                    var rotatedMatch = await _repository.FindIngestFileByHashAsync(firstLineHash, cancellationToken);
                    if (rotatedMatch is not null)
                    {
                        skipBeforeOffset = rotatedMatch.LastByteOffset;
                        priorSpanCount = rotatedMatch.IngestedSpanCount;
                    }
                }
            }

            if (committedOffset <= skipBeforeOffset)
                continue;

            var lineText = Encoding.UTF8.GetString(StripUtf8Bom(lineBytes)).Trim();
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
                warnings.Add($"Malformed JSON line in '{Path.GetFileName(filePath)}' near decompressed byte {committedOffset}: {ex.Message}");
            }

            if (pendingBatch.Count >= batchCommitSize)
            {
                var res = await _repository.InsertSpansBatchAsync(pendingBatch, cancellationToken);
                spansInserted += res.InsertedCount;
                spansSkipped += res.DuplicateSkippedCount;
                if (res.TouchedSessionIds is not null)
                    touchedSessionIds.UnionWith(res.TouchedSessionIds);
                pendingBatch.Clear();
            }
        }

        if (pendingBatch.Count > 0)
        {
            var res = await _repository.InsertSpansBatchAsync(pendingBatch, cancellationToken);
            spansInserted += res.InsertedCount;
            spansSkipped += res.DuplicateSkippedCount;
            if (res.TouchedSessionIds is not null)
                touchedSessionIds.UnionWith(res.TouchedSessionIds);
            pendingBatch.Clear();
        }

        if (firstLineHash is not null)
        {
            await _repository.UpsertIngestFileStateAsync(
                new IngestFileState(
                    FilePath: filePath,
                    FirstLineSha256: firstLineHash,
                    LastByteOffset: committedOffset,
                    LastFileSize: compressedSize,
                    IngestedSpanCount: priorSpanCount + spansInserted,
                    LastIngestedAtUtc: DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture)),
                cancellationToken);
        }

        return new FileIngestResult(
            HadNewBytes: committedOffset > skipBeforeOffset && firstLineHash is not null,
            LinesProcessed: linesProcessed,
            SpansParsed: spansParsed,
            SpansInserted: spansInserted,
            SpansSkipped: spansSkipped,
            MalformedLines: malformedLines,
            TouchedSessionIds: touchedSessionIds,
            Warnings: warnings);
    }

    private async Task<FileIngestResult> IngestFileAsync(string filePath, CancellationToken cancellationToken)
    {
        var warnings = new List<string>();
        var touchedSessionIds = new HashSet<string>(StringComparer.Ordinal);

        using var fs = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 65536);

        var fileSize = fs.Length;
        if (fileSize == 0)
        {
            return new FileIngestResult(false, 0, 0, 0, 0, 0, touchedSessionIds, warnings);
        }

        var firstLine = ReadFirstNonEmptyCompleteLineBytes(fs);
        if (firstLine is null)
        {
            // File has no complete non-empty line yet (e.g. mid-write on line 1); retry on next ingest
            return new FileIngestResult(false, 0, 0, 0, 0, 0, touchedSessionIds, warnings);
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
            return new FileIngestResult(false, 0, 0, 0, 0, 0, touchedSessionIds, warnings);
        }

        fs.Seek(startOffset, SeekOrigin.Begin);
        var lineReader = new BufferedLineReader(fs, startOffset);

        int batchCommitSize = Math.Max(1, _options.BatchCommitSize);
        int linesProcessed = 0;
        int spansParsed = 0;
        int spansInserted = 0;
        int spansSkipped = 0;
        int malformedLines = 0;
        long committedOffset = startOffset;
        long lastCheckpointedOffset = startOffset;

        var pendingBatch = new List<ParsedSpan>(batchCommitSize);

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var lineBytes = lineReader.ReadNextCompleteLineBytes(out var nextOffset);
            if (lineBytes is null)
                break;

            committedOffset = nextOffset;
            var stripped = StripUtf8Bom(lineBytes);
            var lineText = Encoding.UTF8.GetString(stripped).Trim();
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

            if (pendingBatch.Count >= batchCommitSize)
            {
                var res = await _repository.InsertSpansBatchAsync(pendingBatch, cancellationToken);
                spansInserted += res.InsertedCount;
                spansSkipped += res.DuplicateSkippedCount;
                if (res.TouchedSessionIds is not null)
                    touchedSessionIds.UnionWith(res.TouchedSessionIds);
                pendingBatch.Clear();

                await _repository.UpsertIngestFileStateAsync(
                    new IngestFileState(
                        FilePath: filePath,
                        FirstLineSha256: firstLineHash,
                        LastByteOffset: committedOffset,
                        LastFileSize: Math.Max(fs.Length, committedOffset),
                        IngestedSpanCount: priorSpanCount + spansInserted,
                        LastIngestedAtUtc: DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture)),
                    cancellationToken);
                lastCheckpointedOffset = committedOffset;
            }
        }

        if (pendingBatch.Count > 0)
        {
            var res = await _repository.InsertSpansBatchAsync(pendingBatch, cancellationToken);
            spansInserted += res.InsertedCount;
            spansSkipped += res.DuplicateSkippedCount;
            if (res.TouchedSessionIds is not null)
                touchedSessionIds.UnionWith(res.TouchedSessionIds);
            pendingBatch.Clear();
        }

        if (committedOffset > lastCheckpointedOffset || existingState is null)
        {
            await _repository.UpsertIngestFileStateAsync(
                new IngestFileState(
                    FilePath: filePath,
                    FirstLineSha256: firstLineHash,
                    LastByteOffset: committedOffset,
                    LastFileSize: Math.Max(fs.Length, committedOffset),
                    IngestedSpanCount: priorSpanCount + spansInserted,
                    LastIngestedAtUtc: DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture)),
                cancellationToken);
        }

        return new FileIngestResult(
            HadNewBytes: committedOffset > startOffset,
            LinesProcessed: linesProcessed,
            SpansParsed: spansParsed,
            SpansInserted: spansInserted,
            SpansSkipped: spansSkipped,
            MalformedLines: malformedLines,
            TouchedSessionIds: touchedSessionIds,
            Warnings: warnings);
    }

    /// <summary>
    /// Reads the first non-empty '\n'-terminated line so we never hash a partial or blank line.
    /// </summary>
    private static byte[]? ReadFirstNonEmptyCompleteLineBytes(FileStream fs)
    {
        fs.Seek(0, SeekOrigin.Begin);
        var reader = new BufferedLineReader(fs, 0);
        while (true)
        {
            var line = reader.ReadNextCompleteLineBytes(out _);
            if (line is null)
                return null;

            var stripped = StripUtf8Bom(line);
            if (!IsAllAsciiWhitespace(stripped))
                return stripped.ToArray();
        }
    }

    private static ReadOnlySpan<byte> StripUtf8Bom(byte[] bytes)
    {
        ReadOnlySpan<byte> span = bytes;
        if (span.Length >= 3 && span[0] == 0xEF && span[1] == 0xBB && span[2] == 0xBF)
        {
            return span[3..];
        }
        return span;
    }

    private static bool IsAllAsciiWhitespace(ReadOnlySpan<byte> span)
    {
        foreach (var b in span)
        {
            if (b is not ((byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n'))
                return false;
        }
        return true;
    }

    private static string ComputeSha256Hex(byte[] data)
    {
        var hash = SHA256.HashData(data);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>
    /// Buffered '\n'-delimited line reader that tracks exact byte offsets in the underlying Stream
    /// and leaves any trailing incomplete line uncommitted (unless allowEofWithoutNewline is set for closed archives).
    /// </summary>
    private sealed class BufferedLineReader
    {
        private readonly Stream _stream;
        private readonly byte[] _buffer = new byte[65536];
        private readonly MemoryStream _lineBuffer = new(4096);
        private int _bufPos;
        private int _bufLen;
        private long _currentOffset;

        public BufferedLineReader(Stream stream, long startOffset)
        {
            _stream = stream;
            _currentOffset = startOffset;
        }

        public byte[]? ReadNextCompleteLineBytes(out long endOffset, bool allowEofWithoutNewline = false)
        {
            _lineBuffer.SetLength(0);
            long lineStartOffset = _currentOffset;

            while (true)
            {
                if (_bufPos >= _bufLen)
                {
                    _bufLen = _stream.Read(_buffer, 0, _buffer.Length);
                    _bufPos = 0;
                    if (_bufLen == 0)
                    {
                        if (allowEofWithoutNewline && _lineBuffer.Length > 0)
                        {
                            endOffset = _currentOffset;
                            return CopyTrimmedCr(_lineBuffer);
                        }

                        endOffset = lineStartOffset;
                        return null;
                    }
                }

                var span = _buffer.AsSpan(_bufPos, _bufLen - _bufPos);
                int nlIdx = span.IndexOf((byte)'\n');
                if (nlIdx >= 0)
                {
                    if (nlIdx > 0)
                    {
                        _lineBuffer.Write(_buffer, _bufPos, nlIdx);
                    }

                    _bufPos += nlIdx + 1;
                    _currentOffset += nlIdx + 1;
                    endOffset = _currentOffset;
                    return CopyTrimmedCr(_lineBuffer);
                }

                _lineBuffer.Write(_buffer, _bufPos, _bufLen - _bufPos);
                _currentOffset += _bufLen - _bufPos;
                _bufPos = _bufLen;
            }
        }

        private static byte[] CopyTrimmedCr(MemoryStream lineBuffer)
        {
            int len = (int)lineBuffer.Length;
            var raw = lineBuffer.GetBuffer();
            if (len > 0 && raw[len - 1] == '\r')
            {
                len--;
            }

            var result = new byte[len];
            if (len > 0)
            {
                Buffer.BlockCopy(raw, 0, result, 0, len);
            }
            return result;
        }
    }
}
