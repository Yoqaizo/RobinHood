using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace RobinHood.Services;

/// <summary>
/// Non-destructive INI update. RobinHood regenerates the keys it manages, but a configs.*.ini that
/// already exists may hold keys from newer gbe_fork versions, user edits, comments or whole
/// sections RobinHood knows nothing about. <see cref="Merge"/> rewrites only the managed keys, in
/// place, and keeps every other line verbatim.
/// </summary>
public static class IniMerge
{
    private sealed record Managed(string Section, string Key, string Value);

    /// <summary>
    /// Merges the key=value pairs of <paramref name="generated"/> into <paramref name="existing"/>.
    /// Managed keys are updated where they already are; missing keys are added at the end of their
    /// section; missing sections are appended. Unknown keys, sections and comments are preserved.
    /// When <paramref name="existing"/> is empty the generated text is returned unchanged.
    /// </summary>
    public static string Merge(string? existing, string generated)
    {
        if (string.IsNullOrWhiteSpace(existing))
            return generated;

        string newline = existing.Contains("\r\n") ? "\r\n" : "\n";
        var managed = Parse(generated);
        var lines = existing.Replace("\r\n", "\n").Split('\n').ToList();
        bool hadTrailingNewline = lines.Count > 0 && lines[^1].Length == 0;
        if (hadTrailingNewline) lines.RemoveAt(lines.Count - 1);

        var applied = new HashSet<Managed>();
        string section = string.Empty;
        for (int i = 0; i < lines.Count; i++)
        {
            string trimmed = lines[i].Trim();
            if (IsSectionHeader(trimmed)) { section = SectionName(trimmed); continue; }
            if (!TryKey(trimmed, out string key)) continue;

            var m = managed.FirstOrDefault(x => !applied.Contains(x) &&
                string.Equals(x.Section, section, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(x.Key, key, StringComparison.OrdinalIgnoreCase));
            if (m == null) continue;

            int eq = lines[i].IndexOf('=');
            lines[i] = lines[i][..(eq + 1)] + m.Value;
            applied.Add(m);
        }

        foreach (var group in managed.Where(m => !applied.Contains(m)).GroupBy(m => m.Section, StringComparer.OrdinalIgnoreCase))
        {
            int insertAt = FindSectionEnd(lines, group.Key);
            var newLines = group.Select(m => $"{m.Key}={m.Value}").ToList();
            if (insertAt < 0)
            {
                if (lines.Count > 0 && lines[^1].Trim().Length > 0) lines.Add(string.Empty);
                if (group.Key.Length > 0) lines.Add($"[{group.Key}]");
                lines.AddRange(newLines);
            }
            else
            {
                lines.InsertRange(insertAt, newLines);
            }
        }

        var sb = new StringBuilder(string.Join(newline, lines));
        if (hadTrailingNewline || !existing.EndsWith('\n')) sb.Append(newline);
        return sb.ToString();
    }

    private static List<Managed> Parse(string text)
    {
        var list = new List<Managed>();
        string section = string.Empty;
        foreach (var raw in text.Replace("\r\n", "\n").Split('\n'))
        {
            string trimmed = raw.Trim();
            if (IsSectionHeader(trimmed)) { section = SectionName(trimmed); continue; }
            if (!TryKey(trimmed, out string key)) continue;
            int eq = trimmed.IndexOf('=');
            list.Add(new Managed(section, key, trimmed[(eq + 1)..].Trim()));
        }
        return list;
    }

    /// <summary>Index just after the last non-blank line of the section, or -1 if absent.</summary>
    private static int FindSectionEnd(List<string> lines, string sectionName)
    {
        // Keys before the first header belong to the unnamed section, which always "exists".
        bool inTarget = sectionName.Length == 0;
        bool found = inTarget;
        int lastContent = -1;
        for (int i = 0; i < lines.Count; i++)
        {
            string trimmed = lines[i].Trim();
            if (IsSectionHeader(trimmed))
            {
                if (inTarget) return lastContent + 1;            // target section just ended
                inTarget = string.Equals(SectionName(trimmed), sectionName, StringComparison.OrdinalIgnoreCase);
                if (inTarget) { found = true; lastContent = i; }
                continue;
            }
            if (inTarget && trimmed.Length > 0) lastContent = i;
        }
        return found ? lastContent + 1 : -1;
    }

    private static bool IsSectionHeader(string trimmed) =>
        trimmed.Length > 2 && trimmed[0] == '[' && trimmed[^1] == ']';

    private static string SectionName(string trimmed) => trimmed[1..^1].Trim();

    private static bool TryKey(string trimmed, out string key)
    {
        key = string.Empty;
        if (trimmed.Length == 0 || trimmed[0] == '#' || trimmed[0] == ';') return false;
        int eq = trimmed.IndexOf('=');
        if (eq <= 0) return false;
        key = trimmed[..eq].Trim();
        return key.Length > 0;
    }
}
