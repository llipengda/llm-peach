using NUnit.Framework;
using Peach.LLM.Core.Dom;
using Peach.LLM.Core;
using Peach.Core;
using Peach.Core.Cracker;
using Peach.Core.Dom;
using Peach.Core.IO;

namespace Peach.LLM.Test.Dom
{
    [TestFixture]
    public class XmlTests
    {
        [Test]
        public void QNameFiltersBeforeCloningAndRetainsTies()
        {
            var arms = new System.Text.StringBuilder();
            for (int i = 0; i < 34; i++)
                arms.Append($"<XmlElement name='m{i}' elementName='b:M{i}' ns='urn:body'/>");
            var model = TestSupport.ParseModel("<Xml name='root' elementName='r'><Choice name='message'>" +
                arms + "</Choice></Xml>");
            var attempts = new System.Collections.Generic.List<string>();
            var cracker = new DataCracker();
            cracker.EnterHandleNodeEvent += (field, _, _) => {
                if (field.parent is Choice) attempts.Add(field.Name);
            };
            var bytes = System.Text.Encoding.UTF8.GetBytes("<r xmlns:x='urn:body'><x:M33/></r>");
            cracker.CrackData(model, new BitStream(bytes));
            CollectionAssert.AreEqual(new[] { "m33" }, attempts);
            Assert.AreEqual(bytes, TestSupport.ReadBytes(model.Value));

            attempts.Clear();
            model = TestSupport.ParseModel("<Xml elementName='r'><Choice>" +
                "<XmlElement name='other' elementName='p:x' ns='urn:other'/>" +
                "<XmlElement name='first' elementName='x'><String token='true' value='one'/></XmlElement>" +
                "<XmlElement name='second' elementName='x'><String token='true' value='two'/></XmlElement>" +
                "</Choice></Xml>");
            cracker.CrackData(model, new BitStream(System.Text.Encoding.UTF8.GetBytes("<r><x>two</x></r>")));
            CollectionAssert.AreEqual(new[] { "first", "second" }, attempts);
        }

        [Test]
        public void UnknownQNameReportsExpectedAlternativesWithoutTryingThem()
        {
            var model = TestSupport.ParseModel("<Xml elementName='r'><Choice>" + A + B + "</Choice></Xml>");
            int attempts = 0;
            var cracker = new DataCracker();
            cracker.EnterHandleNodeEvent += (field, _, _) => { if (field.parent is Choice) attempts++; };
            var data = new BitStream(System.Text.Encoding.UTF8.GetBytes("<r>\r\n  <x:a xmlns:x='urn:wrong'/></r>"));
            var error = Assert.Throws<CrackingFailure>(() => cracker.CrackData(model, data));
            Assert.AreEqual(0, attempts);
            StringAssert.Contains("XML line 2, column 3, path /r/x:a", error.ShortMessage);
            StringAssert.Contains("expected one of <a>, <b>", error.ShortMessage);
            StringAssert.Contains("urn:wrong", error.ShortMessage);
        }

        [Test]
        public void FailureSurvivesRepetitionAndChoice()
        {
            const string fields = "<Choice>" + A + "<XmlElement name='group' elementName='g'>" +
                "<XmlElement elementName='i' minOccurs='1' maxOccurs='4'>" +
                "<XmlAttribute attributeName='id'><String token='true' value='ok' type='utf8'/></XmlAttribute>" +
                "</XmlElement></XmlElement></Choice>";
            const string input = "\uFEFF<r>\r\n <g><i id='ok'/>\r  <!--中--><i id='no'/></g></r>";
            var error = Assert.Throws<CrackingFailure>(() => Crack(fields, input));
            StringAssert.Contains("XML line 3, column 18, path /r/g/i[2]/@id", error.ShortMessage);
            StringAssert.Contains("expected 'ok'", error.ShortMessage);
        }

