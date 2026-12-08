# AwayScene

AwayScene 是一款 Windows 多屏视频屏保。离开座位时，按一下快捷键，就能用全屏播放的视频盖住桌面。你可以让左屏播海浪、右屏播日出，也可以只在一块屏幕上播放，让另一块保持黑屏。

![AwayScene 双屏播放窗口截图，左屏是月夜海面，右屏是日出山谷](docs/images/away-playback.png)

*图中的月夜海面和日出山谷是为这份指南制作的演示视频。你可以换成自己的视频。*

**什么时候真正锁屏？** 视频播放期间，Windows 会话仍处于解锁状态，移动鼠标不会打断播放。按键或点击鼠标时，AwayScene 才会请求 Windows 锁屏，之后按这台电脑原有的登录方式返回桌面。

## 把视频拖到想播放的屏幕上

打开 **显示器分配**，上方是按 Windows 实际位置排列的显示器，下方是 `PlayList` 文件夹中每段视频的首帧。比如，要让左屏播放月夜海面，就把下方的 `Moon Tide.mp4` 拖到左边的 **2 号屏**。松开后，屏幕图标里就能看到月夜预览。也可以先点缩略图，再点显示器。

![显示器分配设置中的拖放示例，箭头从视频首帧指向目标显示器](docs/images/display-assignment.png)

- 分配给屏幕的**单个视频**会循环播放。同一段视频也可以分给多块屏幕。
- 想**轮播多段视频**，选中屏幕，在「播放内容」里选择「播放列表」。到「播放列表」页可以调整顺序、选择随机播放，还能为每段视频设置播放次数（含首次）和倍速（0.25–4 倍）。
- 想**让某块屏幕变黑**，点选那块屏幕，再点「设为黑屏」。初次使用时，主屏默认轮播，其他屏幕保持黑屏。

## 开始使用

从 [GitHub Releases](https://github.com/YinXianA/AwayScene/releases/latest) 下载 **AwayScene 的 Windows 便携版 ZIP**。完整解压后双击 `AwayScene.exe` 即可启动，压缩包已附带 VLC 运行库。使用源码的读者请先看文末的[自行编译必看](#自行编译必看)。

1. **打开设置。** 启动后，在任务栏右侧的通知区域找到程序图标，右键选择「打开设置」。图标可能收在向上箭头里。
2. **放入视频，再刷新。** 在「播放列表」页点「文件夹」，把视频放进打开的 `PlayList` 文件夹，再回到设置点「刷新」。支持 MP4、MKV、MOV、AVI、TS 和 FLV 文件。
3. **保存分配，开始播放。** 在「显示器分配」页把视频拖到相应屏幕，点「保存设置」。离席时按 `Ctrl + Alt + F9`，或在托盘菜单选「开始播放」。要更换启动键，在「快捷键」页点当前组合键，按下新组合后保存即可。

![从托盘打开设置，在播放列表页打开文件夹并刷新，保存分配后按 Ctrl + Alt + F9 开始播放](docs/images/quick-start.png)

## 自行编译必看

AwayScene 使用 VLC 的播放引擎（libVLC）。编译源码时不需要 VLC，**运行自己编译的程序前，需要手动准备 VLC 运行库**。

1. 在装有 Git 和 .NET Framework 4.8（或 4.8.1）的 Windows 上打开 PowerShell，运行以下命令。编译完成后，仓库根目录会生成 `AwayScene.exe`。

   ```powershell
   git clone https://github.com/YinXianA/AwayScene.git
   cd AwayScene
   powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File .\AwayScene\build.ps1
   ```

2. 下载 Windows **32 位（win32）** 的 VLC 压缩包。AwayScene 编译为 32 位程序，即使使用 64 位 Windows，也要选这个版本。[从 VideoLAN 下载 vlc-3.0.24-win32.zip](https://download.videolan.org/pub/videolan/vlc/3.0.24/win32/vlc-3.0.24-win32.zip)
3. 解压 VLC，把 `libvlc.dll`、`libvlccore.dll` 和**整个 `plugins` 文件夹**复制到 `AwayScene.exe` 的同级目录。按下面的结构放好后，双击 `AwayScene.exe` 即可启动。

   ```text
   AwayScene/
   ├── AwayScene.exe
   ├── libvlc.dll
   ├── libvlccore.dll
   └── plugins/
   ```
