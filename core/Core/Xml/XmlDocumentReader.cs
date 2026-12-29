using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Xml;
using System.Text.RegularExpressions;

namespace Peach.Core.Cracker
{
	// Keep the lexical spelling separate from the decoded DOM. Each tag travels
	// with its Peach element when it is cloned or moved within an array.
	[Serializable]
	internal sealed class XmlLayout
	{
		[Serializable]
		internal sealed class Attribute
		{
			internal string Name, Uri, Value, Leading, Assignment, RawValue;
			internal char Quote => Assignment[Assignment.Length - 1];
		}

		internal string Before, Name, StartSuffix, End, After;
		internal readonly List<string> Gaps = new List<string>();
		internal readonly List<string> Values = new List<string>();
		internal readonly List<string> Raw = new List<string>();
		internal readonly List<Attribute> Attributes = new List<Attribute>();
	}

	public sealed class XmlDocumentReader
	{
		private readonly Dictionary<XmlElement, XmlLayout> layouts = new Dictionary<XmlElement, XmlLayout>();
		// Source coordinates belong to this read only. Clones retain spelling, not positions.
		private readonly record struct Token(int Start, int End, string Raw);
		internal readonly record struct SourceSpan(int Start, int End, int ContentStart, int ContentEnd);
		private readonly Dictionary<XmlNode, SourceSpan> spans = new Dictionary<XmlNode, SourceSpan>();
		private readonly List<Token> tokens = new List<Token>();
		internal SourceSpan Span(XmlNode node) => spans[node];
		private readonly System.Text.UTF8Encoding utf8 = new System.Text.UTF8Encoding(false, true);
		private int index;
		private int retries = 128;
		internal static bool IsGap(XmlNode n) =>
			n is XmlComment || n is XmlProcessingInstruction ||
			(n is XmlWhitespace && (n.PreviousSibling != null || n.NextSibling != null));

		internal bool CanRetry() => retries-- > 0;
		internal XmlLayout Layout(XmlElement element) => layouts[element];

		public static XmlDocument Load(Stream input, bool preserveWhitespace = false, bool ignoreDtd = false)
		{
			using var reader = XmlReader.Create(input, new XmlReaderSettings {
				DtdProcessing = ignoreDtd ? DtdProcessing.Ignore : DtdProcessing.Prohibit,
				XmlResolver = null
			});
			var doc = new XmlDocument { XmlResolver = null, PreserveWhitespace = preserveWhitespace };
			doc.Load(reader);
			return doc;
		}

		// Locations are calculated only for diagnostics. A failed optional branch
		// must not require another XML parse or change the underlying stream.
		private byte[] source;
		private int length;
		private List<int> lines;
		internal long StartBit { get; init; }
		private int furthest = -1;
		internal CrackingFailure BestFailure { get; private set; }

		internal void Accepted(Position position)
		{
			// A later alternative may have successfully consumed the exact node
			// that failed earlier. Its speculative error is no longer relevant.
			if (BestFailure == null) return;
			long bit = StartBit + furthest * 8L;
			if (position.begin <= bit && bit < position.end)
			{
				BestFailure = null;
				furthest = -1;
			}
		}

		private (int line, int column) Location(int offset)
		{
			if (lines == null)
			{
				int bom = source.AsSpan(0, length).StartsWith(System.Text.Encoding.UTF8.Preamble) ? 3 : 0;
				lines = new List<int> { bom };
				for (int i = bom; i < length; ++i)
				{
					if (source[i] == '\r' && i + 1 < length && source[i + 1] == '\n') ++i;
					if (source[i] == '\r' || source[i] == '\n') lines.Add(i + 1);
				}
			}
			offset = Math.Max(lines[0], Math.Min(length, offset));
			int index = lines.BinarySearch(offset);
			if (index < 0) index = ~index - 1;
			return (index + 1, System.Text.Encoding.UTF8.GetCharCount(source, lines[index], offset - lines[index]) + 1);
		}

