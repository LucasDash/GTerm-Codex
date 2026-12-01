using GTerm.Extensions;
using GTerm.Listeners;
using Microsoft.Win32;
using Spectre.Console;
using System.Diagnostics;
using System.Runtime.InteropServices;
using VdfParser;

namespace GTerm
{
    internal class GmodInterop
    {
        private const string GMOD_ID = "4000";
        private static readonly string[] WineGmodExecutables = ["gmod_win64.exe", "gmod.exe"];
        private static string? TargetRoot;

        private static string[] TargetExecutables => OperatingSystem.IsWindows()
            ? ["srcds_console_win64.exe", "srcds_win64.exe", "srcds_console.exe", "srcds.exe", "bin/win64/gmod.exe", "gmod.exe"]
            : ["srcds_run", "srcds", "gmod", "bin/win64/gmod.exe", "gmod.exe", "gmod_win64.exe"];

        private static bool IsTargetExecutable(string? executable, string root)
        {
            if (executable == null) return false;
            StringComparison comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            return TargetExecutables.Any(name => Path.GetFullPath(Path.Combine(root, name)).Equals(executable, comparison));
        }

        private static string? GetWineGmodExecutablePath(Process process)
        {
            if (OperatingSystem.IsWindows()) return null;

            try
            {
                string processName = process.ProcessName;
                string[] executableNames = WineGmodExecutables
                    .Where(name => string.Equals(name, processName, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(Path.GetFileNameWithoutExtension(name), processName, StringComparison.OrdinalIgnoreCase))
                    .ToArray();
                if (executableNames.Length == 0 && !string.Equals(processName, "gmod", StringComparison.OrdinalIgnoreCase))
                    return null;

                string? workingDirectory = process.GetWorkingDirectory();
                if (string.IsNullOrWhiteSpace(workingDirectory)) return null;
                if (executableNames.Length == 0) executableNames = WineGmodExecutables;

                string[] directories =
                [
                    workingDirectory,
                    Path.Combine(workingDirectory, "bin", "win64"),
                    Path.Combine(workingDirectory, "win64"),
                    Path.Combine(workingDirectory, "bin"),
                ];

                foreach (string directory in directories)
                foreach (string name in executableNames)
                {
                    string candidate = Path.Combine(directory, name);
                    if (File.Exists(candidate)) return Path.GetFullPath(candidate);
                }
            }
            catch (Exception ex)
            {
                LocalLogger.WriteLine($"Could not resolve Wine GMod process {process.Id}: ", ex.Message);
            }

            return null;
        }

        private static string? GetNativeGmodExecutablePath(Process process)
        {
            if (OperatingSystem.IsWindows()) return null;

            try
            {
                string? executablePath = process.GetExecutablePath();
                if (string.IsNullOrWhiteSpace(executablePath)) return null;

                string executableName = Path.GetFileName(executablePath);
                bool isNativeExecutable = OperatingSystem.IsMacOS()
                    ? executableName is "gmod" or "hl2_osx" or "srcds" or "srcds_run"
                    : executableName is "gmod" or "hl2_linux" or "srcds" or "srcds_linux" or "srcds_run";

                return isNativeExecutable ? Path.GetFullPath(executablePath) : null;
            }
            catch (Exception ex)
            {
                LocalLogger.WriteLine($"Could not resolve native GMod process {process.Id}: ", ex.Message);
                return null;
            }
        }

        private static bool IsWineGmodProcess(Process process)
            => GetNativeGmodExecutablePath(process) == null && GetWineGmodExecutablePath(process) != null;

        private static string? GetGmodExecutablePath(Process process)
        {
            string? nativePath = GetNativeGmodExecutablePath(process);
            if (nativePath != null) return nativePath;

            return GetWineGmodExecutablePath(process) ?? process.GetExecutablePath();
        }

        private static Process? SelectPrimaryProcess(IEnumerable<Process> candidates)
        {
            Process[] processes = candidates.ToArray();
            if (processes.Length == 0) return null;

            Process? primary = null;
            if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux())
            {
                HashSet<int> candidateIds = processes.Select(process => process.Id).ToHashSet();
                foreach (Process process in processes)
                {
                    using Process? parent = process.GetParent();
                    if (parent == null || !candidateIds.Contains(parent.Id))
                    {
                        primary = process;
                        break;
                    }
                }
            }

            primary ??= processes[0];
            foreach (Process process in processes)
                if (!ReferenceEquals(process, primary)) process.Dispose();

            return primary;
        }

