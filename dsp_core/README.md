# DspCore (`DspCore.dll` / `libDspCore.so`)

Кроссплатформенное нативное ядро цифровой обработки сигналов (ЦОС) и драйвера УСО на C++17 для наземного комплекса телесистемы **ПРОВОДКА NG** (ТЗ §3). Экспортирует стабильный C ABI (`include/dsp_core_api.h`), совместимый с P/Invoke (.NET/Avalonia) и прямым вызовом из C/C++.

## Структура каталога

```text
dsp_core/
├── include/
│   └── dsp_core_api.h        # Публичный C ABI (структуры, коллбэки, функции ядра и УСО V2)
├── src/
│   ├── dsp_core_api.cpp      # Оркестрация конвейера, фоновый поток, неблокирующая переконфигурация, трасса СП
│   ├── dsp_internal.hpp      # Внутренние константы, геометрия форматов, таблицы частот
│   ├── uso_source.hpp/.cpp   # Интерфейс IUsoSource: Legacy/Dual-Mode Serial, NewAdc32, SmpFilePlayer
│   ├── uso_proto_v2.hpp      # Протокол USO-NG V2 (кадры с CRC-16, команды ADS1262/MCU, диагностика)
│   ├── uso_v2_receiver.hpp   # Потоковый парсер/приёмник V2 (фрагментация, чередование ACK/данных, контроль потерь)
│   ├── fir_resampler.hpp/.cpp# Опциональный КИХ-фильтр (KIH*.dat / passthrough) и VirtualGridResampler (PIK5/ID)
│   ├── correlator.hpp/.cpp   # Мягкий коррелятор СП и RM(1,4) в double (AVX2/FMA → SSE2 → scalar)
│   └── frame_decoder.hpp/.cpp# Повекторный декодер форматов №1, №2, №11, №12, №13, №30, №31 и инклинометрия
├── tests/
│   ├── test_dsp_core.cpp     # Основной набор из 11 интеграционных и модульных тестов ядра
│   ├── test_v2_receiver.cpp  # Модульный тест приёмника протокола USO-NG V2
│   └── fixtures/             # Тестовые записи (.smp, .i32) для регрессионной проверки
├── CMakeLists.txt            # Сборка для Linux и Windows (MSVC / MinGW) + CTest
└── Makefile                  # Быстрая сборка и запуск test_dsp_core на Linux
```

## Возможности ядра

### 1. Источники данных (`IUsoSource`, `DspSourceType`)
1. **`DSP_SRC_LEGACY_SERIAL` (`LegacySerialUsoSource`)** — работа с COM/USB 57600 8N1 (Win32 `CreateFile`/`DCB` и POSIX `termios`) в режиме **Dual-Mode**:
   - **Автопоиск УСО**: `dsp_probe_legacy_uso`, `dsp_scan_legacy_uso` и диагностический сканер `dsp_scan_legacy_uso_diag` (перечисление портов, ошибки открытия, сырые hex-ответы).
   - **USO-NG Protocol V2**: пакетный протокол с CRC-16, автоматический или ручной выбор частоты ADS1262 и децимации (`adaptive_rate`, `dr_code`, `decimation`), тип цифрового фильтра (`Sinc1..Sinc4`, `FIR`), `CHOP`, `VBIAS`, выбор входа `INPMUX` (включая короткое замыкание, датчик температуры, AVDD/DVDD), настройка ФНЧ/ФВЧ на МК (`mcu_lpf_mode`, `mcu_hpf_cutoff_hz`), авто-восстановление, рекалибровка АЦП, сброс АЦП и счётчики диагностики (`crc_errors`, `dropped_samples`, `missed_drdy`, `tx_overflows`).
   - **Legacy `uco32` / 24-бит (прозрачный fallback)**: рукопожатие `0xAA → 0x55 → 0x66`, усиление `0x20..0x25` (24-бит) / `0x90..0x95` (32-бит), корректор `0x71`/`0x72`, разбор 5-байт и 6-байт пакетов с проверкой заголовка `0x00`, маркера конца `0xFF` и флага переполнения `0xFE`.
2. **`DSP_SRC_NEW_ADC32` (`NewAdc32UsoSource`)** — источник для нового 32-битного АЦП (8 отсчётов на полупериод = 256 отсчётов на вектор).
3. **`DSP_SRC_FILE_PLAYER` (`SmpFilePlayerSource`)** — воспроизведение бинарных записей старого формата (`sun32` `.smp`) со скоростями `x1, x2, x4, x8` или `0` (максимальная пакетная скорость без пауз).

