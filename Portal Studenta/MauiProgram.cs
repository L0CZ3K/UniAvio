using Microsoft.Extensions.Logging;
#if WINDOWS
using Microsoft.Maui.LifecycleEvents;
using Portal_Studenta.Platforms.Windows;
#endif
using Portal_Studenta.Services;
using System.Globalization;

namespace Portal_Studenta
{
    public static class MauiProgram
    {
        public static MauiApp CreateMauiApp()
        {
#if WINDOWS
            try
            {
                if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER")))
                {
                    var appDataRoot = !string.IsNullOrEmpty(FileSystem.AppDataDirectory)
                        ? FileSystem.AppDataDirectory
                        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "UniAvio");
                    var userDataFolder = Path.Combine(appDataRoot, "WebView2");
                    Directory.CreateDirectory(userDataFolder);
                    Environment.SetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER", userDataFolder);
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[MauiProgram] WEBVIEW2_USER_DATA_FOLDER setup error: {ex.Message}");
            }
#endif

            var builder = MauiApp.CreateBuilder();
            builder
                .UseMauiApp<App>()
                .ConfigureFonts(fonts =>
                {
                    fonts.AddFont("OpenSans-Regular.ttf", "OpenSansRegular");
                });

#if WINDOWS
            builder.ConfigureLifecycleEvents(events =>
            {
                events.AddWindows(windows =>
                {
                    windows.OnLaunched((_, _) =>
                    {
                        try
                        {
                            WindowsNotificationHelper.Initialize(out _);
                        }
                        catch (Exception ex)
                        {
                            System.Diagnostics.Debug.WriteLine($"[MauiProgram] Windows notification init error: {ex.Message}");
                        }
                    });

                    windows.OnWindowCreated(window =>
                    {
                        try
                        {
                            WindowsNotificationHelper.RegisterMainWindow(window);
                            WindowsNotificationHelper.Initialize(out _);

                            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
                            var windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd);
                            var appWindow = Microsoft.UI.Windowing.AppWindow.GetFromWindowId(windowId);
                            if (appWindow?.Presenter is Microsoft.UI.Windowing.OverlappedPresenter presenter)
                            {
                                presenter.PreferredMinimumWidth = 900;
                                presenter.PreferredMinimumHeight = 600;
                            }
                        }
                        catch (Exception ex)
                        {
                            System.Diagnostics.Debug.WriteLine($"[MauiProgram] OverlappedPresenter error: {ex.Message}");
                        }
                    });
                });
            });
#endif

            builder.Services.AddMauiBlazorWebView();
            builder.Services.AddLocalization();

#if ANDROID
            static void EnsureAndroidWebViewConfigured(Android.Webkit.WebView webView)
            {
                webView.Settings.JavaScriptEnabled = true;
                webView.Settings.DomStorageEnabled = true;
                webView.Settings.AllowFileAccess = false;
                webView.Settings.AllowContentAccess = false;
                webView.Settings.MixedContentMode = Android.Webkit.MixedContentHandling.NeverAllow;
                webView.Settings.SetSupportZoom(false);
                webView.Settings.BuiltInZoomControls = false;
                webView.Settings.DisplayZoomControls = false;
#pragma warning disable CA1422
                webView.Settings.SaveFormData = false;
#pragma warning restore CA1422
                bool isLightMode = Preferences.Default.Get("app_lightmode", false);
                webView.SetBackgroundColor(isLightMode
                    ? new Android.Graphics.Color(0xF2, 0xF2, 0xF7)
                    : new Android.Graphics.Color(0x0B, 0x0E, 0x14));

                Android.Webkit.WebChromeClient? existingClient = OperatingSystem.IsAndroidVersionAtLeast(26)
                    ? webView.WebChromeClient
                    : null;
                if (existingClient is not UniAvioBlazorWebChromeClient)
                {
                    webView.SetWebChromeClient(new UniAvioBlazorWebChromeClient(existingClient));
                }
            }

            Microsoft.AspNetCore.Components.WebView.Maui.BlazorWebViewHandler.BlazorWebViewMapper.AppendToMapping(
                nameof(Microsoft.AspNetCore.Components.WebView.Maui.IBlazorWebView.HostPage),
                (handler, view) =>
                {
                    try
                    {
                        if (handler.PlatformView is Android.Webkit.WebView webView)
                        {
                            EnsureAndroidWebViewConfigured(webView);
                        }
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"[BlazorWebViewHandler] Android HostPage config error: {ex.Message}");
                    }
                });

