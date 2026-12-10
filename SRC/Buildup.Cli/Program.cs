using Buildup.Core;
using Spectre.Console;
using Spectre.Console.Rendering;

if (args.Length == 1 && args[0] is "--help" or "-h")
{
    Console.WriteLine("Usage: buildup");
    Console.WriteLine("Deletes ignored files in the current or nearest containing Git repository, or repositories below the current directory.");
    Console.WriteLine("Use Up/Down to move, Right/+ and Left/- to expand or collapse, Delete to toggle marks, and Esc to clear them. Press Enter to check the marked batch, then Enter again to delete.");
    return 0;
}

if (args.Length > 0)
{
    Console.Error.WriteLine("Usage: buildup");
    return 2;
}

var interactiveScreen = !Console.IsOutputRedirected && !Console.IsInputRedirected
    && AnsiConsole.Profile.Capabilities.Ansi && AnsiConsole.Profile.Capabilities.Interactive;
CleanupPreview? finalPlan = null;
var finalResult = new CleanupResult(0, 0, 0, Array.Empty<string>());
var exitErrors = new List<string>();
using var cancellation = new CancellationTokenSource();
ConsoleCancelEventHandler cancelHandler = (_, eventArgs) =>
{
    // Unwind live rendering before restoring the original terminal buffer.
    eventArgs.Cancel = true;
    cancellation.Cancel();
};
Console.CancelKeyPress += cancelHandler;
var previousTreatControlCAsInput = interactiveScreen && Console.TreatControlCAsInput;
if (interactiveScreen)
    Console.TreatControlCAsInput = true;
if (interactiveScreen)
    Console.Write("\u001b[?1049h\u001b[H");
try
{
    var cleaner = new ArtifactCleaner();
    var currentDirectory = Directory.GetCurrentDirectory();
    var root = FindContainingRepository(currentDirectory) ?? currentDirectory;
    var animate = interactiveScreen;
    var plan = Scan(cleaner, root, animate, cancellation.Token);
    cancellation.Token.ThrowIfCancellationRequested();
    finalPlan = plan;
    if (animate && plan.RepositoryRoots.Count > 0)
    {
        (finalResult, finalPlan) = PickFolders(cleaner, plan, cancellation.Token);
        return finalResult.Errors.Count == 0 ? 0 : 1;
    }
    if (animate)
        Console.WriteLine("Repository discovery complete.");
    else
        foreach (var skipped in plan.SkippedRepositories)
            Console.WriteLine($"SKIP {skipped}");
    Console.WriteLine();
    var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    var singleRepository = plan.RepositoryRoots.Contains(plan.RootPath, comparer);
    if (singleRepository)
        Console.WriteLine(comparer.Equals(root, currentDirectory)
            ? $"This is a Git repository: {root}"
            : $"Using containing Git repository: {root}");
    if (plan.Folders.All(folder => folder.Candidates == 0))
    {
        Console.WriteLine("No folders to clean.");
        return plan.Errors.Count == 0 ? 0 : 1;
    }

    Console.WriteLine($"Estimated disk space savings: {FormatSize(plan.EstimatedBytes)}.");
    Console.WriteLine();
    PrintCleanupFolders(plan, false);
    Console.WriteLine("Interactive terminal required for keyboard cleanup. Nothing deleted.");
    return plan.Errors.Count == 0 ? 0 : 1;
}
catch (OperationCanceledException)
{
    return 130;
}
catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
    or InvalidOperationException or System.ComponentModel.Win32Exception or ArgumentException)
{
    exitErrors.Add(ex.Message);
    return 1;
}
finally
{
    if (interactiveScreen)
        Console.Write("\u001b[?1049l");
    Console.WriteLine();
    if (finalPlan is not null)
    {
        if (interactiveScreen)
        {
            foreach (var skipped in finalPlan.SkippedRepositories)
            {
                AnsiConsole.Write(new Paragraph("SKIP", Constants.SkippedLabel)
                    .Append(" ").Append(skipped, Constants.SkippedDetail));
                AnsiConsole.WriteLine();
            }
        }
        AnsiConsole.Write(new Paragraph("Disk space saved: ")
            .Append(FormatSize(finalResult.BytesDeleted), Constants.TotalSavedSize).Append("."));
        AnsiConsole.WriteLine();
        Console.WriteLine($"Deleted {finalResult.Files} files and {finalResult.Directories} directories.");

        var errors = finalPlan.Errors.Concat(finalResult.Errors);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var groups = errors.GroupBy(error => finalPlan.RepositoryRoots
            .FirstOrDefault(repository => error.StartsWith(repository + Path.DirectorySeparatorChar, comparison)
                || error.StartsWith(repository + ":", comparison)) ?? finalPlan.RootPath, comparer);
        foreach (var group in groups)
        {
            var folder = Path.GetRelativePath(finalPlan.RootPath, group.Key);
            if (folder == ".")
                folder = new DirectoryInfo(group.Key).Name;
            AnsiConsole.WriteLine();
            AnsiConsole.Write(new Text($"Leftover files in '{folder.Replace('\\', '/')}'", Constants.CleanupErrorHeading));
            AnsiConsole.WriteLine();
            foreach (var error in group.Distinct(comparer))
            {
                AnsiConsole.Write(new Text($"  {error}", Constants.CleanupErrorDetail));
                AnsiConsole.WriteLine();
            }
        }
    }
    foreach (var error in exitErrors)
        Console.Error.WriteLine(error);
    if (finalPlan is not null || exitErrors.Count > 0)
        Console.WriteLine();
    if (interactiveScreen)
        Console.TreatControlCAsInput = previousTreatControlCAsInput;
    Console.CancelKeyPress -= cancelHandler;
}

