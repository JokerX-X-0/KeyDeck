using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace KeyDeck
{
    public sealed class ClientApi : IDisposable
    {
        public const string BaseUrl = "http://127.0.0.1:17853/v1";
        const string SchoolUrl = "https://aiapi.usst.edu.cn/v1";
        const int MaxBytes = 8 * 1024 * 1024;
        readonly Store store;
        readonly HttpListener listener = new HttpListener();
        readonly HttpClient http;
        readonly CancellationTokenSource stop = new CancellationTokenSource();

        public ClientApi(Store store, HttpMessageHandler handler = null)
        {
            this.store = store;
            http = new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
            http.Timeout = TimeSpan.FromMinutes(5);
            listener.Prefixes.Add(BaseUrl + "/");
        }

        public void Start()
        {
            store.ClientKey(false);
            listener.Start();
            Task.Run((Func<Task>)Accept);
        }

        async Task Accept()
        {
            try {
                while (listener.IsListening) {
                    var context = await listener.GetContextAsync();
                    ThreadPool.QueueUserWorkItem(async _ => await Handle(context));
                }
            } catch (ObjectDisposedException) { }
              catch (HttpListenerException) { }
        }

        static void Json(HttpListenerResponse res, int status, object obj)
        {
            var body = Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(obj));
            res.StatusCode = status;
            res.ContentType = "application/json; charset=utf-8";
            res.ContentLength64 = body.Length;
            res.OutputStream.Write(body, 0, body.Length);
        }

        async Task Handle(HttpListenerContext context)
        {
            var req = context.Request;
            var res = context.Response;
            try {
                res.Headers["Cache-Control"] = "no-store";
                if (!IPAddress.IsLoopback(req.RemoteEndPoint.Address) || req.Headers["Origin"] != null)
                    throw new Problem("仅支持本机桌面客户端。", 403);
                if (req.Headers["Authorization"] != "Bearer " + store.ClientKey(false))
                    throw new Problem("请检查本机接入密钥。", 401);
                string path = req.Url.AbsolutePath;
                if (req.HttpMethod == "GET" && path == "/v1/models") {
                    await ListModels(res);
                    return;
                }
                if (req.HttpMethod != "POST" || path != "/v1/chat/completions")
                    throw new Problem("不支持此接口。", 404);
                await Forward(res, await ReadPayload(req));
            } catch (Exception e) {
                try {
                    var issue = e as Problem;
                    int code = issue != null ? issue.Status : e is OperationCanceledException ? 504 : 502;
                    var message = issue != null ? issue.Message : code == 504 ? "请求超时或已取消。" : "转发失败，请检查网络和本机存储。";
                    Json(res, code, new { error = new { message, type = "request_error", code } });
                } catch { /* Client disconnected or streaming headers have already been sent. */ }
            } finally {
                try { res.Close(); } catch (Exception) { }
            }
        }

        static async Task<Dictionary<string, object>> ReadPayload(HttpListenerRequest req)
        {
            if (req.ContentLength64 > MaxBytes) throw new Problem("请求超过 8 MiB。", 413);
            using (var buffer = new MemoryStream()) {
                byte[] bytes = new byte[16384];
                int count;
                while ((count = await req.InputStream.ReadAsync(bytes, 0, bytes.Length)) > 0) {
                    if (buffer.Length + count > MaxBytes) throw new Problem("请求超过 8 MiB。", 413);
                    buffer.Write(bytes, 0, count);
                }
                try {
                    var json = new JavaScriptSerializer { MaxJsonLength = MaxBytes };
                    var payload = json.DeserializeObject(Encoding.UTF8.GetString(buffer.ToArray()).TrimStart('\uFEFF')) as Dictionary<string, object>;
                    if (payload != null) return payload;
                } catch (ArgumentException) { }
                  catch (InvalidOperationException) { }
                throw new Problem("需要 JSON 对象。");
            }
        }

        static void CheckResponse(HttpResponseMessage upstream)
        {
            if (upstream.IsSuccessStatusCode) return;
            int code = (int)upstream.StatusCode;
            string detail = code == 429 ? "服务限流或配额不足。" : code == 401 || code == 403 ?
                "请核对当前账号的密钥和模型权限。" : "请刷新当前账号的模型列表并检查请求参数。";
            throw new Problem("上理平台返回 " + code + "，" + detail, code >= 400 ? code : 502);
        }

        async Task ListModels(HttpListenerResponse res)
        {
            using (var msg = new HttpRequestMessage(HttpMethod.Get, SchoolUrl + "/models")) {
                msg.Headers.Authorization = new AuthenticationHeaderValue("Bearer", store.Read().ActiveKey());
                using (var upstream = await http.SendAsync(msg, stop.Token)) {
                    CheckResponse(upstream);
                    var json = new JavaScriptSerializer { MaxJsonLength = MaxBytes };
                    var root = json.DeserializeObject(await upstream.Content.ReadAsStringAsync()) as Dictionary<string, object>;
                    object data;
                    if (root == null || !root.TryGetValue("data", out data) || !(data is object[]))
                        throw new Problem("上理平台未返回可用的模型列表。", 502);
                    var items = ((object[])data).OfType<Dictionary<string, object>>()
                        .Where(item => item.ContainsKey("id")).Select(item => item["id"] as string)
                        .Where(id => !string.IsNullOrWhiteSpace(id)).Distinct()
                        .Select(id => new { id, @object = "model", created = 0, owned_by = "usst" }).ToArray();
                    Json(res, 200, new { @object = "list", data = items });
                }
            }
        }

        async Task Forward(HttpListenerResponse res, Dictionary<string, object> payload)
        {
            object value;
            if (!payload.TryGetValue("model", out value) || string.IsNullOrWhiteSpace(value as string))
                throw new Problem("请在 Agent 中选择要调用的模型。");
            var json = new JavaScriptSerializer { MaxJsonLength = MaxBytes * 2 };
            using (var msg = new HttpRequestMessage(HttpMethod.Post, SchoolUrl + "/chat/completions")) {
                msg.Content = new StringContent(json.Serialize(payload), Encoding.UTF8, "application/json");
                string month;
                msg.Headers.Authorization = new AuthenticationHeaderValue("Bearer", store.Reserve(out month));
                using (var upstream = await http.SendAsync(msg, HttpCompletionOption.ResponseHeadersRead, stop.Token)) {
                    CheckResponse(upstream);
                    res.StatusCode = (int)upstream.StatusCode;
                    var type = upstream.Content.Headers.ContentType;
                    long tokens;
                    if (type != null && type.MediaType == "text/event-stream") {
                        res.ContentType = "text/event-stream; charset=utf-8";
                        res.SendChunked = true;
                        tokens = await StreamEvents(upstream, res);
                    } else {
                        var bytes = await upstream.Content.ReadAsByteArrayAsync();
                        tokens = TokenCount(Encoding.UTF8.GetString(bytes));
                        res.ContentType = "application/json; charset=utf-8";
                        res.ContentLength64 = bytes.Length;
                        await res.OutputStream.WriteAsync(bytes, 0, bytes.Length);
                    }
                    if (tokens >= 0) store.Usage(month, tokens);
                }
            }
        }

        static async Task<long> StreamEvents(HttpResponseMessage upstream, HttpListenerResponse res)
        {
            long count = -1;
            using (var reader = new StreamReader(await upstream.Content.ReadAsStreamAsync(), Encoding.UTF8))
            using (var writer = new StreamWriter(res.OutputStream, new UTF8Encoding(false), 4096, true)) {
                writer.NewLine = "\n";
                string line;
                while ((line = await reader.ReadLineAsync()) != null) {
                    if (line.StartsWith("data:", StringComparison.Ordinal) && line.Contains("\"usage\"")) {
                        long n = TokenCount(line.Substring(5).Trim());
                        if (n >= 0) count = n;
                    }
                    await writer.WriteLineAsync(line);
                    if (line.Length == 0) await writer.FlushAsync();
                }
            }
            return count;
        }

        static long TokenCount(string data)
        {
            if (!data.Contains("\"total_tokens\"")) return -1;
            try {
                var root = new JavaScriptSerializer { MaxJsonLength = MaxBytes * 2 }.DeserializeObject(data) as Dictionary<string, object>;
                object usage, total;
                long n;
                if (root != null && root.TryGetValue("usage", out usage) && usage is Dictionary<string, object>
                    && ((Dictionary<string, object>)usage).TryGetValue("total_tokens", out total)
                    && long.TryParse(Convert.ToString(total), out n) && n >= 0) return n;
            } catch (ArgumentException) { }
              catch (InvalidOperationException) { }
            return -1;
        }

        public void Dispose()
        {
            stop.Cancel();
            listener.Close();
            http.Dispose();
        }
    }
}
