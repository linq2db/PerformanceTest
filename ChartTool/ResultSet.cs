using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace ChartTool
{
	/// <summary>
	/// The measurements of one result file for one environment: for every group, method and provider the list of
	/// per-call times, one value per process run (in seconds).
	/// </summary>
	sealed class ResultSet
	{
		public string Path = "";
		public string Platform = "";
		public SortedDictionary<string, string> Info = new(StringComparer.Ordinal);

		/// <summary>Linq2db version without the build metadata, e.g. <c>6.6.0</c>.</summary>
		public string Version = "n/a";

		public DateTime Date;

		public Dictionary<(string Group, Program.MethodKey Method, string Provider), SortedDictionary<int, double>> Times = new();

		public List<string> Groups = new();

		/// <summary>Samples ignored because their time or repeat count is not positive.</summary>
		public int DiscardedSamples;

		public static ResultSet? Load(string db, string? platform, out string error)
		{
			error = "";

			if (!File.Exists(db))
			{
				error = $"File not found: {db}";
				return null;
			}

			var runs       = Program.ReadRuns(db);
			var candidates = runs.Where(r => r.Platform != "All").ToList();

			if (candidates.Count == 0)
			{
				error = $"No test runs in {db}.";
				return null;
			}

			var newest = platform == null ? candidates[^1] : candidates.LastOrDefault(r => r.Platform == platform);

			if (newest == null)
			{
				error = $"No runs for platform '{platform}' in {db}.";
				return null;
			}

			// As in the chart command: runs of one platform with the same environment are samples of one measurement.
			var reference = Program.Describe(newest.Info);
			var selected  = candidates.Where(r => r.Platform == newest.Platform && Program.Describe(r.Info) == reference).ToList();
			var samples   = Program.ReadSamples(db, selected.Select(r => r.Id).ToHashSet());
			var groupOf   = selected.ToDictionary(r => r.Id, r => r.Name);

			var set = new ResultSet
			{
				Path     = db,
				Platform = newest.Platform,
				Info     = newest.Info,
				Date     = selected.Min(r => r.CreatedOn),
			};

			if (newest.Info.TryGetValue("linq2db", out var v))
			{
				var plus = v.IndexOf('+', StringComparison.Ordinal);
				set.Version = plus >= 0 ? v[..plus] : v;
			}

			foreach (var s in samples)
			{
				// A zero time or repeat count cannot be a ratio's denominator: such a sample is unusable, not a measurement.
				if (s.Seconds <= 0 || s.Method.Repeat <= 0)
				{
					set.DiscardedSamples++;
					continue;
				}

				var key = (groupOf[s.RunId], s.Method, s.Provider);

				if (!set.Times.TryGetValue(key, out var list))
					set.Times[key] = list = new SortedDictionary<int, double>();

				// One sample per method and provider in a run; if there were several, the last one wins.
				list[s.RunId] = s.Seconds / s.Method.Repeat;
			}

			if (set.Times.Count == 0)
			{
				error = $"No usable measurements in {db}" + (set.DiscardedSamples > 0 ? $" ({set.DiscardedSamples} sample(s) with a zero time or repeat count were ignored)." : ".");
				return null;
			}

			set.Groups = selected.Select(r => r.Name).Distinct().OrderBy(n => n, StringComparer.Ordinal).ToList();

			return set;
		}

		public static string Percent(double fraction)
		{
			return (fraction * 100).ToString("0.0", CultureInfo.InvariantCulture) + "%";
		}
	}
}
