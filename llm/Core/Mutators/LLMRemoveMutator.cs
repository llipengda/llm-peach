using Peach.Core.Dom;
using Optional = Peach.LLM.Core.Dom.Optional;
using PeachArray = Peach.Core.Dom.Array;

namespace Peach.LLM.Core.Mutators;

/// <summary>
/// Deactivates optional content without deleting its wrapper or prototype.
/// Protocol subclasses provide the rooted selector.
/// </summary>
public abstract class LLMRemoveMutator : LLMMutator
{
    private readonly string emptyBranchName;

    protected LLMRemoveMutator(DataElement obj, string emptyBranchName = "empty")
        : base(obj) =>
        this.emptyBranchName = StructuralMutation.ValidateEmptyBranchName(emptyBranchName);

    /// <summary>
    /// Tests the wrapper's mutability, representation, and presence state.
    /// Array inspection may materialize its initial occurs value.
    /// </summary>
    public static bool CanApply(DataElement obj, string emptyBranchName = "empty") =>
        StructuralMutation.IsMutable(obj) && (obj switch
        {
            Optional optional => optional.Exists,
            Choice choice => CanRemoveChoice(choice, emptyBranchName),
            PeachArray { minOccurs: 0, OriginalElement: not null } array =>
                array.GetCountOverride() > 0,
            _ => false,
        });

    private static bool CanRemoveChoice(Choice choice, string emptyBranchName)
    {
        var empty = StructuralMutation.EmptyBranch(choice, emptyBranchName);
        var current = StructuralMutation.CurrentBranch(choice);
        return empty is not null && current is not null && current.Name != empty.Name;
    }

    protected sealed override void PerformMutation(DataElement obj)
    {
        if (!CanApply(obj, emptyBranchName))
            return;

        switch (obj)
        {
            case Optional optional:
                UpdatePresenceSource(optional, false);
                optional.Invalidate();
                optional.Exists = false;
                return;

            case Choice choice:
                choice.SelectElement(StructuralMutation.EmptyBranch(choice, emptyBranchName));
                return;

            case PeachArray array:
                StructuralMutation.TrimArray(array, 0);
                StructuralMutation.SyncArrayCount(array);
                return;
        }
    }

    /// <summary>
    /// Synchronizes the controlling field with the new presence
    /// state. The base class does not invert protocol-specific expressions.
    /// Generated conditional Optional classes require a partial override.
    /// Choice and Array operations do not call this hook.
    /// </summary>
    protected virtual void UpdatePresenceSource(Optional optional, bool exists) { }
}
