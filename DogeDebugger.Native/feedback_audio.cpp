#include <windows.h>
#include <xaudio2.h>
#include <sapi.h>
#include <wrl/client.h>
#include <vector>
#include <new>
#include <cstring>

using Microsoft::WRL::ComPtr;
struct feedback_audio {
    ComPtr<IXAudio2> engine;
    IXAudio2MasteringVoice* master = nullptr;
    IXAudio2SourceVoice* source = nullptr;
    ComPtr<ISpVoice> speech;
    ComPtr<ISpObjectToken> default_voice;
    std::vector<BYTE> samples;
    bool com_initialized = false;

    void stop_wave() noexcept {
        if (source) { source->DestroyVoice(); source = nullptr; }
        samples.clear();
    }
    HRESULT ensure_speech() {
        if (speech) return S_OK;
        HRESULT hr = CoCreateInstance(CLSID_SpVoice, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&speech));
        if (SUCCEEDED(hr)) hr = speech->GetVoice(&default_voice);
        return hr;
    }
    HRESULT select_voice(bool english) {
        HRESULT hr = ensure_speech();
        if (FAILED(hr)) return hr;
        if (!english) return speech->SetVoice(default_voice.Get());
        ComPtr<ISpObjectTokenCategory> category;
        ComPtr<IEnumSpObjectTokens> tokens;
        ComPtr<ISpObjectToken> token;
        hr = CoCreateInstance(CLSID_SpObjectTokenCategory, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&category));
        if (SUCCEEDED(hr)) hr = category->SetId(SPCAT_VOICES, FALSE);
        if (SUCCEEDED(hr)) hr = category->EnumTokens(L"Language=409", nullptr, &tokens);
        if (SUCCEEDED(hr)) hr = tokens->Item(0, &token);
        if (SUCCEEDED(hr) && !token) hr = HRESULT_FROM_WIN32(ERROR_NOT_FOUND);
        return FAILED(hr) ? hr : speech->SetVoice(token.Get());
    }
    ~feedback_audio() {
        stop_wave();
        if (master) master->DestroyVoice();
        engine.Reset();
        if (speech) speech->Speak(nullptr, SPF_PURGEBEFORESPEAK, nullptr);
        default_voice.Reset();
        speech.Reset();
        if (com_initialized) CoUninitialize();
    }
};

extern "C" __declspec(dllexport) HRESULT __cdecl dd_feedback_create(feedback_audio** output) noexcept {
    auto* audio = new (std::nothrow) feedback_audio();
    if (!audio) return E_OUTOFMEMORY;
    HRESULT hr = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    if (FAILED(hr)) { delete audio; return hr; }
    audio->com_initialized = true;
    *output = audio;
    return S_OK;
}
extern "C" __declspec(dllexport) void __cdecl dd_feedback_destroy(feedback_audio* audio) noexcept { delete audio; }