		internal CrackingFailure Error(int offset, string path, string expected, Dom.DataElement field,
			IO.BitStream data, Exception cause = null, bool fallback = false)
		{
			var (line, column) = Location(offset);
			var detail = expected.Replace("\r", "\\r").Replace("\n", "\\n");
			var failure = new CrackingFailure(
				$"XML line {line}, column {column}, path {path}, expected {detail}", field, data, cause);
			failure.Data[typeof(XmlCrackingContext)] = StartBit + offset * 8L;
			// Array and Choice may wrap or swallow the more useful leaf error.
			if (offset > furthest || (offset == furthest && !fallback))
			{
				BestFailure = failure;
				furthest = offset;
			}
			return failure;
		}

		// Malformed input has no DOM. Reuse complete scanner tokens to identify
		// the open ancestor at XmlReader's failure position.
		internal CrackingFailure SyntaxError(Exception error, Dom.DataElement field, IO.BitStream data)
		{
			int offset = length;
			if (error is DecoderFallbackException encoding)
				offset = (tokens.Count == 0 ? 0 : tokens[tokens.Count - 1].End) + Math.Max(0, encoding.Index);
			var (line, column) = Location(offset);
			if (error is XmlException xml && xml.LineNumber > 0 && xml.LineNumber <= lines.Count)
			{
				(line, column) = (xml.LineNumber, xml.LinePosition);
				int begin = lines[line - 1], end = line == lines.Count ? length : lines[line];
				var text = System.Text.Encoding.UTF8.GetString(source, begin, end - begin);
				offset = begin + System.Text.Encoding.UTF8.GetByteCount(text.AsSpan(0, Math.Clamp(column - 1, 0, text.Length)));
			}
			var open = new List<string>();
			foreach (var token in tokens)
			{
				if (!IsTag(token.Raw)) continue;
				if (token.Start >= offset) break;
				if (token.Raw[1] == '/')
				{
					if (token.End > offset) break;
					if (open.Count > 0) open.RemoveAt(open.Count - 1);
				}
				else if (!token.Raw.EndsWith("/>"))
				{
					var name = Regex.Match(token.Raw, @"^<([^\s/>]+)").Groups[1].Value;
					if (name.Length != 0) open.Add(name);
				}
			}
			return Error(offset, "/" + string.Join("/", open), "well-formed UTF-8 XML. " + error.Message, field, data, error);
		}

		// A normal XmlReader can read ahead into the next binary field. Frame the
		// UTF-8 document first, then let XmlReader validate names, nesting and data.
		internal XmlElement Read(Stream input, bool bounded)
		{
			using var bytes = new MemoryStream();
			try { return Scan(input, bounded, bytes); }
			finally
			{
				source = bytes.GetBuffer();
				length = (int)bytes.Length;
			}
		}

		private XmlElement Scan(Stream input, bool bounded, MemoryStream bytes)
		{
			int depth = 0, start = 0;
			int Take()
			{
				int b = input.ReadByte();
				if (b < 0) throw new XmlException("Truncated XML markup.");
				bytes.WriteByte((byte)b);
				return b;
			}
			void FlushToken(int end)
			{
				if (end > start) tokens.Add(new Token(start, end, utf8.GetString(bytes.GetBuffer().AsSpan(start, end - start))));
				start = end;
			}
			for (;;)
			{
				int b = input.ReadByte();
				if (b < 0) break;
				if (b == '<') FlushToken((int)bytes.Length);
				bytes.WriteByte((byte)b);
				if (b != '<') continue;
				int kind = Take();
				if (kind == '?' || kind == '!')
				{
					string end = "?>";
					if (kind == '!')
					{
						int marker = Take();
						if (marker != '-' && marker != '[')
							throw new XmlException("Unsupported XML declaration or DTD.");
						end = marker == '-' ? "-->" : "]]>";
					}
					int a = 0, prev = 0;
					while (true)
					{
						int c = Take();
						if (c == '>' && prev == end[end.Length - 2] && (end.Length == 2 || a == prev)) break;
						a = prev;
						prev = c;
					}
				}
				else
				{
					int quote = 0, prev = kind;
					while (true)
					{
						int c = Take();
						if (quote != 0)
						{
							if (c == quote) quote = 0;
						}
						else if (c == '"' || c == '\'') quote = c;
						else if (c == '>') break;
						prev = c;
					}
					depth += kind == '/' ? -1 : prev == '/' ? 0 : 1;
					if (depth > 256 || (depth == 256 && prev == '/')) throw new XmlException("XML nesting limit exceeded.");
					if (!bounded && depth == 0) break;
				}
				FlushToken((int)bytes.Length);
			}
			FlushToken((int)bytes.Length);
			bytes.Position = 0;
			var doc = Load(bytes, true);
			if (doc.FirstChild is XmlDeclaration decl && !string.IsNullOrEmpty(decl.Encoding)
				&& !string.Equals(decl.Encoding, "utf-8", StringComparison.OrdinalIgnoreCase))
				throw new XmlException("Static XML requires UTF-8.");
			var root = doc.DocumentElement;
			var leading = new StringBuilder();
			while (index < tokens.Count && !IsTag(tokens[index].Raw))
				leading.Append(tokens[index++].Raw);
			var layout = Capture(root);
			layout.Before = leading.ToString();
			var trailing = new StringBuilder();
			while (index < tokens.Count) trailing.Append(Next().Raw);
			layout.After = trailing.ToString();
			return root;
		}

