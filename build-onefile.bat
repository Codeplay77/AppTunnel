@echo off
setlocal

cd /d "%~dp0"

dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeAllContentForSelfExtract=true
if errorlevel 1 (
    echo.
    echo Build falhou.
    pause
    exit /b 1
)

echo.
echo Build concluido: %~dp0AppTunnel\bin\x64\Release\net8.0-windows\win-x64\publish\AppTunnel.exe
echo A pasta config\ (perfis, proxies e log) fica ao lado desse .exe.
pause
