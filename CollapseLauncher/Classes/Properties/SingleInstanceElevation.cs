using CollapseLauncher.Helper;
using Hi3Helper.Log;
using Hi3Helper.Shared.Region;
using Hi3Helper.Win32.Native.LibraryImport;
using static CollapseLauncher.InnerLauncherConfig;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;

#nullable enable

namespace CollapseLauncher
{
    /// <summary>
    /// Runtime UAC elevation and single-instance activation using a named semaphore.
    ///
    /// - When enabled (<see cref="LauncherConfig.IsSingleInstanceReuseEnabled"/>, on by default), the
    ///   first elevated interactive instance creates the session-local semaphore
    ///   "Local\CollapseLauncher.ElevatedInstance" and listens on it from a background thread.
    /// - A later non-elevated launch opens that semaphore. If it exists, the activation request is
    ///   queued to disk (atomically via a .tmp -> .args rename) and the semaphore is released, waking
    ///   the running elevated instance to bring its window forward and apply any forwarded arguments,
    ///   without triggering another UAC prompt.
    /// - If no elevated instance exists, the launcher re-launches itself with the "runas" verb so the
    ///   UAC prompt is only shown when elevation is actually required.
    /// - Non-interactive helper/updater modes and processes launched directly elevated do not prompt
    ///   redundantly; "Allow multiple instances" is still honored for already-elevated launches.
    /// </summary>
    internal static partial class SingleInstanceElevation
    {
        private const string InstanceSemaphoreName  = @"Local\CollapseLauncher.ElevatedInstance";
        private const string ActivationQueueFolder  = "instance_activation_queue";

        private const uint SemaphoreAllAccess  = 0x001F0003; // SEMAPHORE_ALL_ACCESS
        private const uint SemaphoreOpenAccess = 0x00100002; // SYNCHRONIZE | SEMAPHORE_MODIFY_STATE
        private const uint WaitObject0         = 0x00000000;
        private const uint WaitTimeout         = 0x00000102;
        private const int  ErrorAlreadyExists  = 183;
        private const int  ErrorCancelled      = 1223;
        private const int  AsfwAny             = -1;         // ASFW_ANY

        private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        private static nint    _instanceSemaphoreHandle;
        private static Thread? _listenerThread;
        private static volatile bool _isShuttingDown;

        /// <summary>
        /// Called at the very beginning of <see cref="MainEntryPoint.Main"/> (after InitAppPreset).
        /// Returns true when the current process should continue running.
        /// Returns false when the process should exit (an existing instance was activated, or an
        /// elevated copy has been launched).
        /// </summary>
        internal static bool EnsureSingleInstance(string[] args)
        {
            bool isElevated    = IsProcessElevated();
            bool isInteractive = IsInteractiveLaunch(args);

            // Helper / updater modes keep running elevated in their own process (same as the previous
            // requireAdministrator manifest) and never take part in interactive instance reuse.
            if (!isInteractive)
            {
                if (isElevated)
                {
                    return true;
                }

                RelaunchElevated(args);
                return false;
            }

            bool reuseEnabled = LauncherConfig.IsSingleInstanceReuseEnabled;

            if (isElevated)
            {
                if (!reuseEnabled)
                {
                    return true;
                }

                // Only "Allow multiple instances" controls multi-instance behavior for already-elevated launches.
                return TryRegisterElevatedInstance(LauncherConfig.IsMultipleInstanceEnabled);
            }

            // Non-elevated interactive launch: reuse an existing elevated instance without a UAC prompt.
            if (reuseEnabled && TryActivateExistingInstance(args))
            {
                return false;
            }

            RelaunchElevated(args);
            return false;
        }

        /// <summary>
        /// Releases the instance semaphore before a self-restart so the newly spawned process does
        /// not mistake the shutting-down instance for a running one.
        /// </summary>
        internal static void ReleaseInstanceSemaphore()
        {
            _isShuttingDown = true;

            nint handle = Interlocked.Exchange(ref _instanceSemaphoreHandle, nint.Zero);
            if (handle == nint.Zero)
            {
                return;
            }

            // Signal the listener instead of closing the handle underneath it: closing a handle another
            // thread is blocked on is undefined. The listener sees _isShuttingDown, exits its loop and
            // closes the handle in its own thread.
            ReleaseSemaphore(handle, 1, out _);

            Thread? listener = _listenerThread;
            if (listener != null && listener.IsAlive && listener != Thread.CurrentThread)
            {
                listener.Join(2500);
            }
        }

