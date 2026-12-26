@echo off
rem Build the tray app. Output: bin\Release\net48\ScreenAura.exe.
dotnet build -c Release "%~dp0ScreenAura.csproj"
