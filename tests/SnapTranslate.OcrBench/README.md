# 内置 OCR 取词基准

在 Windows 和 .NET 10 下运行。先构建 Release 并准备一个同时含有 `eng.traineddata` 和 `chi_sim.traineddata` 的目录。程序只使用指定语言模型和内存生成的样图，不启动拾译界面，不读取用户屏幕、鼠标、剪贴板或配置文件，也不请求翻译服务。

```powershell
dotnet build .\src\SnapTranslate\SnapTranslate.csproj -c Release
$models = '.\src\SnapTranslate\bin\Release\net10.0-windows\tessdata'
dotnet run --project .\tests\SnapTranslate.OcrBench -c Release -- "$models" "$env:TEMP\ocr-current.json" 3
```

复测保留的旧版时，用 `SnapTranslateOutput` 指向旧版编译输出目录，并保持同一份模型和基准代码。基准会读取该目录的 SnapTranslate、Tesseract 及原生 DLL，不会修改旧版本。建议给不同快照使用不同的构建输出，避免混入上次构建的 DLL。

```powershell
$old = 'D:\path\to\saved-release'
$out = Join-Path $env:TEMP 'SnapTranslate-bench-old'
dotnet build .\tests\SnapTranslate.OcrBench -c Release "-p:SnapTranslateOutput=$old" --artifacts-path $out
dotnet "$out\bin\SnapTranslate.OcrBench\release\SnapTranslate.OcrBench.dll" "$models" "$env:TEMP\ocr-old.json" 3
```

- 56 条样本由 7 组文本和目标词、浅深两种底色、12 / 14 / 16 / 20 像素字号组成。使用 Segoe UI、Arial、Consolas、Microsoft YaHei UI 字体，按字形测量得到目标词中心点。图像尺寸为 360×140，屏幕原点为负坐标。
- 冷启动统计同一进程中 5 次新建引擎后的首次识别，包含第一次加载依赖和即时编译。它无法代表完整程序启动速度，5 次的 P95 是最慢的一次。
- 支持模型预热的版本会另测 5 个新引擎分别完成预热后的首次取词。此项已排除后台加载模型的时间，也不会模拟加载尚未完成时用户立即取词的等待时间。
- 热路径先预热一次，再对同一个引擎逐张执行多轮取词。统计起点为已有位图，终点为选出鼠标点对应单词。包括 OCR 和选词，不含造图、实际截屏、鼠标停留、其他取词渠道、联网和弹窗。命中要求与预期完整词逐字符一致，区分大小写。P50 和 P95 采用最近秩。
- JSON 记录程序集与两个模型的 SHA-256、原始时长和每次实际返回值。同机、相同模型和相同字体下才适合直接比较。新版本在计时外另验并发访问、排队取消、释放、预热期间取词、启动后立即退出和模型缺失。
