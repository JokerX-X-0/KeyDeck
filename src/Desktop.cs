using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;

[assembly: AssemblyTitle("KeyDeck")]
[assembly: AssemblyVersion("1.7.0.0")]
namespace KeyDeck
{
    public partial class Desktop
    {
        readonly Store store;
        public readonly Window Window;
        readonly Func<ClientApi> createApi;
        ClientApi api;
        public bool ApiRunning { get { return api != null; } }
        SchoolLogin login;
        string bindingId;
        uint clipboardAtOpen;

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        static extern uint GetClipboardSequenceNumber();
        Action save, remove;
        int revision;
        string day;
        readonly DispatcherTimer toast = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        readonly DispatcherTimer refresh = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };

        [STAThread]
        public static void Main(string[] args)
        {
            BrowserRuntime.Register();
            bool owner, newSignal;
            bool background = args.Contains("--tray");
            using (var mutex = new Mutex(true, @"Local\KeyDeck-Desktop-1", out owner))
            using (var show = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\KeyDeck-Show", out newSignal)) {
                if (!owner) {
                    if (!background) {
                        if (!newSignal) show.Set();
                        else MessageBox.Show("KeyDeck 已在运行，请切换到已有窗口。");
                    }
                    return;
                }
                try {
                    var app = new Application();
                    var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KeyDeck", "settings.dat");
                    ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
                    var desktop = new Desktop(new Store(path));
                    desktop.Window.MaxHeight = Math.Max(600, SystemParameters.WorkArea.Height);
                    desktop.Window.MaxWidth = Math.Max(920, SystemParameters.WorkArea.Width);
                    app.MainWindow = desktop.Window;
                    app.ShutdownMode = ShutdownMode.OnMainWindowClose;
                    app.SessionEnding += (s,e) => desktop.exiting = true;
                    desktop.EnableTray(Environment.GetFolderPath(Environment.SpecialFolder.Startup, Environment.SpecialFolderOption.DoNotVerify));
                    var wait = desktop.ListenForRestore(show);
                    try {
                        if (background) desktop.StartInTray();
                        else desktop.Window.Show();
                        app.Run();
                    } finally { wait.Unregister(null); }
                } catch (Exception ex) {
                    MessageBox.Show("无法打开 KeyDeck。请检查 .NET Framework 和当前 Windows 账户的数据权限。原文件不会被重置。\n" +
                        ex.GetType().Name, "KeyDeck", MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }
        }

        T Find<T>(string name) where T : class { return (T)Window.FindName(name); }
        Button Btn(string name) { return Find<Button>(name); }
        void Set(string id, string value) { Find<TextBlock>(id).Text = value; }
        void Show(string id, bool show) { Find<UIElement>(id).Visibility = show ? Visibility.Visible : Visibility.Collapsed; }
        static Brush ColorOf(string hex) { return (Brush)new BrushConverter().ConvertFromString(hex); }
        static string Format(decimal n) { return n.ToString("#,0.####", CultureInfo.InvariantCulture); }

        public Desktop(Store data, Func<ClientApi> createApi = null)
        {
            store = data;
            this.createApi = createApi ?? (() => new ClientApi(data));
            using (var input = Assembly.GetExecutingAssembly().GetManifestResourceStream("Main.xaml"))
                Window = (Window)XamlReader.Load(input);
            foreach (string name in new[] { "Home", "Api" })
                Find<RadioButton>(name + "Nav").Checked += (s,e) => Refresh();
            Btn("Add").Click += (s,e) => StartLogin();
            Btn("RefreshAll").Click += (s,e) => NextAccount(0, false);
            Btn("CheckInAll").Click += (s,e) => NextAccount(0, true);
            Btn("CancelLogin").Click += (s,e) => EndLogin();
            Btn("PasteKey").Click += (s,e) => {
                if (login == null || !login.CanBind || bindingId == null) return;
                // Compare only on an explicit paste. Never import text already on the clipboard at page load.
                uint version = GetClipboardSequenceNumber();
                if (version == 0 || version == clipboardAtOpen) {
                    Set("LoginStatus", "请先在当前页面复制密钥。");
                    return;
                }
                try {
                    string text = Clipboard.GetText();
                    if (version == GetClipboardSequenceNumber()) BindPastedKey(text);
                    else Set("LoginStatus", "剪贴板已变化，请重新复制。");
                } catch (System.Runtime.InteropServices.COMException) { Notice("剪贴板暂不可用，请重新复制"); }
            };
            Btn("ProfilePage").Click += (s,e) => { if (login != null) login.OpenProfile(); };
            Btn("Notices").Click += (s,e) => {
                new Window { Owner = Window, Title = "Microsoft WebView2 · 组件许可", Width = 640, Height = 460,
                    WindowStartupLocation = WindowStartupLocation.CenterOwner,
                    Content = new TextBox { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, Padding = new Thickness(16),
                        VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Text = BrowserRuntime.Text("WebView2.txt") }
                }.ShowDialog();
            };
            Btn("LoginForApi").Click += (s,e) => StartLogin();
            Btn("Limit").Click += (s,e) => {
                Dialog("请求上限", null);
                var cap = Field("每月本机请求上限（0 表示不限）", store.Read().School.Limit.ToString(), 10);
                save = () => store.SetLimit(cap.Text);
                cap.Focus();
            };
            Btn("Cancel").Click += (s,e) => CloseDialog();
            Btn("Save").Click += (s,e) => Commit(save);
            Btn("Delete").Click += (s,e) => {
                string question = Find<RadioButton>("HomeNav").IsChecked == true
                    ? "移除这条账号记录、绑定的 API Key 和本机登录状态？" : "解除这个账号的 API Key 绑定？";
                if (Confirm(question)) Commit(remove);
            };
            Window.PreviewKeyDown += (s,e) => {
                if (e.Key == Key.Escape && Find<Border>("Overlay").Visibility == Visibility.Visible) CloseDialog();
            };
            Btn("Toggle").Click += (s,e) => Toggle();
            Set("Address", ClientApi.BaseUrl);
            Btn("CopyUrl").Click += (s,e) => Copy(ClientApi.BaseUrl);
            Btn("CopyKey").Click += (s,e) => {
                try { Copy(store.ClientKey(false)); } catch { Notice("无法保存本机密钥，请检查数据目录权限。"); }
            };
            Btn("Reset").Click += (s,e) => {
                if (!Confirm("旧的本机密钥会立即失效，需要重新配置客户端。确定继续？")) return;
                try { store.ClientKey(true); Notice("已重新生成，请复制新密钥。"); }
                catch { Notice("密钥未更新，请检查数据目录权限。"); }
            };
            toast.Tick += (s,e) => { toast.Stop(); Show("Toast", false); };
            refresh.Tick += (s,e) => {
                if (day != Store.Day || revision != store.Revision) Refresh();
            };
            Window.Closed += (s,e) => {
                refresh.Stop(); toast.Stop();
                if (login != null) login.Dispose();
                if (api != null) { api.Dispose(); api = null; }
            };
            Refresh();
            refresh.Start();
        }

        bool Confirm(string message)
        {
            return MessageBox.Show(Window, message, "KeyDeck", MessageBoxButton.YesNo,
                MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;
        }

        void Notice(string text)
        {
            toast.Stop(); Set("Feedback", text); Show("Toast", true); toast.Start();
        }
        void Copy(string text)
        {
            try { Clipboard.SetText(text); Notice("已复制到剪贴板"); }
            catch { Notice("复制失败，请稍后重试"); }
        }

        void Toggle(bool remember = true)
        {
            if (api != null) { api.Dispose(); api = null; }
            else {
                var next = createApi();
                try { next.Start(); api = next; }
                catch {
                    next.Dispose();
                    if (!Window.IsVisible) Restore();
                    MessageBox.Show(Window, "无法启动。请检查端口 17853 是否已被占用，以及当前账户是否有本机监听和保存权限。", "KeyDeck");
                    return;
                }
            }
            if (remember) {
                try { store.SetResumeApi(ApiRunning); }
                catch {
                    if (!Window.IsVisible) Restore();
                    Notice("接口状态已切换，但未能保存下次启动设置");
                }
            }
            Refresh();
        }

        void Refresh()
        {
            revision = store.Revision; day = Store.Day;
            var data = store.Read();
            bool home = Find<RadioButton>("HomeNav").IsChecked == true;
            Show("Home", home); Show("Add", home); Show("Api", !home);
            int linked = data.Accounts.Count(a => a.PlatformId != null);
            Show("RefreshAll", home && linked > 1);
            Show("CheckInAll", home && linked > 1 && data.Accounts.Any(a => a.PlatformId != null && a.CheckedInOn != day));
            Set("Heading", home ? "账号总览" : "统一接口");
            Set("Status", api == null ? "统一接口已关闭" : "统一接口运行中");
            Find<System.Windows.Shapes.Ellipse>("Light").Fill = ColorOf(api == null ? "#A1AABE" : "#19B696");
            var active = data.Active;
            Set("ApiTitle", (api == null ? "接口已关闭" : "接口运行中") + "  ·  " +
                (active == null ? "未选择账号" : active.Name));
            Btn("Toggle").IsEnabled = api != null || active != null;
            Btn("Toggle").Content = api == null ? "启动接口" : "停止接口";
            UpdateTray();
            if (home) {
                decimal total = data.Accounts.Sum(a => (decimal)a.Balance);
                Set("Total", Format(total));
                Set("Signed", data.Accounts.Count(a => a.PlatformId != null && a.CheckedInOn == day) + " / " + linked);
                Set("Count", Format(data.School.Requests));
                Show("Empty", data.Accounts.Count == 0);
                var rows = Find<StackPanel>("Rows");
                rows.Children.Clear();
                for (int i = 0; i < data.Accounts.Count; i++) rows.Children.Add(AccountRow(i, data.Accounts[i]));
            } else {
                var school = data.School;
                Set("Usage", "本月请求  " + Format(school.Requests) + " / " + (school.Limit == 0 ? "不限" : Format(school.Limit)) +
                    "       Token  " + (school.Reported == 0 ? "—" : Format(school.Tokens)));
                Show("LoginForApi", linked == 0);
                var rows = Find<StackPanel>("ApiAccounts");
                rows.Children.Clear();
                foreach (var account in data.Accounts.Where(a => a.PlatformId != null))
                    rows.Children.Add(ApiRow(account, account == active));
            }
        }

        DockPanel ApiRow(Account account, bool active)
        {
            var row = new DockPanel { Height = 55 };
            bool bound = !string.IsNullOrEmpty(account.ApiKey);
            var bind = ActionButton(bound ? "管理密钥" : "绑定密钥", () => {
                if (bound) Configure(account);
                else OpenKeys(account);
            });
            if (bound) bind.Background = Brushes.Transparent;
            DockPanel.SetDock(bind, Dock.Right);
            row.Children.Add(bind);
            if (!bound) {
                var manual = ActionButton("手动绑定", () => Configure(account));
                manual.Background = Brushes.Transparent;
                manual.Margin = new Thickness(0,0,10,0);
                DockPanel.SetDock(manual, Dock.Right);
                row.Children.Add(manual);
            } else {
                var select = ActionButton(active ? "使用中" : "切换", () => {
                    try { store.Use(account.PlatformId); Refresh(); Notice("已切换到 " + account.Name); }
                    catch { Notice("切换失败，请检查账号和本机配置"); }
                });
                select.Width = 78;
                select.Margin = new Thickness(0,0,10,0);
                if (active) {
                    select.IsHitTestVisible = select.Focusable = false;
                    select.Foreground = ColorOf("#087D6B");
                    select.Background = ColorOf("#DFF7F0");
                }
                DockPanel.SetDock(select, Dock.Right);
                row.Children.Add(select);
            }
            var name = Label(account.Name + "    ·    ID " + account.PlatformId);
            name.ToolTip = name.Text;
            name.Margin = new Thickness(0,0,12,0);
            if (active) name.FontWeight = FontWeights.SemiBold;
            row.Children.Add(name);
            return row;
        }

        static TextBlock Label(string text, string color = "#242942", int size = 15)
        {
            return new TextBlock { Text = text, Foreground = ColorOf(color), FontSize = size,
                TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        }
        static Button ActionButton(string title, Action action)
        {
            var b = new Button { Content = title, Padding = new Thickness(13,8,13,8),
                VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right };
            b.Click += (s,e) => action();
            return b;
        }

        UIElement AccountRow(int i, Account a)
        {
            bool done = a.CheckedInOn == day;
            var grid = new Grid { Height = 69 };
            foreach (var width in new[] { new GridLength(1.24,GridUnitType.Star), new GridLength(1,GridUnitType.Star),
                new GridLength(112), new GridLength(174) }) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = width });
            var name = Label(a.Name);
            name.Margin = new Thickness(22,0,12,0);
            grid.Children.Add(name);
            var amount = Label(Format(a.Balance), "#28274E", 15);
            Grid.SetColumn(amount, 1); grid.Children.Add(amount);
            if (done || a.PlatformId == null) {
                var status = done ? Label("已签到", "#087D6B") : Label("未关联", "#666E81");
                status.Margin = new Thickness(13,0,0,0);
                Grid.SetColumn(status, 2); grid.Children.Add(status);
            } else {
                var checkIn = ActionButton("去签到", () => StartLogin(i, false, true));
                checkIn.HorizontalAlignment = HorizontalAlignment.Left;
                checkIn.Background = ColorOf("#FFF4DF"); checkIn.Foreground = ColorOf("#8B570F");
                Grid.SetColumn(checkIn, 2); grid.Children.Add(checkIn);
            }
            var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0,0,11,0) };
            if (a.PlatformId != null) actions.Children.Add(ActionButton("刷新余额", () => StartLogin(i)));
            var edit = ActionButton("编辑", () => Edit(i));
            edit.Background = Brushes.Transparent;
            actions.Children.Add(edit); Grid.SetColumn(actions, 3); grid.Children.Add(actions);
            return new Border { Child = grid, BorderThickness = new Thickness(0,0,0,1), BorderBrush = ColorOf("#EEF0F6") };
        }

