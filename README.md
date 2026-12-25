# Zombie Outbreak / 丧尸爆发

- [English](#english) — 1. Features · 2. Install · 3. Limits · 4. Next
- [中文](#中文) — 一、功能 · 二、安装 · 三、局限 · 四、下一步

> Cities: Skylines 1.21.2-f5 (offline / non-Steam build). 城市天际线 1.21.2-f5（离线版）. Self-made, personal use. 自制，个人使用。

## English

**Zombie Outbreak 0.7.18** — A zombie outbreak simulation: slow zombies chase and grab citizens, police cars stop and officers fight on foot, the wounded wait for ambulances.

### 1. Features

- Chase, grab, bite, turn; citizens flee, stumble and hide; commuters resume their way to work.
- Police dispatch through vanilla crime offers; officers dismount, search, rank up (rifle has its own sound).
- Wounded call ambulances; Red Alert button for Staff Required.
- Event feed, officer archive with whereabouts, sounds, speech bubbles, behaviour trace log.
- Hotkeys: Ctrl+Shift+Z panel, Ctrl+Shift+S outbreak at camera.

### 2. Install

Building on section 1, installing is a file copy. Tested on 1.21.2-f5 only.

1. Copy the release folder `ZombieOutbreak` (dll + CitiesHarmony.API.dll if present) to `%LOCALAPPDATA%\Colossal Order\Cities_Skylines\Addons\Mods\`.
2. Requires the Harmony mod (CitiesHarmony) unless the mod is read-only.
3. Enable it in Content Manager → Mods. All settings are in Options → Mod Settings and apply immediately.

### 3. Limits

- Zombie tint uses the vanilla CustomColor channel; how visible it is depends on the citizen shader.

### 4. Next

Report issues with the game's `output_log.txt`; the mod logs with its own prefix.

---

## 中文

**丧尸爆发 0.7.18**：丧尸爆发模拟：慢速丧尸追人抓人，警车停车、警员下车持枪作战，抓伤的人等救护车。

### 一、功能

- 追逐、抓住、咬死、尸变；路人逃跑、摔倒、躲楼；上班的人跑完继续去上班。
- 走原版报警派警车；警员下车搜索、升级（步枪单独枪声）。
- 抓伤者叫救护车；「红色警报」按钮联动缺人停工。
- 事件播报、警员档案（含去向）、音效、对话气泡、行为追踪日志。
- 快捷键：Ctrl+Shift+Z 面板，Ctrl+Shift+S 在镜头处爆发。

### 二、安装

承接上一节，安装就是拷文件。只在 1.21.2-f5 上测过。

1. 把发布包里的 `ZombieOutbreak` 文件夹（dll，以及附带的 CitiesHarmony.API.dll）拷到 `%LOCALAPPDATA%\Colossal Order\Cities_Skylines\Addons\Mods\`。
2. 需要先装 Harmony（CitiesHarmony），只读类 mod 除外。
3. 在「内容管理器 → 模组」里勾选。设置都在「选项 → 模组设置」，改了立即生效。

### 三、局限

- 丧尸染色走原版自定义颜色通道，显示效果取决于人物着色器。

### 四、下一步

遇到问题附上游戏的 `output_log.txt`，本 mod 的日志都带自己的前缀。