        internal static bool IsProcessElevated()
        {
            try
            {
                using WindowsIdentity identity  = WindowsIdentity.GetCurrent();
                WindowsPrincipal      principal = new(identity);
                return principal.IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch
            {
                return false;
            }
        }

        private static bool IsInteractiveLaunch(string[] args)
        {
            if (args.Length == 0)
            {
                return true;
            }

            string first = args[0];
            if (first.StartsWith("collapse://", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            string command = first.TrimStart('-', '/').ToLowerInvariant();
            return command switch
            {
                "hi3cacheupdate" or "update" or "elevateupdate" or "takeownership"
                    or "migrate" or "migratebhi3l" or "movesteam" or "generatevelopackmetadata" => false,
                _ => true
            };
        }

        private static bool TryRegisterElevatedInstance(bool allowMultipleInstance)
        {
            nint handle = nint.Zero;
            try
            {
                handle = CreateInstanceSemaphore(out bool createdNew);
                if (handle == nint.Zero)
                {
                    return true;
                }

                if (!createdNew)
                {
                    CloseHandle(handle);
                    handle = nint.Zero;
                    if (allowMultipleInstance)
                    {
                        return true;
                    }

                    // Another elevated instance owns the semaphore: ask it to surface its window and exit.
                    return !TryActivateExistingInstance([]);
                }

                ClearStaleActivationFiles();
                _instanceSemaphoreHandle = handle;

                Thread listenerThread = new(() => ListenerLoop(handle))
                {
                    IsBackground = true,
                    Name         = "CollapseInstanceListener"
                };
                _listenerThread = listenerThread;
                listenerThread.Start();
                return true;
            }
            catch
            {
                if (handle != nint.Zero)
                {
                    CloseHandle(handle);
                }

                // Fail open: continue starting normally rather than leaving the launcher unresponsive.
                return true;
            }
        }

        private static bool TryActivateExistingInstance(string[] args)
        {
            nint handle = OpenSemaphoreW(SemaphoreOpenAccess, false, InstanceSemaphoreName);
            if (handle == nint.Zero)
            {
                return false;
            }

            try
            {
                // Queue the activation file BEFORE releasing the semaphore so the listener never
                // observes a signal without its corresponding file.
                if (!TryEnqueueActivationFile(args))
                {
                    return false;
                }

                // Allow the elevated instance to take the foreground from this short-lived process.
                PInvoke.AllowSetForegroundWindow(AsfwAny);
                return ReleaseSemaphore(handle, 1, out _);
            }
            catch
            {
                return false;
            }
            finally
            {
                CloseHandle(handle);
            }
        }

        private static string ActivationQueueDirectory => Path.Combine(LauncherConfig.AppDataFolder, ActivationQueueFolder);

        private static bool TryEnqueueActivationFile(string[] args)
        {
            try
            {
                string directory = ActivationQueueDirectory;
                Directory.CreateDirectory(directory);

                // Prefix with a sortable UTC timestamp so filename order is FIFO order.
                string baseName = $"{DateTime.UtcNow:yyyyMMddHHmmssfffffff}_{Guid.NewGuid():N}";
                string tmpPath  = Path.Combine(directory, baseName + ".tmp");
                string argPath  = Path.Combine(directory, baseName + ".args");

                File.WriteAllText(tmpPath, EncodeArguments(args), Utf8NoBom);
                File.Move(tmpPath, argPath);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool TryDequeueActivationFile(out string[] activationArgs)
        {
            activationArgs = [];
            try
            {
                string? path = Directory.EnumerateFiles(ActivationQueueDirectory, "*.args")
                                        .OrderBy(static p => p, StringComparer.Ordinal)
                                        .FirstOrDefault();
                if (path == null)
                {
                    return false;
                }

                string content = File.ReadAllText(path, Utf8NoBom);
                try
                {
                    File.Delete(path);
                }
                catch
                {
                    // Already removed; do not block activation.
                }

                activationArgs = DecodeArguments(content);
                return true;
            }
            catch
            {
                return false;
            }
        }

        // Line-based encoding (count on the first line, one Base64-encoded UTF8 argument per line)
        // avoids JSON reflection under NativeAOT/trimming and round-trips quotes/spaces/backslashes exactly.
        private static string EncodeArguments(string[] args)
        {
            IEnumerable<string> lines = new[] { args.Length.ToString(CultureInfo.InvariantCulture) }
                .Concat(args.Select(a => Convert.ToBase64String(Encoding.UTF8.GetBytes(a))));
            return string.Join('\n', lines);
        }

        private static string[] DecodeArguments(string content)
        {
            if (string.IsNullOrEmpty(content))
            {
                return [];
            }

            string[] lines = content.Replace("\r\n", "\n").Split('\n');
            if (!int.TryParse(lines[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int count) || count <= 0)
            {
                return [];
            }

            int available = Math.Min(count, lines.Length - 1);
            List<string> result = new(available);
            for (int i = 0; i < available; i++)
            {
                string line = lines[i + 1].TrimEnd('\r');
                try
                {
                    result.Add(Encoding.UTF8.GetString(Convert.FromBase64String(line)));
                }
                catch (FormatException)
                {
                    return [];
                }
            }

            return result.ToArray();
        }

        private static void ClearStaleActivationFiles()
        {
            try
            {
                string directory = ActivationQueueDirectory;
                if (!Directory.Exists(directory))
                {
                    return;
                }

                foreach (string file in Directory.EnumerateFiles(directory))
                {
                    if (!file.EndsWith(".args", StringComparison.OrdinalIgnoreCase) &&
                        !file.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    try
                    {
                        File.Delete(file);
                    }
                    catch
                    {
                        // Best effort cleanup of leftovers from a previous crashed instance.
                    }
                }
            }
            catch
            {
                // Best effort cleanup.
            }
        }

        private static void ListenerLoop(nint handle)
        {
            try
            {
                while (!_isShuttingDown)
                {
                    uint waitResult = WaitForSingleObject(handle, 1000);
                    if (_isShuttingDown)
                    {
                        break;
                    }

                    if (waitResult == WaitObject0)
                    {
                        if (TryDequeueActivationFile(out string[] activationArgs))
                        {
                            DispatchActivation(activationArgs);
                        }
                    }
                    else if (waitResult != WaitTimeout)
                    {
                        // Unexpected wait failure (e.g. handle closed): stop listening.
                        break;
                    }
                }
            }
            finally
            {
                CloseHandle(handle);
            }
        }

        private static void DispatchActivation(string[] activationArgs)
        {
            try
            {
                // Wait for the main window itself (registered early in MainWindow) rather than m_mainPage,
                // which can stay null for a long time or indefinitely during OOBE first-time setup.
                DateTime deadline = DateTime.UtcNow.AddSeconds(60);
                while (!_isShuttingDown && WindowUtility.CurrentWindow == null && DateTime.UtcNow < deadline)
                {
                    Thread.Sleep(100);
                }

                if (_isShuttingDown)
                {
                    return;
                }

                if (WindowUtility.CurrentWindow is not { } mainWindow || mainWindow.DispatcherQueue is null)
                {
                    Logger.WriteLine("[SingleInstanceElevation] Main window is not ready; activation request was skipped.",
                                     LogType.Warning, true);
                    return;
                }

                mainWindow.DispatcherQueue.TryEnqueue(() =>
                {
                    try
                    {
                        WindowUtility.BringMainWindowToForeground();
                        if (activationArgs.Length > 0)
                        {
                            AppActivation.HandleActivatedArguments(activationArgs);
                        }
                    }
                    catch (Exception ex)
                    {
                        Logger.WriteLine($"[SingleInstanceElevation] Failed to activate the existing instance: {ex}", LogType.Error, true);
                    }
                });
            }
            catch (Exception ex)
            {
                Logger.WriteLine($"[SingleInstanceElevation] Failed to dispatch instance activation: {ex}", LogType.Error, true);
            }
        }

        private static void RelaunchElevated(string[] args)
        {
            try
            {
                string arguments = string.Join(' ', args.Select(QuoteArgument));
                ProcessStartInfo startInfo = new()
                {
                    FileName         = LauncherConfig.AppExecutablePath,
                    WorkingDirectory = LauncherConfig.AppExecutableDir,
                    Arguments        = arguments,
                    UseShellExecute  = true,
                    Verb             = "runas"
                };
                Process.Start(startInfo);
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
            {
                // The user cancelled the UAC prompt; exit quietly.
            }
            catch
            {
                // Elevation is required by the launcher; exit quietly if it cannot be started.
            }
        }

        private static string QuoteArgument(string argument)
        {
            if (argument.Length > 0 && !argument.Any(char.IsWhiteSpace) && !argument.Contains('"'))
            {
                return argument;
            }

            // Standard Windows command-line quoting (CommandLineToArgvW rules):
            // backslashes are only doubled when they precede a double quote or the closing quote.
            StringBuilder builder = new(argument.Length + 2);
            builder.Append('"');
            int backslashCount = 0;
            foreach (char c in argument)
            {
                if (c == '\\')
                {
                    backslashCount++;
                    continue;
                }

                if (c == '"')
                {
                    builder.Append('\\', backslashCount * 2 + 1);
                    builder.Append('"');
                }
                else
                {
                    builder.Append('\\', backslashCount);
                    builder.Append(c);
                }

                backslashCount = 0;
            }

            builder.Append('\\', backslashCount * 2);
            builder.Append('"');
            return builder.ToString();
        }

        private static nint CreateInstanceSemaphore(out bool createdNew)
        {
            createdNew = false;
            nint securityDescriptor = nint.Zero;
            try
            {
                // Restrict access to the current user and Local System only (the elevated and non-elevated
                // processes share the same user SID). Granting GENERIC_ALL to Authenticated Users would let
                // unrelated processes in the same session open and spam the semaphore to steal foreground.
                string? userSid = WindowsIdentity.GetCurrent().User?.Value;
                if (string.IsNullOrWhiteSpace(userSid))
                {
                    return nint.Zero;
                }

                string sddl = $"D:(A;;GA;;;SY)(A;;GA;;;{userSid})";
                if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl, 1, out securityDescriptor, out _))
                {
                    return nint.Zero;
                }

                SECURITY_ATTRIBUTES attributes = new()
                {
                    nLength              = (uint)Marshal.SizeOf<SECURITY_ATTRIBUTES>(),
                    lpSecurityDescriptor = securityDescriptor,
                    bInheritHandle       = 0
                };

                nint handle = CreateSemaphoreExW(ref attributes, 0, int.MaxValue, InstanceSemaphoreName, 0, SemaphoreAllAccess);
                int  lastError = Marshal.GetLastPInvokeError();
                if (handle == nint.Zero)
                {
                    return nint.Zero;
                }

                createdNew = lastError != ErrorAlreadyExists;
                return handle;
            }
            finally
            {
                if (securityDescriptor != nint.Zero)
                {
                    LocalFree(securityDescriptor);
                }
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SECURITY_ATTRIBUTES
        {
            public uint nLength;
            public nint lpSecurityDescriptor;
            public int  bInheritHandle;
        }

        [LibraryImport("advapi32.dll", EntryPoint = "ConvertStringSecurityDescriptorToSecurityDescriptorW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool ConvertStringSecurityDescriptorToSecurityDescriptorW(string stringSecurityDescriptor,
                                                                                       uint   stringSDRevision,
                                                                                       out nint securityDescriptor,
                                                                                       out uint securityDescriptorSize);

        [LibraryImport("kernel32.dll", EntryPoint = "CreateSemaphoreExW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
        private static partial nint CreateSemaphoreExW(ref SECURITY_ATTRIBUTES lpSemaphoreAttributes,
                                                       int lInitialCount,
                                                       int lMaximumCount,
                                                       string? lpName,
                                                       uint dwFlags,
                                                       uint dwDesiredAccess);

        [LibraryImport("kernel32.dll", EntryPoint = "OpenSemaphoreW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
        private static partial nint OpenSemaphoreW(uint dwDesiredAccess,
                                                   [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle,
                                                   string lpName);

        [LibraryImport("kernel32.dll", EntryPoint = "ReleaseSemaphore", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool ReleaseSemaphore(nint hSemaphore, int lReleaseCount, out int lpPreviousCount);

        [LibraryImport("kernel32.dll", EntryPoint = "WaitForSingleObject", SetLastError = true)]
        private static partial uint WaitForSingleObject(nint hHandle, uint dwMilliseconds);

        [LibraryImport("kernel32.dll", EntryPoint = "CloseHandle", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool CloseHandle(nint hObject);

        [LibraryImport("kernel32.dll", EntryPoint = "LocalFree", SetLastError = true)]
        private static partial nint LocalFree(nint hMem);
    }
}
