using Hi3Helper.Log;
using Hi3Helper.SentryHelper;
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

// ReSharper disable MemberCanBePrivate.Global

#nullable enable
namespace CollapseLauncher.Helper
{
    public static class FileUtility
    {
        /// <summary>
        /// Get latest file from a directory given a pattern.
        /// </summary>
        /// <param name="directoryPath">Path to directory you want to get the file from</param>
        /// <param name="searchPattern">Pattern of the file you are looking for (e.g. "*.txt" or "file_*.txt). Default: *.*</param>
        /// <returns>Full path of the new file</returns>
        public static string? GetLatestFile(string directoryPath, string searchPattern = "*.*")
        {
            var directoryInfo = new DirectoryInfo(directoryPath);
            var latestFile = directoryInfo.EnumerateFiles(searchPattern)
                                          .OrderByDescending(f => f.LastWriteTime)
                                          .FirstOrDefault();
            return latestFile?.FullName;
        }

        /// <summary>
        /// Wait for a directory to spawn a new file.
        /// </summary>
        /// <param name="directoryPath">Directory of a path you want to monitor</param>
        /// <param name="timeoutMilliseconds">Time you want to keep waiting for a file to spawn</param>
        /// <param name="token">Cancellation Token to cancel the event operations</param>
        /// <returns>True if a new file is found, and false if it timed out</returns>
        public static async Task<bool> WaitForNewFileAsync(string directoryPath, int timeoutMilliseconds, CancellationToken token)
        {
            var tcs        = new TaskCompletionSource<string>();
            var timeoutCts = new CancellationTokenSource(timeoutMilliseconds);
            var coopCts    = CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token, token);
            var watcher    = new FileSystemWatcher(directoryPath);

            watcher.Filter              =  "*.*";
            watcher.NotifyFilter        =  NotifyFilters.FileName | NotifyFilters.CreationTime;
            watcher.Created             += (_, e) => tcs.TrySetResult(e.FullPath);
            watcher.EnableRaisingEvents =  true;

            await using (coopCts.Token.Register(() => tcs.TrySetCanceled()))
            {
                try
                {
                    await tcs.Task;
                    return true;
                }
                catch (TaskCanceledException)
                {
                    return false;
                }
                finally
                {
                    watcher.Dispose();
                }
            }
        }
        
        /// <summary>
        /// Add a prefix to a filename
        /// </summary>
        /// <param name="filePath">File you want to rename</param>
        /// <param name="prefix">Prefix being added to the file</param>
        /// <param name="overwrite">Overwrite if the target filename+prefix already exist</param>
        /// <returns>True if success, false if fail or target exist while overwrite is false</returns>
        public static bool RenameFileWithPrefix(string filePath, string prefix = "-old", bool overwrite = false)
        {
            try
            {
                if (File.Exists(filePath))
                {
                    var filename  = Path.GetFileNameWithoutExtension(filePath);
                    var extension = Path.GetExtension(filePath);
                    
                    var directory   = Path.GetDirectoryName(filePath);
                    if (directory == null)
                    {
                        throw new NullReferenceException("[FileUtility::RenameFileWithPrefix] Directory is null!");
                    }

                    var newFilePath = Path.Combine(directory, $"{filename}{prefix}{extension}");
                    
                    if (File.Exists(newFilePath))
                    {
                        if (overwrite) File.Delete(newFilePath);
                        else
                        {
                            Logger.WriteLine($"[FileUtility::RenameFileWithPrefix] Target file {newFilePath} exist " +
                                         $"while overwrite is disabled!", LogType.Warning, true);
                            return false;
                        }
                    }
                    
                    File.Move(filePath, newFilePath);

                    return true;
                }
            }
            catch (Exception ex)
            {
                SentryHelper.ExceptionHandler(ex, SentryHelper.ExceptionType.UnhandledOther);
                Logger.WriteLine($"[FileUtility::RenameFileWithPrefix] Failed to rename file {filePath}!\r\n{ex}",
                             LogType.Error, true);
            }
            return false;
        }

        public static int GetFileStreamBufferSize(this long fileSize)
            => fileSize switch
               {
                   // 128 KiB
                   <= 128 << 10 => 4 << 10,
                   // 1 MiB
                   <= 1 << 20 => 64 << 10,
                   // 32 MiB
                   <= 32 << 20 => 128 << 10,
                   // 100 MiB
                   <= 100 << 20 => 512 << 10,
                   _ => 1 << 20
               };

        public static int GetFileStreamBufferSize(this int fileSize) => GetFileStreamBufferSize((long)fileSize);

        public static int GetFileStreamBufferSize(this ulong fileSize)
            => fileSize switch
               {
                   // 128 KiB
                   <= 128 << 10 => 4 << 10,
                   // 1 MiB
                   <= 1 << 20 => 64 << 10,
                   // 32 MiB
                   <= 32 << 20 => 128 << 10,
                   // 100 MiB
                   <= 100 << 20 => 512 << 10,
                   _            => 1 << 20
               };

        public static int GetFileStreamBufferSize(this uint fileSize) => GetFileStreamBufferSize((ulong)fileSize);

        public static string GetFullyQualifiedPath(string fileOrDirPath)
        {
            ReadOnlySpan<char> key           = fileOrDirPath.TrimEnd("\\/");
            Span<char>         normalizedKey = stackalloc char[fileOrDirPath.Length];

            key.Replace(normalizedKey, '/', '\\');

            if (Path.IsPathFullyQualified(normalizedKey))
            {
                return normalizedKey.ToString();
            }

            // Try to normalize path if not qualified.
            ReadOnlySpan<char> pathKey           = normalizedKey;
            string             currentWorkingDir = Directory.GetCurrentDirectory();
            if (normalizedKey.StartsWith('\\')) // Root absolute path
            {
                ReadOnlySpan<char> rootDrive = Path.GetPathRoot(currentWorkingDir);
                pathKey = Path.Join(rootDrive, pathKey);
            }
            else // Join relative path
            {
                pathKey = Path.Join(currentWorkingDir, pathKey);
            }

            return pathKey.ToString();
        }

        public static IEnumerable<string> EnumerateDirectoryRecursive(string dir)
        {
            foreach (string dirChild in Directory.EnumerateDirectories(dir))
            {
                yield return dirChild;

                foreach (string dirDirChild in EnumerateDirectoryRecursive(dirChild))
                {
                    yield return dirDirChild;
                }
            }
        }

        public static bool IsFileExistOrSymbolicLinkResolved(
            string filePath,
            [NotNullWhen(true)]
            out string? resolvedPath,
            [NotNullWhen(false)]
            out Exception? exception)
        {
            string filePathToCheck = filePath;
            Unsafe.SkipInit(out resolvedPath);
            Unsafe.SkipInit(out exception);

            while (true)
            {
                try
                {
                    FileInfo fileInfo = new(filePathToCheck);
                    FileInfo? fileInfoSymLink = fileInfo is { Exists: true, LinkTarget: { } linkTarget }
                        ? new FileInfo(linkTarget)
                        : null;

                    // -- Recursively check until we get the actual file path.
                    if (fileInfoSymLink is not null)
                    {
                        filePathToCheck = fileInfoSymLink.FullName;
                        continue;
                    }

                    // -- If it's an actual file and does exist, return true. Otherwise, false.
                    if (!fileInfo.Exists)
                    {
                        exception = new FileNotFoundException("Source file does not exist.");
                        return false;
                    }

                    resolvedPath = fileInfo.FullName;
                    return true;
                }
                catch (Exception e)
                {
                    exception = e;
                    return false;
                }
            }
        }
    }
}