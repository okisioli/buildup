using System.Diagnostics;

namespace Buildup.Core;

public sealed partial class ArtifactCleaner
{
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public CleanupPreview Scan(string rootPath, Action<string>? onScanning = null,
        Action<string, int, int>? onProgress = null, Action<string>? onDetail = null)
        => Estimate(Prepare(rootPath, onScanning), onProgress, onDetail);

    /// <summary>Discovers repositories without preparing their deletion inventories.</summary>
    public CleanupPreview Prepare(string rootPath, Action<string>? onScanning = null)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath));
        if (!Directory.Exists(root))
            throw new DirectoryNotFoundException(root);
        if (IsLink(root))
            throw new ArgumentException("The scan root must not be a symbolic link or junction.", nameof(rootPath));
        var errors = new List<string>();
        var candidates = new HashSet<string>(PathComparer);
        var metadata = new HashSet<string>(PathComparer);
        Discover(root, candidates, metadata, errors, onScanning);
        return new CleanupPreview(root, candidates, metadata, Array.Empty<FolderEstimate>(),
            errors.AsReadOnly(), Array.Empty<string>());
    }

    /// <summary>Validates and inventories only the selected scope, before confirmation.</summary>
    /// <remarks>Estimates do not authorize deletion. The returned plan captures the files
    /// currently eligible in this scope; Delete rechecks that plan before removing them.</remarks>
    public CleanupPlan PrepareCleanup(CleanupPreview preview, string folderPath,
        Action<string>? onDetail = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folderPath));
        if (!PathComparer.Equals(folder, preview.RootPath) && !IsWithin(folder, preview.RootPath))
            throw new ArgumentException("The selected folder must be within the scan root.", nameof(folderPath));
        EnsureWithinScan(folder, preview.RootPath);
        var root = preview.RootPath;
        var candidates = preview.RepositoryRoots.Where(repository => PathComparer.Equals(repository, folder)
            || IsWithin(repository, folder) || IsWithin(folder, repository)).ToArray();
        var repositories = new HashSet<string>(PathComparer);
        var metadata = new HashSet<string>(preview.Metadata, PathComparer);
        var errors = new List<string>();
        var skippedRepositories = new List<string>();
        foreach (var repository in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureWithinScan(repository, preview.RootPath);
            onDetail?.Invoke($"{repository}\n  Checking working-tree root");
            var topLevel = Git(repository, cancellationToken, "rev-parse", "--show-toplevel");
            if (topLevel.ExitCode != 0 || !PathComparer.Equals(repository,
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(topLevel.Output.TrimEnd('\r', '\n')))))
            {
                // Keep rejected roots protected even when an ancestor repository ignores them.
                metadata.Add(repository);
                var reason = topLevel.ExitCode != 0 ? topLevel.Error.Trim() : "not a Git working-tree root";
                skippedRepositories.Add($"Skipping folder {repository}: {reason}");
                continue;
            }

            var valid = true;
            foreach (var option in new[] { "--absolute-git-dir", "--git-common-dir" })
            {
                onDetail?.Invoke($"{repository}\n  Locating Git metadata");
                var location = Git(repository, cancellationToken, "rev-parse", "--path-format=absolute", option);
                if (location.ExitCode != 0)
                {
                    metadata.Add(repository);
                    skippedRepositories.Add($"Skipping folder {repository}: {location.Error.Trim()}");
                    valid = false;
                    break;
                }
                metadata.Add(Path.TrimEndingDirectorySeparator(Path.GetFullPath(location.Output.TrimEnd('\r', '\n'))));
            }
            if (valid)
                repositories.Add(repository);
        }
        var prepared = new CleanupPlan(root, repositories, metadata, Array.Empty<CleanupEntry>(), 0,
            errors.AsReadOnly(), skippedRepositories.AsReadOnly());
        return CalculateRepository(prepared, onDetail, folder, cancellationToken);
    }

    private static void EnsureWithinScan(string path, string root)
    {
        for (string? current = path; current is not null; current = Path.GetDirectoryName(current))
        {
            if (IsLink(current))
                throw new InvalidOperationException($"Refusing cleanup through a link or junction: {current}");
            if (PathComparer.Equals(current, root))
                return;
        }
        throw new ArgumentException("The selected folder must be within the scan root.");
    }

    private static CleanupPlan CalculateRepository(CleanupPlan prepared, Action<string>? onDetail,
        string folder, CancellationToken cancellationToken)
    {
        var root = prepared.RootPath;
        var repositories = prepared.Repositories;
        var metadata = prepared.Metadata;
        var errors = prepared.Errors.ToList();
        var entries = new List<CleanupEntry>();
        long bytesToDelete = 0;
        var files = 0;
        var directories = 0;
        var lastDetail = Stopwatch.GetTimestamp();

        void ReportDetail(string repository, string activity, string? path = null, bool force = false)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (onDetail is null || (!force && Stopwatch.GetElapsedTime(lastDetail).TotalMilliseconds < 100))
                return;
            lastDetail = Stopwatch.GetTimestamp();
            var name = Path.GetRelativePath(root, repository);
            if (name == ".")
                name = new DirectoryInfo(root).Name;
            var location = path is null ? "" : $": {Path.GetRelativePath(repository, path)}";
            onDetail($"{name}\n  {activity}{location}\n  {files:N0} files, {directories:N0} folders eligible; {bytesToDelete:N0} bytes");
        }

        foreach (var repository in repositories)
        {
            try
            {
                // Git supplies untracked ignored paths, so tracked files are never candidates.
                ReportDetail(repository, "Asking Git for ignored files", force: true);
                var ignoredFiles = IgnoredPaths(repository, false, cancellationToken, folder);
                ReportDetail(repository, "Asking Git for ignored folders", force: true);
                var ignoredDirectories = IgnoredPaths(repository, true, cancellationToken, folder);
                var directoryCandidates = new HashSet<string>(PathComparer);
                var removed = new HashSet<string>(PathComparer);
                var safeDirectories = new Dictionary<string, bool>(PathComparer);

                ReportDetail(repository, $"Measuring {ignoredFiles.Length:N0} ignored files", force: true);
                foreach (var path in ignoredFiles)
                {
                    ReportDetail(repository, "Measuring ignored files", path);
                    try
                    {
                        if (!IsSafe(path, false, repository, metadata, safeDirectories) || !File.Exists(path))
                            continue;
                        var size = new FileInfo(path).Length;
                        removed.Add(path);
                        entries.Add(new CleanupEntry(path, false, size));
                        files++;
                        bytesToDelete += size;
                    }
                    catch (Exception ex) when (IsFileSystemError(ex))
                    {
                        errors.Add($"{path}: {ex.Message}");
                    }
                }

                ReportDetail(repository, "Finding ignored subfolders", force: true);
                foreach (var path in ignoredDirectories.Where(Directory.Exists))
                    CollectDirectories(path, repository, metadata, safeDirectories, directoryCandidates, errors,
                        directory => ReportDetail(repository, "Finding ignored subfolders", directory));

                ReportDetail(repository, $"Checking {directoryCandidates.Count:N0} artifact folders", force: true);
                foreach (var path in directoryCandidates.OrderByDescending(path => path.Length))
                {
                    ReportDetail(repository, "Checking artifact folders", path);
                    try
                    {
                        // Never recursively delete: unexpected files or concurrent writes keep the directory alive.
                        if (Directory.EnumerateFileSystemEntries(path).Any(child => !removed.Contains(child)))
                            continue;
                        removed.Add(path);
                        entries.Add(new CleanupEntry(path, true));
                        directories++;
                    }
                    catch (Exception ex) when (IsFileSystemError(ex))
                    {
                        errors.Add($"{path}: {ex.Message}");
                    }
                }
                ReportDetail(repository, "Repository calculation complete", force: true);
            }
            catch (Exception ex) when (IsFileSystemError(ex) || ex is InvalidOperationException)
            {
                errors.Add($"{repository}: {ex.Message}");
            }
        }

        return new CleanupPlan(root, repositories, metadata, entries.AsReadOnly(), bytesToDelete,
            errors.AsReadOnly(), prepared.SkippedRepositories);
    }

    public CleanupResult Delete(CleanupPlan plan, Action<string>? onRemoving = null,
        Action<CleanupEntry>? onDeleted = null) =>
        Delete(plan, onRemoving, onDeleted, onFileProcessed: null);

    /// <summary>Deletes eligible entries and reports each file after its deletion checks or attempt.</summary>
    /// <remarks>A processed file may have been deleted, skipped, or reported as an error.</remarks>
    public CleanupResult Delete(CleanupPlan plan, Action<string>? onRemoving, Action<CleanupEntry>? onDeleted,
        Action? onFileProcessed)
    {
        var errors = new List<string>();
        var files = 0;
        var directories = 0;
        long bytesDeleted = 0;
        var reported = new HashSet<string>(PathComparer);
        foreach (var repository in plan.Repositories.Order(PathComparer))
        {
            var entries = plan.Entries.Where(entry => IsWithin(entry.Path, repository)).ToArray();
            if (entries.Length == 0)
                continue;
            try
            {
                // Recheck ignore rules and tracked status after confirmation. Only approved paths are eligible.
                var ignored = new HashSet<string>(IgnoredPaths(repository, false), PathComparer);
                var ignoredDirectories = IgnoredPaths(repository, true).Where(Directory.Exists).ToArray();
                foreach (var entry in entries)
                {
                    try
                    {
                        if (!IsSafe(entry.Path, entry.IsDirectory, repository, plan.Metadata))
                            continue;
                        if (entry.IsDirectory)
                        {
                            if (!ignoredDirectories.Any(directory => PathComparer.Equals(entry.Path, directory)
                                    || IsWithin(entry.Path, directory))
                                || !Directory.Exists(entry.Path) || Directory.EnumerateFileSystemEntries(entry.Path).Any())
                                continue;
                            if (reported.Add(entry.Path))
                                onRemoving?.Invoke(entry.Path);
                            // Never recursively delete: new or preserved files keep the folder alive.
                            Directory.Delete(entry.Path);
                            directories++;
                            onDeleted?.Invoke(entry);
                        }
                        else if (ignored.Contains(entry.Path) && File.Exists(entry.Path))
                        {
                            var folder = Path.GetDirectoryName(entry.Path)!;
                            if (reported.Add(folder))
                                onRemoving?.Invoke(folder);
                            var size = new FileInfo(entry.Path).Length;
                            File.Delete(entry.Path);
                            bytesDeleted += size;
                            files++;
                            onDeleted?.Invoke(entry with { Bytes = size });
                        }
                    }
                    catch (Exception ex) when (IsFileSystemError(ex))
                    {
                        errors.Add($"{entry.Path}: {ex.Message}");
                    }
                    finally
                    {
                        if (!entry.IsDirectory)
                            onFileProcessed?.Invoke();
                    }
                }
            }
            catch (Exception ex) when (IsFileSystemError(ex) || ex is InvalidOperationException)
            {
                errors.Add($"{repository}: {ex.Message}");
            }
        }
        return new CleanupResult(files, directories, bytesDeleted, errors.AsReadOnly());
    }

    private static void Discover(string path, HashSet<string> repositories, HashSet<string> metadata,
        List<string> errors, Action<string>? onScanning)
    {
        onScanning?.Invoke(path);
        try
        {
            if (HasGitMarker(path))
            {
                repositories.Add(path);
                return;
            }
            // Bare repositories have no worktree to clean. Do not enter their object database.
            if (IsGitDirectory(path))
            {
                metadata.Add(path);
                return;
            }
            foreach (var directory in Directory.EnumerateDirectories(path))
            {
                if (!IsGitMetadata(directory) && !IsLink(directory))
                    Discover(directory, repositories, metadata, errors, onScanning);
            }
        }
        catch (Exception ex) when (IsFileSystemError(ex))
        {
            errors.Add($"{path}: {ex.Message}");
        }
    }

    private static string[] IgnoredPaths(string repository, bool directories, CancellationToken cancellationToken = default,
        string? folder = null)
    {
        var arguments = new List<string> { "--literal-pathspecs", "ls-files", "--others", "--ignored", "--exclude-standard", "-z" };
        if (directories)
            arguments.Add("--directory");
        if (folder is not null && IsWithin(folder, repository))
        {
            arguments.Add("--");
            arguments.Add(Path.GetRelativePath(repository, folder));
        }
        var result = Git(repository, cancellationToken, arguments.ToArray());
        if (result.ExitCode != 0)
            throw new InvalidOperationException(result.Error.Trim());
        return result.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Select(path => Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(repository, path))))
            .ToArray();
    }

    private static void CollectDirectories(string path, string repository, HashSet<string> metadata,
        Dictionary<string, bool> safeDirectories, HashSet<string> candidates, List<string> errors,
        Action<string>? onDirectory = null)
    {
        try
        {
            if (!IsSafe(path, true, repository, metadata, safeDirectories) || !candidates.Add(path))
                return;
            onDirectory?.Invoke(path);
            foreach (var child in Directory.EnumerateDirectories(path))
                CollectDirectories(child, repository, metadata, safeDirectories, candidates, errors, onDirectory);
        }
        catch (Exception ex) when (IsFileSystemError(ex))
        {
            errors.Add($"{path}: {ex.Message}");
        }
    }

    private static bool IsSafe(string path, bool isDirectory, string repository, HashSet<string> metadata,
        Dictionary<string, bool>? safeDirectories = null)
    {
        if (!IsWithin(path, repository))
            return false;
        if (metadata.Any(directory => PathComparer.Equals(path, directory) || IsWithin(path, directory)))
            return false;
        return isDirectory ? IsSafeDirectory(path, repository, safeDirectories)
            : IsSafeDirectory(Path.GetDirectoryName(path)!, repository, safeDirectories)
            && !IsGitMetadata(path) && !IsLink(path);
    }

    private static bool IsSafeDirectory(string directory, string repository, Dictionary<string, bool>? safeDirectories)
    {
        if (safeDirectories is not null && safeDirectories.TryGetValue(directory, out var cached))
            return cached;

        // Check parents first so paths through junctions are never probed for Git markers.
        var safe = PathComparer.Equals(directory, repository)
            ? !IsGitMetadata(directory) && !IsLink(directory)
            : IsSafeDirectory(Path.GetDirectoryName(directory)!, repository, safeDirectories) && !IsGitMetadata(directory)
                && !IsLink(directory) && !HasGitMarker(directory) && !IsGitDirectory(directory);
        if (safeDirectories is not null)
            safeDirectories[directory] = safe;
        return safe;
    }

    private static bool HasGitMarker(string directory)
    {
        try
        {
            File.GetAttributes(Path.Combine(directory, ".git"));
            return true;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
    }

    private static bool IsGitDirectory(string path) => File.Exists(Path.Combine(path, "HEAD"))
        && ((Directory.Exists(Path.Combine(path, "objects")) && Directory.Exists(Path.Combine(path, "refs")))
            || File.Exists(Path.Combine(path, "commondir")));

    private static bool IsWithin(string path, string parent) =>
        path.StartsWith(Path.EndsInDirectorySeparator(parent) ? parent : parent + Path.DirectorySeparatorChar,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static bool IsGitMetadata(string path) =>
        string.Equals(Path.GetFileName(path), ".git", StringComparison.OrdinalIgnoreCase);

    private static bool IsLink(string path) =>
        (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    private static bool IsFileSystemError(Exception ex) => ex is IOException or UnauthorizedAccessException;

    private static (int ExitCode, string Output, string Error) Git(string directory, params string[] arguments)
        => Git(directory, CancellationToken.None, arguments);

    private static (int ExitCode, string Output, string Error) Git(string directory,
        CancellationToken cancellationToken, params string[] arguments)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var startInfo = new ProcessStartInfo("git")
        {
            WorkingDirectory = directory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8
        };
        // Ambient Git overrides must not redirect reads to another working tree or index.
        foreach (var name in startInfo.Environment.Keys
            .Where(name => name.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToArray())
            startInfo.Environment.Remove(name);
        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);
        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Could not start Git.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        try
        {
            process.WaitForExitAsync(cancellationToken).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
                process.Kill();
            process.WaitForExit();
            Task.WhenAll(output, error).GetAwaiter().GetResult();
            throw;
        }
        return (process.ExitCode, output.GetAwaiter().GetResult(), error.GetAwaiter().GetResult());
    }
}
