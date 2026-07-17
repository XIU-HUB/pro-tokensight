$ErrorActionPreference = 'Stop'

$projectRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
$testRoot = Join-Path $projectRoot '.ci-test-build'
$resolvedTestRoot = [System.IO.Path]::GetFullPath($testRoot)

if (-not $resolvedTestRoot.StartsWith($projectRoot + [System.IO.Path]::DirectorySeparatorChar, [System.StringComparison]::OrdinalIgnoreCase)) {
    throw "Refusing to use a test directory outside the project: $resolvedTestRoot"
}

try {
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

    $programFilesRoot = ${env:ProgramFiles(x86)}
    if (-not $programFilesRoot) {
        $programFilesRoot = $env:ProgramFiles
    }

    $referenceRoot = Join-Path $programFilesRoot 'Reference Assemblies\Microsoft\Framework\.NETFramework\v4.7.2'
    if (-not (Test-Path -LiteralPath (Join-Path $referenceRoot 'mscorlib.dll'))) {
        throw '.NET Framework 4.7.2 reference assemblies were not found.'
    }

    $references = @(
        'mscorlib.dll',
        'System.dll',
        'System.Core.dll',
        'System.Web.Extensions.dll'
    ) | ForEach-Object { '/reference:' + (Join-Path $referenceRoot $_) }

    $sources = @(
        (Join-Path $projectRoot 'src\QuotaModels.cs'),
        (Join-Path $projectRoot 'src\JsonHelpers.cs'),
        (Join-Path $projectRoot 'src\ProcessJob.cs'),
        (Join-Path $projectRoot 'src\CodexSessionModels.cs'),
        (Join-Path $projectRoot 'src\CodexQuotaProvider.cs'),
        (Join-Path $projectRoot 'src\EnvironmentInfoProvider.cs'),
        (Join-Path $projectRoot '.github\tests\OfflineProviderTests.cs')
    )

    $testExe = Join-Path $testRoot 'OfflineProviderTests.exe'
    & $compiler /nologo /noconfig /nostdlib+ /target:exe /optimize+ /warn:4 "/out:$testExe" $references $sources
    if ($LASTEXITCODE -ne 0) {
        throw "Offline test compilation failed with exit code $LASTEXITCODE"
    }

    & $testExe
    if ($LASTEXITCODE -ne 0) {
        throw "Offline provider tests failed with exit code $LASTEXITCODE"
    }
} finally {
    Remove-Item -LiteralPath $testRoot -Recurse -Force -ErrorAction SilentlyContinue
}
