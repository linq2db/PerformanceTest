using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace ChartTool
{
	/// <summary>
	/// <c>ChartTool compare &lt;A.sqlite&gt; &lt;B.sqlite&gt; [--aa &lt;A.sqlite&gt; &lt;A-copy.sqlite&gt;] [--raw] [--platform "NET 10.0"] [--min-change 5] [--changes-only] [--out file.md]</c>.
	/// Matches tests of two result files by group, method and provider and reports the ratio B/A of the median of
	/// the process runs, normalised to the <c>AdoNet</c> time of the same process and test unless <c>--raw</c>, with a
	/// noise band (from an A/A pair with <c>--aa</c>, otherwise from the spread of the process runs) and a group index.
	/// The README section "Comparing result files" describes the rules.
	/// </summary>
	static class CompareCommand
	{
		const string Usage = "Usage: ChartTool compare <A.sqlite> <B.sqlite> [--aa <A.sqlite> <A-copy.sqlite>] [--raw] [--platform \"NET 10.0\"] [--min-change 5] [--changes-only] [--out file.md]";

		const string Baseline = "AdoNet";

		const string IndexPrefix = "L2DB";

		public static int Run(string[] args)
		{
			var files       = new List<string>();
			var aaFiles     = new List<string>();
			string? platform = null, outFile = null;
			var minChange   = 5.0;
			var changesOnly = false;
			var normalize   = true;

			for (var i = 0; i < args.Length; i++)
			{
				var a = args[i];

				if (a is "--platform" or "--out" or "--min-change")
				{
					if (!Arguments.TryTakeValue(args, ref i, out var value))
					{
						Console.Error.WriteLine($"Option {a} needs a value.");
						Console.Error.WriteLine(Usage);
						return 2;
					}

					if (a == "--platform")
						platform = value;
					else if (a == "--out")
						outFile = value;
					else if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out minChange) || !double.IsFinite(minChange) || minChange < 0)
					{
						Console.Error.WriteLine("--min-change must be a finite number of percent, zero or more.");
						return 2;
					}
				}
				else if (a == "--aa")
				{
					if (!Arguments.TryTakeValue(args, ref i, out var first) || !Arguments.TryTakeValue(args, ref i, out var second))
					{
						Console.Error.WriteLine("Option --aa needs two result files: the A/A pair.");
						Console.Error.WriteLine(Usage);
						return 2;
					}

					aaFiles.Add(first);
					aaFiles.Add(second);
				}
				else if (a == "--raw")
					normalize = false;
				else if (a == "--changes-only")
					changesOnly = true;
				else if (!a.StartsWith("--", StringComparison.Ordinal))
					files.Add(a);
				else
				{
					Console.Error.WriteLine("Unknown or incomplete argument.");
					Console.Error.WriteLine(Usage);
					return 2;
				}
			}

			if (files.Count != 2 || aaFiles.Count is not (0 or 2))
			{
				Console.Error.WriteLine(Usage);
				return 2;
			}

			var sets = new List<ResultSet>();

			foreach (var file in files.Concat(aaFiles))
			{
				var set = ResultSet.Load(file, platform, out var error);

				if (set == null)
				{
					Console.Error.WriteLine(error);
					return 1;
				}

				sets.Add(set);
			}

			var text = Report(sets[0], sets[1], sets.Count == 4 ? (sets[2], sets[3]) : null, normalize, minChange / 100, changesOnly);

			if (outFile != null)
				File.WriteAllText(outFile, text, new UTF8Encoding(false));
			else
				Console.Write(text);

			return 0;
		}

		enum Verdict
		{
			Faster,
			Slower,
			Same,
			NoBand,
		}

		sealed record Row(string Group, Program.MethodKey Method, string Provider, double A, double B, double RawRatio, bool Normalized, int CountA, int CountB, double? Band, Verdict Verdict)
		{
			public double Ratio
			{
				get
				{
					return B / A;
				}
			}
		}

		sealed record GroupIndex(double Index, int Tests, double? AAIndex, double? Band, Verdict Verdict);

		/// <summary>
		/// The values of one test in every process run of <paramref name="set"/>: times of one call, or with
		/// <paramref name="normalize"/> the ratios to the <c>AdoNet</c> time of the same process (only processes that have
		/// one). Null when there is nothing; <c>Normalized</c> is false when the values are raw.
		/// </summary>
		static (List<double> Values, bool Normalized)? Values(ResultSet set, (string Group, Program.MethodKey Method, string Provider) key, bool normalize)
		{
			if (!set.Times.TryGetValue(key, out var times) || times.Count == 0)
				return null;

			if (normalize && key.Provider != Baseline && set.Times.TryGetValue((key.Group, key.Method, Baseline), out var baseline))
			{
				var ratios = times.Where(t => baseline.ContainsKey(t.Key)).Select(t => t.Value / baseline[t.Key]).ToList();

				if (ratios.Count > 0)
					return (ratios, true);
			}

			return (times.Values.ToList(), false);
		}

		/// <summary>
		/// Change B/A − 1 of every test of an A/A pair, on the same scale (normalised or raw) as the comparison, and whether
		/// it is normalised.
		/// </summary>
		static Dictionary<(string Group, Program.MethodKey Method, string Provider), (double Change, bool Normalized)> AAChanges(ResultSet first, ResultSet second, bool normalize)
		{
			var result = new Dictionary<(string Group, Program.MethodKey Method, string Provider), (double Change, bool Normalized)>();

			foreach (var key in first.Times.Keys)
			{
				var x = Values(first,  key, normalize);
				var y = Values(second, key, normalize);

				if (x is { } vx && y is { } vy && vx.Normalized == vy.Normalized)
					result[key] = (Program.Median(vy.Values) / Program.Median(vx.Values) - 1, vx.Normalized);
			}

			return result;
		}

		public static string Report(ResultSet a, ResultSet b, (ResultSet First, ResultSet Second)? aa, bool normalize, double minChange, bool changesOnly)
		{
			var rows  = new List<Row>();
			var onlyA = new SortedSet<string>(StringComparer.Ordinal);
			var onlyB = new SortedSet<string>(StringComparer.Ordinal);

			var aaChanges = aa is { } pair ? AAChanges(pair.First, pair.Second, normalize) : null;

			// The floor of an A/A band: the 90th percentile of the A/A changes over the group's tests, linearly interpolated;
			// normalised and raw tests (the baseline itself) apart, as the raw ones carry the drift the others do not.
			var aaFloor = aaChanges?
				.GroupBy(c => (c.Key.Group, c.Value.Normalized))
				.ToDictionary(g => g.Key, g =>
				{
					var sorted   = g.Select(c => Math.Abs(c.Value.Change)).OrderBy(v => v).ToList();
					var position = 0.9 * (sorted.Count - 1);
					var lower    = (int)Math.Floor(position);
					var upper    = (int)Math.Ceiling(position);

					return sorted[lower] + (sorted[upper] - sorted[lower]) * (position - lower);
				});

			foreach (var key in a.Times.Keys)
			{
				if (!b.Times.ContainsKey(key))
				{
					onlyA.Add(key.Provider);
					continue;
				}

				var valuesA = Values(a, key, normalize)!.Value;
				var valuesB = Values(b, key, normalize)!.Value;

				// If only one side has the baseline for this test, compare both raw.
				if (valuesA.Normalized != valuesB.Normalized)
				{
					valuesA = Values(a, key, false)!.Value;
					valuesB = Values(b, key, false)!.Value;
				}

				var listA = valuesA.Values;
				var listB = valuesB.Values;
				var medA  = Program.Median(listA);
				var medB  = Program.Median(listB);
				var raw   = Program.Median(b.Times[key].Values.ToList()) / Program.Median(a.Times[key].Values.ToList());

				double? band = null;

				if (aaChanges != null)
				{
					if (aaChanges.TryGetValue(key, out var aaChange))
						band = Math.Max(Math.Abs(aaChange.Change), aaFloor!.GetValueOrDefault((key.Group, aaChange.Normalized)));
				}
				else if (listA.Count >= 2 && listB.Count >= 2)
				{
					var bandA = (listA.Max() - listA.Min()) / 2 / medA;
					var bandB = (listB.Max() - listB.Min()) / 2 / medB;

					band = Math.Sqrt(bandA * bandA + bandB * bandB);
				}

				rows.Add(new Row(key.Group, key.Method, key.Provider, medA, medB, raw, valuesA.Normalized, listA.Count, listB.Count, band, Judge(medB / medA - 1, band, minChange)));
			}

			foreach (var key in b.Times.Keys)
				if (!a.Times.ContainsKey(key))
					onlyB.Add(key.Provider);

			// A provider that is missing in one file entirely is reported once; one missing for some tests only is not hidden.
			var providersA = a.Times.Keys.Select(k => k.Provider).ToHashSet();
			var providersB = b.Times.Keys.Select(k => k.Provider).ToHashSet();

			var sb = new StringBuilder();

			sb.Append("# Result comparison\n\n");
			sb.Append(CultureInfo.InvariantCulture, $"- A: {Describe(a)}\n");
			sb.Append(CultureInfo.InvariantCulture, $"- B: {Describe(b)}\n");

			if (aa is { } aaPair)
				sb.Append(CultureInfo.InvariantCulture, $"- A/A pair for the band: {Describe(aaPair.First)} and {Describe(aaPair.Second)}\n");

			if (a.DiscardedSamples > 0 || b.DiscardedSamples > 0)
				sb.Append(CultureInfo.InvariantCulture, $"- Samples ignored because their time or repeat count is zero: A {a.DiscardedSamples}, B {b.DiscardedSamples}\n");

			var differing = a.Info.Keys.Union(b.Info.Keys).OrderBy(k => k, StringComparer.Ordinal)
				.Where(k => a.Info.GetValueOrDefault(k) != b.Info.GetValueOrDefault(k))
				.ToList();

			if (differing.Count > 0)
			{
				sb.Append("\nEnvironment differences between A and B:\n\n");

				foreach (var k in differing)
				{
					sb.Append(CultureInfo.InvariantCulture, $"- {k}: A = {a.Info.GetValueOrDefault(k) ?? "(none)"}; B = {b.Info.GetValueOrDefault(k) ?? "(none)"}\n");
				}
			}

			// Runs without the item are format 1: one timed run of the full repeat count per provider and process.
			var formats = new[] { a, b }.Concat(aa is { } f ? new[] { f.First, f.Second } : Array.Empty<ResultSet>())
				.Select(set => set.Info.GetValueOrDefault("Measurement format") ?? "1")
				.Distinct()
				.ToList();

			if (formats.Count > 1)
				sb.Append(CultureInfo.InvariantCulture, $"\n**Warning: the files were measured with different methods (measurement formats {string.Join(", ", formats)}).** Their absolute times are not comparable; ratios to \"AdoNet\" are closer, but not the same either.\n");

			if (aa is { } counts && new[] { ProcessRuns(counts.First), ProcessRuns(counts.Second), ProcessRuns(b) }.Any(n => n != ProcessRuns(a)))
				sb.Append(CultureInfo.InvariantCulture, $"\n**Warning: the A/A pair has {ProcessRuns(counts.First)} + {ProcessRuns(counts.Second)} process run(s), A and B have {ProcessRuns(a)} + {ProcessRuns(b)}.** The band assumes the same number on every side: a pair with more runs than A and B gives too narrow a band, one with fewer too wide a band.\n");

			sb.Append('\n');

			if (normalize)
				sb.Append("Normalised: A and B are the median over the process runs of the time relative to the \"AdoNet\" time of the same process and test (a ratio, lower is better); the \"AdoNet\" row and tests marked (raw) are times of one call. Ratio is B/A (below 1 is faster); Raw B/A is the ratio of the plain times. ");
			else
				sb.Append("Raw: A and B are the median time of one call over the process runs. Ratio is B/A (below 1 is faster). ");

			if (aa != null)
				sb.Append(CultureInfo.InvariantCulture, $"Band is the change of the same test in the A/A pair, at least the 90th percentile of the group's A/A changes; a test is labelled only when its change exceeds max({ResultSet.Percent(minChange)}, 2 x band).\n");
			else
				sb.Append(CultureInfo.InvariantCulture, $"Band is the combined spread of the process runs of both sides (half of the range relative to the median); a test is labelled only when its change exceeds max({ResultSet.Percent(minChange)}, 2 x band). Pass --aa with an A/A pair of the same session for a steadier band.\n");

			var enough = rows.Count(r => r.Band != null);

			if (enough == 0)
				sb.Append(aa != null
					? "\nNo test of this comparison is in the A/A pair, so no band could be derived and nothing is labelled.\n"
					: "\nToo little data: no test has at least two process runs on both sides, so no noise band could be derived and nothing is labelled.\n");
			else if (rows.Any(r => r.Band == null))
				sb.Append(aa != null
					? "\nSome tests are not in the A/A pair: no band, no label (shown as `n/a`).\n"
					: "\nSome tests have fewer than two process runs on a side: no band, no label (shown as `n/a`).\n");

			if (aa == null && rows.Any(r => r.Band != null && Math.Min(r.CountA, r.CountB) < 4))
				sb.Append("\nWith fewer than four process runs per side the band is a rough estimate from a very small sample; treat labels near the threshold with care.\n");

			var summary = $"{rows.Count} matched test(s): {rows.Count(r => r.Verdict == Verdict.Faster)} faster, {rows.Count(r => r.Verdict == Verdict.Slower)} slower, {rows.Count(r => r.Verdict == Verdict.Same)} within noise, {rows.Count(r => r.Verdict == Verdict.NoBand)} without a band.";

			sb.Append('\n').Append(summary).Append('\n');

			var indexes = new List<(string Group, GroupIndex Index)>();

			foreach (var group in a.Groups.Where(g => rows.Any(r => r.Group == g)))
			{
				var index = Index(group, rows, aaChanges, minChange);

				if (index != null)
					indexes.Add((group, index));
			}

			if (indexes.Count > 0)
			{
				sb.Append(CultureInfo.InvariantCulture, $"\n## Group index\n\nGeometric mean of B/A over the group's linq2db tests (providers \"{IndexPrefix}*\"){(normalize ? ", normalised" : ", raw")}.");
				sb.Append(aa != null ? " Band: the A/A pair's own index change or the standard error of its log ratios over the test methods, whichever is larger.\n\n" : " No band without --aa.\n\n");
				sb.Append("| Group | Tests | Index | A/A index | Band | Verdict |\n");
				sb.Append("|---|---:|---:|---:|---:|---|\n");

				foreach (var (group, index) in indexes)
				{
					var aaIndex = index.AAIndex is { } x ? x.ToString("0.000", CultureInfo.InvariantCulture) : "n/a";

					sb.Append(CultureInfo.InvariantCulture, $"| {group} | {index.Tests} | {index.Index.ToString("0.000", CultureInfo.InvariantCulture)} | {aaIndex} | {FormatBand(index.Band)} | {FormatVerdict(index.Verdict)} |\n");
				}
			}

			foreach (var group in a.Groups.Where(g => rows.Any(r => r.Group == g)))
			{
				var groupRows = rows
					.Where(r => r.Group == group && (!changesOnly || r.Verdict is Verdict.Faster or Verdict.Slower))
					.ToList();

				if (groupRows.Count == 0)
					continue;

				sb.Append(CultureInfo.InvariantCulture, $"\n## {group}\n\n");

				if (normalize)
				{
					sb.Append("| Test | Provider | A | B | B/A | Raw B/A | Band | Verdict |\n");
					sb.Append("|---|---|---:|---:|---:|---:|---:|---|\n");
				}
				else
				{
					sb.Append("| Test | Provider | A | B | B/A | Band | Verdict |\n");
					sb.Append("|---|---|---:|---:|---:|---:|---|\n");
				}

				var methodOrder = new List<Program.MethodKey>();

				foreach (var r in rows.Where(r => r.Group == group))
					if (!methodOrder.Contains(r.Method))
						methodOrder.Add(r.Method);

				foreach (var m in methodOrder)
				{
					foreach (var r in groupRows.Where(r => r.Method == m).OrderBy(r => { var index = Array.FindIndex(Program.Providers, x => x.Name == r.Provider); return index < 0 ? int.MaxValue : index; }).ThenBy(r => r.Provider, StringComparer.Ordinal))
					{
						var ratio = r.Ratio.ToString("0.00", CultureInfo.InvariantCulture);

						if (normalize)
						{
							var provider = r.Normalized || r.Provider == Baseline ? r.Provider : r.Provider + " (raw)";
							var valueA   = r.Normalized ? r.A.ToString("0.000", CultureInfo.InvariantCulture) : Program.FormatTime(r.A);
							var valueB   = r.Normalized ? r.B.ToString("0.000", CultureInfo.InvariantCulture) : Program.FormatTime(r.B);

							sb.Append(CultureInfo.InvariantCulture, $"| {Program.Title(r.Method)} | {provider} | {valueA} | {valueB} | {ratio} | {r.RawRatio.ToString("0.00", CultureInfo.InvariantCulture)} | {FormatBand(r.Band)} | {FormatVerdict(r.Verdict)} |\n");
						}
						else
						{
							sb.Append(CultureInfo.InvariantCulture, $"| {Program.Title(r.Method)} | {r.Provider} | {Program.FormatTime(r.A)} | {Program.FormatTime(r.B)} | {ratio} | {FormatBand(r.Band)} | {FormatVerdict(r.Verdict)} |\n");
						}
					}
				}
			}

			var missingInB = providersA.Except(providersB).OrderBy(p => p, StringComparer.Ordinal).ToList();
			var missingInA = providersB.Except(providersA).OrderBy(p => p, StringComparer.Ordinal).ToList();

			if (onlyA.Count > 0 || onlyB.Count > 0)
			{
				sb.Append("\n## Not matched\n\n");

				if (missingInB.Count > 0)
					sb.Append(CultureInfo.InvariantCulture, $"- Providers only in A: {string.Join(", ", missingInB)}\n");

				if (missingInA.Count > 0)
					sb.Append(CultureInfo.InvariantCulture, $"- Providers only in B: {string.Join(", ", missingInA)}\n");

				var partialA = onlyA.Except(missingInB).ToList();
				var partialB = onlyB.Except(missingInA).ToList();

				if (partialA.Count > 0)
					sb.Append(CultureInfo.InvariantCulture, $"- Present in both, but some tests exist only in A: {string.Join(", ", partialA)}\n");

				if (partialB.Count > 0)
					sb.Append(CultureInfo.InvariantCulture, $"- Present in both, but some tests exist only in B: {string.Join(", ", partialB)}\n");
			}

			return sb.ToString();
		}

		static Verdict Judge(double change, double? band, double minChange)
		{
			if (band is not { } w)
				return Verdict.NoBand;

			var threshold = Math.Max(minChange, 2 * w);

			return change > threshold ? Verdict.Slower : change < -threshold ? Verdict.Faster : Verdict.Same;
		}

		/// <summary>
		/// The group index of <paramref name="group"/>: null when the group has no linq2db test on both sides.
		/// </summary>
		static GroupIndex? Index(string group, List<Row> rows, Dictionary<(string Group, Program.MethodKey Method, string Provider), (double Change, bool Normalized)>? aaChanges, double minChange)
		{
			var tests = rows.Where(r => r.Group == group && r.Provider.StartsWith(IndexPrefix, StringComparison.Ordinal)).ToList();

			if (tests.Count == 0)
				return null;

			var index = Math.Exp(tests.Average(r => Math.Log(r.Ratio)));

			if (aaChanges == null)
				return new GroupIndex(index, tests.Count, null, null, Verdict.NoBand);

			var aaTests = tests.Where(r => aaChanges.ContainsKey((r.Group, r.Method, r.Provider))).ToList();

			// The providers of one test share its baseline and run side by side, so their errors are not independent:
			// the standard error is taken over the tests' mean log ratios, not over single rows.
			var aaMethods = aaTests
				.GroupBy(r => r.Method)
				.Select(g => g.Average(r => Math.Log(1 + aaChanges[(r.Group, r.Method, r.Provider)].Change)))
				.ToList();

			if (aaMethods.Count < 2)
				return new GroupIndex(index, tests.Count, null, null, Verdict.NoBand);

			var aaIndex = Math.Exp(aaTests.Average(r => Math.Log(1 + aaChanges[(r.Group, r.Method, r.Provider)].Change)));
			var mean    = aaMethods.Average();
			var sd      = Math.Sqrt(aaMethods.Sum(x => (x - mean) * (x - mean)) / (aaMethods.Count - 1));
			var band    = Math.Max(Math.Abs(aaIndex - 1), Math.Exp(sd / Math.Sqrt(aaMethods.Count)) - 1);

			return new GroupIndex(index, tests.Count, aaIndex, band, Judge(index - 1, band, minChange));
		}

		static string Describe(ResultSet set)
		{
			var folder = System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(set.Path)));

			return string.Create(CultureInfo.InvariantCulture, $"`{folder}/{System.IO.Path.GetFileName(set.Path)}`, linq2db {set.Version}, {set.Platform}, {set.Date.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}, {ProcessRuns(set)} process run(s)");
		}

		static string FormatBand(double? band)
		{
			return band is { } w ? "±" + ResultSet.Percent(w) : "n/a";
		}

		static string FormatVerdict(Verdict verdict)
		{
			return verdict switch
			{
				Verdict.Faster => "**faster**",
				Verdict.Slower => "**slower**",
				Verdict.Same   => "same",
				_              => "n/a",
			};
		}

		static int ProcessRuns(ResultSet set)
		{
			return set.Times.Values.Count == 0 ? 0 : set.Times.Values.Max(v => v.Count);
		}
	}
}
