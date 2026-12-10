# 屏幕滤镜 · Screen Dimmer

Windows 上的屏幕变暗工具：在桌面最上层盖一层可调透明度的黑色遮罩，鼠标穿透、不抢焦点。
控制窗口是一只悬浮的胶囊，展开成设置面板，拖到屏幕边缘会吸附成一颗小球。

单文件 exe（约 110 KB），免安装，依赖 Windows 自带的 .NET Framework 4.x，不需要任何额外运行时。

> 仓库按平台预留了位置：Windows 版在 `src/`，macOS / Linux / Android 版之后各自开目录。
> 移植评估见 [`docs/移植评估.md`](docs/移植评估.md)。

## 目录

| 路径 | 说明 |
|---|---|
| `src/` | Windows 版全部 C# 源码与构建脚本 |
| `src/pack/Pack.cs` | 自解压外壳（主程序 deflate 后内嵌，运行时内存载入） |
| `docs/开发笔记.md` | 开发笔记：架构、常量、踩坑记录、逐轮改动 |
| `docs/移植评估.md` | macOS / Linux / Android 移植评估与分阶段计划 |
| `legacy/` | 历史文件：最早的 Python 原型、早期的 DPI manifest |

## 构建

要求：Windows 10/11 + PowerShell 5.1。
编译器用系统自带的 `%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe`（C# 5），
不需要 Visual Studio，也不需要 .NET SDK。

```powershell
powershell -ExecutionPolicy Bypass -File .\src\build.ps1
```

产物：`dist\屏幕变暗滤镜.exe`。可选参数：

- `-KeepFat`：额外产出一个未打包的 `屏幕变暗滤镜.fat.exe`（想看真实 IL / 调试时用）
- `-OutDir <目录>`：换输出目录（默认是仓库下的 `dist\`）

构建分三步，全部在 `src/build.ps1` 里：

1. 用 csc 编一个「瘦」exe，把 `src/说明文本.txt` 作为资源嵌进去；
2. 运行这个瘦 exe，让它自己把窗口图标画成 `.ico`（仓库里没有任何图片文件，图标是代码画的）；
3. 把瘦 exe deflate 成 payload，和 `src/pack/Pack.cs` 一起编成最终的单文件 exe。

两个必须知道的约束：

- **`build.ps1` 必须是纯 ASCII。** PowerShell 5.1 会把没有 BOM 的 `.ps1` 当 ANSI 读，
  中文字符会把后面的行吞掉；所以脚本里的中文文件名都用 `[char]0x....` 拼出来。
- 源码是 C# 5 语法（`csc.exe` 4.0.30319 能编的最上限），不要用 C# 6+ 的语法糖。

## 运行

双击 exe 即可，单实例。设置写在 `ScreenDimmer\settings.ini`（exe 同级，或 `%APPDATA%\ScreenDimmer\`，
读时谁新用谁、写时两份都写），运行日志是同目录的 `trace.log`（排查问题时才有用）。

第一次运行 Windows 可能弹 SmartScreen「未知发布者」——exe 没有代码签名，点「更多信息 → 仍要运行」即可。

## 技术要点

- **窗口**：全部是无边框分层窗口（`WS_EX_LAYERED` + `UpdateLayeredWindow` 提交 32bpp DIB），
  形状靠 `SetWindowRgn` 改窗口区域——只在真的变了才改，否则 DWM 每帧重新合成会闪；
  遮挡层与提示层都点击穿透、不抢焦点。
- **三态**：始终是同一个窗口在变形。胶囊 `193.6×34` dip ⇄ 面板 `248×225.28` dip
  （`PanelAspect = 1.02`）⇄ 悬浮球。展开 `OpenMs = 460`、收起 `CloseMs = 380`、
  胶囊→球 `440`、球→胶囊 `520`、贴边吸附 `DockMs = 440`（Smooth），收起最后 100ms 先归边。
- **滤镜**：`OverlayForm` 一张全屏黑色分层窗口，α 就是浓度；可选屏闪自适应由 `ScreenFlash`
  另外一层，每 100ms 按 40px 一格求屏幕亮度（高斯 80px 抹平），只压暗正在闪的格子。
- **输入**：滚轮靠 `WH_MOUSE_LL` 低层鼠标钩子（光标离开窗口 10px 内也能调），拖拽走窗口自身的鼠标消息；
  `timeBeginPeriod(1)` 把定时器精度拉到 1ms。
- **动画**：不用 WinForms 的 Animation，全部自己推进（`TickMs = 22`，动画中提速、空闲降频），曲线在 `Ease` 里。
- **缩放**：`UiScale.Factor` 取屏幕 DPI / 96，版面一律按 dip 写，绘制时乘缩放系数。
- **齿轮**：面板左下角齿轮恒定 60°/s 顺时针自转，再叠加悬停 / 滚轮 / 展开时的额外角度。

每一帧在算什么、为什么这么写，见 [`docs/开发笔记.md`](docs/开发笔记.md)。

## 平台

| 平台 | 状态 |
|---|---|
| Windows | ✅ 当前版本（`src/`） |
| macOS | ⏳ 计划中 |
| Linux | ⏳ 计划中 |
| Android | ⏳ 计划中 |

## 上传到 GitHub

本机还没装 git 的话，先装 [Git for Windows](https://git-scm.com/download/win)，然后：

```powershell
cd 屏幕滤镜
git init -b main
git add .
git commit -m "初始提交：Windows 版"
git remote add origin https://github.com/<你的账号>/screen-dimmer.git
git push -u origin main
```

`.gitignore` 已经排掉 `dist/`、`obj/`、`*.exe` 这类构建产物，提交进去的只有源码和文档。

## 许可证

尚未选择。公开前建议补一个 `LICENSE`（MIT 或 Apache-2.0 都合适）。