            Microsoft.AspNetCore.Components.WebView.Maui.BlazorWebViewHandler.BlazorWebViewMapper.AppendToMapping("UniAvioAndroidWebViewCustomizer", (handler, view) =>
            {
                try
                {
                    if (handler.PlatformView is Android.Webkit.WebView webView)
                    {
                        EnsureAndroidWebViewConfigured(webView);
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[BlazorWebViewHandler] config error: {ex.Message}");
                }
            });
#endif

#if IOS || MACCATALYST
            static void EnsureAppleWebViewConfigured(WebKit.WKWebView wkWebView)
            {
                if (wkWebView.ScrollView is { } scrollView)
                {
                    scrollView.ScrollEnabled = false;
                    scrollView.Bounces = false;
                    scrollView.AlwaysBounceHorizontal = false;
                    scrollView.AlwaysBounceVertical = false;
                    scrollView.ShowsHorizontalScrollIndicator = false;
                    scrollView.ShowsVerticalScrollIndicator = false;
                    scrollView.ContentInsetAdjustmentBehavior = UIKit.UIScrollViewContentInsetAdjustmentBehavior.Never;

                    bool isLightMode = Preferences.Default.Get("app_lightmode", false);
                    var bgColor = isLightMode
                        ? UIKit.UIColor.FromRGB(0xF2, 0xF2, 0xF7)
                        : UIKit.UIColor.FromRGB(0x0B, 0x0E, 0x14);
                    wkWebView.Opaque = false;
                    wkWebView.BackgroundColor = bgColor;
                    scrollView.BackgroundColor = bgColor;
                }

                if (wkWebView.UIDelegate is not UniAvioAppleWKUIDelegate)
                {
                    wkWebView.UIDelegate = new UniAvioAppleWKUIDelegate(wkWebView.UIDelegate);
                }
            }

            Microsoft.AspNetCore.Components.WebView.Maui.BlazorWebViewHandler.BlazorWebViewMapper.AppendToMapping(
                nameof(Microsoft.AspNetCore.Components.WebView.Maui.IBlazorWebView.HostPage),
                (handler, view) =>
                {
                    try
                    {
                        if (handler.PlatformView is WebKit.WKWebView wkWebView)
                        {
                            EnsureAppleWebViewConfigured(wkWebView);
                        }
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"[BlazorWebViewHandler] Apple HostPage config error: {ex.Message}");
                    }
                });

            Microsoft.AspNetCore.Components.WebView.Maui.BlazorWebViewHandler.BlazorWebViewMapper.AppendToMapping("UniAvioAppleWebViewCustomizer", (handler, view) =>
            {
                try
                {
                    if (handler.PlatformView is WebKit.WKWebView wkWebView)
                    {
                        EnsureAppleWebViewConfigured(wkWebView);
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[BlazorWebViewHandler] iOS/MacCatalyst config error: {ex.Message}");
                }
            });
#endif

            // Singleton services
            builder.Services.AddSingleton<UniversityService>();
            builder.Services.AddSingleton<FirebaseAuthService>(sp => new FirebaseAuthService(sp.GetRequiredService<UniversityService>()));
            builder.Services.AddSingleton<ScheduleService>();
            builder.Services.AddSingleton<AnnouncementService>();
            builder.Services.AddSingleton<Portal_Studenta.Services.NoteService>();
            builder.Services.AddSingleton<Portal_Studenta.Services.AppState>();
            builder.Services.AddSingleton<UsosAuthService>();
            builder.Services.AddSingleton<UsosApiService>();
            builder.Services.AddSingleton<ProfileService>();
            builder.Services.AddSingleton<FirebaseService>();
            builder.Services.AddSingleton<NotificationService>();
            builder.Services.AddSingleton<CalendarExportService>();
            builder.Services.AddSingleton<GitHubReleaseService>();
            builder.Services.AddSingleton<BackgroundSyncService>();
#if MACCATALYST
            builder.Services.AddSingleton<Portal_Studenta.Platforms.MacCatalyst.MacMenuBarService>();
#endif

#if DEBUG
            builder.Services.AddBlazorWebViewDeveloperTools();
            builder.Logging.AddDebug();
#endif

            return builder.Build();
        }

#if ANDROID
        private sealed class UniAvioBlazorWebChromeClient : Android.Webkit.WebChromeClient
        {
            private readonly Android.Webkit.WebChromeClient? _inner;

