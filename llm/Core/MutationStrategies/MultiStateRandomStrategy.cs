using System;
using System.Collections.Generic;
using System.Linq;
using Peach.Core;
using Peach.Core.Dom;
using Peach.Pro.Core;
using Peach.Pro.Core.MutationStrategies;

namespace Peach.LLM.Core.MutationStrategies;

[MutationStrategy("MultiStateRandom")]
[Alias("MultiStateRandomStrategy")]
[Parameter("SwitchCount", typeof(int), "Iterations between dataset switch opportunities.", "200")]
[Parameter("MaxFieldsToMutate", typeof(int), "Maximum fields to mutate per output action.", "6")]
[Parameter("StateMutation", typeof(bool), "Enable state mutations.", "false")]
[Parameter("Weighting", typeof(int), "Controls mutation weight evaluation.", "10")]
public sealed class MultiStateRandomStrategy : RandomStrategy
{
    public MultiStateRandomStrategy(Dictionary<string, Variant> args) : base(args) { }

    public override void Initialize(RunContext context, Engine engine)
    {
        context.ActionStarting += SelectOutputMutations;
        base.Initialize(context, engine);
    }

    public override void Finalize(RunContext context, Engine engine)
    {
        context.ActionStarting -= SelectOutputMutations;
        base.Finalize(context, engine);
    }

    private void SelectOutputMutations(RunContext context, Peach.Core.Dom.Action action)
    {
        if (context.controlIteration || !action.outputData.Any())
            return;

        var scope = new MutationScope("Output");
        foreach (var output in action.outputData)
        {
            var elements = new List<DataElement>();
            RecursevlyGetElements(output.dataModel, elements);
            foreach (var element in elements)
            {
                if (element.Weight == ElementWeight.Off)
                    continue;

                var item = new MutableItem(output.instanceName, element.fullName, element.Weight);
                foreach (var type in dataMutators)
                {
                    if (!SupportedDataElement(type, element) || !ShouldIncludeMutator(type))
                        continue;
                    var mutator = GetMutatorInstance(type, element);
                    if (mutator.SelectionWeight > 0)
                        item.Mutators.Add(mutator);
                }
                if (item.Mutators.Count > 0)
                    scope.Add(item);
            }
        }

        scope.TransformWeight(_tuneWeights);
        mutations = scope.Count == 0
            ? System.Array.Empty<MutableItem>()
            : Random.WeightedSample(scope, GetMutationCount());
    }
}
