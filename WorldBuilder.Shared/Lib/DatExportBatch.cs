namespace WorldBuilder.Shared.Lib;

/// <summary>
/// Build the whole set on the destination volume. Only publish after all
/// writers close and verification succeeds. Roll back a failed rename without
/// deleting unrelated files in the user's output directory.
/// </summary>
internal sealed class DatExportBatch : IDisposable {
    readonly string _destination;
    readonly string _backup;
    bool _keepRecovery;
    public string Stage { get; }

    public DatExportBatch(string destination, string baseDirectory) {
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);
        _destination = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination));
        if (string.Equals(_destination, Path.TrimEndingDirectorySeparator(Path.GetFullPath(baseDirectory)),
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Choose an export directory outside the project's base DAT folder.");
        Directory.CreateDirectory(_destination);
        Stage = Path.Combine(_destination, $".acme-export-{Guid.NewGuid():N}");
        _backup = Path.Combine(Stage, "previous");
        Directory.CreateDirectory(Stage);
    }

    public void Publish() {
        string[] files = Directory.GetFiles(Stage);
        var changes = new Stack<(string final, string? backup)>();
        Directory.CreateDirectory(_backup);
        try {
            foreach (var file in files) {
                string name = Path.GetFileName(file);
                string final = Path.Combine(_destination, name);
                string? backup = File.Exists(final) ? Path.Combine(_backup, name) : null;
                if (backup != null) File.Replace(file, final, backup);
                else File.Move(file, final);
                changes.Push((final, backup));
            }
        }
        catch (Exception failure) {
            var errors = new List<Exception> { failure };
            while (changes.TryPop(out var change)) {
                try {
                    if (change.backup == null) File.Delete(change.final);
                    else File.Move(change.backup, change.final, overwrite: true);
                }
                catch (Exception e) {
                    _keepRecovery = true;
                    errors.Add(e);
                }
            }
            if (_keepRecovery)
                throw new AggregateException($"Export rollback incomplete. Recovery files retained in {Stage}.", errors);
            throw;
        }
    }

    public void Dispose() {
        if (_keepRecovery) return;
        try { Directory.Delete(Stage, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
            Console.WriteLine($"[Export] Could not remove staging folder {Stage}: {e.Message}");
        }
    }
}
