# Runs the scripted coding checks: the full suite, then the extension, modern and checkout suites. No model is needed.
# The Windows pull-request workflow runs this before a merge, without the detached terminal check
# (MASON_SKIP_TERMINAL_CHECK=1): run it on a PC, where everything runs, before a release. A release only builds and
# packages (Publish.ps1).
$ErrorActionPreference='Stop'
$appRoot=Split-Path $PSScriptRoot -Parent
& (Join-Path $PSScriptRoot 'Prepare-LanguageTools.ps1')
$checks=Join-Path $appRoot 'tests/Mason.CodeChecks'
dotnet build $checks -c Release -p:UseSharedCompilation=false -p:NuGetAudit=false -m:1
if($LASTEXITCODE -ne 0){throw 'Coding checks build failed'}
$previousData=$env:MASON_DATA_HOME
function New-CheckFolder([string]$name){Join-Path ([IO.Path]::GetTempPath()) ("mason-$name-"+[guid]::NewGuid().ToString('N'))}
try {
    if(!$previousData){$env:MASON_DATA_HOME=Join-Path $appRoot '.cache/check-profile'}
    dotnet run --no-build --project $checks -c Release
    if($LASTEXITCODE -ne 0){throw 'The full coding checks failed'}
    dotnet run --no-build --project $checks -c Release -- --extension-checks (New-CheckFolder 'extensions')
    if($LASTEXITCODE -ne 0){throw 'The extension checks failed'}
    dotnet run --no-build --project $checks -c Release -- --modern-checks (New-CheckFolder 'modern')
    if($LASTEXITCODE -ne 0){throw 'The search, Git, steering, rewind or investigation checks failed'}
} finally {$env:MASON_DATA_HOME=$previousData}
# The command line's detached terminal: start one, leave, come back, send input, end it. Then mason at its prompt, with a
# stand-in for the model. They publish the command line and drive it, so they run on a PC and not on GitHub's runner.
if($env:MASON_SKIP_TERMINAL_CHECK -ne '1'){
    $cli=Join-Path $appRoot '.cache/check-cli'
    dotnet publish (Join-Path $appRoot 'src/Mason.Cli') -c Release -r win-x64 --self-contained true -p:UseSharedCompilation=false -p:NuGetAudit=false -m:1 -o $cli
    if($LASTEXITCODE -ne 0){throw 'Command line publish failed'}
    & python (Join-Path $appRoot 'tests/terminal/reattach.py') (Join-Path $cli 'mason.exe') (New-CheckFolder 'task-client')
    if($LASTEXITCODE -ne 0){throw 'The detached terminal check failed'}
    & python (Join-Path $appRoot 'tests/terminal/prompt.py') (Join-Path $cli 'mason.exe') (New-CheckFolder 'prompt')
    if($LASTEXITCODE -ne 0){throw 'The prompt checks failed'}
}
