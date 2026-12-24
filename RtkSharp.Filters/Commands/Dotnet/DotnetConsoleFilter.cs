using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using RtkSharp.Core;

namespace RtkSharp.Filters.Commands.Dotnet;

/// <summary>
/// Filters already-captured console output of an arbitrary <c>dotnet</c> command, dispatching on the
/// subcommand. This backs <c>RtkFilters.Filter("dotnet", ...)</c>.
/// </summary>
/// <remarks>
/// <para>
/// Unlike the CLI proxy, a library caller ran the command itself, so there is no injected TRX logger
/// or binlog: the console text is all there is, and it may be cut short by the caller's own capture cap.
/// </para>
/// <para>
/// The contract: a non-zero exit code yields a named failing test, a real diagnostic, or the raw
/// output (noise removed). It never yields <c>ok</c> or a summary reporting nothing wrong. Output that
/// is not recognized is passed through.
/// </para>
/// </remarks>
internal static class DotnetConsoleFilter
{
    private const int MaxDetailedFailures = 10;
    private const int MaxListedFailures = 40;
    private const int MaxMessageLines = 12;
    private const int MaxFrames = 3;
    private const int MaxLineLength = 300;
    private const int MaxErrors = 20;
    private const int MaxWarnings = 10;
    private const int PassthroughHead = 14_000;
    private const int PassthroughTail = 6_000;

    private static readonly Regex VsTestFailedHead = new(
        @"^ {1,4}Failed\s+(?<name>\S.*?)\s+\[(?:<\s*)?\d[^\[\]]*\]\s*$", RegexOptions.Compiled);

    private static readonly Regex VsTestResultHead = new(
        @"^ {1,4}(?:Failed|Passed|Skipped)\s+\S.*\s\[[^\[\]]*\d[^\[\]]*\]\s*$", RegexOptions.Compiled);

    private static readonly Regex MtpFailedHead = new(
        @"^failed\s+(?<name>\S.*?)\s+\((?:\d+(?:ms|d|h|m|s)\s*)+\)\s*$", RegexOptions.Compiled);

    private static readonly Regex MtpBlockEnd = new(
        @"^(?:(?:failed|passed|skipped)\s|Exit code:|Test run summary:|Test run completed|In process file artifacts|Out of process file artifacts|Running tests from |\S.*\.(?:dll|exe)\s+\([^)]*\)\s+(?:failed|passed|succeeded|Zero tests ran))",
        RegexOptions.Compiled);

    private static readonly Regex XunitFailLine = new(
        @"^\[xUnit\.net [\d:.]+\]\s+(?<name>\S.*?)\s+\[FAIL\]\s*$", RegexOptions.Compiled);

    private static readonly Regex VsTestSummary = new(
        @"^\s*(?:Passed|Failed|Skipped)!\s*-\s*Failed:\s*(?<failed>\d+),\s*Passed:\s*(?<passed>\d+),\s*Skipped:\s*(?<skipped>\d+),\s*Total:\s*(?<total>\d+),\s*Duration:\s*(?<duration>.+?)(?:\s+-\s+.*)?$",
        RegexOptions.Compiled);

    private static readonly Regex VsTestTotalTests = new(@"^Total tests:\s*(?<n>\d+|Unknown)\s*$", RegexOptions.Compiled);

    private static readonly Regex TotalsField = new(
        @"^\s+(?<key>total|failed|succeeded|passed|skipped|duration|total time)\s*:\s*(?<value>.+?)\s*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex TerminalLoggerSummary = new(
        @"^\s*Test summary:\s*total:\s*(?<total>\d+),\s*failed:\s*(?<failed>\d+),\s*(?:succeeded|passed):\s*(?<passed>\d+),\s*skipped:\s*(?<skipped>\d+),\s*duration:\s*(?<duration>.+)$",
        RegexOptions.Compiled);

    // An MSBuild canonical diagnostic: "origin(line,col): error CODE: message [project]". A code or a
    // source location is required, so prose such as "Expected: error: ..." does not match.
    private static readonly Regex Diagnostic = new(
        @"^\s*(?:\d+>)?(?:(?<origin>\S.*?)\s*:\s*)?(?:fatal\s+)?(?<kind>error|warning)(?:\s+(?<code>[A-Za-z]+\d+))?\s*:\s*(?<msg>.*?)(?:\s*\[(?<project>[^\[\]]*proj[^\[\]]*)\])?\s*$",
        RegexOptions.Compiled);

