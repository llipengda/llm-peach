using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Peach.Core;
using Peach.Core.Cracker;
using Peach.Core.Dom;
using Peach.Core.IO;
using Peach.LLM.Core.Dom;
using Peach.LLM.Core.Mutators;
using DomArray = Peach.Core.Dom.Array;

namespace Peach.LLM.Test.Mutators
{
    [TestFixture]
    public class StructuralMutatorTests
    {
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

        private class AddMutator : LLMAddMutator
        {
            protected override void InitializeAddedContent(DataElement content) { }
            public AddMutator(DataElement element, string emptyBranchName = "empty")
                : base(element, emptyBranchName) { }
        }

        private class RemoveMutator : LLMRemoveMutator
        {
            public RemoveMutator(DataElement element, string emptyBranchName = "empty")
                : base(element, emptyBranchName) { }
        }

        private class RepeatMutator : LLMRepeatMutator
        {
            public RepeatMutator(DataElement element) : base(element) { }
        }

        private class InitializedAddMutator : AddMutator
        {
            public DataElement InitializedContent;

            public InitializedAddMutator(DataElement element) : base(element) { }

            protected override void InitializeAddedContent(DataElement content)
            {
                InitializedContent = content;
                var container = content as DataElementContainer;
                var number = container == null ? (Number)content : (Number)container[0];
                number.DefaultValue = new Variant(55);
            }

            protected override void UpdatePresenceSource(Optional optional, bool exists)
            {
                optional.GetReferencedElement().DefaultValue = new Variant(exists ? 1 : 0);
            }
        }

        private class SourceUpdatingRemoveMutator : RemoveMutator
        {
            public SourceUpdatingRemoveMutator(DataElement element) : base(element) { }

            protected override void UpdatePresenceSource(Optional optional, bool exists)
            {
                optional.GetReferencedElement().DefaultValue = new Variant(exists ? 1 : 0);
            }
        }

        private static T WithContext<T>(T mutator, uint seed = 123) where T : LLMMutator
        {
            mutator.context = new SeededStrategy(seed);
            return mutator;
        }

        private static DataModel ChoiceModel(string emptyBranchName = "empty")
        {
            return TestSupport.ParseModel("<Choice name='extra'><Block name='" + emptyBranchName +
                "'/><Number name='payload' size='8' value='42'/></Choice>" +
                "<Number name='tail' size='8' value='99'/>");
        }

        private static DataModel OptionalModel(int enabled = 1)
        {
            return TestSupport.ParseModel("<Number name='enabled' size='8' value='" + enabled +
                "'/><Optional name='extra' src='../enabled' expression='value == 1'>" +
                "<Number name='payload' size='8' value='42'/></Optional>" +
                "<Number name='tail' size='8' value='99'/>");
        }

        private static DataModel ArrayModel(int occurs = 0, int minOccurs = 0, int maxOccurs = 4)
        {
            return TestSupport.ParseModel("<Number name='items' size='8' value='42' minOccurs='" +
                minOccurs + "' maxOccurs='" + maxOccurs + "' occurs='" + occurs +
                "'/><Number name='tail' size='8' value='99'/>");
        }

        private static void AssertBytes(DataModel model, params byte[] expected)
        {
            // Reading twice checks both the invalidated value and subsequent cache reuse.
            Assert.That(TestSupport.ReadBytes(model.Value), Is.EqualTo(expected));
            Assert.That(TestSupport.ReadBytes(model.Value), Is.EqualTo(expected));
        }

        [Test]
        public void AddChoiceClonesContentAndRetainsOptionalWrapper()
        {
            var model = ChoiceModel();
            var choice = (Choice)model[0];
            choice.SelectElement(choice.choiceElements["empty"]);
            AssertBytes(model, 99);

            Assert.That(LLMAddMutator.CanApply(choice), Is.True);
            WithContext(new AddMutator(choice)).randomMutation(choice);

            Assert.That(model[0], Is.SameAs(choice));
            Assert.That(choice.SelectedElement.Name, Is.EqualTo("payload"));
            Assert.That(choice.SelectedElement, Is.Not.SameAs(choice.choiceElements["payload"]));
            AssertBytes(model, 42, 99);
            Assert.That(LLMAddMutator.CanApply(choice), Is.False);
        }