static string? FindContainingRepository(string path)
{
    for (DirectoryInfo? folder = new(path); folder is not null; folder = folder.Parent)
    {
        // Do not widen cleanup scope across symbolic links or junctions.
        if ((folder.Attributes & FileAttributes.ReparsePoint) != 0)
            return null;
        if (File.Exists(Path.Combine(folder.FullName, ".git"))
            || Directory.Exists(Path.Combine(folder.FullName, ".git")))
            return folder.FullName;
    }
    return null;
}

static CleanupPreview Scan(ArtifactCleaner cleaner, string root, bool animate, CancellationToken cancellationToken)
{
    var folders = 0;

    if (!animate)
    {
        string? lastPhase = null;
        var detailTimer = System.Diagnostics.Stopwatch.StartNew();
        var firstDetail = true;
        var plainPlan = cleaner.Scan(root, folder =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            folders++;
            if (folder != root)
                Console.WriteLine($"Scanning ({folders} folders):\n  {FormatFolder(root, folder)}");
        }, (phase, current, total) =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            firstDetail = true;
            if (phase != lastPhase)
            {
                Console.WriteLine($"{phase} ({current}/{total})...");
                lastPhase = phase;
            }
        }, detail =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!firstDetail && detailTimer.ElapsedMilliseconds < 1000)
                return;
            Console.WriteLine($"  {detail}");
            firstDetail = false;
            detailTimer.Restart();
        });
        Console.WriteLine($"Scan complete: {folders} folders scanned.");
        return plainPlan;
    }

    Tuple<int, string>? progress = null;
    var size = TerminalSize();
    return AnsiConsole.Live(DiscoveryFrame(size.Height, progress)).AutoClear(true)
        .Overflow(VerticalOverflow.Crop).Start(context =>
    {
        context.Refresh();
        using var discoveryCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var discoveryToken = discoveryCancellation.Token;
        var discovery = Task.Run(() =>
        {
            var updateTimer = System.Diagnostics.Stopwatch.StartNew();
            return cleaner.Prepare(root, folder =>
            {
                discoveryToken.ThrowIfCancellationRequested();
                folders++;
                if (updateTimer.ElapsedMilliseconds < 100)
                    return;

                var detail = Path.GetRelativePath(root, folder);
                if (detail == ".")
                    detail = new DirectoryInfo(root).Name;
                Volatile.Write(ref progress, Tuple.Create(folders, SingleLine(detail)));
                updateTimer.Restart();
            });
        }, discoveryToken);

        Tuple<int, string>? displayedProgress = null;
        while (!discovery.IsCompleted && !discoveryToken.IsCancellationRequested)
        {
            if (Console.KeyAvailable)
            {
                var input = Console.ReadKey(intercept: true);
                if (input.Key == ConsoleKey.C && input.Modifiers.HasFlag(ConsoleModifiers.Control))
                    discoveryCancellation.Cancel();
            }

            var nextSize = TerminalSize();
            var nextProgress = Volatile.Read(ref progress);
            if (nextSize != size || nextProgress != displayedProgress)
            {
                size = nextSize;
                displayedProgress = nextProgress;
                context.UpdateTarget(DiscoveryFrame(size.Height, displayedProgress));
                context.Refresh();
            }
            Thread.Sleep(50);
        }

        var result = discovery.GetAwaiter().GetResult();
        discoveryToken.ThrowIfCancellationRequested();
        return result;
    });

    static IRenderable DiscoveryFrame(int height, Tuple<int, string>? current)
    {
        var heading = current is null ? "Finding Git repositories..." : $"Scanning {current.Item1} folders";
        var title = Line(heading, Constants.ConfirmationMessage);
        return BottomAlignedFrame(height, current is not null && height >= 3
            ? [title, Line(current.Item2, Constants.CalculatingFolder)]
            : [title]);
    }
}

