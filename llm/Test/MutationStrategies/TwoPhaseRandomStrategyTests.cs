using System;
using System.Collections.Generic;
using NUnit.Framework;
using Peach.Core;
using Peach.Core.Dom;
using Peach.Core.IO;
using Peach.LLM.Core;
using Peach.LLM.Core.Dom.Actions;
using Peach.LLM.Core.Fixups;
using Peach.LLM.Core.MutationStrategies;
using Peach.LLM.Core.Mutators;
using Peach.LLM.Test.Dom;

namespace Peach.LLM.Test.MutationStrategies
{
    [TestFixture]
    public class TwoPhaseRandomStrategyTests
    {
        private class Strategy : TwoPhaseRandomStrategy
        {
            public Strategy(Dictionary<string, Variant> args = null) : base(args ?? new Dictionary<string, Variant>()) { }
            public bool Includes(Type type) { return ShouldIncludeMutator(type); }
            public bool IsLlm(Type type) { return IsLLMMutator(type); }
            public int NextMutationCount() { return GetRandomMutationCountPerElement(); }
            public void Mutate(OutputPackets action) { MutateDataModel(action); }

            public void Select(OutputPackets action, DataElement element, params Mutator[] mutators)
            {
                foreach (var mutator in mutators)
                    mutator.context = this;
                var item = new MutableItem(action.data.instanceName, element.fullName, mutators);
                mutations = new[] { item };
                mutationScopeGlobal.Add(item);
            }
        }

        private class LlmIncrement : LLMMutator
        {
            public LlmIncrement(DataElement element) : base(element) { }
            protected override void PerformMutation(DataElement element)
            {
                element.MutatedValue = new Variant(element.Get<int>() + 10);
            }
        }

        private class Increment : Mutator
        {
            public Increment(DataElement element) : base(element) { }
            public override int count => 1;
            public override uint mutation { get; set; }
            public override void sequentialMutation(DataElement element) { randomMutation(element); }
            public override void randomMutation(DataElement element)
            {
                element.MutatedValue = new Variant(element.Get<int>() + 1);
            }
        }

        private class FailingLlm : LLMMutator
        {
            public FailingLlm(DataElement element) : base(element) { }
            protected override void PerformMutation(DataElement element) { throw new InvalidOperationException("test failure"); }
        }

        private class InvalidLengthLlm : LLMMutator
        {
            public InvalidLengthLlm(DataElement element) : base(element) { }
            protected override void PerformMutation(DataElement element)
            {
                // Without TypeTransform, Number must validate this encoded value.
                element.MutatedValue = new Variant(new BitStream(new byte[0]));
            }
        }

        private class TrackingFixup : LLMFixup
        {
            public TrackingFixup(DataElement element) : base(element, new Dictionary<string, Variant>()) { }
            protected override Variant fixupImpl() { return parent.DefaultValue; }
        }

        private Strategy strategy;
        private RunContext context;
        private Engine engine;
        private OutputPacketsTests.RecordingPublisher publisher;

        [SetUp]
        public void SetUp()
        {
            context = new RunContext
            {
                config = new RunConfiguration { randomSeed = 123 },
                test = new Peach.Core.Dom.Test { stateModel = new StateModel() }
            };
            engine = new Engine(null);
            publisher = new OutputPacketsTests.RecordingPublisher { Name = "packets" };
            context.test.publishers.Add(publisher);
            strategy = new Strategy();
        }

        private void Initialize()
        {
            strategy.Initialize(context, engine);
            strategy.Iteration = 1;
        }

        [TearDown]
        public void TearDown()
        {
            if (strategy.Context != null)
                strategy.Finalize(context, engine);
            publisher.close();
            publisher.stop();
        }

        [Test]
        public void ParsesAdditionalOptionsAndRetainsRandomStrategyDefaults()
        {
            Assert.That(strategy.MultipleMutationsPerElement, Is.EqualTo(1));
            Assert.That(strategy.TwoPhaseMutation, Is.False);
            Assert.That(strategy.MaxFieldsToMutate, Is.EqualTo(6));
            var configured = new Strategy(new Dictionary<string, Variant>
            {
                { "MultipleMutationsPerElement", new Variant("4") },
                { "TwoPhaseMutation", new Variant("true") },
                { "MaxFieldsToMutate", new Variant("2") }
            });
            Assert.That(configured.MultipleMutationsPerElement, Is.EqualTo(4));
            Assert.That(configured.TwoPhaseMutation, Is.True);
            Assert.That(configured.MaxFieldsToMutate, Is.EqualTo(2));
        }

