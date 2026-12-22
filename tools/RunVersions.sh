#!/usr/bin/env bash
# Builds the ConsoleRunner for several linq2db versions and runs them in turns against one database server.
#
#   tools/RunVersions.sh --connection "<connection string>" --out <folder> [--rounds N] [--group "<group>"]
#                        [--cpus <list>] [--repetitions N] [--warmup N] [--skip-build] [--dry-run] [--aa <version>] <version>...
#
# A version is a NuGet version (5.4.1.9, 6.6.0, a nightly) or "source" (a linq2db checkout, LINQ2DB_SOURCE_DIR).
# Every round runs one process per version; the order alternates between rounds (forward, then reversed), so slow
# drift of the machine hits every version alike. The results of one version go to <out>/<version>/Result.sqlite,
# all rounds into the same file: the processes share the environment record, so ChartTool pools them as repeated
# runs of one measurement and gets the noise band from them. Compare two versions or draw the trend with
#   ChartTool compare <out>/5.4.1.9/Result.sqlite <out>/6.6.0/Result.sqlite
#   ChartTool trend <charts folder> <out>/<version>/Result.sqlite ...
# The connection string may also come from PERFTEST_CONNECTION_STRING; it is never printed. Logs: <out>/logs.
# --aa <version> runs one built version twice, under the labels <version> and <version>-copy (bin/<version> is copied
# to bin/<version>-copy, nothing is rebuilt), to measure the noise of the setup; it can stand alone or join other versions.
# A failed process is logged and skipped; the remaining versions and rounds still run, and the exit status is 1 at the end.
# CPUS pins the runner (taskset -c), for example 0-7; builds stay unpinned.
# --repetitions and --warmup go to every runner process (timed samples per test and provider, untimed batches before).
#   ChartTool compare <out>/6.6.0/Result.sqlite <out>/source/Result.sqlite --aa <out>/6.6.0/Result.sqlite <out>/6.6.0-copy/Result.sqlite
# takes the noise band from the A/A pair of the same session.
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
framework="net10.0"
rounds=1
out=""
group=""
cpus=""
skip_build=0
dry_run=0
connection="${PERFTEST_CONNECTION_STRING:-}"
versions=()
aa=""
repetitions=""
warmup=""
failures=()

usage() {
    sed -n '2,21p' "${BASH_SOURCE[0]}" | sed 's/^# \{0,1\}//'
    exit 2
}

while [ $# -gt 0 ]; do
    case "$1" in
        --connection) connection="${2:?}"; shift 2 ;;
        --out)        out="${2:?}";        shift 2 ;;
        --rounds)     rounds="${2:?}";     shift 2 ;;
        --group)      group="${2:?}";      shift 2 ;;
        --cpus)       cpus="${2:?}";       shift 2 ;;
        --repetitions) repetitions="${2:?}"; shift 2 ;;
        --warmup)     warmup="${2:?}";     shift 2 ;;
        --skip-build) skip_build=1;        shift ;;
        --dry-run)    dry_run=1;           shift ;;
        --aa)         aa="${2:?}";         shift 2 ;;
        -h|--help)    usage ;;
        -*)           echo "Unknown option $1" >&2; usage ;;
        *)            versions+=("$1");    shift ;;
    esac
done

[ ${#versions[@]} -gt 0 ] || [ -n "$aa" ] || usage

# The A/A version is built and run as an ordinary version; its copy is added after the build.
if [ -n "$aa" ]; then
    case " ${versions[*]-} " in *" $aa "*) ;; *) versions+=("$aa") ;; esac
fi
[ -n "$out" ] || usage
[[ "$rounds" =~ ^[1-9][0-9]*$ ]] || { echo "--rounds must be a positive integer" >&2; exit 2; }

if [ "$dry_run" = 0 ] && [ -z "$connection" ]; then
    echo "No connection string: pass --connection or set PERFTEST_CONNECTION_STRING." >&2
    exit 2
fi

export MSBUILDDISABLENODEREUSE=1
# By environment, not by argument: an argument shows in the process list.
export PERFTEST_CONNECTION_STRING="$connection"
mkdir -p "$out/logs"
out="$(cd "$out" && pwd)"

build() {
    local v="$1"
    local args=(build "$root/ConsoleRunner/ConsoleRunner.csproj" -c Release "-p:LinqToDBVersion=$v" -nodeReuse:false -v:q)

    if [ "$v" = "source" ]; then
        # A source build takes no TargetFrameworks override (it would reach the linq2db projects); pick the framework instead.
        args+=(-f "$framework")
        [ -n "${LINQ2DB_SOURCE_DIR:-}" ] && args+=("-p:LinqToDBSourceDir=$LINQ2DB_SOURCE_DIR")
    else
        args+=("-p:TargetFrameworks=$framework")
    fi

    echo "Building linq2db $v"
    if [ "$dry_run" = 1 ]; then
        echo "  dotnet ${args[*]}"
        return 0
    fi

    dotnet "${args[@]}" > "$out/logs/build-$v.log" 2>&1 || { tail -20 "$out/logs/build-$v.log" >&2; echo "Build of linq2db $v failed." >&2; exit 1; }
}

if [ "$skip_build" = 0 ]; then
    for v in "${versions[@]}"; do build "$v"; done
fi

if [ -n "$aa" ]; then
    aa_src="$root/ConsoleRunner/bin/$aa"
    aa_dst="$root/ConsoleRunner/bin/$aa-copy"
    echo "A/A: copying bin/$aa to bin/$aa-copy"

    if [ "$dry_run" = 0 ]; then
        [ -d "$aa_src" ] || { echo "Missing $aa_src (run without --skip-build)." >&2; exit 1; }
        rm -rf "$aa_dst"
        cp -a "$aa_src" "$aa_dst"
    fi

    versions+=("$aa-copy")
fi

for round in $(seq 1 "$rounds"); do
    order=("${versions[@]}")

    if [ $((round % 2)) = 0 ]; then
        order=()
        for ((i = ${#versions[@]} - 1; i >= 0; i--)); do order+=("${versions[$i]}"); done
    fi

    for v in "${order[@]}"; do
        dll="$root/ConsoleRunner/bin/$v/Release/$framework/ConsoleRunner.dll"
        cmd=(dotnet "$dll" --result "$out/$v")
        [ -n "$group" ] && cmd+=(--group "$group")
        [ -n "$repetitions" ] && cmd+=(--repetitions "$repetitions")
        [ -n "$warmup" ] && cmd+=(--warmup "$warmup")
        [ -n "$cpus" ] && cmd=(taskset -c "$cpus" "${cmd[@]}")

        echo "Round $round/$rounds: linq2db $v"

        if [ "$dry_run" = 1 ]; then
            echo "  ${cmd[*]}"
            continue
        fi

        if [ ! -f "$dll" ]; then
            echo "Missing $dll (run without --skip-build)." >&2
            failures+=("$v round $round: missing $dll")
            continue
        fi

        if ! "${cmd[@]}" > "$out/logs/run-$v-round$round.log" 2>&1; then
            tail -20 "$out/logs/run-$v-round$round.log" >&2
            echo "Run of linq2db $v (round $round) failed; continuing." >&2
            failures+=("$v round $round: see $out/logs/run-$v-round$round.log")
        fi
    done
done

echo "Done. Results: $out/<version>/Result.sqlite"

if [ ${#failures[@]} -gt 0 ]; then
    echo "${#failures[@]} run(s) failed:" >&2
    printf '  %s\n' "${failures[@]}" >&2
    exit 1
fi