static List<(string Path, long Bytes, int Remaining, bool HasChildren)> CleanupFolders(CleanupPreview plan,
    IReadOnlyDictionary<string, FolderEstimate>? revised = null, IEnumerable<string>? pendingRepositories = null)
{
    var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    var sizes = new Dictionary<string, (long Bytes, int Remaining)>(comparer);
    foreach (var estimate in plan.Folders)
    {
        var current = revised?.GetValueOrDefault(estimate.Path) ?? estimate;
        if (estimate.Candidates == 0 && current.Candidates == 0)
            continue;
        var folder = current.Path;
        while (true)
        {
            var previous = sizes.GetValueOrDefault(folder);
            sizes[folder] = (previous.Bytes + current.Bytes, previous.Remaining + current.Candidates);
            if (comparer.Equals(folder, plan.RootPath))
                break;
            folder = Path.GetDirectoryName(folder)!;
        }
    }

    // Pending branches are visible immediately; measured entries retain eligible
    // branches (including completed cleanup results) after pending placeholders disappear.
    foreach (var repository in pendingRepositories ?? Array.Empty<string>())
    {
        var folder = repository;
        while (true)
        {
            sizes.TryAdd(folder, (0, 0));
            if (comparer.Equals(folder, plan.RootPath))
                break;
            folder = Path.GetDirectoryName(folder)!;
        }
    }

    var children = sizes.Keys.Where(folder => !comparer.Equals(folder, plan.RootPath))
        .ToLookup(folder => Path.GetDirectoryName(folder)!, comparer);
    var rows = new List<(string Path, long Bytes, int Remaining, bool HasChildren)>();
    if (plan.RepositoryRoots.Contains(plan.RootPath, comparer) && sizes.ContainsKey(plan.RootPath))
        AddFolder(plan.RootPath);
    else
        foreach (var child in children[plan.RootPath].Order(comparer))
            AddFolder(child);
    return rows;

    void AddFolder(string folder)
    {
        rows.Add((folder, sizes[folder].Bytes, sizes[folder].Remaining, children.Contains(folder)));
        foreach (var child in children[folder].Order(comparer))
            AddFolder(child);
    }
}

static void PrintCleanupFolders(CleanupPreview plan, bool highlight)
{
    foreach (var row in CleanupFolders(plan))
    {
        var label = FormatFolder(plan.RootPath, row.Path);
        if (highlight)
        {
            AnsiConsole.Write(new Paragraph(label, Constants.FolderName)
                .Append("  ").Append(FormatSize(row.Bytes), Constants.FolderSize));
            AnsiConsole.WriteLine();
        }
        else
            Console.WriteLine($"{label}  {FormatSize(row.Bytes)}");
    }
}

