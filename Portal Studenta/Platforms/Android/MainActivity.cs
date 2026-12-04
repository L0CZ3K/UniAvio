using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Views;
using AndroidX.Activity;
using AndroidX.Core.View;
using Microsoft.Maui.Storage;

namespace Portal_Studenta
{
    [Activity(
        Theme = "@style/Maui.SplashTheme",
        MainLauncher = true,
        LaunchMode = LaunchMode.SingleTask,
        WindowSoftInputMode = SoftInput.AdjustResize,
        ConfigurationChanges = ConfigChanges.ScreenSize | ConfigChanges.Orientation | ConfigChanges.UiMode | ConfigChanges.ScreenLayout | ConfigChanges.SmallestScreenSize | ConfigChanges.Density)]
    public class MainActivity : MauiAppCompatActivity
    {
        private Portal_Studenta.Services.AppState? _appState;
        private UniAvioBackPressedCallback? _backPressedCallback;
        private bool? _lastAppliedLightMode;

        protected override void OnCreate(Bundle? savedInstanceState)
        {
            base.OnCreate(savedInstanceState);

            if (Window != null)
            {
                WindowCompat.SetDecorFitsSystemWindows(Window, false);
            }

            var contentView = Window?.DecorView?.FindViewById(Android.Resource.Id.Content);
            if (contentView != null)
            {
                ViewCompat.SetOnApplyWindowInsetsListener(contentView, new EdgeToEdgeInsetsListener());
                ViewCompat.RequestApplyInsets(contentView);
            }

            ApplySystemBarTheme(Preferences.Default.Get("app_lightmode", false));

            _appState = IPlatformApplication.Current?.Services.GetService<Portal_Studenta.Services.AppState>();
            if (_appState != null)
            {
                _appState.OnChange += OnAppStateChanged;
                ApplySystemBarTheme(_appState.IsLightMode);
            }

            _backPressedCallback = new UniAvioBackPressedCallback(this);
            OnBackPressedDispatcher.AddCallback(this, _backPressedCallback);

            HandleNotificationIntent(Intent);

#if DEBUG
            if (Build.VERSION.SdkInt >= BuildVersionCodes.Kitkat)
            {
                Android.Webkit.WebView.SetWebContentsDebuggingEnabled(true);
            }
#endif
        }

        protected override void OnDestroy()
        {
            if (_appState != null)
            {
                _appState.OnChange -= OnAppStateChanged;
                _appState = null;
            }

            _backPressedCallback?.Remove();
            _backPressedCallback = null;

            base.OnDestroy();
        }

        protected override void OnNewIntent(Intent? intent)
        {
            base.OnNewIntent(intent);
            HandleNotificationIntent(intent);
        }

