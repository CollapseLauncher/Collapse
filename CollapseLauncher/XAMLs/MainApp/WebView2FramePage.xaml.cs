using CollapseLauncher.Helper;
using Hi3Helper.Log;
using Hi3Helper.SentryHelper;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using Microsoft.Web.WebView2.Core;
using System;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Threading.Tasks;
using static Hi3Helper.Shared.Region.LauncherConfig;
// ReSharper disable RedundantExtendsListEntry
// ReSharper disable PartialTypeWithSinglePart
// ReSharper disable StringLiteralTypo

#nullable enable
namespace CollapseLauncher
{
    public sealed partial class WebView2FramePage : Page, IDisposable
    {
        public static  Uri? WebView2URL { get; set; }

        private bool      _disposed;
        private WebView2? _webView2Runtime;

        public WebView2FramePage()
        {
            if (string.IsNullOrWhiteSpace(WebView2URL?.ToString()))
                throw new ArgumentNullException(nameof(WebView2URL), "WebView2URL cannot be null or empty.");
            
            InitializeComponent();
            _ = SpawnWebView2Panel(WebView2URL);
        }
        
        ~WebView2FramePage()
        {
            Dispose();
        }

        private async Task SpawnWebView2Panel(Uri url)
        {
            try
            {
                // Set WebView2 user data folder.
                // Note: Since we unnotice the changes introduced by Microsoft, the WebView2 runtime runs on top of the
                //       "AppExecutableDir\CollapseLauncher.exe.WebView2" directory by default starting from v1.8.
                //       This causes the previous directory that we decided, "AppGameFolder\_webView2" went ignored.
                //
                //       And so, in-order to avoid users to get its user data reset, we decided to first check whether the
                //       default directory "AppExecutableDir\CollapseLauncher.exe.WebView2" exists. If not, then we went back
                //       to the location we were supposed to.
                string webViewUserDataDir = Path.Combine(AppExecutableDir, $"{AppExecutableName}.WebView2");
                if (!Directory.Exists(webViewUserDataDir))
                {
                    // Going back to our previous directory location.
                    webViewUserDataDir = Path.Combine(AppGameFolder, "_webView2");
                }

                Environment.SetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER", webViewUserDataDir); // Set by EnvVar as fallback (for good measure)

                // >= v1.8 version introduced this. Now requires to set the user data dir into CoreWebView2Environment
                CoreWebView2Environment env = await CoreWebView2Environment
                   .CreateWithOptionsAsync(null,
                                           webViewUserDataDir,
                                           options: null);
                
                _webView2Runtime = new WebView2
                {
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    VerticalAlignment   = VerticalAlignment.Stretch
                };
            
                _webView2Runtime.CoreWebView2Initialized += WebView2Window_CoreWebView2Initialized;
                _webView2Runtime.NavigationStarting      += WebView2Window_PageLoading;
                _webView2Runtime.NavigationCompleted     += WebView2Window_PageLoaded;
                
                WebViewWindowTitle.Text = Locale.Current.Lang?._MainPage?.Initializing;
                
                await _webView2Runtime.EnsureCoreWebView2Async(env);
                
                WebView2WindowContainer.Children.Clear();
                WebView2WindowContainer.Children.Add(_webView2Runtime);

                WebView2Panel.Visibility  = Visibility.Visible;
                WebView2Panel.Translation = new Vector3(0, 0, 32);

                SetWebView2Bindings();
                _webView2Runtime.Source = url;

                ChangeTitleDragArea.Change(DragAreaTemplate.Full);
            }
            catch (Exception ex)
            {
                SentryHelper.ExceptionHandler(ex, SentryHelper.ExceptionType.UnhandledOther);
                Logger.WriteLine($"Error while initialize WebView2. Open it to browser instead!\r\n{ex}", LogType.Error, true);
                OpenInExternalBrowser(WebView2URL?.ToString());
                
                SpawnWebView2.SpawnWebView2Window(null, Content);
            }
        }