static (CleanupResult Result, CleanupPreview Preview) PickFolders(
    ArtifactCleaner cleaner, CleanupPreview plan, CancellationToken cancellationToken)
{
    var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    CleanupCalculation? latest = null;
    var completed = new HashSet<string>(comparer);
    var prepared = plan;
    var calculation = Task.Run(() => cleaner.Estimate(prepared,
        onUpdate: update => Interlocked.Exchange(ref latest, update),
        cancellationToken: cancellation.Token));
    var animation = System.Diagnostics.Stopwatch.StartNew();
    var calculationFinished = false;
    Task<CleanupPlan>? preparation = null;
    CancellationTokenSource? preparationCancellation = null;
    string? preparationRepository = null;
    var verificationStarted = false;
    string[] verificationRepositories = [];
    var verificationResults = new Dictionary<string, CleanupPlan?>(comparer);
    (string Repository, CleanupPlan Plan)[]? checkedBatch = null;
    var deleting = false;
    long deletionFileTotal = 0;
    long deletionFilesProcessed = 0;
    string? workingRepository = null;
    var repositories = plan.RepositoryRoots.ToHashSet(comparer);
    bool IsCalculating(string folder) => plan.RepositoryRoots
        .Any(repository => IsAtOrBelow(repository, folder) && !completed.Contains(repository));

    var preparedPlans = new Dictionary<string, CleanupPlan>(comparer);
    var revised = new Dictionary<string, FolderEstimate>(comparer);
    var expanded = new HashSet<string>(comparer);
    var marks = new CleanupMarks(comparer);
    var allRows = CleanupFolders(plan, revised, plan.RepositoryRoots);
    var rows = VisibleRows();
    var saved = allRows.ToDictionary(row => row.Path, _ => 0L, comparer);
    var errors = new List<string>();
    var files = 0;
    var directories = 0;
    long bytes = 0;
    var selected = 0;
    var firstVisible = 0;
    (string Text, long? Size)? status = null;
    var animatedRows = false;

    void ResetVerification()
    {
        verificationStarted = false;
        verificationRepositories = [];
        verificationResults.Clear();
        checkedBatch = null;
        preparationCancellation?.Cancel();
    }

    IEnumerable<(string Path, long Bytes, int Remaining, bool HasChildren)> MarkedRepositories() =>
        allRows.Where(row => repositories.Contains(row.Path) && marks.Includes(row.Path)
            && (row.Remaining > 0 || !completed.Contains(row.Path)));

    void UpdateVerificationMarks()
    {
        verificationRepositories = MarkedRepositories().Select(row => row.Path).ToArray();
        checkedBatch = null;
        if (verificationRepositories.Length == 0)
            ResetVerification();
        else if (preparationRepository is not null && !verificationRepositories.Contains(preparationRepository, comparer))
            preparationCancellation?.Cancel();
    }

    bool AdvanceVerification()
    {
        var changed = false;
        if (preparation is { IsCompleted: true })
        {
            var source = preparationCancellation!;
            var repository = preparationRepository!;
            try
            {
                var result = preparation.GetAwaiter().GetResult();
                if (!source.IsCancellationRequested)
                {
                    verificationResults[repository] = result;
                    errors.AddRange(result.Errors);
                    errors.AddRange(result.SkippedRepositories);
                    if (result.Entries.Count > 0 && result.Errors.Count == 0 && result.SkippedRepositories.Count == 0)
                        preparedPlans[repository] = result;
                }
            }
            catch (OperationCanceledException) when (source.IsCancellationRequested) { }
            catch (Exception ex) when (IsVerificationError(ex))
            {
                if (!source.IsCancellationRequested)
                {
                    verificationResults[repository] = null;
                    errors.Add(ex.Message);
                }
            }
            finally
            {
                preparation = null;
                preparationRepository = null;
                preparationCancellation = null;
                source.Dispose();
                changed = true;
            }
        }

        if (!verificationStarted || checkedBatch is not null || preparation is not null)
            return changed;

        foreach (var repository in verificationRepositories)
        {
            if (verificationResults.ContainsKey(repository))
                continue;
            if (preparedPlans.TryGetValue(repository, out var cached))
            {
                verificationResults[repository] = cached;
                continue;
            }

            var preview = plan;
            preparationRepository = repository;
            preparationCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token);
            var token = preparationCancellation.Token;
            preparation = Task.Run(() => cleaner.PrepareCleanup(preview, repository, cancellationToken: token), token);
            return true;
        }

        var current = verificationRepositories.Select(path => (Repository: path, Plan: verificationResults[path])).ToArray();
        checkedBatch = current.Where(item => item.Plan is { Entries.Count: > 0 })
            .Select(item => (item.Repository, item.Plan!)).ToArray();
        if (checkedBatch.Length == 0)
        {
            var failed = current.Any(item => item.Plan is null
                || item.Plan.Errors.Count > 0 || item.Plan.SkippedRepositories.Count > 0);
            marks.Clear();
            ResetVerification();
            status = (failed ? "Cleanup check failed." : "No eligible artifacts remain.", null);
        }
        return true;
    }

    bool CanSelect(int index)
    {
        var row = rows[index];
        return row.Remaining > 0 || (!calculationFinished && IsCalculating(row.Path));
    }

    void UpdateCheckedTotals(CleanupPlan cleanup, HashSet<string>? deleted = null)
    {
        foreach (var repository in cleanup.RepositoryRoots)
        {
            var remaining = cleanup.Entries.Where(entry => deleted?.Contains(entry.Path) != true
                && IsAtOrBelow(entry.Path, repository)).ToArray();
            revised[repository] = new FolderEstimate(repository, remaining.Sum(entry => entry.Bytes), remaining.Length);
        }
    }

    void RebuildRows()
    {
        var selectedPath = selected >= 0 && rows.Count > 0 ? rows[selected].Path : null;
        allRows = CleanupFolders(plan, revised,
            plan.RepositoryRoots.Where(repository => !completed.Contains(repository)));
        rows = VisibleRows();
        var newSelection = selectedPath is null ? -1
            : rows.FindIndex(row => comparer.Equals(row.Path, selectedPath));
        var preferred = newSelection >= 0 ? newSelection : Math.Clamp(selected, 0, Math.Max(0, rows.Count - 1));
        selected = -1;
        for (var i = 0; i < rows.Count; i++)
        {
            var candidate = (preferred + i) % rows.Count;
            if (CanSelect(candidate))
            {
                selected = candidate;
                break;
            }
        }
        marks.Retain(allRows.Select(row => row.Path));
        foreach (var row in allRows)
            saved.TryAdd(row.Path, 0);
    }

    List<(string Path, long Bytes, int Remaining, bool HasChildren)> VisibleRows()
    {
        var visible = new List<(string Path, long Bytes, int Remaining, bool HasChildren)>();
        string? collapsedFolder = null;
        // CleanupFolders returns parents before their contiguous descendants.
        foreach (var row in allRows)
        {
            if (collapsedFolder is not null && IsAtOrBelow(row.Path, collapsedFolder))
                continue;
            visible.Add(row);
            collapsedFolder = row.HasChildren && !expanded.Contains(row.Path) ? row.Path : null;
        }
        return visible;
    }

    bool Navigate(ConsoleKeyInfo input, int height)
    {
        if (selected < 0 || height < 2)
            return false;

        if (input.Key is ConsoleKey.UpArrow or ConsoleKey.DownArrow)
        {
            var step = input.Key == ConsoleKey.UpArrow ? rows.Count - 1 : 1;
            var candidate = (selected + step) % rows.Count;
            while (candidate != selected && !CanSelect(candidate))
                candidate = (candidate + step) % rows.Count;
            selected = candidate;
            return true;
        }

        if (input.Key is not (ConsoleKey.LeftArrow or ConsoleKey.RightArrow) && input.KeyChar is not ('+' or '-'))
            return false;

        var row = rows[selected];
        if (input.Key == ConsoleKey.RightArrow || input.KeyChar == '+')
        {
            if (row.HasChildren)
                expanded.Add(row.Path);
        }
        else if (!expanded.Remove(row.Path) && Path.GetDirectoryName(row.Path) is { } parent && expanded.Remove(parent))
            selected = rows.FindIndex(candidate => comparer.Equals(candidate.Path, parent));

        rows = VisibleRows();
        return true;
    }

    IRenderable Frame(int width, int height, int spinnerFrame)
    {
        animatedRows = false;
        if (height < 2)
            return new TerminalLine(Line(deleting ? "Deleting artifacts"
                : marks.HasMarks ? "Resize terminal (Esc clears marks)" : "Resize terminal (Esc exits)"));

        var checking = verificationStarted && checkedBatch is null;
        var warnings = errors.Count + plan.SkippedRepositories.Count + plan.Errors.Count;
        var hasProgress = checking || deleting;
        var hasStatus = hasProgress || marks.HasMarks || status.HasValue || !calculationFinished || warnings > 0;
        // Keep space for the selected row, the status and the live renderer before adding gaps.
        var showHeader = height >= 7;
        var footerLines = height >= 5 && hasStatus ? 2 : height >= 3 ? 1 : 0;
        var showTreeGaps = height >= 8 && rows.Count > 0;
        var capacity = height - 1 - (showHeader ? 2 : 0) - footerLines - (showTreeGaps ? 2 : 0);
        var count = Math.Min(rows.Count, capacity);
        firstVisible = Math.Clamp(firstVisible, 0, rows.Count - count);
        if (count > 0 && selected >= 0)
            firstVisible = Math.Clamp(firstVisible, Math.Max(0, selected - count + 1), selected);

        var lines = new List<IRenderable>();
        if (showHeader)
        {
            lines.Add(new Paragraph("Working directory: ")
                .Append(SingleLine(plan.RootPath), Constants.FolderSize));
            lines.Add(Line("Select repositories for cleanup"));
            if (showTreeGaps)
                lines.Add(Line(" "));
        }
        if (count == 0)
            lines.Add(Line("No folders to clean."));

        var spinner = Spinner.Known.Line.Frames[spinnerFrame] + " ";
        animatedRows = hasProgress;
        var activeRepository = deleting ? workingRepository
            : checking && preparationCancellation?.IsCancellationRequested == false ? preparationRepository : null;
        var activeRow = activeRepository is null ? -1
            : rows.FindLastIndex(row => IsAtOrBelow(activeRepository, row.Path));
        (string Repositories, string Size, string Action)? confirmation = null;
        if (marks.HasMarks && !checking)
        {
            var included = MarkedRepositories().ToArray();
            var total = checkedBatch is not null
                ? FormatSize(checkedBatch.Sum(item => item.Plan.BytesToDelete))
                : $"~{FormatSize(included.Sum(row => row.Bytes))}";
            var action = checkedBatch is not null ? "Enter: "
                : !calculationFinished ? "Waiting for estimates"
                : included.Length > 0 ? "Enter: check" : "No repositories selected";
            confirmation = ($"{included.Length} repos", total, action);
        }

        void AppendBatchProgress(Paragraph line, int availableWidth)
        {
            if (deleting)
                AppendProgressBar(line, "Deleting", Interlocked.Read(ref deletionFilesProcessed),
                    deletionFileTotal, availableWidth);
            else
                AppendProgressBar(line, "Checking", verificationRepositories.Count(path =>
                    verificationResults.ContainsKey(path) || preparedPlans.ContainsKey(path)),
                    verificationRepositories.Length, availableWidth);
        }

        void AppendConfirmation(Paragraph line, (string Repositories, string Size, string Action) message)
        {
            line.Append("Marked ", Constants.ConfirmationMessage)
                .Append(message.Repositories, Constants.Size)
                .Append(" | ", Constants.ConfirmationMessage)
                .Append(message.Size, Constants.Size)
                .Append(" | ", Constants.ConfirmationMessage)
                .Append(message.Action, Constants.ConfirmationMessage);
            if (checkedBatch is not null)
                line.Append("delete", Constants.ConfirmDeletion);
        }

        for (var i = firstVisible; i < firstVisible + count; i++)
        {
            var row = rows[i];
            var label = FormatFolder(plan.RootPath, row.Path);
            var isSelected = i == selected;
            var calculating = IsCalculating(row.Path);
            var isWorking = i == activeRow;
            var isCompleted = !calculating && row.Remaining == 0;
            animatedRows |= calculating || isWorking;
            var marker = calculating || isWorking ? spinner
                : row.HasChildren && (isSelected || expanded.Contains(row.Path)) ? "> "
                : isCompleted ? (AnsiConsole.Profile.Capabilities.Unicode ? "× " : "x ") : "  ";
            var markerStyle = isWorking ? Constants.CleanupSpinner
                : calculating ? Constants.CalculatingSpinner
                : isCompleted ? Constants.CompletedFolder : Style.Plain;
            var pendingCleanup = marks.FullyIncludes(row.Path);
            var nameStyle = isCompleted
                ? Constants.CompletedFolder
                : pendingCleanup
                ? isSelected ? Constants.ConfirmationFolder : Constants.MarkedFolder
                : calculating ? (isSelected ? Constants.SelectedCalculatingFolder : Constants.CalculatingFolder)
                : isSelected ? Constants.SelectedFolder : Constants.FolderName;
            var sizeStyle = pendingCleanup ? Constants.Size : Constants.FolderSize;
            var line = new Paragraph { Overflow = Overflow.Crop };
            line.Append(marker, markerStyle);
            if (isSelected && hasProgress && footerLines == 0)
            {
                AppendBatchProgress(line, width - marker.Length - 1);
                line.Append(" | ");
            }
            if (isSelected && confirmation is { } compactConfirmation && footerLines == 0)
            {
                AppendConfirmation(line, compactConfirmation);
                line.Append(" | ", Constants.ConfirmationMessage);
            }
            line.Append(SingleLine(label), nameStyle).Append("  ");
            if (isCompleted)
                line.Append(FormatSize(saved.GetValueOrDefault(row.Path)), Constants.Size)
                    .Append(" saved", Constants.CompletedFolder);
            else
            {
                line.Append(FormatSize(row.Bytes), sizeStyle);
                if (saved.GetValueOrDefault(row.Path) > 0)
                    line.Append("  ").Append($"{FormatSize(saved[row.Path])} saved", Constants.Size);
            }
            lines.Add(line);
        }
        if (footerLines > 0)
        {
            if (showTreeGaps)
                lines.Add(Line(" "));
            var help = deleting ? "Up/Down: move | +/-: tree | Esc: exit after cleanup"
                : marks.HasMarks ? "Del: toggle mark | Esc: clear marks"
                : "Up/Down: move | +/-: tree | Del: mark | Esc: exit";
            var message = new Paragraph { Overflow = Overflow.Crop };
            var messageStyle = marks.HasMarks ? Constants.ConfirmationMessage : Style.Plain;
            if (hasProgress)
                AppendBatchProgress(message, width - 1);
            else if (confirmation is { } footerConfirmation)
                AppendConfirmation(message, footerConfirmation);
            if (status is { } currentStatus)
            {
                if (confirmation.HasValue)
                    message.Append(" | ", messageStyle);
                message.Append(currentStatus.Text, messageStyle);
                if (currentStatus.Size is long size)
                    message.Append(" ").Append(FormatSize(size), Constants.Size);
            }
            else if (!confirmation.HasValue && !calculationFinished)
                message.Append("Estimating sizes", messageStyle);
            var warningNotice = warnings == 1 ? "1 warning on exit" : $"{warnings} warnings on exit";
            if (warnings > 0 && !hasProgress)
            {
                if (confirmation.HasValue || status.HasValue || !calculationFinished)
                    message.Append(" | ", messageStyle);
                message.Append(warningNotice, Constants.SkippedDetail);
            }
            if (footerLines == 2)
                lines.Add(deleting && warnings > 0
                    ? new Paragraph(warningNotice, Constants.SkippedDetail).Append(" | ").Append(help)
                    : Line(help));
            lines.Add(hasStatus ? message : Line(help, messageStyle));
        }
        return BottomAlignedFrame(height, lines);
    }

    try
    {
        var size = TerminalSize();
        var spinnerFrame = SpinnerFrame();
        AnsiConsole.Live(Frame(size.Width, size.Height, spinnerFrame)).AutoClear(true).Overflow(VerticalOverflow.Crop).Start(context =>
        {
            void Refresh(bool changed)
            {
                var nextSize = TerminalSize();
                var nextFrame = SpinnerFrame();
                if (!changed && nextSize == size && (!animatedRows || nextFrame == spinnerFrame))
                    return;

                size = nextSize;
                spinnerFrame = nextFrame;
                context.UpdateTarget(Frame(size.Width, size.Height, spinnerFrame));
                context.Refresh();
            }

            context.Refresh();
            while (!cancellationToken.IsCancellationRequested)
            {
                var changed = false;
                var update = Interlocked.Exchange(ref latest, null);
                if (update is not null && !calculationFinished)
                {
                    plan = update.Preview;
                    completed = new HashSet<string>(update.CompletedRepositories, comparer);
                    RebuildRows();
                    changed = true;
                }
                if (!calculationFinished && calculation.IsCompleted)
                {
                    plan = calculation.GetAwaiter().GetResult();
                    completed.UnionWith(plan.RepositoryRoots);
                    calculationFinished = true;
                    RebuildRows();
                    changed = true;
                }
                // Handle queued input under the state that was visible when it arrived.
                if (!Console.KeyAvailable)
                {
                    Refresh(AdvanceVerification() || changed);
                    Thread.Sleep(50);
                    continue;
                }
                Refresh(changed);
                var input = Console.ReadKey(intercept: true);
                var key = input.Key;
                if (IsControlC(input))
                    break;
                if (key == ConsoleKey.Escape)
                {
                    if (!marks.HasMarks)
                        break;
                    marks.Clear();
                    ResetVerification();
                    status = null;
                }
                else if (Navigate(input, size.Height))
                {
                    Refresh(true);
                    continue;
                }
                else if (selected < 0 || size.Height < 2)
                    continue;
                else if (key == ConsoleKey.Delete)
                {
                    var row = rows[selected];
                    if (!marks.Includes(row.Path) && row.Remaining == 0 && !IsCalculating(row.Path))
                        continue;
                    marks.Toggle(row.Path);
                    if (verificationStarted)
                        UpdateVerificationMarks();
                    status = null;
                }
                else if (key == ConsoleKey.Enter && marks.HasMarks && calculationFinished)
                {
                    if (!verificationStarted)
                    {
                        verificationStarted = true;
                        UpdateVerificationMarks();
                        status = null;
                    }
                    else if (checkedBatch is not null)
                    {
                        var batch = checkedBatch.Select(item => (item.Plan, item.Repository,
                            Files: item.Plan.Entries.Count(entry => !entry.IsDirectory))).ToArray();
                        foreach (var item in batch)
                            preparedPlans.Remove(item.Repository);
                        marks.Clear();
                        ResetVerification();

                        status = null;
                        deleting = true;
                        deletionFileTotal = batch.Sum(item => (long)item.Files);
                        Interlocked.Exchange(ref deletionFilesProcessed, 0);
                        long filesThroughRepository = 0;
                        var previousErrors = errors.Count;
                        var exitAfterCleanup = false;
                        foreach (var item in batch)
                        {
                            workingRepository = item.Repository;
                            Refresh(true);

                            var deletedEntries = new List<CleanupEntry>();
                            var displayedProgress = filesThroughRepository;
                            var deletion = Task.Run(() => cleaner.Delete(item.Plan, onRemoving: null,
                                onDeleted: deletedEntries.Add,
                                onFileProcessed: () => Interlocked.Increment(ref deletionFilesProcessed)));
                            CleanupResult result;
                            try
                            {
                                do
                                {
                                    var navigated = false;
                                    while (Console.KeyAvailable)
                                    {
                                        var cleanupInput = Console.ReadKey(intercept: true);
                                        if (cleanupInput.Key == ConsoleKey.Escape || IsControlC(cleanupInput))
                                            exitAfterCleanup = true;
                                        else
                                            navigated |= Navigate(cleanupInput, size.Height);
                                    }
                                    var count = Interlocked.Read(ref deletionFilesProcessed);
                                    Refresh(navigated || count != displayedProgress);
                                    displayedProgress = count;
                                    if (!deletion.IsCompleted)
                                        Thread.Sleep(50);
                                } while (!deletion.IsCompleted || Console.KeyAvailable);
                            }
                            finally
                            {
                                // Keep the worker inside the live session if input or rendering fails.
                                result = deletion.GetAwaiter().GetResult();
                            }
                            // A repository-level failure settles any files it could not check.
                            filesThroughRepository += item.Files;
                            Interlocked.Exchange(ref deletionFilesProcessed, filesThroughRepository);
                            var deleted = new HashSet<string>(comparer);
                            foreach (var entry in deletedEntries)
                            {
                                deleted.Add(entry.Path);
                                for (var path = entry.Path; path is not null; path = Path.GetDirectoryName(path))
                                    if (saved.TryGetValue(path, out var previous))
                                        saved[path] = previous + entry.Bytes;
                            }
                            files += result.Files;
                            directories += result.Directories;
                            bytes += result.BytesDeleted;
                            errors.AddRange(result.Errors);
                            UpdateCheckedTotals(item.Plan, deleted);
                            RebuildRows();
                        }
                        workingRepository = null;
                        deleting = false;
                        status = errors.Count > previousErrors ? ("Cleanup finished with errors", null) : ("Saved", bytes);
                        if (exitAfterCleanup)
                            break;
                    }
                }
                else
                    continue;
                Refresh(true);
            }
        });
    }
    finally
    {
        cancellation.Cancel();
        preparationCancellation?.Cancel();
        try
        {
            calculation.GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        if (preparation is not null)
        {
            try
            {
                preparation.GetAwaiter().GetResult();
            }
            catch (OperationCanceledException) when (preparationCancellation!.IsCancellationRequested) { }
            catch (Exception ex) when (IsVerificationError(ex))
            {
                errors.Add(ex.Message);
            }
            finally
            {
                preparationCancellation!.Dispose();
            }
        }
    }
    errors.AddRange(plan.Errors);
    return (new CleanupResult(files, directories, bytes, errors.AsReadOnly()), plan);

    int SpinnerFrame() => (int)(animation.ElapsedMilliseconds / 100 % Spinner.Known.Line.Frames.Count);
}

