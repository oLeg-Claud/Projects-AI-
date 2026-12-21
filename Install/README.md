# Установщик ПРОВОДКА NG для Windows x64

Windows 10 или новее. Для сборки нужны Inno Setup 6.6.1, SDK .NET 8, CMake, Visual Studio с C++/MSVC x64 и библиотеки MSVC Redist x64. Установщик предназначен для текущего пользователя, включает собственную среду .NET и не устанавливает/не прошивает УСО32.

Из корня репозитория соберите `DspCore.dll` **в путь, который требует Publish.ps1**. Обычная CMake-сборка в `dsp_core/build/Release` подходит для тестов, но не для этого скрипта.

```powershell
$dest = Join-Path $PWD 'dsp_core/out/build/x64-Release'
cmake -S dsp_core -B $dest -A x64 -DDSPCORE_ENABLE_AVX2=OFF "-DCMAKE_RUNTIME_OUTPUT_DIRECTORY_RELEASE=$dest"
cmake --build $dest --config Release
```

Если скрипт не найдёт папку Redist автоматически, задайте `PROVODKA_VC_CRT` равной полному пути к `x64\Microsoft.VC*.CRT` из установленного Visual Studio Redist.

1. Откройте [ProvodkaNG.iss](ProvodkaNG.iss) в Inno Setup и нажмите **F9**; альтернативно вызовите `ISCC.exe .\Install\ProvodkaNG.iss`. Сценарий запускает [Publish.ps1](Publish.ps1), проверяет нужные библиотеки и собирает exe в `Install/Output/`.
2. Для диагностики только этапа публикации, без сборки/запуска установщика:
   ```powershell
   powershell.exe -NoProfile -File .\Install\Publish.ps1 -Stage (Join-Path $PWD 'Install/build/diagnostic')
   ```
   Проверьте `Install/build/diagnostic/app`. Нужны, в частности, `ProvodkaNG.Desktop.exe`, `DspCore.dll`, `coreclr.dll` и библиотеки MSVC x64.

Сборка пакета не проверяет его запуск после установки. Для приёмки запустите программу на чистой Windows без доступа к исходникам; отдельно проверьте загрузку DspCore и офлайн-архив. Перед обновлением закройте запущенное приложение: скрипт Inno Setup не закрывает его автоматически.