    private static readonly Regex Location = new(@"^(?<file>.*?)\((?<line>\d+)(?:,(?<column>\d+))?(?:,\d+,\d+)?\)$", RegexOptions.Compiled);

    private static readonly Regex NoisyLine = new(
        @"^\s*(?:Determining projects to restore\.\.\.|Restored .+proj \(in .+\)\.|All projects are up-to-date for restore\.|\S.* -> .+\.(?:dll|exe)|\d+ of \d+ projects are up-to-date for restore\.)\s*$",
        RegexOptions.Compiled);

    private static readonly string[] FrameworkFramePrefixes =
    {
        "at System.", "at Microsoft.VisualStudio.", "at Microsoft.Testing.", "at NUnit.", "at Xunit.",
        "at InvokeStub_", "at lambda_method",
    };

    // Lines that explain why a run failed without any individual test failing.
    private static readonly string[] RunProblemMarkers =
    {
        "The active test run was aborted", "Test host process crashed", "Testhost process for source(s)",
        "Test Run Aborted", "Catastrophic failure", "[FATAL ERROR]", "You must install or update .NET",
        "provided was not found", "The argument ", "Unhandled exception", "Test Run Failed.",
    };

    private sealed record Failure(string Name, List<string> Message, List<string> Frames);

    private sealed class Totals
    {
        public int Passed;
        public int Failed;
        public int Skipped;
        public int Total;
        public int Assemblies;
        public string? Duration;
    }

    private sealed record Diag(string Kind, string Code, string Origin, string Message);

    /// <summary>Filters the captured output of one <c>dotnet</c> invocation.</summary>
    /// <param name="args">The arguments following <c>dotnet</c>.</param>
    /// <param name="stdout">Captured stdout.</param>
    /// <param name="stderr">Captured stderr.</param>
    /// <param name="exitCode">The exit code.</param>
    /// <returns>The filtered text.</returns>
    public static string Filter(string[] args, string stdout, string stderr, int exitCode)
    {
        var raw = stdout.Length > 0 && stderr.Length > 0 && !stdout.EndsWith('\n')
            ? stdout + "\n" + stderr
            : stdout + stderr;

        var verb = args.Length > 0 ? args[0].ToLowerInvariant() : string.Empty;
        return verb switch
        {
            "test" or "vstest" => FilterTest(args, raw, exitCode),
            "build" or "publish" or "pack" => FilterBuild(verb, raw, exitCode),
            "restore" => FilterRestore(raw, exitCode),
            _ => raw,
        };
    }

    private static string[] Lines(string raw) =>
        Utils.StripAnsi(raw.Replace("\r\n", "\n")).Split('\n');

    private static string FilterRestore(string raw, int exitCode)
    {
        var lines = Lines(raw);
        if (exitCode == 0)
        {
            return IsBuildLog(lines) ? DotnetFilters.FilterRestore(raw, true) : raw;
        }

        var errors = Diagnostics(lines, null).Where(d => d.Kind == "error").ToList();
        return errors.Count == 0
            ? Passthrough(lines, raw)
            : Join(Section("Errors:", errors, MaxErrors), $"fail dotnet restore: {errors.Count} errors (exit code {exitCode})");
    }

    private static string FilterBuild(string verb, string raw, int exitCode)
    {
        var lines = Lines(raw);
        var diags = Diagnostics(lines, null);
        var errors = diags.Where(d => d.Kind == "error").ToList();
        var warnings = diags.Where(d => d.Kind == "warning").ToList();
        if (exitCode != 0 && errors.Count == 0)
        {
            return Passthrough(lines, raw);
        }

        // --help, -getProperty and the like print an answer, not a build log.
        if (exitCode == 0 && !IsBuildLog(lines))
        {
            return raw;
        }

        var parsed = DotnetFilters.ParseBuildFromText(raw);
        var projects = Math.Max(parsed.ProjectCount, 1);
        var status = exitCode == 0 ? "ok" : "fail";
        var verdict =
            $"{status} dotnet {verb}: {projects} projects, {errors.Count} errors, {warnings.Count} warnings ({parsed.DurationText ?? "unknown"})";

        // A publish/pack caller needs to know where the artifacts went.
        var artifacts = verb == "build"
            ? string.Empty
            : string.Join('\n', lines.Where(l => l.Contains(" -> ", StringComparison.Ordinal) || l.Contains("Successfully created package", StringComparison.Ordinal)).Select(l => l.Trim()));

        return Scrub(Join(Section("Warnings:", warnings, MaxWarnings), Section("Errors:", errors, MaxErrors), artifacts, verdict));
    }

