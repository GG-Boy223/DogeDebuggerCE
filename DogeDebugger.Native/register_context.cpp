#include <windows.h>
#include <stdint.h>
#include <vector>
#include <cstring>
#include <cstdio>
#include <new>

struct dd_register {
    char name[16];
    uint32_t size;
    uint32_t group;
    BYTE value[64];
};
static_assert(sizeof(dd_register) == 88);
struct dd_register_context {
    bool wow;
    CONTEXT legacy64{};
    WOW64_CONTEXT legacy32{};
    PCONTEXT context = nullptr;
    std::vector<BYTE> storage;
    PCONTEXT extended = nullptr;
    std::vector<BYTE> extended_storage;
    bool native_extended = false;
    bool extended_dirty = false;
    std::vector<BYTE> extended_original;
    DWORD64 enabled = 0, present = 0;
    DWORD xstate_error = 0;
    HRESULT capture(HANDLE thread, bool is_wow) {
        wow = is_wow;
        DWORD flags = wow ? WOW64_CONTEXT_FLOATING_POINT | WOW64_CONTEXT_EXTENDED_REGISTERS : CONTEXT_FLOATING_POINT;
        DWORD64 supported = GetEnabledXStateFeatures() & ((1ULL << 2) | (1ULL << 5) | (1ULL << 6) | (1ULL << 7));
        if (supported) {
            DWORD length = 0;
            InitializeContext(nullptr, flags | 0x40, &context, &length);
            if (length > 0) {
                storage.resize(length);
                if (InitializeContext(storage.data(), flags | 0x40, &context, &length) &&
                    SetXStateFeaturesMask(context, supported) && get(thread) && GetXStateFeaturesMask(context, &present)) {
                    enabled = supported;
                    extended = context;
                    return S_OK;
                }
            }
            xstate_error = GetLastError();
        }
        if (wow) { legacy32.ContextFlags = flags; context = reinterpret_cast<PCONTEXT>(&legacy32); }
        else { legacy64.ContextFlags = flags; context = &legacy64; }
        if (!get(thread)) return HRESULT_FROM_WIN32(GetLastError());
        if (wow && supported) {
            // WOW64's legacy context owns x87/SSE. Request only XSTATE in
            // the native context to access shared upper hardware lanes;
            // never mix its native integer/control state into WOW64 edits.
            DWORD length = 0;
            InitializeContext(nullptr, CONTEXT_AMD64 | 0x40, &extended, &length);
            if (length > 0) {
                extended_storage.resize(length);
                if (InitializeContext(extended_storage.data(), CONTEXT_AMD64 | 0x40, &extended, &length) &&
                    SetXStateFeaturesMask(extended, supported) && GetThreadContext(thread, extended) &&
                    GetXStateFeaturesMask(extended, &present)) {
                    enabled = supported; native_extended = true; xstate_error = 0;
                    extended_original = extended_storage;
                }
            }
        }
        return S_OK;
    }
    bool get(HANDLE thread) { return wow ? Wow64GetThreadContext(thread, reinterpret_cast<PWOW64_CONTEXT>(context)) : GetThreadContext(thread, context); }
    bool set(HANDLE thread) {
        if (native_extended && extended_dirty && !SetThreadContext(thread, extended)) return false;
        bool success = wow ? Wow64SetThreadContext(thread, reinterpret_cast<PWOW64_CONTEXT>(context)) : SetThreadContext(thread, context);
        if (!success && native_extended && extended_dirty) {
            DWORD failure = GetLastError();
            // The CONTEXT_EX descriptors use relative offsets. Restore the
            // captured bytes into the same aligned allocation before rollback.
            memcpy(extended_storage.data(), extended_original.data(), extended_original.size());
            if (!SetThreadContext(thread, extended)) failure = ERROR_PARTIAL_COPY;
            SetLastError(failure);
        }
        return success;
    }
    XMM_SAVE_AREA32* fx() {
        return wow ? reinterpret_cast<XMM_SAVE_AREA32*>(reinterpret_cast<PWOW64_CONTEXT>(context)->ExtendedRegisters) : &context->FltSave;
    }
    BYTE* feature(DWORD index, DWORD need) {
        DWORD length = 0;
        auto* result = static_cast<BYTE*>(LocateXStateFeature(extended, index, &length));
        return result && length >= need ? result : nullptr;
    }
    HRESULT copy_feature(DWORD index, DWORD offset, BYTE* output, DWORD size) {
        if (!(enabled & (1ULL << index))) return E_NOTIMPL;
        if (!(present & (1ULL << index))) { memset(output, 0, size); return S_OK; }
        BYTE* data = feature(index, offset + size);
        if (!data) return HRESULT_FROM_WIN32(ERROR_INVALID_DATA);
        memcpy(output, data + offset, size);
        return S_OK;
    }
    HRESULT write_feature(DWORD index, DWORD offset, const BYTE* value, DWORD size) {
        if (!(enabled & (1ULL << index))) return E_NOTIMPL;
        DWORD length = 0;
        auto* data = static_cast<BYTE*>(LocateXStateFeature(extended, index, &length));
        if (!data || length < offset + size) return HRESULT_FROM_WIN32(ERROR_INVALID_DATA);
        if (!(present & (1ULL << index))) memset(data, 0, length);
        memcpy(data + offset, value, size);
        extended_dirty = true;
        present |= 1ULL << index;
        return SetXStateFeaturesMask(extended, present) ? S_OK : HRESULT_FROM_WIN32(GetLastError());
    }
};

