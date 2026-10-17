using System;
using System.Globalization;
using Peach.Core.Dom;
using Peach.Core.IO;
using PeachArray = Peach.Core.Dom.Array;

namespace Peach.LLM.Core.Mutators;

internal static class StructuralMutation
{
    internal static bool IsMutable(DataElement obj) =>
        obj is { isMutable: true, isToken: false };

    internal static DataElement EmptyBranch(Choice choice, string name)
    {
        if (choice is null || string.IsNullOrEmpty(name))
            return null;

        foreach (var branch in choice.choiceElements)
        {
            // The DSL emits an ordinary empty Block, not an empty Array
            // whose prototype or lazy expansion could still produce bytes.
            if (branch.Name == name && branch.GetType() == typeof(Block) &&
                branch is Block { Count: 0 })
                return branch;
        }
        return null;
    }

    internal static DataElement CurrentBranch(Choice choice) =>
        choice.SelectedElement ??
        (choice.choiceElements.Count == 0 ? null : choice.choiceElements[0]);

    internal static void TrimArray(PeachArray array, int count)
    {
        // ExpandTo also marks an empty array expanded, so its initial
        // occurs value cannot resurrect removed children on serialization.
        array.ExpandTo(0);
        while (array.Count > count)
            array.RemoveAt(array.Count - 1);
    }

    // A previous count mutation can hide physical children or emit virtual
    // copies. Structural mutations leave only real children, so the expansion
    // stream is never used.
    internal static void SyncArrayCount(PeachArray array) =>
        array.SetCountOverride(array.Count, new BitStream(), 0);

    internal static string NewArrayItemName(PeachArray array)
    {
        for (var index = 0; ; ++index)
        {
            var name = $"{array.Name}_{index.ToString(CultureInfo.InvariantCulture)}";
            if (!array.TryGetValue(name, out _))
                return name;
            if (index == int.MaxValue)
                throw new InvalidOperationException("No free array item name is available.");
        }
    }

    internal static string ValidateEmptyBranchName(string emptyBranchName)
    {
        if (string.IsNullOrEmpty(emptyBranchName))
            throw new ArgumentException("The empty branch name must not be empty.", nameof(emptyBranchName));
        return emptyBranchName;
    }
}
