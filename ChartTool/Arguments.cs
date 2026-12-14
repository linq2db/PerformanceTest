using System;

namespace ChartTool
{
	static class Arguments
	{
		/// <summary>
		/// Takes the value of the option at <paramref name="index"/> and advances the index.
		/// Fails when there is no next argument or the next argument is another option.
		/// </summary>
		public static bool TryTakeValue(string[] args, ref int index, out string value)
		{
			if (index + 1 < args.Length && !args[index + 1].StartsWith("--", StringComparison.Ordinal))
			{
				value = args[++index];
				return true;
			}

			value = "";
			return false;
		}
	}
}
