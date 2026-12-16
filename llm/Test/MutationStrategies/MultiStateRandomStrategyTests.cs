using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Peach.Core;
using Peach.Core.Dom;
using Action = Peach.Core.Dom.Action;

namespace Peach.LLM.Test.MutationStrategies
{
    [TestFixture]
    public class MultiStateRandomTests : Watcher
    {
        readonly List<string> allStrategies = new List<string>();
        readonly List<Tuple<string, bool, byte[]>> outputs = new List<Tuple<string, bool, byte[]>>();
        readonly List<int> mutationCounts = new List<int>();
        int actionMutationCount;

        protected override void DataMutating(RunContext context, ActionData data, DataElement element, Mutator mutator)
        {
            allStrategies.Add(mutator.Name + " | " + element.fullName);
            ++actionMutationCount;
        }

        protected override void ActionFinished(RunContext context, Action action)
        {
            foreach (var data in action.outputData)
                outputs.Add(Tuple.Create(action.parent.Name, context.controlIteration, TestSupport.ReadBytes(data.dataModel.Value)));
            if (action.outputData.Any())
                mutationCounts.Add(actionMutationCount);
            actionMutationCount = 0;
        }

        void Run(string xml)
        {
            allStrategies.Clear();
            outputs.Clear();
            mutationCounts.Clear();
            actionMutationCount = 0;
            var config = new RunConfiguration
            {
                range = true,
                rangeStart = 1,
                rangeStop = 20,
                randomSeed = 12345
            };
            new Engine(this).startFuzzing(TestSupport.ParsePit(xml), config);
        }

        static string BranchingPit(string first, bool firstMutable, string strategy = "MultiStateRandom")
        {
            var second = first == "state-a" ? "state-b" : "state-a";
            return @"
<Peach>
  <DataModel name='" + first + @"'>
    <Blob name='payload' length='6' valueType='hex' value='000000000000' mutable='" + firstMutable.ToString().ToLowerInvariant() + @"'/>
    <Number name='fixed' size='8' value='90' mutable='false'/>
  </DataModel>
  <DataModel name='" + second + @"'>
    <Blob name='payload' length='6' valueType='hex' value='000000000000'/>
    <Number name='fixed' size='8' value='90' mutable='false'/>
  </DataModel>
  <StateModel name='StateModel' initialState='Initial'>
    <State name='Initial'>
      <Action type='changeState' ref='" + first + @"' when='context.controlIteration or context.currentIteration % 2 == 0'/>
      <Action type='changeState' ref='" + second + @"'/>
    </State>
    <State name='" + first + @"'><Action type='output'><DataModel ref='" + first + @"'/></Action></State>
    <State name='" + second + @"'><Action type='output'><DataModel ref='" + second + @"'/></Action></State>
  </StateModel>
  <Test name='Default'>
    <StateModel ref='StateModel'/>
    <Strategy class='" + strategy + @"'>
      <Param name='MaxFieldsToMutate' value='1'/>
      <Param name='SwitchCount' value='200'/>
      <Param name='Weighting' value='10'/>
    </Strategy>
    <Mutators mode='include'><Mutator class='BlobBitFlipperMutator'/></Mutators>
    <Publisher class='Null'/>
  </Test>
</Peach>";
        }

        [TestCase("state-a", true)]
        [TestCase("state-b", true)]
        [TestCase("state-a", false)]
        [TestCase("state-b", false)]
        public void MutatesBranchesAbsentFromRecording(string first, bool firstMutable)
        {
            var xml = BranchingPit(first, firstMutable);
            Run(xml);
            Assert.AreEqual(21, outputs.Count);
            Assert.IsTrue(outputs[0].Item2);
            CollectionAssert.AreEqual(new byte[] { 0, 0, 0, 0, 0, 0, 90 }, outputs[0].Item3);
            Assert.AreEqual(firstMutable ? 20 : 10, allStrategies.Count);
            foreach (var state in new[] { "state-a", "state-b" })
            {
                var frames = outputs.Where(o => !o.Item2 && o.Item1 == state).ToArray();
                Assert.AreEqual(10, frames.Length);
                if (state != first || firstMutable)
                {
                    Assert.IsTrue(allStrategies.Any(s => s.Contains(state + ".payload")), state);
                    Assert.IsTrue(frames.Any(o => o.Item3.Take(6).Any(b => b != 0)), state);
                }
                else
                    Assert.IsTrue(frames.All(o => o.Item3.Take(6).All(b => b == 0)));
            }
            foreach (var output in outputs)
            {
                Assert.AreEqual(7, output.Item3.Length);
                Assert.AreEqual(90, output.Item3[6]);
            }

            var expectedFrames = outputs.Select(o => o.Item3).ToArray();
            var expectedMutations = allStrategies.ToArray();
            Run(xml);
            CollectionAssert.AreEqual(expectedMutations, allStrategies);
            for (int i = 0; i < expectedFrames.Length; ++i)
                CollectionAssert.AreEqual(expectedFrames[i], outputs[i].Item3);
        }

        [Test]
        public void LimitsFieldsIndependentlyForEachOutputAction()
        {
            Run(@"
<Peach>
  <DataModel name='Model'>
    <Blob name='one' length='4' valueType='hex' value='00000000'/>
    <Blob name='two' length='4' valueType='hex' value='00000000'/>
    <Blob name='three' length='4' valueType='hex' value='00000000'/>
  </DataModel>
  <StateModel name='StateModel' initialState='Initial'>
    <State name='Initial'>
      <Action type='output'><DataModel ref='Model'/></Action>
      <Action type='output'><DataModel ref='Model'/></Action>
    </State>
  </StateModel>
  <Test name='Default'>
    <StateModel ref='StateModel'/>
    <Strategy class='MultiStateRandom'><Param name='MaxFieldsToMutate' value='1'/></Strategy>
    <Mutators mode='include'><Mutator class='BlobBitFlipperMutator'/></Mutators>
    <Publisher class='Null'/>
  </Test>
</Peach>");
            Assert.AreEqual(42, outputs.Count);
            CollectionAssert.AreEqual(new[] { 0, 0 }, mutationCounts.Take(2).ToArray());
            Assert.IsTrue(mutationCounts.Skip(2).All(count => count == 1));
            Assert.AreEqual(40, allStrategies.Count);
        }

        [Test]
        public void StockRandomRetainsItsRecordingBehavior()
        {
            Run(BranchingPit("state-a", true, "Random"));
            Assert.AreEqual(10, allStrategies.Count);
            Assert.IsTrue(allStrategies.All(s => s.Contains("state-a.payload")));
            Assert.IsTrue(outputs.Where(o => o.Item1 == "state-b").All(o => o.Item3.Take(6).All(b => b == 0)));
        }
    }
}
