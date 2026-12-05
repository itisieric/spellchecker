using LLMAutocorrect.Models;

namespace LLMAutocorrect.Correction;

// Retains the exact prefix, not a search for a similar word elsewhere. A deletion
// and retype is deliberately not equivalent to uninterrupted continuation.
internal sealed class TrackedCorrection(TypingSnapshot original)
{
    private bool _valid = true;
    internal TypingSnapshot Original { get; } = original;
    internal bool Observe(TypingSnapshot latest)
    {
        if (!_valid || !latest.IsSynchronized || latest.Window.WindowHandle != Original.Window.WindowHandle ||
            latest.Window.ProcessId != Original.Window.ProcessId || latest.BufferText.Length < Original.BufferText.Length ||
            !latest.BufferText.StartsWith(Original.BufferText, StringComparison.Ordinal)) return _valid = false;
        if (latest.BufferText.Length > Original.BufferText.Length && Original.BufferText.Length > 0 &&
            WordCharacter(Original.BufferText[^1]) && WordCharacter(latest.BufferText[Original.BufferText.Length]))
            return _valid = false; // the user is completing the original word, not adding a new one
        return true;
    }
    internal bool TryContinuation(TypingSnapshot latest, out string continuation)
    {
        continuation = string.Empty;
        if (!Observe(latest)) return false;
        continuation = latest.BufferText[Original.BufferText.Length..];
        return true;
    }

    internal static string PreserveContinuationBoundary(string original, string replacement, string continuation)
    {
        if (continuation.Length == 0) return replacement;
        var content = replacement.TrimEnd();
        var old = original.TrimEnd();
        if (content.Length == 0 || old.Length == 0 || content[^1] is not ('.' or '?' or '!') ||
            old[^1] is '.' or '?' or '!') return replacement;
        // Don't insert a newly invented sentence ending before words the user
        // has already appended, or duplicate punctuation they just typed.
        var first = continuation.TrimStart(' ', '\t');
        if (first.Length > 0 && (first[0] == content[^1] || first[0] is not ('\r' or '\n')))
            return content[..^1] + replacement[content.Length..];
        return replacement;
    }

    private static bool WordCharacter(char character) => char.IsLetterOrDigit(character) || character is '_' or '\'' or '\u2019';
}
