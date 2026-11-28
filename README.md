<p align="center">
  <img src="assets/logo.png" width="110" alt="SyncBeat Logo" />
</p>

<h1 align="center">声拍 SyncBeat</h1>

<p align="center">
  零延迟家庭 KTV 伴奏自动锁相 & 4K 60fps 歌词大屏（Windows 11 原生单文件应用）
</p>

---

## 解决什么问题？

手机全民K歌连电视 + 回音壁唱歌时，无线传输和 HDMI 处理会带来 **300~500ms 伴奏延迟**，导致实时评分慢半拍；而单纯无线投屏又会掉帧、歌词滞后。

**声拍 SyncBeat** 的思路：
1. **伴奏时间补偿**：电脑本地 **QQ 音乐** 提前 3~5 秒播放进入 25 秒环形缓冲，后台静默监听手机 `scrcpy --no-video` 音频时间码，通过 **200fps 8 频段对数频谱 FFT 互相关**（误差 < 1ms）算出精确偏移并减去硬件延迟常数 `C`，平滑输出给电视回音壁——让耳朵听到的伴奏严丝合缝卡在全民K歌评分轴上。
2. **4K 60fps 零延迟歌词**：直接通过 Windows 原生 WPF 渲染全屏大字扫字歌词，自动同步 QQ 音乐官方 / 网易云歌词并支持画面提前量 `V` 补偿。
3. **零虚拟声卡驱动**：基于 Windows 11 原生 **WASAPI Process Loopback**（在硬件静音 `Realtek` 之前无损抓流）+ **MMCSS Pro Audio** 调度。

---

## 快速编译（零外部依赖）

依赖 Windows 10/11 自带的 `.NET Framework 4.8`（无需安装 Visual Studio 或 .NET SDK）：

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

编译产物为单文件 **`声拍 SyncBeat.exe`**（~140 KB，内嵌管理员清单、PerMonitorV2 4K 感知与应用图标）。

---

## 快速上手

1. **准备 `scrcpy`**：将 [scrcpy](https://github.com/Genymobile/scrcpy) 绿色版放在同级目录 `../scrcpy/` 或本目录 `scrcpy/` 下；手机开启 Android 11+ **无线调试** 并与电脑配对一次，后续后台通过局域网 mDNS 自动重连。
2. **一次性音频路由**（防重音）：
   - 在 **QQ 音乐 → 设置 → 音频设备** 中将输出设为不用的第二扬声器（如 `Speakers (Realtek)`）；
   - 打开 `声拍 SyncBeat.exe`，点 **`音量合成器`** 将 `scrcpy` 输出也设为该扬声器；默认输出保持为电视/回音壁（软件启动时自动静音第二扬声器，退出自动恢复）。
3. **开唱**：QQ 音乐先点播放（早 3~5 秒）→ 手机全民K歌点开始演唱 → 约 1.6 秒自动锁相；唱完点底部 **`手机试听`** 即可回放录音。

## 目录结构

```text
├── assets/          # 透明圆角 Logo (PNG & 多分辨率 ICO)
├── src/
│   ├── Program.cs         # WPF 4K 60fps 歌词大屏与全按键控制 UI
│   ├── AudioSyncEngine.cs # WASAPI 进程内录 + 200fps 8频段 FFT 锁相引擎
│   ├── LyricsService.cs   # QQ音乐 / 网易云歌词拉取、解析与本地缓存
│   ├── ScrcpyManager.cs   # ADB mDNS 后台自动发现与 scrcpy 进程托管
│   ├── KtvConfig.cs       # 持久化配置 (C / V / 设备地址)
│   └── app.manifest       # UAC 管理员权限与 PerMonitorV2 清单
└── build.ps1        # 一键编译脚本
```
