@echo off
setlocal EnableExtensions EnableDelayedExpansion
chcp 65001 >nul
title ANDIEZ - Windows 10 Gaming Safe Tune

:: ============================================================
:: ANDIEZ Windows 10 Gaming Safe Tune
:: Target: Windows 10 + NVIDIA GeForce (e.g. RTX 3060 Ti)
:: Does NOT disable Windows/NVIDIA/Xbox services automatically.
:: ============================================================

fltmc >nul 2>&1
if errorlevel 1 (
    echo This tool needs Administrator permission.
    echo Requesting elevation...
    powershell -NoProfile -ExecutionPolicy Bypass -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
    exit /b
)

:MENU
cls
echo ============================================================
echo       ANDIEZ - WINDOWS 10 / GAMING SAFE TUNE
echo ============================================================
echo  [1] Apply safe Windows + gaming settings
 echo [2] Enable HAGS (Hardware-accelerated GPU scheduling)
echo  [3] Clear Windows / DirectX / NVIDIA shader caches
echo  [4] Inspect important Windows / NVIDIA / Xbox services
echo  [5] Reset HAGS to Windows / driver default
echo  [6] Exit
echo.
echo  Registry backups are created beside this BAT file.
echo  Services are inspected only; no essential service is disabled.
echo ============================================================
choice /c 123456 /n /m "Select an option [1-6]: "
if errorlevel 6 goto :END
if errorlevel 5 goto :RESET_HAGS
if errorlevel 4 goto :SERVICES
if errorlevel 3 goto :CLEAR_CACHE
if errorlevel 2 goto :ENABLE_HAGS
if errorlevel 1 goto :SAFE_TUNE

goto :MENU

:SAFE_TUNE
call :BACKUP
 echo.
echo Applying Game Mode...
reg add "HKCU\Software\Microsoft\GameBar" /v AllowAutoGameMode /t REG_DWORD /d 1 /f >nul
reg add "HKCU\Software\Microsoft\GameBar" /v AutoGameModeEnabled /t REG_DWORD /d 1 /f >nul

echo Enabling hibernation support and Fast Startup...
powercfg /hibernate on >nul 2>&1
if errorlevel 1 (
    echo WARNING: Windows could not enable hibernation. Fast Startup may not be available.
) else (
    reg add "HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Power" /v HiberbootEnabled /t REG_DWORD /d 1 /f >nul
    echo Fast Startup has been set to ON. A full restart is recommended.
)

echo.
echo Safe settings have been applied.
echo No Windows, Defender, audio, network, update, or NVIDIA services were disabled.
echo HAGS is a separate option because performance can vary by driver and game.
echo.
pause
goto :MENU

:ENABLE_HAGS
call :BACKUP
for /f %%B in ('powershell -NoProfile -Command "[Environment]::OSVersion.Version.Build"') do set "OSBUILD=%%B"
if not defined OSBUILD (
    echo Could not detect Windows build. HAGS was not changed.
    pause
    goto :MENU
)
if %OSBUILD% LSS 19041 (
    echo HAGS requires a supported Windows 10 version (2004 / build 19041 or newer)
    echo and a compatible graphics driver. Your build is %OSBUILD%.
    echo HAGS was not changed.
    pause
    goto :MENU
)
echo.
echo This sets the HAGS registry preference to ON. It does not guarantee
 echo the Windows setting is supported by the installed driver.
echo If the option is unavailable in Windows Graphics settings, the driver
 echo may not support it. If a game becomes less smooth, use option [5].
echo.
choice /c YN /n /m "Enable HAGS now? [Y/N]: "
if errorlevel 2 goto :MENU
reg add "HKLM\SYSTEM\CurrentControlSet\Control\GraphicsDrivers" /v HwSchMode /t REG_DWORD /d 2 /f
if errorlevel 1 (
    echo Failed to write the HAGS registry value.
) else (
    echo HAGS preference set to ON. Restart Windows to test it.
)
echo.
pause
goto :MENU

:CLEAR_CACHE
cls
echo ============================================================
echo                CACHE CLEANUP - READ FIRST
echo ============================================================
echo This removes contents of selected temporary/cache folders:
echo   - Current user's TEMP folder
echo   - Windows TEMP folder
 echo  - DirectX shader cache (D3DSCache)
echo   - NVIDIA DXCache, GLCache and NV_Cache (when present)
echo   - Discord cache (Stable / PTB / Canary, when present)
echo   - Chrome and Edge Cache / Code Cache / GPUCache folders
echo.
echo It does NOT delete personal documents, game saves, browser cookies,
echo passwords, browser history, Discord login/session data, or settings.
echo Close games, Discord, Chrome and Edge before continuing.
echo Shader caches will be rebuilt. A game may stutter briefly on its
 echo first run while shaders are recreated.
echo.
choice /c YN /n /m "Continue with cache cleanup? [Y/N]: "
if errorlevel 2 goto :MENU

