using System.Globalization;

namespace ProjectTurtle.Tools.PlumeBake;

/// <summary>
///     Entry point.  Parses the command line, then either verifies an existing plume field or bakes the
///     requested presets; all of the work lives in the sibling classes.
/// </summary>
internal static class Program
{
    private static int Main(string[] args)
    {
        // The report table and the preview file names are formatted with invariant culture so the output is
        // the same on a machine with a comma decimal separator.
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

        if (!PlumeBakeOptions.TryParse(args, out PlumeBakeOptions options, out string error))
        {
            Console.Error.WriteLine($"plumebake: {error}");
            Console.Error.WriteLine();
            Console.Error.WriteLine(PlumeBakeOptions.Usage);
            return 2;
        }

        if (options.HelpRequested)
        {
            Console.WriteLine(PlumeBakeOptions.Usage);
            return 0;
        }

        try
        {
            if (options.VerifyPath is { } verifyPath)
            {
                return PlumeFieldVerifier.Run(RepositoryRoot.Resolve(verifyPath));
            }

            return BakeRunner.Run(options);
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or FormatException)
        {
            Console.Error.WriteLine($"plumebake: {exception.Message}");
            return 1;
        }
    }
}