### 2. Фильтрация, передискретизация и корреляция
- **Опциональная КИХ-фильтрация (`FirFilter`)**: при пустом `fir_file_path` работает в режиме прозрачного сквозного прохода (passthrough, когда фильтрация выполняется аппаратно/на МК УСО); при указании файла или вызове `dsp_load_fir_file` загружает коэффициенты `KIH*.dat` и выполняет SIMD-свёртку в `double`.
- **Передискретизация и трекинг дрейфа (`VirtualGridResampler`)**: приведение входного потока к виртуальной сетке `DLPOL_R = 13` (СП = 128 чипов = 1664 отсчёта, вектор = 32 чипа = 416 отсчётов) с динамической компенсацией дрейфа кварца по алгоритму `PIK5 / ID` (`step_h`).
- **Мягкая корреляция (`SoftCorrelator`)**:
  - Аккумуляторы `double` без потери точности на 32-битном АЦП; автоматическое ускорение `AVX2/FMA` → `SSE2` → `SCALAR` (проверяется через `dsp_get_simd_isa()`).
  - Поиск 128-чиповой синхропосылки (`Gsp`) и декодирование 16 ортогональных кодов Рида — Мюллера `RM(1,4)` (`Ncod = 0, 1`) с 5-м битом инверсии фазы и скользящим окном `±iG` (`search_window_ig`, по умолчанию `13`).
  - Передача всех 16 знаковых корреляционных оценок (`code_scores_pct`, `-100..+100%`) в `DspVectorEvent`.
  - Непрерывная живая трасса корреляции синхропосылки (`dsp_get_sync_corr_trace`) для визуализации захвата СП в реальном времени.

### 3. Повекторный декодер форматов (`FrameDecoder`)

| Код (`DspFrameFormat`) | Название | Состав кадра |
|---|---|---|
| `1` (`DSP_FMT_STD_GK`) | Стандартный с ГК | 39 векторов, без пауз |
| `2` (`DSP_FMT_NDM_GK_RETR`) | НДМ + ГК + ретранслятор | 104 базовых вектора + 7 пауз ретранслятора |
| `11` (`DSP_FMT_GK_RETR`) | ГК + ретранслятор | 43 базовых вектора + 4 паузы ретранслятора |
| `12` (`DSP_FMT_STD`) | Короткий без ГК | 33 вектора, без пауз |
| `13` (`DSP_FMT_STD_RETR`) | Без ГК + ретранслятор | 37 слотов: 33 информационных вектора и 4 одновекторные паузы (индексы `1, 11, 21, 30`) на всех частотах, включая 16 Гц |
| `28` (`DSP_FMT_GEOMASH_256`) | Геомаш 256 бит | 59 слотов, 4 субкадра по 64 бита |
| `29` (`DSP_FMT_GEOMASH_256_RETR`) | Геомаш 256 бит + ретранслятор | 63 слота, включая 4 одновекторные паузы |
| `30` (`DSP_FMT_GEOMASH`) | Геомаш 128 бит | 33 слота, 2 субкадра по 64 бита |
| `31` (`DSP_FMT_GEOMASH_RETR`) | Геомаш 128 бит + ретранслятор | 35 слотов, включая 2 одновекторные паузы |

Геомаш соответствует актуальной ZBT-AMK. Payload непрозрачен; CRC32 внутри него не определена (`crc_valid = -1`). Отдельная CRC32 относится к наземному RDP. Раскладка, контроль качества и извлечение субкадров: [GEOMASH_ZBT_AMK.md](GEOMASH_ZBT_AMK.md).

Поддерживаются логарифмическое масштабирование ГК, расчёт гравитационного/магнитного/статического отклонителя, стандартного и НУБТ-азимута, а также сервисных параметров ЗТС и НДМ.

### 4. Zero-Latency и неблокирующее управление
- **Коллбэки (`DspCallbacks`)**:
  - `on_toolface` — вызывается немедленно после декодирования любого вектора `OTK*_L / AZ_OTK*_L / OTKu_L`, не дожидаясь конца кадра.
  - `on_vector` — каждый декодированный 5-битный вектор, достоверность, сдвиг `peak_offset_ig` и 16 оценок `RM(1,4)`.
  - `on_frame` — полная структура `DspFrameData` по завершении кадра.
  - `on_signal` — блок сырых и фильтрованных отсчётов с флагами переполнения (`bit0`) и разрыва потока (`bit1`).
