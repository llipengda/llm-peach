using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml;
using Peach.Core.Dom;
using Peach.Core.IO;
using Element = Peach.Core.Dom.XmlElement;
using Attribute = Peach.Core.Dom.XmlAttribute;
using Text = Peach.Core.Dom.String;

namespace Peach.Core.Cracker
{
	// One cursor per open element. Native containers advance the cursor through
	// CrackData; the underlying binary stream stays at the document boundary.
	public sealed class XmlCrackingContext
	{
		private XmlNode next;
		private readonly HashSet<System.Xml.XmlAttribute> used = new HashSet<System.Xml.XmlAttribute>();
		private readonly System.Xml.XmlElement node;
		private readonly XmlDocumentReader document;
		private XmlNode scalar;
		private readonly List<(int index, int count)> decisions = new List<(int, int)>();
		private int[] replay = System.Array.Empty<int>();

		internal XmlCrackingContext(XmlDocumentReader document, System.Xml.XmlElement node)
		{
			this.document = document;
			this.node = node;
			next = Content(node.FirstChild);
		}

		private static XmlNode Content(XmlNode n)
		{
			while (XmlDocumentReader.IsGap(n))
				n = n.NextSibling;
			return n;
		}

		internal sealed class Checkpoint
		{
			internal XmlNode Next;
			internal System.Xml.XmlAttribute[] Attributes;
			internal int Decisions;
		}

		internal Checkpoint Save() => new Checkpoint {
			Next = next, Attributes = used.ToArray(), Decisions = decisions.Count
		};

		internal bool Advanced(Checkpoint saved) => next != saved.Next || used.Count != saved.Attributes.Length;

		internal void Restore(Checkpoint saved)
		{
			next = saved.Next;
			used.IntersectWith(saved.Attributes);
			decisions.RemoveRange(saved.Decisions, decisions.Count - saved.Decisions);
		}

		internal int FirstBranch() => decisions.Count < replay.Length ? replay[decisions.Count] : 0;
		internal void Branch(int index, int count) => decisions.Add((index, count));

		internal bool TryMore()
		{
			var option = FirstBranch();
			Branch(option, 2);
			return option == 0;
		}

		// Only rewind choices within this element, never reparse the byte stream.
		private bool Retry()
		{
			for (int i = decisions.Count - 1; i >= 0; --i)
			{
				var option = decisions[i];
				if (option.index + 1 >= option.count)
					continue;
				replay = decisions.Take(i + 1).Select(x => x.index).ToArray();
				replay[i]++;
				decisions.Clear();
				used.Clear();
				next = Content(node.FirstChild);
				return true;
			}
			return false;
		}

		public bool TryOptional(DataCracker context, DataElementContainer optional, BitStream data)
		{
			var saved = Save();
			if (!TryMore())
				return false;
			try
			{
				foreach (var field in optional)
					context.CrackData(field, data);
				if (Advanced(saved))
					return true;
			}
			catch (CrackingFailure) { }
			context.ForgetXmlChildren(optional);
			Restore(saved);
			return false;
		}

		private static string Local(string name) => name.Substring(name.IndexOf(':') + 1);

		private static bool Matches(Element model, System.Xml.XmlElement actual) =>
			actual != null && actual.NamespaceURI == (model.ns ?? "") &&
			model.elementName.AsSpan(model.elementName.IndexOf(':') + 1).SequenceEqual(actual.LocalName.AsSpan());

		private static string Tag(string name, string uri) =>
			string.IsNullOrEmpty(uri) ? $"<{name}>" : $"<{name}> (namespace {uri})";

		internal IList<DataElement> Candidates(Choice choice, BitStream data)
		{
			var child = next as System.Xml.XmlElement;
			// Only a direct element has an unambiguous leading QName. Keep groups,
			// empty branches, text and attributes in their original relative order.
			var candidates = choice.choiceElements.Where(item =>
				!(item is Element tag) || Matches(tag, child)).ToList();
			if (candidates.Count == 0 && choice.choiceElements.Count != 0)
			{
				var tags = choice.choiceElements.Cast<Element>().GroupBy(e => e.ns ?? "").Select(group =>
					string.Join(", ", group.Select(e => $"<{e.elementName}>").Distinct()) +
					(group.Key == "" ? "" : $" (namespace {group.Key})"));
				throw Expected(choice, data, "one of " + string.Join(", ", tags));
			}
			return candidates;
		}