		private static bool IsTag(string token) =>
			token.Length > 1 && token[0] == '<' && token[1] != '?' && token[1] != '!';

		private Token Next()
		{
			if (index >= tokens.Count) throw new XmlException("XML lexical alignment failed.");
			return tokens[index++];
		}

		// XmlReader has already validated this start tag. Keep the original separators
		// for writing, but compute source positions in UTF-8 bytes, not UTF-16 indices.
		private static readonly Regex AttributeSyntax = new Regex(
			@"\G[ \t\r\n]+([^\s=]+)\s*=\s*(""[^""]*""|'[^']*')");

		private void CaptureAttributes(XmlElement node, Token start, XmlLayout info)
		{
			int cursor = 1 + node.Name.Length;
			int offset = start.Start + utf8.GetByteCount(start.Raw.AsSpan(0, cursor));
			foreach (XmlAttribute attr in node.Attributes)
			{
				var match = AttributeSyntax.Match(start.Raw, cursor);
				var name = match.Groups[1];
				var quoted = match.Groups[2];
				if (!match.Success || name.Value != attr.Name)
					throw new XmlException("XML attribute alignment failed.");
				int begin = offset + name.Index - cursor;
				int value = begin + utf8.GetByteCount(start.Raw.AsSpan(name.Index, quoted.Index + 1 - name.Index));
				int end = value + utf8.GetByteCount(start.Raw.AsSpan(quoted.Index + 1, quoted.Length - 2));
				spans[attr] = new SourceSpan(begin, end + 1, value, end);
				info.Attributes.Add(new XmlLayout.Attribute {
					Name = attr.Name, Uri = attr.NamespaceURI, Value = attr.Value,
					Leading = start.Raw.Substring(cursor, name.Index - cursor),
					Assignment = start.Raw.Substring(name.Index + name.Length, quoted.Index + 1 - name.Index - name.Length),
					RawValue = quoted.Value.Substring(1, quoted.Length - 2)
				});
				cursor = match.Index + match.Length;
				offset = end + 1;
			}
			info.StartSuffix = start.Raw.Substring(cursor);
		}

		private XmlLayout Capture(XmlElement node)
		{
			var start = Next();
			var info = new XmlLayout { Name = node.Name };
			layouts.Add(node, info);
			CaptureAttributes(node, start, info);
			var gap = new StringBuilder();
			foreach (XmlNode child in node.ChildNodes)
			{
				if (IsGap(child))
				{
					gap.Append(Next().Raw);
					continue;
				}
				info.Gaps.Add(gap.ToString());
				gap.Clear();
				info.Values.Add(child.Value);
				if (child is XmlElement element)
				{
					info.Raw.Add(null);
					Capture(element);
				}
				else
				{
					var token = Next();
					info.Raw.Add(token.Raw);
					spans[child] = child is XmlCDataSection
						? new SourceSpan(token.Start, token.End, token.Start + 9, token.End - 3)
						: new SourceSpan(token.Start, token.End, token.Start, token.End);
				}
			}
			info.Gaps.Add(gap.ToString());
			if (node.IsEmpty)
				spans[node] = new SourceSpan(start.Start, start.End, start.End - 2, start.End - 2);
			else
			{
				var end = Next();
				info.End = end.Raw;
				spans[node] = new SourceSpan(start.Start, end.End, start.End, end.Start);
			}
			return info;
		}
	}
}
