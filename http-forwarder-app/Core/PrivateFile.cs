namespace http_forwarder_app.Core;

/// <summary>Files that only the app's user can read or write. Windows has no file modes, so there they get the directory's permissions.</summary>
public static class PrivateFile
{
    public const string TempSuffix = ".tmp";

    private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    /// <summary>
    /// Writes a new file and renames it over the old one. The new file never has the old file's mode, and a failed
    /// write leaves the old file complete.
    /// </summary>
    public static void WriteAllText(string path, string content)
    {
        var tempPath = path + TempSuffix;
        // The mode applies only when the file is created, so remove what an interrupted write left.
        File.Delete(tempPath);
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = OwnerOnly;
        try
        {
            using (var writer = new StreamWriter(tempPath, options))
            {
                writer.Write(content);
            }
            File.Move(tempPath, path, overwrite: true);
        }
        catch
        {
            // It can hold part of a request
            File.Delete(tempPath);
            throw;
        }
    }

    public static void Restrict(string path)
    {
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, OwnerOnly);
    }
}
