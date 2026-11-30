# FrameworkCompilerServer

Regression scenario for [metalama/Metalama.Compiler#196](https://github.com/metalama/Metalama.Compiler/issues/196):
on Windows ARM64, the desktop `MSBuild.exe` started `tasks\net472-arm64\VBCSCompiler.exe`, the server never
answered on its named pipe, and `csc.exe` failed after a 20 s timeout.

## Why the scenario is shaped this way

- **`RoslynCompilerType=Framework`.** Under the desktop MSBuild, Metalama.Compiler uses the .NET compiler through a
  bridge task (`tasks\net10.0`) whenever a .NET 10 runtime is installed (metalama/Metalama.Compiler#194). The .NET
  Framework compiler is selected only with this opt-out, or when no .NET 10 runtime is installed. The property is
  passed on the command line by `test.json`, because Metalama.Compiler reads it in its `.props`, before the body of
  the project is evaluated.
- **An aspect that reports a warning.** `test.json` requires `FCS001`, which `LogAttribute` reports. A build that
  succeeds without it compiled the project without running Metalama, and Metalama is what loads
  `Microsoft.CodeAnalysis.Workspaces` and `Microsoft.CodeAnalysis.Features` into the compiler process. Those are
  the assemblies whose dependencies `tasks\net472-arm64` was missing.
- **Two entries.** `server` builds with the compiler server, which is the default and the path of the report.
  `no-server` builds with `csc.exe` alone, so a failure of the server is not confused with a failure of the
  compiler.

## What the build itself cannot check

A passing build does not show that the compiler server compiled the project: when the server cannot be reached,
the `Csc` task can fall back to running `csc.exe`. The task records which one it used only in a low-importance
message, `CompilerServer: server - server processed compilation`, which reaches the binary log but not the text
log. On x64 nothing checks it. On Windows ARM64, `eng/TestWinArm64.ps1` replays the binary log of the `server`
entry and requires that message, and requires the `FrameworkCompilerServer:` line to name `tasks\net472-arm64`.
That is the acceptance criterion of the issue.
