using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;

namespace LLMAutocorrect.Updates;

internal static class AppVersion
{
    internal const string ExecutableName = "LLMAutocorrect.exe";
    private static readonly Version AssemblyVersion = typeof(AppVersion).Assembly.GetName().Version!;
    internal static Version Current { get; } = new(AssemblyVersion.Major, AssemblyVersion.Minor, AssemblyVersion.Build);

    // Only published bundles are self-updating. In particular, never overwrite a dotnet build/test output.
    [UnconditionalSuppressMessage("SingleFile", "IL3000", Justification = "An empty location identifies a bundled assembly.")]
    internal static bool IsBundled => string.IsNullOrEmpty(typeof(AppVersion).Assembly.Location);

    internal static bool TryParseStable(string? value, out Version version)
    {
        if (value is { Length: <= 32 } && Version.TryParse(value, out var parsed) && parsed.Build >= 0 &&
            parsed.Revision < 0 && string.Equals(parsed.ToString(3), value, StringComparison.Ordinal))
        {
            version = parsed;
            return true;
        }
        version = null!;
        return false;
    }

    internal static bool MatchesExecutable(string path, Version version)
    {
        var info = FileVersionInfo.GetVersionInfo(path);
        return info.ProductName == "LLM Autocorrect" && info.FileMajorPart == version.Major &&
               info.FileMinorPart == version.Minor && info.FileBuildPart == version.Build && info.FilePrivatePart == 0;
    }
}
