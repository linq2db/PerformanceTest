# linq2db PerformanceTest

Compares linq2db with plain ADO.NET and other data access libraries on SQL Server, and tracks
linq2db's own performance over time. linq2db comes from NuGet (6.6.0 by default); any other
release, a nightly package or a linq2db source checkout can be chosen at build time (see "linq2db version").

Libraries: ADO.NET (baseline, in two variants: "AdoNet" and "AdoNet Param"), linq2db (Sql, Linq, Linq Inline, Compiled, Compiled Inline), EF Core
(Sql, Linq, Compiled), Dapper, PetaPoco; on .NET Framework 4.8 also EF6, LINQ to SQL and BLToolkit.
Target frameworks: `net10.0` and `net481`.

## Running

```
dotnet build ConsoleRunner/ConsoleRunner.csproj -c Release
dotnet ConsoleRunner/bin/6.6.0/Release/net10.0/ConsoleRunner.dll [--connection "<connection string>"] [--group "<group name>"] [perform]
```

`--group` runs one test group only, for example `--group "Single Column"`; an unknown name lists the
groups and exits with code 2. Option names are case-insensitive. Any other argument is an error
(exit code 2), and arguments are never printed, since the connection string may hold a password.
`RunAll.cmd` builds the solution and runs both frameworks five times, interleaved.
`UI.cmd` starts the WPF viewer for `Result/Result.sqlite`.

The SQL Server connection string is taken from, in this order:

1. `--connection "<value>"` or `--connection=<value>`;
2. the `PERFTEST_CONNECTION_STRING` environment variable;
3. `Server=.;Database=PerformanceTest;Trusted_Connection=True;TrustServerCertificate=True;`.

The database named in it is created and filled on the first run (two tables of one million rows).
The test marks a database it creates (table `PerformanceTestOwner`) and drops and recreates only a
marked database whose data is out of date. An existing unmarked database is used as is when it holds
the current test data (as databases from earlier versions of this test do); otherwise the run stops
without changing it.

## linq2db version

The linq2db under test is the MSBuild property `LinqToDBVersion` (default `6.6.0`; before this the solution
needed a linq2db checkout in `../linq2db` and always measured its source, which no longer happens by default):

```
dotnet build ConsoleRunner/ConsoleRunner.csproj -c Release -p:LinqToDBVersion=6.5.1          # a NuGet release
dotnet build ConsoleRunner/ConsoleRunner.csproj -c Release -p:LinqToDBVersion=source -p:LinqToDBSourceDir=<path to a linq2db checkout>
dotnet build ConsoleRunner/ConsoleRunner.csproj -c Release -p:LinqToDBVersion=6.7.0-dev.26497 \
    -p:TargetFrameworks=net10.0 -p:RestoreAdditionalProjectSources=<nightly feed URL>             # a nightly package
```

`LinqToDBSourceDir` defaults to `../linq2db`. The nightly feed is the linq2db Azure Artifacts feed; its
`linq2db.Remote.Wcf` packages are not published for every nightly, so a nightly is built for `net10.0` only
(`-p:TargetFrameworks=net10.0`). Do not pass `-p:TargetFrameworks` with a `source` build: it reaches the linq2db source projects too
(their code generators target netstandard2.0) and the build fails with NETSDK1005.

Every version builds into its own `obj/<version>/` and `bin/<version>/` (set before restore), so runners of
different versions can sit side by side and never share restore results:
`ConsoleRunner/bin/<version>/Release/net10.0/ConsoleRunner.dll`.

The version is checked twice. The build fails when the `linq2db` in `project.assets.json` is not the requested
one (or is a package in a `source` build). The runner then checks, before any database work, that the loaded
`linq2db` assembly and, on .NET, its own `ConsoleRunner.deps.json` match the version it was built for, prints
`linq2db version check: ...` and otherwise exits with code 3. `TestRunInfo` records the assembly's
informational version as "linq2db" and "package" or "source" as "linq2db origin".

### Several versions in one run

`tools/RunVersions.sh` builds the runner for each version and runs them in turns against one server (net10.0 only):

