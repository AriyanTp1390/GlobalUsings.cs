@echo off
REM Build a self-contained single-file CPUCleaner.exe  (needs .NET 8 SDK + internet for NuGet restore once)
dotnet publish CpuCleaner.csproj -c Release -r win-x64 --self-contained true ^
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true ^
  -o publish
if errorlevel 1 ( echo BUILD FAILED & exit /b 1 )
echo.
echo Done: publish\CPUCleaner.exe
