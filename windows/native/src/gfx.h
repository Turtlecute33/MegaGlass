// SPDX-License-Identifier: GPL-3.0-only
#pragma once

#include "megaapi.h"

#include <vector>

struct IWICBitmapSource;

namespace megaglass {

/// Makes upload thumbnails and previews with Windows Imaging Component (photos), Media
/// Foundation (a video frame) and Windows.Data.Pdf (the first page of a PDF). The SDK's own
/// providers on Windows need FreeImage, FFmpeg and PDFium; these are part of Windows.
class GfxProcessor final : public mega::MegaGfxProcessor {
public:
    GfxProcessor();
    ~GfxProcessor() override;

    bool readBitmap(const char* name, const char* path) override;
    int getWidth() override;
    int getHeight() override;
    int getBitmapDataSize(int width, int height, int px, int py, int rw, int rh, int hint) override;
    bool getBitmapData(char* bitmapData, size_t size) override;
    void freeBitmap() override;
    const char* supportedImageFormats() override;
    const char* supportedVideoFormats() override;

    static const char* imageFormats();
    static const char* videoFormats();

private:
    IWICBitmapSource* mImage = nullptr;  // decoded, 32bpp premultiplied BGRA, at most 1024 px
    std::vector<char> mOutput;
    bool mMedia = false;  // Media Foundation is on this PC and started: videos get a picture
};

} // namespace megaglass
