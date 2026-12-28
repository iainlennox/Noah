namespace Noah.Core.Sessions;

/// <summary>
/// Persists a session tree to a single serialized JSON file on disk.
/// </summary>
public sealed class SessionFileStore
{
    private readonly string _path;

    public SessionFileStore(string path)
    {
        _path = path;
    }

    public string FilePath => _path;

    /// <summary>Where an unreadable session file was kept by <see cref="TryLoad"/>, or null.</summary>
    public string? DamagedCopyPath { get; private set; }

    public SessionTree? TryLoad()
    {
        if (!File.Exists(_path)) return null;
        var json = File.ReadAllText(_path);
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return SessionTree.Deserialize(json);
        }
        catch
        {
            KeepDamagedFile();
            return null;
        }
    }

    /// <summary>Writes the tree so that an interrupted save leaves the previous file intact.</summary>
    public void Save(SessionTree tree)
    {
        var dir = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var temporary = _path + ".tmp";
        File.WriteAllText(temporary, tree.Serialize());
        File.Move(temporary, _path, overwrite: true);
    }

    // The next save would otherwise replace history that may still be recoverable.
    private void KeepDamagedFile()
    {
        try
        {
            var copy = $"{_path}.damaged-{DateTime.Now:yyyyMMdd-HHmmss}";
            File.Move(_path, copy, overwrite: true);
            DamagedCopyPath = copy;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Starting without history is still better than not starting.
        }
    }
}
