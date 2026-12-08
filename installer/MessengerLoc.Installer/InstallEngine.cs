using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace MessengerLoc.Installer;

[SupportedOSPlatform("windows")]
internal static class InstallEngine
{
    public const string AppVersion = "1.2.0";
    private const string UninstallRegKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\MessengerLoc";
    private const string ConsoleRegSubKey = @"Console\MessengerLoc";
    private const string FontsRegKey = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Fonts";
    private const string EnvRegKey = @"Environment";
    private const string FontFileName = "CascadiaMono.ttf";
    private const string FontRegName = "Cascadia Mono (TrueType)";
    private const string FontFaceName = "Cascadia Mono";
    private const string WtProfileGuid = "{6d3e9f84-7b1a-4c3a-9e21-88b6d8c52001}";

    public static string InstallDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Programs",
        "MessengerLoc");

    public static string InstalledExePath => Path.Combine(InstallDirectory, "MessengerLoc.exe");

    public static bool IsAlreadyInstalled() => File.Exists(InstalledExePath);

    public static bool HasEmbeddedPayload() =>
        Assembly.GetExecutingAssembly().GetManifestResourceInfo("MessengerLoc.Payload") is not null;

    public static bool IsAppRunning() => GetRunningAppProcesses().Count > 0;

    public static void StopRunningApp()
    {
        foreach (var proc in GetRunningAppProcesses())
        {
            try
            {
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                    proc.WaitForExit(3000);
                }
            }
            catch
            {
                // Best-effort process termination.
            }
            finally
            {
                proc.Dispose();
            }
        }
    }

    private static List<Process> GetRunningAppProcesses()
    {
        var result = new List<Process>();
        var installFull = Path.GetFullPath(InstallDirectory).TrimEnd('\\') + '\\';
        foreach (var proc in Process.GetProcessesByName("MessengerLoc"))
        {
            try
            {
                var path = proc.MainModule?.FileName;
                if (path is null ||
                    Path.GetFullPath(path).StartsWith(installFull, StringComparison.OrdinalIgnoreCase))
                {
                    result.Add(proc);
                    continue;
                }
            }
            catch
            {
                // Process running from this user might still match even if MainModule throws; ignore unrelated ones cleanly.
            }

            proc.Dispose();
        }

        return result;
    }

    public static bool Install(bool createDesktopShortcut)
    {
        var installDir = InstallDirectory;
        Directory.CreateDirectory(installDir);

        var ownsFont = ReadInstalledFontMarker() ||
            !File.Exists(Path.Combine(GetUserFontsDirectory(), FontFileName));
        ExtractPayload(installDir);
        CopyUninstaller(installDir);
        RegisterUserFont();
        var wtConfigured = ConfigureWindowsTerminalProfiles(InstalledExePath, removeOnly: false);
        ConfigureLegacyConsoleFont(InstalledExePath);
        AddToUserPath(installDir);
        CreateShortcuts(createDesktopShortcut, installDir, wtConfigured);
        RegisterUninstallEntry(installDir, installedFont: ownsFont);

        NativeMethods.BroadcastEnvironmentChange();
        return wtConfigured;
    }

    public static bool Uninstall()
    {
        var installDir = InstallDirectory;
        var shouldRemoveFont = ReadInstalledFontMarker();

        RemoveShortcuts();
        ConfigureWindowsTerminalProfiles(InstalledExePath, removeOnly: true);
        RemoveFromUserPath(installDir);
        RemoveUninstallEntry();
        RemoveConsoleFont(InstalledExePath);
        if (shouldRemoveFont)
        {
            UnregisterUserFont();
        }

        NativeMethods.BroadcastEnvironmentChange();

        var selfPath = Environment.ProcessPath;
        var runningFromInstallDir = !string.IsNullOrEmpty(selfPath) &&
            Path.GetFullPath(selfPath).StartsWith(Path.GetFullPath(installDir), StringComparison.OrdinalIgnoreCase);

        if (Directory.Exists(installDir))
        {
            foreach (var file in Directory.GetFiles(installDir))
            {
                if (runningFromInstallDir &&
                    string.Equals(Path.GetFullPath(file), Path.GetFullPath(selfPath!), StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                File.Delete(file);
            }

            if (!runningFromInstallDir)
            {
                Directory.Delete(installDir, recursive: true);
                return false;
            }

            return true;
        }

        return false;
    }

    public static void LaunchApp(bool useWindowsTerminalProfile = true)
    {
        var wtPath = useWindowsTerminalProfile ? FindWindowsTerminalExe() : null;
        if (wtPath is not null)
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = wtPath,
                Arguments = "new-tab -p \"MessengerLoc\"",
                UseShellExecute = true
            });
            return;
        }

        Process.Start(new ProcessStartInfo
        {
            FileName = InstalledExePath,
            WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            UseShellExecute = true
        });
    }

    private static void ExtractPayload(string installDir)
    {
        using var resource = Assembly.GetExecutingAssembly().GetManifestResourceStream("MessengerLoc.Payload")
            ?? throw new InvalidOperationException("В установщике отсутствует встроенный архив MessengerLoc.Payload.");

        using var brotli = new BrotliStream(resource, CompressionMode.Decompress);
        using var reader = new BinaryReader(brotli, Encoding.UTF8);

        var fileCount = reader.ReadInt32();
        for (var i = 0; i < fileCount; i++)
        {
            var relPath = reader.ReadString();
            var byteLength = reader.ReadInt32();
            var data = reader.ReadBytes(byteLength);
            if (data.Length != byteLength)
            {
                throw new EndOfStreamException($"Неожиданный конец архива при распаковке '{relPath}'.");
            }

            string destPath;
            var isFont = string.Equals(Path.GetFileName(relPath), FontFileName, StringComparison.OrdinalIgnoreCase);
            if (isFont)
            {
                var fontsDir = GetUserFontsDirectory();
                Directory.CreateDirectory(fontsDir);
                destPath = Path.Combine(fontsDir, FontFileName);
            }
            else
            {
                var safeRel = relPath.TrimStart('\\', '/').Replace('/', Path.DirectorySeparatorChar);
                destPath = Path.GetFullPath(Path.Combine(installDir, safeRel));
                if (!destPath.StartsWith(Path.GetFullPath(installDir), StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException($"Недопустимый путь в архиве: '{relPath}'.");
                }
            }

            Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
            if (isFont && File.Exists(destPath))
            {
                try
                {
                    File.WriteAllBytes(destPath, data);
                }
                catch (IOException)
                {
                    // Font is already loaded by Windows GDI during upgrade; keep existing copy.
                }
                catch (UnauthorizedAccessException)
                {
                    // Keep existing font copy.
                }
            }
            else
            {
                File.WriteAllBytes(destPath, data);
            }
        }
    }

    private static void CopyUninstaller(string installDir)
    {
        var selfPath = Environment.ProcessPath;
        if (string.IsNullOrEmpty(selfPath) || !File.Exists(selfPath))
        {
            return;
        }

        var dest = Path.Combine(installDir, "uninstall.exe");
        if (!string.Equals(Path.GetFullPath(selfPath), Path.GetFullPath(dest), StringComparison.OrdinalIgnoreCase))
        {
            File.Copy(selfPath, dest, overwrite: true);
        }
    }

    private static string GetUserFontsDirectory() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "Windows", "Fonts");

    private static void RegisterUserFont()
    {
        var fontPath = Path.Combine(GetUserFontsDirectory(), FontFileName);
        if (!File.Exists(fontPath))
        {
            return;
        }

        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(FontsRegKey);
            var existing = key?.GetValue(FontRegName) as string;
            if (string.IsNullOrWhiteSpace(existing) ||
                string.Equals(existing, fontPath, StringComparison.OrdinalIgnoreCase) ||
                !File.Exists(existing))
            {
                key?.SetValue(FontRegName, fontPath, RegistryValueKind.String);
            }
        }
        catch
        {
            // Ignore registry failure cleanly.
        }

        _ = NativeMethods.AddFontResource(fontPath);
        NativeMethods.BroadcastFontChange();
    }

    private static void UnregisterUserFont()
    {
        var fontPath = Path.Combine(GetUserFontsDirectory(), FontFileName);
        if (!File.Exists(fontPath))
        {
            return;
        }

        // Only unregister user-installed CascadiaMono; do not touch system fonts in C:\Windows\Fonts.
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(FontsRegKey, writable: true);
            var registered = key?.GetValue(FontRegName) as string;
            if (string.Equals(registered, fontPath, StringComparison.OrdinalIgnoreCase))
            {
                _ = NativeMethods.RemoveFontResource(fontPath);
                NativeMethods.BroadcastFontChange();
                File.Delete(fontPath);
                if (!File.Exists(fontPath))
                {
                    key?.DeleteValue(FontRegName, throwOnMissingValue: false);
                }
            }
        }
        catch
        {
            // Best-effort cleanup; Windows may keep a font loaded until sign-out.
        }
    }

    private static void ConfigureLegacyConsoleFont(string exePath)
    {
        SetConsoleKeyFont(ConsoleRegSubKey);
        SetConsoleKeyFont(GetExeConsoleSubKey(exePath));
    }

    private static void SetConsoleKeyFont(string subKey)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(subKey);
            if (key is null) return;
            key.SetValue("FaceName", FontFaceName, RegistryValueKind.String);
            key.SetValue("FontFamily", 0x36, RegistryValueKind.DWord); // FF_MODERN | FIXED_PITCH
            key.SetValue("FontSize", 0x00100000, RegistryValueKind.DWord); // 16px height
            key.SetValue("FontWeight", 400, RegistryValueKind.DWord);
            key.SetValue("CodePage", 65001, RegistryValueKind.DWord);
        }
        catch
        {
            // Ignore console registry issues.
        }
    }

    private static void RemoveConsoleFont(string exePath)
    {
        try
        {
            Registry.CurrentUser.DeleteSubKeyTree(ConsoleRegSubKey, throwOnMissingSubKey: false);
            Registry.CurrentUser.DeleteSubKeyTree(GetExeConsoleSubKey(exePath), throwOnMissingSubKey: false);
        }
        catch
        {
            // Best-effort.
        }
    }

    private static string GetExeConsoleSubKey(string exePath) =>
        @"Console\" + exePath.Replace('\\', '_');

    private static bool ConfigureWindowsTerminalProfiles(string exePath, bool removeOnly)
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string[] candidates =
        [
            Path.Combine(localAppData, "Packages", "Microsoft.WindowsTerminal_8wekyb3d8bbwe", "LocalState", "settings.json"),
            Path.Combine(localAppData, "Packages", "Microsoft.WindowsTerminalPreview_8wekyb3d8bbwe", "LocalState", "settings.json"),
            Path.Combine(localAppData, "Microsoft", "Windows Terminal", "settings.json")
        ];

        var configuredAny = false;
        foreach (var path in candidates)
        {
            if (!File.Exists(path)) continue;
            try
            {
                if (PatchWindowsTerminalSettings(path, exePath, removeOnly))
                {
                    configuredAny = true;
                }
            }
            catch
            {
                // Preserve user's settings.json if parsing/writing fails.
            }
        }

        return configuredAny;
    }

    private static bool PatchWindowsTerminalSettings(string settingsPath, string exePath, bool removeOnly)
    {
        var raw = File.ReadAllBytes(settingsPath);
        using var doc = JsonDocument.Parse(raw, new JsonDocumentOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        });

        if (doc.RootElement.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            var wroteProfiles = false;

            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.NameEquals("profiles"))
                {
                    if (prop.Value.ValueKind == JsonValueKind.Object)
                    {
                        wroteProfiles = true;
                        writer.WritePropertyName("profiles");
                        WriteProfilesObject(writer, prop.Value, exePath, removeOnly);
                    }
                    else if (removeOnly)
                    {
                        prop.WriteTo(writer);
                    }
                    // Otherwise replace malformed/non-object profiles with valid profiles object below.
                }
                else
                {
                    prop.WriteTo(writer);
                }
            }

            if (!wroteProfiles && !removeOnly)
            {
                writer.WritePropertyName("profiles");
                writer.WriteStartObject();
                writer.WritePropertyName("list");
                writer.WriteStartArray();
                WriteMessengerLocProfile(writer, exePath);
                writer.WriteEndArray();
                writer.WriteEndObject();
            }

            writer.WriteEndObject();
        }

        File.WriteAllBytes(settingsPath, ms.ToArray());
        return true;
    }

    private static void WriteProfilesObject(Utf8JsonWriter writer, JsonElement profilesObj, string exePath, bool removeOnly)
    {
        writer.WriteStartObject();
        var wroteList = false;

        foreach (var prop in profilesObj.EnumerateObject())
        {
            if (prop.NameEquals("list"))
            {
                if (prop.Value.ValueKind == JsonValueKind.Array)
                {
                    wroteList = true;
                    writer.WritePropertyName("list");
                    writer.WriteStartArray();
                    foreach (var item in prop.Value.EnumerateArray())
                    {
                        if (IsMessengerLocProfile(item))
                        {
                            continue;
                        }

                        item.WriteTo(writer);
                    }

                    if (!removeOnly)
                    {
                        WriteMessengerLocProfile(writer, exePath);
                    }

                    writer.WriteEndArray();
                }
                else if (removeOnly)
                {
                    prop.WriteTo(writer);
                }
            }
            else
            {
                prop.WriteTo(writer);
            }
        }

        if (!wroteList && !removeOnly)
        {
            writer.WritePropertyName("list");
            writer.WriteStartArray();
            WriteMessengerLocProfile(writer, exePath);
            writer.WriteEndArray();
        }

        writer.WriteEndObject();
    }

    private static bool IsMessengerLocProfile(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object) return false;
        if (item.TryGetProperty("guid", out var guidEl) &&
            guidEl.ValueKind == JsonValueKind.String &&
            string.Equals(guidEl.GetString(), WtProfileGuid, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return item.TryGetProperty("name", out var nameEl) &&
               nameEl.ValueKind == JsonValueKind.String &&
               string.Equals(nameEl.GetString(), "MessengerLoc", StringComparison.OrdinalIgnoreCase);
    }

    private static void WriteMessengerLocProfile(Utf8JsonWriter writer, string exePath)
    {
        writer.WriteStartObject();
        writer.WriteString("guid", WtProfileGuid);
        writer.WriteString("name", "MessengerLoc");
        writer.WriteString("commandline", exePath);
        writer.WriteString("startingDirectory", "%USERPROFILE%");
        writer.WriteBoolean("hidden", false);
        writer.WritePropertyName("font");
        writer.WriteStartObject();
        writer.WriteString("face", FontFaceName);
        writer.WriteNumber("size", 11);
        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    private static string? FindWindowsTerminalExe()
    {
        var wtCandidate = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft",
            "WindowsApps",
            "wt.exe");
        return File.Exists(wtCandidate) ? wtCandidate : null;
    }

    private static void AddToUserPath(string installDir)
    {
        using var key = Registry.CurrentUser.CreateSubKey(EnvRegKey);
        if (key is null) return;

        var normalizedInstallDir = installDir.TrimEnd('\\');
        var current = key.GetValue("Path", string.Empty, RegistryValueOptions.DoNotExpandEnvironmentNames) as string ?? string.Empty;
        var parts = current.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        if (parts.Any(p => string.Equals(Environment.ExpandEnvironmentVariables(p).TrimEnd('\\'), normalizedInstallDir, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        parts.Add(installDir);
        key.SetValue("Path", string.Join(';', parts), RegistryValueKind.ExpandString);
    }

    private static void RemoveFromUserPath(string installDir)
    {
        using var key = Registry.CurrentUser.OpenSubKey(EnvRegKey, writable: true);
        if (key is null) return;

        var normalizedInstallDir = installDir.TrimEnd('\\');
        var current = key.GetValue("Path", string.Empty, RegistryValueOptions.DoNotExpandEnvironmentNames) as string ?? string.Empty;
        var filtered = current
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(p => !string.Equals(Environment.ExpandEnvironmentVariables(p).TrimEnd('\\'), normalizedInstallDir, StringComparison.OrdinalIgnoreCase))
            .ToArray();

        if (filtered.Length == 0)
        {
            key.DeleteValue("Path", throwOnMissingValue: false);
        }
        else
        {
            key.SetValue("Path", string.Join(';', filtered), RegistryValueKind.ExpandString);
        }
    }

    private static void CreateShortcuts(bool createDesktopShortcut, string installDir, bool useWtProfile)
    {
        var wtPath = useWtProfile ? FindWindowsTerminalExe() : null;
        var target = wtPath ?? InstalledExePath;
        var args = wtPath is not null ? "new-tab -p \"MessengerLoc\"" : string.Empty;
        var workDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        var startMenuDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Programs),
            "MessengerLoc");
        Directory.CreateDirectory(startMenuDir);

        NativeMethods.CreateShortcut(
            Path.Combine(startMenuDir, "MessengerLoc.lnk"),
            target,
            args,
            workDir,
            "MessengerLoc - P2P LAN Messenger (TUI)",
            InstalledExePath);

        NativeMethods.CreateShortcut(
            Path.Combine(startMenuDir, "Удалить MessengerLoc.lnk"),
            Path.Combine(installDir, "uninstall.exe"),
            "--uninstall",
            installDir,
            "Удалить MessengerLoc",
            Path.Combine(installDir, "uninstall.exe"));

        if (createDesktopShortcut)
        {
            var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            NativeMethods.CreateShortcut(
                Path.Combine(desktop, "MessengerLoc.lnk"),
                target,
                args,
                workDir,
                "MessengerLoc - P2P LAN Messenger (TUI)",
                InstalledExePath);
        }
    }

    private static void RemoveShortcuts()
    {
        var startMenuDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Programs),
            "MessengerLoc");
        try
        {
            if (Directory.Exists(startMenuDir))
            {
                Directory.Delete(startMenuDir, recursive: true);
            }
        }
        catch
        {
            // Best-effort.
        }

        var desktopLink = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            "MessengerLoc.lnk");
        try
        {
            if (File.Exists(desktopLink))
            {
                File.Delete(desktopLink);
            }
        }
        catch
        {
            // Best-effort.
        }
    }

    private static void RegisterUninstallEntry(string installDir, bool installedFont)
    {
        using var key = Registry.CurrentUser.CreateSubKey(UninstallRegKey);
        if (key is null) return;

        key.SetValue("DisplayName", "MessengerLoc (LAN P2P TUI)", RegistryValueKind.String);
        key.SetValue("DisplayVersion", AppVersion, RegistryValueKind.String);
        key.SetValue("Publisher", "MessengerLoc", RegistryValueKind.String);
        key.SetValue("InstallLocation", installDir, RegistryValueKind.String);
        key.SetValue("UninstallString", $"\"{Path.Combine(installDir, "uninstall.exe")}\" --uninstall", RegistryValueKind.String);
        key.SetValue("QuietUninstallString", $"\"{Path.Combine(installDir, "uninstall.exe")}\" --uninstall --silent", RegistryValueKind.String);
        key.SetValue("DisplayIcon", InstalledExePath, RegistryValueKind.String);
        key.SetValue("FontInstalledBySetup", installedFont ? 1 : 0, RegistryValueKind.DWord);
        key.SetValue("NoModify", 1, RegistryValueKind.DWord);
        key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
    }

    private static bool ReadInstalledFontMarker()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(UninstallRegKey);
            return key?.GetValue("FontInstalledBySetup") is int v && v == 1;
        }
        catch
        {
            return false;
        }
    }

    private static void RemoveUninstallEntry()
    {
        try
        {
            Registry.CurrentUser.DeleteSubKeyTree(UninstallRegKey, throwOnMissingSubKey: false);
        }
        catch
        {
            // Best-effort.
        }
    }

    public static void ScheduleSelfCleanup(string installDir)
    {
        try
        {
            var safeDir = installDir.Replace("\"", string.Empty);
            Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c for /l %i in (1,1,15) do (rd /s /q \"{safeDir}\" >nul 2>nul & if not exist \"{safeDir}\" exit 0 & ping -n 2 127.0.0.1 >nul)",
                CreateNoWindow = true,
                UseShellExecute = false
            });
        }
        catch
        {
            // Best-effort.
        }
    }
}
