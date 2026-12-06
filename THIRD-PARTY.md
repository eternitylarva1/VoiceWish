# 第三方组件

本仓库**不分发**《杀戮尖塔 2》的任何游戏资源。运行期需要的游戏程序集（`sts2.dll`、`GodotSharp.dll`、`0Harmony.dll`）由使用者在编译时指定自己安装的游戏目录，构建产物里也不包含它们（`Private=false`）。

| 组件 | 用途 | 许可 | 是否随仓库分发 |
| --- | --- | --- | --- |
| [Vosk](https://alphacephei.com/vosk/)（`Vosk.dll`、`libvosk.dll`） | 离线语音识别 | Apache-2.0 | 否（NuGet 还原，构建时拷进 mod 目录） |
| [vosk-model-small-cn-0.22](https://alphacephei.com/vosk/models) | 中文小模型 | Apache-2.0 | 否（首次构建自动下载） |
| [BaseLib](https://steamcommunity.com/sharedfiles/filedetails/?id=3737335127) | 模组配置面板宿主 | 见其工坊页 | 否（前置依赖，玩家自行订阅） |
| [0Harmony](https://github.com/pardeike/Harmony) | 运行时补丁 | MIT | 否（由游戏自带） |

## assets 目录里的数据

- `assets/pinyin.tsv`：汉字 → 不带声调拼音的对照表，本项目自行整理，随 MIT 许可分发。
- `assets/words.txt`：从 `vosk-model-small-cn-0.22` 的词表中导出约 10 万词，用于拼装识别语法；来源模型为 Apache-2.0，故此文件同样按 Apache-2.0 使用。
- `assets/mod_image.png`：本项目自制图标，随 MIT 许可分发。

## 商品名

《杀戮尖塔 2》/ *Slay the Spire 2* 为 Mega Crit Games 的商标与版权作品。本项目为非官方模组，与其无隶属或背书关系。
