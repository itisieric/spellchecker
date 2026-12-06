namespace LLMAutocorrect.Updates;

// All writes stay on the installation volume and are limited to the app and these staging files.
internal sealed class StartupUpdateFiles
{
    internal const string DirectoryName = ".spellchecker-update";
    internal const string HelperName = "Spellchecker.Updater.exe";

    internal string Installed { get; }
    internal string Stage { get; }
    internal string Helper => Path.Combine(Stage, HelperName);
    internal string Download => Path.Combine(Stage, "download.exe");
    internal string Previous => Path.Combine(Stage, "previous.exe");
    private string PendingBackup => Path.Combine(Stage, "previous.pending");

    internal StartupUpdateFiles(string executable)
    {
        Installed = Path.GetFullPath(executable);
        var directory = Path.GetDirectoryName(Installed)!;
        if (!Path.GetFileName(Installed).Equals(AppVersion.ExecutableName, StringComparison.OrdinalIgnoreCase) ||
            Path.GetPathRoot(Installed) is not [_, ':', '\\'])
            throw new InvalidDataException("Unsupported installation path.");
        Stage = Path.Combine(directory, DirectoryName);
        CheckDirectories(directory);
        CheckFile(Installed);
    }

    internal static StartupUpdateFiles FromHelper(string executable)
    {
        var stage = Path.GetDirectoryName(executable)!;
        var files = new StartupUpdateFiles(Path.Combine(Path.GetDirectoryName(stage)!, AppVersion.ExecutableName));
        if (!string.Equals(files.Helper, executable, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Unexpected updater location.");
        files.CheckStage();
        return files;
    }

    internal void PrepareDownload()
    {
        Directory.CreateDirectory(Stage);
        CheckStage();
        RemoveDownload();
    }

    internal void CopyHelper()
    {
        CheckStage();
        DeleteFile(Helper);
        File.Copy(Installed, Helper);
    }

    internal void SwitchExecutable()
    {
        CheckStage();
        CheckFile(Installed);
        CheckFile(Download);
        DeleteFile(PendingBackup);
        File.Copy(Installed, PendingBackup);
        File.Move(PendingBackup, Previous, overwrite: true);
        // A same-volume replacement never exposes a partially copied executable at the shortcut path.
        File.Move(Download, Installed, overwrite: true);
    }

    internal void RestorePrevious()
    {
        CheckStage();
        CheckFile(Previous);
        CheckFile(Installed);
        File.Move(Previous, Installed, overwrite: true);
    }

    internal void RemoveDownload()
    {
        CheckDirectories(Stage);
        DeleteFile(Download);
    }

    private void CheckStage()
    {
        CheckDirectories(Stage);
        foreach (var file in new[] { Helper, Download, Previous, PendingBackup })
            CheckFile(file, allowMissing: true);
    }

    private static void DeleteFile(string path)
    {
        CheckFile(path, allowMissing: true);
        File.Delete(path);
    }

    private static void CheckDirectories(string path)
    {
        for (var directory = new DirectoryInfo(path); directory is not null; directory = directory.Parent)
            CheckType(directory.FullName, isDirectory: true, allowMissing: false);
    }

    private static void CheckFile(string path, bool allowMissing = false) => CheckType(path, false, allowMissing);

    private static void CheckType(string path, bool isDirectory, bool allowMissing)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            if (attributes.HasFlag(FileAttributes.ReparsePoint) || attributes.HasFlag(FileAttributes.Directory) != isDirectory)
                throw new InvalidDataException("Unexpected update file or directory type.");
        }
        catch (FileNotFoundException) when (allowMissing) { }
    }
}
