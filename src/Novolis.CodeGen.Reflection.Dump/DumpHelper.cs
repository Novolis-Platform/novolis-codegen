using System.Text.RegularExpressions;

namespace Novolis.CodeGen.Reflection.Dump;

internal static class DumpHelper
{
    private static readonly Regex VarDeclarationRegex = new(@"var\s+\w+\s*=\s*", RegexOptions.Compiled);
    private static readonly Regex NonLetterDigitUnderscoreRegex = new("[^a-zA-Z0-9_]", RegexOptions.Compiled);
    private static readonly Regex FileSafeIdRegex = new(@"[^a-zA-Z0-9_-]", RegexOptions.Compiled);

    public static string CleanId(string id) => NonLetterDigitUnderscoreRegex.Replace(id, "");

    /// <summary>File-name safe id: letters, digits, underscore, and hyphen.</summary>
    public static string ToFileSafeId(string id)
    {
        var safe = FileSafeIdRegex.Replace(id, "");
        if (string.IsNullOrEmpty(safe))
            throw new ArgumentException("Id must contain at least one letter, digit, underscore, or hyphen.", nameof(id));
        return safe;
    }

    public static string GetIndent() => new string(' ', 4);

    public static string GetIndent(int count) => new string(' ', count * 4);

    public static string ReplaceVarDeclaration<T>(string code) => VarDeclarationRegex.Replace(code, "return ");
}