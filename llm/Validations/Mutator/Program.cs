using System;
using System.Linq;
using Peach.Core;
using Peach.Core.Dom;
using Peach.Core.Cracker;
using Peach.Core.IO;
using Peach.Pro.Core;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using System.Threading;
using System.Diagnostics;
using Peach.LLM.Core.Mutators;
using NLog;

using DM = Peach.Core.Dom.DataModel;

namespace Peach.LLM.Validations.Mutator
{
    class Program
    {
        static readonly List<Type> mutators = new List<Type>();

        static DM originalDataModel = null;

        static Dom dom = null;

        class TestInfo
        {
            public DataElement Element;
            public Type MutatorType;
            public string DataFile;
        }

        enum TestResult
        {
            Pass,
            Fail,
            Error,
            Unchanged
        }

        class TestLogInfo
        {
            public string DataFile;
            public string ElementFullName;
            public int Iteration;
            public string Message;
            public string StackTrace;
        }

        class ReplayItem
        {
            public string MutatorName;
            public string ExpectedStatus;
            public TestLogInfo Sample;
        }

        class ReplayResult
        {
            public bool Reproduced;
            public int Attempts;
            public string ExpectedStatus;
            public string DataFile;
            public string ElementFullName;
            public string MutatorName;
            public string MutatedFilePath;
            public string ReplayMessage;
            public string PittoolCommandOriginal;
            public string PittoolCommandMutated;
            public string OriginalCrackOutput;
            public string MutatedCrackOutput;
        }

        class CrackCommandResult
        {
            public string Command;
            public string Output;
        }

        class MockStrategy : MutationStrategy
        {
            public MockStrategy() : base(new Dictionary<string, Variant>())
            {
                var context = new RunContext();
                context.config = new RunConfiguration();
                Initialize(context, null);
                SeedRandom();
            }

            public override bool UsesRandomSeed => throw new NotImplementedException();

            public override bool IsDeterministic => throw new NotImplementedException();

            public override uint Count => throw new NotImplementedException();

            public override uint Iteration { get; set; } = 0;
        }

        static ConcurrentDictionary<TestInfo, ConcurrentBag<TestResult>> testResults = new ConcurrentDictionary<TestInfo, ConcurrentBag<TestResult>>();

        static ConcurrentDictionary<string, ConcurrentBag<TestLogInfo>> failLogs = new ConcurrentDictionary<string, ConcurrentBag<TestLogInfo>>();

        static ConcurrentDictionary<string, ConcurrentBag<TestLogInfo>> errorLogs = new ConcurrentDictionary<string, ConcurrentBag<TestLogInfo>>();

        static ConcurrentDictionary<string, ConcurrentBag<TestLogInfo>> unchangedLogs = new ConcurrentDictionary<string, ConcurrentBag<TestLogInfo>>();

        static Dictionary<string, int> mutatorTestCounts = new Dictionary<string, int>();

        static readonly List<TestInfo> tests = new List<TestInfo>();

        static readonly ConcurrentDictionary<string, ReplayResult> replayResults = new ConcurrentDictionary<string, ReplayResult>();

        static readonly NLog.Logger NLogger = LogManager.GetCurrentClassLogger();

        static string pitFilePath;

        static string dataModelName;

        static string dataFileFolder;

        static string mutatorFilter = null;

