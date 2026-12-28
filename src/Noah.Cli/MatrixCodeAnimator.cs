using System.Text;

namespace Noah.Cli;

/// <summary>
/// Builds a compact digital-rain panel exclusively from printable characters
/// emitted by the model. It owns no timer; the TUI's existing animation loop
/// supplies frames.
/// </summary>
internal sealed class MatrixCodeAnimator
{
    private const int Capacity = 4_096;
    private readonly StringBuilder _characters = new();

    public void Reset() => _characters.Clear();

    public void Capture(string text)
    {
        foreach (var character in text)
            if (character is >= '!' and <= '~')
                _characters.Append(character);

        if (_characters.Length > Capacity)
            _characters.Remove(0, _characters.Length - Capacity);
    }

    public IReadOnlyList<string> Render(int width, int height, int frame)
    {
        if (_characters.Length == 0 || width < 4 || height < 1) return Array.Empty<string>();

        var columns = Math.Max(1, Math.Min(48, (width - 1) / 2));
        var cycle = height + 4;
        var rows = new string[height];
        for (var row = 0; row < height; row++)
        {
            var output = new StringBuilder(width * 2).Append(' ');
            for (var column = 0; column < columns; column++)
            {
                var head = PositiveModulo(frame + column * 3, cycle);
                var distance = PositiveModulo(head - row, cycle);
                if (distance <= 2)
                {
                    var index = PositiveModulo(frame * 17 + column * 7 + row * 3, _characters.Length);
                    var color = distance == 0
                        ? TerminalTheme.Bold + TerminalTheme.MatrixGreen
                        : TerminalTheme.Dim + TerminalTheme.MatrixGreen;
                    output.Append(color).Append(_characters[index]).Append(TerminalTheme.Reset);
                }
                else
                {
                    output.Append(' ');
                }
                output.Append(' ');
            }
            rows[row] = output.ToString().TrimEnd();
        }
        return rows;
    }

    private static int PositiveModulo(int value, int modulus)
        => (value % modulus + modulus) % modulus;
}
