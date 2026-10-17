using System.Collections.Generic;
using NUnit.Framework;
using Peach.Core;
using Peach.Core.Dom;
using Peach.Core.IO;
using Peach.LLM.Core.Dom.Actions;

namespace Peach.LLM.Test.Dom
{
    [TestFixture]
    public class OutputPacketsTests
    {
        internal class RecordingPublisher : Publisher
        {
            public readonly List<byte[]> Packets = new List<byte[]>();
            public int Starts;
            public int Opens;
            public int Closes;
            protected override NLog.Logger Logger => NLog.LogManager.GetCurrentClassLogger();

            public RecordingPublisher() : base(new Dictionary<string, Variant>()) { }
            protected override void OnStart() { ++Starts; }
            protected override void OnOpen() { ++Opens; }
            protected override void OnClose() { ++Closes; }
            protected override void OnOutput(BitwiseStream data) { Packets.Add(TestSupport.ReadBytes(data)); }
        }

        private class TestOutputPackets : OutputPackets
        {
            public void Execute(Publisher publisher, RunContext context) { OnRun(publisher, context); }
        }

        [Test]
        public void OutputsIndividualPacketsInOrderAndAccumulatesCounters()
        {
            var model = TestSupport.ParseModel("<Number name='header' size='8' value='99'/>" +
                "<Block name='packets'><Blob name='first' valueType='hex' value='0102'/>" +
                "<Blob name='second' valueType='hex' value='0304'/></Block>");
            var action = new TestOutputPackets { data = new ActionData { dataModel = model } };
            var publisher = new RecordingPublisher();
            var context = new RunContext();
            action.Execute(publisher, context);
            action.Execute(publisher, context);
            Assert.That(publisher.Packets, Has.Count.EqualTo(4));
            Assert.That(publisher.Packets[0], Is.EqualTo(new byte[] { 1, 2 }));
            Assert.That(publisher.Packets[1], Is.EqualTo(new byte[] { 3, 4 }));
            Assert.That(publisher.Packets[2], Is.EqualTo(publisher.Packets[0]));
            Assert.That(context.stateStore["packetCount"], Is.EqualTo(4));
            Assert.That(context.stateStore["packetSequenceCount"], Is.EqualTo(2));
            Assert.That(publisher.Starts, Is.EqualTo(1));
            Assert.That(publisher.Opens, Is.EqualTo(1));
            publisher.close();
            publisher.stop();
        }

        [TestCase("")]
        [TestCase("<Block name='packets'/>")]
        public void EmptyPacketSequencesUpdateOnlySequenceCount(string contents)
        {
            var publisher = new RecordingPublisher();
            var context = new RunContext();
            context.stateStore["packetCount"] = 5;
            context.stateStore["packetSequenceCount"] = 2;
            var action = new TestOutputPackets { data = new ActionData { dataModel = TestSupport.ParseModel(contents) } };
            action.Execute(publisher, context);
            Assert.That(publisher.Packets, Is.Empty);
            Assert.That(context.stateStore["packetCount"], Is.EqualTo(5));
            Assert.That(context.stateStore["packetSequenceCount"], Is.EqualTo(3));
            Assert.That(publisher.Opens, Is.EqualTo(1));
            publisher.close();
            publisher.stop();
        }

        [Test]
        public void PitParserDiscoversOutputPacketsAction()
        {
            var dom = TestSupport.ParsePit("<Peach><DataModel name='Root'><Block name='packets'/></DataModel>" +
                "<StateModel name='State' initialState='Initial'><State name='Initial'>" +
                "<Action type='outputPackets'><DataModel ref='Root'/></Action></State></StateModel></Peach>");
            Assert.That(dom.stateModels[0].states[0].actions[0], Is.InstanceOf<OutputPackets>());
        }
    }
}
