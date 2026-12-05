$ErrorActionPreference="Stop"
Push-Location $PSScriptRoot
try {
    dotnet publish PhotoImport -c Release -r win-x64 --self-contained true -p:RuntimeFrameworkVersion=10.0.14 -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=None -o dist
    if($LASTEXITCODE -ne 0){throw "Publish failed"}
    Copy-Item "$HOME/.nuget/packages/mediadevices/2.0.0/content/LICENSE" dist/MediaDevices-LICENSE.txt
    Copy-Item README.md dist/README.md
    Compress-Archive -Path dist/PhotoImport.exe,dist/MediaDevices-LICENSE.txt,dist/README.md -DestinationPath dist/PhotoImport-win-x64.zip -Force
} finally {Pop-Location}
