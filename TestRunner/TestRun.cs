using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime;
using System.Threading.Tasks;

using LinqToDB;
using LinqToDB.Data;
using LinqToDB.DataProvider.SQLite;
using LinqToDB.Expressions;

namespace TestRunner
{
	using DataModel;
	using Tools;

	public class TestRunner
	{
		const string DatabaseVersion = "1";

		/// <summary>
		/// Timed repetitions of every test and provider in one process. The test's repeat count is split into
		/// batches of <c>max(1, Repeat / Repetitions)</c> calls; each batch is one timed sample. Before each sample the
		/// same method runs with zero calls, which times what it does around its loop (creating and disposing a context or
		/// connection that the calls share). The stored time is (median sample − median zero-call time) × Repeat / batch
		/// + median zero-call time: the work of the full repeat count plus one such fixed cost, as one timed run of the
		/// full repeat count had it. A test with fewer calls than repetitions runs one call per sample, so it does more
		/// work than before. At least 1.
		/// </summary>
		public static int Repetitions { get; set; } = 15;

		/// <summary>
		/// Untimed batches each provider runs before its first timed sample, at least this many and then until
		/// <see cref="WarmupTime"/> has passed. Zero: no warmup at all.
		/// </summary>
		public static int WarmupRuns { get; set; } = 2;

		/// <summary>
		/// After <see cref="WarmupRuns"/>, warmup goes on with the same batch until it has run for at least this long,
		/// so tiered JIT has promoted the hot paths (it needs 30 calls and a 100 ms quiet period) and caches, pools and
		/// dynamic PGO have settled before the timed samples. There is no count limit.
		/// </summary>
		public static TimeSpan WarmupTime { get; set; } = TimeSpan.FromSeconds(1);

		/// <summary>
		/// Marks how the stored times were measured; recorded with every run as "Measurement format". Runs without the
		/// item (format 1) timed one full repeat per provider and process, so their absolute times differ from these.
		/// </summary>
		public const string MeasurementFormat = "2";

		/// <summary>
		/// When set, only the test group with this name runs.
		/// </summary>
		public static string? GroupFilter { get; set; }

		/// <summary>
		/// The folder that holds <c>Result.sqlite</c> and the <c>&lt;platform&gt;.&lt;group&gt;.txt</c> tables. Null: the
		/// <c>Result</c> folder found above the runner's binaries.
		/// </summary>
		public static string? ResultDirectory { get; set; }

		/// <summary>
		/// The folder the results go to: <see cref="ResultDirectory"/>, or the <c>Result</c> folder above <paramref name="assemblyFolder"/>.
		/// </summary>
		public static string FindResultDirectory(string assemblyFolder)
		{
			if (!string.IsNullOrEmpty(ResultDirectory))
			{
				Directory.CreateDirectory(ResultDirectory);

				return ResultDirectory!;
			}

			var basePath = assemblyFolder;

			while (!Directory.Exists(Path.Combine(basePath, "Result")))
				basePath = Path.GetDirectoryName(basePath)!;

			return Path.Combine(basePath, "Result");
		}

		/// <summary>
		/// When set, <see cref="RunTests{T}(string,string,IEnumerable{T},Action{T},Test{T}[])"/> only records
		/// the group name in <see cref="KnownGroups"/> and runs nothing.
		/// </summary>
		public static bool ListOnly { get; set; }

		/// <summary>
		/// Names of the test groups seen so far, in plan order.
		/// </summary>
		public static List<string> KnownGroups { get; } = new List<string>();

		/// <summary>
		/// How providers take turns inside a process; recorded with every run.
		/// </summary>
		public const string ProviderOrder = "declaration order; samples interleaved across providers: repetition r starts at provider r / 2, forward on even r, backward on odd r";

		sealed class Measurement<T>
		{
			public Measurement(T provider)
			{
				Provider = provider;
			}

			public T          Provider  { get; }
			public List<long> Samples   { get; } = new List<long>();
			public List<long> ZeroCalls { get; } = new List<long>();
			public TimeSpan   Time      { get; set; }
		}

		public static void RunTests<T>(string platform, string testName, IEnumerable<T> testProviders, Test<T>[] testMethods)
			where T : class, ITests
		{
			RunTests(platform, testName, testProviders, p => {}, testMethods);
		}

