# Сборка BSL Live Review

Инструкция для разработчиков проекта. Для установки и первого запуска скачанной версии используйте [руководство пользователя](USER-GUIDE.md).

Термины сборки и выпуска объяснены в [глоссарии](GLOSSARY.md#сборка-и-выпуск).

## Сборка из исходников

Установите .NET SDK. Для сборки и тестов на машине разработчика используем .NET Framework 4.8 или 4.8.1 и Java 25 x64. Приложение и компонент MSI для выбора Java собираются под .NET Framework 4.7 (net47). При восстановлении NuGet загружает эталонные сборки. Целевая версия в installer/CustomAction.config должна совпадать с версией в обоих проектах. Откройте PowerShell в корне репозитория и выполните команды.

~~~powershell
.\scripts\Get-Dependencies.ps1
.\scripts\Build.ps1
.\runtime\BslLiveReview.exe
~~~

Через `.\scripts\Start-BslLiveReview.ps1` можно указать `-DesignerPid`, `-JavaPath` или `-ConfigurationPath` для конкретного прогона. Сборки, зависимости и журналы хранятся в исключённой из Git папке `runtime`.

`Build.ps1 -Probes` собирает программы для автоматических проверок. Тестовые модули находятся в `tests/fixtures`. [Команды проверки](VERIFICATION.md)

## Сборка MSI и portable

Для упаковки нужен WiX 5.0.2. Положите следующие файлы в `runtime` или передайте путь к ним через `-DependencyDirectory`.

- `bsl-language-server-1.0.7-spring-layout.zip` содержит запускаемый JAR и 203 библиотеки. Его можно собрать по инструкции ниже.
- `BslLiveReview-third-party-sources.zip` и `OpenJDK25U-jdk-sources_25.0.5.1_2.tar.gz` находятся рядом с MSI и Portable ZIP на странице выпуска.
- `OpenJDK25U-jre_x64_windows_hotspot_25.0.5.1_2.zip` доступен на странице [Temurin 25.0.5.1+2](https://github.com/adoptium/temurin25-binaries/releases/tag/jdk-25.0.5.1%2B2). Если оба архива Java лежат отдельно от остальных зависимостей, передайте их папку через `-JavaDependencyDirectory`.

~~~powershell
$version = (Get-Content .\VERSION -Raw).Trim()
$out = ".\runtime\release-$version"
.\scripts\Package.ps1 -OutputDirectory $out
.\scripts\Package-Portable.ps1 -MsiPath "$out\BslLiveReview-$version-windows-x64.msi"
~~~

Если WiX установлен вне `PATH`, передайте путь к `wix.exe` через `-WixPath`. Параметр `-OutputDirectory` указывает папку для MSI и файлов, которые будут лежать рядом с ним.

Для выпуска используйте отдельный каталог на каждую версию, как в примере выше. Не кладите туда журналы и тестовые файлы. Список библиотек с контрольными суммами берётся из `LIBRARIES.csv` в архиве `BslLiveReview-third-party-sources.zip`.

## Публикация и очистка

Проверьте [пакеты и работу в Конфигураторе](VERIFICATION.md), обновите документацию и описание в `docs/RELEASE-NOTES.md`. Закоммитьте изменения и отправьте их в `main`. Для публикации нужен GitHub CLI с правом создавать выпуски в `VictorMurashkin/bsl-live-review`.

~~~powershell
.\scripts\Publish-Release.ps1 -Mode Publish
~~~

Скрипт проверяет чистоту рабочего дерева, совпадение коммита с GitHub и контрольные суммы MSI и Portable ZIP. Затем создаёт черновик для версии из `VERSION`, загружает оба пакета, два файла SHA-256 и два архива исходников зависимостей. После сверки размеров и SHA-256 с GitHub он публикует стабильный выпуск для версии X.Y.Z и повторяет проверку.

Только после подтверждения публикации скрипт удаляет из локального `runtime` более ранние комплекты той же серии с меньшим номером alpha. Для стабильного выпуска проверяются все локальные alpha той же версии. Для MSI используйте стабильный номер X.Y.Z из VERSION без пересчёта. Скрипт пропускает ссылки, неполные комплекты и папки с дополнительными файлами. Текущий выпуск, более новые сборки, зависимости, тестовые базы и файлы на GitHub сохраняются. Временные каталоги отдельных проверок удаляйте после успешной проверки, убедившись, что они относятся к этому прогону.

Если выпуск опубликован вручную или проверка прервалась после публикации, повторите сверку и очистку без загрузки файлов.

~~~powershell
.\scripts\Publish-Release.ps1 -Mode CleanupOnly
~~~

Черновик, ошибка GitHub или несовпадение файлов остановят очистку.

## Как получить архив для упаковки [BSL LS](https://github.com/1c-syntax/bsl-language-server)

Используйте [1.0.7](https://github.com/1c-syntax/bsl-language-server/releases/tag/v1.0.7) и архив исходников зависимостей с SHA-256 `8d11e5e76c1cdf6ec717b35611a37a661833a490ca302761436d2abb1f1e5a05`. Внутри него находится `bsl-language-server-1.0.7-source.zip` на основе коммита `f377f95aefa16a4cf0e4d9af5b1c83800366bebc`. Нужны Python 3.11+ и JDK 25 с командой `javac` в PATH. Выходной ZIP не должен существовать.

~~~powershell
.\scripts\Get-Dependencies.ps1
$source = '.\runtime\BslLiveReview-third-party-sources.zip'
python .\scripts\Prepare-ReleaseLayout.py --server-jar .\runtime\bsl-language-server-1.0.7-exec.jar --source-set $source --jdk-bin (Split-Path (Get-Command javac).Source) --output .\runtime\bsl-language-server-1.0.7-spring-layout.zip
python .\scripts\Generate-DiagnosticCatalog.py $source .\src\DiagnosticRules.json
~~~

В поставке две локальные правки сервера. Для английской орфографии в `JLanguageToolPool.java` отключён разбор фраз. Иначе без трёх моделей OpenNLP 1.5 английский словарь не находит опечатки. В `ParseErrorDiagnostic.java` исправлена позиция ошибки в конце модуля. [Патч](../scripts/ParseErrorDiagnostic.patch) уже применён в архиве исходников. Скрипт компилирует оба класса из приложенных исходников, исключает модели из пути загрузки Java, собирает XMLPull 1.2.0 и удаляет модель ранжирования исправлений из language-en. Затем он сверяет SHA-256 запускаемого JAR и всех 203 библиотек. Каталог настроек содержит 186 правил. Справку и лицензию сервера упаковщик извлекает из того же архива исходников.