		private static string Path(System.Xml.XmlElement element)
		{
			var parts = new Stack<string>();
			while (element != null)
			{
				int index = 0, count = 0;
				for (var n = element.ParentNode?.FirstChild; n != null; n = n.NextSibling)
				{
					if (!(n is System.Xml.XmlElement) || n.LocalName != element.LocalName ||
						n.NamespaceURI != element.NamespaceURI) continue;
					++count;
					if (n == element) index = count;
					if (index != 0 && count > 1) break;
				}
				parts.Push(count <= 1 ? element.Name : $"{element.Name}[{index}]");
				element = element.ParentNode as System.Xml.XmlElement;
			}
			return "/" + string.Join("/", parts);
		}

		private CrackingFailure Expected(DataElement field, BitStream data, string expected, bool fallback = false)
		{
			if (next is System.Xml.XmlElement child)
				return document.Error(document.Span(child).Start, Path(child),
					$"{expected}, found {Tag(child.Name, child.NamespaceURI)}", field, data, fallback: fallback);
			if (next == null || next is XmlWhitespace)
				return document.Error(document.Span(node).ContentEnd, Path(node),
					$"{expected}, found end of <{node.Name}>", field, data, fallback: fallback);
			return document.Error(document.Span(next).Start, Path(node) + "/text()",
				$"{expected}, found {next.NodeType}", field, data, fallback: fallback);
		}

		internal CrackingFailure TextFailure(Text field, Position position, BitStream data, CrackingFailure cause)
		{
			var path = Path(node) + (scalar is System.Xml.XmlAttribute attr ? "/@" + attr.Name : "/text()");
			string expected = field.isToken ? $"'{field.DefaultValue}'" :
				scalar is XmlCDataSection ? "valid CDATA" : "valid text";
			var detail = cause.ShortMessage.StartsWith("Constraint failed [", StringComparison.Ordinal)
				? $"value satisfying {field.constraint}, found '{field.DefaultValue}'"
				: $"{expected}. {cause.ShortMessage}";
			return document.Error((int)((position.begin - document.StartBit) / 8), path, detail, field, data, cause);
		}

		private System.Xml.XmlAttribute AttributeNode(Attribute field) =>
			node.GetAttributeNode(Local(field.attributeName), field.ns ?? "");

		// All spans are half-open, document-relative UTF-8 byte ranges. Only the
		// cracker exposes absolute bit positions, including any outer frame offset.
		internal Position Locate(DataElement field)
		{
			Position Bits(int start, int end) =>
				new Position(document.StartBit + 8L * start, document.StartBit + 8L * end);

			if (field is Text && scalar != null)
			{
				var value = document.Span(scalar);
				return Bits(value.ContentStart, value.ContentEnd);
			}

			XmlNode source = next;
			if (field is Attribute attribute)
			{
				source = AttributeNode(attribute);
				if (source == null)
				{
					int start = document.Span(node).Start;
					return Bits(start, start);
				}
			}
			else if (field is DataElementContainer container && !(field is Element || field is Dom.XmlCharacterData))
			{
				// Attributes can be out of declaration order. An optional attribute
				// has a Choice/Block around it and does not advance the child cursor.
				IEnumerable<DataElement> children = container is Choice choice ? choice.choiceElements : container;
				if (children.FirstOrDefault() is Attribute attr && AttributeNode(attr) is System.Xml.XmlAttribute found &&
					!used.Contains(found))
					source = found;
			}

			if (source == null)
			{
				int cursor = document.Span(node).ContentEnd;
				return Bits(cursor, cursor);
			}
			var span = document.Span(source);
			bool leaf = field is Element || field is Attribute || field is Dom.XmlCharacterData || field is Text;
			return Bits(span.Start, leaf ? span.End : span.Start);
		}

