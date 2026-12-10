using Hi3Helper.Log;
using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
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

    public static partial class SteamTool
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

        [GeneratedRegex("""
                        \s*"(?<key>\w+)"\s+"(?<val>.*)"
                        """, RegexOptions.NonBacktracking)]
        public static partial Regex GetAppInfoKeyValueMatch();

        public static AppInfo GetAppInfo(string appMetaFile)
        {
            var                        fileDataLines = File.ReadAllLines(appMetaFile!);
            Dictionary<string, string> dic           = new(StringComparer.OrdinalIgnoreCase);

#if DEBUG
            Logger.WriteLine($"Reading .acf Steam file: {appMetaFile}");
#endif

            foreach (var line in fileDataLines)
            {
                var match = GetAppInfoKeyValueMatch().Match(line);
                if (!match.Success)
                {
                    continue;
                }

                var key = match.Groups["key"].Value;
                var val = match.Groups["val"].Value;
#if DEBUG
                Logger.WriteLine($"    AppInfo key: {key} val: {val}");
#endif
                dic[key] = val;
            }

            if (dic.Keys.Count <= 0)
            {
                return null;
            }

            // Skip a truncated or malformed .acf instead of throwing.
            if (!dic.TryGetValue("appid", out var appId)           ||
                !dic.TryGetValue("name", out var name)             ||
                !dic.TryGetValue("installDir", out var installDir) ||
                !int.TryParse(appId, out int parsedAppId))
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

        [GeneratedRegex("""(?<path>\w:\\\\.*)""", RegexOptions.NonBacktracking)]
        public static partial Regex GetLibraryPathMatch();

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
            if (!File.Exists(listFile))
            {
                Logger.WriteLine("LibraryFolder.vdf not found. If you think this is an error report it on our GitHub.", LogType.Error, true);
                return null;
            }

            var lines = File.ReadAllLines(listFile);
            foreach (var line in lines)
            {
                var match = GetLibraryPathMatch().Match(line);
                if (!match.Success)
                {
                    continue;
                }

                var path = match.Groups["path"].Value.Replace(@"\\", @"\");
#if DEBUG
                Logger.WriteLine($"Checking Steam Lib Path: {path}", LogType.Debug, true);
#endif
                if (!Directory.Exists(path))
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

        private static string GetSteamPath()
        {
            object a = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", "C:/Program Files (x86)/Steam");
            if (a == null) return null;
            return !Directory.Exists(a as string) ? null : ((string)a).Replace('\\', '/');
        }
    }
}
