namespace ProjectTurtle.App;

/// <summary>
///     Locates the repository's asset folder from wherever the executable runs. Walks up from the binary
///     directory until it finds a folder containing "assets"; fails loudly instead of guessing.
/// </summary>
internal static class AssetPaths
{
    public static string Root { get; } = FindRoot();

    public static string Resolve(string relativePath) => Path.Combine(Root, "assets", relativePath);

    private static string FindRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        for (var depth = 0; depth < 8 && directory is not null; depth++)
        {
            if (Directory.Exists(Path.Combine(directory.FullName, "assets")))
                return directory.FullName;

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException(
            $"Could not find an 'assets' directory above '{AppContext.BaseDirectory}'"
        );
    }
}
