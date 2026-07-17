$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$testRoot = Join-Path $projectRoot '.test-build'
$resolvedTestRoot = [System.IO.Path]::GetFullPath($testRoot)
$resolvedProject = [System.IO.Path]::GetFullPath($projectRoot)

if (-not $resolvedTestRoot.StartsWith($resolvedProject + [System.IO.Path]::DirectorySeparatorChar, [System.StringComparison]::OrdinalIgnoreCase)) {
    throw "Refusing to use a test directory outside the project: $resolvedTestRoot"
}

if (Test-Path -LiteralPath $testRoot) {
    Remove-Item -LiteralPath $testRoot -Recurse -Force
}
New-Item -ItemType Directory -Path $testRoot -Force | Out-Null

$compilerCandidates = @(
    (Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'),
    (Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319\csc.exe')
)
$compiler = $compilerCandidates | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
if (-not $compiler) {
    throw '.NET Framework C# compiler was not found.'
}

$testExe = Join-Path $testRoot 'ProviderSmokeTest.exe'
$sources = @(
    (Join-Path $projectRoot 'src\QuotaModels.cs'),
    (Join-Path $projectRoot 'src\JsonHelpers.cs'),
    (Join-Path $projectRoot 'src\ProcessJob.cs'),
    (Join-Path $projectRoot 'src\CodexQuotaProvider.cs'),
    (Join-Path $projectRoot 'tests\ProviderSmokeTest.cs')
)

$programFilesRoot = ${env:ProgramFiles(x86)}
if (-not $programFilesRoot) { $programFilesRoot = $env:ProgramFiles }
$referenceRoot = Join-Path $programFilesRoot 'Reference Assemblies\Microsoft\Framework\.NETFramework\v4.7.2'
if (-not (Test-Path -LiteralPath (Join-Path $referenceRoot 'mscorlib.dll'))) {
    throw '.NET Framework 4.7.2 reference assemblies were not found.'
}
$references = @('mscorlib.dll', 'System.dll', 'System.Core.dll', 'System.Web.Extensions.dll') |
    ForEach-Object { "/reference:" + (Join-Path $referenceRoot $_) }

& $compiler /nologo /noconfig /nostdlib+ /target:exe /optimize+ /warn:4 "/out:$testExe" $references $sources
if ($LASTEXITCODE -ne 0) {
    throw "Smoke test compilation failed with exit code $LASTEXITCODE"
}

try {
    $stdoutPath = Join-Path $testRoot 'stdout.txt'
    $stderrPath = Join-Path $testRoot 'stderr.txt'
    $testProcess = Start-Process -FilePath $testExe -Wait -PassThru -RedirectStandardOutput $stdoutPath -RedirectStandardError $stderrPath
    if (Test-Path -LiteralPath $stdoutPath) { Get-Content -LiteralPath $stdoutPath }
    if (Test-Path -LiteralPath $stderrPath) { Get-Content -LiteralPath $stderrPath | ForEach-Object { Write-Warning $_ } }
    if ($testProcess.ExitCode -ne 0) {
        throw "Provider smoke test failed with exit code $($testProcess.ExitCode)"
    }
} finally {
    Remove-Item -LiteralPath $testRoot -Recurse -Force -ErrorAction SilentlyContinue
}

Write-Host 'All smoke tests passed.'
