# Runs tools/mesh-live inside the Windows VM as the logged-in user (called by tools/mesh-live.sh).
# Copies the sources to %TEMP%, builds them for .NET Framework 4.8, puts the Tsuzuri MeshCentral settings
# (mesh.json, mesh-password.dat of Tsuzuri\bin\Release; DPAPI of this user) next to the exe, runs it and
# deletes the whole work folder (with the copied settings) at the end. Keep this file ASCII only.
param(
    [Parameter(Mandatory = $true)][string]$Root,
    [Parameter(Mandatory = $true)][string]$DeviceBase64,
    [string]$Options = ''
)
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false)
$device = [System.Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($DeviceBase64))
$work = Join-Path $env:TEMP ('tsuzuri-mesh-live-' + [Guid]::NewGuid().ToString('N').Substring(0, 8))
try {
    foreach ($dir in @('tools\mesh-live', 'Tsuzuri\Remote', 'Tsuzuri\Markdown', 'TsuzuriMcp')) { New-Item -ItemType Directory -Path (Join-Path $work $dir) -Force | Out-Null }
    Copy-Item (Join-Path $Root 'tools\mesh-live\Program.cs'), (Join-Path $Root 'tools\mesh-live\MeshLive.csproj') (Join-Path $work 'tools\mesh-live')
    Copy-Item (Join-Path $Root 'Tsuzuri\Remote\*.cs') (Join-Path $work 'Tsuzuri\Remote')
    Copy-Item (Join-Path $Root 'Tsuzuri\SafeFile.cs') (Join-Path $work 'Tsuzuri')
    Copy-Item (Join-Path $Root 'Tsuzuri\Markdown\AiGuard.cs') (Join-Path $work 'Tsuzuri\Markdown')
    Copy-Item (Join-Path $Root 'TsuzuriMcp\Json.cs') (Join-Path $work 'TsuzuriMcp')
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'; $env:DOTNET_NOLOGO = '1'
    & dotnet build (Join-Path $work 'tools\mesh-live\MeshLive.csproj') -c Release -nologo -v q -clp:ErrorsOnly | Out-Host
    if ($LASTEXITCODE -ne 0) { Write-Output 'build failed'; exit 2 }
    $bin = Join-Path $work 'tools\mesh-live\bin\Release\net48'
    foreach ($name in @('mesh.json', 'mesh-password.dat')) {
        $from = Join-Path $Root ('Tsuzuri\bin\Release\' + $name)
        if (-not (Test-Path -LiteralPath $from)) { Write-Output ('missing ' + $name + ' in Tsuzuri\bin\Release (set up MeshCentral in Tsuzuri first)'); exit 2 }
        Copy-Item -LiteralPath $from -Destination $bin
    }
    $arguments = @($device) + @($Options.Split(' ', [StringSplitOptions]::RemoveEmptyEntries))
    & (Join-Path $bin 'MeshLive.exe') @arguments
    exit $LASTEXITCODE
} finally {
    Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue
}
