// SPDX-License-Identifier: GPL-3.0-only
//
// Thumbnails and previews of uploads, made with the imaging parts of Windows.

#include "gfx.h"

#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <unknwn.h>
#include <mfapi.h>
#include <mfidl.h>
#include <mfreadwrite.h>
#include <propvarutil.h>
#include <shcore.h>
#include <wincodec.h>
#include <wrl/client.h>

#include <winrt/Windows.Data.Pdf.h>
#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.Storage.h>
#include <winrt/Windows.Storage.Streams.h>
#include <winrt/Windows.UI.h>

#include <algorithm>
#include <cctype>
#include <cmath>
#include <cstring>
#include <string>

using Microsoft::WRL::ComPtr;

namespace megaglass {

namespace {

// The SDK asks for a 1000 px preview and a 240 px thumbnail. Decoding at this size keeps
// memory low for very large photos.
constexpr UINT kMaxDecodeSize = 1024;

/// COM for the SDK graphics thread that calls the processor, once per thread.
struct ComThread {
    bool ready = false;
    ComThread() { ready = SUCCEEDED(CoInitializeEx(nullptr, COINIT_MULTITHREADED)); }
    ~ComThread()
    {
        if (ready) CoUninitialize();
    }
};

bool enterCom()
{
    thread_local ComThread thread;
    return thread.ready;
}

ComPtr<IWICImagingFactory> factory()
{
    ComPtr<IWICImagingFactory> result;
    CoCreateInstance(CLSID_WICImagingFactory, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&result));
    return result;
}

std::wstring wide(const char* utf8)
{
    if (!utf8) return {};
    int count = MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, utf8, -1, nullptr, 0);
    if (count <= 0) return {};
    std::wstring result(static_cast<size_t>(count), L'\0');
    MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, utf8, -1, result.data(), count);
    result.resize(static_cast<size_t>(count - 1));
    return result;
}

std::string extensionOf(const char* name)
{
    std::string value = name ? name : "";
    size_t dot = value.find_last_of('.');
    if (dot == std::string::npos) return {};
    std::string ext = value.substr(dot + 1);
    std::transform(ext.begin(), ext.end(), ext.begin(), [](unsigned char c) { return static_cast<char>(std::tolower(c)); });
    return ext;
}

bool listed(const char* formats, const std::string& ext)
{
    return !ext.empty() && std::strstr(formats, ("." + ext + ".").c_str()) != nullptr;
}

/// Scales a source down to fit kMaxDecodeSize and copies it into memory as premultiplied BGRA.
ComPtr<IWICBitmapSource> materialize(IWICImagingFactory* wic, IWICBitmapSource* source)
{
    UINT width = 0, height = 0;
    if (FAILED(source->GetSize(&width, &height)) || width == 0 || height == 0) return nullptr;
    ComPtr<IWICBitmapSource> current = source;
    double scale = std::min(1.0, static_cast<double>(kMaxDecodeSize) / std::max(width, height));
    if (scale < 1.0)
    {
        ComPtr<IWICBitmapScaler> scaler;
        UINT w = std::max(1u, static_cast<UINT>(std::lround(width * scale)));
        UINT h = std::max(1u, static_cast<UINT>(std::lround(height * scale)));
        if (FAILED(wic->CreateBitmapScaler(&scaler)) ||
            FAILED(scaler->Initialize(current.Get(), w, h, WICBitmapInterpolationModeHighQualityCubic)))
            return nullptr;
        current = scaler;
    }
    ComPtr<IWICFormatConverter> converter;
    if (FAILED(wic->CreateFormatConverter(&converter)) ||
        FAILED(converter->Initialize(current.Get(), GUID_WICPixelFormat32bppPBGRA, WICBitmapDitherTypeNone, nullptr, 0,
                                     WICBitmapPaletteTypeMedianCut)))
        return nullptr;
    ComPtr<IWICBitmap> bitmap;
    if (FAILED(wic->CreateBitmapFromSource(converter.Get(), WICBitmapCacheOnLoad, &bitmap))) return nullptr;
    return bitmap;
}

