# Third-Party Notices

SnapTranslate（拾译）依赖以下第三方或平台组件。它们不由 SnapTranslate 授权，仍按各自许可证或系统条款使用。

## .NET

The Windows x64 package includes the .NET 10 and Windows Desktop runtimes. The corresponding licenses and runtime notices are in the package's `notices` folder. Native OCR dependencies use the Microsoft [Visual C++ x64 redistributable libraries](https://learn.microsoft.com/en-us/cpp/windows/redistributing-visual-cpp-files) supplied with Visual Studio.

## Tesseract OCR

The Windows x64 package includes [Tesseract .NET 5.2.0](https://github.com/charlesw/tesseract) (Copyright 2012–2020 Charles Weld), the native [Tesseract OCR](https://github.com/tesseract-ocr/tesseract) library, English language data from Tesseract.Data.English 4.0.0 and the [Simplified Chinese fast model](https://github.com/tesseract-ocr/tessdata_fast/blob/main/chi_sim.traineddata). See `notices/Apache-2.0.txt`. The package also includes [Leptonica 1.82.0](https://github.com/DanBloomberg/leptonica/blob/1.82.0/leptonica-license.txt). See `notices/Leptonica.txt`.

## PaddleOCR

The optional integration script under `ocr/paddle` uses an explicitly configured Python environment. The package does not include Python, PaddleOCR, PaddlePaddle, or their model weights.

## LibreTranslate-Compatible Service

The C# implementation can send recognized text to a LibreTranslate-compatible HTTP service when `SNAPTRANSLATE_LIBRETRANSLATE_URL` is configured and Microsoft Translator is not configured. The service itself is not bundled in this repository.

## Azure AI Translator

The C# implementation can send recognized text to Microsoft Azure AI Translator when `SNAPTRANSLATE_MICROSOFT_TRANSLATOR_KEY` is configured. The Microsoft service is not bundled in this repository and is governed by Microsoft's applicable Azure terms.
