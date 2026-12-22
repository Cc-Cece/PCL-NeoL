using System;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace NeoLCore
{
    /// <summary>
    /// 邀请码验证结果。
    /// </summary>
    public sealed class InviteVerifyResult
    {
        public bool Ok { get; set; }
        public string Name { get; set; } = string.Empty;
        public bool Admin { get; set; }
        public string MumbleHost { get; set; } = string.Empty;
        public int MumblePort { get; set; }
        public string MumbleFallbackHost { get; set; } = string.Empty;
        public int MumbleFallbackPort { get; set; }
        public string ErrorMessage { get; set; } = string.Empty;
    }

    /// <summary>
    /// 邀请码验证客户端。所有网络与解析异常均内部捕获，不向 UI 抛出。
    /// </summary>
    public sealed class InviteClient
    {
        public const string DefaultVerifyUrl = "https://relay.insar.top/invite/verify";

        private static readonly HttpClient SharedHttpClient = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(10)
        };

        private readonly string _verifyUrl;

        public InviteClient(string verifyUrl = DefaultVerifyUrl)
        {
            _verifyUrl = string.IsNullOrWhiteSpace(verifyUrl) ? DefaultVerifyUrl : verifyUrl.Trim();
        }

        /// <summary>
        /// 向验证服务提交连接请求：免码时只带游戏名返回普通成员；
        /// 带管理员码时返回码绑定名与管理员标志。远端开关恢复验码模式时免码会被拒。
        /// </summary>
        public async Task<InviteVerifyResult> VerifyAsync(string code, string requestedName = "", CancellationToken cancellationToken = default)
        {
            var trimmed = (code ?? string.Empty).Trim();
            var gameName = (requestedName ?? string.Empty).Trim();
            if (trimmed.Length == 0 && gameName.Length == 0)
            {
                return new InviteVerifyResult
                {
                    Ok = false,
                    ErrorMessage = "请先在启动器里设置游戏账号名"
                };
            }

            try
            {
                var payload = JsonConvert.SerializeObject(new { code = trimmed, name = gameName });
                using var content = new StringContent(payload, Encoding.UTF8, "application/json");
                using var response = await SharedHttpClient.PostAsync(_verifyUrl, content, cancellationToken).ConfigureAwait(false);
                var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);

                if (string.IsNullOrWhiteSpace(body))
                {
                    return new InviteVerifyResult
                    {
                        Ok = false,
                        ErrorMessage = $"验证服务返回空响应（HTTP {(int)response.StatusCode}）"
                    };
                }

                var json = JObject.Parse(body);
                var ok = json.Value<bool?>("ok") ?? false;
                if (!ok)
                {
                    var serverMsg = json.Value<string>("error") ?? json.Value<string>("message");
                    var friendly = serverMsg switch
                    {
                        "code_required" => "语音频道已恢复邀请码模式，请输入邀请码",
                        "invalid_code" => "管理员码无效，请检查后重试（普通成员可清空直接连接）",
                        "invalid_name" => "游戏账号名不合法，请改名后重试",
                        _ => string.IsNullOrWhiteSpace(serverMsg) ? "连接语音失败" : serverMsg!
                    };
                    return new InviteVerifyResult
                    {
                        Ok = false,
                        ErrorMessage = friendly
                    };
                }

                var name = (json.Value<string>("name") ?? string.Empty).Trim();
                var admin = json.Value<bool?>("admin") ?? false;
                var mumble = json["mumble"] as JObject;
                var host = (mumble?.Value<string>("host") ?? string.Empty).Trim();
                var port = mumble?.Value<int?>("port") ?? 0;

                if (name.Length == 0 || host.Length == 0 || port <= 0)
                {
                    return new InviteVerifyResult
                    {
                        Ok = false,
                        ErrorMessage = "验证响应缺少必要的语音连接参数"
                    };
                }

                var mumbleFallback = json["mumbleFallback"] as JObject;
                var fallbackHost = (mumbleFallback?.Value<string>("host") ?? string.Empty).Trim();
                var fallbackPort = mumbleFallback?.Value<int?>("port") ?? 0;
                var ordered = MigrationEndpoints.OrderMumbleEndpoints(host, port, fallbackHost, fallbackPort);

                return new InviteVerifyResult
                {
                    Ok = true,
                    Name = name,
                    Admin = admin,
                    MumbleHost = ordered.PrimaryHost,
                    MumblePort = ordered.PrimaryPort,
                    MumbleFallbackHost = ordered.FallbackHost,
                    MumbleFallbackPort = ordered.FallbackPort
                };
            }
            catch (OperationCanceledException)
            {
                return new InviteVerifyResult
                {
                    Ok = false,
                    ErrorMessage = cancellationToken.IsCancellationRequested ? "已取消验证" : "验证请求超时，请检查网络"
                };
            }
            catch (HttpRequestException ex)
            {
                return new InviteVerifyResult
                {
                    Ok = false,
                    ErrorMessage = $"无法连接验证服务：{ex.Message}"
                };
            }
            catch (JsonException)
            {
                return new InviteVerifyResult
                {
                    Ok = false,
                    ErrorMessage = "验证服务响应格式异常"
                };
            }
            catch (Exception ex)
            {
                return new InviteVerifyResult
                {
                    Ok = false,
                    ErrorMessage = $"验证失败：{ex.Message}"
                };
            }
        }
    }
}
