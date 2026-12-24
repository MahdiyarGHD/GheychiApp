using System.Text;
using Gheychi.Core.Mms;
using Xunit;

namespace Gheychi.Core.Tests;

public class SharedFileTests
{
    [Theory]
    [InlineData("content", "media", true)]
    [InlineData("content", "com.android.contacts", true)]
    [InlineData("content", "10@media", true)]
    [InlineData("content", "com.app.gheychix.files", true)]
    [InlineData("file", "media", false)]
    [InlineData(null, null, false)]
    [InlineData("content", "", false)]
    [InlineData("content", "sms", false)]
    [InlineData("content", "0@MMS", false)]
    [InlineData("content", "a@b@mms-sms", false)]
    [InlineData("content", "telephony", false)]
    [InlineData("content", "com.app.gheychi", false)]
    [InlineData("content", "10@com.app.gheychi.files", false)]
    public void MayRead_OnlyWhatIsNotTheAppsOwn(string? scheme, string? authority, bool expected) =>
        Assert.Equal(expected, SharedFile.MayRead(scheme, authority, "com.app.gheychi"));

    [Theory]
    [InlineData("menu.pdf", "menu.pdf")]
    [InlineData("a b (1).jpg", "a b (1).jpg")]
    [InlineData("../../databases/x.db", "x.db")]
    [InlineData("C:\\temp\\x.txt", "x.txt")]
    [InlineData("..", "file")]
    [InlineData(".hidden", "hidden")]
    [InlineData("a\0b\n.txt", "ab.txt")]
    [InlineData("what?.txt", "what.txt")]
    [InlineData("photo\u202Egpj.apk", "photogpj.apk")]
    [InlineData("x.apk. ", "x.apk")]
    [InlineData("\u0639\u06A9\u0633\u200C\u0647\u0627.jpg", "\u0639\u06A9\u0633\u200C\u0647\u0627.jpg")]
    public void NameOf_IsAPlainName(string name, string expected) => Assert.Equal(expected, SharedFile.NameOf(name, null));

    [Theory]
    [InlineData(null, "pdf", "file.pdf")]
    [InlineData("", null, "file")]
    [InlineData("report", "pdf", "report.pdf")]
    [InlineData("report.doc", "pdf", "report.doc")]
    [InlineData("Dr. Karimi", "vcf", "Dr. Karimi.vcf")]
    [InlineData("Dr. Karimi and others", "vcf", "Dr. Karimi and others.vcf")]
    public void NameOf_TakesTheTypesExtensionWhenThereIsNone(string? name, string? extension, string expected) =>
        Assert.Equal(expected, SharedFile.NameOf(name, extension));

    [Fact]
    public void NameOf_FitsInAFileSystem()
    {
        foreach (var letter in new[] { "a", "\u0639", "\U0001F600" })
        {
            var name = SharedFile.NameOf("x" + string.Concat(Enumerable.Repeat(letter, 500)) + ".jpeg", null);
            Assert.EndsWith(".jpeg", name);
            Assert.InRange(Encoding.UTF8.GetByteCount(name), 10, 255);
            Assert.DoesNotContain('\uFFFD', Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(name)));
        }
    }

    [Theory]
    [InlineData("Image/JPG; name=x", "image/jpeg")]
    [InlineData("image/png", "image/png")]
    [InlineData("image/*", SharedFile.UnknownType)]
    [InlineData("", SharedFile.UnknownType)]
    [InlineData("nonsense", SharedFile.UnknownType)]
    public void TypeOf_IsBareAndKnown(string contentType, string expected) => Assert.Equal(expected, SharedFile.TypeOf(contentType));

    [Theory]
    [InlineData("application/vnd.android.package-archive", "x.jpg", true)]
    [InlineData("Application/VND.Android.Package-Archive; a=b", "x", true)]
    [InlineData("application/octet-stream", "game.APK", true)]
    [InlineData("image/jpeg", "photo.apk", true)]
    [InlineData("text/html", "page", true)]
    [InlineData("image/svg+xml", "drawing", true)]
    [InlineData("application/x-x509-ca-cert", "bank", true)]
    [InlineData("application/pdf", "menu.pdf", false)]
    [InlineData("video/mp4", "clip.mp4", false)]
    [InlineData("text/x-vcard", "mina.vcf", false)]
    [InlineData("application/octet-stream", "notes", false)]
    public void MayRun_ByTypeOrByName(string contentType, string name, bool expected) =>
        Assert.Equal(expected, SharedFile.MayRun(contentType, name));
}