            public UniAvioBlazorWebChromeClient(Android.Webkit.WebChromeClient? inner)
            {
                _inner = inner;
            }

            public override void OnPermissionRequest(Android.Webkit.PermissionRequest? request)
            {
                if (request == null)
                {
                    return;
                }

                var resources = request.GetResources();
                bool requestsCamera = resources != null && Array.Exists(
                    resources,
                    r => string.Equals(r, Android.Webkit.PermissionRequest.ResourceVideoCapture, StringComparison.Ordinal));

                if (!requestsCamera || !WebViewPermissionHelper.IsTrustedBlazorOrigin(request.Origin?.Scheme, request.Origin?.Host))
                {
                    request.Deny();
                    return;
                }

                _ = HandleCameraPermissionRequestAsync(request);
            }

            private static async Task HandleCameraPermissionRequestAsync(Android.Webkit.PermissionRequest request)
            {
                try
                {
                    var status = await MainThread.InvokeOnMainThreadAsync(async () =>
                    {
                        var current = await Permissions.CheckStatusAsync<Permissions.Camera>();
                        if (current != PermissionStatus.Granted)
                        {
                            current = await Permissions.RequestAsync<Permissions.Camera>();
                        }
                        return current;
                    });

                    await MainThread.InvokeOnMainThreadAsync(() =>
                    {
                        if (status == PermissionStatus.Granted)
                        {
                            request.Grant(new[] { Android.Webkit.PermissionRequest.ResourceVideoCapture });
                        }
                        else
                        {
                            request.Deny();
                        }
                    });
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[UniAvioBlazorWebChromeClient] Camera permission error: {ex.Message}");
                    try
                    {
                        await MainThread.InvokeOnMainThreadAsync(() => request.Deny());
                    }
                    catch
                    {
                    }
                }
            }

            public override bool OnShowFileChooser(
                Android.Webkit.WebView? webView,
                Android.Webkit.IValueCallback? filePathCallback,
                FileChooserParams? fileChooserParams)
            {
                if (filePathCallback == null)
                {
                    return false;
                }

                bool captureEnabled = fileChooserParams?.IsCaptureEnabled == true;
                if (!captureEnabled && _inner != null)
                {
                    return _inner.OnShowFileChooser(webView, filePathCallback, fileChooserParams);
                }

                bool allowMultiple = fileChooserParams?.Mode == Android.Webkit.ChromeFileChooserMode.OpenMultiple;
                _ = HandleFileChooserAsync(filePathCallback, captureEnabled, allowMultiple);
                return true;
            }

            private static async Task HandleFileChooserAsync(
                Android.Webkit.IValueCallback filePathCallback,
                bool captureEnabled,
                bool allowMultiple)
            {
                try
                {
                    var uris = await MainThread.InvokeOnMainThreadAsync(async () =>
                    {
                        var picked = new List<Android.Net.Uri>();
                        if (captureEnabled)
                        {
                            var camStatus = await Permissions.CheckStatusAsync<Permissions.Camera>();
                            if (camStatus != PermissionStatus.Granted)
                            {
                                camStatus = await Permissions.RequestAsync<Permissions.Camera>();
                            }

                            if (camStatus == PermissionStatus.Granted && MediaPicker.Default.IsCaptureSupported)
                            {
                                var photo = await MediaPicker.Default.CapturePhotoAsync();
                                if (!string.IsNullOrEmpty(photo?.FullPath))
                                {
                                    var uri = Android.Net.Uri.FromFile(new Java.IO.File(photo.FullPath));
                                    if (uri != null)
                                    {
                                        picked.Add(uri);
                                    }
                                }
                            }
                        }
                        else if (allowMultiple)
                        {
                            var files = await FilePicker.Default.PickMultipleAsync();
                            if (files != null)
                            {
                                foreach (var file in files)
                                {
                                    if (!string.IsNullOrEmpty(file?.FullPath))
                                    {
                                        var uri = Android.Net.Uri.FromFile(new Java.IO.File(file.FullPath));
                                        if (uri != null)
                                        {
                                            picked.Add(uri);
                                        }
                                    }
                                }
                            }
                        }
                        else
                        {
                            var file = await FilePicker.Default.PickAsync();
                            if (!string.IsNullOrEmpty(file?.FullPath))
                            {
                                var uri = Android.Net.Uri.FromFile(new Java.IO.File(file.FullPath));
                                if (uri != null)
                                {
                                    picked.Add(uri);
                                }
                            }
                        }

                        return picked.ToArray();
                    });

                    await MainThread.InvokeOnMainThreadAsync(() =>
                    {
                        filePathCallback.OnReceiveValue(uris.Length > 0 ? uris : null);
                    });
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[UniAvioBlazorWebChromeClient] FileChooser error: {ex.Message}");
                    try
                    {
                        await MainThread.InvokeOnMainThreadAsync(() => filePathCallback.OnReceiveValue(null));
                    }
                    catch
                    {
                    }
                }
            }

