using System;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;

// Keep the compiler and the browser SDK independent of Visual Studio and NuGet CLI.
class RestoreWebView
{
    static void Main()
    {
        const string version = "1.0.4402.50";
        const string sha = "CE932A5FC2E49A050839434EEC3D31F8FF0B7CB8E2FFCC79CB541B256F4B1F2B";
        string package = "work/webview2." + version + ".nupkg";
        if (!File.Exists(package)) {
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
            using (var web = new WebClient())
                web.DownloadFile("https://api.nuget.org/v3-flatcontainer/microsoft.web.webview2/" +
                    version + "/microsoft.web.webview2." + version + ".nupkg", package + ".tmp");
            File.Move(package + ".tmp", package);
        }
        using (var hash = SHA256.Create())
        using (var file = File.OpenRead(package))
            if (BitConverter.ToString(hash.ComputeHash(file)).Replace("-", "") != sha)
                throw new InvalidDataException("WebView2 SDK hash mismatch: " + package);
        using (var zip = ZipFile.OpenRead(package)) {
            foreach (var entry in new[] { "lib/net462/Microsoft.Web.WebView2.Core.dll",
                "lib/net462/Microsoft.Web.WebView2.Wpf.dll", "runtimes/win-x64/native/WebView2Loader.dll" })
                zip.GetEntry(entry).ExtractToFile(Path.Combine("work", Path.GetFileName(entry)), true);
            using (var license = new StreamReader(zip.GetEntry("LICENSE.txt").Open()))
            using (var notices = new StreamReader(zip.GetEntry("NOTICE.txt").Open()))
                File.WriteAllText("work/WebView2.txt", "Microsoft.Web.WebView2 " + version +
                    "\r\n\r\n" + license.ReadToEnd() + "\r\n\r\n" + notices.ReadToEnd());
        }
    }
}