    private static bool IsBuildLog(string[] lines) =>
        lines.All(string.IsNullOrWhiteSpace)
        || lines.Any(l => NoisyLine.IsMatch(l)
            || Diagnostic.IsMatch(l)
            || l.StartsWith("Build succeeded", StringComparison.Ordinal)
            || l.Contains("Successfully created package", StringComparison.Ordinal));

    private static string FilterTest(string[] args, string raw, int exitCode)
    {
        var lines = Lines(raw);

        // The caller explicitly asked for output that a summary would throw away.
        if (exitCode == 0 && args.Any(a =>
                a.Contains("verbosity=detailed", StringComparison.OrdinalIgnoreCase)
                || a.Contains("--collect", StringComparison.OrdinalIgnoreCase)
                || a.Contains("CollectCoverage", StringComparison.OrdinalIgnoreCase)))
        {
            return Passthrough(lines, raw);
        }

        var inFailureBlock = new bool[lines.Length];
        var failures = ParseFailures(lines, inFailureBlock);
        var totals = ParseTotals(lines, inFailureBlock);
        var diags = Diagnostics(lines, inFailureBlock);
        var errors = diags.Where(d => d.Kind == "error").ToList();
        var warnings = diags.Count(d => d.Kind == "warning");
        var noMatch = lines
            .Where((l, i) => !inFailureBlock[i]
                && (l.StartsWith("No test matches", StringComparison.Ordinal) || l.StartsWith("No test is available", StringComparison.Ordinal)))
            .Select(l => l.Trim())
            .Distinct()
            .ToList();
        var problems = lines
            .Where((l, i) => !inFailureBlock[i] && RunProblemMarkers.Any(m => l.Contains(m, StringComparison.Ordinal)) && !l.StartsWith("Test Run Failed.", StringComparison.Ordinal))
            .Select(l => "  " + Utils.Truncate(l.Trim(), MaxLineLength))
            .Distinct()
            .Take(MaxErrors)
            .ToList();
        var problemSection = problems.Count == 0 ? string.Empty : "Run problems:\n" + string.Join('\n', problems) + "\n";

        if (failures.Count > 0)
        {
            // The same test failing identically on several target frameworks is listed once.
            var distinct = failures.DistinctBy(f => (f.Name, string.Join('\n', f.Message), string.Join('\n', f.Frames))).ToList();
            var header = FailureHeader(totals, failures.Count, warnings, exitCode);
            if (distinct.Count < failures.Count)
            {
                header += $"\n{failures.Count - distinct.Count} identical failures merged";
            }

            return Scrub(Join(FailureSection(distinct), problemSection, Section("Errors:", errors, MaxErrors), string.Join('\n', noMatch), header));
        }

        // Failures were counted but none could be read: the raw text is the only useful answer.
        if (totals is { Failed: > 0 })
        {
            return Passthrough(lines, raw);
        }

        if (exitCode != 0)
        {
            if (errors.Count > 0)
            {
                var ran = totals is { Total: > 0 }
                    ? $"{totals.Passed} tests passed in the projects that ran"
                    : "no tests ran";
                return Scrub(Join(Section("Errors:", errors, MaxErrors), problemSection, $"fail dotnet test: {errors.Count} errors, {ran} (exit code {exitCode})"));
            }

            // Exit code 8 is Microsoft.Testing.Platform's "zero tests ran".
            if (exitCode == 8 && totals is { Total: 0 } && problems.Count == 0)
            {
                return "fail dotnet test: zero tests ran (exit code 8)";
            }

            return Passthrough(lines, raw);
        }

        if (totals is { Total: > 0 })
        {
            var skipped = totals.Skipped > 0 ? $", {totals.Skipped} skipped" : string.Empty;
            var summary =
                $"ok dotnet test: {totals.Passed} tests passed{skipped}, {warnings} warnings in {Math.Max(totals.Assemblies, 1)} assemblies ({totals.Duration ?? "unknown"})";
            return Join(problemSection, string.Join('\n', noMatch), summary);
        }

        if (noMatch.Count > 0 || totals is not null)
        {
            return Join(string.Join('\n', noMatch), "ok dotnet test: 0 tests ran");
        }

        // --list-tests, --help, or a shape this filter does not know.
        return Passthrough(lines, raw);
    }