        static void Main(string[] args)
        {
            if (args.Length < 3 || args.Length > 5)
            {
                Console.WriteLine("Usage: Peach.LLM.Validations.Mutator <pitFilePath> <dataFileFolder> <dataModelName> [<testIterations>] [<mutatorFilter>]");
                Console.WriteLine("  mutatorFilter: comma-separated mutator names to test (e.g. \"JsonMutator,XmlMutator\")");
                return;
            }

            ClassLoader.Initialize("./Plugins");

            pitFilePath = args[0];
            dataFileFolder = args[1];
            dataModelName = args[2];

            for (int i = 3; i < args.Length; i++)
            {
                if (int.TryParse(args[i], out int iterations))
                    testIterations = iterations;
                else
                    mutatorFilter = args[i];
            }

            FindMutators();

            if (!string.IsNullOrEmpty(mutatorFilter))
            {
                var filters = new HashSet<string>(
                    mutatorFilter.Split(',')
                        .Select(f => f.Trim())
                        .Where(f => !string.IsNullOrEmpty(f)),
                    StringComparer.OrdinalIgnoreCase);
                mutators.RemoveAll(m => !filters.Contains(m.Name));
            }

            if (!Directory.Exists(dataFileFolder))
            {
                Console.WriteLine($"Data file folder does not exist: {dataFileFolder}");
                return;
            }
            var dataFiles = Directory.GetFiles(dataFileFolder);
            Console.WriteLine("Mutator Test Results:");

            foreach (var dataFile in dataFiles)
            {
                TestSingleFile(dataFile);
                if (mutators.Count <= mutatorTestCounts.Count)
                {
                    break;
                }
            }

            ShowResults();
        }

        static void TestSingleFile(string dataFilePath)
        {
            DataElement root = null;

            try
            {
                root = ParseData(pitFilePath, dataFilePath, dataModelName);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Unable to parse data: {ex.Message}");
                Console.WriteLine(ex.StackTrace);
                return;
            }

            foreach (var elem in root.PreOrderTraverse())
            {
                foreach (var mutatorType in mutators)
                {
                    var supportedDataElementFn = mutatorType.GetMethod("supportedDataElement", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public);
                    if (supportedDataElementFn == null)
                    {
                        Console.WriteLine($"Mutator {mutatorType.FullName} is missing static method 'supportedDataElement'");
                        continue;
                    }
                    bool isSupported = (bool)supportedDataElementFn.Invoke(null, new object[] { elem });
                    if (isSupported)
                    {
                        if (!mutatorTestCounts.ContainsKey(mutatorType.FullName))
                            mutatorTestCounts[mutatorType.FullName] = 0;
                        if (mutatorTestCounts[mutatorType.FullName] >= 1)
                            continue;
                        mutatorTestCounts[mutatorType.FullName]++;
                        tests.Add(new TestInfo()
                        {
                            Element = elem,
                            MutatorType = mutatorType,
                            DataFile = dataFilePath
                        });
                    }
                }
            }

            Test(root);

            tests.Clear();
        }

        static readonly object consoleLock = new object();

        static int testIterations = 100;

        static int replayMaxAttempts = 100;

        static void Test(DataElement root)
        {
            foreach (var test in tests)
            {
                testResults.TryAdd(test, new ConcurrentBag<TestResult>());
            }

            // Warm up cloners: pre-compile all expression trees once to avoid
            // redundant compilation under Parallel.For (the global emit lock in
            // Expression.Compile serializes all threads, causing very low CPU).
            ObjectCopier.Clone(root);
            ObjectCopier.Clone(originalDataModel);

            int totalWork = tests.Count * testIterations;
            var completed = new int[tests.Count];

            Parallel.For(0, totalWork, new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount }, globalIdx =>
            {
                int testIdx = globalIdx / testIterations;
                int iter = globalIdx % testIterations + 1; // 1-based iteration number
                var test = tests[testIdx];
                RunSingleIteration(test, iter, root);
                if (Interlocked.Increment(ref completed[testIdx]) == testIterations)
                    PrintResult(test);
            });
        }

        static void PrintResult(TestInfo test)
        {
            var results = testResults[test];
            int passed = results.Count(result => result == TestResult.Pass);
            int failed = results.Count(result => result == TestResult.Fail);
            int errors = results.Count(result => result == TestResult.Error);
            int unchanged = results.Count(result => result == TestResult.Unchanged);
            bool success = errors == 0 && passed > 0;
            lock (consoleLock)
            {
                WriteColored(success ? "[P]" : "[N]", success ? ConsoleColor.Green : ConsoleColor.Red);
                Console.WriteLine($" {test.MutatorType.Name} TOTAL={results.Count} PASS={passed} FAIL={failed} ERROR={errors} UNCHANGED={unchanged}");
            }
        }

