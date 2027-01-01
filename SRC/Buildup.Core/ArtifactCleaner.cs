using System.Diagnostics;
using Okisioli.Internals.Git;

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
        var scan = RepositoryDiscovery.Scan(rootPath, onScanning);
        return new CleanupPreview(scan.RootPath, scan.RepositoryRoots.ToHashSet(PathComparer),
            scan.MetadataDirectories.ToHashSet(PathComparer), Array.Empty<FolderEstimate>(),
            scan.Errors, Array.Empty<string>());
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
            try
            {
                var topLevel = RepositoryQueries.GetWorkingTreeRoot(repository, cancellationToken);
                if (!PathComparer.Equals(repository, topLevel))
                {
                    SkipRepository("not a Git working-tree root");
                    continue;
                }

                onDetail?.Invoke($"{repository}\n  Locating Git metadata");
                metadata.Add(RepositoryQueries.GetGitDirectory(repository, cancellationToken));
                onDetail?.Invoke($"{repository}\n  Locating Git metadata");
                metadata.Add(RepositoryQueries.GetCommonGitDirectory(repository, cancellationToken));
            }
            catch (InvalidOperationException ex)
            {
                SkipRepository(ex.Message);
                continue;
            }
            repositories.Add(repository);

            void SkipRepository(string reason)
            {
                // Keep rejected roots protected even when an ancestor repository ignores them.
                metadata.Add(repository);
                skippedRepositories.Add($"Skipping folder {repository}: {reason}");
            }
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
                var scope = IsWithin(folder, repository) ? folder : null;
                var ignoredFiles = RepositoryQueries.ListIgnoredPaths(repository, scope: scope, cancellationToken: cancellationToken);
                ReportDetail(repository, "Asking Git for ignored folders", force: true);
                var ignoredDirectories = RepositoryQueries.ListIgnoredPaths(repository, includeDirectories: true,
                    scope: scope, cancellationToken: cancellationToken);
                var directoryCandidates = new HashSet<string>(PathComparer);
                var removed = new HashSet<string>(PathComparer);
                var safeDirectories = new Dictionary<string, bool>(PathComparer);

                ReportDetail(repository, $"Measuring {ignoredFiles.Count:N0} ignored files", force: true);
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
                var ignored = RepositoryQueries.ListIgnoredPaths(repository).ToHashSet(PathComparer);
                var ignoredDirectories = RepositoryQueries.ListIgnoredPaths(repository, includeDirectories: true)
                    .Where(Directory.Exists).ToArray();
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
                && !IsLink(directory) && !RepositoryDiscovery.HasGitMarker(directory)
                && !RepositoryDiscovery.IsGitMetadataDirectory(directory);
        if (safeDirectories is not null)
            safeDirectories[directory] = safe;
        return safe;
    }

    private static bool IsWithin(string path, string parent) =>
        path.StartsWith(Path.EndsInDirectorySeparator(parent) ? parent : parent + Path.DirectorySeparatorChar,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static bool IsGitMetadata(string path) =>
        string.Equals(Path.GetFileName(path), ".git", StringComparison.OrdinalIgnoreCase);

    private static bool IsLink(string path) =>
        (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    private static bool IsFileSystemError(Exception ex) => ex is IOException or UnauthorizedAccessException;
}