/// The EXIF orientation of a photo as a WIC transform.
WICBitmapTransformOptions orientationOf(IWICBitmapFrameDecode* frame)
{
    ComPtr<IWICMetadataQueryReader> reader;
    if (FAILED(frame->GetMetadataQueryReader(&reader))) return WICBitmapTransformRotate0;
    PROPVARIANT value;
    PropVariantInit(&value);
    WICBitmapTransformOptions result = WICBitmapTransformRotate0;
    if (SUCCEEDED(reader->GetMetadataByName(L"System.Photo.Orientation", &value)) && value.vt == VT_UI2)
    {
        switch (value.uiVal)
        {
        case 2: result = WICBitmapTransformFlipHorizontal; break;
        case 3: result = WICBitmapTransformRotate180; break;
        case 4: result = WICBitmapTransformFlipVertical; break;
        case 5: result = static_cast<WICBitmapTransformOptions>(WICBitmapTransformRotate90 | WICBitmapTransformFlipHorizontal); break;
        case 6: result = WICBitmapTransformRotate90; break;
        case 7: result = static_cast<WICBitmapTransformOptions>(WICBitmapTransformRotate270 | WICBitmapTransformFlipHorizontal); break;
        case 8: result = WICBitmapTransformRotate270; break;
        default: break;
        }
    }
    PropVariantClear(&value);
    return result;
}

ComPtr<IWICBitmapSource> rotate(IWICImagingFactory* wic, IWICBitmapSource* source, WICBitmapTransformOptions options)
{
    if (options == WICBitmapTransformRotate0) return source;
    ComPtr<IWICBitmapFlipRotator> rotator;
    if (FAILED(wic->CreateBitmapFlipRotator(&rotator)) || FAILED(rotator->Initialize(source, options))) return source;
    return rotator;
}

ComPtr<IWICBitmapSource> decodeImage(IWICImagingFactory* wic, const std::wstring& path)
{
    ComPtr<IWICBitmapDecoder> decoder;
    if (FAILED(wic->CreateDecoderFromFilename(path.c_str(), nullptr, GENERIC_READ, WICDecodeMetadataCacheOnDemand, &decoder)))
        return nullptr;
    ComPtr<IWICBitmapFrameDecode> frame;
    if (FAILED(decoder->GetFrame(0, &frame))) return nullptr;
    WICBitmapTransformOptions orientation = orientationOf(frame.Get());
    // Scale before the rotation: a rotator reads the whole source.
    UINT width = 0, height = 0;
    if (FAILED(frame->GetSize(&width, &height)) || width == 0 || height == 0) return nullptr;
    ComPtr<IWICBitmapSource> source = frame;
    double scale = std::min(1.0, static_cast<double>(kMaxDecodeSize) / std::max(width, height));
    if (scale < 1.0)
    {
        ComPtr<IWICBitmapScaler> scaler;
        UINT w = std::max(1u, static_cast<UINT>(std::lround(width * scale)));
        UINT h = std::max(1u, static_cast<UINT>(std::lround(height * scale)));
        if (FAILED(wic->CreateBitmapScaler(&scaler)) ||
            FAILED(scaler->Initialize(frame.Get(), w, h, WICBitmapInterpolationModeHighQualityCubic)))
            return nullptr;
        source = scaler;
    }
    ComPtr<IWICFormatConverter> converter;
    if (FAILED(wic->CreateFormatConverter(&converter)) ||
        FAILED(converter->Initialize(source.Get(), GUID_WICPixelFormat32bppPBGRA, WICBitmapDitherTypeNone, nullptr, 0,
                                     WICBitmapPaletteTypeMedianCut)))
        return nullptr;
    ComPtr<IWICBitmap> bitmap;
    if (FAILED(wic->CreateBitmapFromSource(converter.Get(), WICBitmapCacheOnLoad, &bitmap))) return nullptr;
    return materialize(wic, rotate(wic, bitmap.Get(), orientation).Get());
}

