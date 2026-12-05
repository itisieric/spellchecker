namespace LLMAutocorrect.Correction;

internal static class ManualSelectionPolicy
{
    // Keep the existing provider/output budget. Longer selections need an
    // explicit larger-request workflow rather than silent truncation.
    internal const int MaximumCharacters = 300;

    internal static string Validate(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length < 2) return "empty";
        if (text.Length > MaximumCharacters) return "length";
        return text.Any(character => char.IsControl(character) && character is not '\r' and not '\n' and not '\t')
            ? "unsupported-control" : "valid";
    }

    internal static string? CaptureMessage(string reason) => reason switch
    {
        "length" => $"Select a smaller section (up to {MaximumCharacters} characters) and try spelling correction again.",
        "unsupported-control" => "The selection contains unsupported control characters. Nothing was changed.",
        _ => null
    };
}
