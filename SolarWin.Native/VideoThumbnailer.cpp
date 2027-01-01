#include "VideoThumbnailer.h"

#include <Windows.h>
#include <mfapi.h>
#include <mferror.h>
#include <mfidl.h>
#include <mfreadwrite.h>
#include <wincodec.h>
#include <wrl/client.h>
#include <algorithm>
#include <cmath>
#include <cstdlib>
#include <cstring>
#include <filesystem>
#include <limits>
#include <mutex>
#include <vector>

using Microsoft::WRL::ComPtr;

#define RETURN_IF_FAILED(expression) do { const HRESULT _hr = (expression); if (FAILED(_hr)) return _hr; } while (false)

namespace
{
    thread_local int g_lastStage = 0;
    thread_local long long g_diagnostics[4]{};

    std::once_flag g_mfOnce;
    HRESULT g_mfInitResult = E_FAIL;

    HRESULT EnsureMediaFoundationStarted() noexcept
    {
        std::call_once(g_mfOnce, []() noexcept {
            g_mfInitResult = MFStartup(MF_VERSION, MFSTARTUP_LITE);
        });
        return g_mfInitResult;
    }

    class ComScope final
    {
    public:
        ComScope() noexcept
        {
            _hr = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
        }

        ~ComScope() noexcept
        {
            if (SUCCEEDED(_hr))
            {
                CoUninitialize();
            }
        }

        HRESULT Status() const noexcept
        {
            return (FAILED(_hr) && _hr != RPC_E_CHANGED_MODE) ? _hr : S_OK;
        }

    private:
        HRESULT _hr = E_FAIL;
    };

