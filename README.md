# 语音许愿 VoiceWish

《杀戮尖塔 2》的非官方模组：对着麦克风喊出卡牌名，下一次给牌时这张牌真的会出现。

它不改战斗操作、不替你出牌，只做一个「许愿池」——喊了，概率判定，成了就把这张牌塞进下一次的生成点里。

- 开源许可：MIT（见 [LICENSE](LICENSE)）
- 创意工坊：<https://steamcommunity.com/sharedfiles/filedetails/?id=3851087183>
- 问题反馈：<https://github.com/eternitylarva1/VoiceWish/issues>

---

## 它做什么

念一句「恶魔形态爹」，屏幕上方浮出大字「此事已成。」，下一次卡牌奖励里就有这张牌；牌真的换进来时再补一句「已换好」。
没成会说一句「……没来。（这次 42%）」，再喊一次概率就往上走。

| 能力 | 说明 |
| --- | --- |
| 兑现位置 | 战斗奖励、商店货架、随机变形、宝箱遗物、精英遗物；事件遗物可选（默认关） |
| 许愿范围 | 默认只认本局卡池里的牌；「允许许本局不该出现的牌」打开后，别的角色的牌、状态/诅咒也能念进来 |
| 概率 | 50% 起步，每多喊一次 +15%，95% 封顶；兑现过的牌变难，最低 30% |
| 识别 | 同音字、声调、念错一两个字都能兜住；「大吉」「打鸡」也算「打击」 |
| 提示 | 屏幕上方大字回响（应验 / 落空 / 提醒），最多 4 条叠放 |
| 面板 | 愿望列表、念牌统计、下次概率，可拖动、可缩放 |
| 麦克风测试 | 音量条、正在听、最近 6 句、上次成句耗时 |
| 选麦克风 | 设置里直接点系统里的那支设备，立刻切、记进配置 |
| 隐私 | 全程离线识别（Vosk 中文小模型），不联网、不上传录音 |

完整功能、配置项与判定细节见 [docs/功能与配置.md](docs/功能与配置.md)。

---

## 安装（只想玩）

两种方式，任选其一：

