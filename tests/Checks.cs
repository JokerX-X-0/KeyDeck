using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace KeyDeck
{
    sealed class MockProvider : HttpMessageHandler
    {
        public int Hits, Lists;
        public string Address, Key, Body;
        public HttpStatusCode Status = HttpStatusCode.OK;
        public bool Stream;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage msg, CancellationToken cancel)
        {
            Key = msg.Headers.Authorization.Parameter;
            Address = msg.RequestUri.AbsoluteUri;
            if (msg.Method == HttpMethod.Get) {
                Lists++;
                var id = Key == "example-token-1" ? "alpha" : "team/beta";
                var list = "{\"data\":[{\"id\":\"" + id + "\",\"owned_by\":\"" + Key + "\"},{\"id\":\"shared\"}]}";
                return new HttpResponseMessage(Status) { Content = new StringContent(Status == HttpStatusCode.OK ? list : Key) };
            }
            Hits++;
            Body = await msg.Content.ReadAsStringAsync();
            var json = "{\"model\":\"alpha\",\"usage\":{\"total_tokens\":27}}";
            var sse = "data: " + json + "\n\ndata: [DONE]\n\n";
            return new HttpResponseMessage(Status) {
                Content = new StringContent(Status != HttpStatusCode.OK ? Key : Stream ? sse : json,
                    Encoding.UTF8, Stream ? "text/event-stream" : "application/json")
            };
        }
    }

    partial class Tests
    {
        static int passed;
        static void Check(bool ok, string reason)
        {
            if (!ok) throw new Exception("Failed: " + reason);
            Console.WriteLine("OK " + (++passed) + "  " + reason);
        }
        static void Reject(Action a, string reason)
        {
            try { a(); } catch (Problem) { Check(true, reason); return; }
            throw new Exception("Accepted " + reason);
        }

        [STAThread]
        public static int Main()
        {
            try {
                BrowserRuntime.Register();
                var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                string path = Path.GetFullPath("work/test-" + Guid.NewGuid().ToString("N") + ".dat");
                try {
                    var store = new Store(path);
                    Reject(() => Store.Amount("-1"), "reject negative");
                    Reject(() => Store.Amount("0.0001k"), "reject fractional unit");
                    Reject(() => Store.Amount("1,5k"), "reject misplaced separator");
                    Check(Store.Amount("1250.5k") == 1250500 && Store.Amount("125.05万") == Store.Amount("1,250,500"), "unit conversion");
                    var ui = new Desktop(store);
                    var w = ui.Window;
                    Render(w,"empty");
                    Check(w.FindName("Manual") == null && w.FindName("ManualLogin") == null &&
                        w.FindName("Add") is Button, "only school login can add accounts");
                    Check(w.FindName("Caption") == null && w.FindName("Hint") == null &&
                        w.FindName("Unit") == null && w.FindName("Configured") == null && w.FindName("Today") == null,
                        "no small captions on main page or dialogs");
                    Reject(() => store.SetAccount(-1, "没有登录"), "reject new record without a profile");
                    var url = new Uri(SchoolProfile.Page);
                    ui.ConfirmImport(SchoolProfile.Parse(url, "[\"16\",\"1240k\"]"));
                    var fields = (StackPanel)w.FindName("Fields");
                    var alias = fields.Children.OfType<TextBox>().Single();
                    Check(alias.Text == "上理 ID 16", "only alias editable on import");
                    alias.Text = "";
                    ((Button)w.FindName("Save")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Check(((TextBlock)w.FindName("Error")).Text.Length > 0, "dialog rejects empty account");
                    alias.Text = "课程项目";
                    ((Button)w.FindName("Save")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Check(store.Read().Accounts[0].Balance == 1240000, "add via school profile");
                    var rows = (StackPanel)w.FindName("Rows");
                    Func<string, Button> action = content => ((Grid)((Border)rows.Children[0]).Child).Children
                        .OfType<StackPanel>().Single().Children.OfType<Button>().Single(b => (string)b.Content == content);
                    Check(action("刷新余额") != null, "refresh action for a linked account");
                    Check(w.FindName("ServiceNav") == null && w.FindName("Services") == null && w.FindName("Providers") == null,
                        "no service selection page");
                    var checkIn = ((Grid)((Border)rows.Children[0]).Child).Children.OfType<Button>().Single();
                    Check((string)checkIn.Content == "去签到" && w.FindName("Visit") == null,
                        "school check-in replaces manual mark and external browser");
                    store.RefreshBalance(0, SchoolProfile.Parse(url, "[\"16\",\"1240k\",true]"), BrowserRuntime.NewProfile());
                    Check(store.Read().Accounts[0].CheckedInOn == Store.Day && store.Read().Accounts[0].Balance == 1240000,
                        "school confirmation records check-in");
                    action("编辑").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Render(w,"editor");
                    Check(fields.Children.OfType<TextBox>().Single().Text == "课程项目" && !fields.Children.OfType<CheckBox>().Any(),
                        "cannot manually set balance or check-in");
                    ((Button)w.FindName("Save")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Check(new Store(path).Read().Accounts[0].Balance == 1240000, "editing preserves balance after reload");
                    Reject(() => store.SetAccount(-1, "课程项目",SchoolProfile.Parse(url,"[\"17\",\"1\"]")), "duplicate alias");
                    store.SetAccount(-1,"实验记录",SchoolProfile.Parse(url,"[\"17\",\"840.2k\"]"));
                    store.SetAccount(-1,"开发测试",SchoolProfile.Parse(url,"[\"18\",\"360k\"]"));
                    store.SetAccount(-1,"临时记录",SchoolProfile.Parse(url,"[\"19\",\"0\"]"));
                    store.RemoveAccount(3);
                    Reject(() => store.SetLimit("-10"), "negative request budget");
                    store.SetLimit("4");
                    var prior = store.Read();
                    prior.School.Key = "example-token-1";
                    prior.School.Models = new[] { "legacy" };
                    var clientKey = prior.ClientKey = "kd-" + new string('c', 64);
                    w.Close();
                    store = LoadSnapshot(path, prior);
                    Check(store.Read().Active == null, "old shared key is not silently assigned to an account");
                    Reject(() => store.Bind("999","example-token-1",false), "cannot bind unknown account");
                    Reject(() => store.Use("16"), "cannot select an unconfigured account");
                    Reject(() => store.Bind("16",clientKey,false), "reject local key as upstream credential");
                    ui = new Desktop(store);
                    w = ui.Window;
                    ((RadioButton)w.FindName("ApiNav")).IsChecked = true;
                    var bindings = (StackPanel)w.FindName("ApiAccounts");
                    Func<int, string, Button> accountAction = (i, title) => ((DockPanel)bindings.Children[i]).Children
                        .OfType<Button>().Single(b => (string)b.Content == title);
                    Action<Button> click = b => b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Check(accountAction(0, "绑定密钥") != null, "open key page directly for an unbound account");
                    click(accountAction(0, "手动绑定"));
                    fields = (StackPanel)w.FindName("Fields");
                    Check(!fields.Children.OfType<TextBox>().Any() && fields.Children.OfType<PasswordBox>().Count() == 1,
                        "account binding does not configure models");
                    fields.Children.OfType<CheckBox>().Single().IsChecked = true;
                    Render(w,"provider-editor");
                    click((Button)w.FindName("Save"));
                    Check(store.Read().Active.PlatformId == "16" && store.Read().School.Key == "", "explicitly bind old key to chosen account");
                    Reject(() => store.Bind("18","example-token-1",false), "reject duplicate account key");
                    click(accountAction(2, "手动绑定"));
                    fields.Children.OfType<PasswordBox>().Single().Password = "example-token-2";
                    click((Button)w.FindName("Save"));
                    Check(store.Read().Active.PlatformId == "18", "bind and use second account");
                    click(accountAction(0, "管理密钥"));
                    Check(fields.Children.OfType<Button>().Any(b => (string)b.Content == "前往密钥管理页"), "bound account can open key page to replace key");
                    click((Button)w.FindName("Cancel"));
                    click(accountAction(0, "切换"));
                    Check(new Store(path).Read().Active.PlatformId == "16" && store.ClientKey(false) == clientKey,
                        "UI switch persists by platform ID without changing local key");
                    Check(!Encoding.UTF8.GetString(File.ReadAllBytes(path)).Contains("example-token"), "no plaintext secret in saved file");
                    ((Border)w.FindName("Toast")).Visibility = Visibility.Collapsed;
                    Render(w,"api");
                    w.Width = 920; w.Height = 600;
                    Render(w,"api-compact");
                    w.Width = 1100; w.Height = 736;
                    ((RadioButton)w.FindName("HomeNav")).IsChecked = true;
                    Render(w,"home");
                    Check(((StackPanel)w.FindName("Rows")).Children.Count == 3, "render list after delete");
                    var legacy = store.Read();
                    Check(((Button)w.FindName("RefreshAll")).Visibility == Visibility.Visible, "refresh all linked accounts");
                    legacy.Accounts[1].PlatformId = null;
                    legacy.Services["openai"] = new Service { Key = "example-token-2", Models = new[] { "gamma" }, Requests = 99, Month = Store.Month };
                    w.Close();
                    store = LoadSnapshot(path, legacy);
                    ui = new Desktop(store);
                    w = ui.Window;
                    Check(((TextBlock)w.FindName("Count")).Text == "0", "ignore legacy provider usage");
                    Imports(ui, store, path);
                    w.Width = 920; w.Height = 600;
                    Render(w,"compact");
                    w.Close();
                    Task.Run(() => Api(store)).GetAwaiter().GetResult();
                    store.Bind("16","example-token-1",false);
                    BackgroundChecks(path);
                    Rollover(path, store.Read());
                    BrowserChecks();
                    Console.WriteLine("PASS: " + passed);
                    GC.KeepAlive(app);
                    return 0;
                } finally { if (File.Exists(path)) File.Delete(path); }
            } catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        }

        static Store LoadSnapshot(string path, Settings snapshot)
        {
            var plain = Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(snapshot));
            File.WriteAllBytes(path, ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser));
            return new Store(path);
        }

        static void Rollover(string path, Settings snapshot)
        {
            snapshot.Accounts[0].CheckedInOn = "2000-01-01";
            snapshot.Services["usst"].Month = "2000-01";
            var store = LoadSnapshot(path, snapshot);
            store.SetAccount(0, snapshot.Accounts[0].Name);
            Check(store.Read().Accounts[0].CheckedInOn != Store.Day && store.Read().Accounts[0].Balance == snapshot.Accounts[0].Balance,
                "alias edit and previous day's check-in do not claim today's status");
            var service = store.Read().Services["usst"];
            Check(service.Month == Store.Month && service.Tokens == 0 && service.Requests == 0 && store.Read().Active.ApiKey == "example-token-1", "reset monthly counters only");
            store.SetLimit("1");
            int accepted = 0;
            Parallel.For(0, 6, i => {
                try { string month; store.Reserve(out month); Interlocked.Increment(ref accepted); }
                catch (Problem error) { if (error.Status != 429) throw; }
            });
            Check(accepted == 1 && new Store(path).Read().Services["usst"].Requests == 1, "atomic reservation under concurrency");
            store.RemoveAccount(0);
            Check(store.Read().Active == null, "removing active account never switches to another");
            File.WriteAllText(path, "broken");
            try { new Store(path); throw new Exception("Corrupt settings accepted"); }
            catch (CryptographicException) { Check(File.ReadAllText(path) == "broken", "corrupt file preserved"); }
        }

        static void Render(Window window, string id)
        {
            var root = (FrameworkElement)window.Content;
            var size = new Size(window.Width - 16, window.Height - 39);
            root.Measure(size);
            root.Arrange(new Rect(size));
            root.UpdateLayout();
            var bitmap = new RenderTargetBitmap((int)size.Width,(int)size.Height,96,96,PixelFormats.Pbgra32);
            bitmap.Render(root);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(bitmap));
            using (var file = File.Create("work/" + id + ".png")) png.Save(file);
        }

        static async Task Api(Store store)
        {
            var mock = new MockProvider();
            using (var server = new ClientApi(store, mock))
            using (var client = new HttpClient(new HttpClientHandler { UseProxy = false })) {
                server.Start();
                client.Timeout = TimeSpan.FromSeconds(10);
                client.BaseAddress = new Uri(ClientApi.BaseUrl + "/");
                Check((int)(await client.GetAsync("models")).StatusCode == 401, "missing local authentication");
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", store.ClientKey(false));
                var names = await client.GetStringAsync("models");
                Check(mock.Address == "https://aiapi.usst.edu.cn/v1/models" && mock.Key == "example-token-1" &&
                    names.Contains("\"alpha\"") && names.Contains("\"shared\"") && !names.Contains("example-token") && !names.Contains("legacy"),
                    "Agent discovers first account's actual model IDs without upstream metadata");
                client.DefaultRequestHeaders.Add("Origin","https://example.org");
                Check((int)(await client.GetAsync("models")).StatusCode == 403, "reject browser origin");
                client.DefaultRequestHeaders.Remove("Origin");
                Check((int)(await client.PostAsync("chat/completions",new StringContent("{"))).StatusCode == 400, "malformed payload");
                Check((int)(await client.PostAsync("chat/completions",new StringContent("{}"))).StatusCode == 400 && mock.Hits == 0,
                    "require model chosen by Agent");
                Check((int)(await Send(client, "alpha","responses")).StatusCode == 404 && mock.Hits == 0, "unsupported endpoint");
                var result = await Send(client, "alpha");
                Check(result.IsSuccessStatusCode && mock.Address == "https://aiapi.usst.edu.cn/v1/chat/completions" &&
                    mock.Key == "example-token-1" && mock.Body.Contains("\"model\":\"alpha\""), "school routing");
                store.Use("18");
                names = await client.GetStringAsync("models");
                Check(mock.Key == "example-token-2" && names.Contains("team/beta") && !names.Contains("alpha") &&
                    mock.Lists == 2 && store.Read().School.Requests == 1, "same local key, new catalog, discovery excluded from chat cap");
                mock.Stream = true;
                result = await Send(client, "team/beta", "chat/completions", true);
                Check((await result.Content.ReadAsStringAsync()).Contains("[DONE]") && mock.Key == "example-token-2" &&
                    mock.Body.Contains("\"model\":\"team/beta\""), "SSE uses account two and Agent-selected model");
                Check(SpinWait.SpinUntil(() => store.Read().School.Tokens == 54,2000), "JSON and SSE usage");
                mock.Status = HttpStatusCode.NotFound;
                result = await Send(client, "alpha");
                Check((int)result.StatusCode == 404 && mock.Hits == 3 && mock.Key == "example-token-2" &&
                    mock.Body.Contains("\"model\":\"alpha\"") && !(await result.Content.ReadAsStringAsync()).Contains("example-token"),
                    "unavailable model returns upstream error without replacing model or account");
                mock.Status = (HttpStatusCode)429;
                result = await Send(client, "shared");
                Check((int)result.StatusCode == 429 && !(await result.Content.ReadAsStringAsync()).Contains("example-token") &&
                    mock.Hits == 4 && mock.Key == "example-token-2", "upstream 429 returned without retry or switching accounts");
                store.Use("16");
                Check((int)(await Send(client,"alpha")).StatusCode == 429 && mock.Hits == 4, "monthly cap applies across manual switches");
                mock.Status = HttpStatusCode.Unauthorized;
                var denied = await client.GetAsync("models");
                Check((int)denied.StatusCode == 401 && !(await denied.Content.ReadAsStringAsync()).Contains("example-token"),
                    "model list failure does not expose school key");
                store.Clear("16");
                Check((int)(await client.GetAsync("models")).StatusCode == 503 && (int)(await Send(client,"alpha")).StatusCode == 503 &&
                    mock.Lists == 3 && mock.Hits == 4 && store.Read().School.Requests == 4, "no implicit fallback after clearing active key");
                store.ClientKey(true);
                Check((int)(await client.GetAsync("models")).StatusCode == 401, "invalidate previous client key");
            }
        }
        static Task<HttpResponseMessage> Send(HttpClient client, string model, string api = "chat/completions", bool stream = false)
        {
            return client.PostAsync(api, new StringContent("{\"model\":\"" + model + "\",\"stream\":" +
                (stream ? "true" : "false") + "}", Encoding.UTF8, "application/json"));
        }
    }
}
