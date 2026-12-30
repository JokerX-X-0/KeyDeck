using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Windows.Threading;
using System.Windows;
using System.Windows.Controls;

namespace KeyDeck
{
    partial class Tests
    {
        static void BackgroundChecks(string path)
        {
            var store = new Store(path);
            var key = store.ClientKey(false);
            var folder = Directory.CreateDirectory(path + "-startup");
            var mock = new MockProvider();
            System.Windows.Forms.ContextMenu menu = null;
            Func<Desktop> create = () => {
                var data = new Store(path);
                var desktop = new Desktop(data, () => new ClientApi(data, mock));
                desktop.Window.Opacity = 0;
                desktop.Window.ShowInTaskbar = desktop.Window.ShowActivated = false;
                menu = desktop.EnableTray(folder.FullName);
                return desktop;
            };
            using (var client = new HttpClient(new HttpClientHandler { UseProxy = false })) {
                client.BaseAddress = new Uri(ClientApi.BaseUrl + "/");
                client.Timeout = TimeSpan.FromSeconds(5);
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
                var ui = create();
                try {
                    var w = ui.Window;
                    var auto = (CheckBox)w.FindName("StartOnLogin");
                    Check(auto.IsChecked == false && folder.GetFiles().Length == 0, "startup defaults off");
                    ui.Restore();
                    auto.IsChecked = true;
                    auto.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
                    Check(auto.IsChecked == true && folder.GetFiles("*.lnk").Length == 1,
                        "create per-user startup shortcut in isolated test folder");
                    Render(w, "startup");
                    w.WindowState = WindowState.Minimized;
                    Check(!w.IsVisible, "minimize to tray when idle");
                    menu.MenuItems[0].PerformClick();
                    Check(w.IsVisible && w.WindowState == WindowState.Normal, "restore window from tray menu");
                    ((Button)w.FindName("Toggle")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    w.Close();
                    Check(!w.IsVisible && ui.ApiRunning, "close to tray without stopping listener");
                    Check(client.GetStringAsync("models").GetAwaiter().GetResult().Contains("alpha") && mock.Key == "example-token-1",
                        "same key and selected account after closing window");
                    string signalName = @"Local\KeyDeck-Test-" + Guid.NewGuid().ToString("N");
                    using (var signal = new EventWaitHandle(false, EventResetMode.AutoReset, signalName)) {
                        var wait = ui.ListenForRestore(signal);
                        var frame = new DispatcherFrame();
                        var timeout = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
                        timeout.Tick += (s,e) => frame.Continue = false;
                        w.IsVisibleChanged += (s,e) => frame.Continue = false;
                        try {
                            timeout.Start();
                            using (var next = EventWaitHandle.OpenExisting(signalName)) next.Set();
                            Dispatcher.PushFrame(frame);
                            Check(w.IsVisible && ui.ApiRunning, "second launch signal restores the same serving window");
                        } finally { timeout.Stop(); wait.Unregister(null); }
                    }
                    menu.MenuItems[3].PerformClick();
                    Check(!ui.ApiRunning, "tray exit stops the listener");
                    ui = create();
                    ui.StartInTray();
                    Check(((CheckBox)ui.Window.FindName("StartOnLogin")).IsChecked == true &&
                        ui.ApiRunning && !ui.Window.IsVisible, "login startup restores running interface without showing window");
                    Check(client.GetStringAsync("models").GetAwaiter().GetResult().Contains("alpha") &&
                        new Store(path).ClientKey(false) == key, "Agent key works after background restart");
                    Check(menu.MenuItems[1].Text == "停止接口", "tray menu reflects running state");
                    menu.MenuItems[1].PerformClick();
                    Check(!ui.ApiRunning && menu.MenuItems[1].Text == "启动接口", "stop from tray without exiting");
                    ui.Exit();
                    ui = create();
                    ui.StartInTray();
                    Check(!ui.ApiRunning && !ui.Window.IsVisible, "stopped API remains stopped at next login");
                    auto = (CheckBox)ui.Window.FindName("StartOnLogin");
                    auto.IsChecked = false;
                    auto.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
                    Check(!auto.IsChecked.Value && folder.GetFiles().Length == 0, "disable startup removes shortcut");
                } finally { ui.Exit(); }
            }
            using (var probe = new HttpListener()) {
                probe.Prefixes.Add(ClientApi.BaseUrl + "/");
                probe.Start();
                Check(probe.IsListening, "exit releases listener");
            }
            folder.Delete();
        }
    }
}
