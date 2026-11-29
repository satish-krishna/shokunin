using System;
using System.IO;
using FluentAssertions;
using System.Text.Json.Nodes;
using Shokunin.Modules.Workflows.Infrastructure.Kata;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>
/// Proves <see cref="ResultJsonReader"/>'s DEFINED failure modes (Task 10): a missing file and a
/// malformed file both yield a null verdict plus a populated error message -- never a thrown
/// exception. This is the property <see cref="InProcessKataLauncher"/> depends on to guarantee a
/// kata run that finishes but writes a broken result.json still resumes the parked workflow (with
/// an "error" outcome) instead of leaving it hung forever on an unhandled exception in a
/// fire-and-forget background task nobody awaits.
/// </summary>
public class ResultJsonReaderTests
{
    private static string NewTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "kata-result-json-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public void Read_returns_the_verdict_for_a_well_formed_result_json()
    {
        var dir = NewTempDir();
        try
        {
            File.WriteAllText(
                Path.Combine(dir, "result.json"),
                """{ "severity": "high", "recommendedAction": "escalate" }""");

            var verdict = ResultJsonReader.Read(dir, out var error);

            error.Should().BeNull();
            verdict.Should().NotBeNull();
            verdict!["severity"]!.GetValue<string>().Should().Be("high");
            verdict["recommendedAction"]!.GetValue<string>().Should().Be("escalate");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Read_reports_a_defined_error_when_result_json_is_missing()
    {
        var dir = NewTempDir();
        try
        {
            // No result.json written -- the file simply does not exist.
            var verdict = ResultJsonReader.Read(dir, out var error);

            verdict.Should().BeNull();
            error.Should().NotBeNullOrWhiteSpace();
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Read_reports_a_defined_error_when_result_json_is_malformed()
    {
        var dir = NewTempDir();
        try
        {
            File.WriteAllText(Path.Combine(dir, "result.json"), "{ this is not valid json ");

            var verdict = ResultJsonReader.Read(dir, out var error);

            verdict.Should().BeNull();
            error.Should().NotBeNullOrWhiteSpace();
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Read_reports_a_defined_error_when_result_json_is_not_a_json_object()
    {
        var dir = NewTempDir();
        try
        {
            // Valid JSON, but not an object at the root -- also a defined failure, not a crash.
            File.WriteAllText(Path.Combine(dir, "result.json"), "[1, 2, 3]");

            var verdict = ResultJsonReader.Read(dir, out var error);

            verdict.Should().BeNull();
            error.Should().NotBeNullOrWhiteSpace();
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
