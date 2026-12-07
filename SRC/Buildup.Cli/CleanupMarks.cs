internal sealed class CleanupMarks(StringComparer comparer)
{
    private readonly Dictionary<string, bool> overrides = new(comparer);

    public bool HasMarks => overrides.Count > 0;

    public bool Includes(string? path)
    {
        for (; path is not null; path = Path.GetDirectoryName(path))
            if (overrides.TryGetValue(path, out var included))
                return included;
        return false;
    }

    public bool FullyIncludes(string path) =>
        Includes(path) && !overrides.Any(mark => !mark.Value && IsWithin(mark.Key, path));

    public void Toggle(string path)
    {
        var include = !Includes(path);
        foreach (var child in overrides.Keys.Where(key => IsWithin(key, path)).ToArray())
            overrides.Remove(child);

        if (include == Includes(Path.GetDirectoryName(path)))
            overrides.Remove(path);
        else
            overrides[path] = include;
    }

    public void Retain(IEnumerable<string> paths)
    {
        var available = paths.ToHashSet(comparer);
        foreach (var path in overrides.Keys.Where(path => !available.Contains(path)).ToArray())
            overrides.Remove(path);
    }

    public void Clear() => overrides.Clear();

    private static bool IsWithin(string path, string parent) =>
        path.Length > parent.Length
        && path.StartsWith(Path.EndsInDirectorySeparator(parent) ? parent : parent + Path.DirectorySeparatorChar,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}
