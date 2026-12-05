namespace Buildup.Core;

// Each update owns a stable snapshot; the UI never reads the worker's mutable collections.
public sealed record CleanupCalculation(CleanupPreview Preview, IReadOnlyList<string> CompletedRepositories);