    private static string FailureHeader(Totals? totals, int listed, int warnings, int exitCode)
    {
        // More failures than the totals admit means a later assembly's totals line was cut off.
        if (totals is null || totals.Failed < listed)
        {
            return $"fail dotnet test: {listed} failing tests found; run totals are not in the captured output (it may be truncated) (exit code {exitCode})";
        }

        var header =
            $"fail dotnet test: {totals.Passed} passed, {totals.Failed} failed, {totals.Skipped} skipped, {warnings} warnings in {Math.Max(totals.Assemblies, 1)} assemblies ({totals.Duration ?? "unknown"})";
        return totals.Failed > listed
            ? $"{header}\nonly {listed} of the {totals.Failed} failures could be read from the captured output"
            : header;
    }

    private static List<Failure> ParseFailures(string[] lines, bool[] inBlock)
    {
        var failures = new List<Failure>();
        for (var i = 0; i < lines.Length; i++)
        {
            var vsTest = VsTestFailedHead.Match(lines[i]);
            var mtp = vsTest.Success ? Match.Empty : MtpFailedHead.Match(lines[i]);
            if (!vsTest.Success && !mtp.Success)
            {
                continue;
            }

            var end = i + 1;
            while (end < lines.Length && !(vsTest.Success ? EndsVsTestBlock(lines[end]) : MtpBlockEnd.IsMatch(lines[end])))
            {
                end++;
            }

            var block = lines[(i + 1)..end];
            Array.Fill(inBlock, true, i, end - i);
            failures.Add(vsTest.Success
                ? ReadVsTestBlock(vsTest.Groups["name"].Value, block)
                : ReadMtpBlock(mtp.Groups["name"].Value, block));
            i = end - 1;
        }

        // xUnit's VSTest adapter also names each failure on stderr, which survives when stdout is cut.
        foreach (var line in lines)
        {
            var match = XunitFailLine.Match(line);
            if (match.Success && !failures.Any(f => f.Name == match.Groups["name"].Value))
            {
                failures.Add(new Failure(match.Groups["name"].Value, new List<string>(), new List<string>()));
            }
        }

        return failures;
    }

    private static bool EndsVsTestBlock(string line) =>
        VsTestResultHead.IsMatch(line)
        || VsTestSummary.IsMatch(line)
        || VsTestTotalTests.IsMatch(line)
        || line.StartsWith("[xUnit.net", StringComparison.Ordinal)
        || line.StartsWith("Test Run ", StringComparison.Ordinal)
        || line.StartsWith("Results File:", StringComparison.Ordinal)
        || line.StartsWith("Attachments:", StringComparison.Ordinal)
        || line.StartsWith("The active ", StringComparison.Ordinal)
        || line.StartsWith("Test run for ", StringComparison.Ordinal)
        || line.StartsWith("Testhost process", StringComparison.Ordinal);

    private static Failure ReadVsTestBlock(string name, string[] block)
    {
        var message = new List<string>();
        var frames = new List<string>();
        var section = string.Empty;
        foreach (var line in block)
        {
            var trimmed = line.Trim();
            if (trimmed is "Error Message:" or "Stack Trace:" or "Standard Output Messages:" or "Standard Error Messages:")
            {
                section = trimmed;
            }
            else if (trimmed.Length == 0)
            {
                continue;
            }
            else if (section == "Error Message:")
            {
                message.Add(message.Count == 0 ? Outdent(line, 3) : line.TrimEnd());
            }
            else if (section == "Stack Trace:" && trimmed.StartsWith("at ", StringComparison.Ordinal))
            {
                frames.Add(trimmed);
            }
        }

        return new Failure(name, message, RelevantFrames(frames));
    }

    private static Failure ReadMtpBlock(string name, string[] block)
    {
        // MTP prints the message, then "  from <module>", then the message again above the stack.
        var message = block
            .TakeWhile(l => !l.StartsWith("  from ", StringComparison.Ordinal) && !l.TrimStart().StartsWith("at ", StringComparison.Ordinal))
            .Where(l => l.Trim().Length > 0)
            .Select((l, i) => i == 0 ? Outdent(l, 2) : l.TrimEnd())
            .ToList();
        var frames = block.Select(l => l.Trim()).Where(l => l.StartsWith("at ", StringComparison.Ordinal)).ToList();
        return new Failure(name, message, RelevantFrames(frames));
    }

