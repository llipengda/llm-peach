using System;
using System.Collections.Generic;
using Peach.Core.Dom;
using PeachArray = Peach.Core.Dom.Array;

namespace Peach.LLM.Core;

internal static class DslPath
{
    internal readonly record struct Segment(string Name, bool IsItem);

    private static readonly char[] InvalidCharacters = ['[', ']', '/', '\\'];

    internal static bool TryParse(string path, out Segment[] segments, bool rooted = true)
    {
        segments = null;
        if (string.IsNullOrEmpty(path))
            return false;

        var parts = path.Split('.');
        var parsed = new Segment[parts.Length];
        for (var i = 0; i < parts.Length; ++i)
        {
            var item = parts[i].EndsWith("[]", StringComparison.Ordinal);
            var name = item ? parts[i][..^2] : parts[i];
            if (name.Length == 0 || name.IndexOfAny(InvalidCharacters) >= 0 || (rooted && i == 0 && item))
                return false;
            parsed[i] = new Segment(name, item);
        }
        segments = parsed;
        return true;
    }

    internal static bool IsArrayItem(DataElement item, PeachArray array, string name)
    {
        if (!ReferenceEquals(item.parent, array) || ReferenceEquals(item, array.OriginalElement) ||
            item.Name is null || !item.Name.StartsWith(name + "_", StringComparison.Ordinal) ||
            item.Name.Length <= name.Length + 1)
            return false;
        for (var digit = name.Length + 1; digit < item.Name.Length; ++digit)
            if (item.Name[digit] is < '0' or > '9')
                return false;
        return true;
    }

    internal static DataElement Find(DataElement origin, string path)
    {
        ArgumentNullException.ThrowIfNull(origin);
        if (string.IsNullOrEmpty(path))
            throw new ArgumentException("A DSL path must not be empty.", nameof(path));

        var relative = path is "." or ".." || path.StartsWith("./", StringComparison.Ordinal) ||
            path.StartsWith("../", StringComparison.Ordinal);
        var remaining = path;
        var parents = 0;
        if (relative)
        {
            while (remaining.StartsWith("./", StringComparison.Ordinal) ||
                   remaining.StartsWith("../", StringComparison.Ordinal))
            {
                if (remaining.StartsWith("../", StringComparison.Ordinal))
                {
                    ++parents;
                    remaining = remaining[3..];
                }
                else
                    remaining = remaining[2..];
            }
            if (remaining == "..")
            {
                ++parents;
                remaining = "";
            }
            else if (remaining == ".")
                remaining = "";
        }

        Segment[] segments;
        if (relative && remaining.Length == 0)
            segments = [];
        else if (!TryParse(remaining, out segments, rooted: !relative))
            throw new ArgumentException(
                "Expected a rooted DSL path or a ./ or ../ relative path; array items use name[].", nameof(path));

        // Bind each [] to the origin's concrete item in that very array, not
        // to a numeric index reused across unrelated arrays or packet copies.
        var context = new Dictionary<PeachArray, DataElement>(ReferenceEqualityComparer.Instance);
        var root = origin;
        while (root.parent is not null)
        {
            if (root.parent is PeachArray array && IsArrayItem(root, array, array.Name))
                context.Add(array, root);
            root = root.parent;
        }
        DataElement found = null;
        if (relative)
        {
            var start = origin;
            for (var i = 0; i < parents; ++i)
            {
                start = start.parent;
                if (start is null)
                    return null;
            }
            Visit(start, 0);
        }
        else if (string.Equals(root.Name, segments[0].Name, StringComparison.Ordinal))
            Visit(root, 1);
        return found;

        void Visit(DataElement current, int index)
        {
            if (index == segments.Length)
            {
                if (found is not null)
                    throw new InvalidOperationException(
                        $"DSL path '{path}' is ambiguous from '{origin.fullName}'. " +
                        "Pass an element in the intended array item or use its concrete expanded path.");
                found = current;
                return;
            }

            var segment = segments[index];
            if (current is not DataElementContainer container ||
                !container.TryGetValue(segment.Name, out var child))
                return;
            if (!segment.IsItem)
            {
                Visit(child, index + 1);
                return;
            }
            if (child is not PeachArray items)
                return;
            if (context.TryGetValue(items, out var selected))
            {
                Visit(selected, index + 1);
                return;
            }
            foreach (DataElement item in items)
                if (IsArrayItem(item, items, segment.Name))
                    Visit(item, index + 1);
        }
    }
}