echo.
echo Cleaning user TEMP...
call :CLEAR_FOLDER "%TEMP%"
echo Cleaning Windows TEMP...
call :CLEAR_FOLDER "%WINDIR%\Temp"
echo Cleaning DirectX shader cache...
call :CLEAR_FOLDER "%LOCALAPPDATA%\D3DSCache"
echo Cleaning NVIDIA DXCache...
call :CLEAR_FOLDER "%LOCALAPPDATA%\NVIDIA\DXCache"
echo Cleaning NVIDIA GLCache...
call :CLEAR_FOLDER "%LOCALAPPDATA%\NVIDIA\GLCache"
echo Cleaning NVIDIA Corporation NV_Cache...
call :CLEAR_FOLDER "%LOCALAPPDATA%\NVIDIA Corporation\NV_Cache"
echo Cleaning Discord cache folders...
call :CLEAR_FOLDER "%APPDATA%\discord\Cache"
call :CLEAR_FOLDER "%APPDATA%\discord\Code Cache"
call :CLEAR_FOLDER "%APPDATA%\discord\GPUCache"
call :CLEAR_FOLDER "%APPDATA%\discordptb\Cache"
call :CLEAR_FOLDER "%APPDATA%\discordptb\Code Cache"
call :CLEAR_FOLDER "%APPDATA%\discordptb\GPUCache"
call :CLEAR_FOLDER "%APPDATA%\discordcanary\Cache"
call :CLEAR_FOLDER "%APPDATA%\discordcanary\Code Cache"
call :CLEAR_FOLDER "%APPDATA%\discordcanary\GPUCache"
echo Cleaning Chrome profile cache folders...
for /d %%P in ("%LOCALAPPDATA%\Google\Chrome\User Data\*") do (
    call :CLEAR_FOLDER "%%~fP\Cache"
    call :CLEAR_FOLDER "%%~fP\Code Cache"
    call :CLEAR_FOLDER "%%~fP\GPUCache"
)
echo Cleaning Microsoft Edge profile cache folders...
for /d %%P in ("%LOCALAPPDATA%\Microsoft\Edge\User Data\*") do (
    call :CLEAR_FOLDER "%%~fP\Cache"
    call :CLEAR_FOLDER "%%~fP\Code Cache"
    call :CLEAR_FOLDER "%%~fP\GPUCache"
)
echo.
echo Cache cleanup finished. Locked/in-use files may have been skipped.
pause
goto :MENU

:SERVICES
cls
echo ============================================================
echo            IMPORTANT SERVICE STATUS (READ-ONLY)
echo ============================================================
echo No service startup type or state will be changed.
echo.
for %%S in (SysMain WSearch BITS wuauserv DoSvc WinDefend Audiosrv Dhcp Dnscache NlaSvc NvContainerLocalSystem NVDisplay.ContainerLocalSystem GamingServices GamingServicesNet XboxGipSvc XblAuthManager XblGameSave XboxNetApiSvc) do (
    echo [%%S]
    sc query "%%S" 2>nul | findstr /i "SERVICE_NAME STATE"
    if errorlevel 1 echo   Not installed or status unavailable.
    echo.
)
echo.
echo General advice: do not blindly disable SysMain, Windows Search, BITS,
echo Windows Update, Defender, Audio, networking, NVIDIA Container, or
 echo Gaming Services. Their usefulness depends on your Windows setup and games.
echo.
pause
goto :MENU

:RESET_HAGS
call :BACKUP
echo.
echo This removes the HwSchMode override so Windows / the driver can use
 echo its default HAGS behavior. It does not uninstall or reset the NVIDIA driver.
echo.
choice /c YN /n /m "Reset HAGS override? [Y/N]: "
if errorlevel 2 goto :MENU
reg delete "HKLM\SYSTEM\CurrentControlSet\Control\GraphicsDrivers" /v HwSchMode /f
if errorlevel 1 (
    echo The override was not present, or could not be removed.
) else (
    echo HAGS override removed. Restart Windows.
)
echo.
pause
goto :MENU

:BACKUP
for /f %%T in ('powershell -NoProfile -Command "Get-Date -Format yyyyMMdd_HHmmss"') do set "STAMP=%%T"
set "BACKUP=%~dp0Backup_%STAMP%"
mkdir "%BACKUP%" >nul 2>&1
if not exist "%BACKUP%" (
    echo WARNING: Could not create backup folder. Continuing without registry export.
    exit /b
)
reg export "HKCU\Software\Microsoft\GameBar" "%BACKUP%\GameBar.reg" /y >nul 2>&1
reg export "HKLM\SYSTEM\CurrentControlSet\Control\GraphicsDrivers" "%BACKUP%\GraphicsDrivers.reg" /y >nul 2>&1
reg export "HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Power" "%BACKUP%\SessionManagerPower.reg" /y >nul 2>&1
reg export "HKLM\SYSTEM\CurrentControlSet\Control\Power" "%BACKUP%\ControlPower.reg" /y >nul 2>&1
powercfg /getactivescheme > "%BACKUP%\ActivePowerPlan.txt" 2>&1
(
    echo ANDIEZ Windows Gaming Safe Tune - backup
    echo Created: %DATE% %TIME%
    echo.
    echo Registry exports are snapshots of the listed registry branches.
    echo Importing a whole .reg snapshot can overwrite other changes later
    echo made inside that same branch. Use only when you intend to roll back.
    echo.
    echo A System Restore point was requested if System Protection is enabled.
) > "%BACKUP%\README_BACKUP.txt"
powershell -NoProfile -ExecutionPolicy Bypass -Command "Checkpoint-Computer -Description 'Before ANDIEZ Gaming Tune' -RestorePointType 'MODIFY_SETTINGS' -ErrorAction SilentlyContinue" >nul 2>&1
echo Backup folder: "%BACKUP%"
exit /b

:CLEAR_FOLDER
if exist "%~1\" (
    del /a /f /s /q "%~1\*" >nul 2>&1
    for /d %%D in ("%~1\*") do if exist "%%~fD" rd /s /q "%%~fD" >nul 2>&1
)
exit /b

:END
echo.
echo Finished. Restart Windows after applying registry / HAGS changes.
endlocal
exit /b