/// A frame at one second (or the first frame of a shorter video), with Media Foundation.
ComPtr<IWICBitmapSource> decodeVideo(IWICImagingFactory* wic, const std::wstring& path)
{
    ComPtr<IMFAttributes> attributes;
    if (FAILED(MFCreateAttributes(&attributes, 2))) return nullptr;
    attributes->SetUINT32(MF_SOURCE_READER_ENABLE_VIDEO_PROCESSING, TRUE);
    // Local files only: the reader must not open a URL that a file refers to.
    ComPtr<IMFSourceReader> reader;
    if (FAILED(MFCreateSourceReaderFromURL(path.c_str(), attributes.Get(), &reader))) return nullptr;
    const DWORD stream = static_cast<DWORD>(MF_SOURCE_READER_FIRST_VIDEO_STREAM);
    reader->SetStreamSelection(static_cast<DWORD>(MF_SOURCE_READER_ALL_STREAMS), FALSE);
    if (FAILED(reader->SetStreamSelection(stream, TRUE))) return nullptr;
    ComPtr<IMFMediaType> wanted;
    if (FAILED(MFCreateMediaType(&wanted))) return nullptr;
    wanted->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
    wanted->SetGUID(MF_MT_SUBTYPE, MFVideoFormat_RGB32);
    if (FAILED(reader->SetCurrentMediaType(stream, nullptr, wanted.Get()))) return nullptr;
    ComPtr<IMFMediaType> type;
    if (FAILED(reader->GetCurrentMediaType(stream, &type))) return nullptr;
    UINT32 width = 0, height = 0;
    if (FAILED(MFGetAttributeSize(type.Get(), MF_MT_FRAME_SIZE, &width, &height)) || width == 0 || height == 0) return nullptr;
    LONG stride = static_cast<LONG>(MFGetAttributeUINT32(type.Get(), MF_MT_DEFAULT_STRIDE, width * 4));
    UINT32 rotation = MFGetAttributeUINT32(type.Get(), MF_MT_VIDEO_ROTATION, 0);

    PROPVARIANT position;
    InitPropVariantFromInt64(10'000'000, &position); // 1 s, in 100 ns units
    reader->SetCurrentPosition(GUID_NULL, position);
    PropVariantClear(&position);

    ComPtr<IMFSample> sample;
    for (int attempt = 0; attempt < 30 && !sample; attempt++)
    {
        DWORD flags = 0;
        if (FAILED(reader->ReadSample(stream, 0, nullptr, &flags, nullptr, &sample))) return nullptr;
        if (flags & (MF_SOURCE_READERF_ENDOFSTREAM | MF_SOURCE_READERF_ERROR)) break;
    }
    if (!sample) return nullptr;
    ComPtr<IMFMediaBuffer> buffer;
    if (FAILED(sample->ConvertToContiguousBuffer(&buffer))) return nullptr;
    BYTE* data = nullptr;
    DWORD length = 0;
    if (FAILED(buffer->Lock(&data, nullptr, &length))) return nullptr;
    UINT rowBytes = width * 4;
    UINT absStride = static_cast<UINT>(std::abs(stride));
    std::vector<BYTE> pixels(static_cast<size_t>(rowBytes) * height);
    bool fits = static_cast<size_t>(absStride) * height <= length && absStride >= rowBytes;
    if (fits)
    {
        for (UINT y = 0; y < height; y++)
        {
            // A negative stride is a bottom-up image.
            const BYTE* row = stride < 0 ? data + static_cast<size_t>(absStride) * (height - 1 - y)
                                         : data + static_cast<size_t>(absStride) * y;
            BYTE* out = pixels.data() + static_cast<size_t>(rowBytes) * y;
            std::memcpy(out, row, rowBytes);
            for (UINT x = 0; x < width; x++) out[x * 4 + 3] = 255; // RGB32 has no alpha
        }
    }
    buffer->Unlock();
    if (!fits) return nullptr;
    ComPtr<IWICBitmap> bitmap;
    if (FAILED(wic->CreateBitmapFromMemory(width, height, GUID_WICPixelFormat32bppPBGRA, rowBytes,
                                           static_cast<UINT>(pixels.size()), pixels.data(), &bitmap)))
        return nullptr;
    WICBitmapTransformOptions turn = rotation == 90 ? WICBitmapTransformRotate90
                                   : rotation == 180 ? WICBitmapTransformRotate180
                                   : rotation == 270 ? WICBitmapTransformRotate270
                                                     : WICBitmapTransformRotate0;
    return materialize(wic, rotate(wic, bitmap.Get(), turn).Get());
}

