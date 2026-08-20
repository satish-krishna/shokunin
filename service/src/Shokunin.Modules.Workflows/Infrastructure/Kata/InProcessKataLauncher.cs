using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Newtonsoft.Json.Linq;
using WorkflowCore.Interface;

namespace Shokunin.Modules.Workflows.Infrastructure.Kata;

/// <summary>The real <see cref="IKataLauncher"/> (Task 10, replacing the
/// <c>NotYetImplementedKataLauncher</c> stopgap): spawns the kata binary as a child process,
/// awaits its exit on a BACKGROUND task (the calling <see cref="KataLaunchStep"/> never blocks on
/// a run that can take minutes), maps the exit code to the outcome enum, reads
/// <c>result.json</c> from the run's working directory on a "completed" exit, and publishes the
/// outcome on <c>kata.done</c> to resume the workflow parked on the <c>waitFor</c> step. Lives
/// and dies with the host process -- slice 1 has no durable run-queue (see the design doc's
/// deliberate gaps).</summary>
/// <remarks>
/// Boot-safety: <see cref="KataOptions"/> is read LAZILY inside <see cref="Launch"/> via
/// <c>IOptions&lt;KataOptions&gt;.Value</c> -- never in the constructor, never eagerly at DI
/// registration -- so the host boots even when the "Kata" configuration section is entirely
/// absent, which holds for every existing test that never routes through <c>kata-launch</c> at
/// runtime.
///
/// Never-hang contract: every code path through <see cref="RunAsync"/> ends in exactly one
/// <c>PublishEvent("kata.done", ...)</c> call, including a missing/blank BinaryPath, a process
/// that fails to start, a non-zero exit, and an unreadable/malformed result.json. A workflow
/// parked on the <c>waitFor</c> step is resumed with SOME outcome on every path -- it is never
/// left hanging because this fire-and-forget background task threw into the void.
///
/// Public rather than internal: <c>InProcessKataLauncherTests</c> (a separate test assembly, no
/// <c>InternalsVisibleTo</c> configured anywhere in this repo) registers this type directly into
/// a hand-built, minimal in-memory host to prove the never-hang contract against a process that
/// cannot be started, without pulling in the full <c>WorkflowsModule</c>/Mongo stack -- mirroring
/// why <c>MongoToyRecordStore</c> is public.
/// </remarks>
public sealed class InProcessKataLauncher : IKataLauncher
{
    private readonly IWorkflowHost _host;
    private readonly IOptions<KataOptions> _options;
    private readonly ILogger<InProcessKataLauncher> _logger;

    public InProcessKataLauncher(IWorkflowHost host, IOptions<KataOptions> options, ILogger<InProcessKataLauncher> logger)
    {
        _host = host;
        _options = options;
        _logger = logger;
    }

    public void Launch(KataRunSpec spec, string correlationKey)
    {
        // Fire-and-forget by design: KataLaunchStep must return promptly, not block for the
        // length of an agent run. RunAsync is responsible for never letting an exception escape
        // unobserved -- see the remarks above.
        _ = Task.Run(() => RunAsync(spec, correlationKey));
    }

