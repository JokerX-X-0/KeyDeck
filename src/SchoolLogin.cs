using System;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace KeyDeck
{
    public sealed class SchoolProfile
    {
        public const string Page = "https://aiapi.usst.edu.cn/profile";
        public const string KeysPage = "https://aiapi.usst.edu.cn/keys";
        public string Id { get; private set; }
        public long Balance { get; private set; }
        public bool CheckedIn { get; private set; }

        public static bool IsSchoolSite(Uri url)
        {
            return url != null && url.IsAbsoluteUri && url.Scheme == "https" && url.IsDefaultPort
                && url.UserInfo == "" && (url.IdnHost == "usst.edu.cn" || url.IdnHost.EndsWith(".usst.edu.cn", StringComparison.Ordinal));
        }

        public static bool IsKeysPage(Uri url)
        {
            return IsSchoolSite(url) && url.IdnHost == "aiapi.usst.edu.cn" && url.AbsolutePath.TrimEnd('/') == "/keys";
        }

        public static bool CanInspect(Uri url)
        {
            if (!IsSchoolSite(url) || url.IdnHost != "aiapi.usst.edu.cn") return false;
            string path = url.AbsolutePath.TrimEnd('/');
            return path == "/profile" || path == "" || path == "/home" || path == "/dashboard"
                || path.StartsWith("/dashboard/", StringComparison.Ordinal);
        }

        public static SchoolProfile Parse(Uri url, string json)
        {
            if (!CanInspect(url) || url.AbsolutePath.TrimEnd('/') != "/profile" ||
                string.IsNullOrEmpty(json) || json.Length > 100) return null;
            try {
                var result = new JavaScriptSerializer().DeserializeObject(json) as object[];
                if (result == null || (result.Length != 2 && result.Length != 3) ||
                    (result.Length == 3 && !(result[2] is bool)) || !(result[0] is string) || !(result[1] is string)
                    || !Regex.IsMatch((string)result[0], @"\A[1-9][0-9]{0,18}\z")) return null;
                return new SchoolProfile {
                    Id = (string)result[0], Balance = Store.Amount((string)result[1]),
                    CheckedIn = result.Length == 3 && (bool)result[2]
                };
            } catch (ArgumentException) { return null; }
              catch (InvalidOperationException) { return null; }
              catch (Problem) { return null; }
        }
    }

    sealed class SchoolLogin : IDisposable
    {
        readonly ContentControl host;
        readonly TextBlock site, status;
        readonly Action<SchoolProfile> success;
        readonly DispatcherTimer timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
        readonly string script = BrowserRuntime.Text("Profile.js");
        WebView2 view;
        string last, checkInId;
        bool confirming, reloading;
        Action<bool> keysReady;
        bool leftKeys, loadedKeys;

        public bool CanBind {
            get { return !disposed && loadedKeys && !leftKeys && SchoolProfile.IsKeysPage(view.Source); }
        }
        bool busy, redirected, disposed, completed;
        public string ProfileName { get; private set; }
        public bool Retain { get; set; }
        int generation;

        public SchoolLogin(ContentControl host, TextBlock site, TextBlock status, Action<SchoolProfile> success)
        {
            this.host = host; this.site = site; this.status = status; this.success = success;
            timer.Tick += Inspect;
        }

        public async void Start(string directory, string existingProfile, string checkInId)
        {
            this.checkInId = checkInId;
            Retain = BrowserRuntime.ValidProfile(existingProfile);
            ProfileName = Retain ? existingProfile : BrowserRuntime.NewProfile();
            status.Text = "正在加载…";
            site.Text = "aiapi.usst.edu.cn";
            try {
                view = BrowserRuntime.CreateView(directory, ProfileName);
                host.Content = view;
                await view.EnsureCoreWebView2Async();
                if (disposed) return;
                var core = view.CoreWebView2;
                core.Settings.IsWebMessageEnabled = false;
                core.Settings.AreHostObjectsAllowed = false;
                core.Settings.IsPasswordAutosaveEnabled = false;
                core.Settings.IsGeneralAutofillEnabled = false;
                core.DownloadStarting += (s,e) => e.Cancel = true;
                core.NavigationStarting += (s,e) => {
                    generation++; last = null;
                    if (keysReady != null) { loadedKeys = false; keysReady(false); }
                    Uri next;
                    if (!Uri.TryCreate(e.Uri, UriKind.Absolute, out next) || !SchoolProfile.IsSchoolSite(next)) {
                        e.Cancel = true;
                        status.Text = "已拦截校外或非 HTTPS 跳转。";
                        return;
                    }
                    site.Text = "https://" + next.IdnHost;
                    status.Text = "";
                };
                core.NewWindowRequested += (s,e) => {
                    e.Handled = true;
                    Uri next;
                    if (Uri.TryCreate(e.Uri, UriKind.Absolute, out next) && SchoolProfile.IsSchoolSite(next))
                        core.Navigate(e.Uri);
                    else status.Text = "已拦截校外页面。";
                };
                core.NavigationCompleted += (s,e) => {
                    if (disposed) return;
                    if (keysReady != null) {
                        loadedKeys = e.IsSuccess && SchoolProfile.IsKeysPage(view.Source);
                        keysReady(CanBind);
                        status.Text = CanBind ? "复制所需的 API Key 后，点右上角粘贴。" : "未进入密钥页，请取消后重试。";
                        return;
                    }
                    if (e.IsSuccess) reloading = false;
                    if (!e.IsSuccess && !disposed && e.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled) {
                        timer.Stop();
                        status.Text = "网页加载失败，请检查校园网连接。";
                    }
                };
                core.SourceChanged += (s,e) => {
                    generation++; last = null;
                    if (disposed) return;
                    if (keysReady != null && !SchoolProfile.IsKeysPage(view.Source)) {
                        leftKeys = true;
                        keysReady(false);
                        status.Text = "已离开密钥页，请取消后重试。";
                    }
                    if (completed) return;
                    timer.Start();
                    if (!SchoolProfile.CanInspect(view.Source))
                        status.Text = "";
                };
                core.Navigate(SchoolProfile.Page);
                timer.Start();
            } catch (Exception) {
                if (!disposed) status.Text = "登录失败，请检查 WebView2 运行时。";
            }
        }

        public void OpenKeys(Action<bool> ready)
        {
            // Profile inspection has finished. Do not run scripts on the keys page.
            if (!completed || disposed || keysReady != null) return;
            keysReady = ready;
            view.CoreWebView2.Navigate(SchoolProfile.KeysPage);
        }

        public void OpenProfile()
        {
            if (view == null || view.CoreWebView2 == null) return;
            try {
                view.CoreWebView2.Navigate(SchoolProfile.Page);
                timer.Start();
            } catch (InvalidOperationException) {
                status.Text = "浏览器已关闭，请取消后重新添加账号。";
            }
        }

        // This timer only checks rendered content. It never submits forms or makes account API calls.
        async void Inspect(object sender, EventArgs args)
        {
            if (busy || disposed || completed || reloading || !SchoolProfile.CanInspect(view.Source)) return;
            busy = true;
            var revision = generation;
            try {
                string json = await view.ExecuteScriptAsync(script);
                if (disposed || revision != generation || !SchoolProfile.CanInspect(view.Source)) return;
                if (json == "\"open-profile\"" && !redirected) {
                    redirected = true;
                    OpenProfile();
                    return;
                }
                var profile = SchoolProfile.Parse(view.Source, json);
                if (profile == null) {
                    last = null;
                    if (view.Source.AbsolutePath.TrimEnd('/') == "/profile")
                        status.Text = "等待账号与余额…";
                    return;
                }
                if (checkInId == profile.Id && !profile.CheckedIn) {
                    last = null;
                    status.Text = confirming ? "等待校方确认签到结果…" : "请在下方完成签到";
                    return;
                }
                // Avoid importing a transient balance while the profile page is loading.
                if (last != json) { last = json; status.Text = "正在识别…"; return; }
                if (checkInId == profile.Id && !confirming) {
                    // Reload exactly once, then require the same account and the confirmed state again.
                    last = null;
                    status.Text = "已签到，正在刷新余额…";
                    view.CoreWebView2.Reload();
                    confirming = reloading = true;
                    return;
                }
                timer.Stop();
                completed = true;
                success(profile);
            } catch (Exception) {
                last = null;
                if (!disposed) status.Text = "识别失败，请重新打开个人页。";
            } finally { busy = false; }
        }

        public void Dispose()
        {
            disposed = true;
            timer.Stop();
            timer.Tick -= Inspect;
            host.Content = null;
            if (view == null) return;
            try {
                if (!Retain && view.CoreWebView2 != null) view.CoreWebView2.Profile.Delete();
            } catch (InvalidOperationException) { }
              catch (System.Runtime.InteropServices.COMException) { }
            finally { view.Dispose(); }
        }
    }
}
