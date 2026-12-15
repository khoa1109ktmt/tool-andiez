@echo off
setlocal EnableExtensions
chcp 65001 >nul
title ANDIEZ ALL-IN-ONE - Windows 11 Toolkit
color 0B

:: ============================================================
:: ANDIEZ ALL-IN-ONE - Windows 10/11
:: Registry backup, safe Windows settings, cache cleanup,
:: service inspection, CPU/RAM diagnostics, network diagnostics.
:: Game Mode tweaks intentionally excluded.
:: Essential services are never bulk-disabled.
:: ============================================================

set "ROOT=%~dp0"
set "LOGDIR=%ROOT%ANDIEZ_Logs"
if not exist "%LOGDIR%" md "%LOGDIR%" >nul 2>&1

:: Elevate once, preserving the script path.
fltmc >nul 2>&1
if errorlevel 1 (
    echo Requesting Administrator permission...
    powershell -NoProfile -ExecutionPolicy Bypass -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
    exit /b
)

for /f %%V in ('powershell -NoProfile -Command "(Get-Date).ToString('yyyyMMdd_HHmmss')"') do set "STAMP=%%V"
set "LOG=%LOGDIR%\ANDIEZ_%STAMP%.log"

:MENU
cls
echo ============================================================
echo             ANDIEZ ALL-IN-ONE TOOLKIT
echo                 Windows 10 / 11
echo ============================================================
echo  [1] Safe Windows settings (Hibernate / Fast Startup)
echo  [2] HAGS: enable preference
echo  [3] HAGS: reset to Windows / driver default
echo  [4] Clean caches (TEMP / NVIDIA / DirectX / Discord / browsers)
echo  [5] Network diagnostics (Steam Store ping + HTTPS)
echo  [6] Set Google DNS (IPv4 + IPv6) / Restore automatic DNS
echo  [7] CPU / RAM / top processes report
echo  [8] Inspect Windows / NVIDIA / Xbox services (read-only)
echo  [9] Windows system repair (DISM + SFC)
echo  [0] Exit
echo ============================================================
echo Game Mode tweaks are intentionally NOT included.
echo Logs: "%LOGDIR%"
echo ============================================================
choice /c 1234567890 /n /m "Select [1-9,0]: "
if errorlevel 10 goto END
if errorlevel 9 goto REPAIR
if errorlevel 8 goto SERVICES
if errorlevel 7 goto PERF
if errorlevel 6 goto DNS_MENU
if errorlevel 5 goto NETWORK
if errorlevel 4 goto CACHE
if errorlevel 3 goto HAGS_RESET
if errorlevel 2 goto HAGS_ON
if errorlevel 1 goto SAFE_SETTINGS
goto MENU

:SAFE_SETTINGS
call :BACKUP
echo.
echo This enables hibernation and requests Fast Startup.
echo Fast Startup is not the same as a full shutdown/restart.
choice /c YN /n /m "Continue? [Y/N]: "
if errorlevel 2 goto MENU
powercfg /hibernate on
if errorlevel 1 (
    echo Could not enable hibernation. Check policy/device support.
) else (
    reg add "HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Power" /v HiberbootEnabled /t REG_DWORD /d 1 /f
    echo Hibernate enabled; Fast Startup preference set.
)
echo [%DATE% %TIME%] Hibernate/Fast Startup operation attempted>>"%LOG%"
echo Restart Windows to apply relevant changes.
pause
goto MENU

:HAGS_ON
call :BACKUP
echo.
echo HAGS is driver- and GPU-dependent; it does not guarantee higher FPS.
choice /c YN /n /m "Set HAGS preference to ON? [Y/N]: "
if errorlevel 2 goto MENU
reg add "HKLM\SYSTEM\CurrentControlSet\Control\GraphicsDrivers" /v HwSchMode /t REG_DWORD /d 2 /f
echo HAGS preference set. Restart and verify Windows Graphics settings.
echo [%DATE% %TIME%] HAGS preference set to 2>>"%LOG%"
pause
goto MENU

:HAGS_RESET
call :BACKUP
echo.
choice /c YN /n /m "Remove HAGS override and return to default? [Y/N]: "
if errorlevel 2 goto MENU
reg delete "HKLM\SYSTEM\CurrentControlSet\Control\GraphicsDrivers" /v HwSchMode /f
echo If the value did not exist, Windows was already using its default.
echo Restart Windows.
echo [%DATE% %TIME%] HAGS override reset attempted>>"%LOG%"
pause
goto MENU