        StackPanel Fields { get { return Find<StackPanel>("Fields"); } }

        void NextAccount(int start, bool checkIn)
        {
            int index = store.Read().Accounts.FindIndex(start, a => a.PlatformId != null &&
                (!checkIn || a.CheckedInOn != Store.Day));
            if (index < 0) {
                Notice(checkIn ? "已确认所有账号签到，余额已更新" : "已刷新全部关联账号的余额");
                return;
            }
            StartLogin(index, true, checkIn);
        }

        void OpenKeys(Account account)
        {
            int index = store.Read().Accounts.FindIndex(a => a.PlatformId == account.PlatformId);
            if (index < 0) { Notice("账号不存在"); return; }
            StartLogin(index, bindKey: true);
        }

        public void BindPastedKey(string text)
        {
            if (bindingId == null || login == null || !login.CanBind) return;
            try {
                var key = text.Trim();
                if (!System.Text.RegularExpressions.Regex.IsMatch(key, @"\Ask-[A-Za-z0-9_-]{16,}\z"))
                    throw new Problem("请复制完整的 sk- 密钥，其他格式请用手动绑定。");
                store.Bind(bindingId, key, false);
            } catch (Problem e) { Set("LoginStatus", e.Message); return; }
              catch { Set("LoginStatus", "保存失败，请检查本机存储。"); return; }
            EndLogin();
            Refresh();
            Notice("密钥已绑定");
        }

