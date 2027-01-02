namespace InovanceAutoshop.Worker;

// Plain-text normalization rules for ST code written into H530 POU text stores. Kept free of
// native dependencies so the unit-test project can link this file directly.
public static class StTextNormalization
{
    // Strips leading U+FEFF (a UTF-8 BOM decoded into a string becomes this code point) and
    // normalizes line endings to CRLF. AutoShop's ST compiler treats a leading U+FEFF as part of
    // the first token and reports a line-1 syntax error, so it must never reach the POU text.
    public static string NormalizeStCode(string? s) =>
        (s ?? "").TrimStart('\uFEFF').Replace("\r\n", "\n").Replace('\r', '\n').Replace("\n", "\r\n");

    // AutoShop's ST compiler stops reading at the first NUL (U+0000) and reports no error, so any
    // code after a NUL is silently dropped when the POU is compiled in the IDE. Callers must reject
    // such code instead of writing a truncated implementation. Returns a 1-based line/column
    // location for diagnostics, or null when the text contains no NUL.
    public static (int Line, int Column)? FindNul(string? s)
    {
        if (string.IsNullOrEmpty(s)) return null;
        int index = s.IndexOf('\0');
        if (index < 0) return null;
        int line = 1, column = 1;
        for (int i = 0; i < index; i++)
        {
            if (s![i] == '\n' || (s[i] == '\r' && (i + 1 >= index || s[i + 1] != '\n')))
            {
                line++;
                column = 1;
            }
            else if (s[i] != '\r')
            {
                column++;
            }
        }
        return (line, column);
    }
}