        [Test]
        public void RecoveredChoiceDoesNotHideAnUnrelatedAttributeError()
        {
            const string pit = "<Choice><XmlElement name='first' elementName='x'>" +
                "<String token='true' value='one'/></XmlElement><XmlElement name='second' elementName='x'>" +
                "<String token='true' value='two'/></XmlElement></Choice>";
            var error = Assert.Throws<CrackingFailure>(() => Crack(pit, "<r extra='1'><x>two</x></r>"));
            StringAssert.Contains("line 1, column 4, path /r/@extra", error.ShortMessage);
        }

        [Test]
        public void InvalidUtf8PointsAtTheOffendingByte()
        {
            var model = TestSupport.ParseModel("<Xml elementName='r'/>");
            var bytes = System.Text.Encoding.UTF8.GetBytes("<r>\n  a?b</r>");
            bytes[7] = 0xff;
            var error = Assert.Throws<CrackingFailure>(() => new DataCracker().CrackData(model, new BitStream(bytes)));
            StringAssert.Contains("line 2, column 4, path /r", error.ShortMessage);
        }

        [TestCase(A, "<r>\n  <b/></r>", "line 2, column 3, path /r/b", "expected <a>")]
        [TestCase(A, "<r>\n</r>", "line 2, column 1, path /r", "expected <a>")]
        [TestCase(Attribute, "<r/>", "line 1, column 1, path /r/@id", "expected attribute id")]
        [TestCase("", "<r\n  other='x'/>", "line 2, column 3, path /r/@other", "expected")]
        [TestCase("", "<r>\n  <x/></r>", "line 2, column 3, path /r/x", "expected")]
        [TestCase("<String token='true' value='ok'/>", "<r>no</r>", "line 1, column 4, path /r/text()", "expected 'ok'")]
        [TestCase("<XmlCharacterData><String token='true' value='ok'/></XmlCharacterData>", "<r><![CDATA[no]]></r>", "line 1, column 13, path /r/text()", "expected 'ok'")]
        [TestCase("", "<r>\n  <i></r>", "line 2, column 8, path /r/i", "expected")]
        [TestCase("", "<r>\n  <i>", "line 2, column 6, path /r/i", "expected")]
        public void XmlErrorLocation(string pit, string input, string location, string expected)
        {
            var error = Assert.Throws<CrackingFailure>(() => Crack(pit, input));
            StringAssert.Contains(location, error.ShortMessage);
            StringAssert.Contains(expected, error.ShortMessage);
        }

        const string OptionalId =
            "<Choice name='id'><XmlAttribute name='present' attributeName='b:Id' ns='urn:body'>" +
            "<String name='value' type='utf8'/></XmlAttribute><Block name='absent'/></Choice>";

        static string Serialize(DataElement model) =>
            System.Text.Encoding.UTF8.GetString(TestSupport.ReadBytes(model.Value));

        static void AddId(DataElementContainer element)
        {
            var choice = (Choice)element["id"];
            choice.SelectElement(choice.choiceElements["present"]);
            ((XmlAttribute)choice.SelectedElement)["value"].DefaultValue = new Variant("A&B");
        }

        [TestCase("<r xmlns:x='urn:body'/>", "x:Id")]
        [TestCase("<r xmlns:b='urn:other'/>", "ns1:Id")]
        [TestCase("<r xmlns:b='urn:other' xmlns:ns1='urn:occupied'/>", "ns2:Id")]
        [TestCase("<r/>", "b:Id")]
        public void AddNamespacedAttribute(string input, string expectedName)
        {
            var model = Crack(OptionalId, input);
            var clone = ObjectCopier.Clone(model);
            clone.dom = model.dom;
            AddId((Xml)clone["root"]);
            var output = Serialize(clone);
            var xml = new System.Xml.XmlDocument();
            xml.LoadXml(output);
            var attr = xml.DocumentElement.GetAttributeNode("Id", "urn:body");
            Assert.AreEqual(expectedName, attr.Name);
            Assert.AreEqual("A&B", attr.Value);
            Assert.AreEqual(input, Serialize(model));
            Assert.AreEqual(output, Serialize(clone));
            Crack(OptionalId, output);
        }

