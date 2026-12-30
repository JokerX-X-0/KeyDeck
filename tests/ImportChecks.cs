using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace KeyDeck
{
    partial class Tests
    {
        static void Imports(Desktop ui, Store store, string path)
        {
            var url = new Uri(SchoolProfile.Page);
            const string pair = "[\"81724\",\"12.5k\"]";
            foreach (string bad in new[] { "http://aiapi.usst.edu.cn/profile", "https://aiapi.usst.edu.cn.example.org/profile",
                "https://example.org@aiapi.usst.edu.cn/profile", "https://aiapi.usst.edu.cn:8888/profile" })
                Check(!SchoolProfile.IsSchoolSite(new Uri(bad)), "reject untrusted address");
            Check(SchoolProfile.IsKeysPage(new Uri("https://aiapi.usst.edu.cn/keys")) &&
                !SchoolProfile.CanInspect(new Uri("https://aiapi.usst.edu.cn/keys")), "no page reader on key management page");
            foreach (string bad in new[] { "https://sso.usst.edu.cn/keys", "https://aiapi.usst.edu.cn/keys/other",
                "http://aiapi.usst.edu.cn/keys", "https://aiapi.usst.edu.cn.example.org/keys" })
                Check(!SchoolProfile.IsKeysPage(new Uri(bad)), "reject other locations for key import");
            Check(!SchoolProfile.CanInspect(new Uri("https://aiapi.usst.edu.cn/login")) &&
                !SchoolProfile.CanInspect(new Uri("https://sso.usst.edu.cn/profile")), "no script on login or other campus sites");
            Check(SchoolProfile.Parse(new Uri("https://aiapi.usst.edu.cn/dashboard"), pair) == null, "profile required");
            foreach (string bad in new[] { "null", "{}", "[\"81724\"]", "[\"\",\"20\"]", "[\"0\",\"3\"]", "[\"123\",\"-1\"]", "[\"123\",\"--\"]" })
                Check(SchoolProfile.Parse(url, bad) == null, "reject incomplete or invalid profile");
            Check(SchoolProfile.Parse(url, "[\"81724\",\"12.5k\",\"true\"]") == null, "reject ambiguous check-in value");
            var p = SchoolProfile.Parse(url, "[\"81724\",\"12.5k\",true]");
            Check(p != null && p.Id == "81724" && p.Balance == 12500 && p.CheckedIn, "recognize account ID and k balance");

            var w = ui.Window;
            Action<string> click = name => ((Button)w.FindName(name)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var fields = (StackPanel)w.FindName("Fields");
            ui.ConfirmImport(p);
            ((Border)w.FindName("Toast")).Visibility = Visibility.Collapsed;
            Check(!fields.Children.OfType<CheckBox>().Any(), "cannot mark a check-in on import");
            Render(w, "import");
            click("Cancel");
            Check(store.Read().Accounts.Count == 3, "cancel does not add account");
            ui.ConfirmImport(p);
            click("Save");
            var saved = new Store(path).Read().Accounts.Last();
            Check(saved.PlatformId == "81724" && saved.Balance == 12500, "import persisted");
            store.SetAccount(3, "已关联");
            Check(store.Read().Accounts[3].PlatformId == "81724" && store.Read().Accounts[3].Balance == 12500, "editing preserves ID and balance");
            Reject(() => store.SetAccount(-1, "另一条", p), "no duplicate platform ID");
            Reject(() => store.SetAccount(3, "已关联", SchoolProfile.Parse(url,"[\"714\",\"0\"]")), "no cross-account overwrite");
            ui.ConfirmImport(SchoolProfile.Parse(url, "[\"81724\",\"0\"]"));
            ((Border)w.FindName("Toast")).Visibility = Visibility.Collapsed;
            Render(w, "updated");
            click("Save");
            var snapshot = store.Read();
            Check(snapshot.Accounts.Count == 4 && snapshot.Accounts[3].Balance == 0 &&
                snapshot.Accounts[3].CheckedInOn == Store.Day && snapshot.Accounts[3].Name == "已关联",
                "refresh replaces balance, keeps alias and verified check-in");
            ui.ConfirmImport(SchoolProfile.Parse(url, "[\"481\",\"123万\"]"));
            fields.Children.OfType<ComboBox>().Single().SelectedIndex = 1;
            click("Save");
            var linked = store.Read().Accounts;
            Check(linked.Count == 4 && linked[1].PlatformId == "481" && linked[1].Name == "实验记录"
                && linked[1].Balance == 1230000, "only explicitly selected old record linked");
            var session = BrowserRuntime.NewProfile();
            Reject(() => store.RefreshBalance(3, p, "../Default"), "invalid profile name rejected");
            Reject(() => store.RefreshBalance(3, SchoolProfile.Parse(url, "[\"714\",\"345\"]"), session),
                "wrong account cannot refresh a balance");
            Check(store.Read().Accounts[3].Balance == 0 && store.Read().Accounts[3].BrowserProfile == null,
                "failed refresh preserves previous record");
            store.RefreshBalance(3, p, session);
            var after = new Store(path).Read().Accounts[3];
            Check(after.BrowserProfile == session && after.Balance == 12500 && after.Name == "已关联" && after.CheckedInOn == Store.Day,
                "first refresh of an older account saves profile and keeps metadata");
            Reject(() => store.RefreshBalance(0, SchoolProfile.Parse(url, "[\"16\",\"0\"]"), session),
                "profiles cannot be shared between records");
            store.SetAccount(3, "已关联");
            Check(store.Read().Accounts[3].BrowserProfile == session, "editing preserves linked profile");
            store.RefreshBalance(3, SchoolProfile.Parse(url, "[\"81724\",\"0\"]"), session);
            Check(new Store(path).Read().Accounts[3].Balance == 0, "refresh accepts zero without import dialog");
            Check(store.Read().Active.PlatformId == "16" && store.Read().Active.ApiKey == "example-token-1", "refresh never changes school API key");
        }
    }
}
