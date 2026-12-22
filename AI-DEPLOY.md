# AMLabSlicer 完整版跨设备部署手册

本文件供另一台 Windows x64 电脑上的 AI 和实验室维护人员使用。目标是运行带缺陷检测的完整桌面软件。日常部署读第 1 至 4 节即可。需要改源码时再读第 5 至 7 节。

## 1　先判断有哪些文件

**交给目标机 AI 的任务**

> 在本地找到随附的离线包或已解压的 AMLab 目录，核对文件来源、版本和 SHA-256，运行离线自检，启动主窗口。保留准备、切片、预览、摄像头、缺陷检测、检测报告、设备状态、温度、控制台和打印决策。不得用空引擎或跳过检查的方式冒充部署成功。未经用户明确授权，不要连接真实打印机、发送 G-code、打开摄像头或启用打印决策。不要将权重、图片或设备信息上传。最后逐项报告安装位置、启动方式、通过项、未验证项和失败日志。

| 现有材料 | 怎么做 |
|---|---|
| ZIP、校验文件和本 MD | 按第 2 节离线解压，通常无需安装 Git、Python、CUDA、Visual Studio 或 .NET SDK |
| 已解压的 AMLab 目录 | 确认来源后，从第 3 节开始。目录要完整，不能只复制 app |
| 只有 MD 和 GitHub 地址 | 可获取桌面源码，仍缺定制检测代码、模型和本地编译产物。优先向持有者索取 ZIP，或按第 6 节构建 |
| 原实验电脑 | 原入口 `E:\gpt\Start-UI.cmd` 仍然有效。迁移用随附的独立 ZIP，不必搬整个 E 盘 |

**固定版本**

