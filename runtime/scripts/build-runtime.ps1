param(
    [string]$BuildDir = "$PSScriptRoot\..\build",
    [string]$Config = "Release"
)

$ErrorActionPreference = "Stop"
cmake -S "$PSScriptRoot\.." -B $BuildDir -DCMAKE_BUILD_TYPE=$Config
cmake --build $BuildDir --config $Config --target snapfind-plugin-host
