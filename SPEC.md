# VinnytsiaLightWidget — Native Windows 11 Widget (Win + W)

## Мета

Зробити нативний віджет для панелі віджетів Windows 11 (`Win + W`), який показує:

- графік погодинних відключень (ГПВ) для Вінницяобленерго (підчерги `1.1–6.2`, сьогодні + завтра, якщо опубліковано);
- окремий банер для аварійних/екстрених відключень (ГАВ/СГАВ) та локальних ремонтів, **не приховуючи** сам опублікований графік під ним.

## Стек і вимоги

- C# / .NET 8 (`net8.0-windows10.0.22621.0`, `win-x64`) + `Microsoft.WindowsAppSDK` (як у каркасі — `1.6.*` або новіший сумісний, якщо знадобиться).
- Офіційний `IWidgetProvider` (COM-сервер з аргументом `-RegisterProcessAsComServer` + `CoRegisterClassObject`), реєстрація через `Package.appxmanifest` (`com.microsoft.windows.widgets`).
- UI на **Adaptive Cards v1.5** з підтримкою темної/світлої теми Windows через вбудовані стилі (`good`, `attention`, `warning`, `emphasis`).
- Важливий нюанс верстки: ширина `medium` і `large` у `Win + W` ~300 px, тому погодинну сітку робимо **4×6 (по 6 годин у рядку)**, а не в один рядок на 24 стовпці.

## Структура файлів

- `VinnytsiaLightWidget.csproj` (`WinExe`, `UseWinRT`, `BuiltInComInteropSupport`, `WindowsAppSDKSelfContained`)
- `Package.appxmanifest` (`com:Class Id` і `CreateInstance ClassId` мають містити **один і той самий новий GUID** без фігурних дужок)
- `Assets/` — 4 валідні PNG-файли (`Square44x44Logo.png`, `Square150x150Logo.png`, `StoreLogo.png`, `ProviderIcon.png`)
- `Models.cs` — `HourState`, `AlertMode`, `PowerScheduleSnapshot`, `WidgetUserState`, інтерфейс `IPowerDataSource` + `MockPowerDataSource`
- `AdaptiveCardBuilder.cs` — картки `small`, `medium`, `large` + екран вибору підчерги `1.1–6.2`
- `PowerWidgetProvider.cs` — `IWidgetProvider`, таймер оновлення (10 хв), збереження стану/кешу/логу в `%LOCALAPPDATA%\VinnytsiaLightWidget\`
- `Program.cs` — `IClassFactory` і `CoRegisterClassObject` з тим самим GUID

## Етапи

1. Згенерувати всі файли, згенерувати новий GUID, створити валідні PNG-заглушки в `Assets/`.
2. Перевірити `dotnet build -c Release` (за потреби виправити помилки пакетів/API).
3. Допомогти зареєструвати розпакований маніфест через `Add-AppxPackage -Register .\bin\Release\net8.0-windows10.0.22621.0\win-x64\Package.appxmanifest` і перевірити появу в `Win + W` на мок-даних.
4. Підключити реальний `IPowerDataSource` для Вінницяобленерго (ГПВ + аварійні/екстрені) без втрати розділення на плановий графік і аварійний статус.