		public static void RunTests<T>(string platform, string testName, IEnumerable<T> providers, Action<T> action, Test<T>[] testMethods)
			where T : class, ITests
		{
			if (!KnownGroups.Contains(testName))
				KnownGroups.Add(testName);

			if (ListOnly)
				return;

			if (GroupFilter != null && !string.Equals(GroupFilter, testName, StringComparison.OrdinalIgnoreCase))
				return;

			Console.WriteLine($"Testing {testName}...");

			// A fixed order: a random one (as before) changed between processes and added to their spread.
			var testProviders = providers.ToArray();

			var tests = testMethods.Select(m =>
			{
				Console.Write($"{m.Name} / {m.Repeat} ");

				if (m.Take > 0)
					Console.Write($"/ {m.Take} ");

				var func        = m.Func;
				var repetitions = Math.Max(1, Repetitions);
				var batch       = Math.Max(1, m.Repeat / repetitions);
				var take        = m.Take ?? -1;

				// Warmup of every provider first; a provider whose test returns false does not support it and is left out.
				var measured = new List<Measurement<T>>();

				foreach (var p in testProviders)
				{
					p.SetUp();
					action(p);

					var warmup    = Stopwatch.StartNew();
					var supported = true;

					for (var run = 0; WarmupRuns > 0 && (run < WarmupRuns || warmup.Elapsed < WarmupTime); run++)
					{
						if (func(p)(new Stopwatch(), batch, take) == false)
						{
							supported = false;
							break;
						}
					}

					if (supported)
						measured.Add(new Measurement<T>(p));
					else
					{
						Console.Write(' ');
						p.TearDown();
					}
				}

				// Timed samples, interleaved: repetition r runs every provider once, so a slow phase of the machine hits all
				// providers alike. It starts at provider r / 2 and goes forward on even and backward on odd repetitions, so
				// each provider follows both of its neighbours and starts some repetitions.
				var failed = new HashSet<Measurement<T>>();

				for (var r = 0; r < repetitions; r++)
				{
					for (var k = 0; k < measured.Count; k++)
					{
						var offset = r % 2 == 0 ? k : measured.Count - 1 - k;
						var item   = measured[(r / 2 + offset) % measured.Count];

						if (failed.Contains(item))
							continue;

						GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
						GC.Collect();
						GC.WaitForPendingFinalizers();
						GC.Collect();

						// Stopwatch.ElapsedTicks counts Stopwatch.Frequency ticks, which is 10 MHz on Windows
						// but 1 GHz on Linux; Elapsed is a TimeSpan everywhere.
						var zeroCalls = new Stopwatch();
						var stopwatch = new Stopwatch();

						if (func(item.Provider)(zeroCalls, 0, take) == false || func(item.Provider)(stopwatch, batch, take) == false)
						{
							// A provider that fails in a timed run is left out of this test.
							Console.Write('x');
							failed.Add(item);
							continue;
						}

						item.ZeroCalls.Add(zeroCalls.Elapsed.Ticks);
						item.Samples.  Add(stopwatch.Elapsed.Ticks);
					}

					Console.Write('.');
				}

				foreach (var item in measured)
				{
					item.Provider.TearDown();

					if (item.Samples.Count > 0)
					{
						var sample    = Median(item.Samples);
						var fixedCost = Median(item.ZeroCalls);
						var work      = sample - fixedCost;

						// The zero-call time can exceed a short sample by noise; then the sample is scaled as it is.
						var ticks = work > 0 ? work * m.Repeat / batch + fixedCost : sample * m.Repeat / batch;

						item.Time = TimeSpan.FromTicks((long)Math.Round(ticks));
					}
				}

				Console.WriteLine();

				var watch = measured
					.Where(item => !failed.Contains(item) && item.Samples.Count > 0)
					.Select(item => new { time = item.Time, p = item.Provider, item.Samples, item.ZeroCalls, Batch = batch })
					.ToArray();

				return new { Test = m.Name, m.Repeat, m.Take, Stopwatch = watch, };
			})
			.ToArray();

			Console.WriteLine("Storing results...");

			using (var db = new DataConnection("Result"))
			{
				var id = db.GetTable<TestRun>()
						.Value(t => t.Platform,  platform)
						.Value(t => t.Name,      testName)
						.Value(t => t.CreatedOn, () => Sql.CurrentTimestamp)
					.InsertWithInt32Identity();

				foreach (var item in RunEnvironment.GetAll())
				{
					db.GetTable<TestRunInfo>()
							.Value(t => t.TestRunID, id)
							.Value(t => t.Name,      item.Key)
							.Value(t => t.Value,     item.Value)
						.Insert();
				}

				foreach (var test in tests)
				{
					var mid = db.GetTable<TestMethod>()
							.Value(t => t.TestRunID, id)
							.Value(t => t.Name,      test.Test)
							.Value(t => t.Repeat,    test.Repeat)
							.Value(t => t.Take,      test.Take)
							.Value(t => t.CreatedOn, () => Sql.CurrentTimestamp)
						.InsertWithInt32Identity();

					foreach (var watch in test.Stopwatch)
					{
						var sid = db.GetTable<TestStopwatch>()
								.Value(t => t.TestMethodID, mid)
								.Value(t => t.Time,         watch.time)
								.Value(t => t.Ticks,        watch.time.Ticks)
								.Value(t => t.Provider,     watch.p.Name)
								.Value(t => t.CreatedOn,    () => Sql.CurrentTimestamp)
							.InsertWithInt32Identity();

						for (var i = 0; i < watch.Samples.Count; i++)
						{
							db.GetTable<TestSample>()
									.Value(t => t.TestStopwatchID, sid)
									.Value(t => t.Sample,          i)
									.Value(t => t.BatchSize,       watch.Batch)
									.Value(t => t.Ticks,           watch.Samples[i])
								.Insert();

							db.GetTable<TestSample>()
									.Value(t => t.TestStopwatchID, sid)
									.Value(t => t.Sample,          i)
									.Value(t => t.BatchSize,       0)
									.Value(t => t.Ticks,           watch.ZeroCalls[i])
								.Insert();
						}
					}
				}

				/*
				var list =
				(
					from r in db.GetTable<TestRun>()
					join m in db.GetTable<TestMethod>()    on r.ID equals m.TestRunID
					join s in db.GetTable<TestStopwatch>() on m.ID equals s.TestMethodID
					select new { r, m, s}
				)
				.AsEnumerable()
				.GroupBy(r => new
				{
					r.r.Platform, GroupName = r.r.Name, TestName = r.m.Name, r.m.Repeat, r.m.Take, r.s.Provider
				})
				.Select (g =>
				{
					var count = g.Count();
					var ts    = g.Select(w => w.s.Ticks).OrderBy(t => t).ToList();

					var ticks =
						count ==  1 ? ts[0] :
						count ==  2 ? (long)ts.Average(t => t) :
						count <=  5 ? (long)ts.Skip(1).Take(count - 2).Average(t => t) :
						count <= 10 ? (long)ts.Skip(2).Take(count - 4).Average(t => t) :
						              (long)ts.Skip(count / 5).Take(count - count / 5 * 2).Average(t => t);

					return new TestResult
					{
						Platform  = g.Key.Platform,
						GroupName = g.Key.GroupName,
						TestName  = g.Key.TestName,
						Repeat    = g.Key.Repeat,
						Take      = g.Key.Take,
						TestDescription = g.Key.Take == null ? $"{g.Key.TestName}({g.Key.Repeat})" : $"{g.Key.TestName}({g.Key.Repeat}/{g.Key.Take})",
						Provider  = g.Key.Provider,
						Ticks     = ticks,
						Time      = new TimeSpan(ticks),
						CreatedOn = DateTime.Now
					};
				})
				.ToList();

				db.GetTable<TestResult>().Truncate();
				db.GetTable<TestResult>().BulkCopy(list);
				*/
			}

			var res = tests.Select(t =>
			{
				var dic = new Dictionary<string,object>
				{
					["Test"]   = t.Test,
					["Repeat"] = t.Repeat,
					["Take"]   = t.Take,
				};

				foreach (var w in
					from w in t.Stopwatch
					orderby w.time.Ticks
					select w)
				{
					dic.Add(w.p.Name, w.time);
				}

				return dic;
			})
			.ToArray();

			var results = res.ToDiagnosticString();

			Console.WriteLine();
			Console.WriteLine(testName);
			Console.WriteLine(results);

			var filePath = Path.Combine(FindResultDirectory(Path.GetDirectoryName(typeof(TestRunner).Assembly.Location)!), $"{platform}.{testName}.txt");

			File.WriteAllText(filePath, results);

			Console.WriteLine(filePath);
			Console.WriteLine();
		}

