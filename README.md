# AutoTyperNative

参考 `D:\AutoTyper.py` 复刻的原生 Windows 桌面应用（C# / WinForms），功能与原 Python 程序一致。

## 功能

- 文本自动输入：Unicode 直输（SendInput）/ 剪贴板粘贴 / 自动
- 可调速度、速度口径（WPM 或字符/分）、人工抖动、打错率、换行方式、启动倒计时
- 全屏框选截图 OCR 识别，支持单次的"识别后自动打字"
- 连续识别打字（循环）：复用上次区域循环识别与输入，F9 全局热键停止，支持重新框选
- OCR 双引擎：优先 PaddleOCR（外部 Python 进程），失败自动回退 Windows 系统 OCR（WinRT）

## 构建

需要 .NET SDK（含 Windows Desktop 工作负载，目标框架 `net8.0-windows10.0.19041.0`）。

```powershell
cd d:\Work\AutoTyperNative
dotnet build -c Release
dotnet publish -c Release -r win-x64 --self-contained false
```

单文件 + 自包含发布（目标机无需安装 .NET 运行时）：

```powershell
dotnet publish -c Release -r win-x64 -p:PublishSingleFile=true -p:SelfContained=true
```

`paddle_ocr_bridge.py` 已在 csproj 中标记 `ExcludeFromSingleFile=true`，发布后仍会落在 exe 同级目录，不会被塞进 exe 里导致 Python 进程找不到脚本。

## 部署与依赖

程序按以下顺序自动选择 OCR 引擎，**越靠前优先级越高**，均可放在 exe 同级目录：

| 顺序 | 引擎 | 需要 Python | 需要文件 |
|---|---|---|---|
| 1 | PaddleOCR-json | 否 | `PaddleOCR-json.exe` + 其 `models` 目录 |
| 2 | PaddleOCR 打包版 | 否 | `paddle_ocr_bridge.exe`（PyInstaller/Nuitka 打包） |
| 3 | PaddleOCR Python 版 | 是 | `paddle_ocr_bridge.py` + `models\det|rec|cls` |
| 4 | Windows OCR | 否 | 系统已安装中/英 OCR 语言包（兜底） |

### 纯净 Windows（未安装 Python）

**推荐：PaddleOCR-json（方案一）**

1. 下载 [PaddleOCR-json](https://github.com/hiroi-sora/PaddleOCR-json) 的 release 包；
2. 解压后把 `PaddleOCR-json.exe` 及其依赖的 DLL、`models` 目录放到 `AutoTyperNative.exe` 同级目录；
3. 直接运行，无需任何配置。

程序按 `AUTOTYPER_OCR_LANG` 自动追加对应语言配置（英文 → `-config_path=models/config_en.txt`）。实测差异明显：英文配置输出 `I open the window and drink a glass of water.`（score 0.98），默认配置会吞掉词间空格变成 `I openthe window anddrink`（score 0.88），所以不要把 `models\config_*.txt` 删掉。

程序会以 `PaddleOCR-json.exe --image_path="<临时图片>"` 调用它，解析返回的 JSON，并用 C# 侧的 `OcrTextLayout` 完成坐标排序与断词合并（与 Python 版算法逐行等价）。识别结果仍会经过 `TextUtils.CleanOcrText`。

若可执行文件不在默认位置，用环境变量指定：

```powershell
set AUTOTYPER_JSON_EXE=D:\tools\PaddleOCR-json\PaddleOCR-json.exe
```

> 注意：PaddleOCR-json 要求 CPU 支持 AVX 指令集。极老的赛扬/奔腾处理器上会启动失败，此时程序自动回退到 Windows OCR。

**备选：PyInstaller 打包（方案二）**

```powershell
pip install pyinstaller
pyinstaller -F --name paddle_ocr_bridge paddle_ocr_bridge.py
```

把生成的 `paddle_ocr_bridge.exe` 放到 exe 同级目录即可，参数与原 `.py` 完全一致（`<models_dir> <image_path>`）。体积较大（通常 300MB+），但业务逻辑零改动。

### Python 版部署（方案三，可选）

```powershell
pip install paddlepaddle==3.2.0 paddleocr==3.7.0 pillow numpy
```

可用环境变量 `AUTOTYPER_PYTHON` 指定 `python.exe` 路径。

### 兜底

上述引擎均不可用（未装 Python、模型下载失败、CPU 不支持 AVX 等）时，程序自动回退到 Windows OCR，并在状态栏提示“未检测到 Paddle 环境，已自动切换至系统 OCR（准确率略低）”，约 8 秒后自动恢复"就绪"。

## OCR 识别优化

- **英文优先**：`paddle_ocr_bridge.py` 默认使用 `lang='en'`。若要使用内置的中文模型，设置环境变量 `AUTOTYPER_OCR_LANG=ch`。
- **屏蔽 C++ 层日志**：Paddle 的 C++ 推理层（oneDNN/glog）绕过 Python 直接写 fd 1，会把 `ReduceMeanCheckIfOneDNNSupport` 之类的 Warning 混进识别结果。桥接脚本在 OS 层用 `os.dup2(2, 1)` 把 fd 1 临时指向 stderr，输出结果前再还原，并同时设置 `GLOG_minloglevel=2` 双保险。排障需要看完整日志时，把 `GLOG_minloglevel` 覆盖为 `0` 即可。
- **模型选择策略**：
  1. 存在 `models\en\det|rec|cls` → 使用本地英文模型；
  2. `AUTOTYPER_OCR_LANG` 非 `en` → 使用 `models\det|rec|cls`（中文等）；
  3. 其余情况（默认英文且无本地英文模型）→ **不传任何模型路径**，由 PaddleOCR 自动下载/使用官方英文模型，避免把中文识别模型强行套在英文上。
- **图像放大**：截图在送入 PaddleOCR 前先做 2 倍高质量放大，提高小字号识别率。
- **断词合并（几何感知）**：按坐标排序后，只有"右边缘接近版面最宽处"的满行才会吞并下一行，避免把短行误拼（`windo` + `W and` → `window and`，`I ch` + `eck` → `I check`，而 `and a cup of tea` 与 `I ch` 保持分开）。
- **错字纠正**：内置规则修复常见混淆（`工`→`I`、`上`→`l`、`0 1 c I 0 c k`→`o'clock`、`0 f`→`of`、`wa l k`→`walk`、`wait fo`→`wait for`、`1eave`→`leave`、`dr e s s e d`→`dressed` 等）。
- **断行阈值可调**：C# 侧跨行拼接默认要求上一行 ≥ 31 字符。宽屏排版可调大、紧凑排版可调小，设置环境变量 `AUTOTYPER_MERGE_THRESHOLD`（字符数，2~1000）即可。

## 环境变量

| 变量 | 默认 | 作用 |
|---|---|---|
| `AUTOTYPER_PYTHON` | `python` | 指定 Python 解释器路径 |
| `AUTOTYPER_JSON_EXE` | 空 | 指定 PaddleOCR-json 可执行文件路径 |
| `AUTOTYPER_OCR_LANG` | `en` | OCR 语言；设为 `ch` 时使用 `models\det|rec|cls` |
| `AUTOTYPER_MERGE_THRESHOLD` | `31` | 跨行断词合并的最小行长度（字符） |

> 提示：若识别结果仍把 `l` 认成 `1`，说明仍在用中文识别模型。可在 `models\en\rec` 放置 PaddleOCR 官方英文模型（`en_PP-OCRv4_rec`），或删除 `models` 目录让程序自动下载英文模型。
