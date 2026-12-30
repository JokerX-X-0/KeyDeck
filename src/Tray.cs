using System;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using Forms = System.Windows.Forms;

namespace KeyDeck
{
    public partial class Desktop
    {
        Forms.NotifyIcon tray;
        Forms.MenuItem trayToggle;
        bool exiting;
        WindowState restoreState = WindowState.Normal;

        public RegisteredWaitHandle ListenForRestore(EventWaitHandle signal)
        {
            return ThreadPool.RegisterWaitForSingleObject(signal, (s,t) =>
                Window.Dispatcher.BeginInvoke(new Action(Restore)), null, Timeout.Infinite, false);
        }

        public Forms.ContextMenu EnableTray(string startupFolder)
        {
            var auto = Find<CheckBox>("StartOnLogin");
            var link = new StartupLink(startupFolder);
            try { auto.IsChecked = link.Enabled; }
            catch { auto.IsEnabled = false; auto.ToolTip = "无法读取 Windows 启动目录"; }
            auto.Click += (s,e) => {
                bool enable = auto.IsChecked == true;
                try {
                    link.Enabled = enable;
                    Notice(enable ? "已开启登录 Windows 后自启" : "已关闭开机自启");
                } catch {
                    auto.IsChecked = !enable;
                    Notice("未能更新开机自启，请检查启动目录权限");
                }
            };

            var menu = new Forms.ContextMenu();
            menu.MenuItems.Add("打开 KeyDeck", (s,e) => Restore());
            trayToggle = menu.MenuItems.Add("启动接口", (s,e) => Toggle());
            menu.MenuItems.Add("-");
            menu.MenuItems.Add("退出 KeyDeck", (s,e) => Exit());
            var icon = System.Drawing.Icon.ExtractAssociatedIcon(Assembly.GetExecutingAssembly().Location);
            tray = new Forms.NotifyIcon { Icon = icon, ContextMenu = menu };
            tray.MouseClick += (s,e) => { if (e.Button == Forms.MouseButtons.Left) Restore(); };
            UpdateTray();
            tray.Visible = true;

            Window.StateChanged += (s,e) => {
                if (Window.WindowState == WindowState.Minimized) HideToTray();
                else restoreState = Window.WindowState;
            };
            Window.Closing += (s,e) => {
                if (exiting) return;
                e.Cancel = true;
                CloseDialog();
                HideToTray();
            };
            Window.Closed += (s,e) => {
                exiting = true;
                tray.Visible = false;
                tray.Dispose();
                menu.Dispose();
                icon.Dispose();
            };
            return menu;
        }

        void UpdateTray()
        {
            if (tray == null || exiting) return;
            tray.Text = ApiRunning ? "KeyDeck · 接口运行中" : "KeyDeck · 接口已关闭";
            trayToggle.Text = (string)Btn("Toggle").Content;
            trayToggle.Enabled = Btn("Toggle").IsEnabled;
        }

        public void StartInTray()
        {
            refresh.Stop();
            var data = store.Read();
            if (data.ResumeApi && data.Active != null) Toggle(false);
        }

        void HideToTray()
        {
            refresh.Stop();
            Window.Hide();
        }

        public void Restore()
        {
            if (exiting) return;
            if (Window.WindowState == WindowState.Minimized) Window.WindowState = restoreState;
            if (!Window.IsVisible) Window.Show();
            Window.Activate();
            Refresh();
            refresh.Start();
        }

        public void Exit()
        {
            if (exiting) return;
            exiting = true;
            Window.Close();
        }
    }

    // A per-user Startup shortcut remains visible and removable in Windows.
    sealed class StartupLink
    {
        readonly string path;
        readonly string exe = Assembly.GetExecutingAssembly().Location;

        public StartupLink(string folder)
        {
            path = string.IsNullOrEmpty(folder) ? null : Path.Combine(folder, "KeyDeck.lnk");
        }

        dynamic Shortcut()
        {
            if (path == null) throw new DirectoryNotFoundException();
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", true));
            return shell.CreateShortcut(path);
        }

        public bool Enabled {
            get {
                if (!File.Exists(path)) return false;
                dynamic link = Shortcut();
                return string.Equals((string)link.TargetPath, exe, StringComparison.OrdinalIgnoreCase) &&
                    (string)link.Arguments == "--tray";
            }
            set {
                if (value == Enabled) return;
                if (!value) { File.Delete(path); return; }
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                dynamic link = Shortcut();
                if (File.Exists(path) && ((string)link.Arguments != "--tray" ||
                    !string.Equals(Path.GetFileName((string)link.TargetPath), Path.GetFileName(exe), StringComparison.OrdinalIgnoreCase)))
                    throw new IOException("启动目录中已有同名快捷方式。");
                link.TargetPath = exe;
                link.WorkingDirectory = Path.GetDirectoryName(exe);
                link.Arguments = "--tray";
                link.Description = "KeyDeck · 登录后在系统托盘运行";
                link.Save();
                if (!Enabled) throw new IOException("无法保存启动快捷方式。");
            }
        }
    }
}