static unsigned value_tag(const XMM_SAVE_AREA32* fx, unsigned physical) {
    unsigned top = (fx->StatusWord >> 11) & 7;
    const auto* value = reinterpret_cast<const BYTE*>(&fx->FloatRegisters[(physical + 8 - top) & 7]);
    uint64_t mantissa; WORD exponent;
    memcpy(&mantissa, value, 8); memcpy(&exponent, value + 8, 2); exponent &= 0x7FFF;
    return exponent == 0 && mantissa == 0 ? 1 : exponent == 0 || exponent == 0x7FFF || !(mantissa >> 63) ? 2 : 0;
}

static WORD full_tag(const XMM_SAVE_AREA32* fx) {
    WORD result = 0;
    for (unsigned physical = 0; physical < 8; ++physical) {
        unsigned tag = fx->TagWord & (1 << physical) ? value_tag(fx, physical) : 3;
        result |= static_cast<WORD>(tag << (physical * 2));
    }
    return result;
}

extern "C" __declspec(dllexport) HRESULT __cdecl dd_registers_read(HANDLE thread, int wow, dd_register* rows,
    int capacity, int* count, uint64_t* enabled, uint64_t* present, DWORD* xstate_error) noexcept {
    if (!rows || capacity < 128 || !count || !enabled || !present || !xstate_error) return E_INVALIDARG;
    try {
        dd_register_context state;
        HRESULT hr = state.capture(thread, wow != 0);
        if (FAILED(hr)) return hr;
        *count = 0; *enabled = state.enabled; *present = state.present; *xstate_error = state.xstate_error;
        auto add = [&](const char* name, const void* value, unsigned size, unsigned group) {
            if (*count >= capacity) return false;
            dd_register& row = rows[(*count)++]; memset(&row, 0, sizeof(row));
            snprintf(row.name, sizeof(row.name), "%s", name); row.size = size; row.group = group;
            memcpy(row.value, value, size); return true;
        };
        auto* fx = state.fx();
        WORD tag = full_tag(fx);
        add("FCW", &fx->ControlWord, 2, 0); add("FSW", &fx->StatusWord, 2, 0); add("FTW", &tag, 2, 0);
        add("MXCSR", &fx->MxCsr, 4, 0);
        for (int i = 0; i < 8; ++i) { char name[16]; snprintf(name, sizeof(name), "ST%d", i); add(name, &fx->FloatRegisters[i], 10, 1); }
        int base_count = wow ? 8 : 16;
        for (int i = 0; i < base_count; ++i) {
            char name[16]; BYTE bytes[64]{};
            snprintf(name, sizeof(name), "XMM%d", i); add(name, &fx->XmmRegisters[i], 16, 2);
            if (state.enabled & 4) {
                memcpy(bytes, &fx->XmmRegisters[i], 16);
                hr = state.copy_feature(2, i * 16, bytes + 16, 16); if (FAILED(hr)) return hr;
                snprintf(name, sizeof(name), "YMM%d", i); add(name, bytes, 32, 3);
                if (state.enabled & (1ULL << 6)) {
                    hr = state.copy_feature(6, i * 32, bytes + 32, 32); if (FAILED(hr)) return hr;
                    snprintf(name, sizeof(name), "ZMM%d", i); add(name, bytes, 64, 4);
                }
            }
        }
        if (!wow && (state.enabled & (1ULL << 7))) for (int i = 16; i < 32; ++i) {
            char name[16]; BYTE bytes[64]{};
            hr = state.copy_feature(7, (i - 16) * 64, bytes, 64); if (FAILED(hr)) return hr;
            snprintf(name, sizeof(name), "XMM%d", i); add(name, bytes, 16, 2);
            snprintf(name, sizeof(name), "YMM%d", i); add(name, bytes, 32, 3);
            snprintf(name, sizeof(name), "ZMM%d", i); add(name, bytes, 64, 4);
        }
        if (state.enabled & (1ULL << 5)) for (int i = 0; i < 8; ++i) {
            char name[16]; BYTE bytes[8]{};
            hr = state.copy_feature(5, i * 8, bytes, 8); if (FAILED(hr)) return hr;
            snprintf(name, sizeof(name), "K%d", i); add(name, bytes, 8, 5);
        }
        return S_OK;
    }
    catch (const std::bad_alloc&) { return E_OUTOFMEMORY; }
    catch (...) { return E_FAIL; }
}