        [TestCase(null, true, true)]
        [TestCase("None", true, true)]
        [TestCase("LLMOnly", true, false)]
        [TestCase("NonLLMOnly", false, true)]
        public void FiltersMutatorsByPhase(string phase, bool llm, bool other)
        {
            strategy.MutationPhase = phase;
            Assert.That(strategy.Includes(typeof(LlmIncrement)), Is.EqualTo(llm));
            Assert.That(strategy.Includes(typeof(Increment)), Is.EqualTo(other));
            Assert.That(strategy.IsLlm(typeof(LlmIncrement)), Is.True);
            Assert.That(strategy.IsLlm(typeof(Increment)), Is.False);
            Assert.That(strategy.IsLlm(null), Is.False);
        }

        [TestCase(0)]
        [TestCase(1)]
        public void SingleMutationLimitNeedsNoRandomDraw(int limit)
        {
            strategy.MultipleMutationsPerElement = limit;
            Assert.That(strategy.NextMutationCount(), Is.EqualTo(1));
        }

        [Test]
        public void MultipleMutationCountsStayInRangeAndFavorOne()
        {
            Initialize();
            strategy.MultipleMutationsPerElement = 4;
            var counts = new int[5];
            for (var i = 0; i < 10000; ++i)
            {
                var count = strategy.NextMutationCount();
                Assert.That(count, Is.InRange(1, 4));
                ++counts[count];
            }
            Assert.That(counts[1], Is.GreaterThan(counts[2]));
            Assert.That(counts[2], Is.GreaterThan(counts[3]));
            Assert.That(counts[3], Is.GreaterThan(counts[4]));
        }

        private static OutputPackets CreateAction(out Number target)
        {
            var model = TestSupport.ParseModel("<Block name='packets'><Number name='value' size='8' value='1'/></Block>" +
                "<Number name='checksum' size='8' value='0'/>");
            target = (Number)((Block)model[0])[0];
            var action = new OutputPackets { Name = "Output", parent = new State { Name = "Initial" } };
            action.data = new ActionData { action = action, dataModel = model };
            return action;
        }

        [Test]
        public void TwoPhaseMutationRunsLlmBeforeOtherMutatorAndSendsFirstPhasePackets()
        {
            strategy.TwoPhaseMutation = true;
            strategy.MaxFieldsToMutate = 1;
            Initialize();
            var action = CreateAction(out var target);
            var fixup = new TrackingFixup(action.data.dataModel[1]);
            action.data.dataModel[1].fixup = fixup;
            Assert.That(fixup.ShouldFixup, Is.True);
            var seen = new List<Type>();
            var fixupEnabled = new List<bool>();
            var succeeded = new List<bool>();
            context.DataMutating += (_, data, element, mutator) =>
            {
                seen.Add(mutator.GetType());
                fixupEnabled.Add(fixup.ShouldFixup);
            };
            context.DataMutationFinished += (_, data, element, mutator, success) => succeeded.Add(success);
            strategy.Select(action, target, new Increment(target), new LlmIncrement(target));
            strategy.Mutate(action);
            Assert.That(seen, Is.EqualTo(new[] { typeof(LlmIncrement), typeof(Increment) }));
            Assert.That(succeeded, Is.EqualTo(new[] { true, true }));
            Assert.That(fixupEnabled, Is.EqualTo(new[] { true, false }));
            Assert.That(target.Get<int>(), Is.EqualTo(12));
            Assert.That(publisher.Packets, Has.Count.EqualTo(1));
            Assert.That(publisher.Packets[0], Is.EqualTo(new byte[] { 11 }));
            Assert.That(context.stateStore["packetCount"], Is.EqualTo(1));
            Assert.That(context.stateStore["packetSequenceCount"], Is.EqualTo(1));
            Assert.That(publisher.Closes, Is.EqualTo(1));
            Assert.That(TwoPhaseRandomStrategy.GetCurrentPhaseName(), Is.Null);
        }