```
tools/RunVersions.sh --connection "<connection string>" --out <folder> --rounds 5 [--group "Single Column"] [--cpus 0-7] 5.4.1.9 6.0.0 6.5.1 6.6.0 source
```

A round runs one process per version; the order alternates between rounds (forward, then reversed). The results of
a version go to `<folder>/<version>/Result.sqlite`, every round into the same file (the processes share their
environment record, so `compare` takes the noise band from them); logs are in `<folder>/logs`. `source` uses the
checkout in `LINQ2DB_SOURCE_DIR`. `--dry-run` prints the commands only. The runner's own `--result <folder>` option
sets where `Result.sqlite` and the tables go.

Versions that build: 5.4.1.9 (the oldest supported), 6.0.0 to 6.6.0 and `source`. The harness code differs between 5.x
and 6.x in two places, switched by the `LINQ2DB_V5` symbol that the build defines for 5.x: the extension helpers
live in `LinqToDB.Extensions` (6.x: `LinqToDB.Internal.Extensions`), and the raw-SQL async tests read rows with
`QueryForEachAsync` because 5.x has no `QueryToAsyncEnumerable` (both read row by row, but compare 5.x and 6.x on
these tests with that in mind). The 5.4.1.9 package stamps its assembly 5.0.0.0, so the version check accepts it
by major version when the dependency manifest names the package, and the results record `5.4.1.9+<build id>`.

## Results

**Provisional: measured through docker-proxy, to be replaced by the clean run.** The charts below come
from three back-to-back processes of one Linux run (net10.0, SQL Server 2025 in a Docker container on the same
machine, reached through docker-proxy rather than the host network). The proxy adds latency to every
round trip, which compresses the differences between libraries in the call-bound tests. This run predates
"AdoNet Param", so that column is absent.

Each chart is one test group. A panel is one test method (calls and row limit in its title); a bar is the
median time of one call over the processes, and the number after it is the ratio to the "AdoNet" baseline of
the same panel. Every panel has its own scale. The environment (runtime, OS, CPU, SQL Server, linq2db
version, date) is printed under each chart.

[![Single Column](Charts/single-column.svg)](Charts/single-column.svg)
[![Narrow List](Charts/narrow-list.svg)](Charts/narrow-list.svg)
[![Wide List](Charts/wide-list.svg)](Charts/wide-list.svg)
[![Linq Query](Charts/linq-query.svg)](Charts/linq-query.svg)

Raw results: [`Charts/Result.sqlite`](Charts/Result.sqlite) (every sample and the environment of each run).
The charts are generated from it; `Charts/note.txt` is the provisional label printed on them (delete it for
a final set):

```
dotnet run --project ChartTool -c Release -- Charts/Result.sqlite Charts
```

The tool takes the platform of the newest run (or `--platform "NET 10.0"`), pools the runs with an
identical environment and library versions, and writes one SVG per group. The output depends only on the
data, so the same database gives byte-identical files.

### Comparing result files

```
dotnet run --project ChartTool -c Release -- compare A/Result.sqlite B/Result.sqlite [--aa A/Result.sqlite A-copy/Result.sqlite] [--raw] [--min-change 5] [--changes-only] [--out report.md]
dotnet run --project ChartTool -c Release -- trend trend-charts Old/Result.sqlite New/Result.sqlite ... [--providers L2DB]
```

`compare` matches tests of two files by group, method and provider and prints a markdown table with the median
over the process runs on each side, the ratio B/A, the noise band and a verdict.

- **Normalised by default.** Each provider's time in a process is divided by the "AdoNet" time of the same
  process, group and test, so a drift of the machine or the server between processes cancels out; the table
  shows these ratios and, next to B/A, the raw ratio of the plain times. The "AdoNet" row stays raw and shows
  the drift itself. `--raw` compares the plain times of one call instead.
- **Band.** With `--aa <A> <A-copy>` (an A/A pair of the same session, as `tools/RunVersions.sh --aa` writes it)
  the band of a test is the change the same test shows between the two copies, at least the 90th percentile of the
  group's A/A changes (one pair is a single draw per test; normalised tests and the raw "AdoNet" row have separate
  floors). The floor is an empirical choice, not a confidence
  interval: one floor serves the whole group, quiet and noisy tests alike, so the test is conservative. The pair
  should have as many process runs per side as A and B; `compare` warns when it does not. Without `--aa`, the band
  comes from the repeated process runs of each side (half of their range relative to the median, both sides
  combined); a side with fewer than two process runs gives no band and no label. A test is labelled faster or
  slower only when its change exceeds the larger of `--min-change` percent and twice the band.
