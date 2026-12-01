using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Views;
using AndroidX.Core.View;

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
        protected override void OnCreate(Bundle? savedInstanceState)
        {
            base.OnCreate(savedInstanceState);

            var darkBackground = new Android.Graphics.Color(0x0B, 0x0E, 0x14);
            if (Window != null)
            {
                Window.DecorView.SetBackgroundColor(darkBackground);
                var insetsController = WindowCompat.GetInsetsController(Window, Window.DecorView);
                if (insetsController != null)
                {
                    insetsController.AppearanceLightStatusBars = false;
                    insetsController.AppearanceLightNavigationBars = false;
                }
            }

            var contentView = Window?.DecorView?.FindViewById(Android.Resource.Id.Content);
            if (contentView != null)
            {
                contentView.SetBackgroundColor(darkBackground);
                ViewCompat.SetOnApplyWindowInsetsListener(contentView, new EdgeToEdgeInsetsListener());
                ViewCompat.RequestApplyInsets(contentView);
            }

#if DEBUG
            if (Build.VERSION.SdkInt >= BuildVersionCodes.Kitkat)
            {
                Android.Webkit.WebView.SetWebContentsDebuggingEnabled(true);
            }
#endif
        }

        private sealed class EdgeToEdgeInsetsListener : Java.Lang.Object, IOnApplyWindowInsetsListener
        {
            public WindowInsetsCompat? OnApplyWindowInsets(Android.Views.View? v, WindowInsetsCompat? insets)
            {
                if (v != null && insets != null)
                {
                    var mask = WindowInsetsCompat.Type.SystemBars()
                             | WindowInsetsCompat.Type.DisplayCutout()
                             | WindowInsetsCompat.Type.Ime();
                    var bars = insets.GetInsets(mask);
                    if (bars != null)
                    {
                        v.SetPadding(bars.Left, bars.Top, bars.Right, bars.Bottom);
                    }
                }

                return WindowInsetsCompat.Consumed ?? insets;
            }
        }
    }

    [Activity(NoHistory = true, LaunchMode = LaunchMode.SingleTop, Exported = true)]
    [IntentFilter(new[] { Intent.ActionView },
                  Categories = new[] { Intent.CategoryDefault, Intent.CategoryBrowsable },
                  DataScheme = "uniavio",
                  DataHost = "callback")]
    [IntentFilter(new[] { Intent.ActionView },
                  Categories = new[] { Intent.CategoryDefault, Intent.CategoryBrowsable },
                  DataScheme = "uniavio")]
    public class WebAuthenticationCallbackActivity : Microsoft.Maui.Authentication.WebAuthenticatorCallbackActivity
    {
    }
}