    HRESULT ConfigureReader(
        const wchar_t* inputPath,
        ComPtr<IMFSourceReader>& reader,
        UINT& sourceWidth,
        UINT& sourceHeight,
        LONG& defaultStride,
        UINT requestedWidth,
        UINT requestedHeight,
        UINT& targetWidth,
        UINT& targetHeight)
    {
        g_lastStage = 20;
        ComPtr<IMFAttributes> attributes;
        RETURN_IF_FAILED(MFCreateAttributes(&attributes, 4));
        g_lastStage = 21;
        RETURN_IF_FAILED(attributes->SetUINT32(MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS, TRUE));
        RETURN_IF_FAILED(attributes->SetUINT32(MF_SOURCE_READER_ENABLE_VIDEO_PROCESSING, TRUE));
        RETURN_IF_FAILED(attributes->SetUINT32(MF_SOURCE_READER_DISCONNECT_MEDIASOURCE_ON_SHUTDOWN, TRUE));

        g_lastStage = 22;
        RETURN_IF_FAILED(MFCreateSourceReaderFromURL(inputPath, attributes.Get(), &reader));
        g_lastStage = 23;
        RETURN_IF_FAILED(reader->SetStreamSelection(static_cast<DWORD>(MF_SOURCE_READER_ALL_STREAMS), FALSE));
        RETURN_IF_FAILED(reader->SetStreamSelection(static_cast<DWORD>(MF_SOURCE_READER_FIRST_VIDEO_STREAM), TRUE));

        g_lastStage = 24;
        ComPtr<IMFMediaType> nativeType;
        RETURN_IF_FAILED(reader->GetNativeMediaType(static_cast<DWORD>(MF_SOURCE_READER_FIRST_VIDEO_STREAM), 0, &nativeType));
        RETURN_IF_FAILED(MFGetAttributeSize(nativeType.Get(), MF_MT_FRAME_SIZE, &sourceWidth, &sourceHeight));

        g_lastStage = 25;
        ComPtr<IMFMediaType> outputType;
        RETURN_IF_FAILED(MFCreateMediaType(&outputType));
        RETURN_IF_FAILED(outputType->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video));
        RETURN_IF_FAILED(outputType->SetGUID(MF_MT_SUBTYPE, MFVideoFormat_RGB32));
        RETURN_IF_FAILED(outputType->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive));
        RETURN_IF_FAILED(MFSetAttributeSize(outputType.Get(), MF_MT_FRAME_SIZE, sourceWidth, sourceHeight));
        RETURN_IF_FAILED(outputType->SetUINT32(MF_MT_DEFAULT_STRIDE, sourceWidth * 4));

        g_lastStage = 26;
        RETURN_IF_FAILED(reader->SetCurrentMediaType(
            static_cast<DWORD>(MF_SOURCE_READER_FIRST_VIDEO_STREAM), nullptr, outputType.Get()));

        ComPtr<IMFMediaType> actualType;
        RETURN_IF_FAILED(reader->GetCurrentMediaType(
            static_cast<DWORD>(MF_SOURCE_READER_FIRST_VIDEO_STREAM), &actualType));
        RETURN_IF_FAILED(MFGetAttributeSize(actualType.Get(), MF_MT_FRAME_SIZE, &sourceWidth, &sourceHeight));

        UINT32 strideAttr = 0;
        if (SUCCEEDED(actualType->GetUINT32(MF_MT_DEFAULT_STRIDE, &strideAttr)))
        {
            defaultStride = static_cast<LONG>(strideAttr);
        }
        else
        {
            LONG computedStride = 0;
            if (SUCCEEDED(MFGetStrideForBitmapInfoHeader(MFVideoFormat_RGB32.Data1, sourceWidth, &computedStride)))
            {
                defaultStride = computedStride;
            }
            else
            {
                defaultStride = static_cast<LONG>(sourceWidth * 4);
            }
        }

        const double actualRatio = std::min(
            static_cast<double>(requestedWidth) / std::max(1u, sourceWidth),
            static_cast<double>(requestedHeight) / std::max(1u, sourceHeight));
        targetWidth = std::max(1u, static_cast<UINT>(sourceWidth * actualRatio));
        targetHeight = std::max(1u, static_cast<UINT>(sourceHeight * actualRatio));
        return S_OK;
    }

    HRESULT EncodeBitmapToPng(
        IWICImagingFactory* factory,
        BYTE* basePtr,
        UINT stride,
        UINT bufferSize,
        bool flipVertical,
        UINT sourceWidth,
        UINT sourceHeight,
        UINT targetWidth,
        UINT targetHeight,
        const wchar_t* outputPath)
    {
        g_lastStage = 4;
        // MFVideoFormat_RGB32 stores BGRX (padding/undefined alpha byte).
        // CreateBitmapFromMemory copies the caller's scanlines into an owned WIC bitmap
        // using 32bppBGR so WIC ignores the undefined alpha channel.
        ComPtr<IWICBitmap> bitmap;
        RETURN_IF_FAILED(factory->CreateBitmapFromMemory(
            sourceWidth,
            sourceHeight,
            GUID_WICPixelFormat32bppBGR,
            stride,
            bufferSize,
            basePtr,
            &bitmap));

        ComPtr<IWICBitmapSource> currentSource = bitmap;

        if (flipVertical)
        {
            ComPtr<IWICBitmapFlipRotator> flipper;
            RETURN_IF_FAILED(factory->CreateBitmapFlipRotator(&flipper));
            RETURN_IF_FAILED(flipper->Initialize(currentSource.Get(), WICBitmapTransformFlipVertical));
            currentSource = flipper;
        }

        if (targetWidth != sourceWidth || targetHeight != sourceHeight)
        {
            ComPtr<IWICBitmapScaler> scaler;
            RETURN_IF_FAILED(factory->CreateBitmapScaler(&scaler));
            const WICBitmapInterpolationMode mode =
                (targetWidth < sourceWidth || targetHeight < sourceHeight)
                    ? WICBitmapInterpolationModeFant
                    : WICBitmapInterpolationModeLinear;
            RETURN_IF_FAILED(scaler->Initialize(currentSource.Get(), targetWidth, targetHeight, mode));
            currentSource = scaler;
        }

        g_lastStage = 5;
        ComPtr<IWICStream> stream;
        RETURN_IF_FAILED(factory->CreateStream(&stream));
        RETURN_IF_FAILED(stream->InitializeFromFilename(outputPath, GENERIC_WRITE));

        ComPtr<IWICBitmapEncoder> encoder;
        RETURN_IF_FAILED(factory->CreateEncoder(GUID_ContainerFormatPng, nullptr, &encoder));
        RETURN_IF_FAILED(encoder->Initialize(stream.Get(), WICBitmapEncoderNoCache));

        ComPtr<IWICBitmapFrameEncode> frame;
        ComPtr<IPropertyBag2> properties;
        RETURN_IF_FAILED(encoder->CreateNewFrame(&frame, &properties));
        RETURN_IF_FAILED(frame->Initialize(properties.Get()));
        RETURN_IF_FAILED(frame->SetSize(targetWidth, targetHeight));

        // Request 24bppBGR so PNG omits the unused alpha channel (~25% smaller & faster).
        WICPixelFormatGUID outputFormat = GUID_WICPixelFormat24bppBGR;
        RETURN_IF_FAILED(frame->SetPixelFormat(&outputFormat));

        ComPtr<IWICFormatConverter> converter;
        RETURN_IF_FAILED(factory->CreateFormatConverter(&converter));
        RETURN_IF_FAILED(converter->Initialize(
            currentSource.Get(),
            outputFormat,
            WICBitmapDitherTypeNone,
            nullptr,
            0.0,
            WICBitmapPaletteTypeCustom));

        RETURN_IF_FAILED(frame->WriteSource(converter.Get(), nullptr));
        RETURN_IF_FAILED(frame->Commit());
        return encoder->Commit();
    }

    HRESULT StageRowsToContiguousTopDown(
        const BYTE* scanline0,
        LONG pitch,
        UINT positiveStride,
        UINT rowBytes,
        UINT sourceHeight,
        std::vector<BYTE>& stagedOut)
    {
        if (positiveStride < rowBytes || sourceHeight == 0)
        {
            return E_INVALIDARG;
        }

        const size_t totalBytes = static_cast<size_t>(positiveStride) * static_cast<size_t>(sourceHeight);
        if (totalBytes / sourceHeight != positiveStride
            || totalBytes > static_cast<size_t>((std::numeric_limits<UINT>::max)()))
        {
            return E_OUTOFMEMORY;
        }

        stagedOut.assign(totalBytes, 0);
        for (UINT y = 0; y < sourceHeight; ++y)
        {
            const BYTE* srcRow = scanline0 + static_cast<ptrdiff_t>(y) * static_cast<ptrdiff_t>(pitch);
            BYTE* dstRow = stagedOut.data() + static_cast<size_t>(y) * positiveStride;
            std::memcpy(dstRow, srcRow, rowBytes);
        }

        return S_OK;
    }

    HRESULT ReadAndWriteThumbnail(
        IMFSourceReader* reader,
        IWICImagingFactory* factory,
        UINT sourceWidth,
        UINT sourceHeight,
        LONG defaultStride,
        UINT targetWidth,
        UINT targetHeight,
        LONGLONG position,
        const wchar_t* outputPath)
    {
        PROPVARIANT seek{};
        PropVariantInit(&seek);
        seek.vt = VT_I8;
        seek.hVal.QuadPart = std::max<LONGLONG>(0, position);
        const HRESULT seekHr = reader->SetCurrentPosition(GUID_NULL, seek);
        PropVariantClear(&seek);
        if (FAILED(seekHr) && position != 0) return seekHr;

        if (sourceWidth == 0 || sourceHeight == 0 || sourceWidth > (std::numeric_limits<UINT>::max)() / 4)
        {
            return E_INVALIDARG;
        }

        const UINT rowBytes = sourceWidth * 4;
        std::vector<BYTE> staged;
        for (int attempt = 0; attempt < 120; ++attempt)
        {
            DWORD flags = 0;
            ComPtr<IMFSample> sample;
            RETURN_IF_FAILED(reader->ReadSample(
                static_cast<DWORD>(MF_SOURCE_READER_FIRST_VIDEO_STREAM), 0,
                nullptr, &flags, nullptr, &sample));
            if (flags & MF_SOURCE_READERF_ENDOFSTREAM) return MF_E_END_OF_STREAM;
            if (!sample) continue;

            ComPtr<IMFMediaBuffer> buffer;
            RETURN_IF_FAILED(sample->ConvertToContiguousBuffer(&buffer));

            g_diagnostics[0] = sourceWidth;
            g_diagnostics[1] = sourceHeight;

            ComPtr<IMF2DBuffer2> buffer2d2;
            if (SUCCEEDED(buffer.As(&buffer2d2)))
            {
                BYTE* scanline0 = nullptr;
                LONG pitch = 0;
                BYTE* bufferStart = nullptr;
                DWORD bufferLength = 0;
                RETURN_IF_FAILED(buffer2d2->Lock2DSize(
                    MF2DBuffer_LockFlags_Read, &scanline0, &pitch, &bufferStart, &bufferLength));

                g_diagnostics[2] = pitch;
                g_diagnostics[3] = bufferLength;

                const UINT positiveStride = static_cast<UINT>(std::llabs(static_cast<long long>(pitch)));
                const size_t minRequired =
                    (sourceHeight > 1 ? static_cast<size_t>(sourceHeight - 1) * positiveStride : 0) + rowBytes;
                if (positiveStride >= rowBytes && bufferLength >= minRequired)
                {
                    const bool flipVertical = pitch < 0;
                    const BYTE* basePtr = flipVertical
                        ? scanline0 + static_cast<ptrdiff_t>(sourceHeight - 1) * pitch
                        : scanline0;
                    const size_t availBytes =
                        (basePtr >= bufferStart && static_cast<size_t>(basePtr - bufferStart) <= bufferLength)
                            ? (bufferLength - static_cast<size_t>(basePtr - bufferStart))
                            : 0;
                    if (availBytes >= minRequired)
                    {
                        const HRESULT stageHr = StageRowsToContiguousTopDown(
                            scanline0, pitch, positiveStride, rowBytes, sourceHeight, staged);
                        buffer2d2->Unlock2D();
                        if (FAILED(stageHr)) return stageHr;
                        return EncodeBitmapToPng(
                            factory, staged.data(), positiveStride, static_cast<UINT>(staged.size()),
                            /*flipVertical=*/false, sourceWidth, sourceHeight, targetWidth, targetHeight, outputPath);
                    }
                }
                buffer2d2->Unlock2D();
                continue;
            }

            ComPtr<IMF2DBuffer> buffer2d;
            if (SUCCEEDED(buffer.As(&buffer2d)))
            {
                BYTE* scanline0 = nullptr;
                LONG pitch = 0;
                RETURN_IF_FAILED(buffer2d->Lock2D(&scanline0, &pitch));
                g_diagnostics[2] = pitch;

                const UINT positiveStride = static_cast<UINT>(std::llabs(static_cast<long long>(pitch)));
                if (positiveStride < rowBytes)
                {
                    buffer2d->Unlock2D();
                    continue;
                }

                const HRESULT stageHr = StageRowsToContiguousTopDown(
                    scanline0, pitch, positiveStride, rowBytes, sourceHeight, staged);
                buffer2d->Unlock2D();
                if (FAILED(stageHr)) return stageHr;
                return EncodeBitmapToPng(
                    factory, staged.data(), positiveStride, static_cast<UINT>(staged.size()),
                    /*flipVertical=*/false, sourceWidth, sourceHeight, targetWidth, targetHeight, outputPath);
            }

            BYTE* data = nullptr;
            DWORD maxLength = 0;
            DWORD currentLength = 0;
            RETURN_IF_FAILED(buffer->Lock(&data, &maxLength, &currentLength));
            const LONG effectiveStride = defaultStride != 0 ? defaultStride : static_cast<LONG>(rowBytes);
            const UINT positiveStride = std::max<UINT>(
                rowBytes,
                static_cast<UINT>(std::llabs(static_cast<long long>(effectiveStride))));
            g_diagnostics[2] = effectiveStride;
            g_diagnostics[3] = currentLength;
            const size_t minRequired =
                (sourceHeight > 1 ? static_cast<size_t>(sourceHeight - 1) * positiveStride : 0) + rowBytes;
            if (currentLength < minRequired)
            {
                buffer->Unlock();
                continue;
            }

            const BYTE* scanline0 = effectiveStride < 0
                ? data + static_cast<size_t>(sourceHeight - 1) * positiveStride
                : data;
            const LONG pitch = effectiveStride < 0
                ? -static_cast<LONG>(positiveStride)
                : static_cast<LONG>(positiveStride);
            const HRESULT stageHr = StageRowsToContiguousTopDown(
                scanline0, pitch, positiveStride, rowBytes, sourceHeight, staged);
            buffer->Unlock();
            if (FAILED(stageHr)) return stageHr;
            return EncodeBitmapToPng(
                factory, staged.data(), positiveStride, static_cast<UINT>(staged.size()),
                /*flipVertical=*/false, sourceWidth, sourceHeight, targetWidth, targetHeight, outputPath);
        }

        return MF_E_END_OF_STREAM;
    }
}

