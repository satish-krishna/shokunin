@echo off
REM Fake kata binary fixture for InProcessKataLauncherTests (Task 10). CI cannot run a real
REM authenticated `claude`, so this script stands in for the real kata binary: it ignores every
REM argument it is given (the real InProcessKataLauncher invokes it as `run <run-spec-file>`,
REM kata's real frozen CLI contract -- see KataRunSpecWriter) and unconditionally writes a canned
REM result.json into the current working directory, then exits 0 ("completed").
REM InProcessKataLauncher sets the child process's WorkingDirectory to the run's workdir before
REM spawning, so "current directory" here is exactly the directory ResultJsonReader reads back
REM from -- the same directory the run-spec file itself was written into.
> result.json (
  echo {"severity":"high","recommendedAction":"escalate"}
)
exit /b 0