        [Test]
        public void RemoveChoiceSelectsEmptyBranchWithoutRemovingWrapper()
        {
            var model = ChoiceModel();
            var choice = (Choice)model[0];
            choice.SelectElement(choice.choiceElements["payload"]);
            AssertBytes(model, 42, 99);

            Assert.That(LLMRemoveMutator.CanApply(choice), Is.True);
            new RemoveMutator(choice).randomMutation(choice);

            Assert.That(model.Count, Is.EqualTo(2));
            Assert.That(model[0], Is.SameAs(choice));
            Assert.That(choice.SelectedElement.Name, Is.EqualTo("empty"));
            AssertBytes(model, 99);
            Assert.That(LLMRemoveMutator.CanApply(choice), Is.False);
        }

        [Test]
        public void ChoiceSupportsExplicitEmptyBranchNameAcrossRemoveAndAdd()
        {
            var model = ChoiceModel("absent");
            var choice = (Choice)model[0];
            choice.SelectElement(choice.choiceElements["payload"]);
            Assert.That(LLMRemoveMutator.CanApply(choice), Is.False);
            Assert.That(LLMRemoveMutator.CanApply(choice, "absent"), Is.True);

            new RemoveMutator(choice, "absent").randomMutation(choice);
            AssertBytes(model, 99);
            Assert.That(LLMAddMutator.CanApply(choice), Is.False);
            Assert.That(LLMAddMutator.CanApply(choice, "absent"), Is.True);

            WithContext(new AddMutator(choice, "absent")).randomMutation(choice);
            AssertBytes(model, 42, 99);
        }

        [Test]
        public void AddChoiceUsesMutationStrategyToSelectContentBranch()
        {
            var model = TestSupport.ParseModel("<Choice name='extra'><Block name='empty'/>" +
                "<Number name='first' size='8' value='11'/><Number name='second' size='8' value='22'/></Choice>");
            var choice = (Choice)model[0];
            choice.SelectElement(choice.choiceElements["empty"]);
            var expected = new Peach.Core.Random(123).Next(2) == 0 ? (byte)11 : (byte)22;

            WithContext(new AddMutator(choice)).randomMutation(choice);

            AssertBytes(model, expected);
        }

        [Test]
        public void AddChoiceInitializationChangesOnlySelectedClone()
        {
            var model = ChoiceModel();
            var choice = (Choice)model[0];
            choice.SelectElement(choice.choiceElements["empty"]);
            var mutator = WithContext(new InitializedAddMutator(choice));

            mutator.randomMutation(choice);

            Assert.That(mutator.InitializedContent, Is.SameAs(choice.SelectedElement));
            Assert.That((int)choice.choiceElements["payload"].DefaultValue, Is.EqualTo(42));
            AssertBytes(model, 55, 99);
        }

        [Test]
        public void AddOptionalOverridesAbsentConditionAndInvalidatesCachedBytes()
        {
            var model = OptionalModel(0);
            var optional = (Optional)model[1];
            AssertBytes(model, 0, 99);
            Assert.That(LLMAddMutator.CanApply(optional), Is.True);

            new AddMutator(optional).randomMutation(optional);

            Assert.That(optional.Exists, Is.True);
            Assert.That(model[1], Is.SameAs(optional));
            AssertBytes(model, 0, 42, 99);
            Assert.That(LLMAddMutator.CanApply(optional), Is.False);
        }

        [Test]
        public void AddOptionalCanInitializeContentAndUpdateConditionSource()
        {
            var model = OptionalModel(0);
            var optional = (Optional)model[1];
            AssertBytes(model, 0, 99);
            var mutator = new InitializedAddMutator(optional);

            mutator.randomMutation(optional);

            Assert.That(mutator.InitializedContent, Is.SameAs(optional));
            Assert.That(optional.Exists, Is.True);
            Assert.That(optional.EvaluateCondition(), Is.True);
            AssertBytes(model, 1, 55, 99);
        }