        void StartLogin(int index = -1, bool all = false, bool checkIn = false, bool bindKey = false)
        {
            var account = index < 0 ? null : store.Read().Accounts[index];
            Show("Shell", false);
            Show("LoginPane", true);
            Set("LoginTitle", account == null ? "登录上理 AI 平台" :
                (bindKey ? "密钥  ·  ID " + account.PlatformId : (checkIn ? "签到  ·  " : "刷新余额  ·  ") + account.Name));
            login = new SchoolLogin(Find<ContentControl>("BrowserHost"), Find<TextBlock>("Site"),
                Find<TextBlock>("LoginStatus"), profile => {
                    if (account == null) {
                        Show("LoginPane", false);
                        Show("Shell", true);
                        ConfirmImport(profile);
                        return;
                    }
                    try {
                        store.RefreshBalance(index, profile, login.ProfileName);
                        login.Retain = true;
                    } catch (Problem error) {
                        EndLogin();
                        if (bindKey) Notice("登录账号不匹配，未绑定密钥");
                        else MessageBox.Show(Window, error.Message + "\n请用「添加账号」重新登录原账号。", "KeyDeck");
                        return;
                    } catch {
                        EndLogin();
                        Notice("保存失败，余额未更新");
                        return;
                    }
                    if (bindKey) {
                        bindingId = account.PlatformId;
                        Show("ProfilePage", false);
                        Btn("PasteKey").Content = string.IsNullOrEmpty(account.ApiKey) ? "粘贴并绑定" : "粘贴并更换";
                        login.OpenKeys(ready => {
                            if (ready) clipboardAtOpen = GetClipboardSequenceNumber();
                            Show("PasteKey", ready);
                        });
                        return;
                    }
                    EndLogin();
                    Refresh();
                    if (all) NextAccount(index + 1, checkIn);
                    else Notice(checkIn ? "已签到，余额已刷新" : "余额已刷新");
                });
            login.Start(store.Folder, account == null ? null : account.BrowserProfile, checkIn ? account.PlatformId : null);
        }

