using CollapseLauncher.Helper.Update;
using Hi3Helper.Log;
using Microsoft.Win32;
using Microsoft.Windows.AppLifecycle;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Windows.ApplicationModel.Activation;
using static CollapseLauncher.InnerLauncherConfig;
using static Hi3Helper.Shared.Region.LauncherConfig;
// ReSharper disable GrammarMistakeInComment

namespace CollapseLauncher
{
    public static partial class AppActivation
    {
        [GeneratedRegex("""[\"].+?[\"]|[^ ]+""", RegexOptions.NonBacktracking, 10000)]
        internal static partial Regex MatchDoubleOrEscapedQuote();

        public static void Enable()
        {
            AppInstance.GetCurrent().Activated += App_Activated;

            const string protocolName = "collapse";
            RegistryKey  reg          = Registry.ClassesRoot.OpenSubKey(protocolName + @"\shell\open\command", true);

            if (reg != null)
            {
                if ((string)reg.GetValue("") == $"\"{AppExecutablePath}\" %1")
                {
                    Logger.WriteLine("The protocol is already activated.");
                    return;
                }
            }

            Logger.WriteLine("Protocol does not exist or paths are different. Activating protocol...");

            Registry.ClassesRoot.DeleteSubKeyTree(protocolName, false);

            RegistryKey protocol = Registry.ClassesRoot.CreateSubKey(protocolName, true);

            protocol.SetValue("", "CollapseLauncher protocol");
            protocol.SetValue("URL Protocol", "");
            protocol.SetValue("Version", LauncherUpdateHelper.LauncherCurrentVersionString);

            RegistryKey command = protocol.CreateSubKey(@"shell\open\command", true);

            command.SetValue("", $"\"{AppExecutablePath}\" %1");
        }

        private static void App_Activated(object sender, AppActivationArguments e)
        {
            if (IsMultipleInstanceEnabled)
                return;
            if (e.Kind != ExtendedActivationKind.Launch)
                return;
            if (e.Data == null)
                return;

            var args = e.Data as ILaunchActivatedEventArgs;

            // Matches anything that is between two \" or " and anything that is not a space.
            IEnumerable<string> splitArgs = MatchDoubleOrEscapedQuote()
                .Matches(args!.Arguments)
                .Select(x => x.Value.Trim('"'));

            HandleActivatedArguments(splitArgs.Skip(1).ToArray());
        }

        /// <summary>
        /// Parses and applies activation arguments (already split, excluding the executable path)
        /// coming either from AppInstance redirection or from an activation forwarded by a later
        /// process. Callers handle the IsMultipleInstanceEnabled policy.
        /// </summary>
        internal static void HandleActivatedArguments(string[] args)
        {
            ArgumentParser.ResetRootCommand();
            m_arguments = new Arguments();

            ArgumentParser.ParseArguments(args);

            if (m_arguments.StartGame != null)
            {
                m_mainPage?.OpenAppActivation();
            }
        }

        public static bool DecideRedirection()
        {
            AppActivationArguments args = AppInstance.GetCurrent().GetActivatedEventArgs();
            AppInstance keyInstance = AppInstance.FindOrRegisterForKey(m_appMode.ToString());

            if (keyInstance.IsCurrent || IsMultipleInstanceEnabled)
            {
                return false;
            }

            keyInstance.RedirectActivationToAsync(args).GetAwaiter().GetResult();
            return true;
        }

        public static void Disable()
        {
            AppInstance.GetCurrent().Activated -= App_Activated;
        }
    }
}
