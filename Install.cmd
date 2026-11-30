@echo off
rem Builds WallpaperPlaylistShuffler.exe from this folder and adds a Start menu shortcut (current user, no admin).
rem Run it again after editing the .cs files.

set "SOURCE=%~dp0WallpaperPlaylistShuffler.cs"
set "UI=%~dp0FluentUI\FluentUI.cs"
set "EXE=%~dp0WallpaperPlaylistShuffler.exe"
for %%F in ("%SOURCE%" "%UI%") do if not exist %%F (
    echo %%~F not found. If it is FluentUI\FluentUI.cs, run: git submodule update --init
    pause
    exit /b 1
)

rem C# compiler that ships with Windows (.NET Framework 4)
set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" set "CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe"
if not exist "%CSC%" (
    echo The .NET Framework 4 C# compiler was not found.
    pause
    exit /b 1
)

"%CSC%" /nologo /target:winexe /optimize+ /out:"%EXE%" /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Web.Extensions.dll /r:System.Management.dll "%SOURCE%" "%UI%"
if errorlevel 1 (
    echo.
    echo Build failed. If the window is open, close it and try again.
    pause
    exit /b 1
)

powershell -NoProfile -Command "$s=(New-Object -ComObject WScript.Shell).CreateShortcut(\"$env:APPDATA\Microsoft\Windows\Start Menu\Programs\Wallpaper Playlist Shuffler.lnk\"); $s.TargetPath='%EXE%'; $s.WorkingDirectory='%~dp0'; $s.Save()"

echo Built: %EXE%
echo Start menu shortcut: Wallpaper Playlist Shuffler
pause
