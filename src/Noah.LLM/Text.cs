namespace Noah.LLM;

internal static class Text
{
    public static string Truncate(string value, int maxLength)
        => value.Length <= maxLength ? value : value[..maxLength] + "\u2026";
}