    private async Task RunAsync(KataRunSpec spec, string correlationKey)
    {
        var exit = "error";
        JObject? verdict = null;

        try
        {
            var options = _options.Value;

            if (string.IsNullOrWhiteSpace(options.BinaryPath))
            {
                _logger.LogError(
                    "Kata:BinaryPath is not configured; publishing an error outcome for {CorrelationKey}.",
                    correlationKey);
            }
            else
            {
                var workdir = ResolveWorkdir(options, spec);
                var psi = BuildStartInfo(options.BinaryPath, spec, workdir);

                using var process = new Process { StartInfo = psi };
                var started = TryStart(process, options.BinaryPath, correlationKey);

                if (started)
                {
                    // Redirected pipes must be drained concurrently with the wait: a chatty child
                    // that fills an unread OS pipe buffer would otherwise deadlock the wait.
                    var stdoutTask = process.StandardOutput.ReadToEndAsync();
                    var stderrTask = process.StandardError.ReadToEndAsync();

                    await process.WaitForExitAsync().ConfigureAwait(false);
                    await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);

                    exit = KataExitCodeMapper.Map(process.ExitCode);

                    if (exit == "completed")
                    {
                        var read = ResultJsonReader.Read(workdir, out var readError);
                        if (read is null)
                        {
                            _logger.LogError(
                                "kata exited 0 but result.json was unreadable for {CorrelationKey}: {Error}",
                                correlationKey, readError);
                            exit = "error";
                        }
                        else
                        {
                            verdict = read;
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            // Last-resort safety net: this method runs on a fire-and-forget Task.Run that nobody
            // awaits, so an exception escaping here becomes an unobserved task exception, not a
            // workflow error -- the parked instance would hang forever with no signal at all.
            // Falling back to "error" is always a safe, defined outcome.
            _logger.LogError(ex, "Unhandled failure launching kata for {CorrelationKey}.", correlationKey);
            exit = "error";
            verdict = null;
        }

        try
        {
            await _host.PublishEvent("kata.done", correlationKey, KataOutcome.Build(exit, verdict)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Publishing is the one call this method cannot retry its way out of; logging is the
            // best available signal short of a durable dead-letter, which is out of scope for
            // slice 1 (see the design doc's deliberate gaps).
            _logger.LogError(ex, "Failed to publish kata.done for {CorrelationKey}.", correlationKey);
        }
    }

    private bool TryStart(Process process, string binaryPath, string correlationKey)
    {
        try
        {
            return process.Start();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to start kata binary '{BinaryPath}' for {CorrelationKey}.", binaryPath, correlationKey);
            return false;
        }
    }

    private static string ResolveWorkdir(KataOptions options, KataRunSpec spec)
    {
        if (string.IsNullOrWhiteSpace(options.Workdir)
            || string.IsNullOrWhiteSpace(spec.Workdir)
            || Path.IsPathRooted(spec.Workdir))
        {
            return spec.Workdir;
        }

        return Path.Combine(options.Workdir, spec.Workdir);
    }

    /// <summary>Builds the child-process start info. kata's real CLI surface lives in the sibling
    /// Rust repo and is not vendored here; these flags (<c>--task</c>/<c>--workdir</c>/
    /// <c>--skills</c>/<c>--max-turns</c>/<c>--timeout</c>) are this service's best-effort,
    /// documented invocation of KataRunSpec -- adjust to match the real binary's actual flags when
    /// wiring a local run (see InProcessKataLauncherTests' header for the manual real-kata
    /// procedure). A <c>.cmd</c>/<c>.bat</c> fixture (as used by the fake-binary test) cannot be
    /// launched directly via Win32's CreateProcess with <c>UseShellExecute=false</c>, so those are
    /// wrapped through <c>cmd.exe /c</c>.</summary>
    private static ProcessStartInfo BuildStartInfo(string binaryPath, KataRunSpec spec, string workdir)
    {
        var isWindowsScript = binaryPath.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase)
            || binaryPath.EndsWith(".bat", StringComparison.OrdinalIgnoreCase);

        var psi = new ProcessStartInfo
        {
            FileName = isWindowsScript ? "cmd.exe" : binaryPath,
            WorkingDirectory = workdir,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };

        if (isWindowsScript)
        {
            psi.ArgumentList.Add("/c");
            psi.ArgumentList.Add(binaryPath);
        }

        psi.ArgumentList.Add("--task");
        psi.ArgumentList.Add(spec.Task);
        psi.ArgumentList.Add("--workdir");
        psi.ArgumentList.Add(workdir);
        psi.ArgumentList.Add("--skills");
        psi.ArgumentList.Add(string.Join(",", spec.Skills));
        psi.ArgumentList.Add("--max-turns");
        psi.ArgumentList.Add(spec.MaxTurns.ToString(CultureInfo.InvariantCulture));
        psi.ArgumentList.Add("--timeout");
        psi.ArgumentList.Add(spec.TimeoutSecs.ToString(CultureInfo.InvariantCulture));

        return psi;
    }
}
