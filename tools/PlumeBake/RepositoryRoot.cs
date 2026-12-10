namespace ProjectTurtle.Tools.PlumeBake;

/// <summary>
///     Locates the repository root so that relative command-line paths mean the same thing no matter which
///     working directory the tool was started from.
/// </summary>
internal static class RepositoryRoot
{
    /// <summary>
    ///     Walks up from the running assembly looking for the directory that holds <c>assets/</c>.  Falls back
    ///     to the current directory so a detached copy still works with absolute paths.
    /// </summary>
    public static string Find()
    {
        string? directory = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(directory))
        {
            if (Directory.Exists(Path.Combine(directory, "assets")))
            {
                return directory;
            }

            directory = Path.GetDirectoryName(directory);
        }

        return Directory.GetCurrentDirectory();
    }

    /// <summary>Resolves a path against the repository root unless it is already absolute.</summary>
    public static string Resolve(string path) =>
        Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(Find(), path));
}
