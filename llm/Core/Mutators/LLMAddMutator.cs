using System.Collections.Generic;
using Peach.Core.Dom;
using Optional = Peach.LLM.Core.Dom.Optional;
using PeachArray = Peach.Core.Dom.Array;

namespace Peach.LLM.Core.Mutators;

/// <summary>
/// Activates absent content in a conditional Optional, an optional Choice,
/// or a zero-count Array. Protocol subclasses provide the rooted selector.
/// </summary>
public abstract class LLMAddMutator : LLMMutator
{
    private readonly string emptyBranchName;

    protected LLMAddMutator(DataElement obj, string emptyBranchName = "empty")
        : base(obj) =>
        this.emptyBranchName = StructuralMutation.ValidateEmptyBranchName(emptyBranchName);

    /// <summary>
    /// Tests the wrapper's mutability, representation, and presence state.
    /// Array inspection may materialize its initial occurs value.
    /// </summary>
    public static bool CanApply(DataElement obj, string emptyBranchName = "empty") =>
        StructuralMutation.IsMutable(obj) && (obj switch
        {
            Optional optional => !optional.Exists,
            Choice choice => CanAddChoice(choice, emptyBranchName),
            PeachArray { minOccurs: 0, OriginalElement: not null } array =>
                array.GetCountOverride() == 0,
            _ => false,
        });

    private static bool CanAddChoice(Choice choice, string emptyBranchName)
    {
        var empty = StructuralMutation.EmptyBranch(choice, emptyBranchName);
        var current = StructuralMutation.CurrentBranch(choice);
        return empty is not null && choice.choiceElements.Count > 1 &&
            current is not null && current.Name == empty.Name;
    }

    protected sealed override void PerformMutation(DataElement obj)
    {
        if (!CanApply(obj, emptyBranchName))
            return;

        switch (obj)
        {
            case Optional optional:
                InitializeAddedContent(optional);
                UpdatePresenceSource(optional, true);
                // Invalidation after cracking can force Exists=true. Set the
                // intended state last, after hooks and cache invalidation.
                optional.Invalidate();
                optional.Exists = true;
                return;

            case Choice choice:
            {
                List<DataElement> branches = [];
                foreach (var branch in choice.choiceElements)
                    if (branch.Name != emptyBranchName)
                        branches.Add(branch);
                choice.SelectElement(branches[branches.Count == 1 ? 0 : Next(branches.Count)]);
                InitializeAddedContent(choice.SelectedElement);
                return;
            }

            case PeachArray array:
            {
                StructuralMutation.TrimArray(array, 0);
                var content = array.OriginalElement.Clone(StructuralMutation.NewArrayItemName(array));
                array.Add(content);
                InitializeAddedContent(content);
                StructuralMutation.SyncArrayCount(array);
                return;
            }
        }
    }

    /// <summary>
    /// Initializes the runtime Choice branch, Array item, or Optional
    /// wrapper after it is attached to the runtime model.
    /// </summary>
    protected abstract void InitializeAddedContent(DataElement content);

    /// <summary>
    /// Synchronizes the controlling field with the new presence
    /// state. The base class does not invert protocol-specific expressions.
    /// Generated conditional Optional classes require a partial override.
    /// Choice and Array operations do not call this hook.
    /// </summary>
    protected virtual void UpdatePresenceSource(Optional optional, bool exists) { }
}
