# ПРОВОДКА NG — Наземный комплекс телесистемы MWD/LWD

Нативное кроссплатформенное ПО (C++17 + C# / .NET 8 / Avalonia UI 12) и прошивки микроконтроллеров УСО32 для приёма, цифровой обработки и визуализации телеметрии бурения.

## Структура репозитория

- **`dsp_core/`** — нативное C++17 ядро ЦОС и драйвера УСО (`DspCore.dll` / `libDspCore.so`, C ABI, AVX2/SSE2 коррелятор СП и кодов `RM(1,4)`, декодер форматов №1/2/11/12/13/30/31, протокол USO-NG V2 и Legacy, проигрыватель `.smp`, 26 юнит-тестов). Подробнее: [`dsp_core/README.md`](dsp_core/README.md).
- **`ProvodkaNG/`** — десктопное приложение на .NET 8, Avalonia UI 12.2.1 и Dock 12.2.0 (осциллограф, спектр/спектрограмма, корреляция СП и кодов, инклинометрия и НДМ, векторы, Zero-Latency циферблат отклонителя, управление УСО32). Подробнее: [`ProvodkaNG/README.md`](ProvodkaNG/README.md).
- **`uso_emb/`** — прошивка и USB-загрузчик для новой платы УСО32 (STM32G431KBU6 + ADS1262, PlatformIO). Подробнее: [`uso_emb/README.md`](uso_emb/README.md).
- **`uso_emb_old/`** — прошивка V2 и UART-загрузчик для УСО32-2 (SiM3U166 + ADS1282IPW + CP2102, Makefile). Подробнее: [`uso_emb_old/README.md`](uso_emb_old/README.md).
- **`data/`** — схемотехника и материалы аппаратной платформы УСО32.

## Быстрая сборка и проверка

### 1. Ядро ЦОС (`dsp_core`)

**Windows (MSVC x64):**
```powershell
cmake -S dsp_core -B dsp_core/build -G "Visual Studio 17 2022" -A x64
cmake --build dsp_core/build --config Release
ctest --test-dir dsp_core/build -C Release --output-on-failure
```

**Linux:**
```bash
cmake -S dsp_core -B dsp_core/build -DCMAKE_BUILD_TYPE=Release
cmake --build dsp_core/build
ctest --test-dir dsp_core/build --output-on-failure
# или без CMake:
make -C dsp_core test
```

### 2. Десктопное приложение (`ProvodkaNG`, .NET 8 SDK)

```bash
dotnet test ProvodkaNG/ProvodkaNG.sln
dotnet run --project ProvodkaNG/ProvodkaNG.Desktop
```