        [Test]
        public void FailedLlmMutationReportsFailureAndContinuesToOtherPhase()
        {
            strategy.TwoPhaseMutation = true;
            Initialize();
            var action = CreateAction(out var target);
            var succeeded = new List<bool>();
            context.DataMutationFinished += (_, data, element, mutator, success) => succeeded.Add(success);
            strategy.Select(action, target, new FailingLlm(target), new Increment(target));
            Assert.DoesNotThrow(() => strategy.Mutate(action));
            Assert.That(succeeded, Is.EqualTo(new[] { false, true }));
            Assert.That(target.Get<int>(), Is.EqualTo(2));
            Assert.That(publisher.Packets, Is.Empty);
            Assert.That(TwoPhaseRandomStrategy.GetCurrentPhaseName(), Is.Null);
        }

        [TestCase(true, false)]
        [TestCase(false, false)]
        [TestCase(true, true)]
        [TestCase(false, true)]
        public void InvalidNumberLengthInWatcherSkipsIterationAndAllowsNextIteration(bool llmPhase, bool afterMutation)
        {
            strategy.TwoPhaseMutation = true;
            Initialize();
            var action = CreateAction(out var target);
            strategy.Select(action, target, new LlmIncrement(target), new Increment(target));
            PeachException original = null;
            var failed = false;
            System.Action<Mutator> readValue = mutator =>
            {
                if (failed || (mutator is LLMMutator) != llmPhase)
                    return;
                failed = true;
                // Trigger the real Number.SanitizeStream exception while a watcher reads a value.
                var number = new Number("byte_length") { length = 16 };
                try { number.DefaultValue = new Variant(new BitStream(new byte[] { 1 })); }
                catch (PeachException ex) { original = ex; throw; }
            };
            if (afterMutation)
                context.DataMutationFinished += (_, data, element, mutator, success) => readValue(mutator);
            else
                context.DataMutating += (_, data, element, mutator) => readValue(mutator);

            var error = Assert.Throws<SoftException>(() => strategy.Mutate(action));
            Assert.That(original, Is.Not.Null);
            Assert.That(error.InnerException, Is.SameAs(original));
            Assert.That(TwoPhaseRandomStrategy.GetCurrentPhaseName(), Is.Null);
            if (llmPhase)
                Assert.That(publisher.Packets, Is.Empty);

            strategy.Iteration = 2;
            var previousValue = target.Get<int>();
            Assert.DoesNotThrow(() => strategy.Mutate(action));
            Assert.That(target.Get<int>(), Is.EqualTo(previousValue + 11));
        }

        [Test]
        public void InvalidNumberLengthDuringFirstPhaseSerializationSkipsSecondPhase()
        {
            strategy.TwoPhaseMutation = true;
            Initialize();
            var action = CreateAction(out var target);
            var seen = new List<Type>();
            context.DataMutating += (_, data, element, mutator) => seen.Add(mutator.GetType());
            strategy.Select(action, target, new InvalidLengthLlm(target), new Increment(target));

            var error = Assert.Throws<SoftException>(() => strategy.Mutate(action));
            Assert.That(error.InnerException, Is.TypeOf<PeachException>());
            Assert.That(error.InnerException.Message, Does.Contain("incorrect length"));
            Assert.That(seen, Is.EqualTo(new[] { typeof(InvalidLengthLlm) }));
            Assert.That(publisher.Packets, Is.Empty);
            Assert.That(TwoPhaseRandomStrategy.GetCurrentPhaseName(), Is.Null);
        }

        [Test]
        public void UnrelatedWatcherErrorsAreNotConvertedToSkippedIterations()
        {
            strategy.TwoPhaseMutation = true;
            Initialize();
            var action = CreateAction(out var target);
            strategy.Select(action, target, new LlmIncrement(target));
            var original = new PeachException("unrelated error");
            context.DataMutating += (_, data, element, mutator) => { throw original; };

            Assert.That(Assert.Throws<PeachException>(() => strategy.Mutate(action)), Is.SameAs(original));
        }

        [Test]
        public void OrdinaryMutationUsesBaseStrategy()
        {
            Initialize();
            var action = CreateAction(out var target);
            strategy.Select(action, target, new Increment(target));
            strategy.Mutate(action);
            Assert.That(target.Get<int>(), Is.EqualTo(2));
            Assert.That(publisher.Packets, Is.Empty);
        }
    }
}
