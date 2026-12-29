using System.Collections.Generic;
using System.Linq;
using System.Text;
using Peach.Core.Cracker;

namespace Peach.Core.Dom
{
	public partial class XmlElement
	{
		private static IEnumerable<DataElement> XmlFields(DataElementContainer container)
		{
			if (container is Choice choice && choice.SelectedElement == null)
				choice.SelectDefault();
			if (container is Array array)
				array.GetCountOverride();
			foreach (var child in container)
			{
				if (child is IXmlContentProvider provider && !provider.IncludeXmlContent)
					continue;
				if (child.transformer == null && (child is Block || child is Choice || child is Array))
				{
					foreach (var field in XmlFields((DataElementContainer)child))
						yield return field;
				}
				else yield return child;
			}
		}

		private static string Escape(string value, char quote = '\0')
		{
			value = value.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\r", "&#xD;");
			if (quote == '\0') return value;
			value = value.Replace("\n", "&#xA;").Replace("\t", "&#x9;");
			return quote == '"' ? value.Replace("\"", "&quot;") : value.Replace("'", "&apos;");
		}

		// An output scope is local to one start tag. Only original xmlns declarations
		// and bindings added to this tag are visible to its descendants.
		private sealed class NamespaceScope
		{
			private const string XmlUri = "http://www.w3.org/XML/1998/namespace";
			private readonly Dictionary<string, string> bindings;
			private readonly StringBuilder declarations = new StringBuilder();

			internal NamespaceScope(NamespaceScope parent, XmlLayout layout)
			{
				bindings = parent == null
					? new Dictionary<string, string> { [""] = "", ["xml"] = XmlUri }
					: new Dictionary<string, string>(parent.bindings);
				if (layout == null) return;
				foreach (var attr in layout.Attributes)
				{
					if (attr.Name == "xmlns") bindings[""] = attr.Value;
					else if (attr.Name.StartsWith("xmlns:")) bindings[attr.Name.Substring(6)] = attr.Value;
				}
			}

			private void Declare(string prefix, string uri)
			{
				bindings[prefix] = uri;
				declarations.Append(" xmlns");
				if (prefix.Length != 0) declarations.Append(':').Append(prefix);
				declarations.Append("=\"").Append(Escape(uri, '"')).Append('"');
			}

			internal string Resolve(string name, string uri, bool attribute, bool original)
			{
				uri = uri ?? "";
				int colon = name.IndexOf(':');
				string prefix = colon < 0 ? "" : name.Substring(0, colon);
				string local = name.Substring(colon + 1);
				if (prefix == "xmlns" || (attribute && name == "xmlns") ||
					uri == "http://www.w3.org/2000/xmlns/" || (prefix == "xml" && uri != XmlUri))
					throw new PeachException("Reserved XML namespace in " + name);
				if (uri == XmlUri) return "xml:" + local;
				if (attribute && uri.Length == 0) return local;
				if (uri.Length == 0)
				{
					if (bindings[""].Length != 0) Declare("", "");
					return local;
				}
				// Re-establish inherited bindings when a parsed subtree has moved.
				if (original)
				{
					if (!bindings.TryGetValue(prefix, out var current) || current != uri)
						Declare(prefix, uri);
					return name;
				}
				if ((!attribute || prefix.Length != 0) &&
					bindings.TryGetValue(prefix, out var bound) && bound == uri)
					return name;
				foreach (var pair in bindings)
				{
					if (pair.Value != uri || (attribute && pair.Key.Length == 0)) continue;
					return pair.Key.Length == 0 ? local : pair.Key + ":" + local;
				}
				if (prefix.Length == 0 && !attribute)
				{
					Declare("", uri);
					return local;
				}
				if (prefix.Length == 0 || bindings.ContainsKey(prefix))
				{
					int i = 1;
					do { prefix = "ns" + i++; } while (bindings.ContainsKey(prefix));
				}
				Declare(prefix, uri);
				return prefix + ":" + local;
			}

			internal string Declarations => declarations.ToString();
		}

		private string StartTag(NamespaceScope scope, string name, IEnumerable<XmlAttribute> attributes)
		{
			var pending = attributes.ToDictionary(a => (a.ns ?? "", a.attributeName.Split(':').Last()));
			var tag = new StringBuilder("<").Append(name);
			if (Layout != null)
			{
				foreach (var attr in Layout.Attributes)
				{
					string raw = attr.RawValue;
					if (attr.Name != "xmlns" && !attr.Name.StartsWith("xmlns:"))
					{
						if (!pending.Remove((attr.Uri, attr.Name.Split(':').Last()), out var field)) continue;
						scope.Resolve(attr.Name, attr.Uri, attribute: true, original: true);
						var value = ContToStr(field);
						if (value != attr.Value) raw = Escape(value, attr.Quote);
					}
					tag.Append(attr.Leading).Append(attr.Name).Append(attr.Assignment).Append(raw).Append(attr.Quote);
				}
			}
			var added = new StringBuilder();
			foreach (var attr in pending.Values)
			{
				var key = scope.Resolve(attr.attributeName, attr.ns, attribute: true, original: false);
				added.Append(' ').Append(key).Append("=\"").Append(Escape(ContToStr(attr), '"')).Append('"');
			}
			return tag.Append(scope.Declarations).Append(added).ToString();
		}

		private string RenderXml(NamespaceScope parent = null)
		{
			var scope = new NamespaceScope(parent, Layout);
			var name = scope.Resolve(Layout?.Name ?? elementName, ns, attribute: false, original: Layout != null);
			var fields = XmlFields(this).ToList();
			string tag = StartTag(scope, name, fields.OfType<XmlAttribute>());
			var content = new StringBuilder();
			int index = 0;
			foreach (var field in fields)
			{
				if (field is XmlAttribute) continue;
				if (Layout != null && index < Layout.Gaps.Count - 1) content.Append(Layout.Gaps[index]);
				if (field is XmlElement child && !child.mutationFlags.HasFlag(MutateOverride.TypeTransform))
					content.Append(child.RenderXml(scope));
				else
				{
					bool cdata = field is XmlCharacterData;
					string value = cdata ? ContToStr((XmlCharacterData)field) : ElemToStr(field);
					if (Layout != null && index < Layout.Raw.Count && Layout.Raw[index] != null &&
						Layout.Values[index] == value && Layout.Raw[index].StartsWith("<![CDATA[") == cdata)
						content.Append(Layout.Raw[index]);
					else if (cdata)
						content.Append("<![CDATA[").Append(value.Replace("]]>", "]]]]><![CDATA[>")).Append("]]>");
					else content.Append(Escape(value));
				}
				index++;
			}
			if (Layout != null)
			{
				if (index == 0 && Layout.Raw.Count == 1 && Layout.Raw[0] != null &&
					string.IsNullOrWhiteSpace(Layout.Values[0]))
					content.Append(Layout.Raw[0]);
				content.Append(Layout.Gaps.Last());
			}
			var end = Layout?.End;
			var suffix = Layout?.StartSuffix ?? " />";
			if (end == null && content.Length != 0)
			{
				suffix = Layout == null ? ">" : suffix.Substring(0, suffix.Length - 2) + ">";
				end = "</" + name + ">";
			}
			return Layout?.Before + tag + suffix + content + end + Layout?.After;
		}
	}
}
