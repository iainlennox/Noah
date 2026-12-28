namespace Noah.Cli;

/// <summary>
/// The Noah terminal palette. Colours are chosen to sit on a navy background and
/// to keep meaning consistent across the app: mint marks identity and status
/// accents, amber is reserved for emphasis, teal is metadata and command hints,
/// and conversation text uses a light neutral. Colour is disabled automatically
/// when output is redirected or <c>NO_COLOR</c> is set so piped output stays
/// clean; text labels always accompany colour so meaning never depends on it.
/// </summary>
internal static class TerminalTheme
{
    public static readonly bool Enabled = DetectColor();

    // Identity / status accents.
    public static readonly string Mint = Fg(110, 231, 183);
    // Emphasis (headings, active tool names, warnings that are not failures).
    public static readonly string Amber = Fg(252, 211, 77);
    // Metadata, labels and command hints — bright teal for contrast on navy.
    public static readonly string Teal = Fg(103, 232, 249);
    // Ephemeral accents used by streaming animations.
    public static readonly string CyberPink = Fg(255, 62, 165);
    public static readonly string MatrixGreen = Fg(74, 222, 128);
    // Conversation text.
    public static readonly string Neutral = Fg(226, 232, 240);
    // Secondary / dimmed text.
    public static readonly string Muted = Fg(148, 163, 184);
    // Failures and destructive state.
    public static readonly string Error = Fg(248, 113, 113);

    public static readonly string Bold = Enabled ? "\u001b[1m" : string.Empty;
    public static readonly string Dim = Enabled ? "\u001b[2m" : string.Empty;
    public static readonly string Italic = Enabled ? "\u001b[3m" : string.Empty;
    public static readonly string Reset = Enabled ? "\u001b[0m" : string.Empty;

    private static string Fg(int r, int g, int b)
        => Enabled ? $"\u001b[38;2;{r};{g};{b}m" : string.Empty;

    private static bool DetectColor()
    {
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NO_COLOR"))) return false;
        if (string.Equals(Environment.GetEnvironmentVariable("NOAH_NO_COLOR"), "1", StringComparison.Ordinal)
            || string.Equals(Environment.GetEnvironmentVariable("IRL_NO_COLOR"), "1", StringComparison.Ordinal)) return false;
        try { return !Console.IsOutputRedirected; }
        catch { return true; }
    }
}