        static void RunSingleIteration(TestInfo test, int iteration, DataElement root)
        {
            var testResultList = testResults[test];

            var rootClone = ObjectCopier.Clone(root) as DM;
            rootClone.dom = dom;
            var elem = rootClone.find(test.Element.fullName);
            if (!(Activator.CreateInstance(test.MutatorType, new object[] { elem }) is LLMMutator mutator))
            {
                var mutatorName = test.MutatorType.Name;
                var logs = errorLogs.GetOrAdd(mutatorName, _ => new ConcurrentBag<TestLogInfo>());
                logs.Add(new TestLogInfo
                {
                    DataFile = test.DataFile,
                    ElementFullName = elem.fullName,
                    Iteration = iteration,
                    Message = $"Failed to create mutator of type {test.MutatorType.FullName}",
                    StackTrace = null
                });
                testResultList.Add(TestResult.Error);
                return;
            }
            mutator.context = new MockStrategy();
            BitwiseStream v;
            byte[] originalBytes;
            long originalLengthBits;
            try
            {
                var originalValue = rootClone.Value;
                originalLengthBits = originalValue.LengthBits;
                originalBytes = ReadSerializedBytes(originalValue);
                mutator.randomMutation(elem);
                v = rootClone.Value;
            }
            catch (Exception ex)
            {
                var mutatorName = test.MutatorType.Name;
                var logs = errorLogs.GetOrAdd(mutatorName, _ => new ConcurrentBag<TestLogInfo>());
                logs.Add(new TestLogInfo
                {
                    DataFile = test.DataFile,
                    ElementFullName = elem.fullName,
                    Iteration = iteration,
                    Message = ex.Message,
                    StackTrace = ex.StackTrace
                });
                testResultList.Add(TestResult.Error);
                return;
            }
            try
            {
                var dataModelClone = ObjectCopier.Clone(originalDataModel);
                dataModelClone.dom = dom;
                CrackFully(dataModelClone, v);
                if (v.LengthBits == originalLengthBits && originalBytes.SequenceEqual(ReadSerializedBytes(v)))
                {
                    var logs = unchangedLogs.GetOrAdd(test.MutatorType.Name, _ => new ConcurrentBag<TestLogInfo>());
                    logs.Add(new TestLogInfo
                    {
                        DataFile = test.DataFile,
                        ElementFullName = test.Element.fullName,
                        Iteration = iteration,
                        Message = "Serialized packet is unchanged after mutation."
                    });
                    testResultList.Add(TestResult.Unchanged);
                }
                else
                {
                    testResultList.Add(TestResult.Pass);
                }
            }
            catch (Exception ex)
            {
                var mutatorName = test.MutatorType.Name;
                var logs = failLogs.GetOrAdd(mutatorName, _ => new ConcurrentBag<TestLogInfo>());
                logs.Add(new TestLogInfo
                {
                    DataFile = test.DataFile,
                    ElementFullName = elem.fullName,
                    Iteration = iteration,
                    Message = ex.Message,
                    StackTrace = ex.StackTrace
                });
                testResultList.Add(TestResult.Fail);
            }
        }

        static byte[] ReadSerializedBytes(BitwiseStream value)
        {
            var position = value.PositionBits;
            try
            {
                value.SeekBits(0, SeekOrigin.Begin);
                using var buffer = new MemoryStream();
                value.CopyTo(buffer);
                return buffer.ToArray();
            }
            finally
            {
                value.SeekBits(position, SeekOrigin.Begin);
            }
        }

