using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Text;

namespace FlotsamModMenuSetup
{
    /// <summary>
    /// One-file installer for the Flotsam Mod Menu (BepInEx 5.4.23.6 + FlotsamModMenu.dll).
    ///
    ///   FlotsamModMenu-Setup.exe                       interactive install (finds the game, asks if needed)
    ///   FlotsamModMenu-Setup.exe --silent "C:\path"    install into that game folder without prompts
    ///   FlotsamModMenu-Setup.exe --uninstall           remove the plugin (keeps BepInEx for other mods)
    ///   FlotsamModMenu-Setup.exe --uninstall --silent "C:\path"
    /// </summary>
    internal static class Program
    {
        private const string PluginFolder = "BepInEx\\plugins\\FlotsamModMenu";
        private const string OldPluginFolder = "BepInEx\\plugins\\FlotsamAllResources";
        private const string ConfigFile = "BepInEx\\config\\wyld.flotsam.modmenu.cfg";
        private const string OldConfigFile = "BepInEx\\config\\wyld.flotsam.allresources.cfg";

        private static int Main(string[] args)
        {
            Console.OutputEncoding = Encoding.UTF8;
            Console.Title = "Flotsam Mod Menu Setup";

            bool silent = false;
            bool uninstall = false;
            string explicitDir = null;
            bool relaunchedElevated = false;

            foreach (string raw in args)
            {
                string arg = raw.Trim();
                if (string.Equals(arg, "--silent", StringComparison.OrdinalIgnoreCase))
                {
                    silent = true;
                }
                else if (string.Equals(arg, "--uninstall", StringComparison.OrdinalIgnoreCase))
                {
                    uninstall = true;
                }
                else if (string.Equals(arg, "--elevated", StringComparison.OrdinalIgnoreCase))
                {
                    relaunchedElevated = true;
                }
                else if (arg.Length > 0)
                {
                    explicitDir = arg.Trim('"');
                }
            }

            try
            {
                return Run(silent, uninstall, explicitDir, relaunchedElevated);
            }
            catch (Exception e)
            {
                Console.WriteLine();
                Console.WriteLine("ERROR: " + e.Message);
                if (!silent)
                {
                    WaitForEnter();
                }
                return 1;
            }
        }

        private static int Run(bool silent, bool uninstall, string explicitDir, bool relaunchedElevated)
        {
            Console.WriteLine("Flotsam Mod Menu Setup 2.0.0");
            Console.WriteLine("============================");
            Console.WriteLine();

            if (!silent)
            {
                Console.WriteLine("This installs BepInEx 5.4.23.6 and the Flotsam Mod Menu plugin");
                Console.WriteLine("into your Flotsam game folder.");
                Console.WriteLine();
            }

            string gameDir = FindGameDir(explicitDir, silent);
            if (gameDir == null)
            {
                Console.WriteLine("Could not find Flotsam.exe. Installation cancelled.");
                if (!silent)
                {
                    WaitForEnter();
                }
                return 1;
            }

            Console.WriteLine("Game folder: " + gameDir);
            Console.WriteLine();

            if (IsGameRunning())
            {
                Console.WriteLine("Flotsam is running. Close the game first, then run this installer again.");
                if (!silent)
                {
                    WaitForEnter();
                }
                return 1;
            }

            if (!uninstall && !CanWrite(gameDir))
            {
                if (!relaunchedElevated)
                {
                    Console.WriteLine("Need administrator rights to write to this folder. Asking for permission...");
                    if (RelaunchElevated(silent, uninstall, gameDir))
                    {
                        return 0;
                    }
                }
                Console.WriteLine("No write access to the game folder. Right-click the EXE and choose 'Run as administrator'.");
                if (!silent)
                {
                    WaitForEnter();
                }
                return 1;
            }

            if (uninstall)
            {
                Uninstall(gameDir);
            }
            else
            {
                Install(gameDir);
            }

            if (!silent)
            {
                WaitForEnter();
            }
            return 0;
        }

        private static string FindGameDir(string explicitDir, bool silent)
        {
            if (!string.IsNullOrEmpty(explicitDir))
            {
                string dir = Path.GetFullPath(explicitDir);
                return File.Exists(Path.Combine(dir, "Flotsam.exe")) ? dir : null;
            }

            string[] candidates =
            {
                @"C:\Program Files\Epic Games\Flotsam",
                @"C:\Program Files (x86)\Epic Games\Flotsam",
                @"C:\Program Files (x86)\Steam\steamapps\common\Flotsam",
                @"C:\Program Files\Steam\steamapps\common\Flotsam",
                @"D:\Steam\steamapps\common\Flotsam",
                @"D:\SteamLibrary\steamapps\common\Flotsam",
                @"E:\Steam\steamapps\common\Flotsam",
                @"E:\SteamLibrary\steamapps\common\Flotsam",
            };

            foreach (string candidate in candidates)
            {
                if (File.Exists(Path.Combine(candidate, "Flotsam.exe")))
                {
                    return candidate;
                }
            }

            if (silent)
            {
                return null;
            }

            Console.WriteLine("Flotsam was not found in the usual folders.");
            for (int attempt = 0; attempt < 5; attempt++)
            {
                Console.Write("Paste the Flotsam folder (the one with Flotsam.exe), or press Enter to cancel: ");
                string line = Console.ReadLine();
                if (string.IsNullOrWhiteSpace(line))
                {
                    return null;
                }
                string dir = line.Trim().Trim('"');
                if (File.Exists(Path.Combine(dir, "Flotsam.exe")))
                {
                    return Path.GetFullPath(dir);
                }
                Console.WriteLine("Flotsam.exe is not in that folder. Try again.");
            }
            return null;
        }

