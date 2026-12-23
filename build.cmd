@echo off
rem Rebuild FolderDupFinder.exe with the C# compiler that ships with Windows (.NET Framework 4.x).
rem Nothing needs to be installed.
setlocal
cd /d "%~dp0"
set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" set "CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe"
"%CSC%" /nologo /target:winexe /optimize+ /codepage:65001 /out:FolderDupFinder.exe /win32icon:src\app.ico /resource:src\app.ico,app.ico /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll src\*.cs
if errorlevel 1 (
  echo Build failed. If FolderDupFinder is running, close it and try again.
  pause
  exit /b 1
)
echo Done: FolderDupFinder.exe
