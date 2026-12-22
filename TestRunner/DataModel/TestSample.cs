using System;

using LinqToDB.Mapping;

namespace TestRunner.DataModel
{
	/// <summary>
	/// One timed sample behind a <see cref="TestStopwatch"/>: the time of <see cref="Repeat"/> calls. The stopwatch row
	/// holds the median sample scaled to the method's full repeat count. Created on demand, so result databases from
	/// older versions (one stopwatch per provider, no samples) keep working.
	/// </summary>
	[Table]
	public class TestSample
	{
		[PrimaryKey(1)] public int  TestStopwatchID { get; set; }
		[PrimaryKey(2)] public int  Sample          { get; set; }
		[Column]        public int  Repeat          { get; set; }
		/// <summary>TimeSpan ticks (100 ns).</summary>
		[Column]        public long Ticks           { get; set; }
	}
}
