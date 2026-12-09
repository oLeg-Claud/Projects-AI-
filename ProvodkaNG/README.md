# ПРОВОДКА NG — Десктопное приложение (.NET 8 / Avalonia UI 12)

Кроссплатформенный (Windows / Linux) управляемый слой .NET 8 поверх нативного C++17 ядра `DspCore.dll` / `libDspCore.so`.

## Структура решения (`ProvodkaNG.sln`)

- **`ProvodkaNG.Core`** — потокобезопасная C# P/Invoke обёртка над `dsp_core_api.h`:
  - `Native/DspNativeTypes.cs` — blittable-структуры с фиксированными буферами `fixed byte`, гарантирующие бинарное совпадение C ABI на Windows x64 и Linux x64.
  - `Native/DspNativeMethods.cs` — кроссплатформенный `NativeLibrary.SetDllImportResolver` для автоматического поиска `DspCore.dll` / `libDspCore.so` / `libDspCore.dylib`.
  - `DspEngineClient.cs` — `IDisposable`-фасад с закреплением нативных делегатов и событиями `ToolfaceReceived` (Zero-Latency), `VectorDecoded`, `FrameCompleted`, `SignalBlockReceived`.
- **`ProvodkaNG.Desktop`** — промышленный интерфейс на **Avalonia UI 12.2.1 + Dock 12.2.0 + CommunityToolkit.Mvvm 8.4.2**:
  - `Docking/ProvodkaDockFactory.cs` — оконный менеджер с 8 инструментальными панелями (перетаскивание, плавающие окна, Auto-Hide, закрытие/открытие через меню «Окна», сохранение раскладки в JSON).
  - `Themes/ShiftThemes.axaml` — темы «Ночная вахта», «Дневная вахта» и системная, а также темы Dock (`Fluent`, `Simple`, `Browser`).
  - `Controls/ToolfaceDialControl.cs` — векторный Zero-Latency циферблат отклонителя 360° с историей замеров и заданием целевого угла по ПКМ.
  - `Controls/OscilloscopeControl.cs` — двухлучевой осциллограф (входной/фильтрованный сигнал, Вольты/отсчёты АЦП, AC/DC, циклическая/бегущая развёртка).
  - `Controls/SpectrumControl.cs`, `Controls/SyncCorrelationControl.cs`, `Controls/CorrelationControl.cs` — БПФ-спектр/спектрограмма, живой график корреляции 128-чиповой СП и корреляции кодов `RM(1,4)`.
  - `Views/MainWindow.axaml` — управление УСО32 (V2 ADS1262/ADS1282 и Legacy), воспроизведение `.smp`, инклинометрия/НДМ и лента векторов.
- **`ProvodkaNG.Tests`** — модульные и интеграционные xUnit-тесты (проверка C ABI, P/Invoke к `DspCore`, `MainWindowViewModel`, раскладка Dock и Auto-Hide).

## Сборка и запуск

1. Соберите нативное ядро ЦОС (`dsp_core`):
   - **Windows**: `cmake -S dsp_core -B dsp_core/build -G "Visual Studio 17 2022" -A x64 && cmake --build dsp_core/build --config Release`
   - **Linux**: `cmake -S dsp_core -B dsp_core/build -DCMAKE_BUILD_TYPE=Release && cmake --build dsp_core/build` (или `make -C dsp_core test`)
2. Соберите и запустите C#-решение (.NET 8 SDK):
```bash
dotnet test ProvodkaNG/ProvodkaNG.sln
dotnet run --project ProvodkaNG/ProvodkaNG.Desktop
```
`Directory.Build.targets` автоматически копирует собранную `DspCore.dll` / `libDspCore.so` из `dsp_core/build` в выходную директорию.
