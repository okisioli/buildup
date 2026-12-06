using Buildup.Core;
using Spectre.Console;
using Spectre.Console.Rendering;

if (args.Length == 1 && args[0] is "--help" or "-h")
{
    Console.WriteLine("Usage: buildup");
    Console.WriteLine("Deletes ignored files in the current or nearest containing Git repository, or repositories below the current directory.");
    Console.WriteLine("Previews cleanup; use Up/Down to select, Right/+ to expand, Left/- to collapse the folder or its parent, Delete to prepare cleanup, and Enter to confirm.");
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
    Console.Write("\u001b[?1049h");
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

    void CheckCancellation()
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (animate && Console.KeyAvailable)
        {
            var input = Console.ReadKey(intercept: true);
            if (input.Key == ConsoleKey.C && input.Modifiers.HasFlag(ConsoleModifiers.Control))
                throw new OperationCanceledException();
        }
    }

    if (!animate)
    {
        string? lastPhase = null;
        var detailTimer = System.Diagnostics.Stopwatch.StartNew();
        var firstDetail = true;
        var plainPlan = cleaner.Scan(root, folder =>
        {
            CheckCancellation();
            folders++;
            if (folder != root)
                Console.WriteLine($"Scanning ({folders} folders):\n  {FormatFolder(root, folder)}");
        }, (phase, current, total) =>
        {
            CheckCancellation();
            firstDetail = true;
            if (phase != lastPhase)
            {
                Console.WriteLine($"{phase} ({current}/{total})...");
                lastPhase = phase;
            }
        }, detail =>
        {
            CheckCancellation();
            if (!firstDetail && detailTimer.ElapsedMilliseconds < 1000)
                return;
            Console.WriteLine($"  {detail}");
            firstDetail = false;
            detailTimer.Restart();
        });
        Console.WriteLine($"Scan complete: {folders} folders scanned.");
        return plainPlan;
    }

    var refreshTimer = System.Diagnostics.Stopwatch.StartNew();
    return AnsiConsole.Live(Line("Finding Git repositories...")).AutoClear(true)
        .Overflow(VerticalOverflow.Crop).Start(context =>
    {
        context.Refresh();
        return cleaner.Prepare(root, folder =>
        {
            CheckCancellation();
            folders++;
            if (refreshTimer.ElapsedMilliseconds < 100)
                return;

            var detail = Path.GetRelativePath(root, folder);
            if (detail == ".")
                detail = new DirectoryInfo(root).Name;
            context.UpdateTarget(Line($"Scanning {folders} folders: {SingleLine(detail)}"));
            context.Refresh();
            refreshTimer.Restart();
        });
    });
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
    CleanupPlan? checkedPlan = null;
    string? preparationPath = null;
    bool IsCalculating(string folder) => plan.RepositoryRoots
        .Any(repository => IsAtOrBelow(repository, folder) && !completed.Contains(repository));

    var preparedPlans = new Dictionary<string, CleanupPlan>(comparer);
    var revised = new Dictionary<string, FolderEstimate>(comparer);
    var expanded = new HashSet<string>(comparer);
    var allRows = CleanupFolders(plan, revised, plan.RepositoryRoots);
    var rows = VisibleRows();
    var saved = allRows.ToDictionary(row => row.Path, _ => 0L, comparer);
    var errors = new List<string>();
    var files = 0;
    var directories = 0;
    long bytes = 0;
    var selected = 0;
    var firstVisible = 0;
    var confirming = false;
    var status = "";
    var animatedRows = false;

    void CancelConfirmation()
    {
        if (confirming)
            status = "";
        confirming = false;
        checkedPlan = null;
        if (preparation is { IsCompleted: false })
            preparationCancellation?.Cancel();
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
        var selectedPath = rows.Count > 0 ? rows[selected].Path : null;
        allRows = CleanupFolders(plan, revised,
            plan.RepositoryRoots.Where(repository => !completed.Contains(repository)));
        rows = VisibleRows();
        var newSelection = selectedPath is null ? -1
            : rows.FindIndex(row => comparer.Equals(row.Path, selectedPath));
        if (newSelection < 0)
            CancelConfirmation();
        selected = newSelection >= 0 ? newSelection : Math.Clamp(selected, 0, Math.Max(0, rows.Count - 1));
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

    IRenderable Frame(int height, int spinnerFrame)
    {
        animatedRows = false;
        if (height < 2)
            return Line("Resize terminal (Esc exits)");

        // Leave a spare terminal row for the live renderer and always leave room for the selection.
        var showHeader = height >= 7;
        var footerLines = height >= 5 ? 2 : height >= 3 ? 1 : 0;
        var capacity = height - 1 - (showHeader ? 1 : 0) - footerLines;
        var count = Math.Min(rows.Count, capacity);
        firstVisible = Math.Clamp(firstVisible, 0, rows.Count - count);
        if (count > 0)
            firstVisible = Math.Clamp(firstVisible, Math.Max(0, selected - count + 1), selected);

        var lines = new List<IRenderable>();
        if (showHeader)
        {
            var range = count == 0 ? "0" : $"{firstVisible + 1}-{firstVisible + count}/{rows.Count}";
            lines.Add(Line($"Folders {range} | Saved {FormatSize(bytes)}"));
        }
        if (count == 0)
            lines.Add(Line("No folders to clean."));

        var spinner = Spinner.Known.Line.Frames[spinnerFrame] + " ";
        var confirmation = confirming
            ? checkedPlan is not null ? $"Enter: clean {FormatSize(checkedPlan.BytesToDelete)}"
                : IsCalculating(rows[selected].Path) ? "Waiting for estimate" : "Checking cleanup"
            : "";
        for (var i = firstVisible; i < firstVisible + count; i++)
        {
            var row = rows[i];
            var label = FormatFolder(plan.RootPath, row.Path);
            var isSelected = i == selected;
            var calculating = IsCalculating(row.Path);
            var preparing = isSelected && confirming && checkedPlan is null && !calculating;
            animatedRows |= calculating || preparing;
            var marker = preparing || calculating ? spinner
                : row.HasChildren && (isSelected || expanded.Contains(row.Path)) ? "> " : "  ";
            var markerStyle = preparing ? Constants.ConfirmationMessage
                : calculating ? Constants.CalculatingSpinner : Style.Plain;
            var pendingCleanup = confirming && IsAtOrBelow(row.Path, rows[selected].Path);
            var nameStyle = pendingCleanup
                ? isSelected ? Constants.ConfirmationFolder : Constants.ConfirmationDescendant
                : calculating ? (isSelected ? Constants.SelectedCalculatingFolder : Constants.CalculatingFolder)
                : row.Remaining == 0 ? (isSelected ? Constants.SelectedCompletedFolder : Constants.CompletedFolder)
                : isSelected ? Constants.SelectedFolder : Constants.FolderName;
            var sizeStyle = pendingCleanup ? Constants.ConfirmationSize : Constants.FolderSize;
            var line = new Paragraph(marker, markerStyle) { Overflow = Overflow.Crop };
            if (isSelected && confirming && footerLines == 0)
                line.Append(confirmation + " | ", Constants.ConfirmationMessage);
            line.Append(SingleLine(label), nameStyle).Append("  ");
            if (row.Remaining == 0 && !calculating)
                line.Append($"{FormatSize(saved.GetValueOrDefault(row.Path))} saved", Constants.SavedSize);
            else
            {
                line.Append(FormatSize(row.Bytes), sizeStyle);
                if (saved.GetValueOrDefault(row.Path) > 0)
                    line.Append("  ").Append($"{FormatSize(saved[row.Path])} saved", Constants.SavedSize);
            }
            lines.Add(line);
        }
        if (footerLines > 0)
        {
            var help = confirming ? "Esc: cancel"
                : "Up/Down: move | +/-: tree | Del: prepare | Esc: exit";
            var message = confirming ? confirmation : status;
            if (message.Length == 0 && !calculationFinished)
                message = "Estimating sizes";
            var warnings = errors.Count + plan.SkippedRepositories.Count + plan.Errors.Count;
            if (warnings > 0)
                message = message.Length > 0 ? $"{message} | {warnings} warnings on exit" : $"{warnings} warnings on exit";
            lines.Add(Line(message.Length > 0 ? message : help, confirming ? Constants.ConfirmationMessage : Style.Plain));
            if (footerLines == 2 && message.Length > 0)
                lines.Add(Line(help));
        }
        return new Rows(lines);
    }

    try
    {
        var size = TerminalSize();
        var spinnerFrame = SpinnerFrame();
        AnsiConsole.Live(Frame(size.Height, spinnerFrame)).AutoClear(true).Overflow(VerticalOverflow.Crop).Start(context =>
        {
            void Refresh(bool changed)
            {
                var nextSize = TerminalSize();
                var nextFrame = SpinnerFrame();
                if (!changed && nextSize == size && (!animatedRows || nextFrame == spinnerFrame))
                    return;

                size = nextSize;
                spinnerFrame = nextFrame;
                context.UpdateTarget(Frame(size.Height, spinnerFrame));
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
                if (preparation is { IsCompleted: true } && preparationPath is { } finishedPath)
                {
                    var isCurrent = !preparationCancellation!.IsCancellationRequested
                        && confirming && rows.Count > 0 && comparer.Equals(rows[selected].Path, finishedPath);
                    try
                    {
                        var result = preparation.GetAwaiter().GetResult();
                        var complete = result.Errors.Count == 0 && result.SkippedRepositories.Count == 0;
                        if (!preparationCancellation.IsCancellationRequested && complete && result.Entries.Count > 0)
                            preparedPlans[finishedPath] = result;
                        if (isCurrent)
                        {
                            errors.AddRange(result.Errors);
                            errors.AddRange(result.SkippedRepositories);
                            changed = true;
                            if (complete)
                            {
                                UpdateCheckedTotals(result);
                                RebuildRows();
                            }
                            if (result.Entries.Count == 0)
                            {
                                CancelConfirmation();
                                status = complete ? "No eligible artifacts remain." : "Cleanup check failed.";
                            }
                            else if (confirming)
                                checkedPlan = result;
                        }
                    }
                    catch (OperationCanceledException) when (preparationCancellation.IsCancellationRequested) { }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                        or InvalidOperationException or System.ComponentModel.Win32Exception or ArgumentException)
                    {
                        if (isCurrent)
                        {
                            errors.Add(ex.Message);
                            CancelConfirmation();
                            status = "Cleanup check failed.";
                            changed = true;
                        }
                    }
                    finally
                    {
                        preparation = null;
                        preparationPath = null;
                        preparationCancellation.Dispose();
                        preparationCancellation = null;
                    }
                }
                if (confirming && checkedPlan is null && preparation is null)
                {
                    var selectedPath = rows[selected].Path;
                    if (!IsCalculating(selectedPath))
                    {
                        var preview = plan;
                        preparationPath = selectedPath;
                        preparationCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token);
                        var token = preparationCancellation.Token;
                        preparation = Task.Run(() => cleaner.PrepareCleanup(preview, selectedPath, cancellationToken: token));
                        changed = true;
                    }
                }
                Refresh(changed);
                if (!Console.KeyAvailable)
                {
                    Thread.Sleep(50);
                    continue;
                }
                var input = Console.ReadKey(intercept: true);
                var key = input.Key;
                if (key == ConsoleKey.C && input.Modifiers.HasFlag(ConsoleModifiers.Control))
                    break;
                if (key == ConsoleKey.Escape)
                {
                    if (!confirming)
                        break;
                    CancelConfirmation();
                }
                else if (rows.Count == 0 || size.Height < 2)
                    continue;
                else if (key is ConsoleKey.UpArrow or ConsoleKey.DownArrow)
                {
                    CancelConfirmation();
                    selected = (selected + (key == ConsoleKey.UpArrow ? rows.Count - 1 : 1)) % rows.Count;
                }
                else if (key is ConsoleKey.RightArrow or ConsoleKey.LeftArrow || input.KeyChar is '+' or '-')
                {
                    CancelConfirmation();
                    var row = rows[selected];
                    if (key == ConsoleKey.RightArrow || input.KeyChar == '+')
                    {
                        if (row.HasChildren)
                            expanded.Add(row.Path);
                    }
                    else if (!expanded.Remove(row.Path) && Path.GetDirectoryName(row.Path) is { } parent
                        && expanded.Remove(parent))
                        selected = rows.FindIndex(candidate => comparer.Equals(candidate.Path, parent));

                    rows = VisibleRows();
                }
                else if (key == ConsoleKey.Delete && (!confirming || checkedPlan is not null))
                {
                    var row = rows[selected];
                    var calculating = IsCalculating(row.Path);
                    preparedPlans.TryGetValue(row.Path, out var cachedPlan);
                    if (cachedPlan is null && !calculating && row.Remaining == 0)
                        continue;

                    confirming = true;
                    checkedPlan = cachedPlan;
                }
                else if (key == ConsoleKey.Enter && confirming && checkedPlan is not null
                    && !IsCalculating(rows[selected].Path))
                {
                    var selectedPath = rows[selected].Path;
                    foreach (var path in preparedPlans.Keys.Where(path =>
                        IsAtOrBelow(path, selectedPath) || IsAtOrBelow(selectedPath, path)).ToArray())
                        preparedPlans.Remove(path);

                    confirming = false;
                    status = "Deleting artifacts";
                    Refresh(true);
                    var removed = 0;
                    var deleted = new HashSet<string>(comparer);
                    var result = cleaner.Delete(checkedPlan, onDeleted: entry =>
                    {
                        deleted.Add(entry.Path);
                        foreach (var row in allRows)
                            if (IsAtOrBelow(entry.Path, row.Path))
                                saved[row.Path] += entry.Bytes;
                        if (++removed % 128 == 0)
                        {
                            status = $"Deleted {removed} items";
                            Refresh(true);
                        }
                    });
                    files += result.Files;
                    directories += result.Directories;
                    bytes += result.BytesDeleted;
                    errors.AddRange(result.Errors);
                    UpdateCheckedTotals(checkedPlan, deleted);
                    checkedPlan = null;
                    RebuildRows();
                    status = result.Errors.Count > 0 ? "Cleanup finished with errors" : $"Saved {FormatSize(bytes)}";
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
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                or InvalidOperationException or System.ComponentModel.Win32Exception or ArgumentException)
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
