using System;
using NUnit.Framework;
using Peach.Core;
using Peach.Core.Cracker;
using Peach.Core.Dom;
using Peach.Core.IO;
using Peach.LLM.Core.Dom;

namespace Peach.LLM.Test.Dom
{
    [TestFixture]
    public class OptionalTests
    {
        private static DataModel Model(string source = "../enabled", string expression = "value == 1")
        {
            return TestSupport.ParseModel("<Number name='enabled' size='8' value='1'/>" +
                "<Optional name='extra' src='" + source + "' expression='" + expression +
                "'><Number name='payload' size='8' value='42'/></Optional>" +
                "<Number name='tail' size='8' value='99'/>");
        }

        [TestCase("enabled")]
        [TestCase("Root.enabled")]
        [TestCase("../enabled")]
        [TestCase(".././enabled")]
        public void ParsesAttributesAndResolvesSiblingSource(string source)
        {
            var model = Model(source);
            var optional = (Optional)model[1];
            Assert.That(optional.SourcePath, Is.EqualTo(source));
            Assert.That(optional.Expression, Is.EqualTo("value == 1"));
            Assert.That(optional.GetReferencedElement(), Is.SameAs(model[0]));
            Assert.That(optional.GetReferencedElement(), Is.SameAs(model[0]));
            Assert.That(optional.Count, Is.EqualTo(1));
            Assert.That(optional.Exists, Is.True);
        }

        [TestCase(".")]
        [TestCase("./")]
        public void ResolvesSelf(string source)
        {
            var optional = new Optional("extra") { SourcePath = source };
            Assert.That(optional.GetReferencedElement(), Is.SameAs(optional));
        }

        [Test]
        public void ResolvesRelativeNestedChildAndParent()
        {
            var model = TestSupport.ParseModel("<Block name='header'><Number name='enabled' size='8' value='1'/></Block>" +
                "<Optional name='extra' src='../header.enabled' expression='value == 1'>" +
                "<Number name='payload' size='8' value='42'/></Optional>");
            var optional = (Optional)model[1];
            Assert.That(optional.GetReferencedElement(), Is.SameAs(((Block)model[0])[0]));
            var parentReference = new Optional("parentReference") { SourcePath = ".." };
            model.Add(parentReference);
            Assert.That(parentReference.GetReferencedElement(), Is.SameAs(model));
        }

        [TestCase(null)]
        [TestCase("")]
        [TestCase(" ")]
        [TestCase("../../missing")]
        [TestCase("../missing")]
        [TestCase("../enabled.child")]
        [TestCase("../header..field")]
        public void MissingOrInvalidReferencesReturnNull(string source)
        {
            var model = Model();
            var optional = new Optional("reference") { SourcePath = source };
            model.Add(optional);
            Assert.That(optional.GetReferencedElement(), Is.Null);
        }

        [TestCase(null)]
        [TestCase("")]
        [TestCase(" ")]
        public void IncludesContentWithoutExpression(string expression)
        {
            Assert.That(new Optional("extra") { Expression = expression }.EvaluateCondition(), Is.True);
        }

        [TestCase("value == 1", true)]
        [TestCase("value == 0", false)]
        [TestCase("0", false)]
        [TestCase("2", true)]
        [TestCase("str()", false)]
        [TestCase("str(value)", true)]
        [TestCase("None", false)]
        public void EvaluatesPythonConditionAndTruthiness(string expression, bool expected)
        {
            var optional = (Optional)Model(expression: expression)[1];
            Assert.That(optional.EvaluateCondition(), Is.EqualTo(expected));
            Assert.That(optional.Exists, Is.EqualTo(expected));
        }

        [TestCase("missing", "value == 1")]
        [TestCase("enabled", "value +")]
        public void ReportsExpressionErrorsAndExistsFallsBackToFalse(string source, string expression)
        {
            var optional = (Optional)Model(source, expression)[1];
            var error = Assert.Throws<PeachException>(() => optional.EvaluateCondition());
            Assert.That(error.Message, Does.Contain("extra"));
            Assert.That(error.InnerException, Is.Not.Null);
            Assert.That(optional.Exists, Is.False);
        }