        private void SetWebView2Bindings()
        {
            BindingOperations.SetBinding(WebView2BackBtn, IsEnabledProperty, new Binding
            {
                Source              = _webView2Runtime,
                Path                = new PropertyPath("CanGoBack"),
                Mode                = BindingMode.OneWay,
                UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged
            });
            BindingOperations.SetBinding(WebView2ForwardBtn, IsEnabledProperty, new Binding
            {
                Source              = _webView2Runtime,
                Path                = new PropertyPath("CanGoForward"),
                Mode                = BindingMode.OneWay,
                UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged
            });
            BindingOperations.SetBinding(WebView2URLBox, TextBox.TextProperty, new Binding
            {
                Source              = _webView2Runtime,
                Path                = new PropertyPath("Source"),
                Mode                = BindingMode.OneWay,
                UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged
            });
        }

        private static void OpenInExternalBrowser(string? uri)
        {
            if (string.IsNullOrWhiteSpace(uri)) return;
            
            new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    UseShellExecute = true,
                    FileName        = uri
                }
            }.Start();
        }

        private void CoreWebView2_DocumentTitleChanged(CoreWebView2 sender, object args) => WebViewWindowTitle.Text = sender.DocumentTitle;
        private void WebView2Window_CoreWebView2Initialized(WebView2 sender, CoreWebView2InitializedEventArgs args)
        {
            try
            {
                sender.CoreWebView2.DocumentTitleChanged += CoreWebView2_DocumentTitleChanged;
            }
            catch (Exception ex)
            {
                SentryHelper.ExceptionHandler(ex, SentryHelper.ExceptionType.UnhandledOther);
                if (ex is NotSupportedException nsEx)
                {
                    Logger.WriteLine($"Half-baked NativeAOT Bug (nice MSFT!) :) https://github.com/MicrosoftEdge/WebView2Feedback/issues/4783\r\n{nsEx}", LogType.Error, true);
                }
            }
        }
        private void WebView2Window_PageLoaded(WebView2 sender, CoreWebView2NavigationCompletedEventArgs args) => WebView2LoadingStatus.IsIndeterminate = false;
        private void WebView2Window_PageLoading(WebView2 sender, CoreWebView2NavigationStartingEventArgs args) => WebView2LoadingStatus.IsIndeterminate = true;
        private void WebView2BackBtn_Click(object sender, RoutedEventArgs e) => _webView2Runtime?.GoBack();
        private void WebView2ForwardBtn_Click(object sender, RoutedEventArgs e) => _webView2Runtime?.GoForward();
        private void WebView2ReloadBtn_Click(object sender, RoutedEventArgs e) => _webView2Runtime?.Reload();
        private void WebView2OpenExternalBtn_Click(object sender, RoutedEventArgs e) => OpenInExternalBrowser(_webView2Runtime?.Source.ToString());
        private void WebView2CloseBtn_Click(object sender, RoutedEventArgs e) => SpawnWebView2.SpawnWebView2Window(null, Content);

        private void WebView2Unload(object sender, RoutedEventArgs e)
        {
            ChangeTitleDragArea.Change(DragAreaTemplate.Default);
            WebView2Panel.Visibility  = Visibility.Collapsed;
            WebView2Panel.Translation = default;

            Dispose();
        }

        public void Dispose()
        {
            if (_disposed) return;
            
            if (_webView2Runtime != null)
            {
                _webView2Runtime.Visibility = Visibility.Collapsed;
            
                _webView2Runtime.CoreWebView2Initialized -= WebView2Window_CoreWebView2Initialized;
                _webView2Runtime.NavigationStarting      -= WebView2Window_PageLoading;
                _webView2Runtime.NavigationCompleted     -= WebView2Window_PageLoaded;
            }
            
            _webView2Runtime?.Close();
            _webView2Runtime = null;
            _disposed        = true;
            GC.SuppressFinalize(this);
        }
    }
}
