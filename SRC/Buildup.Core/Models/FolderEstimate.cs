namespace Buildup.Core;

/// <summary>Accumulated ignored-file bytes and candidate count for one repository.</summary>
/// <remarks>This is an estimate, not authorization to delete any path.</remarks>
public sealed record FolderEstimate(string Path, long Bytes, int Candidates);
