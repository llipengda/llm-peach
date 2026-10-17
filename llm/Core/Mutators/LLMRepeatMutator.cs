using System;
using Peach.Core.Dom;
using PeachArray = Peach.Core.Dom.Array;

namespace Peach.LLM.Core.Mutators;

/// <summary>
/// Deep-clones existing Array entries, preserving values and assigning
/// unique names compatible with rooted DSL array-item selectors.
/// </summary>
public abstract class LLMRepeatMutator : LLMMutator
{
    protected LLMRepeatMutator(DataElement obj) : base(obj) { }

    /// <summary>
    /// Requires at least one real serialized item. Count overrides that
    /// emit virtual byte copies cannot be repeated as structured elements.
    /// Fixed-count arrays are supported; maxOccurs is not enforced here.
    /// Array inspection may materialize its initial occurs value.
    /// </summary>
    public static bool CanApply(DataElement obj)
    {
        if (!StructuralMutation.IsMutable(obj) ||
            obj is not PeachArray { OriginalElement: not null } array)
            return false;
        var count = array.GetCountOverride();
        return count > 0 && count <= array.Count;
    }

    protected sealed override void PerformMutation(DataElement obj)
    {
        if (!CanApply(obj))
            return;

        var array = (PeachArray)obj;
        var count = array.GetCountOverride();
        // Probabilities for 1..5 extra copies: 50%, 25%, 15%, 7%, 3%.
        var repeatCount = 1 + PickWeighted([50, 25, 15, 7, 3]);
        if (repeatCount > int.MaxValue - count)
            throw new ArgumentOutOfRangeException(nameof(repeatCount),
                "The number of added copies must be positive and fit the array count.");

        StructuralMutation.TrimArray(array, count);
        for (var i = 0; i < repeatCount; ++i)
        {
            // Select only from the original serialized entries, never
            // from hidden suffixes or the copies added by this mutation.
            var source = array[count == 1 ? 0 : Next(count)];
            array.Add(source.Clone(StructuralMutation.NewArrayItemName(array)));
        }
        StructuralMutation.SyncArrayCount(array);
    }

}
