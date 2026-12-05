namespace LLMAutocorrect.Windows;

internal sealed record AnchoredText(string Prefix, string Original, string Suffix)
{
    internal string Before(string continuation) => Prefix + Original + continuation + Suffix;
    internal string After(string replacement, string continuation) => Prefix + replacement + continuation + Suffix;
    internal string CaretBefore(string continuation) => Prefix + Original + continuation;
    internal string CaretAfter(string replacement, string continuation) => Prefix + replacement + continuation;
    internal bool Matches(string document, string continuation) =>
        string.Equals(document, Before(continuation), StringComparison.Ordinal);
}
