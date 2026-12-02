using System.Text;
using CopilotTelemetryAdvisor.Core.Options;

namespace CopilotTelemetryAdvisor.Core.Advice;

public sealed record CopilotAssetFile(
    string RelativePath,
    string Kind,
    string Content,
    int FullLengthChars);

public sealed class CopilotAssetScanner
{
    private readonly AdviceOptions _options;

    public CopilotAssetScanner(AdviceOptions? options = null)
    {
        _options = options ?? new AdviceOptions();
    }

    /// <summary>
    /// Scans a target repository directory for GitHub Copilot customization files:
    /// - .github/copilot-instructions.md
    /// - .github/instructions/**/*.instructions.md
    /// - .github/prompts/**/*.prompt.md
    /// - **/SKILL.md (skipping excluded build/vendor/git directories)
    /// - any configured AdditionalAssetPaths
    /// </summary>
    public async Task<IReadOnlyList<CopilotAssetFile>> ScanAsync(
        string repositoryDir,
        CancellationToken cancellationToken = default)
    {
        var fullRoot = Path.GetFullPath(repositoryDir);
        if (!Directory.Exists(fullRoot))
            throw new DirectoryNotFoundException($"Target repository directory not found: {fullRoot}");

        var excluded = new HashSet<string>(_options.ExcludedDirectories, StringComparer.OrdinalIgnoreCase);
        var discovered = new Dictionary<string, (string FullPath, string Kind)>(StringComparer.OrdinalIgnoreCase);

        // 1. Root .github/copilot-instructions.md
        var rootInstructions = Path.Combine(fullRoot, ".github", "copilot-instructions.md");
        if (File.Exists(rootInstructions))
        {
            AddFile(discovered, fullRoot, rootInstructions, "copilot-instructions");
        }

        // 2. .github/instructions/**/*.instructions.md
        var instructionsDir = Path.Combine(fullRoot, ".github", "instructions");
        if (Directory.Exists(instructionsDir))
        {
            foreach (var f in EnumerateFilesSafe(instructionsDir, "*.instructions.md", excluded))
            {
                AddFile(discovered, fullRoot, f, "instructions");
            }
        }

        // 3. .github/prompts/**/*.prompt.md
        var promptsDir = Path.Combine(fullRoot, ".github", "prompts");
        if (Directory.Exists(promptsDir))
        {
            foreach (var f in EnumerateFilesSafe(promptsDir, "*.prompt.md", excluded))
            {
                AddFile(discovered, fullRoot, f, "prompt-file");
            }
        }

        // 4. Generic recursive search for SKILL.md across the repository (e.g. .github/skills/**/SKILL.md, .agents/skills/**/SKILL.md, skills/**/SKILL.md)
        foreach (var f in EnumerateFilesSafe(fullRoot, "SKILL.md", excluded))
        {
            AddFile(discovered, fullRoot, f, "skill");
        }

        // 5. Optional custom paths from configuration
        foreach (var extra in _options.AdditionalAssetPaths)
        {
            if (string.IsNullOrWhiteSpace(extra)) continue;
            var candidate = Path.IsPathRooted(extra) ? extra : Path.Combine(fullRoot, extra);
            if (File.Exists(candidate))
            {
                AddFile(discovered, fullRoot, candidate, InferKind(candidate));
            }
            else if (Directory.Exists(candidate))
            {
                foreach (var f in EnumerateFilesSafe(candidate, "*.md", excluded))
                {
                    AddFile(discovered, fullRoot, f, InferKind(f));
                }
            }
        }

        var ordered = discovered
            .OrderBy(kv => KindPriority(kv.Value.Kind))
            .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var results = new List<CopilotAssetFile>(ordered.Count);
        foreach (var (relPath, info) in ordered)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var text = await File.ReadAllTextAsync(info.FullPath, Encoding.UTF8, cancellationToken);
            results.Add(new CopilotAssetFile(
                RelativePath: relPath,
                Kind: info.Kind,
                Content: text,
                FullLengthChars: text.Length));
        }

        return results;
    }

    private static void AddFile(
        Dictionary<string, (string FullPath, string Kind)> map,
        string rootDir,
        string fullPath,
        string kind)
    {
        var normalizedFull = Path.GetFullPath(fullPath);
        var rel = Path.GetRelativePath(rootDir, normalizedFull).Replace('\\', '/');
        map.TryAdd(rel, (normalizedFull, kind));
    }

    private static IEnumerable<string> EnumerateFilesSafe(
        string startDir,
        string searchPattern,
        HashSet<string> excludedDirNames)
    {
        var stack = new Stack<string>();
        stack.Push(startDir);

        while (stack.Count > 0)
        {
            var current = stack.Pop();

            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(current, searchPattern, SearchOption.TopDirectoryOnly);
            }
            catch (UnauthorizedAccessException)
            {
                continue;
            }
            catch (IOException)
            {
                continue;
            }

            foreach (var f in files)
            {
                yield return f;
            }

            IEnumerable<string> subDirs;
            try
            {
                subDirs = Directory.EnumerateDirectories(current);
            }
            catch (UnauthorizedAccessException)
            {
                continue;
            }
            catch (IOException)
            {
                continue;
            }

            foreach (var dir in subDirs)
            {
                var dirName = Path.GetFileName(dir);
                if (excludedDirNames.Contains(dirName))
                    continue;

                // Skip reparse points / symlinks to avoid cycles
                try
                {
                    var attrs = File.GetAttributes(dir);
                    if ((attrs & FileAttributes.ReparsePoint) != 0)
                        continue;
                }
                catch
                {
                    continue;
                }

                stack.Push(dir);
            }
        }
    }

    private static string InferKind(string filePath)
    {
        var name = Path.GetFileName(filePath);
        if (name.Equals("copilot-instructions.md", StringComparison.OrdinalIgnoreCase)) return "copilot-instructions";
        if (name.Equals("SKILL.md", StringComparison.OrdinalIgnoreCase)) return "skill";
        if (name.EndsWith(".instructions.md", StringComparison.OrdinalIgnoreCase)) return "instructions";
        if (name.EndsWith(".prompt.md", StringComparison.OrdinalIgnoreCase)) return "prompt-file";
        return "markdown";
    }

    private static int KindPriority(string kind) => kind switch
    {
        "copilot-instructions" => 0,
        "instructions" => 1,
        "skill" => 2,
        "prompt-file" => 3,
        _ => 4
    };
}
