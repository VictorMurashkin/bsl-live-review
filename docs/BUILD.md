# Сборка BSL Live Review

Инструкция для разработчиков проекта. Для установки и первого запуска скачанной версии используйте [руководство пользователя](USER-GUIDE.md).

Термины сборки и выпуска объяснены в [глоссарии](GLOSSARY.md#сборка-и-выпуск).

## Сборка из исходников

Установите .NET SDK. Для запуска сборки также нужны .NET Framework 4.8 и Java 25 x64. Откройте PowerShell в корне репозитория и выполните команды.

~~~powershell
.\scripts\Get-Dependencies.ps1
.\scripts\Build.ps1
.\runtime\BslLiveReview.exe
~~~

Через `.\scripts\Start-BslLiveReview.ps1` можно указать `-DesignerPid`, `-JavaPath` или `-ConfigurationPath` для конкретного прогона. Сборки, зависимости и журналы хранятся в исключённой из Git папке `runtime`.

`Build.ps1 -Probes` собирает программы для автоматических проверок. Тестовые модули находятся в `tests/fixtures`. [Команды проверки](VERIFICATION.md)

## Сборка MSI и portable

Для упаковки нужен WiX 5.0.2. Положите следующие файлы в `runtime` или передайте путь к ним через `-DependencyDirectory`.

- `bsl-language-server-1.0.7-preview.1-spring-layout.zip` содержит запускаемый JAR и 203 библиотеки. Его можно подготовить из Portable ZIP этого выпуска по инструкции ниже.
- `BslLiveReview-third-party-sources.zip` и `OpenJDK25U-jdk-sources_25.0.5.1_2.tar.gz` находятся рядом с MSI и Portable ZIP на странице выпуска.
- `OpenJDK25U-jre_x64_windows_hotspot_25.0.5.1_2.zip` доступен на странице [Temurin 25.0.5.1+2](https://github.com/adoptium/temurin25-binaries/releases/tag/jdk-25.0.5.1%2B2). Если оба архива Java лежат отдельно от остальных зависимостей, передайте их папку через `-JavaDependencyDirectory`.

~~~powershell
$version = (Get-Content .\VERSION -Raw).Trim()
$out = ".\runtime\release-alpha" + ($version.Split('.')[-1])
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

Скрипт проверяет чистоту рабочего дерева, совпадение коммита с GitHub и контрольные суммы MSI и Portable ZIP. Затем создаёт черновик для версии из `VERSION`, загружает оба пакета, два файла SHA-256 и два архива исходников зависимостей. После сверки размеров и SHA-256 с GitHub он публикует предварительный выпуск и повторяет проверку.

Только после подтверждения публикации скрипт удаляет из локального `runtime` более ранние комплекты той же серии с меньшим номером alpha. Он пропускает ссылки, неполные комплекты и папки с дополнительными файлами. Текущий выпуск, более новые сборки, зависимости, тестовые базы и файлы на GitHub сохраняются. Временные каталоги отдельных проверок удаляйте после успешной проверки, убедившись, что они относятся к этому прогону.

Если выпуск опубликован вручную или проверка прервалась после публикации, повторите сверку и очистку без загрузки файлов.

~~~powershell
.\scripts\Publish-Release.ps1 -Mode CleanupOnly
~~~

Черновик, ошибка GitHub или несовпадение файлов остановят очистку.

## Как получить архив для упаковки [BSL LS](https://github.com/1c-syntax/bsl-language-server)

Распакуйте Portable ZIP этого выпуска в `runtime\layout-input`. Скопируйте запускаемый JAR и папку `lib` в отдельный ZIP командой из корня проекта.

~~~powershell
$version = (Get-Content .\VERSION -Raw).Trim()
$payload = ".\runtime\layout-input\BSL Live Review $version"
Compress-Archive -LiteralPath (Join-Path $payload 'bsl-language-server-1.0.7-exec.jar'), (Join-Path $payload 'lib') -DestinationPath '.\runtime\bsl-language-server-1.0.7-preview.1-spring-layout.zip'
~~~

При упаковке скрипт сверяет контрольные суммы JAR и каждой библиотеки. Скрипт `Prepare-ReleaseLayout.py` нужен для подготовки такого архива из исходного монолитного JAR [BSL LS](https://github.com/1c-syntax/bsl-language-server). Он принимает `--server-jar`, `--source-set` с архивом исходников зависимостей, `--jdk-bin` с папкой `bin` JDK и путь к выходному файлу `--output`. Для обычной проверки из исходников достаточно команды `Get-Dependencies.ps1` из предыдущего раздела.
