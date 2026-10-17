using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using NUnit.Framework;
using Peach.Core;
using Peach.Core.Dom;
using Peach.LLM.Core.Mutators;

namespace Peach.LLM.Test.Mutators
{
    [TestFixture]
    public class LLMMutatorTests
    {
        [CMutator("mutate_packet")]
        internal class RecordingMutator : LLMMutator
        {
            public DataElement LastElement;
            public RecordingMutator(DataElement element) : base(element) { }
            protected override void PerformMutation(DataElement element) { LastElement = element; }
        }

        private class UnimplementedMutator : LLMMutator
        {
            public UnimplementedMutator(DataElement element) : base(element) { }
        }

        private class SeededStrategy : MutationStrategy
        {
            public SeededStrategy(uint seed) : base(new Dictionary<string, Variant>())
            {
                Initialize(new RunContext { config = new RunConfiguration { randomSeed = seed } }, null);
                SeedRandom();
            }
            public override bool UsesRandomSeed => true;
            public override bool IsDeterministic => true;
            public override uint Count => 1;
            public override uint Iteration { get; set; }
        }

        private static RecordingMutator Create(uint seed = 123)
        {
            return new RecordingMutator(new Number("value")) { context = new SeededStrategy(seed) };
        }

        [Test]
        public void RandomMutationDelegatesToSubclass()
        {
            var mutator = Create();
            var target = new Number("target");
            mutator.randomMutation(target);
            Assert.That(mutator.LastElement, Is.SameAs(target));
            Assert.That(mutator.count, Is.EqualTo(1));
            Assert.That(mutator.mutation, Is.EqualTo(1));
        }

        [Test]
        public void UnimplementedMutationModesFailExplicitly()
        {
            var target = new Number("value");
            Assert.Throws<NotImplementedException>(() => Create().sequentialMutation(target));
            Assert.Throws<NotImplementedException>(() => new UnimplementedMutator(target).randomMutation(target));
        }

        [Test]
        public void RandomHelpersUseStrategyGenerator()
        {
            var expected = new Peach.Core.Random(123);
            var mutator = Create();
            Assert.That(mutator.Next(1000), Is.EqualTo(expected.Next(1000)));
            var bytes = new byte[64];
            var expectedBytes = Enumerable.Range(0, bytes.Length).Select(_ => (byte)expected.Next(256)).ToArray();
            mutator.NextBytes(bytes);
            Assert.That(bytes, Is.EqualTo(expectedBytes));
            Assert.DoesNotThrow(() => mutator.NextBytes(new byte[0]));
        }

        [TestCase(new int[0])]
        [TestCase(new int[] { 0, 0, 0 })]
        public void EmptyOrZeroWeightsChooseFirstIndex(int[] weights)
        {
            Assert.That(Create().PickWeighted(weights), Is.EqualTo(0));
        }

        [Test]
        public void ZeroWeightEntriesAreNeverSelected()
        {
            var mutator = Create();
            for (var i = 0; i < 100; ++i)
                Assert.That(mutator.PickWeighted(new[] { 0, 5, 0 }), Is.EqualTo(1));
        }

        [Test]
        public void WeightedSelectionTracksSpecifiedDistribution()
        {
            var mutator = Create();
            var counts = new int[3];
            for (var i = 0; i < 10000; ++i)
                ++counts[mutator.PickWeighted(new[] { 1, 3, 6 })];
            Assert.That(counts[0], Is.InRange(800, 1200));
            Assert.That(counts[1], Is.InRange(2700, 3300));
            Assert.That(counts[2], Is.InRange(5700, 6300));
        }

        [Test]
        public void CMutatorMetadataPreservesNativeFunctionName()
        {
            var attribute = typeof(RecordingMutator).GetCustomAttribute<CMutatorAttribute>();
            Assert.That(attribute.FunctionName, Is.EqualTo("mutate_packet"));
        }
    }
}
