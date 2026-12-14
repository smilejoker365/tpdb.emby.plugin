# ThePornDB for Emby

把 [ThePornDB](https://theporndb.net) 接进 Emby，作为欧美影片的元数据与图片提供方。

本项目基于 [ThePornDatabase/Jellyfin.Plugin.ThePornDB](https://github.com/ThePornDatabase/Jellyfin.Plugin.ThePornDB)，做了两件事：

- 移植到 Emby 4.10（`netstandard2.1` + `MediaBrowser.Server.Core 4.10.0.24-beta2`），保留原插件的站点、演员、合集与图片能力
- 增加刮削时的中文翻译：标题与简介可译成简体中文，接口为任意 OpenAI 兼容 API

## 功能

- 元数据：标题、简介、发行日期、片商/站点、时长、演员、标签/类型
- 图片：海报、背景、演员头像、合集图
- 匹配：场景 ID、演员 ID、文件名哈希、标题距离等多种方式，可在设置页选用
- 翻译（可选）：标题与简介翻译成简体中文，已是中文的字段可跳过

## 环境要求

- Emby Server 4.10
- ThePornDB 账号的 API Key：theporndb.net → 账号设置 → API

## 安装

1. 从 [Releases](../../releases) 下载最新的 `ThePornDB-vX.Y.Z.zip`
2. 解压到 Emby 的插件目录：
   - Linux：`/var/lib/emby/plugins/`
   - Windows：`%AppData%\Emby-Server\programdata\plugins\`
   - Docker / 群晖：对应容器挂载的 `plugins` 目录
3. 重启 Emby
4. 后台 → 插件 → ThePornDB → 设置：填入 API Key，按需打开翻译
5. 在媒体库里把 ThePornDB 加进元数据下载器 / 图片下载器，或对单部影片用「识别」

## 翻译设置

两种方式，优先用前者：

1. **插件设置页**（推荐）：填 API Key 即视为启用，保存后立即生效，不需要重启。可设置接口地址、模型名、是否翻译标题/简介、遇中文是否跳过。
2. **独立配置文件** `plugins/configurations/tpdb-translate.json`：设置页没填 Key 时作为备用，改完热加载。示例：

```json
{
  "Enabled": true,
  "BaseUrl": "https://api.openai.com/v1",
  "ApiKey": "sk-...",
  "Model": "gpt-4o-mini",
  "TranslateTitle": true,
  "TranslateOverview": true,
  "SkipIfChinese": true,
  "PluginScrapeTranslate": true
}
```

`PluginScrapeTranslate` 控制是否在刮削阶段就翻译。如果你另有回写服务统一翻译，把它设为 `false`，避免同一段文字翻两遍。

翻译失败不影响刮削本身，会保留原文。

### 专业术语对照

翻译简介时会套用一份内置的「英文 → 中文」专业术语表（85 条），让同类说法在整库统一，例如 `deep throat`→深喉、`creampie`→内射、`discipline`→调教、`rimming`→舔肛。

术语表只作译法参照：`top`、`bottom`、`side`、`shame`、`collar`、`leash`、`grinding`、`shaving`、`training`、`domination`、`submission`、`pleasure`、`impact`、`play` 这些英语常用词会先判断上下文——`top studio`（顶尖片商）、`the bottom line`（底线）、`side note`（旁注）这类普通用法照常意译，不会被硬套成「攻 / 受 / 非插入式偏好者」。表里没有的术语按通顺中文自然翻，不猜。

设置页有开关「翻译时套用专业术语对照」（默认开），不需要时关掉即可；术语表硬编码在 `Helpers/OpenAITranslate.cs`（StashDB 在 `Translate.cs`），想改直接改源码重新编译。

## 和 StashDB 插件一起用

ThePornDB 与 [StashDB 插件](https://github.com/smilejoker365/stashdb.emby.plugin) 都能提供欧美场景的元数据。**两者同时启用时，Emby 对一部影片只会采用一个提供方的结果**，不会把两边的字段合并。

建议：

- 把 **ThePornDB 排在第一位**（覆盖更全、图片更多）
- **StashDB 只作为补充**，放在其后面，仅当 TPDB 匹配不到时兜底

## 构建

需要 .NET SDK 8 或更高：

```bash
dotnet build -c Release.Emby
```

`Release.Emby` 是针对 Emby 4.10 的配置，产物在：

```
Jellyfin.Plugin.ThePornDB/bin/Release.Emby/netstandard2.1/Emby.Plugins.ThePornDB.dll
```

不装 SDK 也可以用 Docker：

```bash
docker run --rm -v "$PWD":/src -w /src mcr.microsoft.com/dotnet/sdk:8.0 \
  dotnet build -c Release.Emby Jellyfin.Plugin.ThePornDB/Jellyfin.Plugin.ThePornDB.csproj
```

`Release`（不带 `.Emby`）是原项目的 Jellyfin 构建配置，产物给 Jellyfin 用。

## 隐私

API Key 只保存在本机：插件设置（Emby 配置库）或 `plugins/configurations/tpdb-translate.json`。不会写进日志，也不会发往你填写的 API 地址以外的任何地方。翻译请求只发送当前影片的标题与简介文本。

## 许可

MIT，见 [LICENSE](LICENSE)。原始版权归 ThePornDB（2021），本仓库的修改部分版权归 smilejoker365。