- **Group index.** The geometric mean of B/A over the group's linq2db tests (every provider whose name starts with
  `L2DB`). Its band, with `--aa` only, is the larger of the A/A pair's own index change and the standard error of the
  A/A log ratios over the group's test methods; it is labelled by the same rule. A group has few test methods (Linq
  Query: 7), so that standard error rests on a handful of values and is itself uncertain by roughly a quarter;
  read the index band as directional.
- **Measurement format.** Runs record how they were measured ("Measurement format" in `TestRunInfo`; runs without
  it are format 1, one timed run per provider and process). `compare` warns when the files differ: their absolute
  times are not comparable.

The environment
differences of the two files (library versions, linq2db settings) are listed first, so a comparison of unlike
configurations is visible as such.

`trend` writes one SVG per group, with one panel per test, the linq2db version of each file on the x axis and
one line per provider (those whose name starts with `--providers`, default `L2DB`). The y value is the time
relative to the "AdoNet" baseline of the same process run, so a change of the machine between runs cancels out.

## Method

- **Same work for everyone.** Every library runs the same query and reads every row it returns.
  List tests stream: rows are enumerated one by one and discarded, nobody builds a `List<T>`
  (Dapper uses `buffered: false`). The one exception is "BLToolkit Sql" (.NET Framework only), whose
  raw-SQL API fills a list (`ExecuteList`). Single-value tests read the value. `SimpleLinqQuery`
  reads the first row of an unlimited query and stops, for every library including the ADO.NET
  baseline; `SimpleLinqQueryTop` limits the query on the server instead and reads all it returns.
  "LoWcf Linq" (linq2db over WCF, .NET Framework only, off by default) cannot stop early: the service
  reads and sends the whole result before the client sees the first row, so in `SimpleLinqQuery` it
  transfers every row.
- **Same query shape.** The LINQ and compiled variants of every library run the same query.
  Single-value tests call `First()` (`FirstAsync()` in the async tests) on the query, so the
  library asks the server for one row (`TOP (1)`); list and LINQ query tests enumerate the query.
  Raw-SQL providers run the fixed SQL text (`SELECT ID FROM Narrow WHERE ID = 1`).
- **Idiomatic settings.** Change tracking is off unless a test asks for it (EF Core and EF6
  `NoTracking`, LINQ to SQL `ObjectTrackingEnabled = false`). EF Core contexts share one prebuilt
  `DbContextOptions`; context pooling is not used, because linq2db creates a plain `DataConnection`
  per context too. Compiled queries are measured separately where the library has them; they are
  held in static fields and compiled once per process, as an application keeps them, so their
  translation happens during warmup and never inside a timed run.
- **linq2db configuration.** The main linq2db providers run with the library defaults
  (`InlineParameters = false`, `ParameterizeTakeSkip = true`): captured values and Take/Skip go to
  the server as parameters. "L2DB Linq Inline" and "L2DB Compiled Inline" run the LINQ and the
  compiled tests with `InlineParameters = true` and `ParameterizeTakeSkip = false`, which put these
  values into the SQL text; they are there for comparison only. "LoWcf Linq" uses the library
  defaults on both sides. Earlier runs measured the main providers with the inline configuration;
  the row "linq2db settings" in `TestRunInfo` records which one a run used.
- **ADO.NET baseline in the LINQ query tests.** The hand-written SQL of `ComplicatedLinqFast` and
  `ComplicatedLinqSlow` passes Take/Skip and the row limit as parameters, as linq2db's default
  configuration does, and keeps the constants of the query as literals, as linq2db does too.
  (`SimpleLinqQueryTop` has always passed its row count as a parameter.) Results of the two
  complicated queries recorded before this change used literal values in the baseline (matching the inline configuration then used by the main
  linq2db providers), so their "AdoNet" column is not comparable across that change.
  The list tests keep the fixed SQL (`TOP (<n>)` as a literal) that all raw-SQL providers run.
