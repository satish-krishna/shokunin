using FluentAssertions;
using Shokunin.Modules.Workflows.Infrastructure.Kata;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>
/// Proves <see cref="KataExitCodeMapper"/> against kata's frozen exit-code contract (Task 10):
/// 0=completed, 122=budget, 124=timeout, 125=turnCap, 130=cancelled, anything else=error. A pure
/// function, tested directly without spawning a process or a workflow host -- the process-spawn
/// path itself is covered separately by <c>InProcessKataLauncherTests</c>.
/// </summary>
public class KataExitCodeMapperTests
{
    [Theory]
    [InlineData(0, "completed")]
    [InlineData(122, "budget")]
    [InlineData(124, "timeout")]
    [InlineData(125, "turnCap")]
    [InlineData(130, "cancelled")]
    [InlineData(1, "error")]
    [InlineData(255, "error")]
    [InlineData(-1, "error")]
    public void Map_matches_katas_frozen_exit_code_contract(int exitCode, string expected)
    {
        KataExitCodeMapper.Map(exitCode).Should().Be(expected);
    }
}
