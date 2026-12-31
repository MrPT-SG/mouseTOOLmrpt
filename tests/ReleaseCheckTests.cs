using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace mouseTOOLmrpt
{
    internal static class ReleaseCheckTests
    {
        static int checks;

        static void Expect(bool ok, string name)
        {
            if (!ok) throw new InvalidOperationException(name);
            checks++;
        }

        // 使用模拟响应，不访问 GitHub。
        sealed class Reply : HttpMessageHandler
        {
            public int Status;
            public string Body;
            public bool ValidRequest;

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
            {
                ValidRequest = request.Method == HttpMethod.Get && request.Content == null &&
                    request.RequestUri.AbsoluteUri == "https://api.github.com/repos/" + ReleaseCheck.Repository + "/releases/latest" &&
                    request.Headers.Authorization == null && !request.Headers.Contains("Cookie") &&
                    request.Headers.UserAgent.ToString() == "mouseTOOLmrpt/" + ReleaseCheck.Current;
                if (Status == -1) throw new HttpRequestException();
                if (Status == -2) throw new TaskCanceledException();
                return Task.FromResult(new HttpResponseMessage((HttpStatusCode)Status) { Content = new StringContent(Body) });
            }
        }

        static ReleaseCheck.Result Run(int status, string data)
        {
            var fake = new Reply { Status = status, Body = data };
            var result = ReleaseCheck.RequestAsync(fake, CancellationToken.None).GetAwaiter().GetResult();
            if (!fake.ValidRequest) throw new InvalidOperationException("Unexpected request");
            return result;
        }

        static string Json(string version)
        {
            return "{\"body\":\"ignore this\",\"tag_name\":\"" + version + "\",\"prerelease\":false,\"draft\":false}";
        }

        public static void Main()
        {
            Expect(ReleaseCheck.ParseVersion(ReleaseCheck.Current) == typeof(ReleaseCheck).Assembly.GetName().Version, "version stamp");
#if UI_PREVIEW || BETA_BUILD
            Expect(ReleaseCheck.IsPreview && ReleaseCheck.BuildLabel != ReleaseCheck.Current &&
                ReleaseCheck.PreviewTitle.Length > 0, "preview build label");
#else
            Expect(!ReleaseCheck.IsPreview && ReleaseCheck.BuildLabel == ReleaseCheck.Current &&
                ReleaseCheck.PreviewTitle.Length == 0, "release build label");
#endif
            Expect(ReleaseCheck.ParseVersion("v2026.1.3") == ReleaseCheck.ParseVersion("2026.1.3.0"), "normalize");
            Expect(ReleaseCheck.ParseVersion("v2026.12.1.10") > ReleaseCheck.ParseVersion("V2026.12.1.9"), "numeric revision");
            Expect(ReleaseCheck.ParseVersion("2027.1.1") > ReleaseCheck.ParseVersion("2026.12.31"), "year");
            foreach (string tag in new string[] { null, "", "v", "v1.2", "v1.2.3-rc", "1.2.3.4.5", "v1.2.3\n", "../1.2.3", "0011234.1.2" })
                Expect(ReleaseCheck.ParseVersion(tag) == null, "bad tag " + tag);
            var newer = Run(200, Json("v9999.1.2.3"));
            Expect(newer.HasUpdate && newer.Message.Contains("9999.1.2.3"), "newer");
            Expect(Run(200, Json("v" + ReleaseCheck.Current)).Message == "已是最新版", "same");
            Expect(Run(200, Json("v1.0.0")).Message == "暂无更新", "older");
            Expect(!Run(200, Json("v9999.9.9").Replace("draft\":false","draft\":true")).HasUpdate, "draft");
            Expect(!Run(200, Json("v9999.9.9").Replace("prerelease\":false","prerelease\":true")).HasUpdate, "preview");
            foreach (string body in new[] { "{}", "null", "<html>", "", Json("test"), "{\"tag_name\":\"v9999.1.1\"}" })
            {
                var result = Run(200, body);
                Expect(!result.HasUpdate && result.Message != "已是最新版", "malformed");
            }
            foreach (int status in new[] { 301, 403, 404, 429, 500, 502, -1, -2 })
            {
                var result = Run(status, Json("v9999.1.1"));
                Expect(!result.HasUpdate && result.Message != "已是最新版", "failure " + status);
            }
            using (var cancel = new CancellationTokenSource())
            {
                cancel.Cancel();
                var reply = new Reply { Status = 200, Body = Json("v9999.1.1") };
                var result = ReleaseCheck.RequestAsync(reply, cancel.Token).GetAwaiter().GetResult();
                Expect(!result.HasUpdate && !reply.ValidRequest && result.Message == "已取消", "cancelled");
            }
            Console.WriteLine("Release checks passed: " + checks);
        }
    }
}