        [Test]
        public void NamespaceShadowingAndSiblingScope()
        {
            var pit = "<XmlElement name='one' elementName='one'>" + OptionalId +
                "</XmlElement><XmlElement name='two' elementName='two'>" + OptionalId + "</XmlElement>";
            var model = Crack(pit, "<r xmlns:x='urn:body'><one xmlns:x='urn:other'/><two/></r>");
            var root = (Xml)model["root"];
            AddId((XmlElement)root["one"]);
            AddId((XmlElement)root["two"]);
            var output = Serialize(model);
            StringAssert.Contains("<one xmlns:x='urn:other'", output);
            StringAssert.Contains("<two x:Id=\"A&amp;B\"/>", output);
            Crack(pit, output);
        }

        [Test]
        public void AddedTagResetsInheritedDefaultNamespace()
        {
            const string pit = "<XmlElement name='outer' elementName='outer' ns='urn:outer'>" +
                "<Choice name='opt'><XmlElement name='child' elementName='child'/><Block name='empty'/></Choice>" +
                OptionalId + "</XmlElement>";
            var model = Crack(pit, "<r><outer xmlns='urn:outer'/></r>");
            var outer = (XmlElement)((Xml)model["root"])["outer"];
            var choice = (Choice)outer["opt"];
            choice.SelectElement(choice.choiceElements["child"]);
            AddId(outer);
            var output = Serialize(model);
            StringAssert.Contains("<child xmlns=\"\"", output);
            Crack(pit, output);
        }

        [Test]
        public void SwitchBranchAndExpandArrayReuseInScopePrefix()
        {
            const string pit = "<Choice name='c'>" + A +
                "<XmlElement name='b' elementName='b:second' ns='urn:body'/></Choice>" +
                "<XmlElement name='items' elementName='b:item' ns='urn:body' minOccurs='0' maxOccurs='2'/>";
            var model = Crack(pit, "<r xmlns:x='urn:body'><a/></r>");
            var root = (Xml)model["root"];
            var c = (Choice)root["c"];
            c.SelectElement(c.choiceElements["b"]);
            ((Array)root["items"]).ExpandTo(2);
            var output = Serialize(model);
            StringAssert.Contains("<x:second", output);
            StringAssert.Contains("<x:item", output);
            Assert.AreEqual(1, System.Text.RegularExpressions.Regex.Matches(output, "xmlns:").Count);
            Crack(pit, output);
        }

        static void Span(DataCracker cracker, DataElement field, string input, string expected, int index = 0)
        {
            var bytes = System.Text.Encoding.UTF8;
            int start = input.IndexOf(expected, index, System.StringComparison.Ordinal);
            Assert.GreaterOrEqual(start, 0);
            long offset = bytes.GetByteCount(input.Substring(0, start)) * 8L;
            var pos = cracker.GetElementPos(field);
            Assert.NotNull(pos, field.fullName);
            Assert.AreEqual(offset, pos.begin, field.fullName);
            Assert.AreEqual(offset + bytes.GetByteCount(expected) * 8L, pos.end, field.fullName);
        }