static (int Width, int Height) TerminalSize() => (AnsiConsole.Profile.Width, AnsiConsole.Profile.Height);

static bool IsControlC(ConsoleKeyInfo input) =>
    input.Key == ConsoleKey.C && input.Modifiers.HasFlag(ConsoleModifiers.Control);

static bool IsVerificationError(Exception error) =>
    error is IOException or UnauthorizedAccessException or InvalidOperationException
        or System.ComponentModel.Win32Exception or ArgumentException;

static void AppendProgressBar(Paragraph line, string operation, long done, long total, int availableWidth)
{
    var countLabel = $"{done}/{total}";
    var label = availableWidth >= countLabel.Length + operation.Length + 8
        ? $"{operation} {countLabel}" : countLabel;
    line.Append(label);

    var barWidth = Math.Clamp(availableWidth - label.Length - 3, 0, 40);
    if (barWidth == 0)
        return;
    var filled = total == 0 ? 0 : (int)(barWidth * (done / (double)total));
    line.Append(" [").Append(new string('#', filled), Constants.Size)
        .Append(new string('-', barWidth - filled), Constants.CompletedFolder).Append("]");
}

static IRenderable BottomAlignedFrame(int height, IReadOnlyList<IRenderable> lines)
{
    var spareRows = height > 1 ? 1 : 0;
    var padding = Math.Max(0, height - lines.Count - spareRows);
    var blank = Line(" ");
    // Include the spare row in the frame so any height reduction resets Spectre's live shape.
    return new Rows(Enumerable.Repeat<IRenderable>(blank, padding)
        .Concat(lines.Select(line => new TerminalLine(line)))
        .Concat(Enumerable.Repeat<IRenderable>(blank, spareRows)));
}