- **Two ADO.NET baselines.** linq2db's default configuration sends `Take` as a parameter, so in the list
  tests (Narrow List, Wide List) "L2DB Linq" and "L2DB Compiled" run `TOP (@take)` while the raw-SQL
  providers run `TOP (<n>)` with a literal. "AdoNet" keeps the literal and is the floor for the raw-SQL
  providers; "AdoNet Param" runs the same reader loop with `TOP (@take)` as an `Int` parameter and is the
  floor for the linq2db variants that parameterize. The other tests need no second variant: the single-value
  and LINQ query baselines already pass parameters wherever linq2db does. Runs recorded before "AdoNet Param"
  existed have no such column.
- **Connection pools.** Every library uses its own `Application Name`, and so its own pool. The
  variants of one library share it: all linq2db providers use one pool, all EF Core providers another.
- **Samples.** A test's repeat count is split into batches of `max(1, repeat / 15)` calls, and each
  provider runs 15 timed batches per process (`--repetitions <n>` on the runner and on
  `tools/RunVersions.sh`). Right before each batch the same method runs with zero calls; that times
  what the method does around its calls, such as opening the context or connection that the "Fast" and
  "Param" single-value tests share between calls. The stored time is (median batch − median zero-call
  time) × repeat / batch + median zero-call time: the work of the full repeat count plus that fixed cost
  once, as one timed run of the full repeat count had it. Every batch and zero-call run is kept (see
  "Result data"). A test with fewer calls than repetitions runs one call per batch and so does more
  work than before (the 1,000,000-row list tests run 15 times instead of once). The absolute times are
  still not those of earlier versions (warmup, order, garbage collection before every batch); the runs
  say so in "Measurement format".
- **Warmup.** Before its first timed batch every provider runs the same batch at least twice
  (`--warmup <n>`; 0 turns warmup off) and then until one second has passed, so tiered JIT, caches and
  pools have settled. All providers of a test warm up before the first timed batch of any of them, so
  they are all loaded while each is timed.
- **Order.** Providers keep their declaration order, and the timed batches are interleaved: repetition
  *r* runs every provider once, starting at provider *r* / 2, forward on even and backward on odd
  repetitions. A slow phase of the machine or the server then hits all providers of a test alike, each
  provider follows both of its neighbours, and the first place moves round. (Earlier versions shuffled
  the providers once per group and process and timed each provider in one block, so the order, and
  any drift during the block, changed from process to process.) A full garbage collection runs before
  every timed batch. Time is measured with `Stopwatch.Elapsed`.

## Result data

`Result/Result.sqlite` holds every measurement (`TestRun` → `TestMethod` → `TestStopwatch`, times as
`TimeSpan` ticks; one `TestStopwatch` row per test, provider and process, the median sample scaled to
the full repeat count as described under "Samples") and every timed run behind it (`TestSample`:
sample number, calls in the batch, ticks; a batch size of 0 marks the zero-call run before that
sample). Per run, `TestRunInfo` records runtime, OS, CPU, GC mode, build configuration,
library versions (linq2db with its commit), linq2db settings, warmup rule, repetitions, provider order,
measurement format and SQL Server version. Files written before `TestSample` existed have one timed run per
`TestStopwatch` row and no samples; the tools read both, and the runner adds the table to an existing
file in place.
`Result/<platform>.<group>.txt` holds the last run's table.

Tick units: runs with `TestRunInfo` rows store `TimeSpan` ticks (100 ns; the row "Tick unit" says
so, "Stopwatch frequency" records the timer). Older runs have no `TestRunInfo` rows and stored raw
`Stopwatch` ticks. All of them were recorded on Windows, where the `Stopwatch` frequency is 10 MHz,
so their ticks are `TimeSpan` ticks too and the viewer shows them as such. An old run made on Linux
(1 GHz timer, 100x larger values) cannot be told apart by the viewer: delete such runs.

`Result.sqlite` is never deleted or replaced by the test. If it cannot be opened or has another
version, the run stops and asks to move the file away; a new one is created on the next run.