/// The first page of a PDF on white, with Windows.Data.Pdf.
ComPtr<IWICBitmapSource> decodePdf(IWICImagingFactory* wic, const std::wstring& path)
{
    try
    {
        using namespace winrt::Windows::Data::Pdf;
        using namespace winrt::Windows::Storage;
        auto file = StorageFile::GetFileFromPathAsync(path).get();
        auto document = PdfDocument::LoadFromFileAsync(file).get();
        if (document.PageCount() == 0) return nullptr;
        auto page = document.GetPage(0);
        auto size = page.Size();
        if (!std::isfinite(size.Width) || !std::isfinite(size.Height) || size.Width <= 0 || size.Height <= 0) return nullptr;
        double scale = kMaxDecodeSize / std::max<double>(size.Width, size.Height);
        PdfPageRenderOptions options;
        options.DestinationWidth(static_cast<uint32_t>(std::max(1.0, std::round(size.Width * scale))));
        options.DestinationHeight(static_cast<uint32_t>(std::max(1.0, std::round(size.Height * scale))));
        options.BackgroundColor(winrt::Windows::UI::Color{255, 255, 255, 255});
        Streams::InMemoryRandomAccessStream stream;
        page.RenderToStreamAsync(stream, options).get();
        stream.Seek(0);
        ComPtr<IStream> native;
        if (FAILED(CreateStreamOverRandomAccessStream(winrt::get_unknown(stream), IID_PPV_ARGS(&native)))) return nullptr;
        ComPtr<IWICBitmapDecoder> decoder;
        if (FAILED(wic->CreateDecoderFromStream(native.Get(), nullptr, WICDecodeMetadataCacheOnDemand, &decoder))) return nullptr;
        ComPtr<IWICBitmapFrameDecode> frame;
        if (FAILED(decoder->GetFrame(0, &frame))) return nullptr;
        return materialize(wic, frame.Get());
    }
    catch (...)
    {
        // Password-protected, damaged or unsupported: no picture.
        return nullptr;
    }
}

bool hasTransparentPixels(IWICBitmapSource* source)
{
    UINT width = 0, height = 0;
    if (FAILED(source->GetSize(&width, &height))) return true;
    std::vector<BYTE> pixels(static_cast<size_t>(width) * height * 4);
    if (FAILED(source->CopyPixels(nullptr, width * 4, static_cast<UINT>(pixels.size()), pixels.data()))) return true;
    for (size_t i = 3; i < pixels.size(); i += 4)
    {
        if (pixels[i] != 255) return true;
    }
    return false;
}

/// A JPEG has no alpha: the transparent areas become white, not black. The pixels are
/// premultiplied, so the white behind a pixel adds the part that the pixel does not cover.
void fillWhiteBehind(IWICBitmap* bitmap)
{
    WICPixelFormatGUID format{};
    if (FAILED(bitmap->GetPixelFormat(&format)) || !IsEqualGUID(format, GUID_WICPixelFormat32bppPBGRA)) return;
    UINT width = 0, height = 0;
    if (FAILED(bitmap->GetSize(&width, &height)) || width == 0 || height == 0) return;
    WICRect rect{0, 0, static_cast<INT>(width), static_cast<INT>(height)};
    ComPtr<IWICBitmapLock> lock;
    if (FAILED(bitmap->Lock(&rect, WICBitmapLockWrite, &lock))) return;
    UINT stride = 0, size = 0;
    BYTE* data = nullptr;
    if (FAILED(lock->GetStride(&stride)) || FAILED(lock->GetDataPointer(&size, &data)) || !data) return;
    if (stride < width * 4 || static_cast<size_t>(stride) * (height - 1) + static_cast<size_t>(width) * 4 > size) return;
    for (UINT y = 0; y < height; y++)
    {
        BYTE* row = data + static_cast<size_t>(y) * stride;
        for (UINT x = 0; x < width; x++)
        {
            BYTE* pixel = row + static_cast<size_t>(x) * 4;
            int uncovered = 255 - pixel[3];
            for (int channel = 0; channel < 3; channel++)
            {
                pixel[channel] = static_cast<BYTE>(std::min(255, pixel[channel] + uncovered));
            }
            pixel[3] = 255;
        }
    }
}