:CACHE
cls
echo ============================================================
echo CACHE CLEANUP
echo ============================================================
echo Close Discord, Chrome, Edge and games before continuing.
echo Shader caches are rebuilt automatically; first game launch may stutter.
echo This does not intentionally remove cookies, passwords, browser history,
echo Discord login data, game saves or personal documents.
echo.
choice /c YN /n /m "Proceed? [Y/N]: "
if errorlevel 2 goto MENU
call :CLEAR_FOLDER "%TEMP%"
call :CLEAR_FOLDER "%WINDIR%\Temp"
call :CLEAR_FOLDER "%LOCALAPPDATA%\D3DSCache"
call :CLEAR_FOLDER "%LOCALAPPDATA%\NVIDIA\DXCache"
call :CLEAR_FOLDER "%LOCALAPPDATA%\NVIDIA\GLCache"
call :CLEAR_FOLDER "%LOCALAPPDATA%\NVIDIA Corporation\NV_Cache"
call :CLEAR_FOLDER "%APPDATA%\discord\Cache"
call :CLEAR_FOLDER "%APPDATA%\discord\Code Cache"
call :CLEAR_FOLDER "%APPDATA%\discord\GPUCache"
call :CLEAR_FOLDER "%APPDATA%\discordptb\Cache"
call :CLEAR_FOLDER "%APPDATA%\discordptb\Code Cache"
call :CLEAR_FOLDER "%APPDATA%\discordptb\GPUCache"
call :CLEAR_FOLDER "%APPDATA%\discordcanary\Cache"
call :CLEAR_FOLDER "%APPDATA%\discordcanary\Code Cache"
call :CLEAR_FOLDER "%APPDATA%\discordcanary\GPUCache"
for /d %%P in ("%LOCALAPPDATA%\Google\Chrome\User Data\*") do (
    call :CLEAR_FOLDER "%%~fP\Cache"
    call :CLEAR_FOLDER "%%~fP\Code Cache"
    call :CLEAR_FOLDER "%%~fP\GPUCache"
)
for /d %%P in ("%LOCALAPPDATA%\Microsoft\Edge\User Data\*") do (
    call :CLEAR_FOLDER "%%~fP\Cache"
    call :CLEAR_FOLDER "%%~fP\Code Cache"
    call :CLEAR_FOLDER "%%~fP\GPUCache"
)
echo Cache cleanup completed. Files in use may be skipped.
echo [%DATE% %TIME%] Cache cleanup completed>>"%LOG%"
pause
goto MENU

:NETWORK
cls
echo ============================================================
echo NETWORK DIAGNOSTICS - STEAM STORE
echo Target: store.steampowered.com
echo ============================================================
echo This runs DNS lookup, gateway ping, Steam ping and HTTPS test.
echo Ping can fail if ICMP is filtered; HTTPS test is also performed.
echo Results will be saved to:
echo "%LOGDIR%\Network_%STAMP%.txt"
echo.
choice /c YN /n /m "Start network tests? [Y/N]: "
if errorlevel 2 goto MENU

set "NETLOG=%LOGDIR%\Network_%STAMP%.txt"
(
 echo ANDIEZ NETWORK DIAGNOSTICS
 echo Date: %DATE% %TIME%
 echo Target: store.steampowered.com
 echo ============================================================
 echo.
 echo [1] Network adapter and IP configuration
 ipconfig /all
 echo.
 echo [2] Default gateway
 powershell -NoProfile -Command "$g=Get-NetRoute -DestinationPrefix '0.0.0.0/0' -ErrorAction SilentlyContinue ^| Sort-Object RouteMetric ^| Select-Object -First 1; if($g){'Gateway: '+$g.NextHop; 'Interface: '+$g.InterfaceAlias}else{'No IPv4 default gateway found'}"
 echo.
 echo [3] Gateway ping
 powershell -NoProfile -Command "$g=Get-NetRoute -DestinationPrefix '0.0.0.0/0' -ErrorAction SilentlyContinue ^| Sort-Object RouteMetric ^| Select-Object -First 1; if($g){ping.exe -n 4 $g.NextHop}else{'Skipped: no gateway'}"
 echo.
 echo [4] DNS lookup - store.steampowered.com
 nslookup store.steampowered.com
 echo.
 echo [5] Ping Steam Store - 10 packets
 ping.exe -n 10 store.steampowered.com
 echo.
 echo [6] HTTPS connectivity - TCP 443
 powershell -NoProfile -Command "Test-NetConnection store.steampowered.com -Port 443 -InformationLevel Detailed"
 echo.
 echo [7] HTTPS response headers
 curl.exe -I -L --connect-timeout 10 --max-time 20 https://store.steampowered.com/
 echo.
 echo ============================================================
 echo Diagnostic complete. Ping failure alone does not prove Steam is offline.
) > "%NETLOG%" 2>&1