		static double Median(List<long> values)
		{
			var sorted = values.OrderBy(t => t).ToList();
			var n      = sorted.Count;

			return n % 2 == 1 ? sorted[n / 2] : (sorted[n / 2 - 1] + sorted[n / 2]) / 2.0;
		}

		public static Test<T> CreateTest<T>(Expression<Func<T,Func<Stopwatch,int,bool>>> func, int repeat)
		{
			var cfunc = func.Compile();

			return new
			(
				Func   : p => (sw,r,t) => cfunc(p)(sw, r),
				Name   : ((MethodInfo)((ConstantExpression)func.Body
					.Find(0, static (_,e) => e is ConstantExpression { Value: MethodInfo })!).Value!).Name,
				Repeat : repeat,
				Take   : null
			);
		}

		public static Test<T> CreateTest<T>(Expression<Func<T,Func<Stopwatch,int,int,bool>>> func, int repeat, int take = -1)
		{
			return new
			(
				Func   : func.Compile(),
				Name   : ((MethodInfo)((ConstantExpression)func.Body
					.Find(0, static (_,e) => e is ConstantExpression { Value: MethodInfo })!).Value!).Name,
				Repeat : repeat,
				Take   : take > 0 ? take : (int?)null
			);
		}

		public static Test<T> CreateTest<T>(Expression<Func<T,Func<Stopwatch,int,int,int,bool>>> func, int repeat, int take, int parm)
		{
			var cfunc = func.Compile();
			var name  = ((MethodInfo)((ConstantExpression)func.Body
				.Find(0, (_,e) => e is ConstantExpression { Value: MethodInfo })!).Value!).Name;

			return new
			(
				Func   : p => (sw,r,t) => cfunc(p)(sw, r, t, parm),
				Name   : $"{name}({parm})",
				Repeat : repeat,
				Take   : take > 0 ? take : (int?)null
			);
		}

