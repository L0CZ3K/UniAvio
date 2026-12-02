#if IOS || MACCATALYST
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Maui.ApplicationModel;
using Microsoft.Maui.Graphics;
using Microsoft.Maui.Storage;
using Portal_Studenta.Services;
#endif

namespace Portal_Studenta
{
    public partial class MainPage : ContentPage
    {
#if IOS || MACCATALYST
        private AppState? _appState;
#endif
#if WINDOWS
        private Microsoft.Web.WebView2.Core.CoreWebView2? _coreWebView2;
#endif

        public MainPage()
        {
            InitializeComponent();
#if WINDOWS
            blazorWebView.BlazorWebViewInitialized += OnBlazorWebViewInitialized;
            Unloaded += OnWindowsMainPageUnloaded;
#endif
#if IOS || MACCATALYST
            ApplyAppleBackground(Preferences.Default.Get("app_lightmode", false));
            Loaded += OnMainPageLoaded;
            Unloaded += OnMainPageUnloaded;
#endif
        }

#if IOS || MACCATALYST
        private void OnMainPageLoaded(object? sender, EventArgs e)
        {
            var resolved = Handler?.MauiContext?.Services.GetService<AppState>();
            if (resolved != null && !ReferenceEquals(_appState, resolved))
            {
                if (_appState != null)
                {
                    _appState.OnChange -= OnAppStateChanged;
                }
                _appState = resolved;
                _appState.OnChange += OnAppStateChanged;
            }

            ApplyAppleBackground(_appState?.IsLightMode ?? Preferences.Default.Get("app_lightmode", false));
        }

        private void OnMainPageUnloaded(object? sender, EventArgs e)
        {
            if (_appState != null)
            {
                _appState.OnChange -= OnAppStateChanged;
                _appState = null;
            }
        }

        private void OnAppStateChanged()
        {
            var isLightMode = _appState?.IsLightMode ?? Preferences.Default.Get("app_lightmode", false);
            MainThread.BeginInvokeOnMainThread(() => ApplyAppleBackground(isLightMode));
        }

        private void ApplyAppleBackground(bool isLightMode)
        {
            try
            {
                BackgroundColor = isLightMode ? Color.FromArgb("#F2F2F7") : Color.FromArgb("#0B0E14");

                if (blazorWebView?.Handler?.PlatformView is WebKit.WKWebView wkWebView)
                {
                    var uiColor = isLightMode
                        ? UIKit.UIColor.FromRGB(0xF2, 0xF2, 0xF7)
                        : UIKit.UIColor.FromRGB(0x0B, 0x0E, 0x14);
                    wkWebView.Opaque = false;
                    wkWebView.BackgroundColor = uiColor;
                    if (wkWebView.ScrollView is { } scrollView)
                    {
                        scrollView.BackgroundColor = uiColor;
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[MainPage] Apple theme background error: {ex.Message}");
            }
        }
#endif

#if WINDOWS
        private void OnBlazorWebViewInitialized(object? sender, Microsoft.AspNetCore.Components.WebView.BlazorWebViewInitializedEventArgs e)
        {
            try
            {
                var coreWebView2 = e.WebView?.CoreWebView2;
                if (coreWebView2 == null)
                {
                    return;
                }

                var settings = coreWebView2.Settings;
                if (settings != null)
                {
                    settings.AreDefaultContextMenusEnabled = false;
                    settings.IsSwipeNavigationEnabled = false;
                    settings.IsZoomControlEnabled = false;
                    settings.AreBrowserAcceleratorKeysEnabled = false;
#if !DEBUG
                    settings.AreDevToolsEnabled = false;
#endif
                }

                if (!ReferenceEquals(_coreWebView2, coreWebView2))
                {
                    if (_coreWebView2 != null)
                    {
                        _coreWebView2.PermissionRequested -= OnCoreWebView2PermissionRequested;
                    }
                    _coreWebView2 = coreWebView2;
                    _coreWebView2.PermissionRequested += OnCoreWebView2PermissionRequested;
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[MainPage] CoreWebView2 config error: {ex.Message}");
            }
        }

        private void OnWindowsMainPageUnloaded(object? sender, EventArgs e)
        {
            blazorWebView.BlazorWebViewInitialized -= OnBlazorWebViewInitialized;
            if (_coreWebView2 != null)
            {
                _coreWebView2.PermissionRequested -= OnCoreWebView2PermissionRequested;
                _coreWebView2 = null;
            }
        }

        private static void OnCoreWebView2PermissionRequested(
            Microsoft.Web.WebView2.Core.CoreWebView2 sender,
            Microsoft.Web.WebView2.Core.CoreWebView2PermissionRequestedEventArgs args)
        {
            if (args.PermissionKind == Microsoft.Web.WebView2.Core.CoreWebView2PermissionKind.Camera
                && Portal_Studenta.Services.WebViewPermissionHelper.IsTrustedBlazorOrigin(args.Uri))
            {
                args.State = Microsoft.Web.WebView2.Core.CoreWebView2PermissionState.Allow;
                args.Handled = true;
            }
        }
#endif
    }
}
