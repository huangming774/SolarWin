namespace SolarWin.Data;

/// <summary>Deletes SQLite database files and reports whether any of them are still on disk.</summary>
internal static class DatabaseFileCleanup
{
    public static bool TryDeleteAll(params string[] paths)
    {
        foreach (var path in paths)
        {
            if (!TryDelete(path))
            {
                return false;
            }
        }

        return paths.All(path => !File.Exists(path));
    }

    private static bool TryDelete(string path)
    {
        if (!File.Exists(path))
        {
            return true;
        }

        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        return !File.Exists(path);
    }
}