        void EndLogin()
        {
            if (login != null) login.Dispose();
            login = null;
            bindingId = null;
            Show("ProfilePage", true);
            Show("PasteKey", false);
            Show("LoginPane", false);
            Show("Shell", true);
        }

        async void Forget(string profile)
        {
            if (profile == null) return;
            try {
                await BrowserRuntime.DeleteProfileAsync(store.Folder, profile, new WindowInteropHelper(Window).Handle);
            } catch {
                Notice("本机浏览器登录状态未能清除");
            }
        }

        public void ConfirmImport(SchoolProfile profile)
        {
            var items = store.Read().Accounts;
            int index = items.FindIndex(a => a.PlatformId == profile.Id);
            bool known = index >= 0;
            Dialog((known ? "更新账号" : "导入账号") + "  ·  ID " + profile.Id, null);
            Btn("Save").Content = known ? "确认更新" : "确认导入";
            var amount = Label("", "#5546CC", 24);
            amount.FontWeight = FontWeights.Bold;
            amount.TextWrapping = TextWrapping.Wrap;
            amount.Margin = new Thickness(0,4,0,18);
            Fields.Children.Add(Label("余额"));
            Fields.Children.Add(amount);

            // Old manual entries have no platform ID. Only link one on an explicit selection.
            var manual = items.Where(a => a.PlatformId == null).ToList();
            var target = new ComboBox { Padding = new Thickness(8), Margin = new Thickness(0,6,0,14) };
            if (!known && manual.Count > 0) {
                Fields.Children.Add(Label("保存方式"));
                target.Items.Add("添加为新账号");
                foreach (var a in manual) target.Items.Add("关联原有记录  ·  " + a.Name);
                target.SelectedIndex = 0;
                Fields.Children.Add(target);
            }
            var alias = Field("账号别名", "", 28);
            Action preview = () => {
                var record = index < 0 ? null : items[index];
                alias.Text = record == null ? "上理 ID " + profile.Id : record.Name;
                amount.Text = (record == null ? "" : Format(record.Balance) + "  →  ") + Format(profile.Balance);
            };
            target.SelectionChanged += (s,e) => {
                index = target.SelectedIndex <= 0 ? -1 : items.IndexOf(manual[target.SelectedIndex - 1]);
                preview();
            };
            preview();
            save = () => {
                string session = login == null ? null : login.ProfileName;
                store.SetAccount(index, alias.Text, profile, session);
                if (login != null) {
                    login.Retain = true;
                    if (known && items[index].BrowserProfile != session) Forget(items[index].BrowserProfile);
                }
            };
        }