        private static bool IsGameRunning()
        {
            try
            {
                return Process.GetProcessesByName("Flotsam").Length > 0;
            }
            catch
            {
                return false;
            }
        }

        private static bool CanWrite(string dir)
        {
            string probe = Path.Combine(dir, ".flotsam-setup-write-test");
            try
            {
                using (FileStream stream = File.Create(probe))
                {
                    stream.WriteByte(0);
                }
                File.Delete(probe);
                return true;
            }
            catch
            {
                try
                {
                    if (File.Exists(probe))
                    {
                        File.Delete(probe);
                    }
                }
                catch
                {
                    // ignore
                }
                return false;
            }
        }

        private static bool RelaunchElevated(bool silent, bool uninstall, string gameDir)
        {
            string exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe))
            {
                return false;
            }

            string arguments = (uninstall ? "--uninstall " : string.Empty) + "--silent --elevated \"" + gameDir + "\"";
            try
            {
                ProcessStartInfo info = new ProcessStartInfo
                {
                    FileName = exe,
                    Arguments = arguments,
                    UseShellExecute = true,
                    Verb = "runas",
                };
                Process.Start(info);
                return true;
            }
            catch (Exception e)
            {
                Console.WriteLine("Could not get administrator rights: " + e.Message);
                return false;
            }
        }

        private static void Install(string gameDir)
        {
            Console.WriteLine("Installing BepInEx and Flotsam Mod Menu...");

            Assembly assembly = Assembly.GetExecutingAssembly();
            using (Stream payload = assembly.GetManifestResourceStream("payload.zip"))
            {
                if (payload == null)
                {
                    throw new InvalidOperationException("Installer payload is missing.");
                }

                // Extract every file into the game folder, replacing older copies.
                using (ZipArchive archive = new ZipArchive(payload, ZipArchiveMode.Read))
                {
                    int files = 0;
                    foreach (ZipArchiveEntry entry in archive.Entries)
                    {
                        string name = entry.FullName.Replace('/', '\\').TrimStart('\\');
                        if (name.Length == 0)
                        {
                            continue;
                        }
                        string destination = Path.GetFullPath(Path.Combine(gameDir, name));
                        string root = Path.GetFullPath(gameDir);
                        if (!destination.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                        {
                            throw new InvalidOperationException("Unsafe path in installer payload: " + entry.FullName);
                        }

                        if (name.EndsWith("\\", StringComparison.Ordinal))
                        {
                            Directory.CreateDirectory(destination);
                            continue;
                        }

                        Directory.CreateDirectory(Path.GetDirectoryName(destination));
                        entry.ExtractToFile(destination, overwrite: true);
                        files++;
                    }
                    Console.WriteLine($"Copied {files} file(s).");
                }
            }

            // Remove the older all-resources plugin so it cannot clash with the mod menu.
            string oldPlugin = Path.Combine(gameDir, OldPluginFolder);
            if (Directory.Exists(oldPlugin))
            {
                Directory.Delete(oldPlugin, recursive: true);
                Console.WriteLine("Removed old plugin: " + OldPluginFolder);
            }
            string oldConfig = Path.Combine(gameDir, OldConfigFile);
            if (File.Exists(oldConfig))
            {
                File.Delete(oldConfig);
            }

            Console.WriteLine();
            Console.WriteLine("Installed:");
            Console.WriteLine("  " + Path.Combine(gameDir, "winhttp.dll"));
            Console.WriteLine("  " + Path.Combine(gameDir, "BepInEx"));
            Console.WriteLine("  " + Path.Combine(gameDir, PluginFolder, "FlotsamModMenu.dll"));
            Console.WriteLine();
            Console.WriteLine("Start Flotsam and load a save. Hotkeys: F1 item menu, F2 max build size,");
            Console.WriteLine("F3 finish research, F4 perfect health and happiness.");
        }

        private static void Uninstall(string gameDir)
        {
            string plugin = Path.Combine(gameDir, PluginFolder);
            if (Directory.Exists(plugin))
            {
                Directory.Delete(plugin, recursive: true);
                Console.WriteLine("Removed " + PluginFolder);
            }
            else
            {
                Console.WriteLine("Plugin folder not found: " + PluginFolder);
            }

            string config = Path.Combine(gameDir, ConfigFile);
            if (File.Exists(config))
            {
                File.Delete(config);
                Console.WriteLine("Removed " + ConfigFile);
            }

            Console.WriteLine();
            Console.WriteLine("Flotsam Mod Menu is removed. BepInEx itself is left in place so other mods keep working.");
            Console.WriteLine("To remove BepInEx too, delete winhttp.dll, doorstop_config.ini, .doorstop_version and the BepInEx folder.");
        }

        private static void WaitForEnter()
        {
            Console.WriteLine();
            Console.Write("Press Enter to close...");
            Console.ReadLine();
        }
    }
}