        private static Process? GetGmodProcess()
        {
            if (TargetRoot == null)
            {
                Process? namedProcess = SelectPrimaryProcess(Process.GetProcessesByName("gmod"));
                if (namedProcess != null) return namedProcess;

                if (!OperatingSystem.IsWindows())
                {
                    List<Process> wineProcesses = [];
                    foreach (Process process in Process.GetProcesses())
                    {
                        if (IsWineGmodProcess(process)) wineProcesses.Add(process);
                        else process.Dispose();
                    }

                    return SelectPrimaryProcess(wineProcesses);
                }

                return null;
            }

            string[] names = ["srcds_console_win64", "srcds_win64", "srcds_console", "srcds", "gmod", "gmod_win64", "gmod.exe"];
            foreach (string name in names)
            {
                List<Process> matching = [];
                foreach (Process process in Process.GetProcessesByName(name))
                {
                    if (IsTargetExecutable(GetGmodExecutablePath(process), TargetRoot)) matching.Add(process);
                    else process.Dispose();
                }

                Process? selected = SelectPrimaryProcess(matching);
                if (selected != null) return selected;
            }

            return null;
        }

        /// <summary>Select an explicitly managed server root. Invalid explicit roots never fall back to Steam.</summary>
        internal static void ConfigureTargetRoot(string? root)
        {
            // Older release bundles used an empty string for automatic detection.
            if (root == null || root.Length == 0) { TargetRoot = null; return; }
            if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root))
                throw new ArgumentException("GmodRoot must be an absolute dedicated-server root.");
            string fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            if (!File.Exists(Path.Combine(fullPath, "garrysmod", "lua", "includes", "init.lua")))
                throw new ArgumentException("GmodRoot must contain garrysmod/lua/includes/init.lua.");
            TargetRoot = fullPath;
        }

        /// <summary>
        /// Whether Garry's Mod is running at all. Distinguishes "not launched" from "launched but the
        /// GTerm module has not connected yet", which need different advice.
        /// </summary>
        internal static bool IsGmodRunning()
        {
            using Process? process = GetGmodProcess();
            return process != null;
        }

        /// <summary>Verify the actual named-pipe server against the selected GMod installation.</summary>
        internal static bool IsExpectedGmodProcess(uint processId)
        {
            if (processId == 0 || processId > int.MaxValue) return false;
            try
            {
                using Process process = Process.GetProcessById((int)processId);
                if (process.HasExited) return false;

                // An explicit root can intentionally host multiple GMod processes.
                // Accept any exact supported executable from that installation.
                if (TargetRoot != null)
                    return IsTargetExecutable(GetGmodExecutablePath(process), TargetRoot);

                // Automatic detection has no trusted root, so accept only the selected
                // top-level game process and reject same-image Chromium subprocesses.
                using Process? selected = GetGmodProcess();
                return selected?.Id == process.Id;
            }
            catch (ArgumentException) { return false; }
            catch (InvalidOperationException) { return false; }
            catch (System.ComponentModel.Win32Exception) { return false; }
        }

        private static bool TryGetSteamVDFPath(out string vdfPath)
        {
            try
            {
                if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                {
                    string? steamInstallPath = steamInstallPath = Registry.GetValue(@"HKEY_CLASSES_ROOT\steamlink\Shell\Open\Command", null, null) as string;
                    if (string.IsNullOrWhiteSpace(steamInstallPath))
                    {
                        steamInstallPath = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
                        vdfPath = Path.Combine(steamInstallPath, "Steam/steamapps/libraryfolders.vdf");
                        if (!File.Exists(vdfPath))
                        {
                            steamInstallPath = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
                            vdfPath = Path.Combine(steamInstallPath, "Steam/steamapps/libraryfolders.vdf");
                            return File.Exists(vdfPath);
                        }

                        return true;
                    }
                    else
                    {
                        steamInstallPath = Path.GetDirectoryName(steamInstallPath.Split('-').First().Replace("\"", string.Empty));
                        if (steamInstallPath == null)
                        {
                            vdfPath = "?";
                            return false;
                        }

                        vdfPath = Path.Combine(steamInstallPath, "steamapps/libraryfolders.vdf");
                        return File.Exists(vdfPath);
                    }

                }
                else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
                {
                    string? homeDir = Environment.GetEnvironmentVariable("HOME");
                    if (homeDir != null)
                    {
                        vdfPath = Path.Join(homeDir, "/Library/Application Support/Steam/steamapps/libraryfolders.vdf");
                        return File.Exists(vdfPath);
                    }
                }
                else
                {
                    string? homeDir = Environment.GetEnvironmentVariable("HOME");
                    if (homeDir != null)
                    {
                        vdfPath = Path.Join(homeDir, "/.steam/steam/steamapps/libraryfolders.vdf");
                        if (!File.Exists(vdfPath))
                        {
                            vdfPath = Path.Join(homeDir, "/.local/share/Steam/steamapps/libraryfolders.vdf");
                            if (!File.Exists(vdfPath))
                            {
                                // flatpak
                                vdfPath = Path.Join(homeDir, "/.var/app/com.valvesoftware.Steam/.local/share/Steam/steamapps/libraryfolders.vdf");
                            }
                        }

                        return File.Exists(vdfPath);
                    }
                }
            }
            catch {}

            vdfPath = "?";
            return false;
        }

        private static bool IsGmodRunningWithProton()
        {
            // Proton is a Linux-only concept
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Linux)) return false;

            if (!TryGetSteamVDFPath(out string vdfPath)) return false;

            try
            {
                // config.vdf lives in the Steam root, which is the parent of the steamapps folder
                string? steamAppsDir = Path.GetDirectoryName(vdfPath);
                string? steamRoot = steamAppsDir != null ? Path.GetDirectoryName(steamAppsDir) : null;
                if (steamRoot == null) return false;

                string configPath = Path.Combine(steamRoot, "config/config.vdf");
                if (!File.Exists(configPath)) return false;

                using FileStream configFile = File.OpenRead(configPath);
                VdfDeserializer deserializer = new();
                dynamic config = deserializer.Deserialize(configFile);
                dynamic? compatMapping = config?.InstallConfigStore?.Software?.Valve?.Steam?.CompatToolMapping;
                if (compatMapping == null) return false;

                // A per-game mapping (keyed by the gmod app id) always wins over the global
                // default mapping (keyed by "0").
                string? appTool = null;
                string? defaultTool = null;
                foreach (dynamic kv in compatMapping)
                {
                    if (kv.Key == GMOD_ID) appTool = kv.Value?.name as string;
                    else if (kv.Key == "0") defaultTool = kv.Value?.name as string;
                }

                string? tool = !string.IsNullOrWhiteSpace(appTool) ? appTool : defaultTool;

                // A Steam Linux Runtime (sniper/soldier) entry still runs the native Linux
                // binaries, so only treat an explicit Proton tool as Proton.
                return !string.IsNullOrWhiteSpace(tool)
                    && tool.Contains("proton", StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception ex)
            {
                LocalLogger.WriteLine("Could not determine Proton usage for Garry's Mod: ", ex.Message);
                return false;
            }
        }

        internal static bool TryGetGmodPath(out string gmodPath, bool toBin = true)
        {
            try
            {
                if (TargetRoot != null)
                {
                    if (!File.Exists(Path.Combine(TargetRoot, "garrysmod", "lua", "includes", "init.lua")))
                    {
                        gmodPath = string.Empty;
                        return false;
                    }
                    if (!toBin) { gmodPath = TargetRoot; return true; }
                    foreach (string name in TargetExecutables)
                    {
                        string candidate = Path.Combine(TargetRoot, name);
                        if (File.Exists(candidate)) { gmodPath = candidate; return true; }
                    }
                    gmodPath = string.Empty;
                    return false;
                }
                // push this in priority
                // fallback for installations from steamcmd and other weird things
                // this will require gmod restart
                using Process? gmodProcess = GetGmodProcess();
                if (gmodProcess != null)
                {
                    string? path = GetGmodExecutablePath(gmodProcess)?.Replace('\\', '/');
                    if (path != null)
                    {
                        if (toBin)
                        {
                            gmodPath = path;
                            return true;
                        }

                        string? installRoot = FindGmodRoot(path);
                        if (installRoot != null)
                        {
                            gmodPath = installRoot;
                            return true;
                        }
                    }
                }

                if (TryGetSteamVDFPath(out string steamLibsDescFilePath))
                {
                    FileStream libDescFile = File.OpenRead(steamLibsDescFilePath);
                    VdfDeserializer deserializer = new();
                    dynamic result = deserializer.Deserialize(libDescFile);
                    foreach (dynamic kv in result.libraryfolders)
                    {
                        if (!int.TryParse(kv.Key, out int _)) continue; // dont take things that arent steam libs
                        LocalLogger.WriteLine("Found Steam game library at :", kv.Value.path);

                        foreach (dynamic appKv in kv.Value.apps)
                        {
                            if (appKv.Key != GMOD_ID) continue;

                            gmodPath = Path.Combine(kv.Value.path, "steamapps/common/GarrysMod");

                            if (toBin)
                            {
                                string gmodPathDir = gmodPath;
                                if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows) || IsGmodRunningWithProton())
                                    gmodPath = FirstExistingPath(gmodPathDir, "bin/win64/gmod.exe", "gmod.exe", "hl2.exe");
                                else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
                                    gmodPath = Path.Combine(gmodPathDir, "hl2_osx");
                                else
                                    gmodPath = FirstExistingPath(gmodPathDir, "linux64/gmod", "linux64/srcds", "hl2_linux", "srcds");
                            }

                            return true;
                        }
                    }
                }

                LocalLogger.WriteLine("Could not find Gmod directory: Maybe it's not installed or installed via steamcmd?");
                gmodPath = string.Empty;
                return false;
            }
            catch (Exception ex)
            {
                LocalLogger.WriteLine("Could not find Gmod directory: ", ex.Message);
                gmodPath = string.Empty;
                return false;
            }
        }

        private static string FirstExistingPath(string baseDir, params string[] candidates)
        {
            foreach (string candidate in candidates)
            {
                string path = Path.Combine(baseDir, candidate);
                if (File.Exists(path))
                    return path;
            }

            return Path.Combine(baseDir, candidates[^1]);
        }

        private static string? FindGmodRoot(string executablePath)
        {
            DirectoryInfo? directory = new FileInfo(executablePath).Directory;
            while (directory != null)
            {
                if (File.Exists(Path.Combine(directory.FullName, "garrysmod", "lua", "includes", "init.lua")))
                    return directory.FullName;

                directory = directory.Parent;
            }

            return null;
        }

        private static string GetBinaryFileName(bool isX64, string? installRoot = null)
        {
            string moduleName = "gmsv_gterm_";
            using Process? runningGmod = GetGmodProcess();
            bool runningNativeGmod = runningGmod != null && GetNativeGmodExecutablePath(runningGmod) != null;
            bool runningUnderWine = !runningNativeGmod && runningGmod != null && IsWineGmodProcess(runningGmod);
            bool windowsClientAtRoot = installRoot != null &&
                (File.Exists(Path.Combine(installRoot, "bin", "win64", "gmod.exe")) ||
                 File.Exists(Path.Combine(installRoot, "bin", "gmod.exe")) ||
                 File.Exists(Path.Combine(installRoot, "gmod.exe")) ||
                 File.Exists(Path.Combine(installRoot, "gmod_win64.exe")));
            bool preferWindowsClient = !runningNativeGmod &&
                (IsGmodRunningWithProton() || runningUnderWine || windowsClientAtRoot);
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows) || preferWindowsClient)
            {
                moduleName += isX64 ? "win64" : "win32";
            }
            else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            {
                // that's always x64
                moduleName += "osx64";
            }
            else
            {
                moduleName += isX64 ? "linux64" : "linux";
            }

            moduleName += ".dll";

            return moduleName;
        }

        private static async Task<byte[]> DownloadFileAsync(string url)
        {
            using HttpClient client = new();
            HttpResponseMessage response = await client.GetAsync(url);
            response.EnsureSuccessStatusCode();

            return await response.Content.ReadAsByteArrayAsync();
        }

        private static async Task WriteModuleAsync(string path, byte[] content)
        {
            string stalePath = path + ".old";
            try
            {
                if (File.Exists(stalePath))
                    File.Delete(stalePath);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }

            string newPath = path + ".new";
            await File.WriteAllBytesAsync(newPath, content);

            try
            {
                File.Move(newPath, path, true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                File.Move(path, stalePath, true);
                File.Move(newPath, path);
            }
        }

        private static async Task<bool> InstallBinary(bool isX64, string luaBinPath, ModuleRealm realm, bool skipUpdate, string installRoot)
        {
            string moduleName = GetBinaryFileName(isX64, installRoot);
            string targetModuleFilePath = Path.Combine(luaBinPath, realm == ModuleRealm.Client ?moduleName.Replace("gmsv_", "gmcl_") : moduleName);
            bool exists = File.Exists(targetModuleFilePath);
            if (exists && skipUpdate) return false;

            string moduleUrl = $"https://raw.githubusercontent.com/Earu/GTerm/master/prebuilt-bins/{moduleName}";
            byte[] content = await DownloadFileAsync(moduleUrl);
            if (exists)
            {
                byte[] current = await File.ReadAllBytesAsync(targetModuleFilePath);
                if (content.AsSpan().SequenceEqual(current))
                    return false;
            }

            await WriteModuleAsync(targetModuleFilePath, content);
            LocalLogger.WriteLine(exists ? $"Updated {targetModuleFilePath}" : $"Installed {targetModuleFilePath}");

            return true;
        }

        private static bool[] GetModuleArchitectures()
            => RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? [true] : [true, false];

        internal static async Task<(bool, bool)> InstallGTerm(Config config)
        {
            bool modifiedGameFiles = false;
            bool success = false;

            if (TargetRoot != null)
            {
                LocalLogger.WriteLine("Explicit server root: automatic module and game-file installation is disabled.");
                return (true, false);
            }

            if (!TryGetGmodPath(out string baseGmodPath, false)) return (success, modifiedGameFiles);

            try
            {
                LocalLogger.WriteLine("Installing gterm");
                string luaPath = Path.Combine(baseGmodPath, "garrysmod/lua");
                string luaBinPath = Path.Combine(luaPath, "bin");

                if (!config.SkipModule)
                {
                    if (!Directory.Exists(luaBinPath))
                    {
                        Directory.CreateDirectory(luaBinPath);
                        modifiedGameFiles = true;
                    }

                    foreach (bool isX64 in GetModuleArchitectures())
                    {
                        try
                        {
                            if (await InstallBinary(isX64, luaBinPath, config.ModuleRealm, config.SkipModuleUpdate, baseGmodPath))
                                modifiedGameFiles = true;
                        }
                        catch (Exception ex)
                        {
                            LocalLogger.WriteLine($"Could not install {GetBinaryFileName(isX64, baseGmodPath)}: ", ex.Message);
                        }
                    }
                }

                string menuInitFilePath = Path.Combine(luaPath, "menu/menu.lua");
                if (!config.SkipGameFiles && !File.ReadAllText(menuInitFilePath).Contains("gterm", StringComparison.CurrentCulture))
                {
                    File.AppendAllText(menuInitFilePath, "\nrequire(\"gterm\")\n");
                    modifiedGameFiles = true;
                }

                if (modifiedGameFiles)
                {
                    LocalLogger.WriteLine("Installation complete!");

                    using (Process? runningGmod = GetGmodProcess())
                    {
                        if (runningGmod != null)
                            AnsiConsole.MarkupLine("[white on red]Garry's Mod needs to be restarted for GTerm to work properly.[/]");
                    }
                }

                success = true;
            }
            catch (Exception ex)
            {
                LocalLogger.WriteLine("Could not install gterm: ", ex.Message);
                AnsiConsole.MarkupLine("[white on red]Could not install gterm![/]");
            }

            return (success, modifiedGameFiles);
        }

        private static bool ConsoleEventCallback(int eventType)
        {
            if (eventType == 2)
                GmodProcess?.Kill();

            return false;
        }

        // Keeps it from getting garbage collected
        private static Win32Extensions.ConsoleEventDelegate? handler;
        private static Process? GmodProcess;

        /// <summary>
        /// Launches gmod in textmode
        /// </summary>
        /// <returns></returns>
        internal static bool StartGmod(ModuleTransportKind moduleTransport, int modulePort)
        {
            if (!TryGetGmodPath(out string gmodBinPath)) return false;

            ProcessStartInfo startInfo = new()
            {
                Arguments = "-textmode",
                FileName = gmodBinPath,
                CreateNoWindow = true,
                UseShellExecute = false,
                WindowStyle = ProcessWindowStyle.Hidden,
            };
            startInfo.Environment["GTERM_MODULE_TRANSPORT"] = moduleTransport switch
            {
                ModuleTransportKind.WindowsNamedPipe => "windows_named_pipe",
                _ => "tcp",
            };
            startInfo.Environment["GTERM_MODULE_PORT"] = modulePort.ToString(System.Globalization.CultureInfo.InvariantCulture);
            GmodProcess = Process.Start(startInfo);

            if (GmodProcess == null) return false;

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) {
                // this makes sure gmod gets killed when GTerm is closed
                handler = new Win32Extensions.ConsoleEventDelegate(ConsoleEventCallback);
                Win32Extensions.SetConsoleCtrlHandler(handler, true);

                Win32Extensions.ShowWindow(GmodProcess.MainWindowHandle, Win32Extensions.SW_HIDE);
                Timer visibityTimer = new(timer =>
                {
                    if (GmodProcess.HasExited)
                    {
                        (timer as Timer)?.Dispose();
                        Environment.Exit(GmodProcess.ExitCode);
                        return;
                    }

                    if (Win32Extensions.IsWindowVisible(GmodProcess.MainWindowHandle))
                        Win32Extensions.ShowWindow(GmodProcess.MainWindowHandle, Win32Extensions.SW_HIDE);
                });

                visibityTimer.Change(0, 100);
            }

            return true;
        }
    }
}
