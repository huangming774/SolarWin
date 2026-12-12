namespace SolarWin.Data;

/// <summary>Deletes SQLite database files and reports whether any of them are still on disk.</summary>
internal static class DatabaseFileCleanup
{
    public static bool TryDeleteAll(params string[] paths)
    {
        var handles = new List<FileStream>();
        var existing = new List<string>();
        try
        {
            foreach (var path in paths)
            {
                try
                {
                    // Deny data access while checking all sidecars. Existing readers/writers
                    // and read-only files fail here before any member of the set is deleted.
                    handles.Add(new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Delete));
                    existing.Add(path);
                }
                catch (FileNotFoundException)
                {
                }
                catch (DirectoryNotFoundException)
                {
                }
            }

            foreach (var path in existing)
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        finally
        {
            foreach (var handle in handles) handle.Dispose();
        }

        return paths.All(path => !File.Exists(path));
    }
}