        [Test]
        public void RawPositionsWithinSizedFrame()
        {
            const string attr = "id = 'A&amp;B'";
            const string child = "<i title=\"中文\" " + attr + ">中&#65;<![CDATA[é]]></i>";
            const string xml = "\uFEFF<?xml version='1.0'?>\r\n<r><!--gap-->" + child + "</r>\r\n";
            const string input = "HH" + xml + "!";
            int length = System.Text.Encoding.UTF8.GetByteCount(xml);
            var model = TestSupport.ParseModel(
                $"<String length='2'/><Block name='frame' length='{length}'>" +
                $"<Xml name='root' elementName='r' length='{length}'><XmlElement name='item' elementName='i'>" +
                "<XmlAttribute name='known' attributeName='id'><String name='v' type='utf8'/></XmlAttribute>" +
                "<XmlAttribute name='title' attributeName='title'><String name='v' type='utf8'/></XmlAttribute>" +
                "<String name='text' type='utf8'/><XmlCharacterData name='code'><String name='v' type='utf8'/>" +
                "</XmlCharacterData></XmlElement></Xml></Block><String name='end' length='1'/>");
            var cracker = new DataCracker();
            var starts = new System.Collections.Generic.Dictionary<DataElement, long>();
            var ends = new System.Collections.Generic.Dictionary<DataElement, long>();
            cracker.EnterHandleNodeEvent += (field, pos, _) => starts[field] = pos;
            cracker.ExitHandleNodeEvent += (field, pos, _) => ends[field] = pos;
            var data = new BitStream(System.Text.Encoding.UTF8.GetBytes(input));
            cracker.CrackData(model, data);
            var root = (Xml)((Block)model["frame"])["root"];
            var item = (XmlElement)root["item"];
            Span(cracker, root, input, xml);
            Span(cracker, item, input, child);
            Span(cracker, item["known"], input, attr);
            Span(cracker, ((XmlAttribute)item["known"])["v"], input, "A&amp;B");
            Span(cracker, ((XmlAttribute)item["title"])["v"], input, "中文");
            Span(cracker, item["text"], input, "中&#65;");
            Span(cracker, item["code"], input, "<![CDATA[é]]>");
            Span(cracker, ((XmlCharacterData)item["code"])["v"], input, "é");
            Span(cracker, model["end"], input, "!", input.Length - 1);
            Assert.AreEqual("中A", (string)item["text"].DefaultValue);
            Assert.IsNull(cracker.GetElementSize(item["text"]));
            Assert.AreEqual(data.LengthBits, data.PositionBits);
            foreach (var field in starts.Keys)
            {
                Assert.AreEqual(starts[field], cracker.GetElementPos(field).begin, field.fullName);
                Assert.AreEqual(ends[field], cracker.GetElementPos(field).end, field.fullName);
            }
            Assert.AreEqual(input, Serialize(model));
        }

        [Test]
        public void PositionsAfterBacktracking()
        {
            const string input = "<r><a/>\n<a/><b/></r>";
            var model = TestSupport.ParseModel("<Xml name='root' elementName='r'>" +
                "<XmlElement name='many' elementName='a' minOccurs='0' maxOccurs='3'/>" +
                "<Choice name='c'>" + Pair + A + "</Choice><Optional name='opt'>" + A + "</Optional>" + B + "</Xml>");
            var cracker = new DataCracker();
            cracker.CrackData(model, new BitStream(System.Text.Encoding.UTF8.GetBytes(input)));
            var root = (Xml)model["root"];
            Span(cracker, root["many"], input, "<a/>");
            Span(cracker, ((Array)root["many"])[0], input, "<a/>");
            Span(cracker, root["c"], input, "<a/>", 7);
            Span(cracker, ((Choice)root["c"]).SelectedElement, input, "<a/>", 7);
            Span(cracker, root["opt"], input, "", input.IndexOf("<b/>", System.StringComparison.Ordinal));
            Span(cracker, root["b"], input, "<b/>");
            Assert.AreEqual(input, Serialize(model));
        }

        [Test]
        public void FailureEventUsesAttributeValueLocation()
        {
            var model = TestSupport.ParseModel("<Xml name='root' elementName='r'>" +
                "<XmlAttribute name='id' attributeName='id'><String name='v' token='true' value='good'/></XmlAttribute></Xml>");
            var cracker = new DataCracker();
            long failed = -1;
            cracker.ExceptionHandleNodeEvent += (field, pos, _, _) => { if (field.Name == "v") failed = pos; };
            var input = new BitStream(System.Text.Encoding.UTF8.GetBytes("<r id='bad'/>"));
            Assert.Throws<CrackingFailure>(() => cracker.CrackData(model, input));
            Assert.AreEqual(7 * 8, failed);
        }

