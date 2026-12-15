# Отчёт о проделанной работе — ПРОВОДКА NG (AI Handoff)

## 1. Архитектура и жёсткие ограничения проекта
- **Стек:** нативное десктопное приложение — C# / .NET 8 / **C# 12.0** (`LangVersion=12.0`) / **Avalonia UI 12.2.1** / **`wieslawsoltes/Dock` 12.2.0** / `CommunityToolkit.Mvvm` поверх нативного C++17 ядра (`dsp_core`) и прошивок (`uso_emb`, `uso_emb_old`).
- **Запреты:** не добавлять веб-код (HTML/JS/React/Node); не добавлять NuGet-зависимости в `ProvodkaNG.Core.csproj` (чистый BCL).
- **Критичные правила компиляции (уже пройдены на Windows SDK):**
  - В `async`-методах запрещены `Span<T>`, `ReadOnlySpan<T>`, `.AsSpan()`, `ref`-локальные переменные (C# 12.0).
  - `CommunityToolkit.Mvvm` (`MVVMTK0034`): не обращаться напрямую к backing-полям `[ObservableProperty]` (`_foo`) — использовать сгенерированные свойства (`Foo`).
  - В Avalonia 12: использовать `PlaceholderText` вместо устаревшего `Watermark`; у `ComboBox` нет WPF-свойств `IsEditable` и `Text`; не использовать WPF `Visibility`.
  - Все `///` XML-комментарии должны быть валидным XML (экранировать `&`, `<`, `>`).
  - В `ProvodkaDockFactory`: сигнатура `PinDockable(IDockable? dockable)` (nullable, под Dock 12.2.0).

---

## 2. Реализованные подсистемы и ключевые файлы

### 2.1. Хранилище проекта WITSML 1.4.1.1, сериализация и Outbox
- **Файлы:**
  - `ProvodkaNG/ProvodkaNG.Core/Witsml/WitsmlModels.cs`
  - `ProvodkaNG/ProvodkaNG.Core/Witsml/WitsmlXmlSerializer.cs`
  - `ProvodkaNG/ProvodkaNG.Core/Witsml/WitsmlProjectStore.cs`
- **Структура каталога заезда:**
  ```text
  Заезд_<Месторождение>_<Куст>_<Скважина>_<Ствол>/
    well.xml
    wellbore.xml
    trajectory_survey.xml
    log_summary_depth.xml
    outbox.json
    Рейс_XX/                  # создаётся ТОЛЬКО при создании рейса
      bharun.xml
      trajectory_runXX.xml
      log_depth_runXX.xml
      log_time_runXX.xml
      message_runXX.xml
      raw/
  ```
- **Исправления строгого соответствия XSD WITSML 1.4.1.1:**
  - Единицы ГК: `uR/hr` (вместо недопустимого `uR/h`).
  - Пустые `str32`-элементы (`<operator>`, `<region>` и др.) не выводятся в XML вообще.
  - Порядок тегов в `well.xml` соответствует `xs:sequence`: `name` → `field` → `country` → `region` → `operator` → `wellLocation` → `wellheadElevation` → `commonData`.
  - Каждый `<extensionNameValue>` в `well.xml`, `wellbore.xml` и др. имеет обязательный атрибут `uid`.
  - Для кривых типа `date time` (`TIME_UTC`, `TIME`) тег `<unit>` опущен, в `<unitList>` оставлена пустая позиция.
  - Пустой `<logData>` без строк `<data>` не ставится в Outbox и не отправляется по SOAP; элемент удаляется из `outbox.json` только при ответе сервера `Result == 1`.

### 2.2. Глубины, каротаж и экспорт в legacy-форматы
- **Файлы:**
  - `ProvodkaNG/ProvodkaNG.Core/Depth/DepthModels.cs`, `DepthProviders.cs`, `DepthDispatcher.cs`
  - `ProvodkaNG/ProvodkaNG.Core/Export/TelemetryExporters.cs`
  - `ProvodkaNG/ProvodkaNG.Desktop/Controls/LogTrackControl.cs`
- Поддержка источников глубины (`Manual`, `WitsLevel0` 0108/0110, `LeuzaTcp`, `GeosensorTcp`), расчёт глубин датчиков с учётом «мёртвых концов» (`mkonec_zts`, `mkonec_gkzts`, `mkonec_ndm`), гейтинг записи динамического каротажа по бурению, сшивка траекторий/каротажа по рейсам, расчёт 3D-траектории методом минимальной кривизны, экспортеры `.las`, `.stat`, `.in` (rev4/rev5), `.sur`, `_geotrack.txt`.

### 2.3. Этап 3 — Шлюз буровой (WITS Level 0 + Драйвер табло бурильщика)
- **Файлы:**
  - `ProvodkaNG/ProvodkaNG.Core/Transport/SerialPortChannel.cs`
  - `ProvodkaNG/ProvodkaNG.Core/Protocols/Wits/WitsModels.cs`, `WitsCodec.cs`, `WitsGatewayService.cs`
  - `ProvodkaNG/ProvodkaNG.Core/Devices/DrillerPanel/DrillerPanelModels.cs`, `DrillerPanelProtocols.cs`, `DrillerPanelDriver.cs`
  - `ProvodkaNG/ProvodkaNG.Desktop/ViewModels/MainWindowViewModel.Gateway.cs`
- Реализованы:
  - Двунаправленный WITS Level 0 шлюз (TCP / COM), настраиваемая карта кодов (JSON-профиль), публикация статики, динамики и сервисных событий (Rec 09), безопасная сериализация TX-очереди (`SemaphoreSlim _txSignal` без конфликта `SingleReader`).
  - Zero-Latency драйвер табло бурильщика (COM / TCP, протоколы и потокобезопасная запись через `_writeLock`), интеграция в UI-меню «Шлюз» и панель докинга.

### 2.4. Жизненный цикл заезда, рейсов и модальные диалоги (последняя итерация)
- **Файлы:**
  - `ProvodkaNG/ProvodkaNG.Desktop/ViewModels/CreateVisitDialogViewModel.cs`
  - `ProvodkaNG/ProvodkaNG.Desktop/Views/CreateVisitDialog.axaml`, `CreateVisitDialog.axaml.cs`
  - `ProvodkaNG/ProvodkaNG.Desktop/ViewModels/CreateRunDialogViewModel.cs`
  - `ProvodkaNG/ProvodkaNG.Desktop/Views/CreateRunDialog.axaml`, `CreateRunDialog.axaml.cs`
  - `ProvodkaNG/ProvodkaNG.Desktop/ViewModels/MainWindowViewModel.Project.cs`
  - `ProvodkaNG/ProvodkaNG.Desktop/Views/MainWindow.axaml`, `MainWindow.axaml.cs`
  - `ProvodkaNG/ProvodkaNG.Desktop/App.axaml`
- **Реализованные инварианты поведения:**
  1. **Диалог создания заезда (`CreateVisitDialog`):**
     - Валидирует все обязательные поля `well.xml` и `wellbore.xml`, хранит историю рабочих папок (`RecentProjectDirs`), проверяет занятость целевой папки (`ConfirmOverwrite`).
     - Кнопка «Создать заезд» активна только при валидных полях; **отмена/закрытие окна всегда разрешены** (`IsCancel="True"`, нет блокировки `OnClosing`).
     - При принятии немедленно атомарно сохраняет `well.xml`, `wellbore.xml`, `trajectory_survey.xml`, `log_summary_depth.xml`, `outbox.json`.
  2. **Заезд создаётся без рейсов:**
     - `WitsmlProjectStore.CreateProject` (при `initialRun == null`, по умолчанию) и `OpenProject` **не создают** `Рейс_01` автоматически (`Runs.Count == 0`, `ActiveRunNumber == 0`, `HasActiveRun == false`).
     - В UI отображается «Рейсов нет — нажмите «+ Новый рейс»»; фиксация статики без созданного рейса выводит подсказку в `StatusBanner`.
  3. **Диалог создания рейса (`CreateRunDialog`):**
     - Валидирует обязательные поля `bharun.xml`: название рейса, причина спуска (с шаблонами), компоновка КНБК, диаметр долота, начальная глубина `StartMdM` (корректно сохраняется включая `0`), «мёртвые концы» (`mkonec_zts`, `mkonec_gkzts`, `mkonec_ndm`). Отмена всегда доступна.
     - При принятии создаёт `Рейс_XX/` и немедленно сохраняет `bharun.xml` и сопутствующие XML рейса, активирует рейс в UI и обновляет смещения в `DepthDispatcher`.
  4. **Реакция на удалённую папку текущего заезда при запуске:**
     - `InitializeProjectAndDepthSubsystem()` проверяет существование `LastProjectPath` и наличие `well.xml` / `wellbore.xml`.
     - Если папка удалена или повреждена: сбрасывается состояние проекта, очищается устаревший `LastProjectPath` в настройках, пишется сообщение в `StatusBanner` и журнал событий, а после открытия `MainWindow` (`OnWindowOpened` → `HandleStartupProjectPromptAsync()`) автоматически открывается `CreateVisitDialog` с предупреждающим баннером (`StartupNotice`), указывающим путь удалённой папки (с возможностью отмены).
  5. **Активность кнопки «Сохранить XML»:**
     - Свойства `HasUnsavedProjectChanges` и `CanSaveProjectDocuments` (`HasActiveProject && HasUnsavedProjectChanges`) сравнивают все 16 редактируемых паспортных полей (`well.xml`, `wellbore.xml`, `bharun.xml`) с сохранённым состоянием `_activeProject`.
     - Кнопка «Сохранить XML» (`App.axaml`) и пункт меню «Сохранить документы WITSML» (`MainWindow.axaml`) неактивны, когда изменений нет, активируются при любой правке и снова отключаются после сохранения или возврата исходного значения.

---

## 3. Тесты и статус верификации
- **Тестовые наборы (`ProvodkaNG/ProvodkaNG.Tests/`):**
  - `WitsmlDepthExportTests.cs` — иерархия WITSML, XSD-правила 1.4.1.1, блокировка пустого `logData` в Outbox, валидация `CreateVisitDialogViewModel` и `CreateRunDialogViewModel`, старт заезда с 0 рейсов, сохранение и повторное чтение `bharun.xml`, сценарий удаления папки заезда и перезапуска, dirty-state для `CanSaveProjectDocuments`, сшивка рейсов, минимальная кривизна, парсеры глубин, экспортеры.
  - `RigGatewayDrillerPanelTests.cs` — WITS Level 0 кодек/шлюз и драйвер табло бурильщика.
  - `MainWindowViewModelTests.cs`, `DspNativeAbiTests.cs`.
- **Важно для следующего ИИ:** в Linux-контейнере отсутствует .NET SDK, поэтому после последних правок выполнен статический аудит (парсинг `.axaml`, проверка биндингов, `MVVMTK0034`, C# 12 async `Span`/`ref`, XML-документации и баланса скобок — 0 ошибок). Перед релизом необходимо выполнить `dotnet test ProvodkaNG/ProvodkaNG.sln` на Windows-хосте с .NET 8 SDK.

## 4. Выбор режима поиска СП в ProvodkaNG

В меню **УСО32 → Режим поиска СП** добавлены два взаимоисключающих пункта. По умолчанию включён **Автоматический поиск**. В режиме **Максимум за кадр** DspCore сравнивает возможные положения СП за полный кадр и декодирует сохранённые отсчёты от выбранного пика. При смене режима движок начинает новый поиск. Выбор сохраняется в настройках рабочего пространства и применяется до запуска следующего сеанса приёма или воспроизведения файла.

Команда меню вызывает `dsp_set_frame_max_mode` через P/Invoke. Для режима максимума программа передаёт порог качества RM-кода 50 % и лимит плохих кодов −1, что означает половину числа логических кодов кадра. В диагностике отображаются ветка «Максимум за кадр» и причина сброса «Превышен лимит плохих кодов». Подробности алгоритма и нативных проверок приведены в [отчёте DspCore](dsp_core/DSP_CORE_AI_HANDOFF.md).

### Проверка

В отдельной Release-сборке при добавлении переключателя прошли **35 из 35 тестов ProvodkaNG**. Проверены переключение в обе стороны через нативную библиотеку, команда модели представления при активном движке, сохранение выбора и его применение при следующем запуске. Сборка завершилась без предупреждений и ошибок. Результат относится к этому прогону. Ручное переключение через графическое меню при живом потоке УСО в него не входило.

Исполняемый файл размещён отдельно, поскольку штатная папка Release на момент сборки использовалась запущенной ProvodkaNG. [Сборка с переключателем](ProvodkaNG/ProvodkaNG.Desktop/bin/sp-mode/Release/net8.0/ProvodkaNG.Desktop.exe).