bool encode(IWICImagingFactory* wic, IWICBitmapSource* source, bool png, std::vector<char>& output)
{
    ComPtr<IStream> stream;
    if (FAILED(CreateStreamOnHGlobal(nullptr, TRUE, &stream))) return false;
    ComPtr<IWICBitmapEncoder> encoder;
    if (FAILED(wic->CreateEncoder(png ? GUID_ContainerFormatPng : GUID_ContainerFormatJpeg, nullptr, &encoder))) return false;
    if (FAILED(encoder->Initialize(stream.Get(), WICBitmapEncoderNoCache))) return false;
    ComPtr<IWICBitmapFrameEncode> frame;
    ComPtr<IPropertyBag2> properties;
    if (FAILED(encoder->CreateNewFrame(&frame, &properties))) return false;
    if (!png)
    {
        PROPBAG2 option{};
        option.pstrName = const_cast<LPOLESTR>(L"ImageQuality");
        VARIANT quality;
        VariantInit(&quality);
        quality.vt = VT_R4;
        quality.fltVal = 0.85f;
        properties->Write(1, &option, &quality);
    }
    if (FAILED(frame->Initialize(properties.Get()))) return false;
    UINT width = 0, height = 0;
    source->GetSize(&width, &height);
    if (FAILED(frame->SetSize(width, height))) return false;
    WICPixelFormatGUID format = png ? GUID_WICPixelFormat32bppBGRA : GUID_WICPixelFormat24bppBGR;
    if (FAILED(frame->SetPixelFormat(&format))) return false;
    ComPtr<IWICFormatConverter> converter;
    if (FAILED(wic->CreateFormatConverter(&converter)) ||
        FAILED(converter->Initialize(source, format, WICBitmapDitherTypeNone, nullptr, 0, WICBitmapPaletteTypeMedianCut)))
        return false;
    if (FAILED(frame->WriteSource(converter.Get(), nullptr)) || FAILED(frame->Commit()) || FAILED(encoder->Commit()))
        return false;
    HGLOBAL memory = nullptr;
    if (FAILED(GetHGlobalFromStream(stream.Get(), &memory))) return false;
    STATSTG stat{};
    if (FAILED(stream->Stat(&stat, STATFLAG_NONAME))) return false;
    const void* bytes = GlobalLock(memory);
    if (!bytes) return false;
    output.assign(static_cast<const char*>(bytes), static_cast<const char*>(bytes) + stat.cbSize.QuadPart);
    GlobalUnlock(memory);
    return !output.empty();
}

/// Media Foundation is on this PC (not on a Windows N edition without the Media Feature Pack).
/// Its DLLs are delay-loaded (CMakeLists.txt): a call with a missing DLL would end the app. The
/// DLLs stay loaded, from the system folder, for the calls that follow.
bool hasMediaFoundation()
{
    for (const wchar_t* name : { L"mfplat.dll", L"mfreadwrite.dll" }) {
        if (!LoadLibraryExW(name, nullptr, LOAD_LIBRARY_SEARCH_SYSTEM32)) return false;
    }
    return true;
}

} // namespace

GfxProcessor::GfxProcessor()
{
    mMedia = hasMediaFoundation() && SUCCEEDED(MFStartup(MF_VERSION, MFSTARTUP_LITE));
}

GfxProcessor::~GfxProcessor()
{
    freeBitmap();
    if (mMedia) MFShutdown();
}

const char* GfxProcessor::imageFormats()
{
    // The SDK makes thumbnails and previews only for these names. readBitmap sends the videos
    // to Media Foundation and PDFs to Windows.Data.Pdf. HEIF, WebP, AVIF and camera raw files
    // need the codecs of the Microsoft Store (most PCs have them); without them there is no
    // picture.
    return ".jpg.jpeg.jpe.jfif.png.gif.bmp.dib.tif.tiff.ico.jxr.wdp.heic.heif.hif.webp.avif.pdf."
           "dng.cr2.cr3.crw.nef.nrw.arw.srf.sr2.raf.orf.rw2.pef.srw.3fr.erf.mrw."
           "mp4.m4v.mov.3gp.3g2.wmv.avi.mkv.";
}