		// The selected branch and repeated instances are known only after cracking.
		// Use the final tree so abandoned attempts cannot enlarge a container's span.
		internal void FinishPosition(DataCracker context, DataElement field, Position position)
		{
			if (!(field is DataElementContainer container) || field is Element ||
				field is Attribute || field is Dom.XmlCharacterData)
			{
				document.Accepted(position);
				return;
			}

			bool consumed = false;
			foreach (var child in container)
			{
				var part = context.GetElementPos(child);
				if (part == null || part.end == part.begin) continue;
				if (!consumed || position.begin > part.begin) position.begin = part.begin;
				if (!consumed || position.end < part.end) position.end = part.end;
				consumed = true;
			}
		}

		internal void Child(DataCracker context, Element model, BitStream data)
		{
			if (!(next is System.Xml.XmlElement child))
				throw Expected(model, data, Tag(model.elementName, model.ns));
			new XmlCrackingContext(document, child).Bind(context, model, data);
			next = Content(child.NextSibling);
		}

		internal void Bind(DataCracker context, Element model, BitStream data)
		{
			if (!Matches(model, node))
				throw document.Error(document.Span(node).Start, Path(node),
					$"{Tag(model.elementName, model.ns)}, found {Tag(node.Name, node.NamespaceURI)}", model, data);
			var parent = context.XmlContext;
			context.XmlContext = this;
			try
			{
				model.Layout = document.Layout(node);
				for (;;)
				{
					try
					{
						foreach (var field in model)
							context.CrackData(field, data);
						var extra = node.Attributes.Cast<System.Xml.XmlAttribute>().FirstOrDefault(a =>
							a.NamespaceURI != "http://www.w3.org/2000/xmlns/" && !used.Contains(a));
						if (extra != null)
							throw document.Error(document.Span(extra).Start, Path(node) + "/@" + extra.Name,
								$"only declared attributes, found {extra.Name}", model, data, fallback: true);
						if (next != null && !(next is XmlWhitespace))
							throw Expected(model, data, $"end of <{node.Name}>", fallback: true);
						model.Invalidate();
						return;
					}
					catch (CrackingFailure)
					{
						if (!Retry() || !document.CanRetry())
							throw;
						context.ForgetXmlChildren(model);
					}
				}
			}
			finally { context.XmlContext = parent; }
		}

		internal void ReadScalar(DataCracker context, DataElementContainer field, BitStream data)
		{
			if (field.Count != 1 || !(field[0] is Text))
				throw new CrackingFailure("XML values require a single String.", field, data);
			if (field is Attribute attr)
			{
				var value = AttributeNode(attr);
				if (value == null || !used.Add(value))
					throw document.Error(document.Span(node).Start, Path(node) + "/@" + attr.attributeName,
						$"attribute {attr.attributeName}" + (string.IsNullOrEmpty(attr.ns) ? "" : $" (namespace {attr.ns})"),
						attr, data);
				scalar = value;
			}
			else
			{
				if (!(next is XmlCDataSection section))
					throw Expected(field, data, "CDATA");
				scalar = section;
				next = Content(section.NextSibling);
			}
			try { context.CrackData(field[0], data); }
			finally { scalar = null; }
		}

		internal void ReadText(DataCracker context, Text text, BitStream data)
		{
			string value = scalar?.Value;
			if (value == null)
			{
				if (next != null && !(next is XmlText || next is XmlWhitespace || next is XmlSignificantWhitespace))
					throw new CrackingFailure("Expected XML text.", text, data);
				value = next?.Value ?? "";
				next = Content(next?.NextSibling);
			}
			using var decoded = new BitStream(text.Encoding.GetBytes(value));
			text.Crack(context, decoded, text.hasLength ? text.lengthAsBits : decoded.LengthBits);
			if (decoded.PositionBits != decoded.LengthBits)
				throw new CrackingFailure("Unconsumed XML text.", text, data);
		}
	}
}
