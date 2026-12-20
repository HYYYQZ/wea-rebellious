param([switch]$Publish, [string]$DotnetExe)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if ($DotnetExe) {
  if (!(Test-Path -LiteralPath $DotnetExe -PathType Leaf)) {
    throw "The specified .NET SDK executable does not exist: $DotnetExe"
  }
  $dotnet = (Get-Item -LiteralPath $DotnetExe).FullName
} else {
  $command = Get-Command dotnet.exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
  if (!$command) { throw 'Install the .NET 8 SDK and make dotnet.exe available on PATH, or pass -DotnetExe.' }
  $dotnet = $command.Source
}
# Supply missing variables only to this process tree; do not edit system configuration.
if (!$env:APPDATA) { $env:APPDATA = Join-Path $env:USERPROFILE 'AppData\Roaming' }
if (!$env:LOCALAPPDATA) { $env:LOCALAPPDATA = Join-Path $env:USERPROFILE 'AppData\Local' }
if (!$env:PROGRAMDATA) { $env:PROGRAMDATA = 'C:\ProgramData' }
if (!$env:ProgramFiles) { $env:ProgramFiles = 'C:\Program Files' }
if (!${env:ProgramFiles(x86)}) { ${env:ProgramFiles(x86)} = 'C:\Program Files (x86)' }
if (!$env:ProgramW6432) { $env:ProgramW6432 = 'C:\Program Files' }
if (!$env:OS) { $env:OS = 'Windows_NT' }
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$project = Join-Path $root 'windows\fluent\WEA.csproj'
if ($Publish) {
  & $dotnet publish $project -c Release -r win-x64 '-p:DefineConstants=WEA_MULTI_DESKTOP_PREVIEW%3BWEA_LOCAL_DRAFT_PREVIEW' --self-contained false -o (Join-Path $root 'bin\fluent-release')
} else { & $dotnet build $project }
if ($LASTEXITCODE -ne 0) { throw 'Fluent build failed' }
