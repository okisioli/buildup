using System.Collections.Concurrent;
using System.Diagnostics;
using Okisioli.Internals.Git;

namespace Buildup.Core;

public sealed partial class ArtifactCleaner
{
    /// <summary>Accumulates size estimates without creating deletion plans.</summary>
    public CleanupPreview Estimate(CleanupPreview prepared, Action<string, int, int>? onProgress = null,
        Action<string>? onDetail = null, Action<CleanupCalculation>? onUpdate = null,
        CancellationToken cancellationToken = default)
    {
        var gate = new object();
        var estimates = new Dictionary<string, FolderEstimate>(PathComparer);
        var errors = prepared.Errors.ToList();
        var skipped = prepared.SkippedRepositories.ToList();
        var completed = new HashSet<string>(PathComparer);
        var started = 0;

        CleanupPreview Snapshot() => new(prepared.RootPath, prepared.Repositories, prepared.Metadata,
            Array.AsReadOnly(estimates.Values.OrderBy(folder => folder.Path, PathComparer).ToArray()),
            Array.AsReadOnly(errors.ToArray()), Array.AsReadOnly(skipped.ToArray()));

        // Preserve the existing rotation across top-level branches.
        var branches = prepared.RepositoryRoots
            .GroupBy(repository => Path.GetRelativePath(prepared.RootPath, repository)
                .Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], 2)[0], PathComparer)
            .OrderBy(group => group.Key, PathComparer)
            .Select(group => new Queue<string>(group.Order(PathComparer))).ToArray();
        var pending = new ConcurrentQueue<Queue<string>>(branches);
        var workerCount = Math.Min(branches.Length, Math.Min(4, Environment.ProcessorCount));
        Parallel.ForEachAsync(Enumerable.Range(0, workerCount), new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Max(1, workerCount),
            CancellationToken = cancellationToken
        }, (_, token) =>
        {
            while (pending.TryDequeue(out var branch))
            {
                token.ThrowIfCancellationRequested();
                var repository = branch.Dequeue();
                lock (gate)
                    onProgress?.Invoke("Estimating ignored sizes", ++started, prepared.RepositoryRoots.Count);
                var repositoryErrors = new List<string>();
                string? skipReason = null;
                long bytes = 0;
                var candidates = 0;
                var lastUpdate = Stopwatch.GetTimestamp();
                var safeDirectories = new Dictionary<string, bool>(PathComparer);

                void Publish(bool finished = false, string? activity = null)
                {
                    token.ThrowIfCancellationRequested();
                    if (!finished && activity is null && Stopwatch.GetElapsedTime(lastUpdate).TotalMilliseconds < 100)
                        return;
                    lastUpdate = Stopwatch.GetTimestamp();
                    lock (gate)
                    {
                        estimates[repository] = new FolderEstimate(repository, bytes, candidates);
                        if (finished)
                        {
                            completed.Add(repository);
                            errors.AddRange(repositoryErrors);
                            if (skipReason is not null)
                                skipped.Add($"Skipping folder {repository}: {skipReason}");
                        }
                        if (onDetail is not null)
                            onDetail($"{Path.GetRelativePath(prepared.RootPath, repository)}\n  {activity ?? "Estimating ignored files"}\n  {candidates:N0} candidates; {bytes:N0} estimated bytes");
                        onUpdate?.Invoke(new CleanupCalculation(Snapshot(), Array.AsReadOnly(completed.Order(PathComparer).ToArray())));
                    }
                }

                try
                {
                    Publish(activity: "Asking Git for ignored files");
                    var ignoredFiles = RepositoryQueries.ListIgnoredPaths(repository, cancellationToken: token);
                    foreach (var path in ignoredFiles)
                    {
                        token.ThrowIfCancellationRequested();
                        try
                        {
                            // Parent boundary checks are cached. Refresh supplies file attributes,
                            // existence, and length from one metadata lookup, without reading contents.
                            if (!IsWithin(path, repository)
                                || !IsSafeDirectory(Path.GetDirectoryName(path)!, repository, safeDirectories))
                                continue;
                            var info = new FileInfo(path);
                            info.Refresh();
                            if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0)
                                continue;
                            bytes += info.Length;
                            candidates++;
                        }
                        catch (Exception ex) when (IsFileSystemError(ex))
                        {
                            repositoryErrors.Add($"{path}: {ex.Message}");
                        }
                        Publish();
                    }
                    // A zero-byte/empty ignored folder must still be offered for cleanup.
                    // Its removability is established later, only if selected.
                    if (candidates == 0)
                    {
                        Publish(activity: "Checking for ignored folders");
                        foreach (var path in RepositoryQueries.ListIgnoredPaths(repository, includeDirectories: true, cancellationToken: token))
                        {
                            token.ThrowIfCancellationRequested();
                            try
                            {
                                if (IsWithin(path, repository) && Directory.Exists(path)
                                    && IsSafeDirectory(path, repository, safeDirectories))
                                {
                                    candidates = 1;
                                    break;
                                }
                            }
                            catch (Exception ex) when (IsFileSystemError(ex))
                            {
                                repositoryErrors.Add($"{path}: {ex.Message}");
                            }
                        }
                    }
                }
                catch (InvalidOperationException ex)
                {
                    // Git enforces ownership even for read-only estimation. No separate
                    // ownership/metadata validation is run for every discovered repository.
                    skipReason = ex.Message;
                }
                catch (Exception ex) when (IsFileSystemError(ex))
                {
                    repositoryErrors.Add($"{repository}: {ex.Message}");
                }
                Publish(finished: true);
                if (branch.Count > 0)
                    pending.Enqueue(branch);
            }
            return ValueTask.CompletedTask;
        }).GetAwaiter().GetResult();
        return Snapshot();
    }
}
