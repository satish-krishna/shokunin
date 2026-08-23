#!/usr/bin/env sh
# Fake kata binary fixture for InProcessKataLauncherTests (Task 10), POSIX sibling of
# fake-kata.cmd. CI cannot run a real authenticated `claude`, so this script stands in for the
# real kata binary: it ignores every argument it is given (the real InProcessKataLauncher invokes
# it as `run <run-spec-file>`, kata's real frozen CLI contract -- see KataRunSpecWriter) and
# unconditionally writes a canned result.json into the current working directory, then exits 0
# ("completed"). InProcessKataLauncher sets the child process's WorkingDirectory to the run's
# workdir before spawning, so "current directory" here is exactly the directory ResultJsonReader
# reads back from -- the same directory the run-spec file itself was written into.
cat > result.json <<'EOF'
{"severity":"high","recommendedAction":"escalate"}
EOF
exit 0
