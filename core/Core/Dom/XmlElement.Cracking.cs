using System.Text;
using System.Xml;
using Peach.Core.Cracker;
using Peach.Core.IO;

namespace Peach.Core.Dom
{
	public interface IXmlContentProvider
	{
		bool IncludeXmlContent { get; }
	}

	public partial class XmlElement
	{
		internal XmlLayout Layout;

		public override void Crack(DataCracker context, BitStream data, long? size)
		{
			if (context.XmlContext != null)
			{
				context.XmlContext.Child(context, this, data);
				return;
			}
			if (data.PositionBits % 8 != 0 || size % 8 > 0)
				throw new CrackingFailure("XML requires a byte-aligned document boundary.", this, data);
			var reader = new XmlDocumentReader { StartBit = context.GetElementPos(this).begin };
			try
			{
				var root = reader.Read(ReadSizedData(data, size), size.HasValue);
				new XmlCrackingContext(reader, root).Bind(context, this, data);
			}
			catch (CrackingFailure ex) when (reader.BestFailure != null && reader.BestFailure != ex)
			{
				throw reader.BestFailure;
			}
			catch (System.Exception ex) when (ex is XmlException || ex is DecoderFallbackException)
			{
				throw reader.SyntaxError(ex, this, data);
			}
		}
	}
}
