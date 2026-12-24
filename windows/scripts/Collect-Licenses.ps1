# Puts the terms of every package a release contains into <payload>\licenses: one folder per package, copied from the
# packages this build restored, so they always belong to the versions that ship. packages.txt lists every package with its
# version, licence and owner; the ones that only name the MIT License have its text in THIRD-PARTY-NOTICES.md.
param([Parameter(Mandatory)][string]$Payload,[Parameter(Mandatory)][string]$Assets)
$ErrorActionPreference='Stop'
$root=(Get-Item -LiteralPath $Payload).FullName
$licenses=(New-Item -ItemType Directory -Force -Path (Join-Path $root 'licenses')).FullName
$restore=Get-Content -LiteralPath $Assets -Raw -Encoding UTF8 | ConvertFrom-Json

# The app and the command line each name the packages they carry. The .NET runtime is one of them, as a "runtimepack".
$names=@(foreach($program in 'MasonAgent.deps.json','mason.deps.json'){
    $libraries=(Get-Content -LiteralPath (Join-Path $root $program) -Raw -Encoding UTF8 | ConvertFrom-Json).libraries
    $libraries.PSObject.Properties | Where-Object {$_.Value.type -in 'package','runtimepack'} | ForEach-Object {$_.Name -replace '^runtimepack\.',''}
})
# A self-contained app also carries parts of the Windows App SDK that are copied in without being named there.
$names+=@($restore.libraries.PSObject.Properties | Where-Object {
    @($_.Value.files | Where-Object {$_ -like 'runtimes-framework/*.dll' -and (Test-Path -LiteralPath (Join-Path $root (Split-Path $_ -Leaf)))}).Count
} | ForEach-Object {$_.Name})

$list=foreach($name in ($names | Sort-Object -Unique)){
    $id,$version=$name -split '/'
    $folder=$restore.packageFolders.PSObject.Properties.Name | ForEach-Object {Join-Path $_ "$($id.ToLowerInvariant())/$($version.ToLowerInvariant())"} | Where-Object {Test-Path -LiteralPath $_ -PathType Container} | Select-Object -First 1
    if(-not $folder){throw "The licence of $name could not be read: its package is not on this computer."}
    $texts=@(Get-ChildItem -LiteralPath $folder -File | Where-Object {$_.Name -match '^(licen[cs]e|notice|third-?party-?notices?|copying)\b'})
    if($texts.Count){
        $to=New-Item -ItemType Directory -Force -Path (Join-Path $licenses $id)
        $texts | Copy-Item -Destination $to.FullName -Force
    }
    $about=([xml](Get-Content -LiteralPath (Get-ChildItem -LiteralPath $folder -Filter '*.nuspec' | Select-Object -First 1).FullName -Raw -Encoding UTF8)).package.metadata
    $terms=if($about.license.type -eq 'expression'){$about.license.'#text'}elseif($about.license.type -eq 'file'){"$id/$($about.license.'#text')"}else{$about.licenseUrl}
    "$id $version`r`n    Licence: $terms`r`n    $($about.copyright)`r`n    $($about.projectUrl)`r`n"
}
[IO.File]::WriteAllText((Join-Path $licenses 'packages.txt'),"The packages inside this copy of Mason Agent.`r`n`r`n"+($list -join "`r`n"),(New-Object Text.UTF8Encoding $true))
Write-Output "Collected the licences of $(@($list).Count) packages"
