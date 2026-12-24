using Android.App;
using Android.Content;

namespace Gheychi.App.Platforms.Android.Mms;

/// <summary>
/// Lets Android's MMS service, and the app an attachment is opened with, reach one file of ours at a time: only by a grant
/// for its address, and only in the folders of Resources/xml/file_paths.xml.
/// </summary>
[ContentProvider(
    ["${applicationId}" + AuthoritySuffix],
    Name = "com.evergreen.gheychiapp.AppFileProvider",
    Exported = false,
    GrantUriPermissions = true)]
[MetaData("android.support.FILE_PROVIDER_PATHS", Resource = "@xml/file_paths")]
public sealed class AppFileProvider : AndroidX.Core.Content.FileProvider
{
    internal const string AuthoritySuffix = ".files";
}
