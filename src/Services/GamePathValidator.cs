using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace RobinHood.Services;

/// <summary>Result of checking one folder or file the user picked or dropped.</summary>
public sealed record GamePathCheck(bool IsValid, string InputPath, string GameDirectory, string? ExecutablePath, string? Error);

/// <summary>
/// Decides whether a picked or dropped path can be treated as a game. RobinHood never patches an
/// arbitrary folder just because it was selected: drive roots, Windows and Program Files roots, the
/// user profile root and non-executable files are refused before anything is scanned.
/// </summary>
public static class GamePathValidator
{
    public static GamePathCheck Check(string? path)
    {
        string input = path ?? string.Empty;
        if (string.IsNullOrWhiteSpace(input))
            return Fail(input, "No path was given.");

        string full;
        try { full = Path.GetFullPath(input.Trim().Trim('"')); }
        catch { return Fail(input, "The path is not valid."); }

        string? exe = null;
        string dir;
        if (Directory.Exists(full))
        {
            dir = full;
        }
        else if (File.Exists(full))
        {
            if (!full.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                return Fail(input, $"{Path.GetFileName(full)} is not a game folder or .exe file.");
            exe = full;
            dir = Path.GetDirectoryName(full) ?? full;
        }
        else
        {
            return Fail(input, "The folder or file does not exist.");
        }

        string trimmed = dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (Path.GetPathRoot(dir)?.TrimEnd(Path.DirectorySeparatorChar).Equals(trimmed, StringComparison.OrdinalIgnoreCase) == true)
            return Fail(input, "A whole drive cannot be used as a game folder.");

        foreach (var protectedDir in ProtectedDirectories())
        {
            if (trimmed.Equals(protectedDir, StringComparison.OrdinalIgnoreCase) ||
                (IsSystemTree(protectedDir) && trimmed.StartsWith(protectedDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
                return Fail(input, $"{trimmed} is a system folder, not a game folder.");
        }

        return new GamePathCheck(true, input, dir, exe, null);
    }

    /// <summary>Checks several dropped items and removes duplicates that point at the same game folder.</summary>
    public static (List<GamePathCheck> Valid, List<GamePathCheck> Invalid) CheckMany(IEnumerable<string>? paths)
    {
        var valid = new List<GamePathCheck>();
        var invalid = new List<GamePathCheck>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in paths ?? Enumerable.Empty<string>())
        {
            var r = Check(p);
            if (!r.IsValid) { invalid.Add(r); continue; }
            if (seen.Add(r.GameDirectory.TrimEnd(Path.DirectorySeparatorChar))) valid.Add(r);
        }
        return (valid, invalid);
    }

    private static GamePathCheck Fail(string input, string error) => new(false, input, string.Empty, null, error);

    private static readonly string WindowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);

    private static bool IsSystemTree(string dir) => dir.Equals(WindowsDir, StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<string> ProtectedDirectories()
    {
        foreach (var f in new[]
        {
            Environment.SpecialFolder.Windows,
            Environment.SpecialFolder.ProgramFiles,
            Environment.SpecialFolder.ProgramFilesX86,
            Environment.SpecialFolder.UserProfile,
            Environment.SpecialFolder.Desktop,
            Environment.SpecialFolder.MyDocuments
        })
        {
            string d = Environment.GetFolderPath(f);
            if (!string.IsNullOrEmpty(d)) yield return d.TrimEnd(Path.DirectorySeparatorChar);
        }
    }
}
