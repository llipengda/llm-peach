using NUnit.Framework;
using Peach.Core.Cracker;
using Peach.Core.Dom;
using Peach.Core.IO;

namespace Peach.Core.Test
{
	[TestFixture, Quick]
	public class XmlElementCrackingTests : DataModelCollector
	{
		const string Attribute = "<XmlAttribute name='known' attributeName='id'><String name='v'/></XmlAttribute>";
		const string Text = "<String name='body' value='old'/>";

		DataModel Crack(string fields, string input)
		{
			var model = ParsePit("<Peach><DataModel name='DM'><XmlElement name='root' elementName='r'>" +
				fields + "</XmlElement></DataModel></Peach>").dataModels[0];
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
			var root = (XmlElement)model["root"];
			Assert.AreEqual("123", (string)((XmlAttribute)root["known"])["v"].DefaultValue);
			Assert.AreEqual("中文&abc", (string)root["body"].DefaultValue);
			root["body"].DefaultValue = new Variant("updated");
			Assert.AreEqual("<r id=\"123\">updated</r>", System.Text.Encoding.UTF8.GetString(new BitReader(model.Value).ReadBytes((int)model.Value.Length)));
		}

		[TestCase("<XmlElement elementName='p:i' ns='urn:test'>" + Text + "</XmlElement>", "<r><p:i xmlns:p=\"urn:test\">xyz</p:i></r>")]
		[TestCase("", "<r />")]
		[TestCase(Text, "<?xml version=\"1.0\"?><r>abc</r>")]
		[TestCase("<XmlElement elementName='i'>" + Text + "</XmlElement>", "<r><i>xyz</i></r>")]
		[TestCase("<XmlCharacterData>" + Text + "</XmlCharacterData>", "<r><![CDATA[abc]]></r>")]
		public void RoundTrip(string fields, string input) => Crack(fields, input);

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
