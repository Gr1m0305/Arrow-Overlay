@echo off
rem Builds and runs the view tracker's self-check (tests\TrackerTest.cs).
setlocal
cd /d "%~dp0"

set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" set "CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe"
if not exist "%CSC%" (
    echo Could not find the .NET Framework 4 C# compiler ^(csc.exe^).
    exit /b 1
)

if not exist bin mkdir bin
"%CSC%" /nologo /target:exe /optimize+ /out:bin\TrackerTest.exe /r:System.Drawing.dll ^
    tests\TrackerTest.cs src\ViewTracker.cs src\NativeMethods.cs
if errorlevel 1 exit /b 1
bin\TrackerTest.exe
