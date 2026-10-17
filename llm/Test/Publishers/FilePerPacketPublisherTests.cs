using System;
using System.Collections.Generic;
using System.IO;
using NUnit.Framework;
using Peach.Core;
using Peach.Core.IO;
using Peach.LLM.Core.Publishers;

namespace Peach.LLM.Test.Publishers
{
    [TestFixture]
    public class FilePerPacketPublisherTests
    {
        private string directory;
        private FilePerPacketPublisher publisher;

        [SetUp]
        public void SetUp()
        {
            directory = Path.Combine(Path.GetTempPath(), "Peach.LLM.Test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
        }

        [TearDown]
        public void TearDown()
        {
            publisher?.close();
            publisher?.stop();
            publisher = null;
            Directory.Delete(directory, true);
        }

        private void Open(string template = "packet-{0}.bin", uint iteration = 7, bool control = false)
        {
            publisher = new FilePerPacketPublisher(new Dictionary<string, Variant>
            {
                { "FileName", new Variant(Path.Combine(directory, template)) }
            }) { Iteration = iteration, IsControlIteration = control };
            publisher.start();
            publisher.open();
        }

        [Test]
        public void WritesEveryPacketToSeparateFileAndClosesEachFile()
        {
            Open();
            Assert.That(Directory.GetFiles(directory), Is.Empty);
            publisher.output(new BitStream(new byte[] { 1, 2 }));
            publisher.output(new BitStream(new byte[] { 3 }));
            var first = Path.Combine(directory, "packet-7__0.bin");
            var second = Path.Combine(directory, "packet-7__1.bin");
            Assert.That(File.ReadAllBytes(first), Is.EqualTo(new byte[] { 1, 2 }));
            Assert.That(File.ReadAllBytes(second), Is.EqualTo(new byte[] { 3 }));
            using (File.Open(first, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
            Assert.That(Directory.GetFiles(directory), Has.Length.EqualTo(2));
        }

        [Test]
        public void ResetsPacketIndexWhenOpeningNextIteration()
        {
            Open();
            publisher.output(new BitStream(new byte[] { 1 }));
            publisher.output(new BitStream(new byte[] { 2 }));
            publisher.close();
            publisher.Iteration = 8;
            publisher.open();
            publisher.output(new BitStream(new byte[] { 3 }));
            Assert.That(File.ReadAllBytes(Path.Combine(directory, "packet-8__0.bin")), Is.EqualTo(new byte[] { 3 }));
            Assert.That(File.Exists(Path.Combine(directory, "packet-8__1.bin")), Is.False);
            Assert.That(File.ReadAllBytes(Path.Combine(directory, "packet-7__1.bin")), Is.EqualTo(new byte[] { 2 }));
        }

        [TestCase("packet-{0}.bin", "packet-7.bin__0.Control")]
        [TestCase("packet-{0}", "packet-7__0.Control")]
        public void NamesControlIterationFiles(string template, string expectedName)
        {
            Open(template, control: true);
            publisher.output(new BitStream(new byte[] { 42 }));
            Assert.That(File.ReadAllBytes(Path.Combine(directory, expectedName)), Is.EqualTo(new byte[] { 42 }));
        }

        [Test]
        public void CreatesNestedDirectoriesAndFormatsIteration()
        {
            Open(Path.Combine("nested", "packet-{0:D3}.bin"));
            publisher.output(new BitStream(new byte[0]));
            Assert.That(File.ReadAllBytes(Path.Combine(directory, "nested", "packet-007__0.bin")), Is.Empty);
        }

        [TestCase("packet.bin")]
        [TestCase("packet-{.bin")]
        [TestCase("packet-{1}.bin")]
        public void RejectsMissingOrInvalidIterationFormat(string template)
        {
            Assert.Throws<PeachException>(() => Open(template));
        }
    }
}