        // Use the same complete-consumption rule in validation and replay.
        static void CrackFully(DM model, BitwiseStream value)
        {
            var position = value.PositionBits;
            using var input = new BitStream();
            try
            {
                value.SeekBits(0, SeekOrigin.Begin);
                value.CopyTo(input);
            }
            finally
            {
                value.SeekBits(position, SeekOrigin.Begin);
            }
            input.SeekBits(0, SeekOrigin.Begin);
            new DataCracker().CrackData(model, input);
            if (input.PositionBits != input.LengthBits)
            {
                var remaining = input.LengthBits - input.PositionBits;
                throw new InvalidDataException(
                    $"Re-crack did not consume the entire packet: {remaining} bits remain "
                    + $"({remaining / 8} whole bytes); consumed {input.PositionBits}/{input.LengthBits} bits.");
            }
        }

        static void ShowResults()
        {
            ReplayIssues();
            WriteIssueLogs();

            foreach (var t in mutators)
            {
                if (!mutatorTestCounts.ContainsKey(t.FullName))
                {
                    WriteColored("[-]", ConsoleColor.Blue);
                    Console.WriteLine($" {t.Name}");
                }
            }
        }

        static void WriteIssueLogs()
        {
            foreach (var mutator in mutators)
            {
                var mutatorName = mutator.Name;
                var safeMutatorName = SanitizeFileName(mutatorName);
                var failFilePath = Path.Combine("fail", $"{safeMutatorName}.log");
                var errorFilePath = Path.Combine("error", $"{safeMutatorName}.log");
                var unchangedFilePath = Path.Combine("unchanged", $"{safeMutatorName}.log");

                if (failLogs.TryGetValue(mutatorName, out var failEntries) && failEntries.Count > 0)
                {
                    replayResults.TryGetValue(GetReplayKey(mutatorName, "FAIL"), out var failReplayResult);
                    WriteLogFileWithNLog(failFilePath, FormatLogContent(mutatorName, "FAIL", failEntries, failReplayResult));
                }
                else if (File.Exists(failFilePath))
                {
                    File.Delete(failFilePath);
                }

                if (errorLogs.TryGetValue(mutatorName, out var errorEntries) && errorEntries.Count > 0)
                {
                    replayResults.TryGetValue(GetReplayKey(mutatorName, "ERROR"), out var errorReplayResult);
                    WriteLogFileWithNLog(errorFilePath, FormatLogContent(mutatorName, "ERROR", errorEntries, errorReplayResult));
                }
                else if (File.Exists(errorFilePath))
                {
                    File.Delete(errorFilePath);
                }

                if (unchangedLogs.TryGetValue(mutatorName, out var unchangedEntries) && unchangedEntries.Count > 0)
                {
                    replayResults.TryGetValue(GetReplayKey(mutatorName, "UNCHANGED"), out var unchangedReplayResult);
                    WriteLogFileWithNLog(unchangedFilePath, FormatLogContent(mutatorName, "UNCHANGED", unchangedEntries, unchangedReplayResult));
                }
                else if (File.Exists(unchangedFilePath))
                {
                    File.Delete(unchangedFilePath);
                }
            }

            LogManager.Flush();
        }

        static void WriteLogFileWithNLog(string filePath, string content)
        {
            var dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            LogManager.Configuration.Variables["logFileName"] = filePath;
            LogManager.ReconfigExistingLoggers();

            if (File.Exists(filePath))
            {
                File.Delete(filePath);
            }

            NLogger.Info(content);
        }

