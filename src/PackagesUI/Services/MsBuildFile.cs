using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using PackagesUI.Models;

namespace PackagesUI.Services;

/// <summary>A value read from an MSBuild file, with where it is written when it can be replaced in place.</summary>
internal sealed record ValueDecl(string Value, VersionLocation? Location);

/// <summary>A PackageReference, PackageVersion or GlobalPackageReference item.</summary>
internal sealed record ItemDecl(string Id, ValueDecl? Version, ValueDecl? VersionOverride, bool IsConditional);

/// <summary>
/// The parts of a project or props file that matter for packages: package items and plain properties,
/// each with the exact position of its value in the file's text.
/// </summary>
internal sealed partial class MsBuildFile
{
    private readonly string _text;
    private readonly List<int> _lineStarts = [0];

    private MsBuildFile(string path, string text)
    {
        Path = path;
        _text = text;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n')
            {
                _lineStarts.Add(i + 1);
            }
        }
    }

    public string Path { get; }

    public List<ItemDecl> PackageReferences { get; } = [];

    /// <summary>PackageReference Update items that carry a version.</summary>
    public List<ItemDecl> PackageReferenceUpdates { get; } = [];

    public List<ItemDecl> PackageVersions { get; } = [];

    public List<ItemDecl> GlobalPackageReferences { get; } = [];

    /// <summary>Properties set without a condition; the last one in the file wins, like MSBuild.</summary>
    public Dictionary<string, ValueDecl> Properties { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Properties that are set only under a condition: their value can't be known here.</summary>
    public HashSet<string> ConditionalProperties { get; } = new(StringComparer.OrdinalIgnoreCase);

    public static MsBuildFile Load(string path)
    {
        var text = ReadText(path);
        var file = new MsBuildFile(path, text);
        XDocument doc;
        try
        {
            doc = XDocument.Parse(text, LoadOptions.SetLineInfo | LoadOptions.PreserveWhitespace);
        }
        catch (XmlException ex)
        {
            throw new InvalidDataException($"{System.IO.Path.GetFileName(path)} is not valid XML: {ex.Message}", ex);
        }

        file.Read(doc);
        return file;
    }

    /// <summary>The file's text without the BOM, as the positions in this class count it.</summary>
    public static string ReadText(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var hasBom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
        return new UTF8Encoding(false).GetString(bytes, hasBom ? 3 : 0, bytes.Length - (hasBom ? 3 : 0));
    }

    private void Read(XDocument doc)
    {
        if (doc.Root is not { } root)
        {
            return;
        }

        foreach (var element in root.Descendants())
        {
            // Items and properties inside a target only exist while it runs.
            if (element.Ancestors().Any(a => a.Name.LocalName == "Target"))
            {
                continue;
            }

            var name = element.Name.LocalName;
            var parent = element.Parent?.Name.LocalName;
            if (parent == "PropertyGroup" && !element.HasElements)
            {
                var conditional = IsConditional(element);
                if (conditional)
                {
                    ConditionalProperties.Add(name);
                }
                else
                {
                    Properties[name] = ElementValue(element);
                }

                continue;
            }

            if (parent != "ItemGroup")
            {
                continue;
            }

            switch (name)
            {
                case "PackageReference":
                    if (Attr(element, "Include") is { } include)
                    {
                        foreach (var id in SplitIds(include))
                        {
                            PackageReferences.Add(ReadItem(element, id));
                        }
                    }
                    else if (Attr(element, "Update") is { } update)
                    {
                        foreach (var id in SplitIds(update))
                        {
                            var item = ReadItem(element, id);
                            if (item.Version is not null)
                            {
                                PackageReferenceUpdates.Add(item);
                            }
                        }
                    }

                    break;
                case "PackageVersion":
                    if (Attr(element, "Include") is { } pv)
                    {
                        foreach (var id in SplitIds(pv))
                        {
                            PackageVersions.Add(ReadItem(element, id));
                        }
                    }

                    break;
                case "GlobalPackageReference":
                    if (Attr(element, "Include") is { } gp)
                    {
                        foreach (var id in SplitIds(gp))
                        {
                            GlobalPackageReferences.Add(ReadItem(element, id));
                        }
                    }

                    break;
            }
        }
    }

    /// <summary>Reads ManagePackageVersionsCentrally, when this file sets it.</summary>
    public bool? ManagesVersionsCentrally =>
        Properties.TryGetValue("ManagePackageVersionsCentrally", out var value)
            ? string.Equals(value.Value.Trim(), "true", StringComparison.OrdinalIgnoreCase)
            : null;

    private ItemDecl ReadItem(XElement element, string id)
    {
        // A single id can carry the version's position; "A;B" items share one value, which is still fine to edit.
        return new ItemDecl(id, ValueOf(element, "Version"), ValueOf(element, "VersionOverride"), IsConditional(element));
    }

    private ValueDecl? ValueOf(XElement element, string name)
    {
        if (element.Attribute(name) is { } attribute)
        {
            return AttributeValue(attribute);
        }

        var child = element.Elements().LastOrDefault(e => e.Name.LocalName == name);
        return child is null ? null : ElementValue(child);
    }

    private static string? Attr(XElement element, string name) =>
        element.Attribute(name)?.Value is { } v && v.Trim().Length > 0 ? v.Trim() : null;

    private static IEnumerable<string> SplitIds(string value) =>
        value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(id => !id.Contains("$(", StringComparison.Ordinal) && !id.Contains('@', StringComparison.Ordinal));

    private static bool IsConditional(XElement element) =>
        element.AncestorsAndSelf().Any(e => e.Attribute("Condition") is not null
                                            || e.Name.LocalName is "When" or "Otherwise");

    private ValueDecl AttributeValue(XAttribute attribute)
    {
        var value = attribute.Value;
        var info = (IXmlLineInfo)attribute;
        if (!info.HasLineInfo())
        {
            return new ValueDecl(value, null);
        }

        // The position points at the attribute's name: the value starts after '=' and the quote.
        var i = OffsetOf(info);
        while (i < _text.Length && _text[i] != '=')
        {
            i++;
        }

        i++;
        while (i < _text.Length && char.IsWhiteSpace(_text[i]))
        {
            i++;
        }

        if (i >= _text.Length || _text[i] is not ('"' or '\''))
        {
            return new ValueDecl(value, null);
        }

        return MakeDecl(value, i + 1, info.LineNumber);
    }

    private ValueDecl ElementValue(XElement element)
    {
        var value = element.Value;
        if (element.Nodes().Count() != 1 || element.FirstNode is not XText text || text is XCData)
        {
            return new ValueDecl(value, null);
        }

        var info = (IXmlLineInfo)text;
        return info.HasLineInfo() ? MakeDecl(value, OffsetOf(info), info.LineNumber) : new ValueDecl(value, null);
    }

    /// <summary>Points at the trimmed value, but only when the file's characters are exactly the value (no entities).</summary>
    private ValueDecl MakeDecl(string value, int start, int line)
    {
        var trimmed = value.Trim();
        var lead = value.Length - value.TrimStart().Length;
        var offset = start + lead;
        var raw = trimmed.Length > 0 && offset + trimmed.Length <= _text.Length
            ? _text.Substring(offset, trimmed.Length)
            : null;
        return raw == trimmed && trimmed.Length > 0
            ? new ValueDecl(trimmed, new VersionLocation(Path, offset, trimmed, line))
            : new ValueDecl(trimmed, null);
    }

    private int OffsetOf(IXmlLineInfo info)
    {
        var line = Math.Clamp(info.LineNumber - 1, 0, _lineStarts.Count - 1);
        return _lineStarts[line] + info.LinePosition - 1;
    }

    /// <summary>The property name when the value is exactly $(Name).</summary>
    public static string? PropertyReference(string value)
    {
        var match = PropertyRegex().Match(value.Trim());
        return match.Success ? match.Groups[1].Value : null;
    }

    [GeneratedRegex(@"^\$\(\s*([A-Za-z_][A-Za-z0-9_.\-]*)\s*\)$")]
    private static partial Regex PropertyRegex();
}
