using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace ChartTool
{
	/// <summary>
	/// <c>ChartTool trend &lt;output directory&gt; &lt;Result.sqlite&gt;... [--platform "NET 10.0"] [--providers "L2DB"]</c>.
	/// One SVG per test group: one panel per test, the x axis is the linq2db version of each result file, one line per
	/// provider whose name starts with the <c>--providers</c> prefix (default <c>L2DB</c>). The y value is the time of
	/// the provider relative to the <c>AdoNet</c> baseline of the same process run, so a drift of the machine between
	/// the days of the runs cancels out; the point is the median over the process runs and the whisker is their range.
	/// </summary>
	static class TrendCommand
	{
		const string Usage = "Usage: ChartTool trend <output directory> <Result.sqlite>... [--platform \"NET 10.0\"] [--providers \"L2DB\"]";

		const int PanelWidth  = 540;
		const int PanelHeight = 190;
		const int PlotLeft    = 44;
		const int PlotRight   = 20;
		const int PlotTop     = 24;
		const int PlotBottom  = 34;
		const int Gap         = 20;

		public static int Run(string[] args)
		{
			var files = new List<string>();
			string? platform = null;
			var prefix = "L2DB";

			for (var i = 0; i < args.Length; i++)
			{
				var a = args[i];

				if (a is "--platform" or "--providers")
				{
					if (!Arguments.TryTakeValue(args, ref i, out var value))
					{
						Console.Error.WriteLine($"Option {a} needs a value.");
						Console.Error.WriteLine(Usage);
						return 2;
					}

					if (a == "--platform")
						platform = value;
					else
						prefix = value;
				}
				else if (!a.StartsWith("--", StringComparison.Ordinal))
					files.Add(a);
				else
				{
					Console.Error.WriteLine("Unknown or incomplete argument.");
					Console.Error.WriteLine(Usage);
					return 2;
				}
			}

			if (files.Count < 2)
			{
				Console.Error.WriteLine(Usage);
				return 2;
			}

			var outDir = files[0];
			var sets   = new List<ResultSet>();

			foreach (var f in files.Skip(1))
			{
				var set = ResultSet.Load(f, platform, out var error);

				if (set == null)
				{
					Console.Error.WriteLine(error);
					return 1;
				}

				sets.Add(set);
			}

			// Oldest version first; files with the same version keep the argument order, then their date.
			sets = sets.Select((s, i) => (s, i)).OrderBy(x => x.s.Version, VersionComparer.Instance).ThenBy(x => x.s.Date).ThenBy(x => x.i).Select(x => x.s).ToList();

			var versionCounts = sets.GroupBy(s => s.Version).ToDictionary(g => g.Key, g => g.Count());
			var labels        = sets
				.Select(s => versionCounts[s.Version] > 1 ? s.Version + " " + s.Date.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture) : s.Version)
				.ToList();

			Directory.CreateDirectory(outDir);

			var count = 0;

			foreach (var group in sets.SelectMany(s => s.Groups).Distinct().OrderBy(g => g, StringComparer.Ordinal))
			{
				var svg = BuildGroup(group, sets, labels, prefix);

				if (svg == null)
					continue;

				var path = Path.Combine(outDir, "trend-" + Program.Slug(group) + ".svg");

				File.WriteAllText(path, svg, new UTF8Encoding(false));
				Console.WriteLine($"{path}: {sets.Count} result file(s)");
				count++;
			}

			if (count == 0)
				Console.Error.WriteLine($"No tests of providers starting with '{prefix}' that also have an AdoNet baseline.");

			return count > 0 ? 0 : 1;
		}

		// Ratio of a provider to the AdoNet baseline per process run: (median, min, max).
		static (double Median, double Min, double Max)? Ratio(ResultSet set, string group, Program.MethodKey method, string provider)
		{
			if (!set.Times.TryGetValue((group, method, provider), out var times) || !set.Times.TryGetValue((group, method, "AdoNet"), out var baseline))
				return null;

			var ratios = times.Where(t => baseline.ContainsKey(t.Key)).Select(t => t.Value / baseline[t.Key]).ToList();

			if (ratios.Count == 0)
				return null;

			return (Program.Median(ratios), ratios.Min(), ratios.Max());
		}

		static string? BuildGroup(string group, List<ResultSet> sets, List<string> labels, string prefix)
		{
			var methods = new List<Program.MethodKey>();

			foreach (var s in sets)
				foreach (var key in s.Times.Keys.Where(k => k.Group == group))
					if (!methods.Contains(key.Method))
						methods.Add(key.Method);

			var providers = sets
				.SelectMany(s => s.Times.Keys.Where(k => k.Group == group).Select(k => k.Provider))
				.Where(p => p.StartsWith(prefix, StringComparison.Ordinal))
				.Distinct()
				.OrderBy(p => { var i = Array.FindIndex(Program.Providers, x => x.Name == p); return i < 0 ? int.MaxValue : i; })
				.ThenBy(p => p, StringComparer.Ordinal)
				.ToList();

			// Keep only the tests that have at least one point.
			methods = methods.Where(m => providers.Any(p => sets.Any(s => Ratio(s, group, m, p) != null))).ToList();

			if (methods.Count == 0)
				return null;

			var columns = methods.Count == 1 ? 1 : 2;
			var rows    = (methods.Count + columns - 1) / columns;
			var width   = Program.Margin * 2 + columns * PanelWidth + (columns - 1) * Gap;
			var legendH = 22;
			var headerH = 62 + legendH;
			var height  = headerH + rows * (PanelHeight + Gap) + 30;

			var sb = new StringBuilder();

			sb.Append(CultureInfo.InvariantCulture, $"<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"{width}\" height=\"{height}\" viewBox=\"0 0 {width} {height}\">\n");
			sb.Append(CultureInfo.InvariantCulture, $"<title>{Program.Esc(group)}: trend by linq2db version</title>\n");
			sb.Append(CultureInfo.InvariantCulture, $"<rect width=\"{width}\" height=\"{height}\" fill=\"#ffffff\"/>\n");
			sb.Append(CultureInfo.InvariantCulture, $"<text x=\"{Program.Margin}\" y=\"32\" {Program.Font} font-size=\"22\" font-weight=\"600\" fill=\"#111827\">{Program.Esc(group)}: trend by linq2db version</text>\n");
			sb.Append(CultureInfo.InvariantCulture, $"<text x=\"{Program.Margin}\" y=\"52\" {Program.Font} font-size=\"12\" fill=\"#4b5563\">Time of one call relative to the \"AdoNet\" baseline of the same process run (lower is better); point = median of the process runs, whisker = their range.</text>\n");

			var lx = Program.Margin;

			foreach (var p in providers)
			{
				sb.Append(CultureInfo.InvariantCulture, $"<rect x=\"{lx}\" y=\"{headerH - 14}\" width=\"12\" height=\"4\" fill=\"{Program.ColorOf(p)}\"/>\n");
				sb.Append(CultureInfo.InvariantCulture, $"<text x=\"{lx + 16}\" y=\"{headerH - 9}\" {Program.Font} font-size=\"11\" fill=\"#111827\">{Program.Esc(p)}</text>\n");
				lx += 16 + p.Length * 6 + 18;
			}

			for (var m = 0; m < methods.Count; m++)
			{
				var x = Program.Margin + m % columns * (PanelWidth + Gap);
				var y = headerH + m / columns * (PanelHeight + Gap);

				AppendPanel(sb, x, y, group, methods[m], sets, labels, providers);
			}

			sb.Append("</svg>\n");

			return sb.ToString();
		}

		static void AppendPanel(StringBuilder sb, int x, int y, string group, Program.MethodKey method, List<ResultSet> sets, List<string> labels, List<string> providers)
		{
			var points = new Dictionary<string, (double Median, double Min, double Max)?[]>();
			var max    = 0.0;

			foreach (var p in providers)
			{
				var providerPoints = sets.Select(s => Ratio(s, group, method, p)).ToArray();

				points[p] = providerPoints;

				foreach (var point in providerPoints)
					if (point is { } value)
						max = Math.Max(max, value.Max);
			}

			var top  = NiceMax(max);
			var px   = x + PlotLeft;
			var py   = y + PlotTop;
			var pw   = PanelWidth - PlotLeft - PlotRight;
			var ph   = PanelHeight - PlotTop - PlotBottom;

			sb.Append(CultureInfo.InvariantCulture, $"<text x=\"{x}\" y=\"{y + 14}\" {Program.Font} font-size=\"13\" font-weight=\"600\" fill=\"#111827\">{Program.Esc(Program.Title(method))}</text>\n");

			double Y(double v)
			{
				return py + ph - v / top * ph;
			}

			double X(int i)
			{
				return sets.Count == 1 ? px + pw / 2.0 : px + (double)i / (sets.Count - 1) * pw;
			}

			for (var t = 0; t <= 4; t++)
			{
				var v  = top * t / 4;
				var gy = Y(v);

				sb.Append(CultureInfo.InvariantCulture, $"<line x1=\"{px}\" y1=\"{Program.F2(gy)}\" x2=\"{px + pw}\" y2=\"{Program.F2(gy)}\" stroke=\"#e5e7eb\"/>\n");
				sb.Append(CultureInfo.InvariantCulture, $"<text x=\"{px - 6}\" y=\"{Program.F2(gy + 4)}\" {Program.Font} font-size=\"10\" text-anchor=\"end\" fill=\"#4b5563\">{v.ToString("0.##", CultureInfo.InvariantCulture)}x</text>\n");
			}

			for (var i = 0; i < sets.Count; i++)
				sb.Append(CultureInfo.InvariantCulture, $"<text x=\"{Program.F2(X(i))}\" y=\"{py + ph + 16}\" {Program.Font} font-size=\"10\" text-anchor=\"middle\" fill=\"#374151\">{Program.Esc(labels[i])}</text>\n");

			foreach (var p in providers)
			{
				var color = Program.ColorOf(p);
				var pathData  = new StringBuilder();

				for (var i = 0; i < sets.Count; i++)
				{
					if (points[p][i] is not { } v)
						continue;

					pathData.Append(CultureInfo.InvariantCulture, $"{(pathData.Length == 0 ? "M" : "L")}{Program.F2(X(i))},{Program.F2(Y(v.Median))} ");
					sb.Append(CultureInfo.InvariantCulture, $"<line x1=\"{Program.F2(X(i))}\" y1=\"{Program.F2(Y(v.Min))}\" x2=\"{Program.F2(X(i))}\" y2=\"{Program.F2(Y(v.Max))}\" stroke=\"{color}\" stroke-width=\"1\"/>\n");
				}

				if (pathData.Length == 0)
					continue;

				sb.Append(CultureInfo.InvariantCulture, $"<path d=\"{pathData.ToString().TrimEnd()}\" fill=\"none\" stroke=\"{color}\" stroke-width=\"1.5\"/>\n");

				for (var i = 0; i < sets.Count; i++)
					if (points[p][i] is { } v)
						sb.Append(CultureInfo.InvariantCulture, $"<circle cx=\"{Program.F2(X(i))}\" cy=\"{Program.F2(Y(v.Median))}\" r=\"3\" fill=\"{color}\"/>\n");
			}
		}

		static double NiceMax(double v)
		{
			if (v <= 0)
				return 1;

			var padded    = v * 1.08;
			var magnitude = Math.Pow(10, Math.Floor(Math.Log10(padded)));

			foreach (var m in new[] { 1.0, 2.0, 2.5, 5.0, 10.0 })
				if (m * magnitude >= padded)
					return m * magnitude;

			return 10 * magnitude;
		}

		/// <summary>Orders versions numerically; a prerelease sorts before its release, its identifiers are compared one by one.</summary>
		sealed class VersionComparer : IComparer<string>
		{
			public static readonly VersionComparer Instance = new();

			public int Compare(string? x, string? y)
			{
				var (coreX, preX) = Split(x ?? "");
				var (coreY, preY) = Split(y ?? "");

				for (var i = 0; i < Math.Max(coreX.Length, coreY.Length); i++)
				{
					var order = (i < coreX.Length ? coreX[i] : 0).CompareTo(i < coreY.Length ? coreY[i] : 0);

					if (order != 0)
						return order;
				}

				if (preX.Length == 0 || preY.Length == 0)
					return preX.Length == preY.Length ? 0 : preX.Length == 0 ? 1 : -1;

				for (var i = 0; i < Math.Min(preX.Length, preY.Length); i++)
				{
					var numericX = long.TryParse(preX[i], NumberStyles.None, CultureInfo.InvariantCulture, out var numberX);
					var numericY = long.TryParse(preY[i], NumberStyles.None, CultureInfo.InvariantCulture, out var numberY);
					var order    = numericX && numericY ? numberX.CompareTo(numberY) : numericX != numericY ? (numericX ? -1 : 1) : string.CompareOrdinal(preX[i], preY[i]);

					if (order != 0)
						return order;
				}

				return preX.Length.CompareTo(preY.Length);
			}

			static (int[] Core, string[] Prerelease) Split(string version)
			{
				var dash       = version.IndexOf('-', StringComparison.Ordinal);
				var core       = dash >= 0 ? version[..dash] : version;
				var prerelease = dash >= 0 ? version[(dash + 1)..].Split('.') : Array.Empty<string>();

				return (core.Split('.').Select(p => int.TryParse(p, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0).ToArray(), prerelease);
			}
		}
	}
}
