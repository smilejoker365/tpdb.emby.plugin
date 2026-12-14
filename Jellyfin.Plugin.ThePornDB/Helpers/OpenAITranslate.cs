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
        /// <summary>
        /// 专业术语对照（英文 → 中文）。只作译法参照：句中明显是性爱/调教语境才套用，
        /// 普通用法必须照常意译；表里没有的术语自然翻，不要猜。
        /// </summary>
        private const string Glossary =
@"training/discipline = 调教
obedience training = 服从训练
dom/master = 主导方
sub/slave = 臣服方
switch = 主导和臣服皆可
domination = 支配
submission = 臣服
rope bondage = 绳缚
shibari = 日式绳缚
turtle tie = 龟甲缚
ball gag = 口球
ring gag = 环形口塞
collar = 项圈
leash = 牵引绳
blindfold = 眼罩
bondage mitts = 束缚手套
spreader bar = 束缚撑杆
chastity cage = 贞操锁
cock ring = 阴茎锁
tail plug = 尾巴塞
butt plug = 肛塞
nipple clamps = 乳夹
bullet vibe = 跳蛋
remote vibe = 遥控跳蛋
dildo = 假阳具
spanking = 打屁股
impact play = 拍打玩法
wax play = 滴蜡
e-stim = 电击
enema = 灌肠
sensory deprivation = 感官剥夺
pet play = 宠物扮演
pup play/puppy play = 小狗扮演/犬调
kitten play = 猫调
boot worship = 靴子崇拜
foot fetish/paw fetish = 恋足/恋爪
foot worship = 舔足
shoe worship = 舔鞋
trampling = 踩踏玩法
face stepping/face trampling = 踩脸
facesitting = 坐脸
humiliation play = 羞辱玩法
verbal degradation = 言语羞辱
praise kink = 夸夸癖
shame = 羞耻
shaving = 剃毛
top = 攻
bottom = 受
versatile/vers = 互攻/可攻可受
vers top = 可攻可受偏攻
vers bottom = 可攻可受偏受
side = 非插入式偏好者
foreplay = 前戏
dirty talk = 色情挑逗式言语/说骚话
blowjob/oral = 口交
deepthroating/deep throat = 深喉
face fucking = 顶喉
cum in mouth = 口爆
swallowing semen = 吞精
facial = 颜射
rimming = 舔肛
handjob = 手交
footjob = 足交
titfuck = 乳交
thighjob = 腿交
mutual masturbation = 互相手淫
grinding = 贴身磨蹭
frotting = 阴茎互蹭
nipple stimulation = 乳头刺激
prostate stimulation = 前列腺刺激
orgasm control = 高潮控制
edging = 边缘控制
orgasm denial = 高潮剥夺
orgasm/climax = 高潮
doggy style = 后入
cowboy/riding = 骑乘
double penetration = 双插
pin down = 压在身下
thrusting = 顶撞
creampie/breeding = 内射
pull out = 体外射精
squirting = 潮吹
moaning = 呻吟
grit teeth = 咬牙
pleasure = 快感";

        private const string GlossaryIntro =
            "遇到下列术语时，按对照统一译法（英文 → 中文）：";

        private const string GlossaryContextRule =
@"这些词里有一批是英语常用词（top / bottom / switch / side / shame / collar / leash / grinding / shaving / training / domination / submission / pleasure / impact / play）。必须看上下文：只有当句子明显在讲性爱、调教或身体接触时，才用上面的专业译法；如果是普通用法——例如 top studio（顶尖片商）、the bottom line（底线）、side note（旁注）、shame about it（真可惜）、dog collar（狗项圈）、leash law（牵绳法规）、grinding coffee（磨咖啡）、shaving legs（剃腿毛）、training camp（训练营）、market domination（市场支配）、submission deadline（提交截止）、pleasure trip（愉快旅行）、impact on sales（对销量的影响）、play a role（起作用）——必须照常意译，绝不译成「攻 / 受 / 非插入式偏好者 / 羞耻 / 项圈 / 牵引绳 / 磨蹭 / 剃毛 / 调教 / 支配 / 臣服 / 快感 / 影响 / 玩法」。";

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

            /// <summary>翻译时是否套用专业术语对照（默认 true）</summary>
            public bool TranslateGlossary { get; set; } = true;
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
                    TranslateGlossary = cfg.TranslateGlossary,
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

        /// <summary>翻译用的 system 提示词：基础要求 + 术语对照（可选）+ 上下文判断规则 + 输出格式。</summary>
        private static string BuildSystemContent(bool useGlossary)
        {
            var sb = new System.Text.StringBuilder();
            sb.Append("你是成人影片元数据的翻译助手。把用户给出的标题(title)和简介(overview)翻译成通顺自然的简体中文。")
              .Append("要求：符合中文表达习惯，避免逐字直译和生硬语序，行业用语优先用下面的术语对照；")
              .Append("番号、片商名保持原样；人名保留英文原名；不要添加原文没有的情节；简介译成一段、不分段。");

            if (useGlossary)
            {
                sb.Append("\n\n").Append(GlossaryIntro).Append("\n").Append(Glossary)
                  .Append("\n\n").Append(GlossaryContextRule)
                  .Append("\n\n对照表里没有的术语按通顺中文自然翻，不要猜、不要生造；译法要服从句子通顺，");
                sb.Append("不要为了套术语破坏语序；原文没有的内容不许补。");
            }

            sb.Append("\n\n只输出 JSON，格式为 {\"title\":\"...\",\"overview\":\"...\"}；键名必须是 title 和 overview")
              .Append("（overview 不要写成 content 或 description），简介必须完整译完、不要截断；不需要翻译的字段原样返回原文。");
            return sb.ToString();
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
                            ["content"] = BuildSystemContent(s.TranslateGlossary)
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
