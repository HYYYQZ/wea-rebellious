# Rebuild the native-clipboard Alpha runtime in an empty, isolated directory.
[CmdletBinding()]
param(
 [Parameter(Mandatory)][string]$SourceArchive,
 [Parameter(Mandatory)][string]$FfmpegPrefix,
 [Parameter(Mandatory)][string]$MsysRoot,
 [Parameter(Mandatory)][string]$GradleExe,
 [Parameter(Mandatory)][string]$OutputDirectory
)
$ErrorActionPreference='Stop'
$revision='a60891aea193d92e7e5c3942700eca63f9d19a5f'
$archive=(Resolve-Path -LiteralPath $SourceArchive).Path
if ((Get-FileHash -LiteralPath $archive).Hash -ne 'A0D699FC7388B8252416C49E6293639DE39AB76A03E7302DDCED56C284D45200') { throw 'Source archive hash mismatch' }
$msys=(Resolve-Path -LiteralPath $MsysRoot).Path
$ffmpeg=(Resolve-Path -LiteralPath $FfmpegPrefix).Path
$gradle=(Resolve-Path -LiteralPath $GradleExe).Path
if (Test-Path -LiteralPath $OutputDirectory) { throw 'Choose a new build directory' }
$work=(New-Item -ItemType Directory -Path $OutputDirectory).FullName
& "$env:SystemRoot/System32/tar.exe" -xf $archive -C $work
if($LASTEXITCODE){throw 'Could not extract pinned scrcpy source'}
$src=Join-Path $work "scrcpy-$revision"
$patchDir=Join-Path $PSScriptRoot '../../upstream/scrcpy-5.0.1/patches'
$utf8=[Text.UTF8Encoding]::new($false,$true)
$patches=@(
 'unicode-clipboard','serialize-paste','candidate-position','preserve-input-queue',
 'right-click-long-press','wea-wheel-pinch','wea-local-draft-pipe',
 'wea-clipboard-origin','wea-native-clipboard-guard'
)
$changed=[System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
git -C $src init -q
if($LASTEXITCODE){throw 'Could not initialize isolated patch workspace'}
foreach($name in $patches){
 $srcPatch=(Resolve-Path -LiteralPath (Join-Path $patchDir "$name.patch")).Path
 $patch=Join-Path $work "$name.patch"
 $normalized=[IO.File]::ReadAllText($srcPatch,$utf8).Replace("`r`n","`n")
 [IO.File]::WriteAllText($patch,$normalized,$utf8)
 foreach($m in [regex]::Matches($normalized,'(?m)^diff --git a/([A-Za-z0-9_./-]+) b/\1$')){
  $rel=$m.Groups[1].Value
  if(-not ($rel.StartsWith('app/src/') -or $rel.StartsWith('server/src/')) -or $rel.Split('/') -contains '..'){throw 'Unexpected patch path'}
  [void]$changed.Add($rel)
 }
 git -C $src -c core.autocrlf=false apply --whitespace=error-all $patch
 if($LASTEXITCODE){throw "Could not apply $name"}
}
if($changed.Count -ne 10){throw 'Unexpected changed-source inventory'}
foreach($rel in $changed){
 $p=(Resolve-Path -LiteralPath (Join-Path $src $rel)).Path
 $bytes=[IO.File]::ReadAllText($p,$utf8)
 [IO.File]::WriteAllText($p,"/* Modified by WEA contributors (2026): Alpha input and clipboard. See the accompanying patch set. */`n"+$bytes,$utf8)
}
$env:MSYSTEM='UCRT64'
$env:WEA_ALPHA_SCRCPY_SRC=$src
$env:WEA_ALPHA_FFMPEG_PREFIX=$ffmpeg
& (Join-Path $msys 'usr/bin/bash.exe') -lc 'set -e; cd "$(cygpath -u "$WEA_ALPHA_SCRCPY_SRC")"; export PKG_CONFIG_PATH="$(cygpath -u "$WEA_ALPHA_FFMPEG_PREFIX")/lib/pkgconfig"; for module in libavcodec libavformat libavutil libswresample; do test "$(realpath "$(cygpath -u "$(pkg-config --variable=pcfiledir "$module")")")" = "$(realpath "$PKG_CONFIG_PATH")"; done; meson setup build-alpha --buildtype=release -Dcompile_server=false -Dportable=true -Dusb=true; ninja -j4 -C build-alpha; meson test -C build-alpha --print-errorlogs; objdump -p build-alpha/app/scrcpy.exe > build-alpha/pe-imports.txt'
if($LASTEXITCODE){throw 'Windows scrcpy client build failed'}
& $gradle -p $src --offline :server:assembleRelease
if($LASTEXITCODE){throw 'scrcpy Android server build failed'}
$server=@(Get-ChildItem "$src/server/build/outputs/apk/release" -Filter '*.apk' -File)
if($server.Count -ne 1){throw 'Expected exactly one scrcpy server artifact'}
Get-FileHash -LiteralPath @((Join-Path $src 'build-alpha/app/scrcpy.exe'),$server[0].FullName)