type "%NETLOG%"
echo.
echo Report saved: "%NETLOG%"
echo [%DATE% %TIME%] Network diagnostics completed>>"%LOG%"
pause
goto MENU


:DNS_MENU
cls
echo ============================================================
echo GOOGLE PUBLIC DNS - IPv4 + IPv6
echo ============================================================
echo IPv4: 8.8.8.8 / 8.8.4.4
echo IPv6: 2001:4860:4860::8888 / 2001:4860:4860::8844
echo.
echo [1] Apply Google DNS to a selected network adapter
echo [2] Restore DNS to automatic (DHCP-provided DNS)
echo [3] Show current DNS configuration
echo [0] Back
choice /c 1230 /n /m "Select: "
if errorlevel 4 goto MENU
if errorlevel 3 goto DNS_SHOW
if errorlevel 2 goto DNS_AUTO
if errorlevel 1 goto DNS_SET
goto DNS_MENU

:DNS_SET
cls
echo Available network adapters:
powershell -NoProfile -Command "Get-NetAdapter -ErrorAction SilentlyContinue | Sort-Object ifIndex | Format-Table ifIndex,Name,InterfaceDescription,Status,LinkSpeed -AutoSize"
echo.
set "DNSIDX="
set /p "DNSIDX=Enter adapter ifIndex shown above (example 12): "
if not defined DNSIDX goto DNS_MENU
echo.
echo The following DNS servers will be assigned to adapter index %DNSIDX%:
echo IPv4: 8.8.8.8, 8.8.4.4
echo IPv6: 2001:4860:4860::8888, 2001:4860:4860::8844
echo.
choice /c YN /n /m "Apply these DNS addresses? [Y/N]: "
if errorlevel 2 goto DNS_MENU
set "DNSLOG=%LOGDIR%\DNS_%STAMP%.txt"
(
 echo ANDIEZ DNS change log
 echo Date: %DATE% %TIME%
 echo Adapter ifIndex: %DNSIDX%
 echo Previous DNS settings:
 powershell -NoProfile -Command "Get-DnsClientServerAddress -InterfaceIndex %DNSIDX% -ErrorAction SilentlyContinue | Format-Table AddressFamily,ServerAddresses -Wrap"
 echo.
 echo Applying Google Public DNS...
 powershell -NoProfile -ExecutionPolicy Bypass -Command "$idx=%DNSIDX%; $a=Get-NetAdapter -InterfaceIndex $idx -ErrorAction Stop; if($a.Status -ne 'Up'){Write-Warning ('Adapter status is '+$a.Status+'. Applying anyway.')} ; Set-DnsClientServerAddress -InterfaceIndex $idx -ServerAddresses @('8.8.8.8','8.8.4.4','2001:4860:4860::8888','2001:4860:4860::8844') -ErrorAction Stop; Clear-DnsClientCache; 'DNS updated for '+$a.Name"
 echo.
 echo Current DNS settings:
 powershell -NoProfile -Command "Get-DnsClientServerAddress -InterfaceIndex %DNSIDX% -ErrorAction SilentlyContinue | Format-Table AddressFamily,ServerAddresses -Wrap"
) > "%DNSLOG%" 2>&1
type "%DNSLOG%"
echo.
echo DNS change log saved to "%DNSLOG%"
echo If Steam still disconnects, DNS may not be the cause; DNS changes do not bypass every ISP block.
pause
goto DNS_MENU

:DNS_AUTO
cls
echo This resets DNS server addresses for the selected adapter to automatic.
echo For a static-IP network, confirm with your network administrator before doing this.
echo.
powershell -NoProfile -Command "Get-NetAdapter -ErrorAction SilentlyContinue | Sort-Object ifIndex | Format-Table ifIndex,Name,Status -AutoSize"
echo.
set "DNSIDX="
set /p "DNSIDX=Enter adapter ifIndex: "
if not defined DNSIDX goto DNS_MENU
choice /c YN /n /m "Restore automatic DNS for adapter %DNSIDX%? [Y/N]: "
if errorlevel 2 goto DNS_MENU
powershell -NoProfile -ExecutionPolicy Bypass -Command "$idx=%DNSIDX%; Set-DnsClientServerAddress -InterfaceIndex $idx -ResetServerAddresses -ErrorAction Stop; Clear-DnsClientCache; 'Automatic DNS restored.'"
if errorlevel 1 echo Could not reset DNS. Check the adapter index and permissions.
pause
goto DNS_MENU

