# MiniOCR

本机 PDF OCR 工具。基于 [SimdPaddleOCR](https://github.com/huiyuanai709/SimdPaddleOCR)（上游 [sdcb/SimdPaddleOCR](https://github.com/sdcb/SimdPaddleOCR)）的 **Native AOT** HTTP 服务（**.NET 11 GA / `net11.0`**）。

默认是**一个进程、CPU、`ChineseV6Tiny`**。把 PDF 或图片的路径、URL 交给 `POST /ocr`，识别后返回文本。PDF 按页栅格化（Gray8），不超过 300 MB。图片（png、jpeg、webp、bmp、tiff）是一页，不超过 50 MB。人名和公司名可以交给可选的 OpenAI 兼容接口，也可以在配置里打开启发式回退。

多进程集群仍然可以开，用来把同一台机器上的几个进程拼在一起。它不是默认用法，也不需要 GPU。

**`ocr.mode`：**

- **`local`（默认）**：本地 PP-OCRv6 **ChineseV6Tiny**（仓库里最轻的中文包，适合笔记本 CPU 或小显存 GPU）。
- **`llm`**：不加载本地 Paddle 模型。每页 JPEG 以 `image_url` 发给多模态 Chat Completions。
- **`wechat`（实验，仅 Windows x64）**：调用本机已安装的微信 OCR 插件。非官方接口，只适合在自己的电脑上对比。

## 环境要求

- Windows / Linux / macOS（x64 与 ARM64）。CI 产出多平台 Native AOT 包
- [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0)（`11.0.100` GA）
- Native AOT 需要本机 C 工具链（`gcc` / `clang` 以及 zlib）
- **x64** 默认 **AVX2**，另有 **AVX-512** 包；**ARM64** 使用 NEON 基线

### 安装 .NET 11（Linux）

```bash
curl -fsSL https://dot.net/v1/dotnet-install.sh -o /tmp/dotnet-install.sh
bash /tmp/dotnet-install.sh --version 11.0.100 --install-dir "$HOME/.dotnet"
export DOTNET_ROOT="$HOME/.dotnet"
export PATH="$HOME/.dotnet:$PATH"
dotnet --list-sdks
```

## 构建与运行

```bash
git clone --recurse-submodules https://github.com/huiyuanai709/miniocr.git
cd miniocr
# 已有工作区缺子模块时：git submodule update --init --recursive
dotnet publish -c Release -r linux-x64 -o ./artifacts/linux-x64
```

换指令集档位（默认 `avx2`）：

```bash
dotnet publish -c Release -r linux-x64 --self-contained true \
  -p:IlcInstructionSet=avx512v2 -o ./artifacts/linux-x64-avx512v2
```

产物需要和原生库放在同一目录：

| 文件 | 说明 |
| --- | --- |
| `MiniOcr` | Native AOT 可执行文件 |
| `libSkiaSharp.so` | Skia（Windows / macOS 为 `.dll` / `.dylib`） |
| `libpdfium.so` | PDFium（后缀同上） |

缺原生库时，栅格化会失败。`PublishSingleFile` 与 `PublishAot=true` 不能同时得到真正的单文件；需要单文件时用下面的非 AOT 模式。

```bash
cd artifacts/linux-x64
./MiniOcr --urls http://0.0.0.0:5080
```

开发模式：

```bash
dotnet run -c Release --urls http://127.0.0.1:5080
```

## Command line

OCR one local file or URL and exit. This does not open a port and does not start the cluster.

```bash
./MiniOcr /path/to/file.pdf
./MiniOcr /path/to/page.png --bbox
./MiniOcr /path/to/file.pdf --pages 1-3 --dpi 96 --out text.json
./MiniOcr /path/to/page.png --overlay --out page.png
./MiniOcr /path/to/page.png --view --out compare.html
./MiniOcr --url http://127.0.0.1:8000/page.jpg --bbox --out text.json
./MiniOcr --help
./MiniOcr --urls http://0.0.0.0:5080
```

Windows:

```bat
MiniOcr.exe C:\scans\合同.pdf --pages 1-3 --bbox --out C:\scans\text.json
MiniOcr.exe C:\scans\page.png --overlay --overlay-page 1 --out C:\scans\page.png
MiniOcr.exe --urls http://0.0.0.0:5080
```

`--pages` uses the same syntax as `POST /ocr` (`1-10`, `5-12`, `1,3,5-8`). Stdout is JSON with each page's `text`. `--bbox` adds `lines` (`text`, `box`, `score`) for local Paddle. `--overlay` writes a PNG and `--view` writes the HTML comparison (`view` wins). Omit `--out` to write that body to stdout. Logs go to stderr. Text-layer pages omit `lines`. `wechat` and `llm` reject `--bbox`, `--overlay`, `--view`, and image input. `MiniOcr --compare <pdf> --pages N` is still the WeChat benchmark's first N pages, not this range.

### 命令行

直接识别一个本地文件或 URL，然后退出。不会监听端口，也不会加入集群。

```bash
./MiniOcr /path/to/file.pdf
./MiniOcr /path/to/page.png --bbox
./MiniOcr /path/to/file.pdf --pages 1-3 --dpi 96 --out text.json
./MiniOcr /path/to/page.png --overlay --out page.png
./MiniOcr /path/to/page.png --view --out compare.html
```

Windows 路径同样可用（含中文）：

```bat
MiniOcr.exe C:\scans\合同.pdf --pages 1-3 --bbox --out C:\scans\text.json
MiniOcr.exe C:\scans\page.png --overlay --out C:\scans\page.png
MiniOcr.exe --urls http://0.0.0.0:5080
```

`--pages` 和 HTTP 的页范围是同一套语法（`1-10`、`5-12`、`1,3,5-8`），不是 `--compare` 的「前 N 页」。默认标准输出是带每页 `text` 的 JSON。`--bbox` 加上行框。`--overlay` 写 PNG，`--view` 写对照 HTML。日志在标准错误。文本层页没有行框。`wechat` 和 `llm` 不能要行框、叠图或图片输入。`--urls` 仍然启动 HTTP 服务。

### 可选：单文件包（非 AOT）

首次运行会把原生库解压到 `$HOME/.net/MiniOcr/<hash>/`。x64 上由 JIT 在运行时探测 AVX2 / AVX-512。

```bash
dotnet publish -c Release -r linux-x64 -o ./artifacts/linux-x64-singlefile \
  -p:MiniOcrSingleFile=true
```

## 配置

优先级：环境变量 `MINIOCR_*` 覆盖 `config.json`。OCR 项为 `null` 且 `autoScaleFromCpu` 为 true 时，按 CPU 核数填写。LLM 的 key 不会写入日志，只显示 `(set)` 或 `(empty)`。

**查找顺序：**

1. `MINIOCR_CONFIG_PATH`（具体文件）
2. 下表里已经存在的文件
3. 否则在规范位置写入示例 `config.json`

| 平台 | 路径 |
| --- | --- |
| Windows | `%APPDATA%\MiniOcr\config.json` |
| macOS | `~/Library/Application Support/MiniOcr/config.json`（也读 `~/.config/MiniOcr/config.json`） |
| Linux | `~/.config/MiniOcr/config.json` |

```json
{
  "llm": {
    "enabled": true,
    "baseUrl": "https://api.openai.com",
    "apiKey": "",
    "apiKeys": [],
    "model": "gpt-4o-mini",
    "timeoutSeconds": 120,
    "maxCharsPerRequest": 300000,
    "pagesPerRequest": 10,
    "maxConcurrency": 8,
    "nerMaxAttempts": 3,
    "ocrConcurrency": 32,
    "ocrMaxCharsHint": 8000,
    "ocrJpegQuality": 70,
    "thinking": false,
    "fallbackToHeuristics": false
  },
  "ocr": {
    "mode": "local",
    "dpi": 96,
    "engines": null,
    "lineWorkers": null,
    "detThreads": null,
    "rasterWorkers": null,
    "renderMode": "parallel",
    "textLayer": "auto",
    "renderProcesses": null,
    "useCls": false,
    "backend": "cpu",
    "vulkanDevice": "",
    "recIntraOpThreads": 1,
    "autoScaleFromCpu": true,
    "wechatOcrPath": "",
    "wechatDir": "",
    "wechatInstances": null,
    "wechatFallbackToLocal": true,
    "wechatConnectTimeoutSeconds": 20,
    "wechatRequestTimeoutSeconds": 60
  }
}
```

`baseUrl` 不要带 `/v1` 后缀，客户端请求 `{baseUrl}/v1/chat/completions`。`llm` 模式需要 `enabled`、至少一个 key、`baseUrl` 和 `model`，否则启动时回退到 `local`。

多个 key 用来提高 NER 并发。`llm.apiKeys` 是字符串数组。环境变量 `MINIOCR_LLM_API_KEYS` 用逗号、分号或换行分隔；设置后覆盖文件里的 `apiKeys`。`llm.apiKey` / `MINIOCR_LLM_API_KEY` 仍是单个 key：环境变量覆盖文件里的 `apiKey`，再并入密钥池，重复的只留一份。池里最多 64 个 key。

每个 key 同时在途的 NER 请求默认 8（至少 1，没有 32 这类低上限），和原来的 `maxConcurrency` 含义相同。`llm.maxConcurrencyPerKey`（或 `MINIOCR_LLM_MAX_CONCURRENCY_PER_KEY`）优先；没设时 `maxConcurrency` 就是每个 key 的上限。N 个可用 key 时，NER 同时在途就是 N × 每 key 并发，不再被另一个全局上限压低。只有乘积超过 `int` 能表示的范围时，才会停在 `int.MaxValue`，以便信号量能建出来。某个 key 收到 HTTP 401 后，本进程停用它，还有别的 key 就换一个重试。日志只记槽位序号，不写 key。视觉 OCR 仍按 `ocrConcurrency` 限流，每次请求从同一个池里借一个未停用的 key，401 同样会停用。

`wechat` 只在 Windows x64 上查找本机插件（`WeChatOCR.exe` 或 `wxocr.dll`，以及同目录的 `mmmojo_64.dll`）。路径留空时按常见安装位置和卸载注册表查找。找不到插件时默认回退 `local`。

### 环境变量

| 变量 | 文件字段 | 默认 | 说明 |
| --- | --- | --- | --- |
| `MINIOCR_OCR_MODE` | `ocr.mode` | `local` | `local`、`llm` 或 `wechat` |
| `MINIOCR_DPI` | `ocr.dpi` | local 96 / llm 72 | 栅格 DPI。请求里可用 `?dpi=` 或 `"dpi"` |
| `MINIOCR_ENGINES` | `ocr.engines` | 按核数 | 页级 `PaddleOcrAll` 个数（仅 local） |
| `MINIOCR_LINE_WORKERS` | `ocr.lineWorkers` | 按核数 | 页内识别并行 |
| `MINIOCR_DET_THREADS` | `ocr.detThreads` | 按核数 | 检测卷积线程 |
| `MINIOCR_REC_INTRA_OP_THREADS` | `ocr.recIntraOpThreads` | 1 | 每个引擎的识别线程。`0` 交给库分配 |
| `MINIOCR_REC_BATCH` | — | 8 | `RecBatchLines` |
| `MINIOCR_DET_LIMIT_SIDE` | `ocr.detLimitSide` | `max(960, DPI×10)` | 检测输入长边上限。随 DPI 走：96 → 960，144 → 1440，150 → 1500，这样提高 DPI 不会在检测前又被缩回 960 |
| `MINIOCR_USE_CLS` | `ocr.useCls` | false | 方向分类 |
| `MINIOCR_RENDER_ANTIALIAS` | `ocr.antiAliasing` | `all` | PDFium 平滑开关：`all` / `none` / `text,images,paths` 的子集。`none` 对应 `RENDER_NO_SMOOTH*`：扫描件从 300 DPI 缩到 96–150 DPI 时按最近邻取样，细笔画会断。只在 CPU 极紧张时才设 `none` |
| `MINIOCR_OCR_BACKEND` | `ocr.backend` | `cpu` | `cpu` / `auto` / `vulkan` / `metal`。`metal` 仅 macOS |
| `MINIOCR_OCR_VULKAN_DEVICE` | `ocr.vulkanDevice` | 空 | 仍写入 `OcrVulkan.DeviceSelector`。当前库忽略该选择器，使用第一块独显。多卡时让进程只看见一张卡（容器 `device_ids` / `NVIDIA_VISIBLE_DEVICES`） |
| `MINIOCR_RASTER_WORKERS` | `ocr.rasterWorkers` | 按核数 | 进程内栅格线程，上限为逻辑核数。`parallel` 时用于回退 |
| `MINIOCR_RENDER_MODE` | `ocr.renderMode` | `parallel` | `parallel` 或 `inprocess` |
| `MINIOCR_RENDER_PROCESSES` | `ocr.renderProcesses` | 1–4 | 并行渲染进程数 |
| `MINIOCR_OCR_TEXT_LAYER` | `ocr.textLayer` | `auto` | `auto` / `off` / `force`。有可用文本层时跳过识别 |
| `MINIOCR_TEXT_LAYER_MIN_CHARS` | `ocr.textLayerMinChars` | 40 | 文本层最短非空白字符 |
| `MINIOCR_TEXT_LAYER_MAX_UNKNOWN_RATIO` | `ocr.textLayerMaxUnknownRatio` | 0.02 | 未知字符比例上限 |
| `MINIOCR_TEXT_LAYER_IMAGE_COVERAGE` | `ocr.textLayerImageCoverage` | 0.55 | 视为扫描页的图片面积占比 |
| `MINIOCR_TEXT_LAYER_IMAGE_MIN_CHARS` | `ocr.textLayerImageMinChars` | 200 | 扫描页或隐形文本层的最短字符 |
| `MINIOCR_LLM_API_KEY` | `llm.apiKey` | 空 | 覆盖文件中的单个 key，再并入密钥池 |
| `MINIOCR_LLM_API_KEYS` | `llm.apiKeys` | 空 | 逗号、分号或换行分隔。设置后覆盖文件里的 `apiKeys`，再与单个 key 合并去重 |
| `MINIOCR_LLM_BASE_URL` | `llm.baseUrl` | — | 覆盖 base URL |
| `MINIOCR_LLM_MODEL` | `llm.model` | — | 覆盖模型名 |
| `MINIOCR_LLM_MAX_CONCURRENCY` | `llm.maxConcurrency` | 8 | 未设置每 key 上限时，每个 key 的 NER 并发（至少 1，无低上限）。N 个 key 时在途是 N 倍 |
| `MINIOCR_LLM_MAX_CONCURRENCY_PER_KEY` | `llm.maxConcurrencyPerKey` | 未设置 | 每个 key 的 NER 并发，优先于 `maxConcurrency`。至少 1，无低上限 |
| `MINIOCR_LLM_PAGES_PER_REQUEST` | `llm.pagesPerRequest` | 10 | 每个文本请求的非空页数 |
| `MINIOCR_LLM_OCR_CONCURRENCY` | `llm.ocrConcurrency` | 32 | 视觉识别页级并发 |
| `MINIOCR_LLM_OCR_JPEG_QUALITY` | `llm.ocrJpegQuality` | 70 | 视觉 JPEG 质量（40–95） |
| `MINIOCR_LLM_THINKING` | `llm.thinking` | false | 思考模式。默认发送 `thinking.type=disabled` |
| `MINIOCR_LLM_JSON_OBJECT` | `llm.jsonObject` | true | `response_format.type=json_object` |
| `MINIOCR_LLM_NER_MAX_ATTEMPTS` | `llm.nerMaxAttempts` | 3 | 每组 NER 的 chat completion 次数（含首次，1–8）。JSON 缺失、截断或类型错误时，剩余次数改为强制 `thinking=enabled` 的纠正请求，并带回错误输出，不再原样重发同一条提示。403 / 408 / 429 / 5xx / 超时 / 连接失败按刚才那次请求短退避重试。401 停用该 key；还有其它 key 则换 key 重试同一次请求，没有剩余 key 时不再重试 |
| `MINIOCR_WECHAT_OCR_PATH` | `ocr.wechatOcrPath` | 空 | 插件可执行文件或 dll |
| `MINIOCR_WECHAT_DIR` | `ocr.wechatDir` | 空 | 含 `mmmojo_64.dll` 的目录 |
| `MINIOCR_WECHAT_INSTANCES` | `ocr.wechatInstances` | 1–3 | 插件进程数 |
| `MINIOCR_WECHAT_FALLBACK` | `ocr.wechatFallbackToLocal` | true | 为 false 时找不到插件则退出 |
| `MINIOCR_CHALLENGE_RESOURCE_DIR` | `challenge.resourceDir` | 空 | 可选的本地 PDF 目录。空（默认）时按 URL 下载。非空时只读，见下文 |

未设置的引擎数、行内线程、检测线程和栅格线程按逻辑核数估算。显式环境变量或文件值优先，栅格线程上限为逻辑核数。小显存 GPU 上引擎数会降为 1。

### 可选：本地 PDF 目录（`POST /ocr` 的 `files[]`，以及 `POST /challenge`、`POST /`）

文件已经在本机目录里时，不必再按请求里的 URL 下载。环境变量优先于 `config.json` 的 `challenge.resourceDir`。两者都空（默认）时，`files[]` 里每一项都要有 `fileId` 和绝对的 http(s) `url`。日常本机识别更直接的是 `POST /ocr` 的 `{"path":"..."}` 或 `POST /ocr/upload`，不必设置这个目录。

目录非空时：

- `files:[{"fileId":"f1"}]` 即可，`url` 可以不传。`f1` 打开 `{目录}/f1.pdf`。`fileId` 已经以 `.pdf` 结尾则不再追加；没有扩展名才追加 `.pdf`。
- 只读。进程不会在该目录里创建、写入、截断、移动、改名或删除文件，也不会把原件挪进集群共享目录。容器里跑时把目录只读挂进去（`:ro`），不要给进程写权限。
- 文件存在：读入内存，`downloadMode=local-resource`，不下载，也不做 URL 预取。日志带 `fileId`、解析后的路径和 `downloadMode`。
- 文件不存在：若同时给了绝对 http(s) `url`，再按原来的方式下载（`downloadMode=url-fallback` 之后仍是实际下载模式）。没有可用 URL 时，该文件记空页并打警告，不让整个任务失败。
- `fileId` 只能是目录下的单个文件名。含 `..`、斜杠或盘符的名字不会拼进目录。
- 集群：协调进程把这份路径交给同机 worker（`LocalPath`），不复制到 `MINIOCR_CLUSTER_SHARED_DIR`，任务结束也不删除原件。每个进程都要设置同一个 `MINIOCR_CHALLENGE_RESOURCE_DIR`，worker 才能就地打开。看不到该文件的 worker 改为向协调进程下载内存里的副本。

```bash
MINIOCR_CHALLENGE_RESOURCE_DIR=/home/deploy/resource ./MiniOcr --urls http://0.0.0.0:5080
```

```bash
curl -sS -X POST http://127.0.0.1:5080/challenge \
  -H 'Content-Type: application/json' \
  -d '{"teamId":1,"key":"k","callbackUrl":"https://example.test/cb","files":[{"fileId":"f1"}]}'
```

## HTTP

| 方法 | 路径 | 说明 |
| --- | --- | --- |
| `GET` | `/health` | 进程、配置路径和当前 OCR 开关。`ocr.mode=local` 时 `ocrModel` 为 `ChineseV6Tiny`；集群打开时 `cluster.model` 同样是这个名字 |
| `POST` | `/ocr` | 同步识别。JSON 里给 `url`，或 `files`，或本机 `path`。PDF 或图片 |
| `POST` | `/ocr/upload` | `multipart` 上传一个 PDF 或图片，也可以表单 `path=` |
| `GET` | `/` | 纯文本接口说明 |

```bash
python3 -m http.server 8000 --directory samples

curl -sS http://127.0.0.1:5080/health

curl -sS -X POST 'http://127.0.0.1:5080/ocr?dpi=96' \
  -H 'Content-Type: application/json' \
  -d '{"url":"http://127.0.0.1:8000/sample-multipage.pdf"}'

curl -sS -X POST http://127.0.0.1:5080/ocr/upload \
  -F "file=@samples/sample-multipage.pdf;type=application/pdf"
```

`?verbose=1` 时，PDF 响应仍只带有规则的页的文本、耗时和 `ruleList`，没有规则的页不出现，页码保持不变。图片的 `verbose=1` 会返回这一页的文本（图片通常没有竞赛规则）。本机文件用 `{"path":"/absolute/path/to/file.pdf"}`。

### 图片、行框和对照

不带 `bbox`、`overlay`、`view` 时，JSON 和以前一样（竞赛回调，或 `verbose=1` 的页文本）。默认模型仍是 `ChineseV6Tiny`。

图片和 PDF 走同一组地址：`POST /ocr` 的 `path`、`url`、`files[].url`，以及 `POST /ocr/upload` 的文件或 `path=`。扩展名或文件头决定类型。支持 png、jpeg/jpg、webp、bmp、tiff（只解码第一帧）。图片是 `page: 1`。`pages` 仍用原来的语法；一张图只有第 1 页，请求 `2` 会 400，`1-10` 会处理第 1 页并带 `pagesClamped`。

限制：图片文件 50 MB；解码后单边不超过 8192，总像素不超过 4000 万（与本地引擎上限一致）。透明通道铺到白底上。JPEG 的 EXIF 方向会先转正，`width` / `height` 和行框都是转正之后的像素。`dpi` 不会缩放图片，响应里的 `dpi` 为 `0`。灰图（Gray8）按 Gray8 送进本地引擎，彩图走原来的 BGRA 路径。`ocr.mode` 不是 `local` 时，图片输入返回 400。

`bbox=1`（查询、JSON `"bbox": true` 或 `1`、表单 `bbox=1`）只在本地 Paddle 上有效。响应改成和 `verbose` 相同的调试 JSON，但列出管道留下的每一页（不只是有规则的页），并在 OCR 页上加 `lines`：

```json
{
  "page": 1,
  "width": 640,
  "height": 160,
  "text": "HELLO",
  "source": "ocr",
  "lines": [
    {
      "text": "HELLO",
      "box": [
        { "x": 12.0, "y": 40.0 },
        { "x": 180.0, "y": 41.0 },
        { "x": 179.0, "y": 90.0 },
        { "x": 11.0, "y": 89.0 }
      ],
      "score": 0.99
    }
  ]
}
```

`box` 的四个点就是库里的 `PaddleOcrDetectionBox`（点 0 到点 3），单位是这一页栅格图的像素，和同页的 `width` / `height` 是同一张图。`score` 是 `RecognitionScore`（softmax 概率），不另设阈值，也不改默认识别行为。页 `text` 仍是各行文本用换行拼起来再去掉首尾空白。没有检出时 `lines` 是 `[]`。

PDF 文本层（`source: textLayer`）没有 OCR 框：`lines` 省略，`source` 保留。需要框时把 `MINIOCR_OCR_TEXT_LAYER=off`。`wechat` 和 `llm` 没有 Paddle 行框，请求 `bbox`、`overlay` 或 `view` 返回 400，说明当前 `ocr.mode`。印章逻辑没有加回来。

`overlay=1` 返回 `image/png`：原图上画出行框和行号（品红色）。`overlayPage` 选 1-based 页，省略则用本次实际处理的第一页。`view=1` 返回一页静态 HTML（图片到 OCR 对照）：左边是原图像素，SVG 框用同一套坐标，右边是文本和 score；悬停或点击一行会高亮对应的框。`view` 优先于 `overlay`。HTML 最多嵌 12 页，更多页要先用 `pages=` 缩小。文本层的页会给出栅格图，但没有框。

集群挑战任务仍只要文本。`/ocr` 上的 bbox / overlay / view 留在收到请求的这个进程里，不会分发给 worker。

```bash
curl -sS -X POST 'http://127.0.0.1:5080/ocr?verbose=1' \
  -H 'Content-Type: application/json' \
  -d '{"path":"/absolute/path/to/page.png"}'

curl -sS -X POST 'http://127.0.0.1:5080/ocr?bbox=1' \
  -H 'Content-Type: application/json' \
  -d '{"path":"/absolute/path/to/page.png"}'

curl -sS -X POST 'http://127.0.0.1:5080/ocr?bbox=1' \
  -H 'Content-Type: application/json' \
  -d '{"url":"http://127.0.0.1:8000/page.jpg"}'

curl -sS -X POST 'http://127.0.0.1:5080/ocr/upload?bbox=1' \
  -F 'file=@page.jpg;type=image/jpeg'

curl -sS -D - -o page-overlay.png \
  -X POST 'http://127.0.0.1:5080/ocr/upload?overlay=1&overlayPage=1' \
  -F 'file=@samples/sample-multipage.pdf;type=application/pdf'

curl -sS -X POST 'http://127.0.0.1:5080/ocr?view=1' \
  -H 'Content-Type: application/json' \
  -d '{"path":"/absolute/path/to/page.png"}' \
  -o compare.html
```

### 只识别一部分页

`pages` 不写时，行为和以前一样：整份 PDF 都做识别。页码从 1 开始，区间两头都包含。字符串、JSON 数组、查询参数是同一种页列表，不是两套语法。

| 想要的页 | JSON | 查询或表单 |
| --- | --- | --- |
| 前 10 页 | `"pages":"1-10"` 或 `"pages":[1,2,3,4,5,6,7,8,9,10]` | `?pages=1-10` |
| 第 5 到第 12 页 | `"pages":"5-12"` | `?pages=5-12` |
| 不连续的几页 | `"pages":"1,3,5-8"` 或 `"pages":[1,3,5,6,7,8]` | `?pages=1,3,5-8` |

`POST /ocr`、`POST /ocr/upload`、`POST /challenge` 和 `POST /` 都认这个字段。JSON（或上传表单）里写了 `pages` 就以它为准；没写再用 `?pages=`，和 `dpi` 一样。一次请求里的每个文件用同一个范围。结果里的页码仍是 PDF 原来的页码，不是从 1 重新编号。

这些情况直接返回 400，不会去下载或栅格化：空的 `pages`、非数字、颠倒的区间（`12-5`）、小于 1 的页码。PDF 比请求短、但请求和文档还有重叠时，把超出末页的部分丢掉：7 页的文件请求 `1-10` 会处理 `1-7`，请求 `5-12` 会处理 `5-7`，并带上 `pagesClamped: true`。整段都落在末页之后（7 页的文件请求 `8-12`）返回 400。

HTTP URL、并且这次任务没有分给集群时，走原来的 Range 会话：只栅格化这些页，读到哪一页再拉哪一段，不会因为指定了页范围就整份下载或整份栅格。Range 不可用时的回退不变，仍是 `http-full-fallback`、`http-range-full`、`http-range-single-fallback`。任务分给集群时，协调进程仍先拿到完整 PDF（Range 会话不能当字节发给 worker），但无论哪台机器渲染，包括并行渲染进程打开的那份本地文件，都只处理请求的页。

`?verbose=1` 多这几个字段：`requestedPages`、`processedPages`、`documentPages`、`pagesClamped`（只有被截短时出现）、`source`（下载方式）、`bytesFetched`。Range 会话还有 `rangeReads`。不带 `verbose` 时，只有请求里写了页范围，这些字段才会出现在每个文件的结果上；没写页范围的响应和以前相同。

`MiniOcr --compare --pages N` 仍是对比工具的「前 N 页」，不是上面这个页范围。命令行识别用 `MiniOcr <文件或 URL> --pages 1-10`（见上面的「命令行」）。`POST /ocr` 的 `pages` 语法与它相同。

### 识别追踪日志

默认开启。每条进来的文件 URL，以及该次任务识别出的文本，写到一份 JSONL。不经过控制台，也不在 OCR 或集群认领循环里写盘。

| 变量 | 默认 | 说明 |
| --- | --- | --- |
| `MINIOCR_OCR_TRACE` | 开 | `0` / `off` / `false` 关闭 |
| `MINIOCR_OCR_TRACE_PATH` | 与 `config.json` 同目录的 `ocr-trace.jsonl` | 绝对路径。Docker 里配置在 `/opt/miniocr/config.docker.json` 时，默认就是 `/opt/miniocr/ocr-trace.jsonl` |
| `MINIOCR_OCR_TRACE_MAX_CHARS` | `8192` | 每页正文上限。超出只保留前缀，并记下原始 `chars` 和 `truncated`。`0` 只记页码和字数，不写正文 |
| `MINIOCR_OCR_TRACE_QUEUE` | `32` | 后台队列长度。满了丢弃新事件，任务照常成功 |

`requestId` 把同一次 HTTP 请求的 URL 和分页文本对上；`fileId` 区分请求里的多个文件。文本按页各写一行，对应管道已经留下的页（空白页本来就不会进入结果）。集群任务另有一行 `kind=job`，用同一个 `requestId` 带上集群 `jobId`。Worker 收到下发的 `sourceUrl` 时记 `cluster-notify`、`cluster-dispatch` 或 `cluster-prefetch`，用 `jobId` 和上面那行对上。页文本只在跑完 `ProcessAsync` 的进程写一次，worker 不把同一份正文再写一遍。

文件 URL 按请求里的原始字符串写入，query、userinfo 和 fragment 都保留，方便对照得分。challenge 的 `key`、callback 全量地址和 LLM API key 仍然不写进这个文件。

进程被直接杀掉时，队列里还没落盘的几条会丢。这不影响识别结果。多个进程不要追加同一个文件。

## SIMD 档位（x64 Native AOT）

指令集在编译期写入二进制。默认 `avx2`（Haswell 及以后）。不设档位时会退回 SSE2，识别会变慢。linux-x64 的两个档位都在 Ubuntu 20.04（glibc 2.31）上编译。

| 包名后缀 | `IlcInstructionSet` | CPU |
| --- | --- | --- |
| （无） | `avx2` | 通用 x64 |
| `-avx512v2` | `avx512v2` | 支持 AVX-512 的较新 x64 |

CPU 不满足档位时进程会退出，并提示缺少指令集，此时改用无后缀包。ARM64 不设置 `IlcInstructionSet`。macOS 只发布 `osx-arm64`。

## 发布包

推送到 `main`、手动运行 **Publish Native AOT**，或发布 GitHub Release / `v*` 标签时，[`.github/workflows/publish.yml`](.github/workflows/publish.yml) 会上传各平台 zip。也可从 Releases 页下载。

- `miniocr-win-x64` / `miniocr-linux-x64`：AOT，AVX2
- `miniocr-win-x64-avx512v2` / `miniocr-linux-x64-avx512v2`：AOT，AVX-512
- `miniocr-osx-arm64` / `miniocr-linux-arm64`：AOT，NEON
- `miniocr-win-x64-singlefile` / `miniocr-linux-x64-singlefile`：单文件，非 AOT

`miniocr-linux-x64`、`miniocr-linux-x64-avx512v2` 和 `miniocr-linux-x64-singlefile` 在 Ubuntu 20.04 容器里编译，Native AOT 链接 glibc 2.31。GitHub 已移除 `ubuntu-20.04` runner，`ubuntu-latest` 的 glibc 更新，在那上面做的 AOT 二进制会在 Ubuntu 20.04 上报 GLIBC 版本错误。这些 zip 可在 Ubuntu 20.04 以及 glibc 不低于 2.31 的系统上运行。

AOT 包请整目录保留可执行文件和 `libSkiaSharp` / `pdfium`。

## 依赖

| 来源 | 说明 |
| --- | --- |
| `external/SimdPaddleOCR` | fork `main` @ `b2ec473`（上游至 `91f1d14`，包 3.0.0，`net10.0`）的 `ProjectReference`（ChineseV6Tiny）。须递归初始化，含 `external/SimdOnnx`。不发布、不引用 NuGet。Apache-2.0 |
| `external/PDFtoImage` | fork 的 `ProjectReference`（含 `PDFtoImage.Parallel`）。MIT |

## Docker / 多进程（可选）

默认不需要这一节。一台机器上想把多张 GPU 或多个进程拼在一起时，才用集群。下面是 8 个进程各绑一张 NVIDIA GPU 的例子。需要已安装 [NVIDIA Container Toolkit](https://docs.nvidia.com/datacenter/cloud-native/container-toolkit/latest/install-guide.html) 的 Linux，以及 Docker Compose v2。

`gpu0` 是协调进程，同时自己也做识别，监听 `5080`。`gpu1`–`gpu7` 是工作进程，端口 `5081`–`5087`。容器之间用服务名互相访问（`http://gpu0:5080` 等）。

主机上的卡号由 compose 里的 `device_ids` / `NVIDIA_VISIBLE_DEVICES` 决定。当前库忽略 `OcrVulkan.DeviceSelector`，进程使用第一块独显。容器里只能看到这一张卡，所以那就是本进程的卡。`MINIOCR_OCR_VULKAN_DEVICE` 仍设为 `0`，不要写成 `1`–`7`；写成别的值也不会换卡。

默认镜像基于 Ubuntu 24.04（运行时需要 glibc 2.38 和 `libicu74`）。GitHub Release 里的 linux-x64 zip 另在 Ubuntu 20.04 容器中构建，链接 glibc 2.31。`Dockerfile` 在构建阶段用仓库源码做 `linux-x64` Native AOT 发布，指令集是 AVX-512（`avx512v2`），再把产物放进运行镜像，并带上 Vulkan loader、字体和 PDFium/Skia 依赖。构建前要初始化子模块，否则缺少 `external/SimdPaddleOCR` 和 `external/PDFtoImage`。密钥只从环境变量进入进程，不写进镜像：

| 变量 | 作用 |
| --- | --- |
| `MINIOCR_LLM_API_KEY` | 覆盖 `config.docker.json` 里空的 `llm.apiKey` |
| `MINIOCR_LLM_API_KEYS` | 可选。逗号、分号或换行分隔的多个 key，与上面的单个 key 合并去重。每个 key 的 NER 并发是 `maxConcurrency`（镜像里是 16）；两个 key 时单个进程的 NER 在途大约是 32 |
| `MINIOCR_CLUSTER_TOKEN` | 覆盖空的 `cluster.token`。为空时集群保持关闭 |

`llm.timeoutSeconds`、`maxCharsPerRequest`、`fallbackToHeuristics` 没有对应环境变量，写在 `config.docker.json`。OCR 为 Vulkan、4 个引擎、DPI 96、关闭方向分类。识别批大小不设 `MINIOCR_REC_BATCH`，24GB 显卡会保持较大的批。8 个进程各自的 `maxConcurrency` 是 16；出口压力大时用 `MINIOCR_LLM_MAX_CONCURRENCY` 调低。

### 推测副本（`speculative retry` 日志）

`Cluster job … speculative retry node=gpuN … leaseMs=40000` **不是租约到期**。空闲 GPU 认领的是已经租给另一张卡的页，两张卡都会把这几页 OCR 跑完，先提交的结果生效。行里的 `leaseMs` 是这份**新副本**的租约：默认每页 `pageTimeoutSeconds=20`，冷启动一批是 2 页，所以 `2 × 20000 = 40000`。普通认领是 Debug；副本、进度汇总，以及真正的 `lease expired`，才是 Information。控制台上会觉得“全是重试”。

副本只在待认领队列已经空、但还有页没完成时发出：

- 未完成页 ≤ `speculativeTailPages`（默认 4）：立刻复制，不管原租约是不是刚发出去。8 张卡上，一次只有 1–4 页要 OCR 的任务（短 PDF，或文本层跳过后只剩几页）会把这些页再跑一遍。2 页任务的日志就是 `leaseMs=40000`，`speculativeCopies` 等于页数，GPU 浪费约 100%。
- 未完成页更多，且 `speculativeStaleLeases` 默认开着：主租约年龄 ≥ `max(2.5 秒, 0.6 × 按这张卡自己的速度估计的剩余时间)` 就复制。页能在大约 1 秒内跑完时，长文档几乎不走这里，浪费通常是队尾 0–4 页。单页到 1.5–2 秒以上、队列又已经见底时，队尾会多出大约一到两成页，并连着打出多行。
- 同一页同时最多两份。结束日志里的 `speculativeCopies` 就是发出去的副本页数（同一页的副本租约到期后又被复制，会再计一次）。Worker 不会因为原卡先交卷而取消已经开始的 OCR。

加大 `MINIOCR_CLUSTER_LEASE_SECONDS` 或 `MINIOCR_CLUSTER_PAGE_TIMEOUT_SECONDS` **不会**减少这种日志，只会让卡死的批更晚回到队列（那一行是 `lease expired`）。join grace、自适应 batch、公平认领也不是这条日志的原因。`MINIOCR_CLUSTER_SPECULATIVE_TAIL=0` 会被夹成 1，最后一页的副本关不掉。

8×4090、每进程 8 个引擎时，所有进程加上：

```bash
MINIOCR_CLUSTER_SPECULATIVE_STALE=0
MINIOCR_CLUSTER_SPECULATIVE_TAIL=1
```

健康的卡不再互相复制默认的队尾 4 页，也不再复制“只跑了 2.5 秒”的租约。最后 1 页仍会复制，用来盖住真正慢的那一页。某张卡没响应时，页要等该批租约到期才回队列（2 页默认 40 秒，一批最长 180 秒）；整次任务的后盾仍是 `jobDeadlineSeconds`（默认 300）。长文档的 `speculativeCopies` 接近 0 就保持这两项。若有一张卡稳定更慢、尾延迟变差，再把 `MINIOCR_CLUSTER_SPECULATIVE_STALE` 设回 `1`。

`MINIOCR_CLUSTER_CAPACITY` 保持 `0`（跟引擎数走，这里是 8）。`renderAheadPages` 保持 4。不要把 capacity 设得比本进程引擎数更大，调度器会高估这张卡的并行度，更容易把还在排队的页当成已经超时。

上传的 PDF 没有可再次下载的地址时，协调进程把它写到 `MINIOCR_CLUSTER_SHARED_DIR`（compose 里是卷 `miniocr-jobs`，挂到 `/var/lib/miniocr/jobs`）。同机的工作进程直接打开这个文件。路径不存在或长度对不上时，仍向协调进程下载。任务结束后删除该文件；渲染进程先放开对它的映射。别的机器上看不到这个路径，所以还是走下载。

本地目录 `MINIOCR_CHALLENGE_RESOURCE_DIR` 里的 PDF 不走上面的复制：worker 就地只读打开原件，任务结束不删除。该目录不要指到 `sharedDir`。

### 不用 Docker：本机脚本起 8 个 GPU 进程 + 1 个 CPU 进程（128 核 + 8×4090）

同一台机器上直接起 8 个 `MiniOcr` 进程时，每个进程都能看到全部 128 个核和 8 张卡，和容器里的情况不同，有几件事要在启动脚本里做：

- **一卡一进程。** 当前库忽略 `MINIOCR_OCR_VULKAN_DEVICE` / `OcrVulkan.DeviceSelector`，每个进程都用自己看见的第一块独显。容器用 `device_ids` / `NVIDIA_VISIBLE_DEVICES` 藏起其他卡。本机直接起多个进程时，这个环境变量不会把进程绑到第 N 张卡，必须让该进程的 Vulkan 枚举里只剩下目标卡。起完后用 `nvidia-smi --query-compute-apps=pid,gpu_uuid --format=csv` 核对每张卡恰好一个进程。
- **按 NUMA 绑核绑内存。** 不绑的话 8 个进程各自按 128 核起线程池、GC 堆和渲染进程，互相抢核。`nvidia-smi topo -m` 里每张卡有所属的 NUMA 节点。每个节点留出最后 2 个逻辑核给 CPU OCR 进程，其余核 `taskset` 给该卡的进程，再用 `numactl --membind` 绑内存。进程内 `Environment.ProcessorCount` 跟着 cpuset 变小，`autoScaleFromCpu` 会据此收缩 raster / 渲染进程数。
- **第 9 个进程走 CPU 后端。** 绑在留出来的核上，`MINIOCR_OCR_BACKEND=cpu`。拉模式按它自己的 pages/s 领页，不会抢走 GPU 上的整批。AVX-512 上 ChineseV6Tiny 是 fp32。不要和 GPU 进程抢同一组核。
- **渲染位图走 tmpfs。** 渲染进程用 `Path.GetTempPath()` 下的文件做内存映射传位图，默认落在磁盘 `/tmp`，会产生无意义的回写。每个进程设 `TMPDIR=/dev/shm/miniocr-gpuN`（先 `mkdir -p`）。
- **三处路径所有进程一致。** `MINIOCR_CHALLENGE_RESOURCE_DIR`、`MINIOCR_CLUSTER_SHARED_DIR`、`MINIOCR_CONFIG_PATH` 用同一个绝对路径，worker 才能就地打开 PDF，而不是向协调进程下载。
- **没有落盘的 Vulkan 管线缓存。** `PipelineCachePath` 为空，`PipelineCacheRestored` 为 false。`SIMD_OCR_VK_PIPELINE_CACHE` 不再生效。

一个可直接套用的片段（`gpu0` 是协调进程，`cpu0` 是第 9 个进程）。每个 NUMA 节点核数 ≤ 4 时不要再往外切核，CPU 进程也就不要起。

```bash
expand_cpulist() {
  awk -F, '{
    for (i = 1; i <= NF; i++) {
      n = split($i, a, "-")
      if (n == 1) print a[1]
      else for (c = a[1]; c <= a[2]; c++) print c
    }
  }' <<<"$1"
}

WORKERS=http://127.0.0.1:5081,http://127.0.0.1:5082,http://127.0.0.1:5083,http://127.0.0.1:5084,http://127.0.0.1:5085,http://127.0.0.1:5086,http://127.0.0.1:5087,http://127.0.0.1:5088
CPU_CPUS=()
for N in 0 1 2 3 4 5 6 7; do
  NODE=$(nvidia-smi topo -m | awk -v g="GPU$N" '$1==g{print $NF}')
  mapfile -t CPUS < <(expand_cpulist "$(cat /sys/devices/system/node/node${NODE}/cpulist)")
  if [ "${#CPUS[@]}" -le 4 ]; then
    GPU_CPUS=$(IFS=,; echo "${CPUS[*]}")
  else
    GPU_CPUS=$(IFS=,; echo "${CPUS[*]:0:${#CPUS[@]}-2}")
    CPU_CPUS+=("${CPUS[@]: -2}")
  fi
  mkdir -p /dev/shm/miniocr-gpu$N
  # OcrVulkan.DeviceSelector is ignored: restrict this process to GPU $N first.
  # The library uses the first discrete device that process can see.
  MINIOCR_CONFIG_PATH=/opt/miniocr/config.json \
  MINIOCR_CLUSTER_ENABLED=1 \
  MINIOCR_CLUSTER_ROLE=$([ $N -eq 0 ] && echo coordinator || echo worker) \
  MINIOCR_CLUSTER_NODE_ID=gpu$N \
  MINIOCR_CLUSTER_ADVERTISE_URL=http://127.0.0.1:$((5080+N)) \
  MINIOCR_CLUSTER_COORDINATOR_URL=http://127.0.0.1:5080 \
  MINIOCR_CLUSTER_WORKERS=$WORKERS \
  MINIOCR_CLUSTER_TOKEN=... MINIOCR_LLM_API_KEY=... \
  MINIOCR_OCR_BACKEND=vulkan \
  MINIOCR_ENGINES=8 MINIOCR_LINE_WORKERS=4 MINIOCR_DET_THREADS=4 \
  MINIOCR_DPI=144 \
  MINIOCR_LLM_PAGES_PER_REQUEST=5 \
  MINIOCR_CLUSTER_SPECULATIVE_STALE=0 MINIOCR_CLUSTER_SPECULATIVE_TAIL=1 \
  MINIOCR_CHALLENGE_RESOURCE_DIR=/data/resource \
  MINIOCR_CLUSTER_SHARED_DIR=/var/lib/miniocr/jobs \
  TMPDIR=/dev/shm/miniocr-gpu$N \
  numactl --membind=$NODE taskset -c "$GPU_CPUS" ./MiniOcr --urls http://0.0.0.0:$((5080+N)) &
done

if [ "${#CPU_CPUS[@]}" -gt 0 ]; then
  CPU_SET=$(IFS=,; echo "${CPU_CPUS[*]}")
  mkdir -p /dev/shm/miniocr-cpu
  MINIOCR_CONFIG_PATH=/opt/miniocr/config.json \
  MINIOCR_CLUSTER_ENABLED=1 \
  MINIOCR_CLUSTER_ROLE=worker \
  MINIOCR_CLUSTER_NODE_ID=cpu0 \
  MINIOCR_CLUSTER_ADVERTISE_URL=http://127.0.0.1:5088 \
  MINIOCR_CLUSTER_COORDINATOR_URL=http://127.0.0.1:5080 \
  MINIOCR_CLUSTER_WORKERS=$WORKERS \
  MINIOCR_CLUSTER_TOKEN=... MINIOCR_LLM_API_KEY=... \
  MINIOCR_OCR_BACKEND=cpu \
  MINIOCR_ENGINES=8 MINIOCR_LINE_WORKERS=2 MINIOCR_DET_THREADS=2 \
  MINIOCR_RASTER_WORKERS=4 MINIOCR_RENDER_PROCESSES=2 \
  MINIOCR_DPI=144 \
  MINIOCR_LLM_PAGES_PER_REQUEST=5 \
  MINIOCR_CLUSTER_SPECULATIVE_STALE=0 MINIOCR_CLUSTER_SPECULATIVE_TAIL=1 \
  MINIOCR_CHALLENGE_RESOURCE_DIR=/data/resource \
  MINIOCR_CLUSTER_SHARED_DIR=/var/lib/miniocr/jobs \
  TMPDIR=/dev/shm/miniocr-cpu \
  taskset -c "$CPU_SET" ./MiniOcr --urls http://0.0.0.0:5088 &
fi
```

几项取值的理由：

- `MINIOCR_ENGINES=8`：24GB 上原来的 4 个引擎占不满卡。提交之间 GPU 在等 CPU 做前后处理，多几个引擎把队列填上。`nvidia-smi dmon -s u` 若显存顶满或单页变慢，改回 6。`MINIOCR_CLUSTER_CAPACITY` 保持 0，认领上限跟着变成 8。
- `MINIOCR_DPI=144`：96 DPI 下五号字只有约 14 px 高，识别器要把它放大到 48 px，形近字错得多。144 DPI 像素量约为 96 的 2.25 倍，渲染和裁剪多花 CPU（128 核有余量）；`MINIOCR_DET_LIMIT_SIDE` 默认跟着从 960 升到 1440，检测在 4090 上多出的仍是毫秒级；识别裁剪统一缩到 48 px 高，耗时基本不变。先用几份样本对比 96 / 144 的实体召回再定。
- `MINIOCR_LINE_WORKERS=4 MINIOCR_DET_THREADS=4`：GPU 后端默认把这两项夹到 2，那是给 8 核机器留的。每张卡大约 14 个核时，8 个引擎各 4 个行并发能把识别批填满，检测前处理也不再排队。CPU 进程只有留出来的核，这两项用 2。
- `MINIOCR_LLM_PAGES_PER_REQUEST=5`：`config.docker.json` 里是 20，一份 20 页以内的文件只会在 OCR 全部结束后发一个 NER 请求。模型现在只输出每页的名字和次数（`{"p":[{"n":1,"c":[["公司",2]],"r":[["姓名",1]]}]}`），`originText` 由本地按页正文截取，输出 token 大约只剩原来的两到三成。5 页一组时前面的组在 OCR 还没结束就开始跑。代价是跨组的形近字互证少了，页边界的拼接仍由"下一页开头"保证。9 个进程各 16 并发，出口足够。
- 文件边界：上一份的待认领队列见底、还在飞的页数少于已参与节点的引擎容量之和时，下一份就会开始。空闲的卡去领下一份；还拿着页的卡不会把同一张 GPU 拆成两份 OCR。NER 仍和原来一样在 OCR 结束后继续跑。
- 认领长轮询：`/cluster/jobs/{id}/claim` 没有可发的页时，协调进程先按 `MINIOCR_CLUSTER_CLAIM_HOLD_MS`（默认 150）等文本层流式分类放出新页或租约回收，再回答 `wait`，worker 不用睡满 `retryAfterMs`。设 `0` 回到立即返回。
- 流式分类期间的认领不再被压成 1 页：调度器把分类器还没公布的页也算进"待办"，8 张卡在队列刚有 3 页时不会各拿 1 页然后空转，`renderAheadPages` 从第一批就生效。

```bash
git submodule update --init --recursive
cp .env.example .env
# 编辑 .env，填入上面两个变量，不要把 .env 提交进仓库

docker compose build
docker compose up
```

健康检查：`curl -sS http://127.0.0.1:5080/health`（GPU 工作进程把端口换成 `5081`–`5087`，CPU 进程是 `5088`）。GPU 预热较慢，compose 的 `start_period` 是 180 秒。

镜像里的二进制带 AVX-512。CPU 没有该指令集时进程会直接退出，改回 AVX2 再构建：

```bash
docker compose build --build-arg ILC_INSTRUCTION_SET=avx2
```

`Dockerfile.publish` 与 `Dockerfile` 是同一套源码发布：

```bash
docker build -f Dockerfile.publish -t miniocr:local .
```

## 许可证

示例与本仓库代码以仓库为准。SimdPaddleOCR 及其模型遵循上游 Apache-2.0。PDFtoImage 遵循其 MIT 许可证。