extern "C" __declspec(dllexport) HRESULT __cdecl dd_registers_write(HANDLE thread, int wow, const char* name,
    const BYTE* bytes, int size) noexcept {
    if (!name || !bytes || size < 1 || size > 64) return E_INVALIDARG;
    try {
        dd_register_context state; HRESULT hr = state.capture(thread, wow != 0); if (FAILED(hr)) return hr;
        auto* fx = state.fx();
        int number = -1; unsigned prefix = 0;
        if (strncmp(name, "XMM", 3) == 0 || strncmp(name, "YMM", 3) == 0 || strncmp(name, "ZMM", 3) == 0) prefix = 3;
        else if (strncmp(name, "ST", 2) == 0) prefix = 2;
        else if (name[0] == 'K') prefix = 1;
        if (prefix) {
            char* end = nullptr; long parsed = strtol(name + prefix, &end, 10);
            if (!end || *end || end == name + prefix || parsed < 0 || parsed > 31) return E_INVALIDARG;
            number = static_cast<int>(parsed);
        }
        if (prefix == 3) {
            int required = name[0] == 'X' ? 16 : name[0] == 'Y' ? 32 : 64;
            if (size != required || (wow && number >= 8)) return E_INVALIDARG;
            if (number >= 16) hr = state.write_feature(7, (number - 16) * 64, bytes, size);
            else {
                memcpy(&fx->XmmRegisters[number], bytes, 16);
                if (size >= 32) hr = state.write_feature(2, number * 16, bytes + 16, 16);
                if (SUCCEEDED(hr) && size == 64) hr = state.write_feature(6, number * 32, bytes + 32, 32);
            }
        }
        else if (prefix == 2) {
            if (number >= 8 || size != 10) return E_INVALIDARG;
            memcpy(&fx->FloatRegisters[number], bytes, 10);
            if (wow) memcpy(reinterpret_cast<PWOW64_CONTEXT>(state.context)->FloatSave.RegisterArea + number * 10, bytes, 10);
        }
        else if (prefix == 1) { if (number >= 8 || size != 8) return E_INVALIDARG; hr = state.write_feature(5, number * 8, bytes, 8); }
        else if (strcmp(name, "MXCSR") == 0) {
            if (size != 4) return E_INVALIDARG;
            DWORD value; memcpy(&value, bytes, 4);
            DWORD mask = fx->MxCsr_Mask ? fx->MxCsr_Mask : 0xFFBF;
            if (value & ~mask) return E_INVALIDARG;
            fx->MxCsr = value;
            if (!wow) state.context->MxCsr = value;
        }
        else if (strcmp(name, "FCW") == 0 || strcmp(name, "FSW") == 0 || strcmp(name, "FTW") == 0) {
            if (size != 2) return E_INVALIDARG;
            WORD value; memcpy(&value, bytes, 2);
            if (name[1] == 'C') fx->ControlWord = value;
            else if (name[1] == 'S') fx->StatusWord = value;
            else {
                // FXSAVE carries one occupancy bit per physical register.
                // FXRSTOR reconstructs valid/zero/special from the payload;
                // accepting an inconsistent full tag would silently change it.
                for (unsigned i = 0; i < 8; ++i) {
                    unsigned tag = (value >> (i * 2)) & 3;
                    if (tag != 3 && tag != value_tag(fx, i)) return HRESULT_FROM_WIN32(ERROR_INVALID_DATA);
                }
                fx->TagWord = 0;
                for (int i = 0; i < 8; ++i) if (((value >> (i * 2)) & 3) != 3) fx->TagWord |= 1 << i;
            }
            if (wow) {
                auto& f = reinterpret_cast<PWOW64_CONTEXT>(state.context)->FloatSave;
                if (name[1] == 'C') f.ControlWord = value; else if (name[1] == 'S') f.StatusWord = value; else f.TagWord = value;
            }
        }
        else return E_INVALIDARG;
        if (FAILED(hr)) return hr;
        return state.set(thread) ? S_OK : HRESULT_FROM_WIN32(GetLastError());
    }
    catch (const std::bad_alloc&) { return E_OUTOFMEMORY; }
    catch (...) { return E_FAIL; }
}
