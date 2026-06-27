[CmdletBinding()]
param(
	[ValidateSet('Debug', 'Release')]
	[string]$Configuration = 'Debug',

	[ValidateSet('x64', 'x86', 'arm64')]
	[string]$Platform = 'x64',

	[switch]$NoLaunch
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$projectPath = Join-Path $repoRoot 'src\Files.App\Files.App.csproj'
$manifestPath = Join-Path $repoRoot 'src\Files.App\Package.appxmanifest'
$appPackagesPath = Join-Path $repoRoot 'src\Files.App\AppPackages'
$publisherSubject = 'CN=Files'
$packageName = 'FilesDev'

function Get-MSBuildPath
{
	$command = Get-Command msbuild.exe -ErrorAction SilentlyContinue
	if ($command)
	{
		return $command.Source
	}

	$candidates = @(
		'C:\Program Files (x86)\Microsoft Visual Studio\18\BuildTools\MSBuild\Current\Bin\amd64\MSBuild.exe',
		'C:\Program Files\Microsoft Visual Studio\18\Professional\MSBuild\Current\Bin\amd64\MSBuild.exe',
		'C:\Program Files\Microsoft Visual Studio\18\Community\MSBuild\Current\Bin\amd64\MSBuild.exe'
	)

	foreach ($candidate in $candidates)
	{
		if (Test-Path -LiteralPath $candidate)
		{
			return $candidate
		}
	}

	throw 'MSBuild.exe was not found. Run this from a Visual Studio Developer PowerShell or install Visual Studio Build Tools.'
}

function Get-TrustedSigningCertificate
{
	$machineRootThumbprints = @(
		Get-ChildItem Cert:\LocalMachine\Root -ErrorAction SilentlyContinue |
			Where-Object Subject -eq $publisherSubject |
			ForEach-Object Thumbprint
	)

	$cert = Get-ChildItem Cert:\CurrentUser\My -ErrorAction SilentlyContinue |
		Where-Object { $_.Subject -eq $publisherSubject -and $_.HasPrivateKey -and $machineRootThumbprints -contains $_.Thumbprint } |
		Sort-Object NotAfter -Descending |
		Select-Object -First 1

	if ($cert)
	{
		return $cert
	}

	throw "No trusted package signing certificate was found. Expected a CurrentUser\My certificate with subject '$publisherSubject', a private key, and the same public certificate trusted in LocalMachine\Root."
}

function Get-ManifestVersion
{
	[xml]$xml = Get-Content -Path $manifestPath
	$ns = New-Object System.Xml.XmlNamespaceManager($xml.NameTable)
	$ns.AddNamespace('m', 'http://schemas.microsoft.com/appx/manifest/foundation/windows10')
	$identity = $xml.SelectSingleNode('/m:Package/m:Identity', $ns)
	return [Version]$identity.Version
}

function Get-NextPackageVersion
{
	param([Version]$SourceVersion)

	$installed = Get-AppxPackage -Name $packageName -ErrorAction SilentlyContinue |
		Sort-Object Version -Descending |
		Select-Object -First 1

	$revision = [Math]::Max($SourceVersion.Revision + 1, 1)
	$installedVersion = if ($installed) { [Version]$installed.Version } else { $null }
	if ($installedVersion -and
		$installedVersion.Major -eq $SourceVersion.Major -and
		$installedVersion.Minor -eq $SourceVersion.Minor -and
		$installedVersion.Build -eq $SourceVersion.Build)
	{
		$revision = [Math]::Max($revision, $installedVersion.Revision + 1)
	}

	if ($revision -gt 65535)
	{
		throw "Package revision would exceed the MSIX limit: $revision"
	}

	return [Version]::new($SourceVersion.Major, $SourceVersion.Minor, $SourceVersion.Build, $revision)
}

function Set-ManifestVersion
{
	param([Version]$Version)

	$xml = New-Object System.Xml.XmlDocument
	$xml.PreserveWhitespace = $true
	$xml.Load($manifestPath)

	$ns = New-Object System.Xml.XmlNamespaceManager($xml.NameTable)
	$ns.AddNamespace('m', 'http://schemas.microsoft.com/appx/manifest/foundation/windows10')
	$identity = $xml.SelectSingleNode('/m:Package/m:Identity', $ns)
	$identity.SetAttribute('Version', $Version.ToString())

	$settings = New-Object System.Xml.XmlWriterSettings
	$settings.Encoding = [System.Text.UTF8Encoding]::new($false)
	$settings.Indent = $false

	$writer = [System.Xml.XmlWriter]::Create($manifestPath, $settings)
	try
	{
		$xml.Save($writer)
	}
	finally
	{
		$writer.Dispose()
	}
}

$msbuild = Get-MSBuildPath
$cert = Get-TrustedSigningCertificate
$sourceVersion = Get-ManifestVersion
$deployVersion = Get-NextPackageVersion -SourceVersion $sourceVersion
$originalManifest = [System.IO.File]::ReadAllText($manifestPath)

Write-Host "Packaging $packageName $deployVersion for $Platform $Configuration..."

try
{
	Set-ManifestVersion -Version $deployVersion

	$msbuildArgs = @(
		$projectPath,
		'-restore',
		'-t:_GenerateAppxPackage',
		"-p:Configuration=$Configuration",
		"-p:Platform=$Platform",
		'-p:AppxBundle=Always',
		"-p:AppxBundlePlatforms=$Platform",
		'-p:AppxPackageSigningEnabled=true',
		"-p:PackageCertificateThumbprint=$($cert.Thumbprint)",
		'-v:quiet',
		'-clp:ErrorsOnly'
	)

	& $msbuild @msbuildArgs
	if ($LASTEXITCODE -ne 0)
	{
		throw "MSBuild failed with exit code $LASTEXITCODE."
	}
}
finally
{
	[System.IO.File]::WriteAllText($manifestPath, $originalManifest, [System.Text.UTF8Encoding]::new($false))
}

$bundleDir = Join-Path $appPackagesPath "Files.App_$($deployVersion)_${Configuration}_Test"
$bundlePath = Join-Path $bundleDir "Files.App_$($deployVersion)_${Platform}_${Configuration}.msixbundle"
if (-not (Test-Path -LiteralPath $bundlePath))
{
	throw "Expected package bundle was not found: $bundlePath"
}

Write-Host "Installing $bundlePath..."
Add-AppxPackage -Path $bundlePath -ForceApplicationShutdown -ForceUpdateFromAnyVersion

$installedPackage = Get-AppxPackage -Name $packageName
Write-Host "Installed $($installedPackage.PackageFullName)"

if (-not $NoLaunch)
{
	$launchTarget = "shell:AppsFolder\$($installedPackage.PackageFamilyName)!App"
	Write-Host "Launching $launchTarget"
	Start-Process explorer.exe $launchTarget
}