- 上游仓库为 [hiztoHZT/AMLabSlicer](https://github.com/hiztoHZT/AMLabSlicer/tree/34200f8e8897eaa586b3f2edd4af5eaaca27db3b)，本次基线提交 `34200f8e8897eaa586b3f2edd4af5eaaca27db3b`。原机受 Git 跟踪的文件无未提交变更。构建输出、权重、运行环境和入口脚本独立于 Git。
- 桌面端为 WPF、C#、net8.0-windows、x64 Debug。原机构建使用 .NET SDK 9.0.203。便携包保留 dotnet.exe、hostfxr 9.0.4 和 Microsoft.NETCore.App、Microsoft.WindowsDesktop.App、Microsoft.AspNetCore.App 三套 8.0.34 运行时。
- 检测服务为 CPython 3.11.18 x64、torch 2.8.0+cpu、torchvision 0.23.0+cpu、NumPy 1.26.4、OpenCV 4.11.0.86、grpcio 和 grpcio-tools 1.86.1。环境版本清单见 `monitor-lock.txt`。
- 模型 ID 为 `yolo11-emscp-lscd`。界面名称 `YOLO11 EMSCP-LSCD · best.pt`。类别依次为 0 Stringing 拉丝、1 Warping 翘曲、2 spaghetti 炒面。模型输入尺寸 640，默认置信度 0.25，NMS IoU 0.70。
- 可信原版 `best.pt` 的 SHA-256 为 `2F527251C5E69519E1653130E82DEDDE5880AA96ED72F62C04EF8E91BA22C78C`。服务会反序列化完整 PyTorch 模型，仅使用可信来源的权重。摘要用于确认文件一致性，不能单独证明来源。

## 2　快速安装与启动

把 `AMLabSlicer-Win-x64.zip`、`AMLabSlicer-Win-x64.zip.sha256` 和本文件放在目标机同一个目录。用短且可写的本地路径，建议预留至少 4 GB 空间。无需 E 盘。以下 PowerShell 命令从 ZIP 所在目录运行，把 `$parent` 改成目标电脑实际存在的盘符下的目录。已有同名安装时不要直接覆盖。

```powershell
$ErrorActionPreference = 'Stop'
$zip = (Resolve-Path -LiteralPath '.\AMLabSlicer-Win-x64.zip').Path
$expected = ((Get-Content -LiteralPath ($zip + '.sha256') -Raw).Trim() -split '\s+')[0]
if ((Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash -ne $expected) { throw 'ZIP SHA256 mismatch' }
$parent = 'D:\Lab'
$root = Join-Path $parent 'AMLab'
if (Test-Path -LiteralPath $root) { throw 'Choose a new target or inspect the existing installation' }
New-Item -ItemType Directory -Force -Path $parent | Out-Null
if (Get-Command tar.exe -ErrorAction SilentlyContinue) {
    tar.exe -xf $zip -C $parent
    if ($LASTEXITCODE -ne 0) { throw 'Extraction failed' }
} else {
    Expand-Archive -LiteralPath $zip -DestinationPath $parent
}
Set-Location -LiteralPath $root
.\Check.cmd --atom
if ($LASTEXITCODE -ne 0) { throw 'Check the first error and work logs' }
Start-Process -FilePath (Join-Path $root 'Start-UI.cmd') -WorkingDirectory $root
```

日常双击 `AMLab\Start-UI.cmd` 即可。保留启动控制台直到程序退出。若重复启动提示已有窗口，请切回原窗口。不要并行运行多个版本或另开 Start-Monitor.cmd。旧版两个窗口共享同一个 EngineHost 时，关闭一个窗口可能中断另一个的切片服务。

## 3　便携目录和自检

```text
AMLab/
  Start-UI.cmd  Env.cmd          启动入口与当前进程环境
  Check.cmd  smoke.py            本地自检入口及实现
  slicer.proto  monitor-lock.txt 切片协议和原机推理依赖清单
  dotnet/                        本地 x64 运行时
  app/
    AMLabSlicer.UI.dll           WPF 主程序，保留同目录其他 DLL 和配置
    AMLabSlicer.Occt.Native.dll  STEP 接口，配套 OCCT DLL 同目录
    amlab_kinematics.dll         运动学库
    extensions/                  上游扩展
    enginehost/
      AMLabSlicer.EngineHost.exe
      engine-runtime-manifest.txt
      engines/fdm/fdm_engine.exe
      engines/atom/AMLabSlicer.Engine.Atom.exe
      engines/atom/native/atom_slicer.exe
    engine.yolo11/
      server.py  amlab_monitor.proto
      models/best.pt
      ultralytics/               含 nn/extra_modules 的定制源码
      python/                    含 Lib/site-packages 的独立 Python
  licenses/                      附带的许可资料
  work/                          运行后生成的缓存、日志和本机配置
```

原机 `python\Lib\site-packages\amlab.pth` 指向 `E:\gpt\monitor\Lib\site-packages`。本包将推理依赖直接放入内置 Python，排除了这个绝对路径文件。不要复制旧的 .pth，也无需激活虚拟环境。Env.cmd 仅调整本次启动进程的 DOTNET_ROOT、PATH、TEMP 和用户配置目录等环境变量。

从解压后的 AMLab 根目录运行下列命令。先运行第一条，其他参数按需要组合。样图和 STEP 模型由接收方自行提供。

```powershell
.\Check.cmd
.\Check.cmd --atom
.\Check.cmd --step 'D:\Samples\part.step'
.\Check.cmd --samples 'D:\Samples\images'
```

| 检查 | 成功证据 | 范围 |
|---|---|---|
| 默认检查 | 检查文件、三套运行时、模型摘要、EngineHost 清单、OCCT 库加载 | 未提供 STEP 时不验证实体几何读取 |
| 两个切片引擎 | 启动独立本机测试主机，FDM 返回 22 项参数，Atom 返回 29 项 | 端口监听早于引擎就绪，需等参数请求成功 |
| FDM 切片 | 10 mm 立方体，层高 0.2 和 0.4 mm，分别返回 50 和 26 层，包含实际运动行 | 仅内存生成，未下发打印 |
| YOLO CPU | 服务预热、ListModels、合成灰图 Detect、帧号和 640 × 640 尺寸回传 | 不用灰图评价识别准确率 |
| --atom | 3 mm 立方体返回非空 PLY 路径 | 不生成实机五轴运动指令 |
| --step | 指定 STEP 返回非零顶点和索引 | 用于确认导入链路 |
| --samples | 指定目录内应有原始的 02524.jpg、02534.jpg、02535.jpg 三张 640 × 640 图片，并分别返回预期类别 | 不随包分发验证数据 |

检查成功应返回退出码 0 且末行有 `PASS offline checks complete`。子进程日志写入 `work\slicer-*.log` 和 `work\vision-*.log`。自检不调用物理设备，也不替代 WPF 窗口验收。

## 4　窗口与硬件验收

1. 从 `Start-UI.cmd` 启动，等待主窗口。准备页应有切片方法、默认配置和参数。空网格表示尚未导入零件。导入可信 STL 或 STEP，在匹配的三轴机型下选择 FDM Cartesian Slicing 检查预览。多轴研究用 AtomSlicer 非平面切片，优先查看 PLY 路径与法向。切片结果不直接用于驱动实体设备。
2. 打开“设备”。检查“视觉服务已连接”、默认模型和阈值。点击摄像头区域的图片图标“打开检测图像”，选择本地照片，对照类别、框位置、置信度及报告。无需先连打印机。
3. 摄像头和视觉服务是两个独立连接。仓库的 `MvsUsbCamera.cs` 使用海康 MVS USB3 Vision。原机发现 x64 版 MvCameraControl.dll 4.7.0.3。目标机使用厂商提供的 x64 MVS 运行库与对应 USB3 Vision 驱动。程序会在 `MVCAM_COMMON_RUNENV` 和公共程序文件下的 MVS\Runtime 查找 `Win64_x64\MvCameraControl.dll`。获得用户授权后再枚举设备、连接并开始采集。普通笔记本摄像头不能直接当作 MVS 工业相机。
4. 打印机侧为 Klipper 和 Moonraker。使用目标实验室提供的正确地址及认证配置。不要沿用原机 IP，不向 AI 聊天粘贴 API Key。经授权后先核对只读状态和温度。控制台与打印决策功能保留，首次验收保持“不启用打印决策”。如未连接硬件，记录“未验证”，不要将切片成功写成实机运动验收。
5. 关闭后重开一次，确认参数与视觉服务恢复。外部模型登记可能记录绝对路径，迁机后使用包内默认模型，其他可信模型通过界面重新登记。

## 5　从 GitHub 到本机可运行版本做了什么

| 环节 | 实际处理 | 接手时要保留的内容 |
|---|---|---|
| 确定基线 | 获取上游源码并记录提交。检查 WPF 的启动逻辑、EngineHost、相机与视觉 gRPC 接口 | 原仓库已经包含界面、检测适配、设备访问和决策逻辑。本次工作以项目编译、运行环境配置、定制模型接入和验证为主 |
| .NET 依赖 | 在 E:\gpt 下建立独立 SDK、三套运行时和 NuGet 缓存，按 x64 构建 UI | WPF 用 WindowsDesktop，EngineHost 与 Atom 还用 ASP.NET Core。只有基础运行时不够 |
| 运动学和 Atom | 用 LLVM-MinGW 20250613 UCRT x64 编译 kinematics.cpp 为动态库；用 C++17 编译 Atom 的 native/upstream/src 源码得到 atom_slicer.exe | 运动学 ABI 3，UI 与 Atom 使用同一版 amlab_kinematics.dll |
| 视觉引擎 | 找到配套的自定义 ultralytics 和 best.pt，使用 Python 3.11 CPU 环境，配置 gRPC、OpenCV 等，关闭推理副本中的在线探测和自动安装 | 定制模块包括 C3k2_EMSCP 和 Detect_LSCD。训练模型含 P2 在内的四尺度输出。不能换成普通 pip 版 ultralytics |
| 初版空白故障 | 初期曾放宽 FDM 文件匹配以便验证 UI 与检测，随后已还原项目文件。缺失 fdm_engine.exe 使 EngineHost 启动失败，准备页初始化被跳过 | 不要把早期 Build-UI.ps1 当完整构建入口。只看窗口弹出和视觉服务已连接会漏掉切片故障 |
| 修复 FDM | 获取 MSYS2 CLANG64 的 gRPC、Protobuf 等依赖，按包索引核对摘要。用 protoc 和 grpc_cpp_plugin 从 slicer.proto 生成 C++ 接口，编译仓库原生切片核心与 main.cpp，链接 gRPC 与 Protobuf | 本机 LLVM 路线使用生成的 slicer.grpc.pb.cc，勿与仓库裁剪版服务实现重复链接。原机 Release 目录含 EXE 和 88 个依赖 DLL |
| STEP 支持 | 使用 Open CASCADE 7.9.3 编译 SlicerEngine.cpp，导出 LoadStepAndTessellate 等接口。用 llvm-objdump 递归查找和补齐 DLL | 原机 x64\Debug 有 137 个 DLL，含 OCCT 接口库。版本变化后以实际加载和 STEP 测试为准 |
| 完整重建 | 先放齐原生文件，再构建 AMLabSlicer.UI.csproj，触发两套切片引擎打包、清单生成、插件和视觉运行时复制 | 原机最终构建为 0 错误、0 警告。保留 engine-runtime-manifest.txt 里列出的全部文件，包括被引用的 PDB |
| 启动与迁移 | 制作相对路径启动入口、单实例互斥保护和局部环境设置。独立包内置运行时及检测依赖，增加可复用自检 | 避免复制整个训练环境。排除用户配置、验证集、静态链接库、安装轮包及旧 .pth，保留推理必需的 DLL、PYD 和模型 |

**应用启动和数据流**

- 桌面程序启动本地视觉服务和切片主机。EngineHost 默认使用本机端口 50051，启动 FDM 与 Atom 时为各自分配临时端口，以实例标识及算法 ID 核实服务。主机在引擎完成初始化之前可能已经监听。应以能取得两种算法及参数为准。
- 视觉服务的接口在 `Protos\amlab_monitor.proto` 中。桌面端管理的 Python 服务使用本机动态端口。`server.py` 临时生成 Python gRPC 代码，读取 `models\best.pt` 和配套源码。`ListModels` 查询模型，`Detect` 接收检测选项及编码图像，返回帧号、原图尺寸、类别、置信度和原图像素坐标。WPF 负责结果显示和报告。独立脚本默认端口 50120 不应写死到桌面程序中。
- 切片与缺陷识别是分开的服务。Moonraker 是打印设备通信接口。视觉链路未接打印机也可独立验证。

**本机数据来源和既有验证**

原定制项目根目录如下。实验目录中的 `＋` 为全角加号 U+FF0B，目录名含空格。迁机使用包内的 `models\best.pt`，无需复刻原盘符。

```text
E:\shen_du_xue_xi\shen_du_xue_xi\ultralytics-mokuiyolo11\ultralytics-mokuiyolo11\ultralytics-yolo11-main
  ultralytics\
  runs\train\xin -yolo11-1p2＋emscp-lscd-wEIoUv3-3002\weights\best.pt
```

原机运行日志位于 `E:\gpt\build-full` 和 `E:\gpt\research`。full.log 为最后的 UI 构建记录。small.log、cube10.log 记录了 3 mm 与 10 mm 立方体的非平面切片。10 mm 案例首次因测试客户端 90 秒时限中断，延长客户端等待后约 322 秒完成，得到 30,685 个 PLY 顶点。此时间仅供判断是否仍在计算。两份 STEP 样件 linkrods.step 与 screw.step 均返回非空网格。desktop_grpc.json 记录三张原图分别检出 5、2、1 个对应类别的框。三张图只能用作功能检查，不代表准确率、实时帧率或实机闭环效果。

## 6　只有源码或需要二次开发时如何重建

以下为开发路线，普通迁机不执行。避免混用两种原生工具链的头文件和导入库。原机实测采用 LLVM-MinGW，仓库另提供 Visual Studio 方案。下面的全新机器构建命令来自固定版本工程文件，未在第二台机器上从零复编。

### 6.1　取得固定版本

在准备好的开发父目录下执行，目标 AMLabSlicer 目录应当不存在。已有开发目录先查看 git status，保留本地修改，勿强制重置。

```powershell
git clone https://github.com/hiztoHZT/AMLabSlicer.git AMLabSlicer
if ($LASTEXITCODE) { throw 'clone failed' }
Set-Location AMLabSlicer
git checkout --detach 34200f8e8897eaa586b3f2edd4af5eaaca27db3b
if ($LASTEXITCODE) { throw 'checkout failed' }
$repo = (Get-Location).Path
git rev-parse HEAD
dotnet --version
dotnet --list-runtimes
```

检查仓库根目录 global.json。原机使用 9.0.203 SDK，目标框架仍为 .NET 8。便携包内的 dotnet 仅满足运行，开发另需相应 SDK、NuGet 源和原生工具链。不要使用 `--no-restore` 做第一次构建。

### 6.2　准备视觉组件

两种方法任选一种。先准备运行时，后构建 UI。项目在构建时检测 `AMLabSlicer.Engine.Yolo11\runtime\python\python.exe`，满足条件才会把视觉运行时、server.py 和协议复制到 UI 输出目录。

**方法 A　从本次可信的离线包复用运行时**

仅在固定版本的新检出目录中执行，按实际路径修改 `$portable`。脚本不覆盖已有 runtime。保留仓库自身的 server.py 和协议作为构建输入，避免重复打包。

```powershell
$portable = 'D:\Lab\AMLab'
$src = Join-Path $portable 'app\engine.yolo11'
$dst = Join-Path $repo 'AMLabSlicer.Engine.Yolo11\runtime'
if (Test-Path $dst) { throw 'Review existing runtime first' }
New-Item -ItemType Directory -Path $dst | Out-Null
foreach ($name in 'python','ultralytics','models','LICENSE-Ultralytics.txt') {
    Copy-Item -LiteralPath (Join-Path $src $name) -Destination $dst -Recurse -ErrorAction Stop
}
& "$dst\python\python.exe" -B -c "import torch,torchvision,grpc_tools,cv2; print(torch.__version__)"
if ($LASTEXITCODE) { throw 'Vision runtime check failed' }
```

**方法 B　使用完整的本地训练项目**

准备可信训练项目根目录，包含 ultralytics\cfg\default.yaml、ultralytics\nn\extra_modules、LICENSE 和第 5 节所示的权重相对路径。准备 x64 Python 3.11 虚拟环境、CPU 版 PyTorch 和 Visual C++ x64 可再发行运行库目录。检查配套训练代码与当前模型匹配。以下在仓库根目录运行，路径须替换为实际值。

```powershell
$project = 'D:\Models\ultralytics-yolo11-main'
$redist = 'D:\BuildTools\VC\Redist\MSVC\实际版本\x64'
if (!(Test-Path "$redist\Microsoft.VC143.CRT\msvcp140.dll")) { throw 'Set the actual VC redist path' }
py -3.11 -m venv .venv-monitor
$python = (Resolve-Path .\.venv-monitor\Scripts\python.exe).Path
& $python -m pip install torch==2.8.0 torchvision==0.23.0 --index-url https://download.pytorch.org/whl/cpu
if ($LASTEXITCODE) { throw 'CPU torch install failed' }
& $python -m pip install -r .\AMLabSlicer.Monitor.Python\requirements.txt
if ($LASTEXITCODE) { throw 'Vision dependency install failed' }
& $python -m pip check
if ($LASTEXITCODE) { throw 'Resolve Python version conflicts first' }
& .\AMLabSlicer.Engine.Yolo11\prepare.ps1 -YoloProject $project -Python $python -VCRedistDir $redist
if ($LASTEXITCODE) { throw 'Vision packaging failed' }
```

上游 prepare.ps1 会下载嵌入式 Python 3.11.9、拷贝依赖和指定权重并替换 runtime，仅用于新开发目录。原机便携包使用 3.11.18 独立解释器。两种布局不同。若无法在新机复现依赖版本，优先回到方法 A。不要用普通 YOLO11n 官方权重代替用户的定制权重。

### 6.3　构建运动学、Atom、FDM 和 OCCT

**原机实测路线**

原机根目录 `E:\gpt` 下保留 llvm-mingw-20250613-ucrt-x86_64、dotnet、nuget、AMLabSlicer 和 build-full。下文提到的编译缓存与中间脚本不是便携运行包的必需品，未随 ZIP 分发。若需要完全复用原机编译环境，可从原机另行拷贝对应目录及脚本，重新还原 NuGet 依赖。

1. 用 clang++、C++17、-O2、-static、-shared 编译 `AMLabSlicer.Kinematics.Native\kinematics.cpp`，输出 `AMLabSlicer.Kinematics.Native\bin\amlab_kinematics.dll`。用 C++17、-O1、-static 和 `-DM_PI=3.14159265358979323846` 编译 `AMLabSlicer.Engine.Atom\native\upstream\src\*.cpp`，输出 `AMLabSlicer.Engine.Atom\native\bin\atom_slicer.exe`。
2. `build-full\packages.py`、`runtime.py` 和 `supply.py` 使用 MSYS2 CLANG64 包索引、文件索引和 SHA-256 查找并补齐本地依赖。曾使用 gRPC 1.86.1、Protobuf 36.2、Open CASCADE 7.9.3。注意索引和包版本会变化，优先保留原缓存。
3. `build-fdm.ps1` 生成协议并编译 FDM。`build-occ.ps1` 编译 OCCT 接口。`bundle.py` 递归收集运行 DLL，检查两处输出均为 `missing []`。`step.py` 可对 OCCT 样件做读入验证。
4. `Rebuild-Full.ps1` 串联上述 FDM、OCCT 和桌面重建。调用前先确认运动学、Atom、视觉运行时、LLVM、CLANG64、NuGet 还原文件以及命令行 python 都已齐备，并退出运行中的软件。脚本不会从空目录安装全部前置条件。

**仓库自带的 Visual Studio 路线**

新机可选 Visual Studio 2022 的 x64 C++ 工具、.NET SDK 解析器、CMake 和 vcpkg。使用同一 x64-windows triplet 准备 grpc、protobuf、opencascade。先构建 Release FDM，再进行解决方案和 UI 构建。仓库 `scripts\Build-Development.ps1` 的顺序为先解决方案、后 FDM，空目录首次构建时可能提前遇到缺失 fdm_engine.exe。

```powershell
Set-Location -LiteralPath $repo
$env:VCPKG_ROOT = 'D:\Dev\vcpkg'
& "$env:VCPKG_ROOT\vcpkg.exe" install grpc:x64-windows protobuf:x64-windows opencascade:x64-windows
if ($LASTEXITCODE) { throw 'vcpkg failed' }
cmake -S AMLabSlicer.Engine.FDM -B AMLabSlicer.Engine.FDM/build -G 'Visual Studio 17 2022' -A x64 "-DCMAKE_TOOLCHAIN_FILE=$env:VCPKG_ROOT/scripts/buildsystems/vcpkg.cmake"
if ($LASTEXITCODE) { throw 'FDM configure failed' }
cmake --build AMLabSlicer.Engine.FDM/build --config Release --parallel 4
if ($LASTEXITCODE) { throw 'FDM build failed' }
& .\scripts\Build-Development.ps1 -Configuration Debug -VcpkgRoot $env:VCPKG_ROOT
if ($LASTEXITCODE) { throw 'Solution build failed' }
```

上游 CMake 用裁剪版 slicer_grpc_server.cpp，若与所选 gRPC 版本不相容，先核对实际生成接口，不要同时链接两套 gRPC 服务实现。不要用其他架构的 DLL 填补缺口。

### 6.4　完成最后一次 UI 打包

在同一次工具链构建中，确认以下相对路径和所有依赖文件已经就位。

- `AMLabSlicer.Engine.FDM\build\Release\fdm_engine.exe` 与其 DLL，即使 UI 为 Debug 也取 Release。
- `x64\Debug\AMLabSlicer.Occt.Native.dll` 及配套的 OCCT 运行库。
- `AMLabSlicer.Engine.Atom\native\bin\atom_slicer.exe` 和 `AMLabSlicer.Kinematics.Native\bin\amlab_kinematics.dll`。
- `AMLabSlicer.Engine.Yolo11\runtime` 内的 python、模型和定制源码。

```powershell
Set-Location -LiteralPath $repo
dotnet restore .\AMLabSlicer\AMLabSlicer.UI.csproj -p:Platform=x64
if ($LASTEXITCODE) { throw 'NuGet restore failed' }
dotnet build .\AMLabSlicer\AMLabSlicer.UI.csproj -c Debug -p:Platform=x64 --no-restore
if ($LASTEXITCODE) { throw 'UI build failed' }
$out = Join-Path $repo 'AMLabSlicer\bin\x64\Debug\net8.0-windows'
Set-Location -LiteralPath $out
Get-Content .\enginehost\engine-runtime-manifest.txt | ForEach-Object {
    if ($_ -and !(Test-Path -LiteralPath (Join-Path '.\enginehost' $_))) { throw "Missing $_" }
}
dotnet .\AMLabSlicer.UI.dll
```

最后一条使用开发机的 dotnet 启动，启动前退出其他副本。若要构建新的便携包，请从新的可写目录开始，使用完整的输出目录作为 app，保留匹配的运行时、脚本、许可证和协议，重新生成校验值并从解压目录复测。不要将某次构建的清单与另一次构建的二进制混合。

## 7　故障定位与交付记录

| 现象 | 优先检查 |
|---|---|
| 双击无窗口或一直停在加载 | 先在 PowerShell 运行 `.\Check.cmd`，检查路径是否过长、目录能否写入、ZIP 是否完整、本地三套 .NET 8 运行时是否都能列出。确认没有同一入口的旧窗口 |
| 切片方法、参数配置都为空 | 看 `work\slicer-*.log`。检查 EngineHost 清单、FDM Release 文件、Atom 的 native 目录和运动学 DLL。不要删清单，不要替换成虚假的服务 |
| 报 Engine not ready 或端口被占用 | 用 `Get-NetTCPConnection -LocalPort 50051 -State Listen` 确认进程归属。等待主机完成注册。只关闭确属自己启动的旧窗口，不批量结束 dotnet 或 python |
| STEP 无法导入而 STL 正常 | 执行带 --step 的检查。核对 OCCT 的位数、传递依赖、模型路径及文件完整性。先用短英文路径排查文件名编码 |
| 视觉服务未连接 | 查 `work\vision-*.log` 的第一条实际错误。检查包内 Python、server.py、协议文件、定制 ultralytics 和 best.pt。不要指向系统 Python 或旧 E 盘 |
| 找不到 C3k2_EMSCP、Detect_LSCD，或模型反序列化失败 | 核验模型摘要及定制代码版本。不把官方 ultralytics 覆盖到包内，不下载来历不明的 .pt |
| 缺少 MSVCP140、VCRUNTIME140 或 WinError 126 | 检查对应模块及其依赖。必要时用微软官方 Visual C++ 2015–2022 x64 运行库修复。不要从随机 DLL 下载站拷文件 |
| 视觉服务已连接，但没有图像 | 先通过图片入口测试。本机推理服务就绪不等于相机在线。确认 MVS x64、USB3 驱动、线缆和相机是否被其他程序独占 |
| 设备温度、任务、控制台为空 | 设备连接独立于视觉服务。未接打印机时保留未连接状态，不能据此认定检测故障 |
| 程序换电脑后又找原来的盘符 | 检查是否误带原机的 amlab.pth、虚拟环境、models.json 或用户配置。保留已有配置备份，在新目录重新解压原始 ZIP |
| CPU 推理慢，Atom 计算时间长 | 记录帧尺寸、线程数、运行硬件、耗时和进度。模型推理时间、界面帧率、切片耗时是不同指标。不要以原论文的 GPU FPS 作为本包 CPU 验收标准 |

**目标机 AI 交付格式**

```text
安装根目录和启动入口
系统架构及实际使用的 .NET 和 Python 版本
ZIP 与 best.pt 校验结果
离线自检退出码和日志位置
FDM 参数、立方体层数、Atom 参数及可选 PLY 验证
OCCT 动态库与可选 STEP 实体导入
视觉服务与可选三类样图返回结果
界面启动、准备页、设备页及重开情况
相机、打印机、控制台和打印决策分别标注已验证、未连接或未验证
第一处失败、保留的原始错误和可复现操作
```

**源码排查入口**　以下均相对仓库根目录。

- `AMLabSlicer/App.xaml.cs` 和 `AMLabSlicer/AMLabSlicer.UI.csproj` 对应启动顺序、运行时复制和打包。
- `AMLabSlicer.EngineHost/Program.cs`、`Shared/HostBuildIdentity.cs`、`Protos/slicer.proto` 对应引擎注册、构建标识和切片通信。
- `AMLabSlicer.Monitor.Python/server.py`、`Protos/amlab_monitor.proto`、`AMLabSlicer.Engine.Yolo11/prepare.ps1` 对应视觉推理、通信和上游打包。
- `AMLabSlicer/Amlab_Monitor/` 内的 `Amlab_MonitorVisionClient.cs`、`Amlab_MonitorViewModel.Detection.cs`、`MvsUsbCamera.cs`、`Amlab_MonitorViewModel.PrintDecision.cs` 分别对应请求发送、界面检测、相机接入和决策条件。
