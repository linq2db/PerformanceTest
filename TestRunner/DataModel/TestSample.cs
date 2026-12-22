using System;

using LinqToDB.Mapping;

namespace TestRunner.DataModel
{
	/// <summary>
	/// One timed run behind a <see cref="TestStopwatch"/>: a sample of <see cref="BatchSize"/> calls, or with a batch
	/// size of 0 the zero-call run made right before sample <see cref="Sample"/> (the method's fixed cost around its
	/// calls). Created on demand, so result databases from older versions (one stopwatch per provider, no samples) keep
	/// working. The own identity key keeps rows apart even if stopwatch ids restart after the tables were emptied.
	/// </summary>
	[Table]
	public class TestSample
	{
		[PrimaryKey, Identity] public int  ID              { get; set; }
		[Column]               public int  TestStopwatchID { get; set; }
		[Column]               public int  Sample          { get; set; }
		/// <summary>Calls in this run; 0 for a zero-call run.</summary>
		[Column]               public int  BatchSize       { get; set; }
		/// <summary>TimeSpan ticks (100 ns).</summary>
		[Column]               public long Ticks           { get; set; }
	}
}
