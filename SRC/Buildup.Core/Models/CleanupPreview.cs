namespace Buildup.Core;

/// <summary>A size preview without a per-file deletion inventory.</summary>
public sealed class CleanupPreview
{
    internal CleanupPreview(string rootPath, HashSet<string> repositories, HashSet<string> metadata,
        IReadOnlyList<FolderEstimate> folders, IReadOnlyList<string> errors, IReadOnlyList<string> skippedRepositories)
    {
        RootPath = rootPath;
        Repositories = repositories;
        Metadata = metadata;
        RepositoryRoots = Array.AsReadOnly(repositories.OrderBy(path => path.Length).ToArray());
        Folders = folders;
        Errors = errors;
        SkippedRepositories = skippedRepositories;
    }

    public string RootPath { get; }
    public IReadOnlyList<string> RepositoryRoots { get; }
    public IReadOnlyList<FolderEstimate> Folders { get; }
    public long EstimatedBytes => Folders.Sum(folder => folder.Bytes);
    public IReadOnlyList<string> Errors { get; }
    public IReadOnlyList<string> SkippedRepositories { get; }
    internal HashSet<string> Repositories { get; }
    internal HashSet<string> Metadata { get; }
}