extern "C" __declspec(dllexport) HRESULT __cdecl dd_feedback_wave(feedback_audio* audio,
    const BYTE* format, int format_size, const BYTE* samples, int sample_size) noexcept {
    try {
        if (!audio || !format || !samples || format_size < sizeof(WAVEFORMATEX) || sample_size <= 0) return E_INVALIDARG;
        auto* wf = reinterpret_cast<const WAVEFORMATEX*>(format);
        if (sizeof(WAVEFORMATEX) + wf->cbSize > static_cast<size_t>(format_size)) return E_INVALIDARG;
        HRESULT hr = S_OK;
        if (!audio->engine) hr = XAudio2Create(&audio->engine, 0, XAUDIO2_DEFAULT_PROCESSOR);
        if (SUCCEEDED(hr) && !audio->master) hr = audio->engine->CreateMasteringVoice(&audio->master);
        if (FAILED(hr)) return hr;
        audio->stop_wave();
        audio->samples.assign(samples, samples + sample_size);
        hr = audio->engine->CreateSourceVoice(&audio->source, wf);
        if (FAILED(hr)) { audio->stop_wave(); return hr; }
        XAUDIO2_BUFFER buffer{};
        buffer.Flags = XAUDIO2_END_OF_STREAM;
        buffer.AudioBytes = static_cast<UINT32>(audio->samples.size());
        buffer.pAudioData = audio->samples.data();
        hr = audio->source->SubmitSourceBuffer(&buffer);
        if (SUCCEEDED(hr)) hr = audio->source->Start();
        if (FAILED(hr)) audio->stop_wave();
        return hr;
    }
    catch (const std::bad_alloc&) { return E_OUTOFMEMORY; }
    catch (...) { return E_FAIL; }
}
extern "C" __declspec(dllexport) HRESULT __cdecl dd_feedback_speak(feedback_audio* audio, const wchar_t* text, int english) noexcept {
    if (!audio || !text) return E_INVALIDARG;
    HRESULT hr = audio->select_voice(english != 0);
    return FAILED(hr) ? hr : audio->speech->Speak(text, SPF_ASYNC | SPF_PURGEBEFORESPEAK, nullptr);
}
extern "C" __declspec(dllexport) void __cdecl dd_feedback_stop(feedback_audio* audio) noexcept {
    if (!audio) return;
    audio->stop_wave();
    if (audio->speech) audio->speech->Speak(nullptr, SPF_PURGEBEFORESPEAK, nullptr);
}
extern "C" __declspec(dllexport) int __cdecl dd_feedback_playing(feedback_audio* audio) noexcept {
    if (!audio || !audio->source) return 0;
    XAUDIO2_VOICE_STATE state{};
    audio->source->GetState(&state, XAUDIO2_VOICE_NOSAMPLESPLAYED);
    return state.BuffersQueued > 0;
}

/* Validation path: synthesize through the real SAPI engine into an in-memory
   PCM stream. It never routes the validation utterance to the speakers. */
extern "C" __declspec(dllexport) HRESULT __cdecl dd_feedback_render(feedback_audio* audio, const wchar_t* text,
    int english, BYTE** bytes, int* length) noexcept {
    if (!audio || !text || !bytes || !length) return E_INVALIDARG;
    *bytes = nullptr; *length = 0;
    HRESULT hr = audio->select_voice(english != 0);
    if (FAILED(hr)) return hr;
    ComPtr<IStream> memory;
    ComPtr<ISpStream> stream;
    hr = CreateStreamOnHGlobal(nullptr, TRUE, &memory);
    if (SUCCEEDED(hr)) hr = CoCreateInstance(CLSID_SpStream, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&stream));
    WAVEFORMATEX format{ WAVE_FORMAT_PCM, 1, 22050, 44100, 2, 16, 0 };
    if (SUCCEEDED(hr)) hr = stream->SetBaseStream(memory.Get(), SPDFID_WaveFormatEx, &format);
    if (SUCCEEDED(hr)) hr = audio->speech->SetOutput(stream.Get(), FALSE);
    if (SUCCEEDED(hr)) hr = audio->speech->Speak(text, SPF_ASYNC | SPF_PURGEBEFORESPEAK, nullptr);
    if (SUCCEEDED(hr)) hr = audio->speech->WaitUntilDone(10000);
    if (hr == S_FALSE) { audio->speech->Speak(nullptr, SPF_PURGEBEFORESPEAK, nullptr); hr = HRESULT_FROM_WIN32(ERROR_TIMEOUT); }
    if (SUCCEEDED(hr)) {
        STATSTG info{};
        hr = memory->Stat(&info, STATFLAG_NONAME);
        if (SUCCEEDED(hr) && info.cbSize.QuadPart > 16 * 1024 * 1024) hr = E_OUTOFMEMORY;
        if (SUCCEEDED(hr)) {
            *length = static_cast<int>(info.cbSize.QuadPart);
            *bytes = static_cast<BYTE*>(CoTaskMemAlloc(*length));
            if (!*bytes) hr = E_OUTOFMEMORY;
            else {
                LARGE_INTEGER zero{};
                hr = memory->Seek(zero, STREAM_SEEK_SET, nullptr);
                ULONG read = 0;
                if (SUCCEEDED(hr)) hr = memory->Read(*bytes, *length, &read);
                if (SUCCEEDED(hr) && read != static_cast<ULONG>(*length)) hr = E_FAIL;
            }
        }
    }
    audio->speech->SetOutput(nullptr, TRUE);
    if (FAILED(hr) && *bytes) { CoTaskMemFree(*bytes); *bytes = nullptr; *length = 0; }
    return hr;
}