        [Test]
        public void LexicalClone()
        {
            const string input = "<?xml version='1.0'?>\r\n<r  id = '1&#50;3'>A&#66;C<!--ok--></r>";
            var model = Crack(Attribute + Text, input);
            var clone = ObjectCopier.Clone(model);
            clone.dom = model.dom;
            var root = (Xml)clone["root"];
            ((XmlAttribute)root["known"])["v"].DefaultValue = new Variant("a'b");
            Assert.AreEqual(input.Replace("1&#50;3", "a&apos;b"),
                System.Text.Encoding.UTF8.GetString(TestSupport.ReadBytes(clone.Value)));
        }

        const string A = "<XmlElement name='a' elementName='a'/>";
        const string B = "<XmlElement name='b' elementName='b'/>";
        const string Pair = "<Block name='pair'>" + A + B + "</Block>";

        [TestCase("<Choice name='c'>" + Pair + A + "</Choice>" + B, "<r><a/><b/></r>")]
        [TestCase("<XmlElement name='many' elementName='a' minOccurs='0' maxOccurs='5'/>" + A,
            "<r>\n <a/> <a></a></r>")]
        [TestCase("<Choice name='c' minOccurs='1' maxOccurs='4'>" + A + B + "</Choice>",
            "<r><a/><b/><a/></r>")]
        [TestCase("<Block minOccurs='1' maxOccurs='4'>" + A + B + "</Block>",
            "<r><a/><b/><a/><b/></r>")]
        [TestCase("<Choice><XmlElement name='first' elementName='x'><String token='true' value='one'/></XmlElement>" +
            "<XmlElement name='second' elementName='x'><String token='true' value='two'/></XmlElement></Choice>",
            "<r><x>two</x></r>")]
        [TestCase("<Optional name='opt'>" + Attribute + "</Optional>" + A, "<r id='hi'><a/></r>")]
        [TestCase("<Optional name='opt'>" + Attribute + "</Optional>" + A, "<r><a/></r>")]
        [TestCase("<Choice name='opt'>" + Attribute + "<Block name='empty'/></Choice>" + A, "<r id='hi'><a/></r>")]
        [TestCase("<Choice name='opt'>" + Attribute + "<Block name='empty'/></Choice>" + A, "<r><a/></r>")]
        public void NativeContainers(string pit, string data) => Crack(pit, data);

        [TestCase("<r><note /><end /></r>", "value")]
        [TestCase("<r><end /></r>", "empty")]
        public void OptionalChoice(string input, string branch)
        {
            var root = (Xml)Crack("<Choice name='opt'><XmlElement name='value' elementName='note'/>" +
                "<Block name='empty'/></Choice><XmlElement elementName='end'/>", input)["root"];
            Assert.AreEqual(branch, ((Choice)root["opt"]).SelectedElement.Name);
        }

        [Test]
        public void EditRepeatedElement()
        {
            var model = Crack(Containers, "<r><i>a</i><i>b</i><req /></r>");
            var items = (Array)((Xml)model["root"])["items"];
            Assert.IsTrue(((XmlElement)items[1])["value"].MatchesPath("Root.root.items[].value"));
            Assert.IsFalse(((XmlElement)items[1])["value"].MatchesPath("Root.root.items.value"));
            ((XmlElement)items[1])["value"].DefaultValue = new Variant("c");
            Assert.AreEqual("<r><i>a</i><i>c</i><req /></r>",
                System.Text.Encoding.UTF8.GetString(TestSupport.ReadBytes(model.Value)));
        }

