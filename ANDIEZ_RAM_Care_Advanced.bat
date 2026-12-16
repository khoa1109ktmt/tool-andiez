@echo off
setlocal EnableExtensions EnableDelayedExpansion
chcp 65001 >nul
title ANDIEZ RAM Care - Advanced Edition
color 0B
:: Windows 10 / 8 GB RAM. Run as Administrator.
:: AUTO: Apply the selected service startup settings at every launch.
:: PROTECTED: Print Spooler (Spooler) is NEVER queried for changes,
:: stopped, disabled, or modified in the Registry.
:: Windows Update, Defender, audio, networking and pagefile are preserved.

net session >nul 2>&1
if not "%errorlevel%"=="0" (
 echo [!] Hay chay bang quyen Administrator.
 pause
 exit /b 1
)

set "ROOT=%ProgramData%\ANDIEZ\RAMCare"
set "BACKUP=%ROOT%\Services_Baseline"
set "STAMP="
for /f %%I in ('powershell -NoProfile -Command "Get-Date -Format yyyyMMdd_HHmmss"') do set "STAMP=%%I"
if not defined STAMP set "STAMP=Backup"
if not exist "%ROOT%" md "%ROOT%" >nul 2>&1

:: Automatically back up the original service Registry keys once, then apply.
call :AUTO_SERVICES
echo.
echo Nhan phim bat ky de tiep tuc vao menu ANDIEZ RAM Care...
pause >nul

:MENU
cls
echo ==========================================================
echo          ANDIEZ RAM CARE - ADVANCED EDITION
echo                 WINDOWS 10 / 8 GB RAM
echo ==========================================================
echo [1] Phan tich RAM va tien trinh
echo [2] Ap dung lai cau hinh Services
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

:AUTO_SERVICES
cls
echo ==========================================================
echo       ANDIEZ RAM CARE - AUTO SERVICES CONFIGURATION
echo ==========================================================
if not exist "%BACKUP%\baseline.done" (
 echo [*] Chua co backup goc. Dang sao luu truoc khi thay doi...
 md "%BACKUP%" >nul 2>&1
 set "BACKUP_ERROR=0"
 call :BACKUP_SERVICE SysMain
 call :BACKUP_SERVICE WSearch
 call :BACKUP_SERVICE Fax
 call :BACKUP_SERVICE RemoteRegistry
 call :BACKUP_SERVICE RetailDemo
 call :BACKUP_SERVICE MapsBroker
 call :BACKUP_SERVICE WMPNetworkSvc
 if "!BACKUP_ERROR!"=="1" (
  echo [!] Backup co loi. Khong ap dung thay doi Services.
  echo     Kiem tra quyen truy cap va thu chay lai bang Administrator.
  exit /b 1
 )
 >"%BACKUP%\baseline.done" echo Original service settings backed up.
 call :CREATE_RESTORE
 echo [OK] Da tao backup goc tai: %BACKUP%
) else (
 echo [OK] Da co backup goc. Khong ghi de backup cu.
)
echo.
echo [*] Dang ap dung Startup Type...
call :SET_SERVICE SysMain disabled stop
call :SET_SERVICE WSearch demand keep
call :SET_SERVICE Fax disabled stop
call :SET_SERVICE RemoteRegistry disabled stop
call :SET_SERVICE RetailDemo disabled stop
call :SET_SERVICE MapsBroker demand keep
call :SET_SERVICE WMPNetworkSvc demand keep
echo.
echo [OK] Da hoan tat kiem tra va ap dung Services.
echo     Print Spooler duoc bao ve va khong bi tac dong.
exit /b 0

:BACKUP_SERVICE
reg query "HKLM\SYSTEM\CurrentControlSet\Services\%~1" >nul 2>&1
if errorlevel 1 (
 echo - Bo qua %~1 (khong ton tai)
 exit /b 0
)
reg export "HKLM\SYSTEM\CurrentControlSet\Services\%~1" "%BACKUP%\%~1.reg" /y >nul 2>&1
if errorlevel 1 (
 echo [!] Khong sao luu duoc %~1
 set "BACKUP_ERROR=1"
) else (
 echo - Da sao luu %~1
)
exit /b 0

:CREATE_RESTORE
(
 echo @echo off
 echo title ANDIEZ - Restore Original Services
 echo echo Dang khoi phuc Startup Type tu backup goc...
 echo for %%%%F in ^("%%~dp0*.reg"^) do reg import "%%%%~fF"
 echo echo.
 echo echo Da import Registry backup. Mot so dich vu co the can khoi dong lai Windows.
 echo pause
) > "%BACKUP%\RESTORE_SERVICES.bat"
exit /b 0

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
echo Cau hinh Services se duoc ap dung tu dong moi khi mo BAT.
echo Chuc nang nay cho phep ap dung lai ngay bay gio.
echo.
choice /c YN /n /m "Ap dung lai cau hinh Services? (Y/N): "
if errorlevel 2 goto MENU
call :AUTO_SERVICES
pause
goto MENU

:SET_SERVICE
sc query "%~1" >nul 2>&1
if errorlevel 1 (
 echo - Bo qua %~1 (khong ton tai)
 exit /b 0
)
sc config "%~1" start= %~2 >nul 2>&1
if errorlevel 1 (
 echo [!] Loi khi dat %~1 thanh %~2
 exit /b 0
)
echo - %~1: %~2
if /i "%~2"=="disabled" if /i "%~3"=="stop" (
 sc stop "%~1" >nul 2>&1
 echo   Da gui lenh dung neu dich vu dang chay.
)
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
if exist "%ROOT%" start "" "%ROOT%"
echo Backup Services goc: %BACKUP%
pause
goto MENU

:END
echo ANDIEZ RAM Care da dong.
endlocal
exit /b 0
