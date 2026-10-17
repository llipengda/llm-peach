using System.IO;
using System.Reflection;
using NUnit.Framework;
using Peach.Core;
using Peach.Core.Analyzers;
using Peach.Core.Dom;
using Peach.Core.IO;

[assembly: NonParallelizable]

namespace Peach.LLM.Test
{
    [SetUpFixture]
    public class TestSetup
    {
        [OneTimeSetUp]
        public void LoadPlugins()
        {
            // Load both assemblies before ClassLoader caches plugin discovery.
            Assembly.Load("Peach.Pro");
            Assembly.Load("Peach.LLM");
            ClassLoader.Initialize();
        }
    }

    internal static class TestSupport
    {
        public static Peach.Core.Dom.Dom ParsePit(string xml)
        {
            return new PitParser().asParser(null, new StringReader(xml));
        }

        public static DataModel ParseModel(string contents)
        {
            return ParsePit("<Peach><DataModel name='Root'>" + contents + "</DataModel></Peach>").dataModels[0];
        }

        public static byte[] ReadBytes(BitwiseStream stream)
        {
            var position = stream.PositionBits;
            try
            {
                stream.SeekBits(0, SeekOrigin.Begin);
                using (var buffer = new MemoryStream())
                {
                    stream.CopyTo(buffer);
                    return buffer.ToArray();
                }
            }
            finally
            {
                stream.SeekBits(position, SeekOrigin.Begin);
            }
        }
    }
}