1. **Steam 创意工坊**订阅本条目的 Mod（id `3851087183`）；
2. 从 [Releases](https://github.com/eternitylarva1/VoiceWish/releases) 下载 `VoiceWish-x.y.z.zip`，解压后把 `VoiceWish` 文件夹放进
   `...\Steam\steamapps\common\Slay the Spire 2\mods\`。

前置：**BaseLib ≥ 3.4.9**（配置面板宿主，工坊订阅）。

**还要开一个录音开关**：在游戏根目录（与 `SlayTheSpire2.exe` 同级）建一个 `override.cfg`，内容是

```ini
[audio]

driver/enable_input=true
```

Godot 默认不开音频输入，不写这一行麦克风拿不到声音——模组会在面板上提示「音频输入未启用」，日志里也有一行同样的字。用 `build.ps1` 安装的话它会自动补（并留 `.bak` 备份）。

首次启动会在 `%AppData%\SlayTheSpire2\VoiceWish\config.ini` 生成配置，游戏内「设置 → 模组 → 语音许愿」也能改；想验证麦克风有没有进来，「设置 → 语音许愿 → 声音 → 测试麦克风」点开看音量条。

---

## 自己构建（开发者）

需要：Windows、[.NET 9 SDK](https://dotnet.microsoft.com/download)、PowerShell 5.1 或更高、一份正版游戏。

```powershell
git clone https://github.com/eternitylarva1/VoiceWish.git
cd VoiceWish
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

`build.ps1` 会做四件事：

1. 编译 `src\VoiceWish.csproj`（游戏目录用 `-GameDir` 或环境变量 `STS2_GAME_DIR` 指定，默认指本机 Steam 安装位置）；
2. 把 `VoiceWish.dll`、`Vosk.dll`、`libvosk.dll`、MinGW 运行库、`pinyin.tsv`、`mod_image.png` 拷进 `<游戏目录>\mods\VoiceWish\`；
3. 首次运行时下载并解压 `vosk-model-small-cn-0.22`（约 42 MB，先试 hf-mirror，失败回源 alphacephei）；
4. 在游戏 exe 旁补 `override.cfg` 的 `[audio] driver/enable_input=true`（Godot 录音开关；已有则跳过，改前留 `.bak`）。

参数：

| 参数 | 作用 |
| --- | --- |
| `-GameDir <路径>` | 指定游戏目录 |
| `-Configuration Debug` | 编译 Debug 版 |
| `-NoInstall` | 只编译，不往游戏目录装 |
| `-NoModel` | 跳过模型下载（已有模型时用） |

模型下载走系统 `HTTP_PROXY` / `HTTPS_PROXY`。

---

## 项目结构

```
src/                      模组源码（C# / .NET 9）
  Boot.cs                 生命周期：注入、每帧 Tick、音频与识别调度
  ModEntry.cs             Godot 模组入口
  Wish/
    WishService.cs        许愿的判定、兑现、撤回、清空
    WishStats.cs          概率模型与念牌统计
    CardIndex.cs          卡名匹配（精确 / 包含 / LCS 模糊 / 读音兜底）
    RelicIndex.cs         遗物名匹配
    Pinyin.cs             拼音与韵母比较
    *_Patch.cs            各个生成点的 Harmony 补丁（奖励 / 商店 / 变形 / 宝箱 / 精英 / 事件）
  Ui/
    Hud.cs                面板（拖动、缩放、按钮、统计柱）
    Say.cs                屏幕上方大字回响
    MicProbe.cs           麦克风测试窗
MicPicker.cs          选麦克风的窗
  Voice/
    MicCapture.cs         麦克风采集（Godot AudioEffectCapture）
    Resampler.cs          重采样到 16 kHz 单声道
    VoskAsr.cs            识别循环、静音结句、识别器重建
  Config/                 BaseLib 配置面板
assets/
  pinyin.tsv              汉字 → 不带声调拼音（离线读音匹配用）
  words.txt               Vosk 模型词表（约 10 万词，构建时拼识别语法用）
  mod_image.png           BaseLib 配置页图标
docs/                     补充文档
  功能与配置.md           面板、概率、兑现途径、ini 全表、排错
  开发笔记.md             补丁点清单、踩过的坑、已废弃项
build.ps1                 构建 + 安装
```

---

## 原理

- **录音**：Godot `AudioStreamMicrophone` → 独立总线 → `AudioEffectCapture` → 重采样 16 kHz 单声道 → Vosk（离线）。
- **语法**：把当前场景该认的词（卡名 / 遗物名）切成词拼成 Vosk phrase 列表交给识别器，游戏内识别结果只可能是这些名字；主菜单与测试窗走自由识别。
- **拼音**：`pinyin.tsv` 做音节级比较，声调不参与，所以「卡卡 ≈ 咔咔」。
- **兑现**：全部通过 Harmony 补丁挂在原版生成点之后（`CardFactory.CreateForReward` 等），不新增卡、不改价格、不绕过稀有度规则。
- **作用域**：愿望只在当前房间有效，离开房间作废；战斗结束到奖励界面仍算同一房间；回主菜单全清。

细节见 [docs/开发笔记.md](docs/开发笔记.md)。

---

## 已知限制

- 只支持普通话；口音重、语速快、环境吵时识别率一般，短卡名（打击 / 防御）最容易被噪音碰瓷。
- 只对**能生成新卡的地方**生效。事件里「从写死小表挑一张」目前只接管了垃圾堆。
- 商店货架在**进门那一刻**生成；进店后才念的走「当场换」，要求同类型 / 同稀有度。
- 已经直接进牌库的遗物（例如奥术卷轴）事后无法追改。
- 多人未验证：卡牌侧是本地替换，两边不保证一致；宝箱遗物与精英遗物在多人下主动跳过。
- 依赖 Windows 与 Steam 版游戏本体；不改动游戏文件，但会修改游戏旁的 `override.cfg`（有备份）。

---

## 许可与第三方

本体代码以 **MIT** 发布，见 [LICENSE](LICENSE)。

本项目不包含《杀戮尖塔 2》的任何游戏资源（卡图、文本、音频均不随仓库分发），运行期通过游戏自身的程序集读取。
第三方组件的来源与许可见 [THIRD-PARTY.md](THIRD-PARTY.md)：Vosk（Apache-2.0）、`vosk-model-small-cn`（Apache-2.0）、BaseLib（仅作前置依赖，不打包）。

---

## 免责

非官方模组，与 Mega Crit Games 无关，未获其背书。使用风险自负；出问题先看 [docs/功能与配置.md](docs/功能与配置.md) 里的排错一节，再开 issue。

## 致谢

- [BaseLib](https://steamcommunity.com/sharedfiles/filedetails/?id=3737335127) —— 模组配置面板宿主
- [Vosk](https://alphacephei.com/vosk/) 与 `vosk-model-small-cn` —— 离线中文识别
- 杀戮尖塔 2 模组社区的先行者，摸清了这些补丁点