        const string Containers =
            "<XmlElement name='items' elementName='i' minOccurs='0' maxOccurs='2'><String name='value'/></XmlElement>" +
            "<Optional name='extra'><XmlElement name='note' elementName='note'/></Optional>" +
            "<Choice name='body'><XmlElement name='req' elementName='req'/><XmlElement name='res' elementName='res'/></Choice>";

        [TestCase("<r><i>a</i><i>b</i><note /><res /></r>", 2, true, "res")]
        [TestCase("<r><req /></r>", 0, false, "req")]
        public void ContainersRoundTrip(string input, int count, bool present, string branch)
        {
            var root = (Xml)Crack(Containers, input)["root"];
            Assert.AreEqual(count, ((Array)root["items"]).Count);
            Assert.AreEqual(present, ((Optional)root["extra"]).Exists);
            Assert.AreEqual(branch, ((Choice)root["body"]).SelectedElement.Name);
        }

        [TestCase("<Xml name='x' elementName='r'><XmlCharacterData><String/></XmlCharacterData></Xml>",
            "<r><![CDATA[</r>]]></r>!")]
        [TestCase("<Xml name='x' elementName='r'/><Xml name='y' elementName='s'/>", "<r/><s/>!")]
        [TestCase("<Xml name='x' elementName='r' minOccurs='1' maxOccurs='3'/>", "<r/><r/>!")]
        [TestCase("<Xml name='x' elementName='r' length='6'/>", "<r/>\r\n!")]
        [TestCase("<Xml name='x' elementName='r'><String/></Xml>", "<r>a!b</r>!")]
        [TestCase("<Xml name='doc' elementName='r' length='10'><String name='v' length='3'/></Xml>", "<r>abc</r>!")]
        [TestCase("<Number name='len' size='8'><Relation type='size' of='doc'/></Number><Xml name='doc' elementName='r'><String name='v'/></Xml>", "\n<r>abc</r>!")]
        public void Framed(string pit, string input)
        {
            var model = TestSupport.ParseModel(pit + "<String token='true' value='!'/>");
            var bytes = System.Text.Encoding.UTF8.GetBytes(input);
            var stream = new BitStream(bytes);
            new DataCracker().CrackData(model, stream);
            Assert.AreEqual(stream.LengthBits, stream.PositionBits);
            Assert.AreEqual(bytes, TestSupport.ReadBytes(model.Value));
        }

        [Test]
        public void CountRelationAndFollowingBinary()
        {
            var model = TestSupport.ParseModel(
                "<Number name='n' size='8'><Relation type='count' of='doc.items'/></Number>" +
                "<Xml name='doc' elementName='r'><XmlElement name='items' elementName='i' minOccurs='0' maxOccurs='4'/></Xml>" +
                "<Number name='tail' size='8'/>");
            var bytes = System.Text.Encoding.UTF8.GetBytes("\u0002<r><i/><i/></r>!");
            new DataCracker().CrackData(model, new BitStream(bytes));
            Assert.AreEqual(bytes, TestSupport.ReadBytes(model.Value));
            bytes[0] = 1;
            Assert.Throws<CrackingFailure>(() => new DataCracker().CrackData(model, new BitStream(bytes)));
        }

        [Test]
        public void RemainderIncludesTrailingTrivia()
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes("<r> </r><!--footer-->\r\n");
            var model = TestSupport.ParseModel("<Xml elementName='r' boundary='remainder'/>");
            new DataCracker().CrackData(model, new BitStream(bytes));
            Assert.AreEqual(bytes, TestSupport.ReadBytes(model.Value));
        }

        [Test]
        public void WhitespaceValue()
        {
            var model = Crack(Text, "<r>  </r>");
            var body = ((Xml)model["root"])["body"];
            Assert.AreEqual("  ", (string)body.DefaultValue);
            body.DefaultValue = new Variant("next");
            Assert.AreEqual("<r>next</r>", System.Text.Encoding.UTF8.GetString(TestSupport.ReadBytes(model.Value)));
        }

