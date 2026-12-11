#requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $InputDirectory,

    [Parameter(Mandatory)]
    [string] $OutputDirectory
)

$ErrorActionPreference = 'Stop'
if (-not $IsWindows -or [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture -ne 'X64') {
    throw 'Build on x64 Windows with PowerShell 7.'
}

$inputs = (Resolve-Path -LiteralPath $InputDirectory).ProviderPath
$destination = [IO.Path]::GetFullPath($OutputDirectory)
$metadata = Get-Content -LiteralPath "$PSScriptRoot/frozen-inputs.json" -Raw | ConvertFrom-Json -AsHashtable
if ($metadata.Format -cne 'EnhancedZune.InstallerInputs.1') {
    throw 'Unsupported installer input manifest.'
}

$names = @('Enhanced-Zune-Setup.exe', 'Enhanced-Zune-Recovery.exe', 'SHA256SUMS.txt')
foreach ($name in $names) {
    if (Test-Path -LiteralPath (Join-Path $destination $name)) {
        throw "Choose an output directory without $name."
    }
}

$dotnet = Join-Path $env:ProgramFiles 'dotnet/dotnet.exe'
$compiler = Join-Path $env:ProgramFiles "dotnet/sdk/$($metadata.CompilerSdk)/Roslyn/bincore/csc.dll"
$framework = Join-Path $env:WINDIR 'Microsoft.NET/Framework64/v4.0.30319'
if (!(Test-Path -LiteralPath $dotnet -PathType Leaf) -or
    !(Test-Path -LiteralPath $compiler -PathType Leaf) -or
    !(Test-Path -LiteralPath (Join-Path $framework 'mscorlib.dll') -PathType Leaf)) {
    throw "Install the x64 .NET SDK $($metadata.CompilerSdk) and enable .NET Framework 4.x on this build PC."
}

foreach ($inputFile in $metadata.Files) {
    $path = Join-Path $inputs $inputFile.Path
    if (!(Test-Path -LiteralPath $path -PathType Leaf)) {
        throw "Missing frozen input $($inputFile.Path)."
    }
    if ((Get-Item -LiteralPath $path).Length -ne $inputFile.Bytes -or
        (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -cne $inputFile.SHA256) {
        throw "Byte count or SHA-256 differs for frozen input $($inputFile.Path)."
    }
}

$destination = (New-Item -ItemType Directory -Path $destination -Force).FullName
$stage = Join-Path $destination ('.installer-build-' + [guid]::NewGuid().ToString('N'))
# Keep the same virtual source, resource and output paths as the reference build.
$work = Join-Path $stage 'Enhanced-Zune-Final-2026-12-11/Build'
$sourceGroups = [ordered]@{
    setup = @('Program.cs', 'SetupLaunch.cs', 'SetupIdentity.cs', 'BundleVerification.cs', 'RadioDefaults.cs',
        'OriginalMedia.cs', 'OriginalMediaTypes.cs', 'OriginalMediaBundle.cs', 'Prerequisites.cs', 'WindowsComponents.cs',
        'RadioPresets.json', 'original-media.json', 'WindowsComponents.ps1', 'installer.manifest')
    Defaults = @('InitialPreferences.cs', 'FirstRunPreferenceJournal.cs')
    Hardware = @('HardwareDefaults.cs')
    'setup-engine' = @('CombinedEngine.cs', 'SlotSupport.cs', 'SecurityRecords.cs', 'BackgroundResources.cs')
    recovery = @('RecoveryProgram.cs')
}
foreach ($group in $sourceGroups.GetEnumerator()) {
    $path = Join-Path $work $group.Key
    [void][IO.Directory]::CreateDirectory($path)
    foreach ($name in $group.Value) {
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot "$($group.Key)/$name") -Destination $path
    }
}
foreach ($inputFile in $metadata.Files) {
    $path = Join-Path $work $inputFile.Path
    [void][IO.Directory]::CreateDirectory((Split-Path -Parent $path))
    Copy-Item -LiteralPath (Join-Path $inputs $inputFile.Path) -Destination $path
    if ((Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -cne $inputFile.SHA256) {
        throw "Staged input hash differs for $($inputFile.Path)."
    }
}

$setup = Join-Path $work 'setup'
$engine = Join-Path $work 'setup-engine'
$recovery = Join-Path $work 'recovery'
$manifest = Join-Path $setup 'installer.manifest'
$setupOut = Join-Path $setup 'dist/Enhanced-Zune-Setup-preview.exe'
$recoveryOut = Join-Path $recovery 'dist/Enhanced-Zune-Recovery.exe'
[void][IO.Directory]::CreateDirectory((Split-Path -Parent $setupOut))
[void][IO.Directory]::CreateDirectory((Split-Path -Parent $recoveryOut))

$options = @('/nologo', '/nostdlib+', '/optimize+', '/target:winexe', '/platform:x64', '/debug-', '/deterministic+',
    '/langversion:7.3', "/pathmap:$stage=/_/EnhancedZune")
$frameworkNames = @('mscorlib.dll', 'System.dll', 'System.Core.dll', 'System.Web.Extensions.dll',
    'System.Windows.Forms.dll', 'System.Drawing.dll', 'System.IO.Compression.dll', 'System.IO.Compression.FileSystem.dll')
$setupFramework = @($frameworkNames[0..2]) + @('System.Management.dll') + @($frameworkNames[3..7])
$setupReferences = $setupFramework | ForEach-Object { '/r:' + (Join-Path $framework $_) }
$recoveryReferences = $frameworkNames | ForEach-Object { '/r:' + (Join-Path $framework $_) }
$engineSources = $sourceGroups['setup-engine'] | ForEach-Object { Join-Path $engine $_ }
$setupSources = @($sourceGroups.setup | Where-Object { $_.EndsWith('.cs') } | ForEach-Object { Join-Path $setup $_ })
$setupSources += $sourceGroups.Defaults | ForEach-Object { Join-Path $work "Defaults/$_" }
$setupSources += Join-Path $work 'Hardware/HardwareDefaults.cs'
$setupSources += $engineSources
$recoverySources = @((Join-Path $recovery 'RecoveryProgram.cs'), (Join-Path $setup 'SetupIdentity.cs')) + $engineSources

$artwork = [ordered]@{
    'zunesetup_exe-2-410x152.png' = 'background.png'
    'zunesetup_exe-3-90x35.png' = 'wordmark.png'
    'zunesetup_exe-5-62x25.png' = 'button.png'
    'zunesetup_exe-6-62x25.png' = 'button-disabled.png'
}
$setupArt = Join-Path $work 'visual-reference'
$recoveryArt = Join-Path $recovery 'assets'
$runtime = Join-Path $work 'prerequisites/windowsdesktop-runtime-8.0.31-win-x64.exe'
$releaseManifest = Join-Path $work 'release-payload/release-manifest.json'
$setupResources = @(
    "/resource:$setup/RadioPresets.json,RadioPresets.json",
    "/resource:$setup/payload.zip,payload.zip",
    "/resource:$setup/original-media.json,original-media.json",
    "/resource:$setup/WindowsComponents.ps1,WindowsComponents.ps1",
    "/resource:$setup/original-zune-x64.zip,original-zune-x64.zip",
    "/resource:$runtime,desktop-runtime.exe"
)
$recoveryResources = @("/resource:$releaseManifest,release-manifest.json")
foreach ($image in $artwork.GetEnumerator()) {
    $setupResources += "/resource:$setupArt/$($image.Key),$($image.Value)"
    $recoveryResources += "/resource:$recoveryArt/$($image.Key),$($image.Value)"
}

$setupResources += "/resource:$setupArt/zunesetup_exe-17-360x5.png,progress-gray.png"
$setupResources += "/resource:$setupArt/zunesetup_exe-18-360x5.png,progress-fill.png"

& $dotnet $compiler @options "/out:$setupOut" "/win32manifest:$manifest" "/win32icon:$setupArt/Installer.ico" @setupReferences @setupResources @setupSources
if ($LASTEXITCODE) { throw 'Setup compilation failed.' }
& $dotnet $compiler @options "/out:$recoveryOut" "/win32manifest:$manifest" "/win32icon:$recoveryArt/Recovery.ico" @recoveryReferences @recoveryResources @recoverySources
if ($LASTEXITCODE) { throw 'Recovery compilation failed.' }

$start = [Diagnostics.ProcessStartInfo]::new()
$start.FileName = $setupOut
$start.ArgumentList.Add('--verify-bundle')
$start.UseShellExecute = $false
$start.CreateNoWindow = $true
$start.RedirectStandardOutput = $true
$start.RedirectStandardError = $true
$process = [Diagnostics.Process]::Start($start)
try {
    $stdout = $process.StandardOutput.ReadToEndAsync()
    $stderr = $process.StandardError.ReadToEndAsync()
    $process.WaitForExit()
    $verificationText = $stdout.GetAwaiter().GetResult()
    $verificationError = $stderr.GetAwaiter().GetResult()
    if ($process.ExitCode -ne 0) { throw "Setup rejected its embedded bundle. $verificationError" }
} finally {
    $process.Dispose()
}
$verified = $verificationText | ConvertFrom-Json
$expectedManifest = Get-Content -LiteralPath $releaseManifest -Raw | ConvertFrom-Json -AsHashtable
if ($verified.Status -cne 'PASS_BUNDLED_CONTENT' -or $verified.Files -ne $expectedManifest.Files.Count -or
    $verified.InstallerActionsRun -or $verified.LiveFilesChanged) {
    throw 'Setup returned an unexpected bundle verification result.'
}

$setupAssembly = [Reflection.Assembly]::Load([IO.File]::ReadAllBytes($setupOut))
$recoveryAssembly = [Reflection.Assembly]::Load([IO.File]::ReadAllBytes($recoveryOut))
$hasher = [Security.Cryptography.SHA256]::Create()
try {
    $stream = $setupAssembly.GetManifestResourceStream('payload.zip')
    try { $archiveHash = [Convert]::ToHexString($hasher.ComputeHash($stream)) }
    finally { $stream.Dispose() }
    $expectedArchiveHash = ($metadata.Files | Where-Object Path -ceq 'setup/payload.zip').SHA256
    if ($archiveHash -cne $expectedArchiveHash) { throw 'Setup embeds a different frozen archive.' }

    $stream = $recoveryAssembly.GetManifestResourceStream('release-manifest.json')
    try { $recoveryManifestHash = [Convert]::ToHexString($hasher.ComputeHash($stream)) }
    finally { $stream.Dispose() }
    $expectedManifestHash = ($metadata.Files | Where-Object Path -ceq 'release-payload/release-manifest.json').SHA256
    if ($recoveryManifestHash -cne $expectedManifestHash) { throw 'Recovery embeds a different frozen manifest.' }
} finally {
    $hasher.Dispose()
}

$archive = [IO.Compression.ZipArchive]::new($setupAssembly.GetManifestResourceStream('payload.zip'),
    [IO.Compression.ZipArchiveMode]::Read)
try {
    $manifestReader = [IO.StreamReader]::new($archive.GetEntry('manifest.json').Open())
    try { $setupManifest = $manifestReader.ReadToEnd() | ConvertFrom-Json -AsHashtable }
    finally { $manifestReader.Dispose() }
} finally {
    $archive.Dispose()
}
if (($setupManifest | ConvertTo-Json -Depth 100 -Compress) -cne
    ($expectedManifest | ConvertTo-Json -Depth 100 -Compress)) {
    throw 'Setup and Recovery do not have matching manifest records.'
}

$results = foreach ($item in @(
    @{ Source = $setupOut; Name = $names[0] },
    @{ Source = $recoveryOut; Name = $names[1] }
)) {
    $path = Join-Path $destination $item.Name
    [IO.File]::Copy($item.Source, $path)
    $sha = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash
    $reference = $metadata.ReferenceOutputs | Where-Object Name -CEQ $item.Name
    [pscustomobject]@{
        Name = $item.Name
        Bytes = (Get-Item -LiteralPath $path).Length
        SHA256 = $sha
        MatchesReference = ($sha -ceq $reference.SHA256)
    }
}
$results | ForEach-Object { "$($_.SHA256)  $($_.Name)" } |
    Set-Content -LiteralPath (Join-Path $destination $names[2]) -Encoding ascii

# Only remove the build directory created directly under this invocation's output path.
$stageDirectory = Get-Item -LiteralPath $stage
if ($stageDirectory.Parent.FullName -ceq $destination -and
    $stageDirectory.Name -cmatch '^\.installer-build-[a-f0-9]{32}$' -and
    ($stageDirectory.Attributes -band [IO.FileAttributes]::ReparsePoint) -eq 0) {
    Remove-Item -LiteralPath $stageDirectory.FullName -Recurse -Force
}
[pscustomobject]@{Version = $expectedManifest.Version; Bundle = $verified; MatchingManifests = $true; Outputs = @($results)} |
    ConvertTo-Json -Depth 6