- **Неблокирующий `dsp_configure`**: при активном фоновом потоке аппаратные команды (усиление, корректор, смена частоты, V2-опции, диагностика, рекалибровка, сброс АЦП) ставятся в очередь для рабочего потока и выполняются вне `engine->mutex`, исключая подвисания UI.

## Основные функции C ABI (`include/dsp_core_api.h`)

- **Жизненный цикл и поток данных**: `dsp_config_default`, `dsp_create`, `dsp_destroy`, `dsp_configure`, `dsp_load_fir_file`, `dsp_start`, `dsp_stop`, `dsp_push_samples`, `dsp_get_last_frame`, `dsp_get_step_h`, `dsp_get_simd_isa`, `dsp_is_running`.
- **Поиск и разбор Legacy УСО**: `dsp_probe_legacy_uso`, `dsp_scan_legacy_uso`, `dsp_scan_legacy_uso_diag`, `dsp_parse_legacy_packet`.
- **Расширения USO-NG V2** (аддитивный ABI; на Legacy УСО безопасно игнорируются): `dsp_uso_v2_options_default`, `dsp_set_uso_v2_options`, `dsp_get_uso_info`, `dsp_uso_recalibrate`, `dsp_uso_reset_adc`, `dsp_uso_refresh_diag`.
- **Телеметрия захвата СП**: `dsp_get_sync_corr_trace`.

## Сборка и тестирование

### Linux (`libDspCore.so`)

Через CMake (собирает библиотеку и оба тестовых набора — `DspCoreUnitTests` и `V2ReceiverTests`):
```bash
cmake -S dsp_core -B dsp_core/build -DCMAKE_BUILD_TYPE=Release
cmake --build dsp_core/build
ctest --test-dir dsp_core/build --output-on-failure
```

Быстрая сборка через `Makefile` (автоматически включает `-mavx2 -mfma` на x86_64 с AVX2 и запускает `test_dsp_core`):
```bash
make -C dsp_core test
```

### Windows (`DspCore.dll`, MSVC / MinGW)

```powershell
cmake -S dsp_core -B dsp_core/build -G "Visual Studio 17 2022" -A x64
cmake --build dsp_core/build --config Release
ctest --test-dir dsp_core/build -C Release --output-on-failure
```

Готовая библиотека: `dsp_core/build/Release/DspCore.dll`. При необходимости сборку без AVX2 можно задать флагом `-DDSPCORE_ENABLE_AVX2=OFF`, а без тестов — `-DDSPCORE_BUILD_TESTS=OFF`.

## Набор тестов

- **`test_dsp_core` (11 тестов, CTest: `DspCoreUnitTests`)**:
  1. `test_recorded_format13_16hz` — декодирование реальной записи формата №13 на 16 Гц (`fixtures/format13_16hz.i32`).
  2. `test_format13_single_vector_pauses` — одновекторные паузы ретранслятора формата №13 (33 информационных вектора + 4 паузы на 16 и 5 Гц).
  3. `test_legacy_packet_parser` — разбор 24-бит/32-бит пакетов УСО, валидация `0xFF` и переполнения `0xFE`.
  4. `test_double_precision_32bit_adc_correlation` — точность коррелятора в `double` на 32-битном АЦП.
  5. `test_zero_latency_toolface_callback` — мгновенный вызов `on_toolface` до окончания кадра.
  6. `test_real_legacy_kih_fir_file` — загрузка реального файла `KIH*.dat` и фильтрация.
  7. `test_pik5_dynamic_step_h_tracking` — динамическое отслеживание дрейфа шага `step_h` (`PIK5/ID`).
  8. `test_geomash_zbt_amk` — форматы №28/29/30/31: Payload, качество, параметры телесистемы, паузы, обе кодировки и полярности.
  9. `test_real_smp_file_player` — воспроизведение бинарного `.smp` (`fixtures/legacy.smp`).
  10. `test_uso_v2_protocol_and_abi` — кодирование/декодирование протокола V2 и размеры структур C ABI (`DspUsoV2Options` = 56 Б, `DspUsoRuntimeInfo` = 96 Б).
  11. `test_real_downhole_smp_sp_and_nonblocking_configure` — живая трасса СП (`dsp_get_sync_corr_trace`) на реальной скважинной записи (`fixtures/downhole_16hz.smp`) и проверка неблокирующего `dsp_configure`.
- **`test_v2_receiver` (CTest: `V2ReceiverTests`)**: фрагментированное чтение из порта, чередование кадров данных и `RSP_ACK`, точное сопоставление `seq`, обнаружение пропусков и переполнения PGA, ошибки CRC-16, переполнение счётчика индекса `uint32_t` и ограниченная очередь.
