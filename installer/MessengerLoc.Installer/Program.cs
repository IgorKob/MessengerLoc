using System.Runtime.Versioning;
using MessengerLoc.Installer;

[SupportedOSPlatform("windows")]
internal static class Program
{
    private const int CmdInstall = 1001;
    private const int CmdUninstall = 1002;
    private const int CmdCancel = 1003;
    private const int CmdLaunch = 1004;
    private const int CmdFinish = 1005;

    [STAThread]
    private static int Main(string[] args)
    {
        var silent = args.Any(a => a.Equals("--silent", StringComparison.OrdinalIgnoreCase) ||
                                   a.Equals("/S", StringComparison.OrdinalIgnoreCase) ||
                                   a.Equals("-s", StringComparison.OrdinalIgnoreCase));
        var uninstallMode = args.Any(a => a.Equals("--uninstall", StringComparison.OrdinalIgnoreCase) ||
                                          a.Equals("/U", StringComparison.OrdinalIgnoreCase));
        var noDesktop = args.Any(a => a.Equals("--no-desktop", StringComparison.OrdinalIgnoreCase));

        if (uninstallMode)
        {
            return RunUninstall(silent);
        }

        if (!InstallEngine.HasEmbeddedPayload())
        {
            if (!silent)
            {
                NativeMethods.ShowMessageDialog(
                    "MessengerLoc Setup",
                    "В установщике отсутствуют файлы программы",
                    "Соберите установщик заново с помощью скрипта scripts\\build-installer.ps1.",
                    NativeMethods.TdErrorIcon);
            }

            return 1;
        }

        if (silent)
        {
            try
            {
                InstallEngine.StopRunningApp();
                InstallEngine.Install(createDesktopShortcut: !noDesktop);
                return 0;
            }
            catch
            {
                return 1;
            }
        }

        var installed = InstallEngine.IsAlreadyInstalled();
        var buttons = installed
            ? new (int, string)[]
            {
                (CmdInstall, "Обновить / переустановить MessengerLoc\nРаспакует NativeAOT-версию, установит шрифт Cascadia Mono и настроит терминал"),
                (CmdUninstall, "Удалить MessengerLoc\nУдалит приложение, ярлыки и запись из PATH (история чатов сохранится)"),
                (CmdCancel, "Отмена")
            }
            : new (int, string)[]
            {
                (CmdInstall, "Установить MessengerLoc\nУстановит NativeAOT-приложение, шрифт Cascadia Mono, профиль Windows Terminal и добавит в PATH"),
                (CmdCancel, "Отмена")
            };

        var mainInstruction = installed
            ? $"MessengerLoc уже установлен (обновление до v{InstallEngine.AppVersion})"
            : $"Установка MessengerLoc v{InstallEngine.AppVersion}";

        var content =
            $"Папка установки: {InstallEngine.InstallDirectory}\n\n" +
            "Что будет сделано:\n" +
            "• Установка компактной NativeAOT-сборки (MessengerLoc.exe + e_sqlite3.dll)\n" +
            "• Установка шрифта Cascadia Mono для корректной псевдографики и иконок\n" +
            "• Настройка профиля Windows Terminal / консоли и добавление в PATH\n" +
            "• Не требует прав администратора";

        var (choice, createDesktop) = NativeMethods.ShowCommandDialog(
            "Установщик MessengerLoc",
            mainInstruction,
            content,
            buttons,
            verificationText: "Создать ярлык на рабочем столе",
            defaultVerified: true);

        if (choice == CmdUninstall)
        {
            return RunUninstall(silent: false);
        }

        if (choice != CmdInstall)
        {
            return 0;
        }

        if (InstallEngine.IsAppRunning())
        {
            var (closeChoice, _) = NativeMethods.ShowCommandDialog(
                "MessengerLoc сейчас запущен",
                "Закрыть запущенный MessengerLoc перед продолжением?",
                "Для обновления файлов необходимо завершить работающий процесс MessengerLoc.",
                [
                    (CmdInstall, "Закрыть MessengerLoc и установить"),
                    (CmdCancel, "Отмена")
                ],
                icon: NativeMethods.TdWarningIcon);

            if (closeChoice != CmdInstall)
            {
                return 0;
            }

            InstallEngine.StopRunningApp();
        }

        bool wtConfigured;
        try
        {
            wtConfigured = InstallEngine.Install(createDesktopShortcut: createDesktop);
        }
        catch (Exception ex)
        {
            NativeMethods.ShowMessageDialog(
                "Ошибка установки MessengerLoc",
                "Не удалось завершить установку",
                ex.Message,
                NativeMethods.TdErrorIcon);
            return 1;
        }

        var (afterBtn, _) = NativeMethods.ShowCommandDialog(
            "MessengerLoc установлен",
            "Установка успешно завершена!",
            $"MessengerLoc установлен в:\n{InstallEngine.InstallDirectory}\n\n" +
            "Шрифт Cascadia Mono установлен, консоль настроена, команда «MessengerLoc» добавлена в PATH.",
            [
                (CmdLaunch, "Запустить MessengerLoc сейчас\nОткроет мессенджер в настроенном окне терминала"),
                (CmdFinish, "Готово")
            ]);

        if (afterBtn == CmdLaunch)
        {
            InstallEngine.LaunchApp(useWindowsTerminalProfile: wtConfigured);
        }

        return 0;
    }

    private static int RunUninstall(bool silent)
    {
        if (!silent)
        {
            var (confirm, _) = NativeMethods.ShowCommandDialog(
                "Удаление MessengerLoc",
                "Удалить MessengerLoc с этого компьютера?",
                $"Будут удалены файлы из {InstallEngine.InstallDirectory}, ярлыки и запись из PATH.\nЛокальная история сообщений в %LOCALAPPDATA%\\MessengerLoc останется нетронутой.",
                [
                    (CmdUninstall, "Удалить MessengerLoc\nПолностью удалит установленную программу и ярлыки"),
                    (CmdCancel, "Отмена")
                ],
                icon: NativeMethods.TdWarningIcon);

            if (confirm != CmdUninstall)
            {
                return 0;
            }
        }

        try
        {
            if (InstallEngine.IsAppRunning())
            {
                InstallEngine.StopRunningApp();
            }

            var needsSelfCleanup = InstallEngine.Uninstall();
            if (!silent)
            {
                NativeMethods.ShowMessageDialog(
                    "MessengerLoc удалён",
                    "Удаление завершено",
                    "MessengerLoc и его ярлыки были успешно удалены.");
            }

            if (needsSelfCleanup)
            {
                InstallEngine.ScheduleSelfCleanup(InstallEngine.InstallDirectory);
            }

            return 0;
        }
        catch (Exception ex)
        {
            if (!silent)
            {
                NativeMethods.ShowMessageDialog(
                    "Ошибка удаления",
                    "Не удалось полностью удалить MessengerLoc",
                    ex.Message,
                    NativeMethods.TdErrorIcon);
            }

            return 1;
        }
    }
}