        void Dialog(string title, Action deletion)
        {
            Set("DialogTitle", title); Set("Error", "");
            Btn("Save").Content = "保存";
            Show("Delete", deletion != null);
            remove = deletion;
            Fields.Children.Clear();
            Show("Overlay", true); Find<Grid>("Shell").IsEnabled = false;
            Find<ScrollViewer>("EditorScroll").ScrollToTop();
        }
        void CloseDialog()
        {
            if (login != null) EndLogin();
            Show("Overlay", false); Find<Grid>("Shell").IsEnabled = true;
            Fields.Children.Clear(); save = remove = null;
        }
        void Commit(Action operation)
        {
            try { operation(); }
            catch (Problem e) { Set("Error", e.Message); return; }
            catch { Set("Error", "保存失败，请检查本机目录权限和可用空间。"); return; }
            CloseDialog(); Refresh();
        }
        TextBox Field(string label, string value, int max = 35)
        {
            Fields.Children.Add(Label(label));
            var box = new TextBox { Text = value, MaxLength = max };
            Fields.Children.Add(box);
            return box;
        }

        void Edit(int index)
        {
            var a = store.Read().Accounts[index];
            Dialog(a.PlatformId == null ? "编辑账号" : "编辑账号  ·  ID " + a.PlatformId, () => {
                store.RemoveAccount(index);
                Forget(a.BrowserProfile);
            });
            var name = Field("账号别名", a.Name ?? "", 28);
            save = () => store.SetAccount(index, name.Text);
            name.Focus();
        }
        void Configure(Account account)
        {
            bool bound = !string.IsNullOrEmpty(account.ApiKey);
            Dialog(account.Name + "  ·  ID " + account.PlatformId,
                bound ? (Action)(() => store.Clear(account.PlatformId)) : null);
            Btn("Save").Content = bound ? "更换密钥" : "绑定并使用";
            if (bound) {
                var page = ActionButton("前往密钥管理页", () => { CloseDialog(); OpenKeys(account); });
                page.HorizontalAlignment = HorizontalAlignment.Left;
                page.Margin = new Thickness(0,0,0,15);
                Fields.Children.Add(page);
            }
            Fields.Children.Add(Label(bound ? "新的上理 API Key" : "上理 API Key"));
            var secret = new PasswordBox { MaxLength = 1024 };
            Fields.Children.Add(secret);
            var legacy = new CheckBox { Content = "使用旧版保存的上理密钥" };
            if (!string.IsNullOrEmpty(store.Read().School.Key)) {
                legacy.Checked += (s,e) => { secret.Clear(); secret.IsEnabled = false; };
                legacy.Unchecked += (s,e) => secret.IsEnabled = true;
                Fields.Children.Add(legacy);
            }
            save = () => store.Bind(account.PlatformId, secret.Password, legacy.IsChecked == true);
            secret.Focus();
        }
    }
}
