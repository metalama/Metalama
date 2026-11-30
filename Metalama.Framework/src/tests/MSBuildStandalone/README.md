# MSBuild standalone tests

Scenarios built with the desktop (.NET Framework) `MSBuild.exe`, where the scenarios of `../Standalone` are built
with `dotnet`. Only the desktop MSBuild loads the `tasks\net472` and `tasks\net472-arm64` compiler deployments of
Metalama.Compiler, so a defect in them is invisible to `dotnet build`.

The scenarios are registered in `eng/src/Program.cs` as a `ManyMSBuildSolutions`, and run in two places:

- **On every build, on x64.** `Build.ps1 test` builds them with the MSBuild of the build image, which loads
  `tasks\net472`.
- **On Windows ARM64, by hand.** The `TestWinArm64` TeamCity configuration builds them on the bare Windows
  ARM64 agent, against the packages of a Debug build, with the native ARM64 MSBuild. That is the only place
  where `tasks\net472-arm64` is loaded. See `eng/TestWinArm64.ps1`.

The directory does not import the `Directory.Build.props` of `Metalama.Framework`, because that file needs the
`global.json` that `Build.ps1 prepare` generates and the ARM64 configuration does not prepare the checkout. See
`Directory.Build.props`.

The `test.json` schema is documented in `Metalama.Framework/docs/testing.md`.

| Scenario | What it covers |
|---|---|
| `FrameworkCompilerServer` | A Metalama-enabled project compiled by the .NET Framework compiler, with and without the compiler server. Reproduces metalama/Metalama.Compiler#196. |
