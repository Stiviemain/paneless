using System.Text;

namespace Paneless.Core;

/// <summary>Builds Freedesktop `.desktop` entries for Linux autostart and Remote app launchers.</summary>
public static class DesktopEntry
{
    /// <summary>Formats an Exec= line following the Freedesktop Desktop Entry Specification.</summary>
    public static string FormatExec(string executablePath, params string[] args)
    {
        var sb = new StringBuilder();
        AppendArg(sb, executablePath);
        foreach (var arg in args)
        {
            sb.Append(' ');
            AppendArg(sb, arg);
        }
        return sb.ToString();
    }

    static void AppendArg(StringBuilder sb, string arg)
    {
        if (arg.Length > 0 && !arg.Any(c => char.IsWhiteSpace(c) || c is '"' or '\'' or '\\' or '>' or '<' or '~' or '|' or '&' or ';' or '$' or '*' or '?' or '#' or '(' or ')' or '`'))
        {
            sb.Append(arg.Replace("%", "%%"));
            return;
        }
        sb.Append('"');
        foreach (var ch in arg)
        {
            if (ch is '"' or '$' or '`' or '\\') sb.Append('\\').Append(ch);
            else if (ch == '%') sb.Append("%%");
            else if (!char.IsControl(ch)) sb.Append(ch);
        }
        sb.Append('"');
    }

    static string CleanValue(string s) =>
        new string(s.Select(c => char.IsControl(c) ? ' ' : c).ToArray()).Trim();

    /// <summary>Renders a complete UTF-8 LF-terminated `[Desktop Entry]` file.</summary>
    public static string Build(
        string name,
        string comment,
        string execLine,
        string? iconPath = null,
        string? startupWmClass = null,
        string? categories = null,
        bool autostart = false)
    {
        var lines = new List<string>
        {
            "[Desktop Entry]",
            "Type=Application",
            "Version=1.0",
            "Name=" + CleanValue(name),
        };
        if (!string.IsNullOrWhiteSpace(comment))
            lines.Add("Comment=" + CleanValue(comment));
        lines.Add("Exec=" + execLine);
        if (!string.IsNullOrWhiteSpace(iconPath))
            lines.Add("Icon=" + CleanValue(iconPath));
        lines.Add("Terminal=false");
        if (!string.IsNullOrWhiteSpace(categories))
            lines.Add("Categories=" + CleanValue(categories));
        if (!string.IsNullOrWhiteSpace(startupWmClass))
            lines.Add("StartupWMClass=" + CleanValue(startupWmClass));
        if (autostart)
            lines.Add("X-GNOME-Autostart-enabled=true");
        return string.Join('\n', lines) + '\n';
    }
}
