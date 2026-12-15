using System.Text;
using PackagesUI.Models;

namespace PackagesUI.Services;

/// <summary>A file changed after the scan: the version isn't where the scan saw it.</summary>
public sealed class FileChangedOnDiskException(string path)
    : Exception($"{Path.GetFileName(path)} changed after the scan. Scan again and retry.")
{
    public string FilePath { get; } = path;
}

/// <summary>One version to write.</summary>
public sealed record VersionEdit(VersionLocation Location, string NewValue);

/// <summary>
/// Writes new versions by replacing only the characters of each old version, so the rest of the file
/// (formatting, comments, encoding, BOM, line endings) stays byte for byte as it was.
/// </summary>
public static class VersionEditor
{
    /// <summary>Applies the edits, file by file. Returns the files that were changed.</summary>
    /// <exception cref="FileChangedOnDiskException">A file no longer has the old value where the scan saw it; nothing in that file is written.</exception>
    public static IReadOnlyList<string> Apply(IEnumerable<VersionEdit> edits)
    {
        ArgumentNullException.ThrowIfNull(edits);

        // Check every file before writing any, so a stale scan changes nothing.
        var plans = new List<(string Path, bool Bom, string Text)>();
        foreach (var group in edits.GroupBy(e => e.Location.FilePath, StringComparer.Ordinal))
        {
            var path = group.Key;
            var bytes = File.ReadAllBytes(path);
            var hasBom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
            var text = new UTF8Encoding(false).GetString(bytes, hasBom ? 3 : 0, bytes.Length - (hasBom ? 3 : 0));
            var builder = new StringBuilder(text);
            var seen = new HashSet<int>();
            foreach (var edit in group.OrderByDescending(e => e.Location.Offset))
            {
                var l = edit.Location;
                if (!seen.Add(l.Offset))
                {
                    continue;
                }

                if (l.Offset + l.Value.Length > text.Length
                    || !string.Equals(text.Substring(l.Offset, l.Value.Length), l.Value, StringComparison.Ordinal))
                {
                    throw new FileChangedOnDiskException(path);
                }

                if (edit.NewValue.Length == 0 || edit.NewValue.Any(c => c is '<' or '>' or '&' or '"' or '\'' || char.IsWhiteSpace(c)))
                {
                    throw new ArgumentException($"'{edit.NewValue}' is not a version that can be written.", nameof(edits));
                }

                builder.Remove(l.Offset, l.Value.Length).Insert(l.Offset, edit.NewValue);
            }

            plans.Add((path, hasBom, builder.ToString()));
        }

        foreach (var (path, bom, text) in plans)
        {
            var body = new UTF8Encoding(false).GetBytes(text);
            var temp = path + ".packagesui.tmp";
            File.WriteAllBytes(temp, bom ? [.. Encoding.UTF8.Preamble, .. body] : body);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(temp, File.GetUnixFileMode(path));
            }

            File.Move(temp, path, overwrite: true);
        }

        return plans.Select(p => p.Path).ToList();
    }
}
