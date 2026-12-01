using Microsoft.Maui.Networking;

namespace Portal_Studenta.Services
{
    /// <summary>
    /// Wspólny pomocnik weryfikacji dostępności połączenia internetowego z bezpieczną obsługą platform i testów jednostkowych.
    /// </summary>
    public static class NetworkStatusHelper
    {
        public static bool IsInternetAvailable()
        {
            try
            {
                return Connectivity.Current.NetworkAccess == NetworkAccess.Internet;
            }
            catch
            {
                return true;
            }
        }
    }
}