        static string FormatLogContent(string mutatorName, string status, IEnumerable<TestLogInfo> entries, ReplayResult replayResult)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"Mutator: {mutatorName}");
            sb.AppendLine($"Status: {status}");
            sb.AppendLine($"Count: {entries.Count()}");
            sb.AppendLine();

            if (replayResult != null)
            {
                sb.AppendLine("Replay:");
                sb.AppendLine($"ExpectedStatus: {replayResult.ExpectedStatus}");
                sb.AppendLine($"Reproduced: {replayResult.Reproduced}");
                sb.AppendLine($"Attempts: {replayResult.Attempts}");
                sb.AppendLine($"DataFile: {replayResult.DataFile}");
                sb.AppendLine($"Element: {replayResult.ElementFullName}");
                sb.AppendLine($"Mutator: {replayResult.MutatorName}");
                if (!string.IsNullOrEmpty(replayResult.MutatedFilePath))
                {
                    sb.AppendLine($"MutatedFile: {replayResult.MutatedFilePath}");
                }
                if (!string.IsNullOrEmpty(replayResult.ReplayMessage))
                {
                    sb.AppendLine($"ReplayMessage: {replayResult.ReplayMessage}");
                }
                if (!string.IsNullOrEmpty(replayResult.PittoolCommandOriginal))
                {
                    sb.AppendLine($"OriginalCrackCommand: {replayResult.PittoolCommandOriginal}");
                }
                if (!string.IsNullOrEmpty(replayResult.OriginalCrackOutput))
                {
                    sb.AppendLine("OriginalCrackOutput:");
                    sb.AppendLine(replayResult.OriginalCrackOutput);
                }
                if (!string.IsNullOrEmpty(replayResult.PittoolCommandMutated))
                {
                    sb.AppendLine($"MutatedCrackCommand: {replayResult.PittoolCommandMutated}");
                }
                if (!string.IsNullOrEmpty(replayResult.MutatedCrackOutput))
                {
                    sb.AppendLine("MutatedCrackOutput:");
                    sb.AppendLine(replayResult.MutatedCrackOutput);
                }
                sb.AppendLine(new string('=', 80));
            }
            else
            {
                sb.AppendLine("Replay:");
                sb.AppendLine("No replay result available.");
                sb.AppendLine(new string('=', 80));
            }

            foreach (var entry in entries.OrderBy(e => e.DataFile, StringComparer.Ordinal)
                .ThenBy(e => e.ElementFullName, StringComparer.Ordinal).ThenBy(e => e.Iteration))
            {
                sb.AppendLine($"DataFile: {entry.DataFile}");
                sb.AppendLine($"Element: {entry.ElementFullName}");
                sb.AppendLine($"Iteration: {entry.Iteration}");
                sb.AppendLine($"Message: {entry.Message}");
                if (!string.IsNullOrEmpty(entry.StackTrace))
                    sb.AppendLine(entry.StackTrace);
                sb.AppendLine();
            }

            return sb.ToString();
        }

        static void ReplayIssues()
        {
            replayResults.Clear();

            // Ensure dom / originalDataModel are loaded (lazy, once)
            if (dom == null || originalDataModel == null)
            {
                var firstFile = Directory.GetFiles(dataFileFolder).FirstOrDefault();
                if (firstFile != null)
                    ParseData(pitFilePath, firstFile, dataModelName);
            }

            // Collect all replay work items
            var replayItems = new List<ReplayItem>();

            foreach (var kvp in failLogs)
            {
                var sample = kvp.Value
                    .OrderBy(e => e.DataFile, StringComparer.Ordinal)
                    .ThenBy(e => e.ElementFullName, StringComparer.Ordinal)
                    .ThenBy(e => e.Iteration)
                    .FirstOrDefault();
                if (sample != null)
                    replayItems.Add(new ReplayItem { MutatorName = kvp.Key, ExpectedStatus = "FAIL", Sample = sample });
            }

            foreach (var kvp in errorLogs)
            {
                var sample = kvp.Value
                    .OrderBy(e => e.DataFile, StringComparer.Ordinal)
                    .ThenBy(e => e.ElementFullName, StringComparer.Ordinal)
                    .ThenBy(e => e.Iteration)
                    .FirstOrDefault();
                if (sample != null)
                    replayItems.Add(new ReplayItem { MutatorName = kvp.Key, ExpectedStatus = "ERROR", Sample = sample });
            }

            foreach (var kvp in unchangedLogs)
            {
                var sample = kvp.Value
                    .OrderBy(e => e.DataFile, StringComparer.Ordinal)
                    .ThenBy(e => e.ElementFullName, StringComparer.Ordinal)
                    .ThenBy(e => e.Iteration)
                    .FirstOrDefault();
                if (sample != null)
                    replayItems.Add(new ReplayItem { MutatorName = kvp.Key, ExpectedStatus = "UNCHANGED", Sample = sample });
            }

            if (replayItems.Count == 0)
                return;

            // Warm up cloners in case test phase didn't already
            if (originalDataModel != null)
                ObjectCopier.Clone(originalDataModel);

            Parallel.ForEach(replayItems, new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount }, item =>
            {
                var result = ReplaySingleIssue(item.MutatorName, item.ExpectedStatus, item.Sample);
                replayResults[GetReplayKey(item.MutatorName, item.ExpectedStatus)] = result;
            });
        }

        static string GetReplayKey(string mutatorName, string status)
        {
            return string.Format("{0}|{1}", mutatorName, status);
        }

        static ReplayResult ReplaySingleIssue(string mutatorName, string expectedStatus, TestLogInfo sample)
        {
            var result = new ReplayResult
            {
                Reproduced = false,
                Attempts = 0,
                ExpectedStatus = expectedStatus,
                DataFile = sample.DataFile,
                ElementFullName = sample.ElementFullName,
                MutatorName = mutatorName,
                ReplayMessage = "No replay attempts performed."
            };

            if (!File.Exists(sample.DataFile))
            {
                result.ReplayMessage = "Replay skipped: data file does not exist.";
                return result;
            }

            var mutatorType = mutators.FirstOrDefault(m => m.Name == mutatorName);
            if (mutatorType == null)
            {
                result.ReplayMessage = "Replay skipped: mutator type not found.";
                return result;
            }

            DataElement replayRoot;
            try
            {
                replayRoot = CrackDataFile(sample.DataFile);
            }
            catch (Exception ex)
            {
                result.ReplayMessage = string.Format("Replay skipped: unable to parse seed file. {0}", ex.Message);
                return result;
            }

            var tempRoot = Path.Combine(Path.GetTempPath(), "peach-mutator-replay", expectedStatus.ToLowerInvariant());
            Directory.CreateDirectory(tempRoot);

            var attempts = Math.Max(replayMaxAttempts, testIterations);

            for (int i = 1; i <= attempts; i++)
            {
                result.Attempts = i;

                var rootClone = ObjectCopier.Clone(replayRoot) as DM;
                rootClone.dom = dom;

                var elem = rootClone.find(sample.ElementFullName);
                if (elem == null)
                {
                    result.ReplayMessage = "Replay failed: target element not found in cloned model.";
                    return result;
                }

                if (!(Activator.CreateInstance(mutatorType, new object[] { elem }) is LLMMutator mutator))
                {
                    if (expectedStatus == "ERROR")
                    {
                        result.Reproduced = true;
                        result.ReplayMessage = "Replay reproduced mutator creation error.";
                        return result;
                    }

                    continue;
                }

                mutator.context = new MockStrategy();
                BitwiseStream v = null;
                byte[] originalBytes;
                long originalLengthBits;

                try
                {
                    var originalValue = rootClone.Value;
                    originalLengthBits = originalValue.LengthBits;
                    originalBytes = ReadSerializedBytes(originalValue);
                    mutator.randomMutation(elem);
                    v = rootClone.Value;
                }
                catch (Exception ex)
                {
                    if (expectedStatus == "ERROR")
                    {
                        var mutatedFile = BuildReplayTempFilePath(tempRoot, mutatorName, sample.DataFile, i);
                        TryWriteMutatedFile(v, mutatedFile);

                        result.Reproduced = true;
                        result.MutatedFilePath = mutatedFile;
                        result.ReplayMessage = string.Format("Replay reproduced mutation error: {0}", ex.Message);
                        FillCrackDetails(result, sample.DataFile, mutatedFile);
                        return result;
                    }

                    continue;
                }

                var mutatedPath = BuildReplayTempFilePath(tempRoot, mutatorName, sample.DataFile, i);
                TryWriteMutatedFile(v, mutatedPath);

                try
                {
                    var dmClone = ObjectCopier.Clone(originalDataModel);
                    dmClone.dom = dom;
                    CrackFully(dmClone, v);
                    if (expectedStatus == "UNCHANGED" && v.LengthBits == originalLengthBits
                        && originalBytes.SequenceEqual(ReadSerializedBytes(v)))
                    {
                        result.Reproduced = true;
                        result.MutatedFilePath = mutatedPath;
                        result.ReplayMessage = "Replay reproduced unchanged serialized packet.";
                        FillCrackDetails(result, sample.DataFile, mutatedPath);
                        return result;
                    }
                }
                catch (Exception ex)
                {
                    if (expectedStatus == "FAIL")
                    {
                        result.Reproduced = true;
                        result.MutatedFilePath = mutatedPath;
                        result.ReplayMessage = string.Format("Replay reproduced re-crack failure: {0}", ex.Message);
                        FillCrackDetails(result, sample.DataFile, mutatedPath);
                        return result;
                    }
                }
            }

            result.ReplayMessage = "Replay could not reproduce the same outcome within max attempts.";
            return result;
        }

        static string BuildReplayTempFilePath(string tempRoot, string mutatorName, string seedFilePath, int attempt)
        {
            var safeMutatorName = SanitizeFileName(mutatorName);
            var seedFileName = SanitizeFileName(Path.GetFileName(seedFilePath));
            return Path.Combine(tempRoot, string.Format("{0}_{1}_attempt{2:000}.raw", safeMutatorName, seedFileName, attempt));
        }

        static void TryWriteMutatedFile(BitwiseStream data, string filePath)
        {
            if (data == null)
                return;
            var position = data.PositionBits;
            try
            {
                data.SeekBits(0, SeekOrigin.Begin);
                using (var fs = new FileStream(filePath, FileMode.Create, FileAccess.Write, FileShare.Read))
                {
                    data.CopyTo(fs);
                }
            }
            finally
            {
                data.SeekBits(position, SeekOrigin.Begin);
            }
        }

        static void FillCrackDetails(ReplayResult result, string originalFilePath, string mutatedFilePath)
        {
            var original = RunPittoolCrack(originalFilePath);
            result.PittoolCommandOriginal = original.Command;
            result.OriginalCrackOutput = original.Output;

            if (!string.IsNullOrEmpty(mutatedFilePath) && File.Exists(mutatedFilePath))
            {
                var mutated = RunPittoolCrack(mutatedFilePath);
                result.PittoolCommandMutated = mutated.Command;
                result.MutatedCrackOutput = mutated.Output;
            }
        }

        static CrackCommandResult RunPittoolCrack(string sampleFilePath)
        {
            var commandText = string.Format("./pittool crack -v \"{0}\" \"{1}\" \"{2}\"", pitFilePath, dataModelName, sampleFilePath);

            var psi = new ProcessStartInfo
            {
                FileName = "./pittool",
                Arguments = string.Format("crack -v \"{0}\" \"{1}\" \"{2}\"", pitFilePath, dataModelName, sampleFilePath),
                WorkingDirectory = Environment.CurrentDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            try
            {
                using (var process = System.Diagnostics.Process.Start(psi))
                {
                    // Read stdout and stderr concurrently to avoid pipe-buffer deadlock
                    var stdoutTcs = new System.Threading.Tasks.TaskCompletionSource<string>();
                    var stderrTcs = new System.Threading.Tasks.TaskCompletionSource<string>();
                    System.Threading.ThreadPool.QueueUserWorkItem(_ =>
                    {
                        try { stdoutTcs.SetResult(process.StandardOutput.ReadToEnd()); }
                        catch (Exception ex) { stdoutTcs.SetException(ex); }
                    });
                    System.Threading.ThreadPool.QueueUserWorkItem(_ =>
                    {
                        try { stderrTcs.SetResult(process.StandardError.ReadToEnd()); }
                        catch (Exception ex) { stderrTcs.SetException(ex); }
                    });

                    bool finished = process.WaitForExit(30000);
                    if (!finished)
                    {
                        process.Kill();
                        return new CrackCommandResult
                        {
                            Command = commandText,
                            Output = "pittool crack timed out after 30s."
                        };
                    }

                    var stdout = stdoutTcs.Task.Result;
                    var stderr = stderrTcs.Task.Result;

                    var output = new StringBuilder();
                    output.AppendLine(string.Format("ExitCode: {0}", process.ExitCode));
                    if (!string.IsNullOrEmpty(stdout))
                        output.AppendLine(stdout);
                    if (!string.IsNullOrEmpty(stderr))
                        output.AppendLine(stderr);
                    return new CrackCommandResult
                    {
                        Command = commandText,
                        Output = output.ToString()
                    };
                }
            }
            catch (Exception ex)
            {
                return new CrackCommandResult
                {
                    Command = commandText,
                    Output = string.Format("Failed to run pittool crack: {0}", ex)
                };
            }
        }

        static string SanitizeFileName(string name)
        {
            var invalidChars = Path.GetInvalidFileNameChars();
            var chars = name.Select(ch => invalidChars.Contains(ch) ? '_' : ch).ToArray();
            return new string(chars);
        }

        static void WriteColored(string message, ConsoleColor color)
        {
            var originalColor = Console.ForegroundColor;
            Console.ForegroundColor = color;
            Console.Write(message);
            Console.ForegroundColor = originalColor;
        }

        static void FindMutators()
        {
            var assemblies = AppDomain.CurrentDomain.GetAssemblies();
            var allTypes = new List<Type>();

            foreach (var assembly in assemblies)
            {
                try
                {
                    allTypes.AddRange(assembly.GetTypes());
                }
                catch (ReflectionTypeLoadException ex)
                {
                    allTypes.AddRange(ex.Types.Where(t => t != null));
                }
                catch
                {
                    // Ignore assemblies that cannot be reflected.
                }
            }

            var m = allTypes
                .Where(t => t.IsClass && !t.IsAbstract && t.IsSubclassOf(typeof(LLMMutator)));

            mutators.AddRange(m);
            var unique = mutators.Distinct().ToList();
            mutators.Clear();
            mutators.AddRange(unique);
            mutators.Sort((a, b) => a.Name.CompareTo(b.Name));
        }

        static DataElement CrackDataFile(string dataFile)
        {
            if (!dom.dataModels.Contains(dataModelName))
            {
                throw new Exception($"Failed to find DataModel '{dataModelName}' in Pit File.");
            }
            DM dataModel = dom.dataModels[dataModelName];

            if (!File.Exists(dataFile))
            {
                throw new FileNotFoundException($"Failed to find file : {dataFile}");
            }

            byte[] fileBytes = File.ReadAllBytes(dataFile);
            var dataStream = new BitStream(fileBytes);

            var crackedModel = ObjectCopier.Clone(dataModel);
            crackedModel.dom = dom;

            if (originalDataModel == null)
            {
                originalDataModel = dataModel;
                originalDataModel.dom = dom;
            }

            var cracker = new DataCracker();
            cracker.CrackData(crackedModel, dataStream);

            return crackedModel;
        }

        static DataElement ParseData(string pitFile, string dataFile, string modelName)
        {
            var parser = new ProPitParser(null, null, pitFile);

            var parserArgs = new Dictionary<string, object>();

            dom = parser.asParser(parserArgs, pitFile);


            if (!dom.dataModels.Contains(modelName))
            {
                throw new Exception($"Failed to find DataModel '{modelName}' in Pit File.");
            }
            DM dataModel = dom.dataModels[modelName];

            if (!File.Exists(dataFile))
            {
                throw new FileNotFoundException($"Failed to find file : {dataFile}");
            }

            byte[] fileBytes = File.ReadAllBytes(dataFile);
            var dataStream = new BitStream(fileBytes);

            var crackedModel = ObjectCopier.Clone(dataModel);
            crackedModel.dom = dom;

            originalDataModel = dataModel;
            originalDataModel.dom = dom;

            var cracker = new DataCracker();

            cracker.CrackData(crackedModel, dataStream);

            return crackedModel;
        }
    }
}
