using System;
using System.IO;
using NUnit.Framework;
using Peach.Core;
using Peach.Core.Dom;
using Peach.LLM.Core;
using Peach.LLM.Validations.Common;

namespace Peach.LLM.Test.Validations
{
    [TestFixture]
    public class CommonTests
    {
        private string directory;
        private string pitFile;

        [SetUp]
        public void SetUp()
        {
            directory = Path.Combine(Path.GetTempPath(), "Peach.LLM.Test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            pitFile = Path.Combine(directory, "test.xml");
            File.WriteAllText(pitFile, "<Peach><DataModel name='Root'><Number name='value' size='16' endian='big'/></DataModel></Peach>");
        }

        [TearDown]
        public void TearDown() { Directory.Delete(directory, true); }

        [TestCase(null)]
        [TestCase("")]
        [TestCase(" ")]
        public void FixerTestRequiresNonemptyName(string name)
        {
            Assert.Throws<ArgumentException>(() => new FixerTestAttribute(name));
        }

        [Test]
        public void FixerTestPreservesName()
        {
            Assert.That(new FixerTestAttribute("checksum").Name, Is.EqualTo("checksum"));
        }

        [TestCase(null)]
        [TestCase("")]
        [TestCase(" ")]
        public void DataParserRequiresPitFileAndModelName(string value)
        {
            Assert.That(Assert.Throws<ArgumentException>(() => new DataParser(value, "Root")).ParamName, Is.EqualTo("pitFile"));
            Assert.That(Assert.Throws<ArgumentException>(() => new DataParser(pitFile, value)).ParamName, Is.EqualTo("dataModelName"));
        }

        [Test]
        public void DataParserRejectsUnknownModelAndNullData()
        {
            Assert.That(Assert.Throws<ArgumentException>(() => new DataParser(pitFile, "missing")).ParamName,
                Is.EqualTo("dataModelName"));
            var parser = new DataParser(pitFile, "Root");
            Assert.Throws<ArgumentNullException>(() => parser.Parse(null));
        }

        [Test]
        public void DataParserCracksSuccessiveInputs()
        {
            var parser = new DataParser(pitFile, "Root");
            var first = (DataModel)parser.Parse(new byte[] { 0x12, 0x34 });
            Assert.That(first[0].Get<int>(), Is.EqualTo(0x1234));
            var second = (DataModel)parser.Parse(new byte[] { 0x56, 0x78 });
            Assert.That(second[0].Get<int>(), Is.EqualTo(0x5678));
            Assert.That(second.Bytes(), Is.EqualTo(new byte[] { 0x56, 0x78 }));
        }

        [Test]
        public void ElementMakerCreatesScalarValuesAndContainerChildren()
        {
            var number = DataElementMaker.Make<Number>("value", 42);
            Assert.That(number.Name, Is.EqualTo("value"));
            Assert.That(number.Get<int>(), Is.EqualTo(42));
            var block = DataElementMaker.Make<Block>("payload", number);
            Assert.That(block[0], Is.SameAs(number));
            Assert.That(number.parent, Is.SameAs(block));
        }

        [Test]
        public void ElementMakerRegistersChoiceAlternatives()
        {
            var first = new Number("first");
            var second = new Number("second");
            var choice = DataElementMaker.Make<Choice>("choice", first, second);
            Assert.That(choice.choiceElements, Has.Count.EqualTo(2));
            Assert.That(choice.choiceElements[0], Is.SameAs(first));
            Assert.That(choice.choiceElements[1], Is.SameAs(second));
        }
    }
}
