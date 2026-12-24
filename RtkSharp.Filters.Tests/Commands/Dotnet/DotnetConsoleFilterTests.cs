using global::System.Text.RegularExpressions;

namespace RtkSharp.Filters.Tests.Commands.Dotnet;

/// <summary>
/// <c>RtkFilters.Filter("dotnet", ...)</c> against console output captured from real runs
/// (<c>tests/fixtures/dotnet/console</c>: stdout, stderr and exit code per case; only machine paths
/// were rewritten). Every case runs with both LF and CRLF line endings.
/// </summary>
public class DotnetConsoleFilterTests
{
    private static readonly string FixtureDir = FindFixtureDir();

    private static string FindFixtureDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "RtkSharp.slnx")))
        {
            dir = dir.Parent;
        }

        Assert.NotNull(dir);
        return Path.Combine(dir.FullName, "tests", "fixtures", "dotnet", "console");
    }

    private static (string Stdout, string Stderr, int ExitCode) Load(string name, string newline)
    {
        string Read(string ext) => File.ReadAllText(Path.Combine(FixtureDir, $"{name}.{ext}.txt"));
        string Normalize(string s) => s.Replace("\r\n", "\n").Replace("\n", newline);
        return (Normalize(Read("out")), Normalize(Read("err")), int.Parse(Read("exit").Trim()));
    }

    private static string VerbOf(string name) =>
        name.StartsWith("build", StringComparison.Ordinal) ? "build"
        : name.StartsWith("restore", StringComparison.Ordinal) ? "restore"
        : name.StartsWith("run", StringComparison.Ordinal) ? "run"
        : name.StartsWith("pack", StringComparison.Ordinal) ? "pack"
        : name.StartsWith("publish", StringComparison.Ordinal) ? "publish"
        : "test";

    private static string Run(string name, string newline = "\n")
    {
        var (stdout, stderr, exitCode) = Load(name, newline);
        return RtkFilters.Filter("dotnet", [VerbOf(name)], stdout, stderr, exitCode).Replace("\r\n", "\n");
    }

    public static TheoryData<string, string> AllCases()
    {
        var data = new TheoryData<string, string>();
        foreach (var file in Directory.GetFiles(FixtureDir, "*.exit.txt").Order())
        {
            var name = Path.GetFileName(file)[..^".exit.txt".Length];
            data.Add(name, "\n");
            data.Add(name, "\r\n");
        }

        return data;
    }

    // What the agent needs from each non-zero-exit capture.
    private static readonly Dictionary<string, string[]> FailureEvidence = new()
    {
        ["build_badswitch"] = ["error MSB1001: Unknown switch. Switch: --bogus-switch"],
        ["build_fail"] = ["C.cs(4,23): error CS0103", "C.cs(5,31): error CS0029", "fail dotnet build: 1 projects, 2 errors"],
        ["hb_iter"] =
        [
            "HandlebarsDotNet.Test.IteratorTests.ObjectIteratorWithValuesOfDifferentTypes",
            "Expected: \"[][Erik][][Helen]\"",
            "IteratorTests.cs:line 88",
            "System.InvalidCastException",
            "System.NullReferenceException",
            "fail dotnet test: 28 passed, 3 failed, 0 skipped",
        ],
        ["hb_nobuild"] = ["ObjectIteratorWithValuesOfDifferentTypes", "IteratorTests.cs:line 68", "28 passed, 3 failed, 0 skipped"],
        ["md_testlink"] =
        [
            "TestUnclosedTitleOnNextLine", "Strings differ at index 9.", "TestLinkReferenceDefinition.cs:line 227",
            "TestParagraphAfterLinkReferenceDefinitionStartsAtItsLine(\"[r]: /u\\n[s]: /v\\nnext\",2,16)",
            "fail dotnet test: 486 passed, 17 failed, 0 skipped",
        ],
        ["ms_crash"] = ["Test host process crashed", "deliberate crash", "Demo.MsTests.CrashTests.Kills_the_host"],
        ["ms_fail"] = ["  Total_is_summed", "Expected:<10>. Actual:<7>.", "Tests.cs:line 9", "1 passed, 1 failed"],
        ["mtp10_badopt"] = ["Unknown option '--filter'", "Exit code: 5"],
        ["mtp11_badopt"] = ["Unknown option '--filter'", "exit code: 5"],
        ["mtp10_compile_error"] = ["Bad.cs(1,32): error CS0029", "no tests ran"],
        ["mtp10_fail"] =
        [
            "Demo.Tests.CalculatorTests.Greeting_matches", "Actual:   \"Hello, Wrold\"", "boom from helper",
            "Tests.cs:27", "Length_matches(expected: 2, text: \"[a]\")", "but got 3", "2 passed, 3 failed, 1 skipped",
        ],
        ["mtp11_fail"] = ["boom from helper", "Tests.cs:11", "but got 3", "2 passed, 3 failed, 1 skipped"],
        ["mtp10_multi"] = ["sln\\MT\\Tests.cs:11", "sln\\MT2\\Tests.cs:11", "4 passed, 6 failed, 2 skipped, 0 warnings in 2 assemblies"],
        ["mtp10_nomatch"] = ["zero tests ran"],
        ["mtp11_nomatch"] = ["zero tests ran"],
        ["xv_compile_error"] = ["Bad.cs(1,32): error CS0029", "no tests ran"],
        ["xv_crash"] = ["Catastrophic failure: Test process crashed"],
        ["xv_fail"] =
        [
            "Demo.Tests.CalculatorTests.Greeting_matches", "Expected: \"Hello, World\"", "Tests.cs:line 11",
            "at Demo.Tests.Helper.Boom()", "You must install or update .NET", "2 passed, 3 failed, 1 skipped",
        ],
        ["xv_fail_onetfm"] = ["Demo.Tests.CalculatorTests.Throws_deep", "boom from helper", "2 passed, 3 failed, 1 skipped"],
        ["xv_filter_fail"] = ["Greeting_matches", "Actual:   \"Hello, Wrold\"", "Tests.cs:line 11", "0 passed, 1 failed"],
        ["xv_nobuild_missing"] = ["XV.dll\" provided was not found"],
        ["xv_pass_multi"] = ["You must install or update .NET", "Test Run Aborted."],
        ["xv_verbose"] = ["Demo.Tests.CalculatorTests.Throws_deep", "Tests.cs:line 19", "2 passed, 3 failed, 1 skipped"],
        ["yaml_msb1001"] = ["error MSB1001: Unknown switch. Switch: --blame-crash-snapshot", "no tests ran"],
    };

    [Theory]
    [MemberData(nameof(AllCases))]
    public void Non_zero_exit_keeps_the_evidence_and_never_reads_as_success(string name, string newline)
    {
        var exitCode = Load(name, newline).ExitCode;
        var result = Run(name, newline);

        if (exitCode == 0)
        {
            Assert.DoesNotContain("fail dotnet", result);
            return;
        }

        Assert.All(FailureEvidence[name], expected => Assert.Contains(expected, result));
        Assert.DoesNotContain("ok dotnet", result);
        Assert.DoesNotContain("0 errors, 0 warnings", result);
        Assert.DoesNotContain("details omitted", result);
        if (VerbOf(name) == "test")
        {
            Assert.DoesNotContain("dotnet build:", result);
        }
    }

    [Theory]
    [InlineData("build_ok", "ok dotnet build: 1 projects, 0 errors, 1 warnings")]
    [InlineData("build_ok_incremental", "ok dotnet build: 1 projects, 0 errors, 0 warnings")]
    [InlineData("build_quiet", "ok dotnet build: 1 projects, 0 errors, 0 warnings")]
    [InlineData("restore_ok", "ok dotnet restore:")]
    [InlineData("xv_pass", "ok dotnet test: 1 tests passed, 0 warnings in 1 assemblies (26 ms)")]
    [InlineData("ms_pass", "ok dotnet test: 1 tests passed")]
    [InlineData("mtp10_pass", "ok dotnet test: 1 tests passed, 0 warnings in 1 assemblies (857ms)")]
    [InlineData("mtp11_pass", "ok dotnet test: 1 tests passed")]
    [InlineData("xv_nomatch", "ok dotnet test: 0 tests ran")]
    public void Success_is_compacted(string name, string expected)
    {
        var result = Run(name);

        Assert.Contains(expected, result);
        Assert.DoesNotContain("Determining projects", result);
        Assert.True(result.Length < 300, result);
    }

    [Fact]
    public void No_match_says_which_filter_matched_nothing() =>
        Assert.Contains("No test matches the given testcase filter `FullyQualifiedName~DoesNotExist`", Run("xv_nomatch"));

    [Fact]
    public void Listed_tests_pass_through() =>
        Assert.Contains("    Demo.Tests.CalculatorTests.Throws_deep", Run("xv_listtests"));

    [Fact]
    public void Run_output_passes_through_untouched()
    {
        var (stdout, _, _) = Load("run_ok", "\n");

        Assert.Equal(stdout, Run("run_ok"));
    }

    [Theory]
    [InlineData("build_help")]
    [InlineData("build_getproperty")]
    public void Successful_output_that_is_not_a_build_log_passes_through(string name) =>
        Assert.Equal(Load(name, "\n").Stdout, Run(name));

    [Theory]
    [InlineData("pack_ok", "Successfully created package", "ok dotnet pack: ")]
    [InlineData("publish_ok", "\\publish\\", "ok dotnet publish: ")]
    public void Pack_and_publish_say_where_the_artifacts_went(string name, string artifact, string verdict)
    {
        var result = Run(name);

        Assert.Contains(artifact, result);
        Assert.Contains(verdict, result);
        Assert.DoesNotContain("Determining projects", result);
    }

    // "(pos N)" diffs are only readable if the arrows stay over the character they point at.
    [Theory]
    [InlineData("hb_iter")]
    [InlineData("xv_fail")]
    [InlineData("xv_filter_fail")]
    [InlineData("mtp10_fail")]
    [InlineData("mtp11_fail")]
    public void Diff_carets_stay_aligned_with_the_strings(string name)
    {
        var lines = Run(name).Split('\n');
        var checkedCarets = 0;
        for (var i = 1; i < lines.Length; i++)
        {
            var caret = Regex.Match(lines[i], @"↓ \(pos (\d+)\)");
            if (!caret.Success)
            {
                continue;
            }

            var expected = lines[i + 1].IndexOf("Expected: \"", StringComparison.Ordinal);
            Assert.True(expected >= 0, lines[i + 1]);
            Assert.Equal(expected + "Expected: \"".Length + int.Parse(caret.Groups[1].Value), caret.Index);
            checkedCarets++;
        }

        Assert.True(checkedCarets > 0);
    }

    [Fact]
    public void Totals_from_one_assembly_are_not_reported_for_a_run_cut_off_in_the_next()
    {
        const string output =
            "  Failed A.One [1 ms]\n  Error Message:\n   a\n\nFailed!  - Failed:     1, Passed:     9, Skipped:     0, Total:    10, Duration: 3 ms - A.dll (net10.0)\n"
            + "  Failed B.Two [1 ms]\n  Error Message:\n   b\n";

        var result = RtkFilters.Filter("dotnet", ["test"], output, "", 1);

        Assert.Contains("B.Two", result);
        Assert.Contains("run totals are not in the captured output", result);
        Assert.DoesNotContain("9 passed", result);
    }

    [Fact]
    public void Merged_identical_failures_are_accounted_for()
    {
        const string one =
            "  Failed A.One [1 ms]\n  Error Message:\n   a\n\nFailed!  - Failed:     1, Passed:     0, Skipped:     0, Total:     1, Duration: 3 ms - A.dll (net10.0)\n";

        var result = RtkFilters.Filter("dotnet", ["test"], one + one, "", 1);

        Assert.Contains("2 failed", result);
        Assert.Contains("1 identical failures merged", result);
    }

    [Theory]
    [InlineData("--version")]
    [InlineData("format")]
    [InlineData("tool")]
    public void Other_subcommands_are_not_summarized_as_a_build(string verb) =>
        Assert.Equal("10.0.405\n", RtkFilters.Filter("dotnet", [verb], "10.0.405\n", "", 0));

    [Theory]
    [InlineData("hb_iter", 500, 3000)]
    [InlineData("md_testlink", 500, 12000)]
    [InlineData("xv_fail", 500, 1600)]
    [InlineData("mtp10_fail", 500, 1300)]
    public void Failing_runs_are_still_much_smaller_than_the_raw_output(string name, int floor, int ceiling)
    {
        var (stdout, stderr, _) = Load(name, "\n");
        var result = Run(name);

        Assert.InRange(result.Length, floor, ceiling);
        Assert.True(result.Length < stdout.Length + stderr.Length);
    }

    [Fact]
    public void Framework_frames_are_dropped_in_favour_of_the_callers()
    {
        var result = Run("ms_fail");

        Assert.DoesNotContain("ThrowAssertAreEqualFailed", result);
        Assert.DoesNotContain("InvokeWithNoArgs", result);
    }

    // A caller that caps capture keeps the head of each stream, so the totals line is lost.
    [Theory]
    [InlineData("md_testlink", 30_000, "TestUnclosedTitleOnNextLine")]
    [InlineData("hb_iter", 14_000, "IteratorWithNumberBeforeDictionaryItem")]
    public void Truncated_capture_lists_failures_without_inventing_totals(string name, int cap, string failure)
    {
        var (stdout, stderr, exitCode) = Load(name, "\n");
        Assert.True(stdout.Length > cap);

        var result = RtkFilters.Filter("dotnet", ["test"], stdout[..cap], stderr, exitCode);

        Assert.Contains(failure, result);
        Assert.Contains("run totals are not in the captured output", result);
        Assert.DoesNotContain("passed,", result);
    }

    [Fact]
    public void Capture_cut_before_any_failure_passes_through()
    {
        var (stdout, _, exitCode) = Load("md_testlink", "\n");

        var result = RtkFilters.Filter("dotnet", ["test"], stdout[..3000], "", exitCode);

        Assert.Contains("Regenerating Specs Files", result);
        Assert.DoesNotContain("dotnet test:", result);
    }

    [Theory]
    [InlineData("test")]
    [InlineData("build")]
    [InlineData("restore")]
    public void Unrecognized_failure_passes_through(string verb)
    {
        const string output = "something nobody has parsed before\nsecond line\n";

        var result = RtkFilters.Filter("dotnet", [verb], output, "", 134);

        Assert.Equal(output.TrimEnd('\n'), result);
    }

    [Fact]
    public void Detailed_console_logger_output_is_not_summarized_away()
    {
        const string output = "  Passed A.B [1 ms]\n  Standard Output Messages:\n value=42\n\nTotal tests: 1\n     Passed: 1\n";

        var result = RtkFilters.Filter("dotnet", ["test", "--logger", "console;verbosity=detailed"], output, "", 0);

        Assert.Contains("value=42", result);
    }

    [Fact]
    public void Diagnostic_text_inside_a_failure_message_is_not_a_build_error()
    {
        const string output = """
              Failed Analyzer.Reports_it [3 ms]
              Error Message:
               Expected: Foo.cs(1,2): error CS0103: missing
              Stack Trace:
                 at Analyzer.Reports_it() in C:\work\A.cs:line 4

            Failed!  - Failed:     1, Passed:     0, Skipped:     0, Total:     1, Duration: 3 ms - A.dll (net10.0)
            """;

        var result = RtkFilters.Filter("dotnet", ["test"], output, "", 1);

        Assert.DoesNotContain("Errors:", result);
        Assert.Contains("Foo.cs(1,2): error CS0103: missing", result);
    }

    [Fact]
    public void Failures_past_the_detail_cap_are_still_named()
    {
        var output = string.Concat(Enumerable.Range(1, 60).Select(i =>
            $"  Failed Suite.Case_{i:D2} [1 ms]\n  Error Message:\n   nope {i}\n"))
            + "\nFailed!  - Failed:    60, Passed:     0, Skipped:     0, Total:    60, Duration: 3 ms - A.dll (net10.0)\n";

        var result = RtkFilters.Filter("dotnet", ["test"], output, "", 1);

        Assert.Contains("nope 10\n", result);
        Assert.DoesNotContain("nope 11\n", result);
        Assert.Contains("  Suite.Case_50\n", result);
        Assert.Contains("+10 more failed tests", result);
    }
}
