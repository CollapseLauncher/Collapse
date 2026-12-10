using Hi3Helper.Log;
using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.IO;
// ReSharper disable StringLiteralTypo
// ReSharper disable LoopCanBeConvertedToQuery

namespace Hi3Helper.Data
{
    public class AppInfo
    {
        public int Id { get; internal set; }
        public string Name { get; internal set; }
        public string SteamUrl { get; internal set; }
        public string Manifest { get; internal set; }
        public string GameRoot { get; internal set; }
        public string InstallDir { get; internal set; }
    }

    public static class SteamTool
    {
        // Reference:
        // https://stackoverflow.com/a/67679123
        public static List<AppInfo> GetSteamApps(List<string> steamLibs)
        {
            List<AppInfo> apps = [];
            if (steamLibs == null)
            {
                return apps;
            }

            for (var index = 0; index < steamLibs.Count; index++)
            {
                var lib = steamLibs[index];
                if (string.IsNullOrEmpty(lib))
                {
                    continue;
                }

                try
                {
                    var appMetaDataPath = Path.Combine(lib, "SteamApps");

                    // Lazy enumeration: a missing/inaccessible folder throws during iteration.
                    foreach (var file in Directory.EnumerateFiles(appMetaDataPath, "*.acf"))
                    {
                        AppInfo appInfo;
                        try
                        {
                            appInfo = GetAppInfo(file);
                        }
                        catch (Exception e)
                        {
                            // A bad manifest must not abort the whole scan.
                            Logger.WriteLine($"Failed to read Steam manifest {file}: {e}", LogType.Warning, true);
                            continue;
                        }

                        if (appInfo != null)
                        {
                            apps.Add(appInfo);
                        }
                    }
                }
                catch (Exception e)
                {
                    Logger.WriteLine($"Failed to enumerate Steam manifests in {lib}: {e}", LogType.Warning, true);
                }
            }

        #if DEBUG
            if (apps.Count == 0) Logger.WriteLine("AppInfo on steam cannot be found!");
#endif
            return apps;
        }

        public static AppInfo GetAppInfo(string appMetaFile)
        {
#if DEBUG
            Logger.WriteLine($"Reading .acf Steam file: {appMetaFile}");
#endif

            if (!SteamKeyValuesParser.TryParseFile(appMetaFile, out SteamKeyValues root) || !root.IsObject)
            {
                Logger.WriteLine($"Skipping unreadable Steam manifest: {appMetaFile}", LogType.Warning, true);
                return null;
            }

#if DEBUG
            foreach (SteamKeyValues child in root.Children)
            {
                Logger.WriteLine($"    AppInfo key: {child.Key} val: {child.Value}");
            }
#endif

            var appId      = root.GetValue("appid");
            var name       = root.GetValue("name");
            var installDir = root.GetValue("installdir");

            if (appId == null || name == null || installDir == null || !int.TryParse(appId, out int parsedAppId))
            {
                Logger.WriteLine($"Skipping malformed Steam manifest: {appMetaFile}", LogType.Warning, true);
                return null;
            }

            var path = Path.GetDirectoryName(appMetaFile);
            if (string.IsNullOrEmpty(path))
            {
                Logger.WriteLine($"Skipping Steam manifest with an unresolvable directory: {appMetaFile}", LogType.Warning, true);
                return null;
            }

            var libGameRoot = Path.Combine(path, "common", installDir);

            if (!Directory.Exists(libGameRoot)) return null;

            return new AppInfo
            {
                Id         = parsedAppId,
                Name       = name,
                Manifest   = appMetaFile,
                GameRoot   = libGameRoot,
                InstallDir = installDir,
                SteamUrl   = $"steam://runsteamid/{parsedAppId}"
            };
        }

        public static List<string> GetSteamLibs()
        {
            var          steamPath = GetSteamPath();
            List<string> libraries = [steamPath];

            if (steamPath == null)
            {
                Logger.WriteLine("Steam not found. If you think this is an error report it on our GitHub.", LogType.Error, true);
                return null;
            }

            var listFile = Path.Combine(steamPath, @"steamapps\libraryfolders.vdf");
            if (!SteamKeyValuesParser.TryParseFile(listFile, out SteamKeyValues root) || !root.IsObject)
            {
                Logger.WriteLine("LibraryFolder.vdf not found. If you think this is an error report it on our GitHub.", LogType.Error, true);
                return null;
            }

            // The main Steam directory is listed here too, so de-duplicate by normalized path.
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { NormalizeLibPath(steamPath) };

            foreach (SteamKeyValues library in root.Children)
            {
                var path = library.GetValue("path");
                if (string.IsNullOrEmpty(path))
                {
                    continue;
                }
#if DEBUG
                Logger.WriteLine($"Checking Steam Lib Path: {path}", LogType.Debug, true);
#endif
                if (!Directory.Exists(path))
                {
                    continue;
                }

                if (!seen.Add(NormalizeLibPath(path)))
                {
                    continue;
                }
#if DEBUG
                Logger.WriteLine($"    Path: {path} is exist", LogType.Debug, true);
#endif
                libraries.Add(path);
            }
            return libraries;
        }

        private static string NormalizeLibPath(string path)
        {
            try
            {
                return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return path;
            }
        }

        private static string GetSteamPath()
        {
            object a = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", "C:/Program Files (x86)/Steam");
            if (a == null) return null;
            return !Directory.Exists(a as string) ? null : ((string)a).Replace('\\', '/');
        }
    }
}