static Text Line(string value, Style? style = null) => new(value, style ?? Style.Plain) { Overflow = Overflow.Crop };

static string SingleLine(string value) =>
    string.Concat(value.Select(character => char.IsControl(character) ? ' ' : character));

static string[] FolderParts(string root, string folder) => Path.GetRelativePath(root, folder)
    .Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);

static int FolderDepth(string root, string folder) =>
    Path.GetRelativePath(root, folder) == "." ? 0 : FolderParts(root, folder).Length;

static bool IsAtOrBelow(string path, string parent)
{
    var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    return string.Equals(path, parent, comparison)
        || path.StartsWith(Path.EndsInDirectorySeparator(parent) ? parent : parent + Path.DirectorySeparatorChar,
            comparison);
}

static string FormatFolder(string root, string folder) =>
    new string(' ', Math.Max(0, FolderDepth(root, folder) - 1) * 2) + new DirectoryInfo(folder).Name;

static string FormatSize(long bytes)
{
    string[] units = ["B", "KiB", "MiB", "GiB", "TiB", "PiB", "EiB"];
    var size = (double)bytes;
    var unit = 0;
    while (size >= 1024 && unit < units.Length - 1)
    {
        size /= 1024;
        unit++;
    }
    return $"{size:0.##} {units[unit]}";
}
