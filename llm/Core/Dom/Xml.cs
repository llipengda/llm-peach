using System;
using System.Xml;
using Peach.Core;
using Peach.Core.Analyzers;
using Peach.Core.Dom;
using Peach.Core.Cracker;
using Peach.Core.IO;
using Element = Peach.Core.Dom.XmlElement;

namespace Peach.LLM.Core.Dom
{
    /// <summary>A UTF-8 document whose root is the container itself.</summary>
    [DataElement("Xml")]
    [PitParsable("Xml")]
    [Parameter("name", typeof(string), "Element name", "")]
    [Parameter("fieldId", typeof(string), "Element field ID", "")]
    [Parameter("elementName", typeof(string), "Root qualified name")]
    [Parameter("ns", typeof(string), "Root namespace URI", "")]
    [Parameter("length", typeof(uint?), "Document length", "")]
    [Parameter("lengthType", typeof(LengthType), "Length units", "bytes")]
    [Parameter("boundary", typeof(string), "Unsized document boundary: auto or remainder", "auto")]
    [Parameter("mutable", typeof(bool), "Is element mutable", "true")]
    [Parameter("constraint", typeof(string), "Document constraint", "")]
    [Parameter("minOccurs", typeof(int), "Minimum documents", "1")]
    [Parameter("maxOccurs", typeof(int), "Maximum documents", "1")]
    [Parameter("occurs", typeof(int), "Document count", "1")]
    [Serializable]
    public class Xml : Element
    {

        public string Boundary { get; private set; } = "auto";

        public Xml() { }
        public Xml(string name) : base(name) { }

        // The encoded length includes markup, even when all leaves have fixed sizes.
        public override bool isDeterministic => true;

        public override void Crack(DataCracker context, BitStream data, long? size)
        {
            if (context.XmlContext != null)
                throw new CrackingFailure("Use XmlElement inside Xml.", this, data);
            if (!size.HasValue && Boundary == "remainder")
                size = data.LengthBits - data.PositionBits;
            base.Crack(context, data, size);
        }

        public new static DataElement PitParser(PitParser context, XmlNode node, DataElementContainer parent)
        {
            if (node.Name != "Xml")
                return null;
            var root = Generate<Xml>(node, parent);
            root.parent = parent;
            root.elementName = node.Attributes["elementName"].Value;
            root.ns = node.Attributes["ns"]?.Value;
            root.Boundary = node.Attributes["boundary"]?.Value ?? "auto";
            if (root.Boundary != "auto" && root.Boundary != "remainder")
                throw new PeachException("Xml boundary must be auto or remainder.");
            context.handleCommonDataElementAttributes(node, root);
            context.handleCommonDataElementChildren(node, root);
            context.handleDataElementContainer(node, root);
            return root;
        }

        public override void WritePit(XmlWriter pit)
        {
            pit.WriteStartElement("Xml");
            pit.WriteAttributeString("elementName", elementName);
            if (!string.IsNullOrEmpty(ns))
                pit.WriteAttributeString("ns", ns);
            if (Boundary != "auto")
                pit.WriteAttributeString("boundary", Boundary);
            WritePitCommonAttributes(pit);
            WritePitCommonChildren(pit);
            foreach (var child in this)
                child.WritePit(pit);
            pit.WriteEndElement();
        }
    }
}
