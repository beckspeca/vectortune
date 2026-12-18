@echo off
setlocal
pushd "%~dp0"
set "VT_CSC=%SystemRoot%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%VT_CSC%" goto :failed
if not exist bin mkdir bin
set "VT_FLAGS=/nologo /langversion:5 /platform:x64 /optimize+ /warnaserror+ /codepage:65001 /r:System.Runtime.Serialization.dll"
set "VT_UI=/r:System.Drawing.dll /r:System.Windows.Forms.dll"
set "VT_SHARED=src\VersionInfo.cs src\Model.cs src\Filter.cs"
set "VT_CORE=%VT_SHARED% src\RawMouse.cs src\Session.cs src\FlickAnalysis.cs src\PracticeJournal.cs src\MainWindow.cs src\MainWindow.Practice.cs src\MainWindow.Dashboard.cs src\MainWindow.Flicks.cs src\MainWindow.Filter.cs"
"%VT_CSC%" %VT_FLAGS% %VT_UI% /target:winexe /main:VectorTune.Program /out:bin\VectorTune.exe %VT_CORE% src\Program.cs || goto :failed
"%VT_CSC%" %VT_FLAGS% /target:exe /main:VectorTune.FilterProgram /out:bin\VectorTune.Filter.exe %VT_SHARED% || goto :failed
if /i not "%~1"=="test" goto :finished
"%VT_CSC%" %VT_FLAGS% %VT_UI% /main:VectorTune.SessionTests /out:bin\SessionTests.exe %VT_CORE% src\ModelTests.cs src\MainWindowTests.cs src\FlickTests.cs src\SessionTests.cs || goto :failed
bin\SessionTests.exe || goto :failed
"%VT_CSC%" %VT_FLAGS% /main:VectorTune.FilterTests /out:bin\FilterTests.exe %VT_SHARED% src\FilterTests.cs || goto :failed
bin\FilterTests.exe || goto :failed
:finished
popd
exit /b 0
:failed
echo Build or test failed.
popd
exit /b 1
