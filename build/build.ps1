[CmdletBinding()]
param(
    [string] $OutputDirectory = (Join-Path $PSScriptRoot '..\dist'),
    [switch] $WithSymbols,
    [switch] $DryRun
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$project = Join-Path $root 'src\Lv6.Remark.App\Lv6.Remark.App.csproj'
$runtime = (Get-Content -Raw (Join-Path $PSScriptRoot 'runtime-version.txt')).Trim()
$version = & dotnet msbuild $project -nologo -getProperty:Version -p:Platform=x64
if ($LASTEXITCODE -ne 0 -or $version -notmatch '^[0-9][A-Za-z0-9.+-]*$') {
    throw "Invalid project version: $version"
}

$package = "lv6-remark-$version-win-x64"
$archives = @(@{ Name = "$package.zip" })
if ($WithSymbols) { $archives += @{ Name = "$package-symbols.zip" } }
$publish = @(
    'publish', $project, '-c', 'Release', '-r', 'win-x64', '--self-contained', 'false',
    '-p:PublishSingleFile=true', '-p:IncludeNativeLibrariesForSelfExtract=false',
    '-p:Platform=x64', "-p:RuntimeFrameworkVersion=$runtime", '-p:RollForward=LatestPatch',
    '-p:DebugType=portable', '-p:DebugSymbols=true'
)
if ($DryRun) {
    Write-Output ("dotnet " + ($publish -join ' ') + ' -o <staging>')
    foreach ($archive in $archives) { Write-Output (Join-Path $OutputDirectory $archive.Name) }
    return
}

$destination = (New-Item -ItemType Directory -Force -Path $OutputDirectory).FullName
$stage = Join-Path $destination ('.publish.' + [guid]::NewGuid().ToString('N'))
$app = Join-Path $stage 'app'
$symbols = Join-Path $stage 'symbols'
[void](New-Item -ItemType Directory -Path $app, $symbols)
try {
    & dotnet @publish -o $app
    if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed.' }

    & python (Join-Path $PSScriptRoot 'single_file.py') $app $runtime
    if ($LASTEXITCODE -ne 0) { throw 'Unexpected single-file bundle or runtime configuration.' }
    $required = @('lv6-remark.exe', 'lv6-remark.pdb')
    foreach ($asset in $required) {
        if (-not (Test-Path -LiteralPath (Join-Path $app $asset) -PathType Leaf)) {
            throw "Missing $asset"
        }
    }

    # File content stays UTF-8. Build the localized filename using Unicode code points for Windows PowerShell 5.1.
    $environmentName = (-join [char[]](0x8FD0, 0x884C, 0x73AF, 0x5883)) + '.txt'
    foreach ($asset in @('README.md', 'LICENSE', 'THIRD_PARTY_NOTICES.md', $environmentName)) {
        Copy-Item -LiteralPath (Join-Path $root $asset) -Destination $app
    }
    $environment = Join-Path $app $environmentName
    $explanation = [IO.File]::ReadAllText($environment)
    if (-not $explanation.Contains($runtime)) { throw 'Runtime version missing from environment notes.' }
    foreach ($asset in (Get-ChildItem -LiteralPath $app -File -Recurse)) {
        $relative = $asset.FullName.Substring($app.Length + 1)
        if ($relative -match '^runtimes[/\\](linux|osx)' -or
            $asset.Extension -in @('.so', '.dylib', '.bat', '.ps1', '.sh', '.py', '.msi') -or
            $asset.Name -match 'xunit|testhost|avalonia\.headless|lv6\.remark(\.tiff)?\.tests') {
            throw "Unexpected development, test or non-Windows asset: $relative"
        }

        # Debug symbols never ship inside the application package; they are only archived on request.
        if ($asset.Extension -eq '.pdb') {
            if (-not $WithSymbols) {
                Remove-Item -LiteralPath $asset.FullName -Force
                continue
            }
            $path = Join-Path $symbols $relative
            [void](New-Item -ItemType Directory -Force -Path (Split-Path -Parent $path))
            Move-Item -LiteralPath $asset.FullName -Destination $path
        }
    }

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archiveRoots = @{ "$package.zip" = $app; "$package-symbols.zip" = $symbols }
    foreach ($archive in $archives) {
        $temporaryZip = Join-Path $stage $archive.Name
        [IO.Compression.ZipFile]::CreateFromDirectory($archiveRoots[$archive.Name], $temporaryZip,
            [IO.Compression.CompressionLevel]::Optimal, $false)
        $target = Join-Path $destination $archive.Name
        Move-Item -LiteralPath $temporaryZip -Destination $target -Force
        $length = (Get-Item -LiteralPath $target).Length
        $digest = (Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash.ToLowerInvariant()
        Write-Output ("{0}  {1} bytes  SHA256 {2}" -f $archive.Name, $length, $digest)
    }
}
finally {
    Remove-Item -LiteralPath $stage -Recurse -Force
}
