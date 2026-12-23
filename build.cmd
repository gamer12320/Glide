@echo off
rem Windows: bouwt Glide en start het. Nodig: .NET 10 SDK (https://dotnet.microsoft.com/download)
cd /d "%~dp0"
where dotnet >nul 2>nul || (echo Installeer eerst de .NET 10 SDK. & pause & exit /b 1)
dotnet publish src\Glide -c Release -o build\app || (pause & exit /b 1)
start "" build\app\Glide.exe
