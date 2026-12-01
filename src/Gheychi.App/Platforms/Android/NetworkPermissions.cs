#if !GOOGLE_PLAY
// Not in AndroidManifest.xml: the Google Play build makes no network connections, and leaving INTERNET out has Android
// enforce that.
[assembly: Android.App.UsesPermission(Android.Manifest.Permission.Internet)]
[assembly: Android.App.UsesPermission(Android.Manifest.Permission.AccessNetworkState)]
#endif
