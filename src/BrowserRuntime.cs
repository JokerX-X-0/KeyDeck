using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.Web.WebView2.Wpf;
using Microsoft.Web.WebView2.Core;

namespace KeyDeck
{
    // Bundle the two managed SDK assemblies and the native loader in the desktop EXE.
    public static class BrowserRuntime
    {
        public static void Register()
        {
            AppDomain.CurrentDomain.AssemblyResolve += (sender, args) => {
                string name = new AssemblyName(args.Name).Name;
                if (name != "Microsoft.Web.WebView2.Wpf" && name != "Microsoft.Web.WebView2.Core") return null;
                return Assembly.Load(Resource(name + ".dll"));
            };
        }

        static byte[] Resource(string name)
        {
            using (var s = typeof(BrowserRuntime).Assembly.GetManifestResourceStream(name))
            using (var mem = new MemoryStream()) {
                s.CopyTo(mem);
                return mem.ToArray();
            }
        }

        public static string Text(string name) { return Encoding.UTF8.GetString(Resource(name)); }

        public static string NewProfile() { return "Login" + Guid.NewGuid().ToString("N"); }

        public static bool ValidProfile(string name)
        {
            return name != null && Regex.IsMatch(name, @"\ALogin[0-9a-f]{32}\z");
        }

        public static WebView2 CreateView(string directory, string name)
        {
            if (!ValidProfile(name)) throw new Problem("登录信息无效。");
            Prepare(directory);
            return new WebView2 {
                CreationProperties = new CoreWebView2CreationProperties {
                    IsInPrivateModeEnabled = false, ProfileName = name,
                    UserDataFolder = Path.Combine(directory, "Browser")
                }
            };
        }

        // Ask WebView2 to remove just this profile, even if its login window is closed.
        public static async Task DeleteProfileAsync(string directory, string name, IntPtr parent)
        {
            if (!ValidProfile(name)) throw new Problem("登录信息无效。");
            Prepare(directory);
            var env = await CoreWebView2Environment.CreateAsync(null, Path.Combine(directory, "Browser"));
            var options = env.CreateCoreWebView2ControllerOptions();
            options.ProfileName = name;
            var controller = await env.CreateCoreWebView2ControllerAsync(parent, options);
            try { controller.CoreWebView2.Profile.Delete(); }
            finally { controller.Close(); }
        }

        static bool loaded;
        public static void Prepare(string directory)
        {
            if (loaded) return;
            var folder = Path.Combine(directory, "WebView2-" + typeof(CoreWebView2Environment).Assembly.GetName().Version);
            Directory.CreateDirectory(folder);
            string loader = Path.Combine(folder, "WebView2Loader.dll");
            var bytes = Resource("WebView2Loader.dll");
            if (!File.Exists(loader) || !File.ReadAllBytes(loader).SequenceEqual(bytes))
                File.WriteAllBytes(loader, bytes);
            CoreWebView2Environment.SetLoaderDllFolderPath(folder);
            loaded = true;
        }
    }
}