            public override void OnPermissionRequestCanceled(Android.Webkit.PermissionRequest? request)
            {
                _inner?.OnPermissionRequestCanceled(request);
                base.OnPermissionRequestCanceled(request);
            }

            public override bool OnJsAlert(
                Android.Webkit.WebView? view,
                string? url,
                string? message,
                Android.Webkit.JsResult? result)
                => _inner != null ? _inner.OnJsAlert(view, url, message, result) : base.OnJsAlert(view, url, message, result);

            public override bool OnJsConfirm(
                Android.Webkit.WebView? view,
                string? url,
                string? message,
                Android.Webkit.JsResult? result)
                => _inner != null ? _inner.OnJsConfirm(view, url, message, result) : base.OnJsConfirm(view, url, message, result);

            public override bool OnJsPrompt(
                Android.Webkit.WebView? view,
                string? url,
                string? message,
                string? defaultValue,
                Android.Webkit.JsPromptResult? result)
                => _inner != null ? _inner.OnJsPrompt(view, url, message, defaultValue, result) : base.OnJsPrompt(view, url, message, defaultValue, result);
        }
#endif

#if IOS || MACCATALYST
        private sealed class UniAvioAppleWKUIDelegate : WebKit.WKUIDelegate
        {
            private readonly WebKit.IWKUIDelegate? _inner;

            public UniAvioAppleWKUIDelegate(WebKit.IWKUIDelegate? inner)
            {
                _inner = inner;
            }

            public override void RequestMediaCapturePermission(
                WebKit.WKWebView webView,
                WebKit.WKSecurityOrigin origin,
                WebKit.WKFrameInfo frame,
                WebKit.WKMediaCaptureType type,
                Action<WebKit.WKPermissionDecision> decisionHandler)
            {
                if (decisionHandler == null)
                {
                    return;
                }

                if (WebViewPermissionHelper.IsTrustedBlazorOrigin(origin?.Protocol, origin?.Host)
                    && type == WebKit.WKMediaCaptureType.Camera)
                {
                    decisionHandler(WebKit.WKPermissionDecision.Grant);
                    return;
                }

                decisionHandler(WebKit.WKPermissionDecision.Deny);
            }

            public override WebKit.WKWebView? CreateWebView(
                WebKit.WKWebView webView,
                WebKit.WKWebViewConfiguration configuration,
                WebKit.WKNavigationAction navigationAction,
                WebKit.WKWindowFeatures windowFeatures)
                => _inner != null
                    ? WebKit.WKUIDelegate_Extensions.CreateWebView(_inner, webView, configuration, navigationAction, windowFeatures)
                    : base.CreateWebView(webView, configuration, navigationAction, windowFeatures);

            public override void RunJavaScriptAlertPanel(
                WebKit.WKWebView webView,
                string message,
                WebKit.WKFrameInfo frame,
                Action completionHandler)
            {
                if (_inner != null)
                {
                    WebKit.WKUIDelegate_Extensions.RunJavaScriptAlertPanel(_inner, webView, message, frame, completionHandler);
                    return;
                }

                completionHandler?.Invoke();
            }

            public override void RunJavaScriptConfirmPanel(
                WebKit.WKWebView webView,
                string message,
                WebKit.WKFrameInfo frame,
                Action<bool> completionHandler)
            {
                if (_inner != null)
                {
                    WebKit.WKUIDelegate_Extensions.RunJavaScriptConfirmPanel(_inner, webView, message, frame, completionHandler);
                    return;
                }

                completionHandler?.Invoke(false);
            }
        }
#endif
    }
}
