using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

[assembly: AssemblyTitle("mouseTOOLmrpt")]
[assembly: AssemblyProduct("mouseTOOLmrpt")]
[assembly: AssemblyVersion(mouseTOOLmrpt.ReleaseCheck.Current)]
[assembly: AssemblyFileVersion(mouseTOOLmrpt.ReleaseCheck.Current)]
[assembly: AssemblyInformationalVersion(mouseTOOLmrpt.ReleaseCheck.BuildLabel)]

namespace mouseTOOLmrpt
{
    // 只在用户点击时请求公开的正式版信息。浏览器只打开项目自己的发布页。
    internal static class ReleaseCheck
    {
        internal const string Current = "2026.12.31.2";
#if BETA_BUILD
        const string BetaNumber = "3";
        internal const string BuildLabel = Current + "-beta." + BetaNumber;
        internal const string PreviewTitle = "Beta " + BetaNumber;
#elif UI_PREVIEW
        const string PreviewNumber = "3";
        internal const string BuildLabel = Current + "-ui-preview." + PreviewNumber;
        internal const string PreviewTitle = "交互测试 " + PreviewNumber;
#else
        internal const string BuildLabel = Current;
        internal const string PreviewTitle = "";
#endif
        internal static bool IsPreview { get { return BuildLabel != Current; } }
        internal const string Repository = "MrPT-SG/mouseTOOLmrpt";
        internal const string DownloadPage = "https://github.com/" + Repository + "/releases/latest";
        const string Endpoint = "https://api.github.com/repos/" + Repository + "/releases/latest";

        internal sealed class Result
        {
            internal readonly string Message;
            internal readonly bool HasUpdate;
            internal Result(string message, bool hasUpdate = false)
            {
                Message = message;
                HasUpdate = hasUpdate;
            }
        }

        [DataContract]
        sealed class Release
        {
            [DataMember(Name = "tag_name", IsRequired = true)] public string Tag { get; set; }
            [DataMember(Name = "draft", IsRequired = true)] public bool Draft { get; set; }
            [DataMember(Name = "prerelease", IsRequired = true)] public bool Prerelease { get; set; }
        }

        internal static Version ParseVersion(string tag)
        {
            if (string.IsNullOrEmpty(tag) || !Regex.IsMatch(tag, @"\A[vV]?[0-9]{1,5}(\.[0-9]{1,5}){2,3}\z"))
                return null;
            Version version;
            if (!Version.TryParse(tag.TrimStart('v', 'V'), out version)) return null;
            return version.Revision < 0 ? new Version(version.Major, version.Minor, version.Build, 0) : version;
        }

        internal static Result ReadRelease(byte[] body, string installed)
        {
            using (var stream = new MemoryStream(body, false))
            {
                var reader = new DataContractJsonSerializer(typeof(Release));
                var release = (Release)reader.ReadObject(stream);
                if (release == null || release.Draft || release.Prerelease)
                    return new Result("暂无正式版");
                var available = ParseVersion(release.Tag);
                var local = ParseVersion(installed);
                if (available == null || local == null) return new Result("无法识别版本号");
                if (available > local) return new Result("新版 " + release.Tag.TrimStart('v','V'), true);
                return new Result(available == local ? "已是最新版" : "暂无更新");
            }
        }

        internal static Task<Result> LatestAsync(CancellationToken cancel)
        {
            // 旧版 .NET Framework 默认协议可能没有启用 TLS 1.2。
            if ((int)ServicePointManager.SecurityProtocol != 0)
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            return RequestAsync(new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false }, cancel);
        }

        internal static async Task<Result> RequestAsync(HttpMessageHandler handler, CancellationToken cancel)
        {
            try
            {
                using (var client = new HttpClient(handler))
                {
                    cancel.ThrowIfCancellationRequested();
                    client.Timeout = TimeSpan.FromSeconds(10);
                    client.MaxResponseContentBufferSize = 512 * 1024;
                    client.DefaultRequestHeaders.UserAgent.ParseAdd("mouseTOOLmrpt/" + Current);
                    client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
                    using (var response = await client.GetAsync(Endpoint, cancel).ConfigureAwait(false))
                    {
                        cancel.ThrowIfCancellationRequested();
                        if (response.StatusCode == HttpStatusCode.NotFound) return new Result("未找到正式版");
                        if (response.StatusCode == HttpStatusCode.Forbidden || (int)response.StatusCode == 429)
                            return new Result("请求受限，请稍后重试");
                        if (!response.IsSuccessStatusCode) return new Result("检查失败，请稍后重试");
                        var body = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                        return ReadRelease(body, Current);
                    }
                }
            }
            catch (OperationCanceledException) { return new Result(cancel.IsCancellationRequested ? "已取消" : "连接超时，请重试"); }
            catch (HttpRequestException) { return new Result("无法连接 GitHub"); }
            catch (SerializationException) { return new Result("版本信息异常"); }
            catch (System.Xml.XmlException) { return new Result("版本信息异常"); }
            catch (IOException) { return new Result("读取失败，请重试"); }
        }
    }
}