const char* GfxProcessor::videoFormats() { return ".mp4.m4v.mov.3gp.3g2.wmv.avi.mkv."; }

const char* GfxProcessor::supportedImageFormats() { return imageFormats(); }
const char* GfxProcessor::supportedVideoFormats() { return videoFormats(); }

bool GfxProcessor::readBitmap(const char* name, const char* path)
{
    freeBitmap();
    if (!path || !enterCom()) return false;
    std::wstring file = wide(path);
    if (file.empty()) return false;
    // The SDK keeps long-path prefixes internally; WinRT file APIs do not take them.
    if (file.rfind(LR"(\\?\UNC\)", 0) == 0) file = LR"(\\)" + file.substr(8);
    else if (file.rfind(LR"(\\?\)", 0) == 0) file = file.substr(4);
    auto wic = factory();
    if (!wic) return false;
    std::string ext = extensionOf(name ? name : path);
    ComPtr<IWICBitmapSource> image;
    if (ext == "pdf") image = decodePdf(wic.Get(), file);
    else if (listed(videoFormats(), ext)) image = mMedia ? decodeVideo(wic.Get(), file) : nullptr;
    else image = decodeImage(wic.Get(), file);
    mImage = image.Detach();
    return mImage != nullptr;
}

int GfxProcessor::getWidth()
{
    UINT width = 0, height = 0;
    if (mImage) mImage->GetSize(&width, &height);
    return static_cast<int>(width);
}

int GfxProcessor::getHeight()
{
    UINT width = 0, height = 0;
    if (mImage) mImage->GetSize(&width, &height);
    return static_cast<int>(height);
}

int GfxProcessor::getBitmapDataSize(int width, int height, int px, int py, int rw, int rh, int hint)
{
    mOutput.clear();
    if (!mImage || width <= 0 || height <= 0 || rw <= 0 || rh <= 0 || px < 0 || py < 0) return 0;
    if (px + rw > width || py + rh > height) return 0;
    if (!enterCom()) return 0;
    auto wic = factory();
    if (!wic) return 0;

    // The SDK gives the size of the scaled image and the part of it (from the top-left corner)
    // that becomes the picture.
    ComPtr<IWICBitmapScaler> scaler;
    if (FAILED(wic->CreateBitmapScaler(&scaler)) ||
        FAILED(scaler->Initialize(mImage, static_cast<UINT>(width), static_cast<UINT>(height),
                                  WICBitmapInterpolationModeHighQualityCubic)))
        return 0;
    ComPtr<IWICBitmapClipper> clipper;
    WICRect rect{px, py, rw, rh};
    if (FAILED(wic->CreateBitmapClipper(&clipper)) || FAILED(clipper->Initialize(scaler.Get(), &rect))) return 0;
    ComPtr<IWICBitmap> result;
    if (FAILED(wic->CreateBitmapFromSource(clipper.Get(), WICBitmapCacheOnLoad, &result))) return 0;

    // The SDK allows PNG for every thumbnail. As in the SDK's FreeImage processor, only
    // transparent images use it: opaque photos are much smaller as JPEG.
    bool png = hint == GFX_HINT_FORMAT_PNG && hasTransparentPixels(result.Get());
    if (!png) fillWhiteBehind(result.Get());
    if (!encode(wic.Get(), result.Get(), png, mOutput)) mOutput.clear();
    return static_cast<int>(mOutput.size());
}

bool GfxProcessor::getBitmapData(char* bitmapData, size_t size)
{
    if (mOutput.empty() || size < mOutput.size()) return false;
    std::memcpy(bitmapData, mOutput.data(), mOutput.size());
    return true;
}

void GfxProcessor::freeBitmap()
{
    if (mImage)
    {
        mImage->Release();
        mImage = nullptr;
    }
    mOutput.clear();
    mOutput.shrink_to_fit();
}

} // namespace megaglass
