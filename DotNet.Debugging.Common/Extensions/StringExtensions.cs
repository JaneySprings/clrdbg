using System.Text;

namespace DotNet.Debugging.Common.Extensions;

public static class StringExtensions {
    public static string TrimStart(this string target, string trimString) {
        if (string.IsNullOrEmpty(trimString))
            return target;

        if (target.StartsWith(trimString, StringComparison.OrdinalIgnoreCase))
            return target.Substring(trimString.Length);

        return target;
    }
    public static string TrimEnd(this string target, string trimString) {
        if (string.IsNullOrEmpty(trimString))
            return target;

        if (target.EndsWith(trimString, StringComparison.OrdinalIgnoreCase))
            return target.Substring(0, target.Length - trimString.Length);

        return target;
    }

    public static string ToPlatformPath(this string? path) {
        if (string.IsNullOrEmpty(path))
            return string.Empty;

        return path
            .Replace('\\', System.IO.Path.DirectorySeparatorChar)
            .Replace('/', System.IO.Path.DirectorySeparatorChar)
            .Replace("\\\\", $"{System.IO.Path.DirectorySeparatorChar}")
            .Replace("//", $"{System.IO.Path.DirectorySeparatorChar}");
    }
    public static string TrimPathEnd(this string path) {
        return path.TrimEnd(System.IO.Path.DirectorySeparatorChar);
    }

    public static List<string> SplitCommandLine(this string commandLine) {
        var arguments = new List<string>();
        var argument = new StringBuilder();
        var isQuoted = false;
        var isStarted = false;
        foreach (var symbol in commandLine) {
            if (symbol == '"') {
                isQuoted = !isQuoted;
                isStarted = true;
                continue;
            }
            if (!char.IsWhiteSpace(symbol) || isQuoted) {
                argument.Append(symbol);
                isStarted = true;
                continue;
            }
            if (isStarted)
                arguments.Add(argument.ToString());
            argument.Clear();
            isStarted = false;
        }
        if (isStarted)
            arguments.Add(argument.ToString());
        return arguments;
    }
}