		public static Test<T> CreateTest<T>(Expression<Func<T,Func<Stopwatch,int,int,Task<bool>>>> func, int repeat, int take = -1)
		{
			var cfunc = func.Compile();
			var name  = ((MethodInfo)((ConstantExpression)func.Body
				.Find(0, (_,e) => e is ConstantExpression { Value: MethodInfo })!).Value!).Name;

			return new
			(
				Func   : p => (sw,r,t) => cfunc(p)(sw, r, t).Result,
				Name   : name.Replace("Async", ""),
				Repeat : repeat,
				Take   : take > 0 ? take : (int?)null
			);
		}

		/// <summary>
		/// Opens or creates <c>Result.sqlite</c> in <paramref name="resultFolder"/>.
		/// An existing file is never deleted or replaced: if it cannot be used, the run stops
		/// and asks the user to move it away.
		/// </summary>
		public static void CreateResultDatabase(bool enforceCreate, string resultFolder)
		{
			var dbPath   = Path.Combine(resultFolder, "Result");
			var filePath = $"{dbPath}.sqlite";

			DataConnection.AddConfiguration("Result", $"Data Source={filePath}", SQLiteTools.GetDataProvider());

			if (File.Exists(filePath))
			{
				if (enforceCreate)
					throw new InvalidOperationException(
						$"A new results database was requested, but '{filePath}' exists. Move it away and run again.");

				using var db = new DataConnection("Result");

				bool isCurrent;

				try
				{
					isCurrent = db.GetTable<Setting>().Any(s => s.Name == "DB Version" && s.Value == DatabaseVersion);
				}
				catch (Exception ex)
				{
					throw new InvalidOperationException(
						$"Cannot read the results database '{filePath}': {ex.Message} " +
						"If it is damaged, move it away; a new one is created on the next run.", ex);
				}

				if (!isCurrent)
					throw new InvalidOperationException(
						$"'{filePath}' is not a results database of version {DatabaseVersion}. " +
						"Move it away; a new one is created on the next run.");

				// Added after DB Version 1 (TestRunInfo, then TestSample); created in place to keep existing results.
				// A failure stops the run; the file is never deleted to recover from it.
				try
				{
					db.CreateTable<TestRunInfo>(tableOptions: TableOptions.CreateIfNotExists);
					db.CreateTable<TestSample> (tableOptions: TableOptions.CreateIfNotExists);
				}
				catch (Exception ex)
				{
					throw new InvalidOperationException(
						$"Cannot add the TestRunInfo or TestSample table to the results database '{filePath}': {ex.Message} " +
						"The file was left in place; make it writable or move it away.", ex);
				}

				return;
			}

			Console.WriteLine("Creating results database...");

			using (var db = new DataConnection("Result"))
			{
				CreateTable(db, [new Setting { Name = "DB Version", Value =  DatabaseVersion }]);
				db.CreateTable<TestRun>();
				db.CreateTable<TestMethod>();
				db.CreateTable<TestStopwatch>();
				db.CreateTable<TestRunInfo>();
				db.CreateTable<TestSample>();
				//db.CreateTable<TestResult>();
			}

			Console.WriteLine("Results database created.");
		}

		public static void CreateTable<T>(DataConnection db, IEnumerable<T> data)
			where T : class
		{
			var list = data.ToList();

			db.CreateTable<T>().BulkCopy(
				new BulkCopyOptions
				{
					NotifyAfter = 10000,
					RowsCopiedCallback = c => Console.Write($"\rCopying {typeof(T).Name} {c.RowsCopied} of {list.Count}...")
				},
				list);

			Console.WriteLine();
		}
	}
}