long __stdcall SolarWin_GenerateVideoThumbnail(
    const wchar_t* inputPath,
    const wchar_t* outputPath,
    unsigned int outputWidth,
    unsigned int outputHeight,
    long long position100ns)
{
    g_lastStage = 0;
    std::fill(std::begin(g_diagnostics), std::end(g_diagnostics), 0);
    if (!inputPath || !outputPath || !*inputPath || !*outputPath || outputWidth == 0 || outputHeight == 0)
        return E_INVALIDARG;

    ComScope com;
    if (FAILED(com.Status())) return com.Status();

    HRESULT mfHr = EnsureMediaFoundationStarted();
    if (FAILED(mfHr)) return mfHr;

    try
    {
        const auto parent = std::filesystem::path(outputPath).parent_path();
        if (!parent.empty()) std::filesystem::create_directories(parent);

        g_lastStage = 1;
        ComPtr<IWICImagingFactory> factory;
        HRESULT hr = CoCreateInstance(
            CLSID_WICImagingFactory2, nullptr, CLSCTX_INPROC_SERVER,
            IID_PPV_ARGS(&factory));
        if (FAILED(hr)) return hr;

        ComPtr<IMFSourceReader> reader;
        UINT sourceWidth = 0;
        UINT sourceHeight = 0;
        LONG defaultStride = 0;
        UINT targetWidth = 0;
        UINT targetHeight = 0;
        g_lastStage = 2;
        hr = ConfigureReader(
            inputPath, reader, sourceWidth, sourceHeight, defaultStride,
            outputWidth, outputHeight, targetWidth, targetHeight);
        if (FAILED(hr)) return hr;

        g_lastStage = 3;
        hr = ReadAndWriteThumbnail(
            reader.Get(), factory.Get(),
            sourceWidth, sourceHeight, defaultStride, targetWidth, targetHeight,
            position100ns, outputPath);
        if (FAILED(hr) && position100ns > 0)
        {
            hr = ReadAndWriteThumbnail(
                reader.Get(), factory.Get(),
                sourceWidth, sourceHeight, defaultStride, targetWidth, targetHeight,
                0, outputPath);
        }
        if (FAILED(hr)) return hr;

        g_lastStage = 6;
        return S_OK;
    }
    catch (const std::filesystem::filesystem_error&)
    {
        return HRESULT_FROM_WIN32(ERROR_CANNOT_MAKE);
    }
    catch (...)
    {
        return E_FAIL;
    }
}

int __stdcall SolarWin_GetLastVideoThumbnailStage()
{
    return g_lastStage;
}

long long __stdcall SolarWin_GetLastVideoThumbnailDiagnostic(int index)
{
    return index >= 0 && index < 4 ? g_diagnostics[index] : 0;
}
