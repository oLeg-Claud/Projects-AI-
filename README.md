# ПРОВОДКА NG — наземный комплекс MWD/LWD

Десктопное ПО для приёма, обработки и визуализации телеметрии бурения и две прошивки УСО32. Приложение: .NET 8 / C# 12, Avalonia 12.2.1, Dock 12.2.0. Ядро ЦОС: C++17 с C ABI.

| Каталог | Назначение |
| --- | --- |
| [ProvodkaNG](ProvodkaNG/README.md) | Операторское приложение: УСО32, осциллограмма, спектр, корреляция СП, инклинометрия, глубины, каротаж, WITS Level 0 и WITSML. |
| [dsp_core](dsp_core/README.md) | ЦОС, декодер, источники УСО и штатные нативные тесты. Форматы: №1, 2, 11, 12, 13, 28–31. |
| [uso_emb](uso_emb/README.md) | Прошивка и загрузчик новой платы УСО32: STM32G431 + ADS1262. |
| [uso_emb_old](uso_emb_old/README.md) | Прошивка и загрузчик УСО32-2: SiM3U166 + ADS1282. |
| [Install](Install/README.md) | Публикация приложения и сборка автономного установщика Windows x64. |
| `data/` | Материалы УСО32 и тестовая запись Geomash. |

Форматы ГЕОМАШ №28–31 описаны в [раскладке ZBT-AMK](dsp_core/GEOMASH_ZBT_AMK.md). `ZBT-AMK/` — отдельный локальный исходник передатчика, исключённый из Git. Он не нужен для сборки наземного ПО из чистого клона. Старый `ZBT-2k-UNI/` не входит в актуальный рабочий набор; старые записи с прежней раскладкой №30/31 не считаются автоматически совместимыми с ZBT-AMK. Локальный `Imit-GeoMash/` также не входит в Git.

## Сборка и проверки без прибора

Выполняйте из корня репозитория. Нужны CMake, компилятор C++17 и SDK .NET 8. На Windows x64 при `DSPCORE_ENABLE_AVX2=ON` собираются обязательный baseline `DspCore.dll` и `DspCore.Avx2.dll`; приложение выбирает доступный вариант автоматически. С `OFF` собирается только baseline. На Linux этот флаг выбирает ISA основной библиотеки.

**Windows x64 (MSVC):**
```powershell
cmake -S dsp_core -B dsp_core/build -A x64 -DDSPCORE_ENABLE_AVX2=ON
cmake --build dsp_core/build --config Release
ctest --test-dir dsp_core/build -C Release --output-on-failure
dotnet test ProvodkaNG/ProvodkaNG.sln -c Release
```

**Linux x64:**
```sh
cmake -S dsp_core -B dsp_core/build -DCMAKE_BUILD_TYPE=Release -DDSPCORE_ENABLE_AVX2=OFF
cmake --build dsp_core/build
ctest --test-dir dsp_core/build --output-on-failure
dotnet test ProvodkaNG/ProvodkaNG.sln -c Release
```


### Полная проверка WITSML 1.4.1.1

Полный официальный комплект XSD нужен для интеграционных тестов, но не для запуска программы, сборки прошивок или обычной сборки C#. Получите [Energistics WITSML v1.4.1.1 Schemas (V230B)](https://publications.opengroup.org/standards/energistics-standards/previous-versions/v230b) самостоятельно на условиях поставщика. Распакуйте пакет целиком в `witsml_v1.4.1.1_Schema/` в корне репозитория (внутри должен быть `witsml_v1.4.1.1_data/` с `xsd_schemas/`, `generated_write_schemas/`, `generated_update_schemas/`, `generated_delete_schemas/` и локальным GML-профилем). Каталог исключён из Git; не копируйте пакет в публичный репозиторий или установщик без разрешения на распространение.

Альтернативно задайте переменную `PROVODKA_WITSML_SCHEMA_ROOT` с путём к распакованному пакету или его каталогу `witsml_v1.4.1.1_data`. Пример для PowerShell:

```powershell
$env:PROVODKA_WITSML_SCHEMA_ROOT = 'C:\Schemas\witsml_v1.4.1.1_Schema'
dotnet test ProvodkaNG/ProvodkaNG.sln -c Release
```

Тесты полного XSD выполняются офлайн с оригинальными схемами и локальным резолвером GML. Если пакет отсутствует или неполный, полный тестовый прогон считается **не пройденным** (понятная ошибка вместо пропуска). Для сокращённого прогона без XSD можно явно исключить официальные проверки:

```powershell
dotnet test ProvodkaNG/ProvodkaNG.sln -c Release --filter 'FullyQualifiedName!~WitsmlOfficialXsdTests&FullyQualifiedName!~WitsmlLegacyOutboxMigrationTests'
```

Результат такого прогона не является приёмкой WITSML. Не заменяйте отсутствующие XSD упрощёнными копиями.

Запуск интерфейса: `dotnet run --project ProvodkaNG/ProvodkaNG.Desktop -c Release`. Подключение и прошивка приборов не входят в штатный тестовый прогон. Для проверки записи без оборудования используйте [офлайн-архив УСО32](ProvodkaNG/README.md#архив-усо32-офлайн).
