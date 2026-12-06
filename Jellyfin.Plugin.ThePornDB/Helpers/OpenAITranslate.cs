using System;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace ThePornDB.Helpers
{
    /// <summary>
    /// 刮削时用 OpenAI 兼容接口把标题/简介翻成简体中文。
    /// 设置来源有两处，优先级从高到低：
    /// 1) 插件设置页里保存的配置（Emby 内存对象，保存后立即生效，需填 API Key 才算启用）
    /// 2) 独立配置文件 tpdb-translate.json（不填 Key 时的备用，改文件热加载）
    /// 任何失败都不影响刮削本身。
    /// </summary>
    internal static class OpenAITranslate
    {
        private const string SettingsPath = "/var/lib/emby/plugins/configurations/tpdb-translate.json";

        private static readonly HttpClient Client = new HttpClient { Timeout = TimeSpan.FromSeconds(900) };
        private static readonly object Sync = new object();

        private static TranslateSettings cached;
        private static DateTime cachedStamp = DateTime.MinValue;

        internal sealed class TranslateSettings
        {
            public bool Enabled { get; set; }

            public string BaseUrl { get; set; }

            public string ApiKey { get; set; }

            public string Model { get; set; }

            public bool TranslateTitle { get; set; }

            public bool TranslateOverview { get; set; }

            public bool SkipIfChinese { get; set; }

            /// <summary>是否在抓取阶段就翻译（默认 false：改由回写服务统一翻，避免翻两次花钱）</summary>
            public bool PluginScrapeTranslate { get; set; }
        }

        /// <summary>
        /// 插件设置页保存的配置（Emby 内存对象，保存后立即生效）。
        /// 只有在设置了 API Key 时才算数，否则视为未启用，回落到独立配置文件。
        /// </summary>
        private static TranslateSettings FromPluginConfiguration()
        {
            try
            {
                var cfg = Plugin.Instance?.Configuration;
                if (cfg == null || string.IsNullOrWhiteSpace(cfg.OpenAIApiKey))
                {
                    return null;
                }

                return new TranslateSettings
                {
                    Enabled = cfg.TranslateEnabled,
                    BaseUrl = string.IsNullOrWhiteSpace(cfg.OpenAIBaseUrl)
                        ? "https://api.openai.com/v1"
                        : cfg.OpenAIBaseUrl.Trim(),
                    ApiKey = cfg.OpenAIApiKey.Trim(),
                    Model = string.IsNullOrWhiteSpace(cfg.OpenAIModel)
                        ? "gpt-4o-mini"
                        : cfg.OpenAIModel.Trim(),
                    TranslateTitle = cfg.TranslateTitle,
                    TranslateOverview = cfg.TranslateOverview,
                    SkipIfChinese = cfg.TranslateSkipIfChinese,
                    PluginScrapeTranslate = true
                };
            }
            catch (Exception e)
            {
                Logger.Warning($"读取插件配置失败: {e.Message}");
                return null;
            }
        }

        private static TranslateSettings LoadSettings()
        {
            // 插件设置页里填了 API Key 就以它为准（保存后无需重启）
            var fromPlugin = FromPluginConfiguration();
            if (fromPlugin != null)
            {
                return fromPlugin;
            }

            try
            {
                var info = new FileInfo(SettingsPath);
                if (info.Exists)
                {
                    lock (Sync)
                    {
                        if (info.LastWriteTimeUtc == cachedStamp && cached != null)
                        {
                            return cached;
                        }

                        var parsed = JsonConvert.DeserializeObject<TranslateSettings>(File.ReadAllText(SettingsPath));
                        if (parsed != null)
                        {
                            if (string.IsNullOrWhiteSpace(parsed.BaseUrl))
                            {
                                parsed.BaseUrl = "https://api.openai.com/v1";
                            }

                            if (string.IsNullOrWhiteSpace(parsed.Model))
                            {
                                parsed.Model = "gpt-4o-mini";
                            }

                            cached = parsed;
                            cachedStamp = info.LastWriteTimeUtc;
                            return parsed;
                        }
                    }
                }
            }
            catch (Exception e)
            {
                Logger.Warning($"读取翻译设置失败: {e.Message}");
            }

            return null;
        }

        private static bool HasChinese(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return false;
            }

            foreach (var c in text)
            {
                if (c >= 0x4E00 && c <= 0x9FFF)
                {
                    return true;
                }
            }

            return false;
        }

        public static async Task<(string Title, string Overview)> TranslateAsync(string title, string overview, CancellationToken cancellationToken)
        {
            var s = LoadSettings();
            if (s == null || !s.Enabled || !s.PluginScrapeTranslate || string.IsNullOrWhiteSpace(s.ApiKey))
            {
                return (title, overview);
            }

            var needTitle = s.TranslateTitle && !string.IsNullOrWhiteSpace(title)
                            && (!s.SkipIfChinese || !HasChinese(title));
            var needOverview = s.TranslateOverview && !string.IsNullOrWhiteSpace(overview)
                               && (!s.SkipIfChinese || !HasChinese(overview));
            if (!needTitle && !needOverview)
            {
                return (title, overview);
            }

            try
            {
                var baseUrl = s.BaseUrl.TrimEnd('/');
                var payload = new JObject
                {
                    ["model"] = s.Model,
                    ["temperature"] = 0.2,
                    ["response_format"] = new JObject
                    {
                        ["type"] = "json_schema",
                        ["json_schema"] = new JObject
                        {
                            ["name"] = "metadata",
                            ["schema"] = new JObject
                            {
                                ["type"] = "object",
                                ["properties"] = new JObject
                                {
                                    ["title"] = new JObject { ["type"] = "string" },
                                    ["overview"] = new JObject { ["type"] = "string" }
                                },
                                ["required"] = new JArray("title", "overview"),
                                ["additionalProperties"] = false
                            }
                        }
                    },
                    ["messages"] = new JArray
                    {
                        new JObject
                        {
                            ["role"] = "system",
                            ["content"] = "你是成人影片元数据的翻译助手。把用户给出的标题(title)和简介(overview)翻译成通顺自然的简体中文。"
                                          + "要求：符合中文表达习惯，避免逐字直译和生硬语序，行业用语用中文常见说法；"
                                          + "番号、片商名保持原样；人名保留英文原名；不要添加原文没有的情节；简介译成一段、不分段；"
                                          + "只输出 JSON，格式为 {\"title\":\"...\",\"overview\":\"...\"}，不需要翻译的字段原样返回原文。"
                        },
                        new JObject
                        {
                            ["role"] = "user",
                            ["content"] = JsonConvert.SerializeObject(new
                            {
                                title = needTitle ? title : string.Empty,
                                overview = needOverview ? overview : string.Empty
                            })
                        }
                    }
                };

                using (var req = new HttpRequestMessage(HttpMethod.Post, baseUrl + "/chat/completions"))
                {
                    req.Content = new StringContent(payload.ToString(), Encoding.UTF8, "application/json");
                    req.Headers.Add("Authorization", "Bearer " + s.ApiKey);

                    using (var resp = await Client.SendAsync(req, cancellationToken).ConfigureAwait(false))
                    {
                        var body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                        if (!resp.IsSuccessStatusCode)
                        {
                            Logger.Warning($"翻译请求失败 HTTP {(int)resp.StatusCode}: {Truncate(body, 200)}");
                            return (title, overview);
                        }

                        var content = (string)JObject.Parse(body)["choices"]?[0]?["message"]?["content"];
                        if (string.IsNullOrWhiteSpace(content))
                        {
                            return (title, overview);
                        }

                        var parsed = JObject.Parse(CleanFence(content));
                        var newTitle = needTitle ? (string)parsed["title"] : null;
                        var newOverview = needOverview ? (string)(parsed["overview"] ?? parsed["content"] ?? parsed["description"]) : null;

                        return (string.IsNullOrWhiteSpace(newTitle) ? title : newTitle.Trim(),
                                string.IsNullOrWhiteSpace(newOverview) ? overview : newOverview.Trim());
                    }
                }
            }
            catch (Exception e)
            {
                Logger.Warning($"翻译异常: {e.Message}");
                return (title, overview);
            }
        }

        private static string CleanFence(string content)
        {
            content = content.Trim();
            if (!content.StartsWith("```", StringComparison.Ordinal))
            {
                return content;
            }

            var idx = content.IndexOf('\n');
            if (idx > 0)
            {
                content = content.Substring(idx + 1);
            }

            return content.Trim().TrimEnd('`').Trim();
        }

        private static string Truncate(string s, int n)
            => string.IsNullOrEmpty(s) || s.Length <= n ? s : s.Substring(0, n);
    }
}