    // Removes the runner's own indentation. It only indents a message's first line; stripping the
    // others would shift diff carets away from the text they point at.
    private static string Outdent(string line, int width)
    {
        var strip = 0;
        while (strip < width && strip < line.Length && line[strip] == ' ')
        {
            strip++;
        }

        return line[strip..].TrimEnd();
    }

    private static List<string> RelevantFrames(List<string> frames)
    {
        var own = frames.Where(f => !FrameworkFramePrefixes.Any(p => f.StartsWith(p, StringComparison.Ordinal))).ToList();
        var withSource = own.Where(f => f.Contains(" in ", StringComparison.Ordinal)).ToList();
        var chosen = withSource.Count > 0 ? withSource : own.Count > 0 ? own : frames;

        // The innermost frames say where it threw; the outermost own frame is the test itself.
        return chosen.Count <= MaxFrames
            ? chosen
            : chosen.Take(MaxFrames - 1).Append(chosen[^1]).ToList();
    }

    private static string FailureSection(List<Failure> failures)
    {
        var builder = new StringBuilder("Failed Tests:\n");
        foreach (var failure in failures.Take(MaxDetailedFailures))
        {
            builder.Append("  ").Append(Utils.Truncate(failure.Name, MaxLineLength)).Append('\n');
            foreach (var line in failure.Message.Take(MaxMessageLines))
            {
                builder.Append("    ").Append(Utils.Truncate(line.TrimEnd(), MaxLineLength)).Append('\n');
            }

            if (failure.Message.Count > MaxMessageLines)
            {
                builder.Append($"    … +{failure.Message.Count - MaxMessageLines} more message lines\n");
            }

            foreach (var frame in failure.Frames)
            {
                builder.Append("      ").Append(Utils.Truncate(frame, MaxLineLength)).Append('\n');
            }
        }

        if (failures.Count > MaxDetailedFailures)
        {
            builder.Append("Other failed tests:\n");
            foreach (var failure in failures.Skip(MaxDetailedFailures).Take(MaxListedFailures))
            {
                builder.Append("  ").Append(Utils.Truncate(failure.Name, MaxLineLength)).Append('\n');
            }

            var unlisted = failures.Count - MaxDetailedFailures - MaxListedFailures;
            if (unlisted > 0)
            {
                builder.Append($"  … +{unlisted} more failed tests\n");
            }
        }

        return builder.ToString();
    }

    private static Totals? ParseTotals(string[] lines, bool[] inBlock)
    {
        Totals? perAssembly = null;
        Totals? blocks = null;
        Totals? overall = null;

        for (var i = 0; i < lines.Length; i++)
        {
            if (inBlock[i])
            {
                continue;
            }

            var vsTest = VsTestSummary.Match(lines[i]);
            if (vsTest.Success)
            {
                perAssembly ??= new Totals();
                Add(perAssembly, vsTest);
                continue;
            }

            var terminal = TerminalLoggerSummary.Match(lines[i]);
            if (terminal.Success)
            {
                overall = new Totals();
                Add(overall, terminal);
                continue;
            }

            var mtp = lines[i].StartsWith("Test run summary:", StringComparison.Ordinal);
            var totalTests = VsTestTotalTests.Match(lines[i]);
            if (!mtp && !totalTests.Success)
            {
                continue;
            }

            var block = new Totals();
            if (totalTests.Success)
            {
                block.Total = ParseInt(totalTests.Groups["n"].Value);
            }

            // The fields are the indented lines that follow; MTP may list modules and "error: N" first.
            for (var j = i + 1; j < lines.Length && (lines[j].Length == 0 || lines[j][0] == ' '); j++)
            {
                var field = TotalsField.Match(lines[j]);
                if (!field.Success)
                {
                    continue;
                }

                var value = field.Groups["value"].Value;
                switch (field.Groups["key"].Value.ToLowerInvariant())
                {
                    case "total": block.Total = ParseInt(value); break;
                    case "failed": block.Failed = ParseInt(value); break;
                    case "succeeded" or "passed": block.Passed = ParseInt(value); break;
                    case "skipped": block.Skipped = ParseInt(value); break;
                    case "duration" or "total time": block.Duration = value; break;
                }
            }

            if (mtp)
            {
                block.Assemblies = lines.Count(l => l.StartsWith("Running tests from ", StringComparison.Ordinal));
                overall = block;
            }
            else
            {
                blocks ??= new Totals();
                blocks.Total += block.Total;
                blocks.Passed += block.Passed;
                blocks.Failed += block.Failed;
                blocks.Skipped += block.Skipped;
                blocks.Duration = block.Duration;
                blocks.Assemblies++;
            }
        }

        return overall ?? perAssembly ?? blocks;
    }