        private static void HandleNotificationIntent(Intent? intent)
        {
            if (intent == null)
            {
                return;
            }

            try
            {
                var route = intent.GetStringExtra(Portal_Studenta.Platforms.Android.AndroidNotificationHelper.ExtraRoute);
                if (!string.IsNullOrWhiteSpace(route))
                {
                    intent.RemoveExtra(Portal_Studenta.Platforms.Android.AndroidNotificationHelper.ExtraRoute);
                    Portal_Studenta.Services.NotificationService.DispatchNotificationRoute(route);
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[MainActivity] HandleNotificationIntent error: {ex.Message}");
            }
        }

        private void OnAppStateChanged()
        {
            if (_appState != null)
            {
                ApplySystemBarTheme(_appState.IsLightMode);
            }
        }

        private void ApplySystemBarTheme(bool isLightMode)
        {
            RunOnUiThread(() =>
            {
                if (_lastAppliedLightMode == isLightMode || Window == null)
                {
                    return;
                }

                _lastAppliedLightMode = isLightMode;
                var bgColor = isLightMode
                    ? new Android.Graphics.Color(0xF2, 0xF2, 0xF7)
                    : new Android.Graphics.Color(0x0B, 0x0E, 0x14);

                Window.DecorView.SetBackgroundColor(bgColor);

                var contentView = Window.DecorView.FindViewById(Android.Resource.Id.Content);
                contentView?.SetBackgroundColor(bgColor);

                FindWebView(Window.DecorView)?.SetBackgroundColor(bgColor);

                var insetsController = WindowCompat.GetInsetsController(Window, Window.DecorView);
                if (insetsController != null)
                {
                    insetsController.AppearanceLightStatusBars = isLightMode;
                    insetsController.AppearanceLightNavigationBars = isLightMode;
                }
            });
        }

        private static Android.Webkit.WebView? FindWebView(Android.Views.View? root)
        {
            if (root is Android.Webkit.WebView webView)
            {
                return webView;
            }

            if (root is ViewGroup group)
            {
                for (int i = 0; i < group.ChildCount; i++)
                {
                    var found = FindWebView(group.GetChildAt(i));
                    if (found != null)
                    {
                        return found;
                    }
                }
            }

            return null;
        }

        private sealed class EdgeToEdgeInsetsListener : Java.Lang.Object, IOnApplyWindowInsetsListener
        {
            public WindowInsetsCompat? OnApplyWindowInsets(Android.Views.View? v, WindowInsetsCompat? insets)
            {
                if (v != null && insets != null)
                {
                    var systemBars = insets.GetInsets(
                        WindowInsetsCompat.Type.SystemBars()
                        | WindowInsetsCompat.Type.DisplayCutout());
                    var ime = insets.GetInsets(WindowInsetsCompat.Type.Ime());
                    bool imeVisible = insets.IsVisible(WindowInsetsCompat.Type.Ime());

                    int left = systemBars?.Left ?? 0;
                    int top = systemBars?.Top ?? 0;
                    int right = systemBars?.Right ?? 0;
                    int systemBottom = systemBars?.Bottom ?? 0;
                    int bottom = OperatingSystem.IsAndroidVersionAtLeast(30)
                        ? Math.Max(systemBottom, imeVisible ? (ime?.Bottom ?? 0) : 0)
                        : systemBottom;

                    v.SetPadding(left, top, right, bottom);
                }

                return WindowInsetsCompat.Consumed ?? insets;
            }
        }

        private sealed class UniAvioBackPressedCallback : OnBackPressedCallback
        {
            private readonly MainActivity _activity;

            public UniAvioBackPressedCallback(MainActivity activity) : base(true)
            {
                _activity = activity;
            }

            public override void HandleOnBackPressed()
            {
                var webView = FindWebView(_activity.Window?.DecorView);
                if (webView == null)
                {
                    DispatchSystemBack();
                    return;
                }

                webView.EvaluateJavascript(
                    "(function(){ return window.uniavioHandleBackNavigation ? window.uniavioHandleBackNavigation() : false; })()",
                    new BackNavigationResultCallback(handled =>
                    {
                        if (!handled)
                        {
                            _activity.RunOnUiThread(DispatchSystemBack);
                        }
                    }));
            }

            private void DispatchSystemBack()
            {
                if (_activity.IsFinishing || _activity.IsDestroyed)
                {
                    return;
                }

                try
                {
                    Enabled = false;
                    _activity.OnBackPressedDispatcher.OnBackPressed();
                }
                finally
                {
                    if (!_activity.IsFinishing && !_activity.IsDestroyed)
                    {
                        Enabled = true;
                    }
                }
            }
        }

        private sealed class BackNavigationResultCallback : Java.Lang.Object, Android.Webkit.IValueCallback
        {
            private readonly Action<bool> _onResult;

            public BackNavigationResultCallback(Action<bool> onResult)
            {
                _onResult = onResult;
            }

            public void OnReceiveValue(Java.Lang.Object? value)
            {
                bool handled = string.Equals(value?.ToString()?.Trim(), "true", StringComparison.OrdinalIgnoreCase);
                _onResult(handled);
            }
        }
    }

    [Activity(NoHistory = true, LaunchMode = LaunchMode.SingleTop, Exported = true)]
    [IntentFilter(new[] { Intent.ActionView },
                  Categories = new[] { Intent.CategoryDefault, Intent.CategoryBrowsable },
                  DataScheme = "uniavio",
                  DataHost = "callback")]
    public class WebAuthenticationCallbackActivity : Microsoft.Maui.Authentication.WebAuthenticatorCallbackActivity
    {
    }
}