        [Test]
        public void ExplicitExistsOverridesCondition()
        {
            var optional = (Optional)Model(expression: "value == 0")[1];
            optional.Exists = true;
            Assert.That(optional.Exists, Is.True);
            Assert.That(TestSupport.ReadBytes(optional.Value), Is.EqualTo(new byte[] { 42 }));
            optional.Exists = false;
            optional.Invalidate();
            Assert.That(TestSupport.ReadBytes(optional.Value), Is.Empty);
        }

        [TestCase(0, new byte[] { 0, 99 })]
        [TestCase(1, new byte[] { 1, 42, 99 })]
        public void SerializationIncludesOnlyConditionalContent(int enabled, byte[] expected)
        {
            var model = Model();
            model[0].DefaultValue = new Variant(enabled);
            Assert.That(TestSupport.ReadBytes(model.Value), Is.EqualTo(expected));
        }

        [TestCase(0, new byte[] { 0, 99 })]
        [TestCase(1, new byte[] { 1, 42, 99 })]
        public void CracksConditionalContentWithoutConsumingTail(int enabled, byte[] input)
        {
            var model = Model();
            using (var stream = new BitStream(input))
            {
                new DataCracker().CrackData(model, stream);
                Assert.That(stream.PositionBits, Is.EqualTo(input.Length * 8));
            }
            Assert.That(((Optional)model[1]).Exists, Is.EqualTo(enabled == 1));
            Assert.That((int)model[2].DefaultValue, Is.EqualTo(99));
            Assert.That(TestSupport.ReadBytes(model.Value), Is.EqualTo(input));
        }

        [Test]
        public void IncludedContentMustBeComplete()
        {
            var model = Model();
            Assert.Throws<CrackingFailure>(() => new DataCracker().CrackData(model, new BitStream(new byte[] { 1 })));
        }

        [TestCase("big", new byte[] { 0, 1, 42, 99 })]
        [TestCase("little", new byte[] { 1, 0, 42, 99 })]
        public void ConditionsUseCompleteFlagsValueAndPreserveStreamPosition(string endian, byte[] input)
        {
            var model = TestSupport.ParseModel("<Flags name='enabled' size='16' endian='" + endian +
                "'><Flag name='bit' position='0' size='16' value='0'/></Flags>" +
                "<Optional name='extra' src='../enabled' expression='value == 1'>" +
                "<Number name='payload' size='8' value='42'/></Optional><Number name='tail' size='8' value='99'/>");
            new DataCracker().CrackData(model, new BitStream(input));
            var flagsStream = (BitwiseStream)model[0].InternalValue;
            flagsStream.PositionBits = 3;
            Assert.That(((Optional)model[1]).EvaluateCondition(), Is.True);
            Assert.That(flagsStream.PositionBits, Is.EqualTo(3));
            Assert.That(TestSupport.ReadBytes(model.Value), Is.EqualTo(input));
        }

        [TestCase("Root.body.candidate.enabled")]
        [TestCase("candidate.enabled")]
        [TestCase("../enabled")]
        public void ResolvesRuntimeChoiceCandidateDuringCracking(string source)
        {
            var model = TestSupport.ParseModel("<Choice name='body'><Block name='candidate'>" +
                "<Number name='enabled' size='8' value='0'/><Optional name='extra' src='" + source +
                "' expression='value == 1'><Number name='payload' size='8' value='42'/></Optional>" +
                "<Number name='tail' size='8' value='99'/></Block></Choice>");
            var input = new byte[] { 1, 42, 99 };
            new DataCracker().CrackData(model, new BitStream(input));
            var candidate = (Block)((Choice)model[0]).SelectedElement;
            var optional = (Optional)candidate[1];
            Assert.That(optional.GetReferencedElement(), Is.SameAs(candidate[0]));
            Assert.That(optional.Exists, Is.True);
            Assert.That(TestSupport.ReadBytes(model.Value), Is.EqualTo(input));
        }

        [Test]
        public void ClonedOptionalReferencesClonedSource()
        {
            var original = Model();
            Assert.That(((Optional)original[1]).GetReferencedElement(), Is.SameAs(original[0]));
            var clone = original.Clone();
            var optional = (Optional)((DataModel)clone)[1];
            Assert.That(optional.GetReferencedElement(), Is.SameAs(((DataModel)clone)[0]));
            Assert.That(optional.GetReferencedElement(), Is.Not.SameAs(original[0]));
        }
    }
}
