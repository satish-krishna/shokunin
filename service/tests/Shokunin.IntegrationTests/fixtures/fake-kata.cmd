@echo off
REM Fake kata binary fixture for InProcessKataLauncherTests (Task 10). CI cannot run a real
REM authenticated `claude`, so this script stands in for the real kata binary: it ignores every
REM argument it is given (the real InProcessKataLauncher passes --task/--workdir/--skills/
REM --max-turns/--timeout, matching KataRunSpec) and unconditionally writes a canned result.json
REM into the current working directory, then exits 0 ("completed"). InProcessKataLauncher sets
REM the child process's WorkingDirectory to the run's workdir before spawning, so "current
REM directory" here is exactly the directory ResultJsonReader reads back from.
> result.json (
  echo {"severity":"high","recommendedAction":"escalate"}
)
exit /b 0
