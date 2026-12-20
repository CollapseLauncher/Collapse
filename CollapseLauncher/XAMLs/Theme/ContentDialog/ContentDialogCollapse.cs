using CollapseLauncher.Extension;
using CollapseLauncher.Helper;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using NColor = Windows.UI.Color;
// ReSharper disable PartialTypeWithSinglePart

namespace CollapseLauncher.XAMLs.Theme.ContentDialog
{
    public enum ContentDialogTheme { Informational, Warning, Error, Success }

    public partial class ContentDialogCollapse : Microsoft.UI.Xaml.Controls.ContentDialog
    {
        private string             ThemeTitleGlyph { get; }
        private ContentDialogTheme Theme           { get; }
        public ContentDialogCollapse()
            : this(ContentDialogTheme.Warning) { }

        public ContentDialogCollapse(ContentDialogTheme theme = ContentDialogTheme.Warning)
        {
            Theme = theme;
            NColor titleColor = (Theme switch
            {
                ContentDialogTheme.Success => UIElementExtensions.GetApplicationResource<SolidColorBrush>("SystemFillColorSuccessBrush"),
                ContentDialogTheme.Warning => UIElementExtensions.GetApplicationResource<SolidColorBrush>("SystemFillColorCautionBrush"),
                ContentDialogTheme.Error => UIElementExtensions.GetApplicationResource<SolidColorBrush>("SystemFillColorCriticalBrush"),
                _ => UIElementExtensions.GetApplicationResource<SolidColorBrush>("SystemFillColorAttentionBrush")
            }).Color;
            titleColor.A                                                                          = 255;
            UIElementExtensions.GetApplicationResource<SolidColorBrush>("DialogTitleBrush").Color = titleColor;

            ThemeTitleGlyph = Theme switch
            {
                ContentDialogTheme.Success => "",
                ContentDialogTheme.Warning => "",
                ContentDialogTheme.Error => "",
                _ => ""
            };

            Loaded += OnLoadedOnce;
        }

        private void OnLoadedOnce(object sender, RoutedEventArgs args)
        {
            Loaded -= OnLoadedOnce;
            if (Locale.Current.Lang?.LanguageID is not { Length: > 0 }) return;

            this.BindProperty(FrameworkElement.LanguageProperty, Locale.Current, "Lang.LanguageID");
        }

        public new IAsyncOperation<ContentDialogResult> ShowAsync()
            => ShowAsync(ContentDialogPlacement.Popup);

        private new IAsyncOperation<ContentDialogResult> ShowAsync(
            // ReSharper disable once UnusedParameter.Local
            ContentDialogPlacement placement)
        {
            if (Title is not string titleString || Theme == ContentDialogTheme.Informational)
            {
                return base.ShowAsync();
            }

            Grid titleStack = UIElementExtensions.CreateIconTextGrid(
                                                                     text: titleString,
                                                                     iconGlyph: ThemeTitleGlyph,
                                                                     iconSize: 20,
                                                                     iconFontFamily: "FontAwesomeSolid"
                                                                    ).WithPadding(-8d, 0d, 0d, 0d);
            Title = titleStack;
            return base.ShowAsync();
        }
    }
}
