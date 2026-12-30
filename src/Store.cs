using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace KeyDeck
{
    public sealed class Account
    {
        public string PlatformId;
        public string BrowserProfile;
        public string ApiKey;
        public string Name;
        public long Balance;
        public string Updated;
        public string CheckedInOn;
    }

    public sealed class Service
    {
        public string Key = "";
        public string[] Models = new string[0];
        public int Limit;
        public string Month;
        public long Requests, Tokens, Reported;
    }

    public sealed class Settings
    {
        public List<Account> Accounts = new List<Account>();
        public Dictionary<string, Service> Services = new Dictionary<string, Service>();
        public string ClientKey;
        public string ActivePlatformId;
        public bool ResumeApi;

        [ScriptIgnore]
        public Account Active {
            get {
                return Accounts.FirstOrDefault(a => a.PlatformId != null && a.PlatformId == ActivePlatformId &&
                    !string.IsNullOrEmpty(a.ApiKey));
            }
        }

        public string ActiveKey()
        {
            var account = Active;
            if (account == null) throw new Problem("请在 KeyDeck 中选择已绑定 API Key 的账号。", 503);
            return account.ApiKey;
        }

        [ScriptIgnore]
        public Service School { get { return Services["usst"]; } }
    }

    public class Problem : Exception
    {
        public readonly int Status;
        public Problem(string message, int status = 400) : base(message) { Status = status; }
    }

    public sealed class Store
    {
        readonly string path;
        readonly object sync = new object();
        Settings current;
        public int Revision { get; private set; }
        public string Folder { get { return Path.GetDirectoryName(path); } }

        public static DateTime Now { get { return DateTime.UtcNow.AddHours(8); } }
        public static string Day { get { return Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture); } }
        public static string Month { get { return Day.Substring(0, 7); } }

        public Store(string path)
        {
            this.path = path;
            if (File.Exists(path)) {
                byte[] plain = ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser);
                current = new JavaScriptSerializer().Deserialize<Settings>(Encoding.UTF8.GetString(plain));
                if (current == null || current.Accounts == null || current.Services == null)
                    throw new InvalidDataException();
            } else {
                current = new Settings();
            }
            if (!current.Services.ContainsKey("usst")) current.Services.Add("usst", new Service());
        }

        // Commit a complete encrypted snapshot before publishing any change to readers.
        public Settings Read()
        {
            lock (sync) {
                var json = new JavaScriptSerializer();
                var copy = json.Deserialize<Settings>(json.Serialize(current));
                var s = copy.School;
                if (s.Month != Month) {
                    s.Month = Month;
                    s.Requests = s.Tokens = s.Reported = 0;
                }
                return copy;
            }
        }

        void Change(Action<Settings> edit)
        {
            lock (sync) {
                var next = Read();
                edit(next);
                var bytes = Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(next));
                var cipher = ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser);
                Directory.CreateDirectory(Folder);
                string tmp = path + ".tmp";
                File.WriteAllBytes(tmp, cipher);
                if (File.Exists(path)) File.Replace(tmp, path, null);
                else File.Move(tmp, path);
                current = next;
                Revision++;
            }
        }

        public static long Amount(string input)
        {
            var m = Regex.Match(input.Trim().Replace('，', ','), @"^([0-9]+|[0-9]{1,3}(?:,[0-9]{3})+)(\.[0-9]+)?\s*([kK万]?)$");
            decimal n;
            if (!m.Success || !decimal.TryParse(m.Groups[1].Value.Replace(",", "") + m.Groups[2].Value,
                NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out n) || n > 999999999999999m)
                throw new Problem("无法识别平台余额。");
            var suffix = m.Groups[3].Value;
            n *= suffix == "万" ? 10000 : suffix == "" ? 1 : 1000;
            if (n > 999999999999999m || n != decimal.Truncate(n))
                throw new Problem("换算后的额度须为整数，且不能超过 15 位。");
            return (long)n;
        }

        static void ApplyBalance(Settings data, Account item, SchoolProfile profile, string browserProfile)
        {
            if (item.PlatformId != null && item.PlatformId != profile.Id)
                throw new Problem("登录的用户 ID 与所选账号不一致，余额未更新。");
            if (data.Accounts.Any(a => a != item && a.PlatformId == profile.Id))
                throw new Problem("这个平台用户 ID 已有记录，请重新登录更新。");
            if (browserProfile != null) {
                if (!BrowserRuntime.ValidProfile(browserProfile) ||
                    data.Accounts.Any(a => a != item && a.BrowserProfile == browserProfile))
                    throw new Problem("无法关联该登录状态。");
                item.BrowserProfile = browserProfile;
            }
            item.PlatformId = profile.Id;
            item.Balance = profile.Balance;
            item.Updated = Day;
            if (profile.CheckedIn) item.CheckedInOn = item.Updated;
        }

        public void RefreshBalance(int index, SchoolProfile profile, string browserProfile)
        {
            Change(data => {
                var item = data.Accounts[index];
                if (item.PlatformId == null || profile == null || browserProfile == null)
                    throw new Problem("请先登录并关联账号。");
                ApplyBalance(data, item, profile, browserProfile);
            });
        }

        public void SetAccount(int index, string name, SchoolProfile profile = null, string browserProfile = null)
        {
            if (index < 0 && profile == null) throw new Problem("请登录后添加账号。");
            name = name.Trim();
            if (name.Length == 0 || name.Length > 28 || name.StartsWith("sk-", StringComparison.OrdinalIgnoreCase))
                throw new Problem("请输入一个简短别名，请勿使用 API Key。");
            Change(data => {
                var item = index < 0 ? new Account() : data.Accounts[index];
                if (profile != null) ApplyBalance(data, item, profile, browserProfile);
                if (data.Accounts.Where((a,i) => i != index).Any(a => a.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                    throw new Problem("别名已存在，请编辑已有记录。");
                item.Name = name;
                if (index < 0) data.Accounts.Add(item);
            });
        }

        public void RemoveAccount(int index)
        {
            Change(d => {
                if (d.Accounts[index].PlatformId == d.ActivePlatformId) d.ActivePlatformId = null;
                d.Accounts.RemoveAt(index);
            });
        }

        static Account Linked(Settings data, string id)
        {
            var account = data.Accounts.FirstOrDefault(a => a.PlatformId != null && a.PlatformId == id);
            if (account == null) throw new Problem("请先登录并关联上理账号。");
            return account;
        }

        public void Bind(string id, string key, bool useLegacy)
        {
            Change(d => {
                var account = Linked(d, id);
                string token = useLegacy ? d.School.Key : key.Trim();
                if (string.IsNullOrEmpty(token) || !Regex.IsMatch(token, @"\A[!-~]{8,1024}\z") || token.StartsWith("kd-"))
                    throw new Problem("请填写该上理账号的 API Key。");
                if (d.Accounts.Any(a => a != account && a.ApiKey == token))
                    throw new Problem("这把密钥已绑定其他账号。");
                if (string.IsNullOrEmpty(account.ApiKey)) d.ActivePlatformId = id;
                account.ApiKey = token;
                if (d.School.Key == token) {
                    d.School.Key = "";
                    d.School.Models = new string[0];
                }
            });
        }

        public void Use(string id)
        {
            Change(d => {
                if (string.IsNullOrEmpty(Linked(d, id).ApiKey)) throw new Problem("请先绑定该账号的 API Key。");
                d.ActivePlatformId = id;
            });
        }

        public void Clear(string id)
        {
            Change(d => {
                Linked(d, id).ApiKey = null;
                if (d.ActivePlatformId == id) d.ActivePlatformId = null;
            });
        }

        public void SetResumeApi(bool enabled)
        {
            Change(d => d.ResumeApi = enabled);
        }

        public void SetLimit(string limit)
        {
            int cap;
            if (!int.TryParse(limit.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out cap))
                throw new Problem("每月请求上限须为非负整数。");
            Change(d => d.School.Limit = cap);
        }

        public string ClientKey(bool renew)
        {
            lock (sync) {
                if (renew || current.ClientKey == null) {
                    var bytes = new byte[32];
                    using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
                    Change(d => d.ClientKey = "kd-" + BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant());
                }
                return current.ClientKey;
            }
        }

        // Read the selected key and reserve one request under the same store lock.
        public string Reserve(out string month)
        {
            string key = null, period = null;
            Change(d => {
                key = d.ActiveKey();
                var s = d.School;
                if (s.Limit > 0 && s.Requests >= s.Limit) throw new Problem("已达到本月本机请求上限。", 429);
                s.Requests++;
                period = s.Month;
            });
            month = period;
            return key;
        }

        public void Usage(string month, long tokens)
        {
            if (tokens < 0 || month != Month) return;
            Change(d => {
                var s = d.School;
                if (s.Month == month) {
                    s.Tokens = checked(s.Tokens + tokens);
                    s.Reported++;
                }
            });
        }
    }
}
