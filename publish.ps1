<#
.SYNOPSIS
	Builds Timelapse release packages: framework-dependent single-file executables for Linux x64, Linux ARM64 and Windows x64.

.DESCRIPTION
	Output goes to Releases\<version>\ :
	  Timelapse-linux-x64.tar.gz     (contains the executable "Timelapse")
	  Timelapse-linux-arm64.tar.gz
	  Timelapse-win-x64.zip          (contains "Timelapse.exe")
	  SHA256SUMS                     (checked by timelapse_install.sh)
	The target machine needs the .NET 10 runtime (ASP.NET Core is not required).

.PARAMETER Runtime
	Build only the given runtime identifiers, e.g. -Runtime linux-arm64.

.PARAMETER SkipTests
	Do not run the unit tests first.
#>
param(
	[string[]]$Runtime = @('linux-x64', 'linux-arm64', 'win-x64'),
	[switch]$SkipTests
)
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$project = Join-Path $root 'Timelapse\Timelapse.csproj'

if (-not $SkipTests) {
	dotnet test (Join-Path $root 'Timelapse.Tests\Timelapse.Tests.csproj') -c Release
	if ($LASTEXITCODE -ne 0) { throw 'Unit tests failed.' }
}

[xml]$csproj = Get-Content $project
$version = ($csproj.Project.PropertyGroup | Where-Object { $_.Version } | Select-Object -First 1).Version
if (-not $version) { throw 'Could not read <Version> from Timelapse.csproj.' }
$outRoot = Join-Path $root "Releases\$version"
$staging = Join-Path $outRoot 'staging'
if (Test-Path $staging) { Remove-Item -Recurse -Force $staging }
New-Item -ItemType Directory -Force $staging | Out-Null

$packages = @()
foreach ($rid in $Runtime) {
	$tfm = if ($rid.StartsWith('win')) { 'net10.0-windows7.0' } else { 'net10.0' }
	$dir = Join-Path $staging $rid
	Write-Host "Publishing $rid ($tfm)..." -ForegroundColor Cyan
	dotnet publish $project -c Release -f $tfm -r $rid --self-contained false -p:PublishSingleFile=true -o $dir
	if ($LASTEXITCODE -ne 0) { throw "Publish failed for $rid." }
	# Only the executable is shipped; symbols are embedded and BPUtil's XML docs are not needed.
	Get-ChildItem $dir -Exclude 'Timelapse', 'Timelapse.exe' | Remove-Item -Recurse -Force
	if ($rid.StartsWith('win')) {
		$pkg = Join-Path $outRoot "Timelapse-$rid.zip"
		if (Test-Path $pkg) { Remove-Item $pkg }
		Compress-Archive -Path (Join-Path $dir 'Timelapse.exe') -DestinationPath $pkg
	}
	else {
		$pkg = Join-Path $outRoot "Timelapse-$rid.tar.gz"
		if (Test-Path $pkg) { Remove-Item $pkg }
		# Windows' bsdtar keeps no Unix mode bits; the install script runs chmod +x after extracting.
		tar -czf $pkg -C $dir Timelapse
		if ($LASTEXITCODE -ne 0) { throw "tar failed for $rid." }
	}
	$packages += $pkg
}
Remove-Item -Recurse -Force $staging

$sums = foreach ($p in $packages) {
	$h = (Get-FileHash -Algorithm SHA256 $p).Hash.ToLowerInvariant()
	"$h  $(Split-Path -Leaf $p)"
}
# LF line endings so sha256sum -c accepts the file.
[IO.File]::WriteAllText((Join-Path $outRoot 'SHA256SUMS'), (($sums -join "`n") + "`n"))

Write-Host ''
Write-Host "Release $version written to $outRoot" -ForegroundColor Green
Get-ChildItem $outRoot | ForEach-Object { '{0,12:N0}  {1}' -f $_.Length, $_.Name }
