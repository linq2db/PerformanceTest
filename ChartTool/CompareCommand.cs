using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace ChartTool
{
	/// <summary>
	/// <c>ChartTool compare &lt;A.sqlite&gt; &lt;B.sqlite&gt; [--platform "NET 10.0"] [--min-change 5] [--changes-only] [--out file.md]</c>.
	/// Matches tests of two result files by group, method and provider and reports the ratio B/A of the median time
	/// of one call.
	/// <para>
	/// Noise band: each side has one value per process run. The band of a side is half of the range of those values
	/// relative to their median; the band of the comparison combines both sides (square root of the sum of squares).
	/// A test is labelled faster or slower only when its change exceeds the larger of <c>--min-change</c> percent and
	/// twice the band. With fewer than two process runs on a side no band can be derived and no label is given.
	/// With three runs the band is a rough estimate (the range of three values), not a confidence interval.
	/// </para>
	/// </summary>
	static class CompareCommand
	{
		const string Usage = "Usage: ChartTool compare <A.sqlite> <B.sqlite> [--platform \"NET 10.0\"] [--min-change 5] [--changes-only] [--out file.md]";

		public static int Run(string[] args)
		{
			var files       = new List<string>();
			string? platform = null, outFile = null;
			var minChange   = 5.0;
			var changesOnly = false;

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

			if (files.Count != 2)
			{
				Console.Error.WriteLine(Usage);
				return 2;
			}

			var resultsA = ResultSet.Load(files[0], platform, out var error);

			if (resultsA == null)
			{
				Console.Error.WriteLine(error);
				return 1;
			}

			var resultsB = ResultSet.Load(files[1], platform, out error);

			if (resultsB == null)
			{
				Console.Error.WriteLine(error);
				return 1;
			}

			var text = Report(resultsA, resultsB, minChange / 100, changesOnly);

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

		sealed record Row(string Group, Program.MethodKey Method, string Provider, double A, double B, int CountA, int CountB, double? Band, Verdict Verdict);

		public static string Report(ResultSet a, ResultSet b, double minChange, bool changesOnly)
		{
			var rows = new List<Row>();
			var onlyA = new SortedSet<string>(StringComparer.Ordinal);
			var onlyB = new SortedSet<string>(StringComparer.Ordinal);

			foreach (var (key, valuesA) in a.Times)
			{
				if (!b.Times.TryGetValue(key, out var valuesB))
				{
					onlyA.Add(key.Provider);
					continue;
				}

				var listA = valuesA.Values.ToList();
				var listB = valuesB.Values.ToList();
				var medA  = Program.Median(listA);
				var medB  = Program.Median(listB);

				double? band = null;

				if (listA.Count >= 2 && listB.Count >= 2)
				{
					var bandA = (listA.Max() - listA.Min()) / 2 / medA;
					var bandB = (listB.Max() - listB.Min()) / 2 / medB;

					band = Math.Sqrt(bandA * bandA + bandB * bandB);
				}

				var change  = medB / medA - 1;
				var verdict = Verdict.NoBand;

				if (band is { } w)
				{
					var threshold = Math.Max(minChange, 2 * w);

					verdict = change > threshold ? Verdict.Slower : change < -threshold ? Verdict.Faster : Verdict.Same;
				}

				rows.Add(new Row(key.Group, key.Method, key.Provider, medA, medB, listA.Count, listB.Count, band, verdict));
			}

			foreach (var key in b.Times.Keys)
				if (!a.Times.ContainsKey(key))
					onlyB.Add(key.Provider);

			// A provider that is missing in one file entirely is reported once; one missing for some tests only is not hidden.
			var providersA = a.Times.Keys.Select(k => k.Provider).ToHashSet();
			var providersB = b.Times.Keys.Select(k => k.Provider).ToHashSet();

			var sb = new StringBuilder();

			sb.Append("# Result comparison\n\n");
			sb.Append(CultureInfo.InvariantCulture, $"- A: `{System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(a.Path)))}/{System.IO.Path.GetFileName(a.Path)}`, linq2db {a.Version}, {a.Platform}, {a.Date.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}, {ProcessRuns(a)} process run(s)\n");
			sb.Append(CultureInfo.InvariantCulture, $"- B: `{System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(b.Path)))}/{System.IO.Path.GetFileName(b.Path)}`, linq2db {b.Version}, {b.Platform}, {b.Date.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}, {ProcessRuns(b)} process run(s)\n");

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

			sb.Append('\n');
			sb.Append("Time is the median time of one call over the process runs. Ratio is B/A (below 1 is faster). ");
			sb.Append(CultureInfo.InvariantCulture, $"Band is the combined spread of the process runs of both sides (half of the range relative to the median); a test is labelled only when its change exceeds max({ResultSet.Percent(minChange)}, 2 x band).\n");

			var enough = rows.Count(r => r.Band != null);

			if (enough == 0)
				sb.Append("\nToo little data: no test has at least two process runs on both sides, so no noise band could be derived and nothing is labelled.\n");
			else if (rows.Any(r => r.Band == null))
				sb.Append("\nSome tests have fewer than two process runs on a side: no band, no label (shown as `n/a`).\n");

			if (rows.Any(r => r.Band != null && Math.Min(r.CountA, r.CountB) < 4))
				sb.Append("\nWith fewer than four process runs per side the band is a rough estimate from a very small sample; treat labels near the threshold with care.\n");

			var summary = $"{rows.Count} matched test(s): {rows.Count(r => r.Verdict == Verdict.Faster)} faster, {rows.Count(r => r.Verdict == Verdict.Slower)} slower, {rows.Count(r => r.Verdict == Verdict.Same)} within noise, {rows.Count(r => r.Verdict == Verdict.NoBand)} without a band.";

			sb.Append('\n').Append(summary).Append('\n');

			foreach (var group in a.Groups.Where(g => rows.Any(r => r.Group == g)))
			{
				var groupRows = rows
					.Where(r => r.Group == group && (!changesOnly || r.Verdict is Verdict.Faster or Verdict.Slower))
					.ToList();

				if (groupRows.Count == 0)
					continue;

				sb.Append(CultureInfo.InvariantCulture, $"\n## {group}\n\n");
				sb.Append("| Test | Provider | A | B | B/A | Band | Verdict |\n");
				sb.Append("|---|---|---:|---:|---:|---:|---|\n");

				var methodOrder = new List<Program.MethodKey>();

				foreach (var r in rows.Where(r => r.Group == group))
					if (!methodOrder.Contains(r.Method))
						methodOrder.Add(r.Method);

				foreach (var m in methodOrder)
				{
					foreach (var r in groupRows.Where(r => r.Method == m).OrderBy(r => { var index = Array.FindIndex(Program.Providers, x => x.Name == r.Provider); return index < 0 ? int.MaxValue : index; }).ThenBy(r => r.Provider, StringComparer.Ordinal))
					{
						var band    = r.Band is { } w ? "±" + ResultSet.Percent(w) : "n/a";
						var verdict = r.Verdict switch
						{
							Verdict.Faster => "**faster**",
							Verdict.Slower => "**slower**",
							Verdict.Same   => "same",
							_              => "n/a",
						};

						sb.Append(CultureInfo.InvariantCulture, $"| {Program.Title(r.Method)} | {r.Provider} | {Program.FormatTime(r.A)} | {Program.FormatTime(r.B)} | {(r.B / r.A).ToString("0.00", CultureInfo.InvariantCulture)} | {band} | {verdict} |\n");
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

		static int ProcessRuns(ResultSet set)
		{
			return set.Times.Values.Count == 0 ? 0 : set.Times.Values.Max(v => v.Count);
		}
	}
}
