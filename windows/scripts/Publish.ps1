param([Parameter(Mandatory)][ValidatePattern('^\d+\.\d+\.\d+$')][string]$Version,[switch]$Installer,[string]$InnoCompiler='')
$ErrorActionPreference='Stop'
$appRoot=Split-Path $PSScriptRoot -Parent
$repoRoot=Split-Path $appRoot -Parent
$commit=git -C $appRoot rev-parse --verify HEAD
if($LASTEXITCODE -ne 0 -or $commit -notmatch '^[a-f0-9]{40}$'){throw 'Release requires a Git source commit.'}
function Confirm-Source {
    $dirty=git -C $appRoot status --porcelain --untracked-files=all
    if($LASTEXITCODE -ne 0 -or $dirty -or (git -C $appRoot rev-parse HEAD) -cne $commit){throw 'Release requires a clean checkout at the evaluated source commit.'}
}
Confirm-Source
$configured=[xml](Get-Content -LiteralPath (Join-Path $appRoot 'src/MasonAgent/MasonAgent.csproj') -Raw)
if($configured.SelectSingleNode('/Project/PropertyGroup/Version').InnerText -cne $Version){throw "Requested version differs from the source version."}
& (Join-Path $PSScriptRoot 'Prepare-LanguageTools.ps1')
$payload=Join-Path $appRoot "artifacts/MasonAgent-$Version-win-x64"
if(Test-Path -LiteralPath $payload){throw "Release already exists: $payload"}
# The scripted checks run before a merge (Run-Checks.ps1, the Windows pull-request workflow), not here: a release builds and packages.
dotnet publish (Join-Path $appRoot 'src/MasonAgent/MasonAgent.csproj') -c Release -p:DebugType=None -r win-x64 --self-contained true -p:Platform=x64 -p:PlaywrightPlatform=win-x64 -p:UseSharedCompilation=false -p:NuGetAudit=false -p:Version=$Version -o $payload -m:1
if($LASTEXITCODE -ne 0){throw 'App publish failed'}
$cliOutput=Join-Path $appRoot '.cache/cli-publish'
dotnet publish (Join-Path $appRoot 'src/Mason.Cli') -c Release -r win-x64 --self-contained true -p:PublishReadyToRun=true -p:Version=$Version -p:UseSharedCompilation=false -p:NuGetAudit=false -m:1 -o $cliOutput
if($LASTEXITCODE -ne 0){throw 'Headless CLI publish failed'}
foreach($name in 'mason.exe','mason.dll','mason.deps.json','mason.runtimeconfig.json'){
    Copy-Item -LiteralPath (Join-Path $cliOutput $name) -Destination $payload
}
& (Join-Path $payload 'mason.exe') --help
if($LASTEXITCODE -ne 0){throw 'Published CLI failed startup'}
& (Join-Path $PSScriptRoot 'Build-CliLauncher.ps1') -Payload $payload
& (Join-Path $PSScriptRoot 'Collect-Licenses.ps1') -Payload $payload -Assets (Join-Path $appRoot 'src/MasonAgent/obj/project.assets.json')
& (Join-Path $PSScriptRoot 'Assert-ReleasePayload.ps1') -Payload $payload
Confirm-Source
if(!([Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $payload 'MasonAgent.dll')).ProductVersion).EndsWith("+$commit")){throw 'Published app has the wrong source revision.'}
$source=[ordered]@{Version=$Version;Commit=$commit;Tree=(git -C $appRoot rev-parse 'HEAD^{tree}')}
[pscustomobject]$source | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $payload 'release-source.json') -Encoding utf8
Copy-Item -LiteralPath (Join-Path $repoRoot 'README.md') -Destination $payload
Copy-Item -LiteralPath (Join-Path $repoRoot 'LICENSE') -Destination $payload
Copy-Item -LiteralPath (Join-Path $repoRoot 'THIRD-PARTY-NOTICES.md') -Destination $payload
Copy-Item -LiteralPath (Join-Path $appRoot 'src/MasonAgent/Assets/Fonts/LICENSE-Manrope.txt') -Destination (Join-Path $payload 'licenses')
if(-not(Test-Path -LiteralPath (Join-Path $payload 'MasonAgent.exe')) -or -not(Test-Path -LiteralPath (Join-Path $payload 'MasonAgent.pri'))){throw 'Executable or WinUI resources missing'}
# Mason Agent never ships the Postgres provider.
if(Test-Path -LiteralPath (Join-Path $payload 'Npgsql.dll')){throw 'Database provider leaked into Mason Agent'}
Get-ChildItem -LiteralPath $payload -File -Recurse | ForEach-Object{[pscustomobject]@{Path=$_.FullName.Substring($payload.Length+1);Sha256=(Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash;Bytes=$_.Length}} | ConvertTo-Json -Depth 3 | Set-Content -LiteralPath (Join-Path $payload 'payload-manifest.json') -Encoding utf8
Compress-Archive -LiteralPath $payload -DestinationPath "$payload.zip" -CompressionLevel Optimal
if($Installer){
    if(-not(Test-Path -LiteralPath $InnoCompiler -PathType Leaf)){throw 'Provide an existing Inno Setup compiler with -InnoCompiler.'}
    & $InnoCompiler "/DAppVersion=$Version" "/DPayloadDir=$payload" "/DOutputPath=$appRoot/artifacts" (Join-Path $appRoot 'packaging/MasonAgent.iss')
    if($LASTEXITCODE -ne 0){throw 'Installer compile failed'}
}
Write-Output "Published Mason Agent: $payload"