        [Test]
        public void CloneAndEdit()
        {
            var model = Crack(Attribute + Text, "<r id=\"123\">old</r>");
            var clone = ObjectCopier.Clone(model);
            clone.dom = model.dom;
            var xml = (Xml)clone["root"];
            ((XmlAttribute)xml["known"])["v"].DefaultValue = new Variant("321");
            Assert.AreEqual("<r id=\"321\">old</r>", System.Text.Encoding.UTF8.GetString(TestSupport.ReadBytes(clone.Value)));
            Assert.AreEqual("<r id=\"123\">old</r>", System.Text.Encoding.UTF8.GetString(TestSupport.ReadBytes(model.Value)));
        }

        [Test]
        public void FixedLengthChildDoesNotDetermineDocumentSize()
        {
            Crack("<String length='3'/>", "<r>xyz</r>");
        }
        const string Attribute = "<XmlAttribute name='known' attributeName='id'><String name='v'/></XmlAttribute>";
        const string Text = "<String name='body' value='old'/>";

        DataModel Crack(string fields, string input)
        {
            var model = TestSupport.ParseModel("<Xml name='root' elementName='r'>" +
                fields + "</Xml>");
            var bytes = System.Text.Encoding.UTF8.GetBytes(input);
            var stream = new BitStream(bytes);
            new DataCracker().CrackData(model, stream);
            Assert.AreEqual(stream.LengthBits, stream.PositionBits);
            Assert.AreEqual(bytes, new BitReader(model.Value).ReadBytes((int)model.Value.Length));
            return model;
        }

        [Test]
        public void PreservesDeclaredNames()
        {
            var model = Crack(Attribute + Text, "<r id=\"123\">中文&amp;abc</r>");
            var root = (Xml)model["root"];
            Assert.AreEqual("123", (string)((XmlAttribute)root["known"])["v"].DefaultValue);
            Assert.AreEqual("中文&abc", (string)root["body"].DefaultValue);
            root["body"].DefaultValue = new Variant("updated");
            Assert.AreEqual("<r id=\"123\">updated</r>", System.Text.Encoding.UTF8.GetString(new BitReader(model.Value).ReadBytes((int)model.Value.Length)));
        }

        [TestCase("<XmlElement elementName='p:i' ns='urn:test'>" + Text + "</XmlElement>", "<r><p:i xmlns:p=\"urn:test\">xyz</p:i></r>")]
        [TestCase("", "<r />")]
        [TestCase(Text, "\uFEFF<r>ok</r>")]
        [TestCase(Text, "<?xml version=\"1.0\"?><r>abc</r>")]
        [TestCase("<XmlElement elementName='i'>" + Text + "</XmlElement>", "<r><i>xyz</i></r>")]
        [TestCase("<XmlCharacterData>" + Text + "</XmlCharacterData>", "<r><![CDATA[abc]]></r>")]
        public void RoundTrip(string fields, string input) => Crack(fields, input);

        [TestCase(Containers, "<r><i>a</i><i>b</i><i>c</i><req /></r>")]
        [TestCase(Containers, "<r><other /></r>")]
        [TestCase("", "<!DOCTYPE r><r />")]
        [TestCase("<String length='2'/>", "<r>xyz</r>")]
        [TestCase("<String constraint='False'/>", "<r>xyz</r>")]
        [TestCase(Text, "<s>abc</s>")]
        [TestCase(Attribute, "<r />")]
        [TestCase("", "<r id='2'/>")]
        [TestCase("", "<r><extra/></r>")]
        [TestCase("", "<r>")]
        [TestCase("<String token='true' value='abc'/>", "<r>xyz</r>")]
        public void RejectsMismatch(string fields, string input) =>
            Assert.Throws<CrackingFailure>(() => Crack(fields, input));
    }
}