        [Test]
        public void RemoveParsedOptionalRemainsAbsentAfterInvalidation()
        {
            var model = OptionalModel();
            var input = new byte[] { 1, 42, 99 };
            new DataCracker().CrackData(model, new BitStream(input));
            var optional = (Optional)model[1];
            AssertBytes(model, input);
            Assert.That(LLMRemoveMutator.CanApply(optional), Is.True);

            new RemoveMutator(optional).randomMutation(optional);

            Assert.That(optional.Exists, Is.False);
            Assert.That(optional.Count, Is.EqualTo(1));
            Assert.That(model[1], Is.SameAs(optional));
            AssertBytes(model, 1, 99);
            Assert.That(optional.Exists, Is.False);
            Assert.That(LLMRemoveMutator.CanApply(optional), Is.False);
        }

        [Test]
        public void RemoveOptionalCanUpdateConditionSourceWithoutRestoringPresence()
        {
            var model = OptionalModel();
            new DataCracker().CrackData(model, new BitStream(new byte[] { 1, 42, 99 }));
            var optional = (Optional)model[1];
            AssertBytes(model, 1, 42, 99);

            new SourceUpdatingRemoveMutator(optional).randomMutation(optional);

            Assert.That(optional.Exists, Is.False);
            Assert.That(optional.EvaluateCondition(), Is.False);
            AssertBytes(model, 0, 99);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void AddEmptyArrayCreatesOneIndependentItemAndKeepsExpandedState(bool cacheBeforeMutation)
        {
            var model = ArrayModel();
            var array = (DomArray)model[0];
            if (cacheBeforeMutation)
                AssertBytes(model, 99);
            Assert.That(LLMAddMutator.CanApply(array), Is.True);

            new AddMutator(array).randomMutation(array);

            Assert.That(array.Count, Is.EqualTo(1));
            Assert.That(array[0], Is.Not.SameAs(array.OriginalElement));
            Assert.That(array[0].parent, Is.SameAs(array));
            AssertBytes(model, 42, 99);
            Assert.That(array.Count, Is.EqualTo(1));
            Assert.That(LLMAddMutator.CanApply(array), Is.False);
        }

        [Test]
        public void AddArrayInitializationDoesNotChangePrototype()
        {
            var model = ArrayModel();
            var array = (DomArray)model[0];
            var mutator = new InitializedAddMutator(array);

            mutator.randomMutation(array);

            Assert.That(mutator.InitializedContent, Is.SameAs(array[0]));
            Assert.That((int)array.OriginalElement.DefaultValue, Is.EqualTo(42));
            AssertBytes(model, 55, 99);
        }

        [Test]
        public void RemoveArrayClearsChildrenAndCachedOutputWhileRetainingPrototype()
        {
            var model = ArrayModel(2);
            var array = (DomArray)model[0];
            AssertBytes(model, 42, 42, 99);
            var items = array.ToArray();
            var prototype = array.OriginalElement;

            new RemoveMutator(array).randomMutation(array);

            Assert.That(array.Count, Is.Zero);
            Assert.That(model[0], Is.SameAs(array));
            Assert.That(array.OriginalElement, Is.SameAs(prototype));
            Assert.That(items.All(item => item.parent == null), Is.True);
            AssertBytes(model, 99);
            Assert.That(array.Count, Is.Zero);
            Assert.That(LLMRemoveMutator.CanApply(array), Is.False);

            new AddMutator(array).randomMutation(array);
            AssertBytes(model, 42, 99);
            Assert.That(array.Count, Is.EqualTo(1));
        }

        [Test]
        public void RepeatArrayClonesRuntimeValueWithoutSharingChildState()
        {
            var model = TestSupport.ParseModel("<Block name='items' occurs='1'>" +
                "<Number name='payload' size='8' value='42'/></Block>" +
                "<Number name='tail' size='8' value='99'/>");
            new DataCracker().CrackData(model, new BitStream(new byte[] { 7, 99 }));
            var array = (DomArray)model[0];
            var original = (Block)array[0];
            AssertBytes(model, 7, 99);

            WithContext(new RepeatMutator(array)).randomMutation(array);

            Assert.That(array.Count, Is.InRange(2, 6));
            var clone = (Block)array.First(item => !ReferenceEquals(item, original));
            Assert.That(clone[0], Is.Not.SameAs(original[0]));
            Assert.That(clone.parent, Is.SameAs(array));
            AssertBytes(model, Enumerable.Repeat((byte)7, array.Count).Append((byte)99).ToArray());
            clone[0].DefaultValue = new Variant(8);
            Assert.That((int)original[0].DefaultValue, Is.EqualTo(7));
            Assert.That((int)((Block)array.OriginalElement)[0].DefaultValue, Is.EqualTo(42));
            var output = TestSupport.ReadBytes(model.Value);
            Assert.That(output.Count(value => value == 8), Is.EqualTo(1));
            Assert.That(output.Count(value => value == 7), Is.EqualTo(array.Count - 1));
            Assert.That(output.Last(), Is.EqualTo(99));
        }

        [Test]
        public void RepeatNamesRemainCanonicalAndUniqueWhenExistingIndexesHaveGaps()
        {
            var model = ArrayModel(3);
            var array = (DomArray)model[0];
            AssertBytes(model, 42, 42, 42, 99);
            array.RemoveAt(0);
            var mutator = WithContext(new RepeatMutator(array));

            mutator.randomMutation(array);
            mutator.randomMutation(array);

            var names = array.Select(item => item.Name).ToArray();
            Assert.That(names.Distinct().Count(), Is.EqualTo(names.Length));
            foreach (var name in names)
                Assert.That(name, Does.Match("^" + array.Name + "_[0-9]+$"));
            AssertBytes(model, Enumerable.Repeat((byte)42, array.Count).Append((byte)99).ToArray());
        }

        [Test]
        public void AddedAndRepeatedItemNamesUseWrapperNameWhenPrototypeDiffers()
        {
            var model = ArrayModel();
            var array = (DomArray)model[0];
            array.OriginalElement = array.OriginalElement.Clone("prototype");

            new AddMutator(array).randomMutation(array);
            Assert.That(array[0].Name, Does.Match("^items_[0-9]+$"));
            WithContext(new RepeatMutator(array)).randomMutation(array);

            Assert.That(array.Select(item => item.Name).Distinct().Count(), Is.EqualTo(array.Count));
            foreach (var item in array)
                Assert.That(item.Name, Does.Match("^items_[0-9]+$"));
            AssertBytes(model, Enumerable.Repeat((byte)42, array.Count).Append((byte)99).ToArray());
        }

        [Test]
        public void RepeatAddsOneToFiveCopiesWithBiasTowardSmallCounts()
        {
            var frequencies = new int[5];
            for (uint seed = 0; seed < 2000; ++seed)
            {
                var model = ArrayModel(1);
                var array = (DomArray)model[0];
                WithContext(new RepeatMutator(array), seed).randomMutation(array);
                var added = array.Count - 1;
                Assert.That(added, Is.InRange(1, 5));
                frequencies[added - 1]++;
                AssertBytes(model, Enumerable.Repeat((byte)42, array.Count).Append((byte)99).ToArray());

                var replay = ArrayModel(1);
                WithContext(new RepeatMutator(replay[0]), seed).randomMutation(replay[0]);
                Assert.That(((DomArray)replay[0]).Count, Is.EqualTo(array.Count));
            }
            Assert.That(frequencies.All(count => count > 0), Is.True);
            for (var i = 1; i < frequencies.Length; ++i)
                Assert.That(frequencies[i - 1], Is.GreaterThan(frequencies[i]));
        }

        [Test]
        public void AddRequiresContentInitializationAndRepeatHasNoCountHook()
        {
            var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            Assert.That(typeof(LLMAddMutator).GetMethod("InitializeAddedContent", flags).IsAbstract, Is.True);
            Assert.That(typeof(LLMRepeatMutator).GetMethod("GetRepeatCount", flags), Is.Null);
        }

        [Test]
        public void RepeatCanApplyToUnexpandedArray()
        {
            var model = ArrayModel(1);
            var array = (DomArray)model[0];
            Assert.That(array.Count, Is.Zero);
            Assert.That(LLMRepeatMutator.CanApply(array), Is.True);

            WithContext(new RepeatMutator(array)).randomMutation(array);

            Assert.That(array.Count, Is.InRange(2, 6));
            AssertBytes(model, Enumerable.Repeat((byte)42, array.Count).Append((byte)99).ToArray());
        }

        [Test]
        public void AddReplacesHiddenArrayItemsWhenLogicalCountIsZero()
        {
            var model = ArrayModel(2);
            var array = (DomArray)model[0];
            array.ExpandTo(2);
            var hiddenItems = array.ToArray();
            array[0].DefaultValue = new Variant(7);
            array[1].DefaultValue = new Variant(8);
            array.SetCountOverride(0, null, 0);
            AssertBytes(model, 99);
            Assert.That(LLMAddMutator.CanApply(array), Is.True);

            new AddMutator(array).randomMutation(array);

            Assert.That(array.Count, Is.EqualTo(1));
            Assert.That(array.GetCountOverride(), Is.EqualTo(1));
            Assert.That(hiddenItems.All(item => item.parent == null), Is.True);
            AssertBytes(model, 42, 99);
        }

        [Test]
        public void RemoveNormalizesPreviouslyOverriddenArrayCount()
        {
            var model = ArrayModel(2);
            var array = (DomArray)model[0];
            array.ExpandTo(2);
            array.SetCountOverride(5, null, 0);
            AssertBytes(model, 42, 42, 42, 42, 42, 99);

            new RemoveMutator(array).randomMutation(array);

            Assert.That(array.GetCountOverride(), Is.Zero);
            AssertBytes(model, 99);
        }

        [Test]
        public void RepeatClonesOnlyVisibleItemsAndNormalizesArrayCount()
        {
            var model = ArrayModel(2);
            var array = (DomArray)model[0];
            array.ExpandTo(2);
            array[0].DefaultValue = new Variant(7);
            array[1].DefaultValue = new Variant(8);
            var hiddenItem = array[1];
            array.SetCountOverride(1, null, 0);
            AssertBytes(model, 7, 99);

            WithContext(new RepeatMutator(array)).randomMutation(array);

            Assert.That(array.Count, Is.InRange(2, 6));
            Assert.That(array.GetCountOverride(), Is.EqualTo(array.Count));
            Assert.That(hiddenItem.parent, Is.Null);
            AssertBytes(model, Enumerable.Repeat((byte)7, array.Count).Append((byte)99).ToArray());
        }

        [Test]
        public void RepeatRejectsVirtualItemsWithoutMaterializedRuntimeElements()
        {
            var model = ArrayModel(1);
            var array = (DomArray)model[0];
            array.ExpandTo(1);
            array.SetCountOverride(5, null, 0);
            AssertBytes(model, 42, 42, 42, 42, 42, 99);

            Assert.That(LLMRepeatMutator.CanApply(array), Is.False);

            Assert.That(array.Count, Is.EqualTo(1));
            AssertBytes(model, 42, 42, 42, 42, 42, 99);
        }

        [Test]
        public void RepeatAllowsFixedCountArrayStructuralMutation()
        {
            var model = ArrayModel(1, 1, 1);
            var array = (DomArray)model[0];
            AssertBytes(model, 42, 99);
            Assert.That(LLMRepeatMutator.CanApply(array), Is.True);

            WithContext(new RepeatMutator(array)).randomMutation(array);

            AssertBytes(model, Enumerable.Repeat((byte)42, array.Count).Append((byte)99).ToArray());
        }

        [Test]
        public void StructuralMutatorsRejectUnrelatedOrNonOptionalTargets()
        {
            Assert.That(LLMAddMutator.CanApply(null), Is.False);
            Assert.That(LLMRemoveMutator.CanApply(null), Is.False);
            Assert.That(LLMRepeatMutator.CanApply(null), Is.False);
            foreach (var target in new DataElement[] { new Number("value"), new Block("block") })
            {
                Assert.That(LLMAddMutator.CanApply(target), Is.False);
                Assert.That(LLMRemoveMutator.CanApply(target), Is.False);
                Assert.That(LLMRepeatMutator.CanApply(target), Is.False);
            }

            var ordinaryChoice = (Choice)TestSupport.ParseModel("<Choice name='ordinary'>" +
                "<Number name='first' size='8' value='1'/><Number name='second' size='8' value='2'/></Choice>")[0];
            Assert.That(LLMAddMutator.CanApply(ordinaryChoice), Is.False);
            Assert.That(LLMRemoveMutator.CanApply(ordinaryChoice), Is.False);
            var requiredArray = (DomArray)ArrayModel(1, 1, 4)[0];
            AssertBytes((DataModel)requiredArray.parent, 42, 99);
            Assert.That(LLMAddMutator.CanApply(requiredArray), Is.False);
            Assert.That(LLMRemoveMutator.CanApply(requiredArray), Is.False);
            Assert.That(LLMRepeatMutator.CanApply((DomArray)ArrayModel()[0]), Is.False);
            Assert.That(LLMAddMutator.CanApply(new DomArray("withoutPrototype") { minOccurs = 0 }), Is.False);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void StructuralMutatorsRejectFixedOrTokenWrappers(bool token)
        {
            var choice = (Choice)ChoiceModel()[0];
            choice.SelectElement(choice.choiceElements["empty"]);
            var optional = (Optional)OptionalModel(0)[1];
            var array = (DomArray)ArrayModel()[0];
            foreach (var target in new DataElement[] { choice, optional, array })
            {
                target.isToken = token;
                target.isMutable = token;
                Assert.That(LLMAddMutator.CanApply(target), Is.False);
            }

            choice.SelectElement(choice.choiceElements["payload"]);
            optional.Exists = true;
            array.ExpandTo(1);
            foreach (var target in new DataElement[] { choice, optional, array })
                Assert.That(LLMRemoveMutator.CanApply(target), Is.False);
            Assert.That(LLMRepeatMutator.CanApply(array), Is.False);
        }

        [Test]
        public void FixedContentCanStillBeAddedRemovedAndRepeatedThroughMutableWrapper()
        {
            var model = TestSupport.ParseModel("<Choice name='extra'><Block name='empty'/>" +
                "<Number name='payload' size='8' value='42' token='true' mutable='false'/></Choice>");
            var choice = (Choice)model[0];
            choice.SelectElement(choice.choiceElements["empty"]);
            Assert.That(LLMAddMutator.CanApply(choice), Is.True);
            WithContext(new AddMutator(choice)).randomMutation(choice);
            AssertBytes(model, 42);
            Assert.That(LLMRemoveMutator.CanApply(choice), Is.True);
            new RemoveMutator(choice).randomMutation(choice);
            AssertBytes(model);

            var arrayModel = ArrayModel(1);
            var array = (DomArray)arrayModel[0];
            array.OriginalElement.isToken = true;
            array.OriginalElement.isMutable = false;
            AssertBytes(arrayModel, 42, 99);
            Assert.That(LLMRepeatMutator.CanApply(array), Is.True);
            WithContext(new RepeatMutator(array)).randomMutation(array);
            AssertBytes(arrayModel, Enumerable.Repeat((byte)42, array.Count).Append((byte)99).ToArray());
        }
    }
}
