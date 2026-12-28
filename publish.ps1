# Makes one self-contained program per system in dist\. Nothing needs to be installed where it runs.
param([string[]]$Runtimes = @('win-x64', 'linux-x64'))
foreach ($r in $Runtimes) {
    dotnet publish "$PSScriptRoot/src/App/App.csproj" -c Release -r $r --self-contained -o "$PSScriptRoot/dist/$r" -v q
    if ($LASTEXITCODE) { exit $LASTEXITCODE }
}
