@echo off
setlocal EnableExtensions EnableDelayedExpansion
chcp 65001 >nul
title ANDIEZ RAM Care - Advanced Edition
color 0B
:: Windows 10 / 8 GB RAM. Run as Administrator.
:: PROTECTED: Print Spooler (Spooler) is NEVER modified.
:: Windows Update, Defender, audio, networking and pagefile are preserved.
net session >nul 2>&1
if not "%errorlevel%"=="0" (
 echo [!] Hay chay bang quyen Administrator.
 pause
 exit /b 1
)
set "ROOT=%ProgramData%\ANDIEZ\RAMCare"
set "STAMP=%date:~-4%%date:~3,2%%date:~0,2%_%time:~0,2%%time:~3,2%%time:~6,2%"
set "STAMP=%STAMP: =0%"
if not exist "%ROOT%" md "%ROOT%" >nul 2>&1

:MENU
cls
echo ==========================================================
echo          ANDIEZ RAM CARE - ADVANCED EDITION
echo                 WINDOWS 10 / 8 GB RAM
echo ==========================================================
echo [1] Phan tich RAM va tien trinh
echo [2] Toi uu Services (co sao luu va xac nhan)
echo [3] Toi uu Background Apps (Registry - tai khoan hien tai)
echo [4] Mo quan ly Startup Apps
echo [5] Don tep TEMP tai khoan hien tai
echo [6] Mo cong cu hieu ung giao dien
echo [7] Mo thu muc backup / Restore
echo [8] Thoat
choice /c 12345678 /n /m "Chon chuc nang: "
if errorlevel 8 goto END
if errorlevel 7 goto BACKUPS
if errorlevel 6 goto VISUAL
if errorlevel 5 goto CLEAN
if errorlevel 4 goto STARTUP
if errorlevel 3 goto BACKGROUND
if errorlevel 2 goto SERVICES
if errorlevel 1 goto MONITOR

:MONITOR
cls
echo === THONG TIN RAM ===
powershell -NoProfile -Command "Get-CimInstance Win32_OperatingSystem | Select-Object @{N='RAM tong GB';E={[math]::Round($_.TotalVisibleMemorySize/1MB,2)}},@{N='RAM trong GB';E={[math]::Round($_.FreePhysicalMemory/1MB,2)}} | Format-List"
echo === 15 TIEN TRINH DUNG NHIEU RAM ===
powershell -NoProfile -Command "Get-Process | Sort-Object WorkingSet64 -Descending | Select-Object -First 15 ProcessName,Id,@{N='RAM MB';E={[math]::Round($_.WorkingSet64/1MB,1)}} | Format-Table -AutoSize"
pause
goto MENU

:SERVICES
cls
echo SysMain              : Disabled
echo Windows Search      : Manual
echo Fax                 : Disabled
echo RemoteRegistry      : Disabled
echo RetailDemo          : Disabled
echo MapsBroker          : Manual
echo WMPNetworkSvc       : Manual
echo Xbox services       : Khong tu dong tat
echo.
echo BAO VE - KHONG CHINH SUA:
echo Spooler / Print Spooler, Windows Update, Defender,
echo Windows Audio, DHCP, DNS, RPC va Pagefile.
choice /c YN /n /m "Tao backup va ap dung danh sach tren? (Y/N): "
if errorlevel 2 goto MENU
set "BACKUP=%ROOT%\Backup_%STAMP%"
if not exist "%BACKUP%" md "%BACKUP%"
echo Dang sao luu Registry service keys...
powershell -NoProfile -ExecutionPolicy Bypass -Command "$names=@('SysMain','WSearch','Fax','RemoteRegistry','RetailDemo','MapsBroker','WMPNetworkSvc'); $out='%BACKUP%'; $rows=@(); foreach($n in $names){$s=Get-CimInstance Win32_Service -Filter ""Name='$n'"" -ErrorAction SilentlyContinue; if($s){$k='HKLM\SYSTEM\CurrentControlSet\Services\'+$n; reg.exe export $k (Join-Path $out ($n+'.reg')) /y | Out-Null; $rows += [pscustomobject]@{Name=$n;StartMode=$s.StartMode;State=$s.State}}}; $rows | Export-Csv (Join-Path $out 'services_before.csv') -NoTypeInformation -Encoding UTF8"
if errorlevel 1 (
 echo [!] Backup co loi. Dung lai, khong thay doi dich vu.
 pause
 goto MENU
)
echo Dang ap dung cau hinh...
call :SET_SERVICE SysMain disabled
call :SET_SERVICE WSearch demand
call :SET_SERVICE Fax disabled
call :SET_SERVICE RemoteRegistry disabled
call :SET_SERVICE RetailDemo disabled
call :SET_SERVICE MapsBroker demand
call :SET_SERVICE WMPNetworkSvc demand
(
 echo @echo off
 echo title ANDIEZ - Restore Services
 echo for %%%%F in ^("%%~dp0*.reg"^) do reg import "%%%%~fF"
 echo echo Da import cau hinh Registry Startup Type. Co the can reboot.
 echo pause
) > "%BACKUP%\RESTORE_SERVICES.bat"
echo.
echo Hoan tat. Backup: %BACKUP%
echo Chay RESTORE_SERVICES.bat trong thu muc backup de khoi phuc Startup Type.
pause
goto MENU

:SET_SERVICE
sc query "%~1" >nul 2>&1
if errorlevel 1 (
 echo - Bo qua %~1 (khong ton tai)
 exit /b 0
)
sc config "%~1" start= %~2
if errorlevel 1 (echo - Khong doi duoc %~1) else (echo - Da dat %~1: %~2)
exit /b 0

:BACKGROUND
cls
echo Thay doi Background Apps chi ap dung tai khoan hien tai.
choice /c YN /n /m "Sao luu Registry va tat Background Apps? (Y/N): "
if errorlevel 2 goto MENU
set "REGBAK=%ROOT%\BackgroundApps_%STAMP%.reg"
reg export "HKCU\Software\Microsoft\Windows\CurrentVersion\BackgroundAccessApplications" "%REGBAK%" /y >nul 2>&1
reg add "HKCU\Software\Microsoft\Windows\CurrentVersion\BackgroundAccessApplications" /v GlobalUserDisabled /t REG_DWORD /d 1 /f
echo Backup Registry: %REGBAK%
pause
goto MENU

:STARTUP
start ms-settings:startupapps
echo Chi tat ung dung ban biet ro va khong can khoi dong cung Windows.
pause
goto MENU

:CLEAN
cls
choice /c YN /n /m "Don tep tam tai khoan hien tai? (Y/N): "
if errorlevel 2 goto MENU
powershell -NoProfile -ExecutionPolicy Bypass -Command "$p=$env:TEMP; if(Test-Path -LiteralPath $p){Get-ChildItem -LiteralPath $p -Force -ErrorAction SilentlyContinue | Remove-Item -Recurse -Force -ErrorAction SilentlyContinue}"
echo Tep dang su dung se duoc bo qua.
pause
goto MENU

:VISUAL
start SystemPropertiesPerformance.exe
pause
goto MENU

:BACKUPS
start "" "%ROOT%"
echo Backup nam trong %ROOT%
pause
goto MENU

:END
echo ANDIEZ RAM Care da dong.
endlocal
exit /b 0
