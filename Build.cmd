@echo off
setlocal
cd /d "%~dp0"
set "winmeta=%SystemRoot%\System32\WinMetadata"
if exist "%SystemRoot%\Sysnative\WinMetadata" set "winmeta=%SystemRoot%\Sysnative\WinMetadata"
set "runtimeFacade=%SystemRoot%\Microsoft.NET\Framework64\v4.0.30319\Facades\System.Runtime.dll"
if not exist "%runtimeFacade%" for /r "%SystemRoot%\Microsoft.NET\assembly\GAC_MSIL\System.Runtime" %%F in (System.Runtime.dll) do if exist "%%F" set "runtimeFacade=%%F"
set "csc=%SystemRoot%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
"%csc%" /nologo /optimize+ /target:winexe /win32icon:PRAlert.ico /out:"PR Alert.exe" /reference:System.Windows.Forms.dll /reference:System.Drawing.dll /reference:System.Web.Extensions.dll /reference:System.Xml.dll /reference:"%runtimeFacade%" /reference:"%winmeta%\Windows.UI.winmd" /reference:"%winmeta%\Windows.Data.winmd" /reference:"%winmeta%\Windows.Foundation.winmd" PRAlert.cs Feedback.cs PullAlerts.cs Toasts.cs
if errorlevel 1 exit /b %errorlevel%
if /i not "%~1"=="test" exit /b 0
if not exist bin mkdir bin
copy /y "PR Alert.exe" bin\ >nul
if errorlevel 1 exit /b %errorlevel%
"%csc%" /nologo /target:exe /out:bin\PRAlert.Tests.exe /reference:"bin\PR Alert.exe" /reference:System.Windows.Forms.dll /reference:System.Xml.dll Tests.cs
if errorlevel 1 exit /b %errorlevel%
bin\PRAlert.Tests.exe
exit /b %errorlevel%
