using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using System.Windows.Interop;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace KeyDeck
{
    partial class Tests
    {
        static void BrowserChecks()
        {
            // Browser tests only use local fixtures. Disable DNS and the system proxy in the test process.
            Environment.SetEnvironmentVariable("WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS", "--no-proxy-server --host-resolver-rules=\"MAP * ~NOTFOUND\"");
            var loop = new DispatcherFrame();
            Exception failure = null;
            var timeout = new DispatcherTimer { Interval = TimeSpan.FromSeconds(60) };
            timeout.Tick += (s,e) => { failure = new TimeoutException("WebView2"); loop.Continue = false; };
            timeout.Start();
            Dispatcher.CurrentDispatcher.BeginInvoke(new Action(async () => {
                try { await RenderFixture(); }
                catch (Exception ex) { failure = ex; }
                finally { loop.Continue = false; }
            }));
            Dispatcher.PushFrame(loop);
            timeout.Stop();
            if (failure != null) throw failure;
        }

        static async Task RenderFixture()
        {
            var root = Path.GetFullPath("work/browser-checks");
            var first = BrowserRuntime.NewProfile();
            var second = BrowserRuntime.NewProfile();
            var view = BrowserRuntime.CreateView(root, first);
            var host = new Window { Width = 700, Height = 500, Opacity = 0, ShowActivated = false, ShowInTaskbar = false, Content = view };
            host.Show();
            try {
                await view.EnsureCoreWebView2Async();
                Check(!view.CoreWebView2.Profile.IsInPrivateModeEnabled && view.CoreWebView2.Profile.ProfileName == first,
                    "persistent WebView2 profile in bundled build");
                var ready = new TaskCompletionSource<bool>();
                view.NavigationCompleted += (s,e) => ready.TrySetResult(e.IsSuccess);
                view.NavigateToString("<!doctype html><meta charset='UTF-8'><a href='/profile'>个人资料</a>" +
                    "<main><div>用户 <b>ID</b> 81724</div><section><div>当前余额</div><span>1,250.5k</span>" +
                    "<div>剩余配额</div></section><div>总用量 2400k</div><div hidden>用户 ID 22</div></main>");
                Check(await ready.Task, "offline profile fixture");
                var script = BrowserRuntime.Text("Profile.js");
                Check(await view.ExecuteScriptAsync(script) == "null", "ignore non-school page in browser");
                // Supply a mock location to the pure page reader on about:blank. No web requests.
                var simulated = "((location) => " + script + ")({origin:'https://aiapi.usst.edu.cn',pathname:'/profile'})";
                Check(await view.ExecuteScriptAsync(simulated.Replace("pathname:'/profile'", "pathname:'/home'")) ==
                    "\"open-profile\"", "landing page with visible profile link");
                await view.ExecuteScriptAsync("document.querySelector('a').remove()");
                Check(await view.ExecuteScriptAsync(simulated.Replace("pathname:'/profile'", "pathname:'/dashboard'")) ==
                    "\"open-profile\"", "dashboard with collapsed sidebar");
                var result = await view.ExecuteScriptAsync(simulated);
                var p = SchoolProfile.Parse(new Uri(SchoolProfile.Page), result);
                Check(p != null && p.Id == "81724" && p.Balance == 1250500, "rendered visible profile, ignoring hidden ID and usage");
                await view.ExecuteScriptAsync("document.querySelector('main').insertAdjacentHTML('beforeend', " +
                    "'<button>未签到</button><button hidden>已签到</button><p>昨日已签到</p><table><tr><td><button>已签到</button></td></tr></table>')");
                var unsigned = SchoolProfile.Parse(new Uri(SchoolProfile.Page), await view.ExecuteScriptAsync(simulated));
                Check(unsigned != null && !unsigned.CheckedIn, "ignore unsigned, hidden, and historical check-ins");
                await view.ExecuteScriptAsync("document.querySelector('button').innerText = '已签到'");
                var confirmed = SchoolProfile.Parse(new Uri(SchoolProfile.Page), await view.ExecuteScriptAsync(simulated));
                Check(confirmed != null && confirmed.CheckedIn, "recognize visible school check-in status");
                await view.ExecuteScriptAsync("document.querySelector('button').outerHTML = '<div>今日签到 <span>已签到</span></div>'");
                Check(SchoolProfile.Parse(new Uri(SchoolProfile.Page), await view.ExecuteScriptAsync(simulated)).CheckedIn,
                    "recognize today's visible check-in badge");
                var path = Path.Combine(root, Guid.NewGuid().ToString("N") + ".dat");
                var desktop = new Desktop(new Store(path));
                try {
                    desktop.ConfirmImport(p);
                    ((Button)desktop.Window.FindName("Save")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    var saved = new Store(path).Read().Accounts;
                    Check(saved.Count == 1 && saved[0].PlatformId == p.Id && saved[0].Balance == p.Balance,
                        "offline browser readout to real confirmation dialog and encrypted storage");
                } finally {
                    desktop.Window.Close();
                    if (File.Exists(path)) File.Delete(path);
                }
                await view.ExecuteScriptAsync("document.querySelector('main').innerHTML += '<div>用户 ID 999</div>'");
                Check(await view.ExecuteScriptAsync(simulated) == "null", "ambiguous ID ignored");
                await view.ExecuteScriptAsync("document.querySelector('main').innerText = '用户 ID 7 总用量 5k 总消耗额度'");
                Check(await view.ExecuteScriptAsync(simulated) == "null", "do not import usage as balance");
                host.Content = null;
                view.Dispose();
                var fixture = Directory.CreateDirectory(Path.Combine(root, "fixture"));
                File.WriteAllText(Path.Combine(fixture.FullName, "index.html"), "<!doctype html><main>Offline check</main>");
                Check(await Marker(host, root, first, true) == "\"first\"", "write offline fixture marker");
                Check(await Marker(host, root, second, false) == "null", "another account has separate browser storage");
                Check(await Marker(host, root, first, false) == "\"first\"", "same account remembers state after closing and reopening WebView2");
                var handle = new WindowInteropHelper(host).Handle;
                await BrowserRuntime.DeleteProfileAsync(root, second, handle);
                Check(await Marker(host, root, first, false) == "\"first\"", "removing another login preserves the first");
                await BrowserRuntime.DeleteProfileAsync(root, first, handle);
                await RefreshFlow(root);
            } finally { view.Dispose(); host.Close(); }
        }

        static async Task WaitFor(Func<bool> condition, string step)
        {
            for (int i = 0; i < 160; i++) {
                if (condition()) return;
                await Task.Delay(75);
            }
            throw new TimeoutException(step);
        }

        // Intercept the embedded browser's requests before navigation. Only synthetic profiles are used.
        static async Task RefreshFlow(string root)
        {
            var path = Path.Combine(root, Guid.NewGuid().ToString("N") + ".dat");
            Window window = null;
            Desktop desktop = null;
            int id = 101, balance = 5, visits = 0, keys = 0;
            bool confirmed = false;
            Action<string> click = name => ((Button)window.FindName(name)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Action open = () => {
                desktop = new Desktop(new Store(path));
                window = desktop.Window;
                window.ShowActivated = window.ShowInTaskbar = false;
                window.Opacity = 0;
                var host = (ContentControl)window.FindName("BrowserHost");
                DependencyPropertyDescriptor.FromProperty(ContentControl.ContentProperty, typeof(ContentControl))
                    .AddValueChanged(host, (s,e) => {
                        var view = host.Content as WebView2;
                        if (view == null) return;
                        view.CoreWebView2InitializationCompleted += (sender,args) => {
                            if (!args.IsSuccess) return;
                            var core = view.CoreWebView2;
                            core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
                            core.WebResourceRequested += (source,request) => {
                                if (request.Request.Uri == SchoolProfile.Page) visits++;
                                if (request.Request.Uri == SchoolProfile.KeysPage) keys++;
                                string html = "<!doctype html><meta charset='utf-8'><main><p></p><button>" +
                                    (confirmed ? "已签到" : "签到") + "</button></main><script>" +
                                    (id > 0 ? "localStorage.fixtureId = '" + id + "';" : "") +
                                    "document.querySelector('p').innerText = '用户 ID ' + localStorage.fixtureId + " +
                                    "' 当前余额 " + balance + " 剩余配额';</script>";
                                var bytes = Encoding.UTF8.GetBytes(request.Request.Uri == SchoolProfile.Page ? html :
                                    request.Request.Uri == SchoolProfile.KeysPage ? "<!doctype html><main>Offline API Key management</main>" : "");
                                request.Response = core.Environment.CreateWebResourceResponse(new MemoryStream(bytes),
                                    200, "OK", "Content-Type: text/html; charset=utf-8\r\nCache-Control: no-store");
                            };
                        };
                    });
                window.Show();
            };
            try {
                open();
                for (; id <= 102; id++) {
                    click("Add");
                    await WaitFor(() => ((Border)window.FindName("Overlay")).IsVisible, "offline import dialog");
                    click("Save");
                }
                window.Close();
                var accounts = new Store(path).Read().Accounts;
                Check(accounts.Count == 2 && accounts.All(a => BrowserRuntime.ValidProfile(a.BrowserProfile)) &&
                    accounts[0].BrowserProfile != accounts[1].BrowserProfile, "add button binds two distinct profiles");
                id = 0;
                balance = 10;
                open();
                var rows = (StackPanel)window.FindName("Rows");
                var actions = ((Grid)((Border)rows.Children[0]).Child).Children.OfType<StackPanel>().Single();
                actions.Children.OfType<Button>().Single(b => (string)b.Content == "刷新余额")
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await WaitFor(() => ((Grid)window.FindName("Shell")).IsVisible, "single refresh");
                var saved = new Store(path).Read().Accounts;
                Check(saved[0].Balance == 10 && saved[1].Balance == 5, "one-click refresh after reopening updates only chosen account");
                balance = 25;
                click("RefreshAll");
                await WaitFor(() => ((Grid)window.FindName("Shell")).IsVisible, "batch refresh");
                Check(new Store(path).Read().Accounts.All(a => a.Balance == 25) &&
                    ((TextBlock)window.FindName("Total")).Text == "50", "refresh all resolves separate profiles and updates total");
                var host = (ContentControl)window.FindName("BrowserHost");
                Func<bool> waiting = () => ((TextBlock)window.FindName("LoginStatus")).Text == "请在下方完成签到";
                var button = ((Grid)((Border)rows.Children[0]).Child).Children.OfType<Button>().Single();
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await WaitFor(waiting, "check-in waits for school");
                click("CancelLogin");
                Check(new Store(path).Read().Accounts.All(a => a.CheckedInOn == null && a.Balance == 25),
                    "opening then cancelling never records a check-in");
                visits = 0;
                click("CheckInAll");
                await WaitFor(waiting, "first check-in");
                confirmed = true;
                balance = 40;
                await ((WebView2)host.Content).ExecuteScriptAsync("document.querySelector('button').innerText = '已签到'");
                await WaitFor(() => ((Grid)window.FindName("Shell")).IsVisible, "confirmed check-ins and reload");
                Check(visits == 4 && new Store(path).Read().Accounts.All(a => a.CheckedInOn == Store.Day && a.Balance == 40)
                    && ((TextBlock)window.FindName("Total")).Text == "80" && ((TextBlock)window.FindName("Signed")).Text == "2 / 2",
                    "two verified accounts, reload after school confirmation, totals and status");
                Check(((Button)window.FindName("CheckInAll")).Visibility == Visibility.Collapsed,
                    "completed check-ins do not prompt again");
                ((RadioButton)window.FindName("ApiNav")).IsChecked = true;
                var apiRows = (StackPanel)window.FindName("ApiAccounts");
                Action startBind = () => ((DockPanel)apiRows.Children[1]).Children.OfType<Button>()
                    .Single(b => (string)b.Content == "绑定密钥").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var paste = (Button)window.FindName("PasteKey");
                const string testKey = "sk-fake-for-offline-tests-only";
                startBind();
                desktop.BindPastedKey(testKey);
                Check(new Store(path).Read().Active == null, "cannot bind before matching the account");
                await WaitFor(() => paste.IsVisible, "management page after matching profile");
                Check(keys == 1 && ((WebView2)host.Content).Source.AbsoluteUri == SchoolProfile.KeysPage &&
                    ((WebView2)host.Content).CoreWebView2.Profile.ProfileName == accounts[1].BrowserProfile,
                    "opens key management using chosen account profile");
                ((WebView2)host.Content).CoreWebView2.Navigate(SchoolProfile.Page);
                await WaitFor(() => !paste.IsVisible, "left key page");
                desktop.BindPastedKey(testKey);
                click("CancelLogin");
                desktop.BindPastedKey(testKey);
                Check(new Store(path).Read().Active == null, "navigation or cancellation prevents binding");
                startBind();
                await WaitFor(() => paste.IsVisible, "key page retry");
                foreach (var invalid in new[] { "", "kd-local-only", "sk-************hidden", "not a key" })
                    desktop.BindPastedKey(invalid);
                Check(paste.IsVisible && new Store(path).Read().Active == null, "reject unrelated clipboard text and masked keys");
                desktop.BindPastedKey(testKey);
                var bound = new Store(path).Read();
                Check(bound.Active.PlatformId == "102" && bound.Active.ApiKey == testKey && bound.Accounts[0].ApiKey == null &&
                    !paste.IsVisible && !Encoding.UTF8.GetString(File.ReadAllBytes(path)).Contains(testKey),
                    "explicit paste saves only the chosen account, encrypted");
                id = 999;
                ((DockPanel)apiRows.Children[0]).Children.OfType<Button>().Single(b => (string)b.Content == "绑定密钥")
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await WaitFor(() => ((Grid)window.FindName("Shell")).IsVisible, "wrong account rejected");
                Check(keys == 2 && new Store(path).Read().Active.PlatformId == "102", "mismatch never opens keys or switches active account");
                var handle = new WindowInteropHelper(window).Handle;
                foreach (var account in accounts) await BrowserRuntime.DeleteProfileAsync(root, account.BrowserProfile, handle);
            } finally {
                if (window != null) window.Close();
                if (File.Exists(path)) File.Delete(path);
            }
        }

        static async Task<string> Marker(Window host, string root, string name, bool write)
        {
            var exited = new TaskCompletionSource<bool>();
            string result;
            using (var view = BrowserRuntime.CreateView(root, name)) {
                host.Content = view;
                await view.EnsureCoreWebView2Async();
                var core = view.CoreWebView2;
                if (write) core.Environment.BrowserProcessExited += (s,e) => exited.TrySetResult(true);
                core.SetVirtualHostNameToFolderMapping("keydeck.test", Path.Combine(root, "fixture"),
                    CoreWebView2HostResourceAccessKind.DenyCors);
                var ready = new TaskCompletionSource<bool>();
                core.NavigationCompleted += (s,e) => ready.TrySetResult(e.IsSuccess);
                core.Navigate("https://keydeck.test/index.html");
                if (!await ready.Task) throw new Exception("Local fixture failed to open");
                if (write) await view.ExecuteScriptAsync("localStorage.setItem('offline-check', 'first')");
                result = await view.ExecuteScriptAsync("localStorage.getItem('offline-check')");
                host.Content = null;
            }
            if (write) await exited.Task;
            return result;
        }
    }
}
