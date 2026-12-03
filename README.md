# 语音许愿 VoiceWish

对着麦克风念出卡牌名，**许愿的当下**就告诉你成没成：成了，下一场战斗的卡牌奖励里就一定有它。

它参考了「言出法随」（VoiceToPlay）的语音识别管线：Vosk 离线中文模型 + 语法约束。
和言出法随不同的是，**它不会替你出牌**，只记下你念的卡名并当场判定。

## 安装

```powershell
cd <你克隆下来的 VoiceWish 目录>
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

脚本会：

1. 编译 `src\VoiceWish.csproj`；
2. 把 `VoiceWish.dll`、`Vosk.dll`、`libvosk.dll` 及 MinGW 运行库拷到
   `<游戏目录>\mods\VoiceWish\`；
3. 下载并解压 `vosk-model-small-cn-0.22` 到 `mods\VoiceWish\models\`（约 42 MB，只需一次；
   默认先试 hf-mirror 镜像，失败再回源 alphacephei）；
4. 在游戏 exe 旁补 `override.cfg` 里的 `[audio] driver/enable_input=true`（Godot 录音开关，
   已有则跳过，改动前会留 `.bak`）。

参数：`-NoInstall` 只编译；`-NoModel` 跳过模型下载；`-GameDir <路径>` 指定游戏目录。

> 模型下载走 `HTTP_PROXY` / `HTTPS_PROXY` 环境变量，需要代理时先设好再运行。

## 使用

进游戏后左上角会出现 `语音许愿` 面板。

| 按键 | 作用 |
| --- | --- |
| `F7` | 开始 / 暂停听 |
| `F8` | 清空全部愿望 |
| `F9` | 撤销最后一个愿望 |

面板会显示：监听状态、麦克风峰值音量、当前愿望列表、最近听到的文本。

- 念「打击」「防御」这类卡名，**当下**就判定（60% 应验）：
  - 应验 → 屏幕下方浮现游戏原文的「此事已成。」，这张卡锁定，**下一场战斗的卡牌奖励里必定有一张它**（最多同时锁 5 张，兑现后消失）；
  - 落空 → 浮现「不可能！」，不进列表，可以马上再念一次重许。
  两句台词都直接取自游戏本地化（知识恶魔「知识的诅咒」/ 祭司），**跟随玩家自己的语言**，
  不做语音合成、不依赖系统 TTS，任何平台都一样。
- 点击面板里的愿望条目，会展开这张卡的**真实标题与正文**（同样来自游戏本地化，自动跟随语言）。
- 只对**当前角色卡池里存在的卡**生效，念别的角色的卡不会进愿望。

## 原理

- 录音：Godot `AudioStreamMicrophone` → 16 kHz 单声道 → `VoskRecognizer`（离线，不联网）。
- 语法：模型带 `graph/words.txt` 时，把全部卡名按词表切成词，拼成 Vosk 的 phrase 列表，
  识别结果只可能是卡名；模型没带词表时自动退化为自由识别 + 字符重合度模糊匹配。
- 许愿：命中卡名就**当场掷骰**（`WishService.TryWish`，概率 60%）；应验的进队列，
  落空的不进队列、可立刻重念；战斗奖励走 `CardFactory.CreateForReward` 时用 Harmony 后置补丁
  把队列里最早、且当前角色可得的愿望卡替换进结果（用 `RunState.CreateCard` 生成正经奖励卡）。

## 已知限制

- 只支持普通话，模型对带口音/快语速的识别率一般；背景噪音可能被误识别成短卡名。
- 只影响战斗后的**卡牌奖励**，不影响商店、事件、宝箱。
- 只在单人模式验证过设计，联机未测试。

## 排错

日志：`%AppData%\SlayTheSpire2\logs\VoiceWish.log`

- `麦克风不可用` / `audio input 未开启`：确认 `override.cfg` 里有 `enable_input = true`，重启游戏。
- `模型加载失败`：确认 `mods\VoiceWish\models\vosk-model-small-cn-0.22\` 下有 `am`、`conf`、`graph` 等目录。
- `没有卡名可识别`：说明卡牌本地化没读到，检查游戏语言与 `cards` 表。
