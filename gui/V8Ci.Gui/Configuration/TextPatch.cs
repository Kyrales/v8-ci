namespace V8Ci.Gui.Configuration;

public sealed record TextPatch(int Start, int Length, string Replacement)
{
    public string Apply(string text)
    {
        if (Start < 0 || Length < 0 || Start > text.Length - Length)
            throw new ArgumentOutOfRangeException(nameof(Start), "Изменение выходит за границы документа.");
        return string.Concat(text.AsSpan(0, Start), Replacement, text.AsSpan(Start + Length));
    }
}