:DNS_SHOW
cls
echo Current DNS configuration:
powershell -NoProfile -Command "Get-DnsClientServerAddress -ErrorAction SilentlyContinue | Where-Object {$_.ServerAddresses.Count -gt 0} | Format-Table InterfaceAlias,AddressFamily,ServerAddresses -Wrap -AutoSize"
pause
goto DNS_MENU

:PERF
cls
echo ============================================================
echo CPU / RAM DIAGNOSTICS
echo ============================================================
set "PERFLOG=%LOGDIR%\Performance_%STAMP%.txt"
powershell -NoProfile -ExecutionPolicy Bypass -Command ^
 "$ErrorActionPreference='SilentlyContinue';" ^
 "'ANDIEZ CPU / RAM REPORT'; Get-Date; ''; " ^
 "'[System]'; Get-CimInstance Win32_OperatingSystem | Select-Object Caption,Version,TotalVisibleMemorySize,FreePhysicalMemory | Format-List; " ^
 "'[CPU]'; Get-CimInstance Win32_Processor | Select-Object Name,NumberOfCores,NumberOfLogicalProcessors,LoadPercentage | Format-List; " ^
 "'[Top processes by working set]'; Get-Process | Sort-Object WorkingSet64 -Descending | Select-Object -First 20 ProcessName,Id,@{N='RAM_MB';E={[math]::Round($_.WorkingSet64/1MB,1)}},CPU | Format-Table -AutoSize" > "%PERFLOG%"
type "%PERFLOG%"
echo Report saved: "%PERFLOG%"
pause
goto MENU

:SERVICES
cls
echo ============================================================
echo IMPORTANT WINDOWS SERVICES - READ ONLY
echo ============================================================
echo No services are stopped, disabled, or reconfigured here.
echo.
for %%S in (SysMain WSearch BITS wuauserv DoSvc WinDefend mpssvc Audiosrv Dhcp Dnscache NlaSvc NvContainerLocalSystem NVDisplay.ContainerLocalSystem GamingServices GamingServicesNet XboxGipSvc XblAuthManager XblGameSave XboxNetApiSvc) do (
    echo [%%S]
    sc query "%%S" 2>nul | findstr /i "SERVICE_NAME STATE"
    if errorlevel 1 echo   Not installed or status unavailable.
    echo.
)
echo.
echo Avoid bulk-disabling services. Their role depends on installed features,
echo drivers, security configuration and games.
pause
goto MENU

:REPAIR
cls
echo ============================================================
echo WINDOWS IMAGE + SYSTEM FILE CHECK
echo ============================================================
echo DISM and SFC can take a while. Keep the PC powered on.
choice /c YN /n /m "Run DISM RestoreHealth and SFC Scannow? [Y/N]: "
if errorlevel 2 goto MENU
dism /online /cleanup-image /restorehealth
sfc /scannow
echo [%DATE% %TIME%] DISM/SFC repair commands completed>>"%LOG%"
pause
goto MENU

:BACKUP_ONLY
call :BACKUP
echo Backup completed.
pause
goto MENU

:BACKUP
for /f %%T in ('powershell -NoProfile -Command "Get-Date -Format yyyyMMdd_HHmmss"') do set "BSTAMP=%%T"
set "BACKUP=%ROOT%ANDIEZ_Backup_%BSTAMP%"
md "%BACKUP%" >nul 2>&1
if not exist "%BACKUP%" (
    echo WARNING: Could not create backup folder. Registry changes may proceed without export.
    exit /b
)
reg export "HKLM\SYSTEM\CurrentControlSet\Control\GraphicsDrivers" "%BACKUP%\GraphicsDrivers.reg" /y >nul 2>&1
reg export "HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Power" "%BACKUP%\SessionManagerPower.reg" /y >nul 2>&1
reg export "HKLM\SYSTEM\CurrentControlSet\Control\Power" "%BACKUP%\ControlPower.reg" /y >nul 2>&1
powercfg /getactivescheme > "%BACKUP%\ActivePowerPlan.txt" 2>&1
(
 echo ANDIEZ backup created: %DATE% %TIME%
 echo Contains registry snapshots for selected branches and active power plan.
 echo Importing an entire .reg file can overwrite later changes in that branch.
 echo A restore point is attempted only if System Protection is enabled.
) > "%BACKUP%\README.txt"
powershell -NoProfile -ExecutionPolicy Bypass -Command "Checkpoint-Computer -Description 'Before ANDIEZ Toolkit' -RestorePointType 'MODIFY_SETTINGS' -ErrorAction SilentlyContinue" >nul 2>&1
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
echo ANDIEZ ALL-IN-ONE closed.
endlocal
exit /b