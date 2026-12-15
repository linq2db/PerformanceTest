using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;

using LinqToDB.Data;

using TestRunner.Tools;

namespace Tests
{
	/// <summary>
	/// Checks that the linq2db assembly loaded into the runner is the version the runner was built for
	/// (<c>-p:LinqToDBVersion=...</c>), so a stale restore or a mixed output folder cannot silently measure another version.
	/// </summary>
	static class Linq2dbVersionCheck
	{
		/// <summary>
		/// The version the build asked for: a NuGet version or "source".
		/// </summary>
		public static string? Expected
		{
			get
			{
				return typeof(Linq2dbVersionCheck).Assembly
					.GetCustomAttributes<AssemblyMetadataAttribute>()
					.FirstOrDefault(a => a.Key == "ExpectedLinqToDBVersion")?.Value;
			}
		}

		/// <summary>
		/// The linq2db version to record with the results. It is the assembly's informational version, except for a
		/// package whose assembly reports another number than its package version (the 5.4.1.9 package carries
		/// 5.0.0.0): then "&lt;package version&gt;+&lt;the assembly's build id&gt;", so that the results name the package.
		/// </summary>
		public static string Reported { get; private set; } = "";

		/// <summary>
		/// Prints the check result and returns false when the loaded linq2db differs from the expected one.
		/// </summary>
		public static bool Run()
		{
			var expected = Expected;
			var assembly = typeof(DataConnection).Assembly;
			var actual   = RunEnvironment.GetVersion(assembly);

			if (string.IsNullOrEmpty(expected))
			{
				Console.Error.WriteLine("linq2db version check failed: the runner carries no ExpectedLinqToDBVersion metadata.");
				return false;
			}

			if (expected == "source")
			{
				Console.WriteLine($"linq2db version check: source build, assembly {actual}");
				Reported = actual;

				return true;
			}

			// The informational version of a package build is "<version>+<commit>" and drops the prerelease label of a
			// nightly ("6.7.0-dev.26497" is "6.7.0+<commit>"): compare the numeric part here and the exact package
			// version against the dependency manifest below.
			var number  = NumericPart(actual);
			var exact   = string.Equals(number, NumericPart(expected!), StringComparison.OrdinalIgnoreCase);

			// Some packages stamp their assemblies with another number (5.4.1.9 carries 5.0.0.0). That is accepted when
			// the major version agrees and the dependency manifest below names the package exactly (.NET only).
			var sameMajor = number.Split('.')[0] == NumericPart(expected!).Split('.')[0];

			if (!exact && !sameMajor)
			{
				Console.Error.WriteLine($"linq2db version check failed: built for linq2db {expected}, but the loaded assembly is {actual} ({assembly.Location}).");
				return false;
			}

			Reported = exact ? actual : expected + "+" + (actual.Contains('+') ? actual.Substring(actual.IndexOf('+') + 1) : actual);

			// The runner's own dependency manifest records the package the build restored ("linq2db/<version>").
			// .NET Framework builds have no manifest and rely on the assembly check alone.
			var entry    = Assembly.GetEntryAssembly()?.Location;
			var manifest = string.IsNullOrEmpty(entry) ? null : Path.ChangeExtension(entry, ".deps.json");

			if (!exact && (manifest == null || !File.Exists(manifest)))
			{
				Console.Error.WriteLine($"linq2db version check failed: built for linq2db {expected}, but the loaded assembly is {actual} ({assembly.Location}) and there is no dependency manifest to confirm the package.");
				return false;
			}

			if (manifest != null && File.Exists(manifest))
			{
				var match = Regex.Match(File.ReadAllText(manifest), "\"linq2db/([^\"]+)\"");

				if (!match.Success || !string.Equals(match.Groups[1].Value, expected, StringComparison.OrdinalIgnoreCase))
				{
					Console.Error.WriteLine($"linq2db version check failed: built for linq2db {expected}, but {manifest} lists linq2db {(match.Success ? match.Groups[1].Value : "nothing")}.");
					return false;
				}
			}

			Console.WriteLine($"linq2db version check: package {expected}, assembly {actual}");
			return true;
		}

		/// <summary>
		/// "6.7.0-dev.26497+abc" becomes "6.7.0"; a trailing ".0" of a four-part version is dropped, as NuGet does.
		/// </summary>
		static string NumericPart(string version)
		{
			var end = version.IndexOfAny(new[] { '-', '+' });

			if (end >= 0)
				version = version.Substring(0, end);

			while (version.EndsWith(".0", StringComparison.Ordinal) && version.Count(c => c == '.') > 2)
				version = version.Substring(0, version.Length - 2);

			return version;
		}
	}
}
