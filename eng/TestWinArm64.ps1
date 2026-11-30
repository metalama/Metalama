# Runs the MSBuild standalone scenarios (Metalama.Framework\src\tests\MSBuildStandalone) on Windows ARM64, against
# the packages of a Debug build that ran elsewhere. Started by the TestWinArm64 TeamCity configuration
# (eng\src\Program.cs), which downloads those packages and writes eng\Versions.g.props before this script runs.
#
# What it exists to cover is tasks\net472-arm64 of Metalama.Compiler, the .NET Framework compiler that the desktop
# MSBuild loads when it runs natively on ARM64 (metalama/Metalama.Compiler#196). Nothing on x64 loads it.

[CmdletBinding()]
param(
    [string] $Configuration = 'Debug'
)

$ErrorActionPreference = 'Stop'

if ([System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture -ne [System.Runtime.InteropServices.Architecture]::Arm64)
{
    throw "This script must run on Windows ARM64. The operating system architecture is $([System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture)."
}

# The engineering tool starts MSBuild\Current\Bin\MSBuild.exe unless ENG_MSBUILD_EXE says otherwise, and that one does
# not run as a native ARM64 process. Windows sets PROCESSOR_ARCHITECTURE per process, so under emulation it does not
# read ARM64, Metalama.Compiler.props selects tasks\net472, and the scenarios pass without touching the ARM64 compiler.
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'

if (-not (Test-Path $vswhere))
{
    throw "vswhere.exe was not found at '$vswhere'. Visual Studio or Build Tools must be installed on the agent."
}

$installationPath = & $vswhere -latest -products * -requires Microsoft.Component.MSBuild -property installationPath

if (-not $installationPath)
{
    throw 'No Visual Studio or Build Tools installation with MSBuild was found.'
}

$msbuild = Join-Path $installationPath 'MSBuild\Current\Bin\arm64\MSBuild.exe'

if (-not (Test-Path $msbuild))
{
    throw "The native ARM64 MSBuild was not found at '$msbuild'."
}

Write-Host "Using '$msbuild'."
$env:ENG_MSBUILD_EXE = $msbuild

$repoDirectory = Split-Path $PSScriptRoot -Parent

# --solution implies --no-dependencies: the scenarios run against the downloaded packages, and nothing is built or
# prepared here. The solution is named by its path, which, unlike its number, does not change when a solution is
# added to the product.
& (Join-Path $repoDirectory 'Build.ps1') test --configuration $Configuration --solution MSBuildStandalone --include-tests

if ($LASTEXITCODE -ne 0)
{
    exit $LASTEXITCODE
}

# A green run is not enough. Each assertion below closes a way for the scenarios to pass without testing anything
# specific to ARM64.
$logDirectory = Join-Path $repoDirectory 'artifacts\logs'
$failed = $false

function Assert-LogContains([string] $Path, [string] $Text, [string] $Meaning)
{
    if (-not (Test-Path $Path))
    {
        Write-Error "'$Path' was not found, so it cannot be confirmed that $Meaning." -ErrorAction Continue
        return $false
    }

    if (-not (Select-String -Path $Path -SimpleMatch -Quiet -Pattern $Text))
    {
        Write-Error "'$Path' does not contain '$Text', so $Meaning did not happen." -ErrorAction Continue
        return $false
    }

    Write-Host "Confirmed: $Meaning."
    return $true
}

# Both entries must have compiled with the ARM64 deployment, in a native ARM64 MSBuild.
foreach ($entry in 'server', 'no-server')
{
    $log = Join-Path $logDirectory "FrameworkCompilerServer.csproj.$entry.Rebuild.log"

    if (-not (Assert-LogContains $log "PROCESSOR_ARCHITECTURE='ARM64'" "the '$entry' entry ran in a native ARM64 MSBuild")) { $failed = $true }
    if (-not (Assert-LogContains $log 'tasks\net472-arm64\Microsoft.Build.Tasks.CodeAnalysis.dll' "the '$entry' entry selected tasks\net472-arm64")) { $failed = $true }
}

# The acceptance criterion of #196: the compiler server compiled the project, rather than the Csc task falling back to
# csc.exe. The task reports this only in a low-importance message, which the text log does not keep, so the binary log
# is replayed.
$binlog = Join-Path $logDirectory 'FrameworkCompilerServer.csproj.server.Rebuild.binlog'
$replay = Join-Path $logDirectory 'FrameworkCompilerServer.csproj.server.Rebuild.diagnostic.log'

if (Test-Path $binlog)
{
    & dotnet msbuild $binlog "-flp:logfile=$replay;verbosity=diagnostic" -nologo | Out-Null
}

if (-not (Assert-LogContains $replay 'CompilerServer: server - server processed compilation - FrameworkCompilerServer' 'the compiler server compiled the project')) { $failed = $true }

if ($failed)
{
    exit 1
}

exit 0
