using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Peach.Core;
using Peach.Core.Cracker;
using Peach.Core.Dom;
using Peach.Core.IO;
using Peach.Pro.Core;
using Peach.LLM.Core;
using NLog;
using PeachDataModel = Peach.Core.Dom.DataModel;

namespace Peach.LLM.Validations.DataModel
{
    public class Program
    {
        private static int _count;
        private static int _total;

        private static int _passed;

        private static readonly NLog.Logger Logger = LogManager.GetCurrentClassLogger();

        public static int Main(string[] args)
        {
            if (args.Length < 3)
            {
                Console.Error.WriteLine(
                    "Usage: Peach.LLM.Validations.DataModel.exe <pit_file> <data_model_name> <seed_dir>");
                return 1;
            }

            PeachDataModel dataModel;
            try
            {
                dataModel = LoadDataModel(args[0], args[1]);
            }
            catch (Exception error)
            {
                var logDirectory = Environment.GetEnvironmentVariable("PEACH_LOG_DIR") ?? "/logs";
                Directory.CreateDirectory(logDirectory);
                File.WriteAllText(Path.Combine(logDirectory, "pit-load.log"),
                    $"PIT LOAD ERROR{Environment.NewLine}{error.Message}{Environment.NewLine}");
                Console.WriteLine("[FAIL] PIT load failed before seed parsing.");
                return 1;
            }

            var dataFiles = Directory.GetFiles(args[2]);
            _total = dataFiles.Length;

            foreach (var dataFile in dataFiles)
            {
                _count++;
                Test(dataModel, dataFile);
            }

            var status = _passed == _total ? "PASS" : "FAIL";
            Console.WriteLine($"[{status}] {_passed:000}/{_total:000} tests passed.");
            return 0;
        }

        private static PeachDataModel LoadDataModel(string pitFile, string name)
        {
            ClassLoader.Initialize("./Plugins");
            var parser = new ProPitParser(null, null, pitFile);
            var dom = parser.asParser(new Dictionary<string, object>(), pitFile);
            if (!dom.dataModels.Contains(name))
            {
                throw new PeachException($"Failed to find DataModel '{name}' in Pit File.");
            }

            var dataModel = dom.dataModels[name];
            dataModel.dom = dom;
            return dataModel;
        }

        private static void Test(PeachDataModel dataModel, string dataFile)
        {
            var name = dataFile.Split(Path.DirectorySeparatorChar).Last();
            LogManager.Configuration.Variables["logFileName"] = name + ".log";
            LogManager.ReconfigExistingLoggers();
            
            PeachDataModel dm;
            var fileBytes = File.ReadAllBytes(dataFile);
            try
            {
                dm = ObjectCopier.Clone(dataModel);
                dm.dom = dataModel.dom;
                using var input = new BitStream(fileBytes);
                new DataCracker().CrackData(dm, input);
                if (input.PositionBits != input.LengthBits)
                    throw new PeachException($"Consumed {input.PositionBits} of {input.LengthBits} input bits.");
            }
            catch (Exception e)
            {
                Console.WriteLine($"[{_count:000}/{_total:000}][FAIL] {name}");
                if (e is CrackingFailure failure && failure.ShortMessage.StartsWith("XML line ", StringComparison.Ordinal))
                    Console.WriteLine("  " + failure.ShortMessage);
                Logger.Info($"Failed to parse file '{name}': {e.Message}");
                Logger.Info($"Bytes: \n{BytesToHex(fileBytes)}");
                return;
            }

            var parsedBytes = dm.Bytes();

            if (!DiffBytes(parsedBytes, fileBytes))
            {
                Console.WriteLine($"[{_count:000}/{_total:000}][FAIL] {name}");
                Logger.Info(
                    $"Parsed bytes do not match original file for '{name}'");
                Logger.Info($"Original Bytes: \n{BytesToHex(fileBytes)}");
                Logger.Info($"Parsed   Bytes: \n{BytesToHex(parsedBytes)}");
            }
            else
            {
                Console.WriteLine(
                    $"[{_count:000}/{_total:000}][PASS] {name}");
                var logDirectory = Environment.GetEnvironmentVariable("PEACH_LOG_DIR") ?? "/logs";
                File.Delete(Path.Combine(logDirectory, name + ".log"));
                _passed++;
            }
        }

        private static bool DiffBytes(byte[] a, byte[] b)
        {
            if (a.Length != b.Length)
                return false;

            return !a.Where((t, i) => t != b[i]).Any();
        }

        private static string BytesToHex(byte[] bytes)
        {
            return BitConverter.ToString(bytes).Replace("-", " ");
        }
    }
}
