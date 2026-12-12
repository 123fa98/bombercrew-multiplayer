@echo off
setlocal
cd /d "%~dp0"

echo.
echo ===============================================
echo   Bomber Crew 联机 Mod - 编译并自动安装
echo ===============================================
echo.

%SystemRoot%\System32\tasklist.exe /FI "IMAGENAME eq BomberCrew.exe" 2>nul | %SystemRoot%\System32\findstr.exe /C:"BomberCrew.exe" >nul
if not errorlevel 1 (
    echo [提示] 检测到 BomberCrew 正在运行，插件可能装不进去，建议先关掉游戏再编译。
    echo.
)

dotnet build "BomberCrewDualMouse\BomberCrewDualMouse.csproj" -c Release -v m
if errorlevel 1 goto fail

if /i "%~1"=="pack" (
    echo.
    echo --- 重新打包发布 zip ---
    python "tools\pack.py"
)

echo.
echo [OK] 插件已装进游戏目录，直接开游戏即可。
echo.
pause
exit /b 0

:fail
echo.
echo [X] 编译失败，没有装进游戏。
echo     如果提示文件被占用，先关掉 BomberCrew 再试一次。
echo.
pause
exit /b 1
