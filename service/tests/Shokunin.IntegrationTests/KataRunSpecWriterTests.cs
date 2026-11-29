using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Shokunin.Modules.Workflows.Infrastructure.Kata;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>
/// Proves <see cref="KataRunSpecWriter"/> builds and writes the run-spec FILE kata's real,
/// frozen CLI contract requires: <c>kata run &lt;run-spec-file&gt;</c>, a <c>schema = 1</c> JSON
/// document -- NOT the guessed <c>--task</c>/<c>--workdir</c>/<c>--skills</c>/<c>--max-turns</c>/
/// <c>--timeout</c> flags the original Task 10 implementation invented (a code-review finding;
/// the fake binary in <c>InProcessKataLauncherTests</c> ignores its arguments entirely, so that
/// bug was invisible to CI and would only have surfaced against a real kata binary). Asserts on
/// the actual file written to disk, not just an in-memory JsonObject, since that file's path is
/// exactly what gets handed to kata on the command line.
/// </summary>
public class KataRunSpecWriterTests
{
    private static string NewTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "kata-run-spec-writer-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public void Write_produces_the_schema_1_run_spec_shape_kata_requires()
    {
        var dir = NewTempDir();
        try
        {
            var spec = new KataRunSpec
            {
                Task = "triage-alert",
                Workdir = dir,
                Skills = new[] { "triage-alert", "read-only" },
                MaxTurns = 8,
                TimeoutSecs = 600,
            };
            var filePath = Path.Combine(dir, ".shokunin-run-spec.json");

            var returnedPath = KataRunSpecWriter.Write(spec, dir, "wf-instance-1::launch", filePath);

            returnedPath.Should().Be(filePath);
            File.Exists(filePath).Should().BeTrue();

            var written = JsonNode.Parse(File.ReadAllText(filePath))!.AsObject();

            written["schema"]!.GetValue<int>().Should().Be(1);
            written["name"]!.GetValue<string>().Should().NotBeNullOrWhiteSpace();
            written["task"]!.GetValue<string>().Should().Be("triage-alert");
            written["workdir"]!.GetValue<string>().Should().Be(dir);
            written["skills"]!.Deserialize<string[]>().Should().BeEquivalentTo(new[] { "triage-alert", "read-only" });
            written["leash"]!["max_turns"]!.GetValue<int>().Should().Be(8);
            written["leash"]!["timeout_secs"]!.GetValue<int>().Should().Be(600);

            // The optional budget field must never appear -- KataRunSpec has no budget to
            // populate it from, and kata's validate requires it be > 0 whenever it IS present.
            written["leash"]!["max_budget_usd"].Should().BeNull();
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void BuildRunSpec_clamps_a_sub_one_max_turns_to_one()
    {
        var spec = new KataRunSpec { Task = "t", Workdir = "/repo", Skills = Array.Empty<string>(), MaxTurns = 0, TimeoutSecs = 60 };

        var runSpec = KataRunSpecWriter.BuildRunSpec(spec, "/repo", "corr-1");

        runSpec["leash"]!["max_turns"]!.GetValue<int>().Should().Be(1);
    }

    [Fact]
    public void BuildRunSpec_defaults_a_null_skills_array_to_empty_rather_than_null()
    {
        var spec = new KataRunSpec { Task = "t", Workdir = "/repo", Skills = null!, MaxTurns = 4, TimeoutSecs = 60 };

        var runSpec = KataRunSpecWriter.BuildRunSpec(spec, "/repo", "corr-1");

        runSpec["skills"]!.Deserialize<string[]>().Should().BeEmpty();
    }

    [Theory]
    [InlineData("wf-1::launch", "wf-1--launch")]
    [InlineData("already-safe_123", "already-safe_123")]
    [InlineData("", "kata-run")]
    public void SanitizeName_produces_a_non_empty_slug_safe_name(string correlationKey, string expected)
    {
        KataRunSpecWriter.SanitizeName(correlationKey).Should().Be(expected);
    }
}