    private static void Add(Totals totals, Match match)
    {
        totals.Passed += ParseInt(match.Groups["passed"].Value);
        totals.Failed += ParseInt(match.Groups["failed"].Value);
        totals.Skipped += ParseInt(match.Groups["skipped"].Value);
        totals.Total += ParseInt(match.Groups["total"].Value);
        totals.Duration = match.Groups["duration"].Value.Trim();
        totals.Assemblies++;
    }

    private static int ParseInt(string value) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0;

    private static List<Diag> Diagnostics(string[] lines, bool[]? excluded)
    {
        var result = new List<Diag>();
        var seen = new HashSet<Diag>();
        for (var i = 0; i < lines.Length; i++)
        {
            if (excluded?[i] == true || lines[i].StartsWith("[xUnit.net", StringComparison.Ordinal))
            {
                continue;
            }

            var match = Diagnostic.Match(lines[i]);
            if (!match.Success)
            {
                continue;
            }

            var origin = match.Groups["origin"].Value;
            var code = match.Groups["code"].Value;
            if (code.Length == 0 && !Location.IsMatch(origin))
            {
                continue;
            }

            var message = match.Groups["msg"].Value;

            // MSB1001 and friends name the offending switch a few lines further down.
            if (code.StartsWith("MSB1", StringComparison.Ordinal))
            {
                var detail = lines.Skip(i + 1).Take(8).FirstOrDefault(l => l.StartsWith("Switch:", StringComparison.Ordinal));
                if (detail is not null)
                {
                    message = $"{message} {detail.Trim()}";
                }
            }

            var diag = new Diag(match.Groups["kind"].Value, code, origin, message);
            if (seen.Add(diag))
            {
                result.Add(diag);
            }
        }

        return result;
    }

    private static string Section(string title, List<Diag> diags, int cap)
    {
        if (diags.Count == 0)
        {
            return string.Empty;
        }

        var builder = new StringBuilder(title).Append('\n');
        foreach (var diag in diags.Take(cap))
        {
            var origin = diag.Origin.Length == 0 ? string.Empty : diag.Origin + ": ";
            var code = diag.Code.Length == 0 ? string.Empty : " " + diag.Code;
            builder.Append("  ").Append(origin).Append(diag.Kind).Append(code).Append(": ")
                .Append(Utils.Truncate(diag.Message, MaxLineLength)).Append('\n');
        }

        if (diags.Count > cap)
        {
            builder.Append($"  … +{diags.Count - cap} more\n");
        }

        return builder.ToString();
    }

    // Unrecognized output: keep it, minus restore/build progress and warning lines.
    private static string Passthrough(string[] lines, string raw)
    {
        var builder = new StringBuilder();
        var warnings = 0;
        var blank = false;
        foreach (var line in lines)
        {
            if (NoisyLine.IsMatch(line))
            {
                continue;
            }

            var diag = Diagnostic.Match(line);
            if (diag.Success && diag.Groups["kind"].Value == "warning" && diag.Groups["code"].Success)
            {
                warnings++;
                continue;
            }

            if (line.Trim().Length == 0)
            {
                blank = builder.Length > 0;
                continue;
            }

            if (blank)
            {
                builder.Append('\n');
                blank = false;
            }

            builder.Append(line.TrimEnd()).Append('\n');
        }

        if (warnings > 0)
        {
            builder.Append($"({warnings} warning lines omitted)\n");
        }

        var text = builder.ToString().TrimEnd('\n');
        if (text.Length == 0)
        {
            return raw;
        }

        if (text.Length > PassthroughHead + PassthroughTail)
        {
            var dropped = text.Length - PassthroughHead - PassthroughTail;
            text = $"{text[..PassthroughHead]}\n… [{dropped} characters omitted] …\n{text[^PassthroughTail..]}";
        }

        return Scrub(text);
    }

    private static string Scrub(string text) => DotnetFilters.ScrubSensitiveEnvVars(text);

    private static string Join(params string[] parts) =>
        string.Join('\n', parts.Where(p => p.Length > 0));
}
