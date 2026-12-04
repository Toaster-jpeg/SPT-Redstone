// Capture.cpp - debug frame capture and replay: records a few consecutive frames' inputs, intermediate results and denoiser
// dispatches to disk, and replays them offline. Exports in include/ToastRT.h ("DEBUG: frame capture + replay"), internal
// hooks in Capture.h.
//
// Capture: RtDebugCaptureArm (main thread) sizes the capture (memory / disk), a worker thread preallocates one READBACK buffer
// per frame (+ the GI parts array + a timestamp heap), then the render-thread hooks in Frame.cpp record N consecutive frames:
// CopyTextureRegion of every named resource at the end of the list where it is valid, plus the frame's params and the two RR
// dispatch records. After the last frame the worker waits for our fence and writes the files (rows repacked tightly), then
// frees everything. Nothing here runs unless armed: every hook starts with CapHot() (one relaxed atomic load).
// Replay: RtDebugReplay re-creates the RR contexts from the records (Denoiser.cpp, same Create path + callbacks), uploads the
// captured inputs (overrides applied on the CPU), dispatches, runs CSSunApply + CSCompositeCap on its own heap, reads back,
// writes the outputs and compares them with the captured ones.
// 1.5: in.stencil (the 1.4 character / hands mask t26, on frames C# wrote it) and the game's post
// textures post.prism_in / post.prism_out / post.prism_adapt (RtDebugCaptureGameTexture 1..3: host copies of what PrismEffects
// read and wrote, copied at the FRAME_BEGIN after each captured frame like in.motion).
#include "RtInternal.h"
#include "Capture.h"
#include "ffx_api.h"        // FFX_DENOISER_SIGNAL_* for the replay's checkerboard emulation
#include "ffx_denoiser.h"
#include "DnScale.h"   // replay override dn.scale

#include <atomic>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <cwchar>
#include <mutex>
#include <string>
#include <thread>
#include <vector>
#include <algorithm>
#include <memory>

namespace rt {
bool FrameCapGeometry(uint32_t& w, uint32_t& h, uint32_t& traceW, bool& rrDebug);   // Frame.cpp
uint32_t FrameNativeModeBits();                                                      // Frame.cpp
std::atomic<int> g_capHot{0};
}

namespace {
using namespace rt;

// ================================================================================================================
// small JSON (parse + write): objects, arrays, numbers, strings, true/false/null
struct JVal {
    enum T { NUL, BOOL, NUM, STR, ARR, OBJ } t = NUL;
    bool b = false; double n = 0; std::string s;
    std::vector<JVal> a;
    std::vector<std::pair<std::string, JVal>> o;
    const JVal* Get(const char* k) const { for (auto& e : o) if (e.first == k) return &e.second; return nullptr; }
};
struct JParser {
    const char* p; const char* e; std::string err;
    void Ws() { while (p < e && (*p == ' ' || *p == '\t' || *p == '\n' || *p == '\r')) ++p; }
    bool Fail(const char* m) { if (err.empty()) err = m; return false; }
    bool Str(std::string& out) {
        if (p >= e || *p != '"') return Fail("string expected");
        ++p;
        while (p < e && *p != '"') {
            char c = *p++;
            if (c == '\\' && p < e) {
                char x = *p++;
                switch (x) {
                case 'n': out += '\n'; break; case 't': out += '\t'; break; case 'r': out += '\r'; break;
                case 'b': out += '\b'; break; case 'f': out += '\f'; break;
                case 'u': {
                    if (e - p < 4) return Fail("bad \\u");
                    unsigned v = (unsigned)strtoul(std::string(p, 4).c_str(), nullptr, 16); p += 4;
                    if (v < 0x80) out += (char)v;
                    else if (v < 0x800) { out += (char)(0xC0 | (v >> 6)); out += (char)(0x80 | (v & 0x3F)); }
                    else { out += (char)(0xE0 | (v >> 12)); out += (char)(0x80 | ((v >> 6) & 0x3F)); out += (char)(0x80 | (v & 0x3F)); }
                    break;
                }
                default: out += x; break;
                }
            } else out += c;
        }
        if (p >= e) return Fail("unterminated string");
        ++p;
        return true;
    }
    bool Val(JVal& v, int depth = 0) {
        if (depth > 64) return Fail("too deep");
        Ws();
        if (p >= e) return Fail("value expected");
        char c = *p;
        if (c == '{') {
            v.t = JVal::OBJ; ++p; Ws();
            if (p < e && *p == '}') { ++p; return true; }
            for (;;) {
                Ws(); std::string k; if (!Str(k)) return false;
                Ws(); if (p >= e || *p != ':') return Fail("':' expected"); ++p;
                JVal x; if (!Val(x, depth + 1)) return false;
                v.o.emplace_back(k, std::move(x));
                Ws(); if (p < e && *p == ',') { ++p; continue; }
                if (p < e && *p == '}') { ++p; return true; }
                return Fail("',' or '}' expected");
            }
        }
        if (c == '[') {
            v.t = JVal::ARR; ++p; Ws();
            if (p < e && *p == ']') { ++p; return true; }
            for (;;) {
                JVal x; if (!Val(x, depth + 1)) return false;
                v.a.push_back(std::move(x));
                Ws(); if (p < e && *p == ',') { ++p; continue; }
                if (p < e && *p == ']') { ++p; return true; }
                return Fail("',' or ']' expected");
            }
        }
        if (c == '"') { v.t = JVal::STR; return Str(v.s); }
        if (!strncmp(p, "true", 4)) { v.t = JVal::BOOL; v.b = true; p += 4; return true; }
        if (!strncmp(p, "false", 5)) { v.t = JVal::BOOL; v.b = false; p += 5; return true; }
        if (!strncmp(p, "null", 4)) { v.t = JVal::NUL; p += 4; return true; }
        char* end = nullptr;
        std::string tmp(p, (size_t)std::min<ptrdiff_t>(e - p, 64));
        v.n = strtod(tmp.c_str(), &end);
        if (end == tmp.c_str()) return Fail("bad value");
        v.t = JVal::NUM; p += (end - tmp.c_str());
        return true;
    }
};
bool JParse(const char* text, JVal& out, std::string& err)
{
    JParser ps{text, text + strlen(text), {}};
    if (!ps.Val(out)) { err = ps.err; return false; }
    ps.Ws();
    if (ps.p != ps.e) { err = "trailing characters"; return false; }
    return true;
}
void JEsc(std::string& o, const std::string& s)
{
    o += '"';
    for (unsigned char c : s) {
        if (c == '"' || c == '\\') { o += '\\'; o += (char)c; }
        else if (c < 0x20) { char b[8]; snprintf(b, sizeof(b), "\\u%04x", c); o += b; }
        else o += (char)c;
    }
    o += '"';
}
void JWrite(std::string& o, const JVal& v)
{
    char b[48];
    switch (v.t) {
    case JVal::NUL: o += "null"; break;
    case JVal::BOOL: o += v.b ? "true" : "false"; break;
    case JVal::NUM: snprintf(b, sizeof(b), "%.9g", v.n); o += b; break;
    case JVal::STR: JEsc(o, v.s); break;
    case JVal::ARR: o += '['; for (size_t i = 0; i < v.a.size(); ++i) { if (i) o += ','; JWrite(o, v.a[i]); } o += ']'; break;
    case JVal::OBJ: o += '{'; for (size_t i = 0; i < v.o.size(); ++i) { if (i) o += ','; JEsc(o, v.o[i].first); o += ':'; JWrite(o, v.o[i].second); } o += '}'; break;
    }
}
// writer helpers
struct JOut {
    std::string s; bool first = true;
    void Key(const char* k) { if (!first) s += ','; first = false; JEsc(s, k); s += ':'; }
    void Open(const char* k, char c) { if (k) Key(k); else { if (!first) s += ','; } s += c; first = true; }
    void Close(char c) { s += c; first = false; }
    void Raw(const char* k, const std::string& raw) { Key(k); s += raw; }
    void Num(const char* k, double v) { char b[48]; snprintf(b, sizeof(b), std::isfinite(v) ? "%.9g" : "null", v); Key(k); s += b; }
    void U(const char* k, uint64_t v) { char b[32]; snprintf(b, sizeof(b), "%llu", (unsigned long long)v); Key(k); s += b; }
    void B(const char* k, bool v) { Key(k); s += v ? "true" : "false"; }
    void Str(const char* k, const std::string& v) { Key(k); JEsc(s, v); }
    void Arr(const char* k, const float* v, int n) { Key(k); s += '['; char b[32]; for (int i = 0; i < n; ++i) { snprintf(b, sizeof(b), "%s%.9g", i ? "," : "", (double)v[i]); s += b; } s += ']'; }
    void ArrU(const char* k, const uint32_t* v, int n) { Key(k); s += '['; char b[32]; for (int i = 0; i < n; ++i) { snprintf(b, sizeof(b), "%s%u", i ? "," : "", v[i]); s += b; } s += ']'; }
};

std::string U8(const wchar_t* w)
{
    if (!w || !*w) return std::string();
    int n = WideCharToMultiByte(CP_UTF8, 0, w, -1, nullptr, 0, nullptr, nullptr);
    if (n <= 1) return std::string();
    std::string s((size_t)n, '\0');
    WideCharToMultiByte(CP_UTF8, 0, w, -1, &s[0], n, nullptr, nullptr);
    s.resize((size_t)n - 1);
    return s;
}
std::wstring Wide(const std::string& s)
{
    if (s.empty()) return std::wstring();
    int n = MultiByteToWideChar(CP_UTF8, 0, s.c_str(), -1, nullptr, 0);
    std::wstring w((size_t)(n > 0 ? n : 1), L'\0');
    MultiByteToWideChar(CP_UTF8, 0, s.c_str(), -1, &w[0], n);
    w.resize(n > 0 ? (size_t)n - 1 : 0);
    return w;
}
bool MkDirs(const std::wstring& path)
{
    if (path.empty()) return false;
    DWORD a = GetFileAttributesW(path.c_str());
    if (a != INVALID_FILE_ATTRIBUTES) return (a & FILE_ATTRIBUTE_DIRECTORY) != 0;
    size_t cut = path.find_last_of(L"\\/");
    if (cut != std::wstring::npos && cut > 2) MkDirs(path.substr(0, cut));
    return CreateDirectoryW(path.c_str(), nullptr) || GetLastError() == ERROR_ALREADY_EXISTS;
}
bool WriteFileAll(const std::wstring& path, const void* data, size_t n)
{
    FILE* f = _wfopen(path.c_str(), L"wb");
    if (!f) return false;
    const bool ok = n == 0 || fwrite(data, 1, n, f) == n;
    return fclose(f) == 0 && ok;
}
bool ReadFileAll(const std::wstring& path, std::vector<uint8_t>& out)
{
    FILE* f = _wfopen(path.c_str(), L"rb");
    if (!f) return false;
    _fseeki64(f, 0, SEEK_END); long long n = _ftelli64(f); _fseeki64(f, 0, SEEK_SET);
    if (n < 0) { fclose(f); return false; }
    out.resize((size_t)n);
    const bool ok = n == 0 || fread(out.data(), 1, (size_t)n, f) == (size_t)n;
    fclose(f);
    return ok;
}
double ClockMs() { LARGE_INTEGER f, c; QueryPerformanceFrequency(&f); QueryPerformanceCounter(&c); return (double)c.QuadPart * 1000.0 / (double)f.QuadPart; }

// half <-> float
float HalfToF(uint16_t h)
{
    const uint32_t s = (h >> 15) & 1u, e = (h >> 10) & 0x1Fu, m = h & 0x3FFu;
    uint32_t f;
    if (e == 0) {
        if (m == 0) f = s << 31;
        else { int ee = -1; uint32_t mm = m; do { ++ee; mm <<= 1; } while (!(mm & 0x400u)); f = (s << 31) | ((uint32_t)(127 - 15 - ee) << 23) | ((mm & 0x3FFu) << 13); }
    } else if (e == 31) f = (s << 31) | 0x7F800000u | (m << 13);
    else f = (s << 31) | ((e + 112u) << 23) | (m << 13);
    float r; memcpy(&r, &f, 4); return r;
}
uint16_t FToHalf(float v)
{
    uint32_t x; memcpy(&x, &v, 4);
    const uint32_t s = (x >> 16) & 0x8000u;
    const int e = (int)((x >> 23) & 0xFF) - 127 + 15;
    uint32_t m = x & 0x7FFFFFu;
    if (((x >> 23) & 0xFF) == 0xFF) return (uint16_t)(s | 0x7C00u | (m ? 0x200u : 0u));
    if (e >= 31) return (uint16_t)(s | 0x7BFFu);                       // clamp to 65504 (no inf)
    if (e <= 0) {
        if (e < -10) return (uint16_t)s;
        m |= 0x800000u;
        const int shift = 14 - e;
        uint32_t hm = m >> shift; const uint32_t rem = m & ((1u << shift) - 1u), half = 1u << (shift - 1);
        if (rem > half || (rem == half && (hm & 1u))) ++hm;
        return (uint16_t)(s | hm);
    }
    uint32_t hm = m >> 13; const uint32_t rem = m & 0x1FFFu;
    uint32_t r = s | ((uint32_t)e << 10) | hm;
    if (rem > 0x1000u || (rem == 0x1000u && (hm & 1u))) ++r;
    return (uint16_t)r;
}

// ================================================================================================================
// texture items
enum Src { SRC_SH0 = 0 /* + RtShared */, SRC_LIN = 16, SRC_MOT, SRC_NRM, SRC_DIF, SRC_SPC, SRC_GIN, SRC_AON, SRC_SUNN, SRC_GID, SRC_AOD,
           SRC_SUND, SRC_RRDBG, SRC_GIPARTS, SRC_STENCIL /* RT_SHARED_STENCIL (optional, main view) */ };
enum When { AT_A = 0, AT_B = 1, AT_C_BEFORE = 2, AT_C_AFTER = 3 };
struct ItemSpec {
    const char* name; int src; int when; uint32_t set; uint32_t slice; DXGI_FORMAT resFmt, viewFmt; uint32_t bpp;
    bool traceW; const char* space; const char* meaning; const char* aliasOf;
};
#define F(x) DXGI_FORMAT_##x
const ItemSpec kItems[] = {
    { "in.depth",    SRC_SH0 + RT_SHARED_DEPTH,    AT_A, RT_CAP_SET_IN, 0, F(R32_FLOAT), F(R32_FLOAT), 4, false, "ndc", "device depth, reversed-Z (1 near .. 0 sky), copy of the game's depth", nullptr },
    { "in.albedo",   SRC_SH0 + RT_SHARED_GBUFFER0, AT_A, RT_CAP_SET_IN, 0, F(R8G8B8A8_TYPELESS), F(R8G8B8A8_UNORM_SRGB), 4, false, "gamma", "GBuffer0: rgb albedo (sRGB-encoded bytes), a occlusion", nullptr },
    { "in.specular", SRC_SH0 + RT_SHARED_GBUFFER1, AT_A, RT_CAP_SET_IN, 0, F(R8G8B8A8_TYPELESS), F(R8G8B8A8_UNORM_SRGB), 4, false, "gamma", "GBuffer1: rgb specular F0, a smoothness", nullptr },
    { "in.normals",  SRC_SH0 + RT_SHARED_GBUFFER2, AT_A, RT_CAP_SET_IN, 0, F(R10G10B10A2_TYPELESS), F(R10G10B10A2_UNORM), 4, false, "world", "GBuffer2: world normal * 0.5 + 0.5", nullptr },
    { "rr.A_gi_ao.linearDepth",    SRC_LIN, AT_A, RT_CAP_SET_RR, 0, F(R32_FLOAT), F(R32_FLOAT), 4, false, "view", "signed view z (negative in front), -1e7 sky (CSPrepare)", nullptr },
    { "rr.A_gi_ao.motionVectors",  SRC_MOT, AT_A, RT_CAP_SET_RR, 0, F(R16G16B16A16_FLOAT), F(R16G16B16A16_FLOAT), 8, false, "n/a", "rg = prevUV - curUV (camera motion from depth + matrices), b = prevZ - curZ, a 0", nullptr },
    { "rr.A_gi_ao.normals",        SRC_NRM, AT_A, RT_CAP_SET_RR, 0, F(R10G10B10A2_UNORM), F(R10G10B10A2_UNORM), 4, false, "world", "rg = octahedral world normal [0,1], b = perceptual roughness, a = 0", nullptr },
    { "rr.A_gi_ao.diffuseAlbedo",  SRC_DIF, AT_A, RT_CAP_SET_RR, 0, F(R8G8B8A8_UNORM), F(R8G8B8A8_UNORM), 4, false, "linear", "rgb = sqrt(linear albedo), a = occlusion", nullptr },
    { "rr.A_gi_ao.specularAlbedo", SRC_SPC, AT_A, RT_CAP_SET_RR, 0, F(R8G8B8A8_UNORM), F(R8G8B8A8_UNORM), 4, false, "linear", "rgb = sqrt(env BRDF approx), a 0", nullptr },
    { "rr.B_sun.linearDepth",      SRC_LIN, AT_A, RT_CAP_SET_RR, 0, F(R32_FLOAT), F(R32_FLOAT), 4, false, "view", "same texture as rr.A_gi_ao.linearDepth", "rr.A_gi_ao.linearDepth" },
    { "rr.B_sun.motionVectors",    SRC_MOT, AT_A, RT_CAP_SET_RR, 0, F(R16G16B16A16_FLOAT), F(R16G16B16A16_FLOAT), 8, false, "n/a", "same texture as rr.A_gi_ao.motionVectors", "rr.A_gi_ao.motionVectors" },
    { "rr.B_sun.normals",          SRC_NRM, AT_A, RT_CAP_SET_RR, 0, F(R10G10B10A2_UNORM), F(R10G10B10A2_UNORM), 4, false, "world", "same texture as rr.A_gi_ao.normals", "rr.A_gi_ao.normals" },
    { "rr.B_sun.diffuseAlbedo",    SRC_DIF, AT_A, RT_CAP_SET_RR, 0, F(R8G8B8A8_UNORM), F(R8G8B8A8_UNORM), 4, false, "linear", "same texture as rr.A_gi_ao.diffuseAlbedo", "rr.A_gi_ao.diffuseAlbedo" },
    { "rr.B_sun.specularAlbedo",   SRC_SPC, AT_A, RT_CAP_SET_RR, 0, F(R8G8B8A8_UNORM), F(R8G8B8A8_UNORM), 4, false, "linear", "same texture as rr.A_gi_ao.specularAlbedo", "rr.A_gi_ao.specularAlbedo" },
    { "rr.B_sun.dominantLightVisibility.input",  SRC_SUNN, AT_A, RT_CAP_SET_RR, 0, F(R16_FLOAT), F(R16_FLOAT), 2, false, "n/a", "sun shadow hit distance m, 65504 = lit", nullptr },
    { "rr.B_sun.dominantLightVisibility.output", SRC_SUND, AT_A, RT_CAP_SET_RR, 0, F(R8_UNORM), F(R8_UNORM), 1, false, "linear", "denoised sun visibility", nullptr },
    { "in.indoor_traced", SRC_SH0 + RT_SHARED_INDOOR, AT_A, RT_CAP_SET_IN, 0, F(R16G16B16A16_FLOAT), F(R16G16B16A16_FLOAT), 8, false, "linear", "the indoor mask this frame's GI trace read (the previous frame's copy; one frame old while moving)", nullptr },
    { "rt.sunApply", SRC_SH0 + RT_SHARED_SUN_APPLY, AT_A, RT_CAP_SET_RT, 0, F(R8G8B8A8_UNORM), F(R8G8B8A8_UNORM), 4, false, "linear", "what C# blits into the sun masks (Bindings.hlsli SunApply layout)", nullptr },
    { "rr.A_gi_ao.indirectDiffuse.input",   SRC_GIN, AT_B, RT_CAP_SET_RR, 0, F(R16G16B16A16_FLOAT), F(R16G16B16A16_FLOAT), 8, true, "linear", "noisy demodulated GI (irradiance/pi, per-sample clamp gi2.z), a = mean hit distance (65504 = all missed)", nullptr },
    { "rr.A_gi_ao.ambientOcclusion.input",  SRC_AON, AT_B, RT_CAP_SET_RR, 0, F(R8_UNORM), F(R8_UNORM), 1, true, "linear", "noisy AO, 1 = open", nullptr },
    { "rr.A_gi_ao.indirectDiffuse.output",  SRC_GID, AT_B, RT_CAP_SET_RR, 0, F(R16G16B16A16_FLOAT), F(R16G16B16A16_FLOAT), 8, false, "linear", "denoised GI (rgb), a = hit distance as RR leaves it", nullptr },
    { "rr.A_gi_ao.ambientOcclusion.output", SRC_AOD, AT_B, RT_CAP_SET_RR, 0, F(R8_UNORM), F(R8_UNORM), 1, false, "linear", "denoised AO", nullptr },
    { "rr.A_gi_ao.debugView.output", SRC_RRDBG, AT_B, RT_CAP_SET_RR, 0, F(R8G8B8A8_UNORM), F(R8G8B8A8_UNORM), 4, false, "gamma", "RR's own debug view (only frames where it was on)", nullptr },
    { "rt.gi.missSky",  SRC_GIPARTS, AT_B, RT_CAP_SET_RT, 0, F(R16G16B16A16_FLOAT), F(R16G16B16A16_FLOAT), 8, true, "linear", "mean over GI rays of the miss sky radiance, unclamped; a = raw AO (float)", nullptr },
    { "rt.gi.hitSky",   SRC_GIPARTS, AT_B, RT_CAP_SET_RT, 1, F(R16G16B16A16_FLOAT), F(R16G16B16A16_FLOAT), 8, true, "linear", "mean of albedo x sky-at-hit, unclamped; a = max per-ray luminance of L (unclamped)", nullptr },
    { "rt.gi.sunAtHit", SRC_GIPARTS, AT_B, RT_CAP_SET_RT, 2, F(R16G16B16A16_FLOAT), F(R16G16B16A16_FLOAT), 8, true, "linear", "mean of albedo x sun-at-hit (shadow ray incl.), unclamped; a = rays clamped by gi2.z", nullptr },
    { "rt.gi.lamps",    SRC_GIPARTS, AT_B, RT_CAP_SET_RT, 3, F(R16G16B16A16_FLOAT), F(R16G16B16A16_FLOAT), 8, true, "linear", "mean of albedo x lamp term (roulette 1/q boost incl.), unclamped; a = max per-ray lamp luminance", nullptr },
    { "in.indoor", SRC_SH0 + RT_SHARED_INDOOR, AT_C_BEFORE, RT_CAP_SET_IN, 0, F(R16G16B16A16_FLOAT), F(R16G16B16A16_FLOAT), 8, false, "linear", "AmbientLight _StencilShadow copy used by this frame's composite (a = indoor factor)", nullptr },
    { "in.color",  SRC_SH0 + RT_SHARED_COLOR,  AT_C_BEFORE, RT_CAP_SET_IN, 0, F(R16G16B16A16_FLOAT), F(R16G16B16A16_FLOAT), 8, false, "gamma", "camera target (RT3) handed to our composite (EFT: gamma-space values in a half texture)", nullptr },
    { "out.final", SRC_SH0 + RT_SHARED_COLOR,  AT_C_AFTER,  RT_CAP_SET_OUT, 0, F(R16G16B16A16_FLOAT), F(R16G16B16A16_FLOAT), 8, false, "gamma", "colour after our composite (to the game's post / FSR 4)", nullptr },
    // 1.5: appended, so the copiedMask bits of the items above keep their values
    { "in.stencil", SRC_STENCIL, AT_C_BEFORE, RT_CAP_SET_IN, 0, F(R8_UNORM), F(R8_UNORM), 1, false, "linear", "the game's character / first-person stencil as C# drew it at BeforeLighting (RT_SHARED_STENCIL, t26): 0 none, 0.5 character (stencil type 1), 1 first-person hands / weapon (type 2); recorded only on frames with stencil_written", nullptr },
};
#undef F
constexpr int kItemCount = (int)(sizeof(kItems) / sizeof(kItems[0]));
static_assert(kItemCount <= 64, "item mask is 64 bits");
const char* FmtName(DXGI_FORMAT f)
{
    switch (f) {
    case DXGI_FORMAT_R32_FLOAT: return "DXGI_FORMAT_R32_FLOAT";
    case DXGI_FORMAT_R8G8B8A8_TYPELESS: return "DXGI_FORMAT_R8G8B8A8_TYPELESS";
    case DXGI_FORMAT_R8G8B8A8_UNORM_SRGB: return "DXGI_FORMAT_R8G8B8A8_UNORM_SRGB";
    case DXGI_FORMAT_R8G8B8A8_UNORM: return "DXGI_FORMAT_R8G8B8A8_UNORM";
    case DXGI_FORMAT_R10G10B10A2_TYPELESS: return "DXGI_FORMAT_R10G10B10A2_TYPELESS";
    case DXGI_FORMAT_R10G10B10A2_UNORM: return "DXGI_FORMAT_R10G10B10A2_UNORM";
    case DXGI_FORMAT_R16G16B16A16_FLOAT: return "DXGI_FORMAT_R16G16B16A16_FLOAT";
    case DXGI_FORMAT_R16_FLOAT: return "DXGI_FORMAT_R16_FLOAT";
    case DXGI_FORMAT_R8_UNORM: return "DXGI_FORMAT_R8_UNORM";
    default: return "DXGI_FORMAT_UNKNOWN";
    }
}
DXGI_FORMAT FmtByName(const std::string& n)
{
    static const DXGI_FORMAT all[] = { DXGI_FORMAT_R32_FLOAT, DXGI_FORMAT_R8G8B8A8_TYPELESS, DXGI_FORMAT_R8G8B8A8_UNORM_SRGB, DXGI_FORMAT_R8G8B8A8_UNORM,
        DXGI_FORMAT_R10G10B10A2_TYPELESS, DXGI_FORMAT_R10G10B10A2_UNORM, DXGI_FORMAT_R16G16B16A16_FLOAT, DXGI_FORMAT_R16_FLOAT, DXGI_FORMAT_R8_UNORM };
    for (DXGI_FORMAT f : all) if (n == FmtName(f)) return f;
    return DXGI_FORMAT_UNKNOWN;
}

struct Item {                     // one copy per frame (aliases share the copy of their target)
    int spec; uint32_t resW, resH; uint32_t cx, cy, cw, ch; uint32_t rowPitch; uint64_t offset, bytes; int aliasOf;
};

// per-frame record (host memory, + fNNN/frame.bin)
constexpr uint32_t kBinMagic = 0x46435254u;   // "TRCF"
constexpr uint32_t kBinVersion = 1;
struct FrameRec {
    uint32_t magic, version, sizeofParams, sizeofRr;
    uint32_t index, slot, lists, giKernel;          // lists: bit 0 A, 1 B, 2 C recorded+submitted; giKernel 0 none 1 few 2 many (lamp variant)
    uint64_t copiedMask;                            // bit per kItems entry actually copied this frame
    uint32_t unityFrame, haveInfo; float timeS, dtS; // RtDebugCaptureFrameInfo or native fallback
    double   qpcMs, cpuMs;                          // FRAME_BEGIN clock; render-thread hook time of this frame
    RtFrameParams params;                           // as the lists used it (pointer members: meaningless in a file)
    RrRecord rr[2];                                 // 0 A_gi_ao, 1 B_sun
};

// ================================================================================================================
// state
enum class Wake { NONE, FINISH, ABORT };
struct Cap {
    // arm-time (main thread, then read-only)
    std::wstring dir; std::string dirU8, meta; uint32_t frames = 0, requested = 0, flags = 0, sets = 0;
    uint32_t w = 0, h = 0, traceW = 0; bool rrDebug = false;
    uint32_t cropX = 0, cropY = 0, cropW = 0, cropH = 0; bool cropped = false;
    std::vector<Item> items; uint64_t perFrame = 0;
    uint64_t filePerFrame = 0;   // bytes the writer puts on disk per complete frame (tight rows; rrDebug excluded: only when RR's view is on)
    // worker-owned GPU objects (render thread uses them only between ARMED and finish/abort)
    std::vector<ComPtr<ID3D12Resource>> rb;
    ComPtr<ID3D12Resource> giParts;
    ComPtr<ID3D12QueryHeap> qh; ComPtr<ID3D12Resource> qrb;
    // render thread
    std::vector<FrameRec> recs;
    uint32_t next = 0; bool finished = false;
    int slotIdx[RT_RING] = {-1, -1, -1, -1};
    ID3D12Resource* rGiParts = nullptr;           // render-thread copy, null outside RECORDING
    uint64_t rGiGen = 0;                          // g_giGen of rGiParts (render-thread copy)
    double lastQpc = 0, startQpc = 0;
    double cpuMax = 0, cpuSum = 0;
    // game textures (RtDebugCaptureGameTexture 0..3; 0 = the game's motion vectors, 1..3 = Prism's input /
    // output / adaptation): D3D11 staging copies, mapped into host memory at the finish
    struct GameTex {
        ComPtr<ID3D11Texture2D> tex; D3D11_TEXTURE2D_DESC desc = {}; uint32_t bpp = 0;
        uint32_t frames = 0;                            // frames recorded (0 = every frame; the first n otherwise), set at arm
        std::vector<ComPtr<ID3D11Texture2D>> stage;     // render thread
        std::vector<std::vector<uint8_t>> host;         // per frame, filled at the finish (empty = not copied)
        uint64_t Bytes() const { return (uint64_t)desc.Width * desc.Height * bpp; }
    } gt[5];
    std::vector<uint8_t> gtCopied, gtWritten;           // per frame: bit k = game texture k copied / written
    uint64_t fileFixed = 0;                             // file bytes of the post textures (first n frames only)
    uint64_t fileExact = 0; bool exactKnown = false;    // exact file bytes, known at the finish
    // hand-over
    uint64_t fence = 0; Wake wake = Wake::NONE; const char* abortWhy = "";
};
std::mutex g_gameMu; void* g_gameTex[5] = { nullptr, nullptr, nullptr, nullptr, nullptr };   // RtDebugCaptureGameTexture (main thread)
constexpr int kGameTex = 5;
struct GameTexSpec { const char* name; const char* space; const char* meaning; };
const GameTexSpec kGameTexSpec[kGameTex] = {
    { "in.motion", "n/a", "the game's own motion vectors (Unity camera MV texture given by RtDebugCaptureGameTexture 0) as written for this frame, copied at the next FRAME_BEGIN; never cropped; not used by the ray tracing" },
    { "post.prism_in", "gamma", "the display-size HDR target PrismEffects read this frame (after FSR 4 / the upscaler, the lens redraw, PPv2 and UltimateBloom; gamma-space values like in.color), copied by the host's Prism hook into its texture (RtDebugCaptureGameTexture 1) and from there at the next FRAME_BEGIN; output size, never cropped" },
    { "post.prism_out", "display", "PrismEffects' LDR output this frame (exposure, vignette, Filmic tonemap; display code values before BloomAndFlares, CC_Vintage, sharpen and the screen effects), host copy (RtDebugCaptureGameTexture 2), copied at the next FRAME_BEGIN; output size, never cropped" },
    { "post.prism_adapt", "gamma", "Prism's adaptation texture after this frame's update (RtDebugCaptureGameTexture 3): the adapted arithmetic mean of gamma luma that exposure = clamp(middle grey / adapted, lower, upper) divides by; host copy, copied at the next FRAME_BEGIN" },
    { "post.scope_mask", "linear", "the game's _ScopeMask global texture as it stood after this frame (RtDebugCaptureGameTexture 4, the game's own texture, copied at the next FRAME_BEGIN): where the optic picture is on screen; never cropped" },
};
// interpretation (view) format of a game texture's resource format (typeless -> the form Unity samples)
DXGI_FORMAT GameViewFmt(DXGI_FORMAT f)
{
    switch (f) {
    case DXGI_FORMAT_R16G16B16A16_TYPELESS: return DXGI_FORMAT_R16G16B16A16_FLOAT;
    case DXGI_FORMAT_R8G8B8A8_TYPELESS: return DXGI_FORMAT_R8G8B8A8_UNORM;
    case DXGI_FORMAT_B8G8R8A8_TYPELESS: return DXGI_FORMAT_B8G8R8A8_UNORM;
    case DXGI_FORMAT_R10G10B10A2_TYPELESS: return DXGI_FORMAT_R10G10B10A2_UNORM;
    case DXGI_FORMAT_R16G16_TYPELESS: return DXGI_FORMAT_R16G16_FLOAT;
    case DXGI_FORMAT_R32_TYPELESS: return DXGI_FORMAT_R32_FLOAT;
    default: return f;
    }
}
uint32_t BppOfD11(DXGI_FORMAT f)
{
    switch (f) {
    case DXGI_FORMAT_R16G16_FLOAT: case DXGI_FORMAT_R16G16_UNORM: case DXGI_FORMAT_R16G16_SNORM: case DXGI_FORMAT_R32_FLOAT: case DXGI_FORMAT_R8G8B8A8_UNORM: return 4;
    // Unity render textures (typeless families), the LDR / R11G11B10 targets of the post chain
    case DXGI_FORMAT_R16G16_TYPELESS: case DXGI_FORMAT_R32_TYPELESS: case DXGI_FORMAT_R8G8B8A8_TYPELESS: case DXGI_FORMAT_R8G8B8A8_UNORM_SRGB:
    case DXGI_FORMAT_B8G8R8A8_TYPELESS: case DXGI_FORMAT_B8G8R8A8_UNORM: case DXGI_FORMAT_B8G8R8A8_UNORM_SRGB:
    case DXGI_FORMAT_R10G10B10A2_TYPELESS: case DXGI_FORMAT_R10G10B10A2_UNORM: case DXGI_FORMAT_R11G11B10_FLOAT: return 4;
    case DXGI_FORMAT_R16G16B16A16_TYPELESS: return 8;
    case DXGI_FORMAT_R8_UNORM: case DXGI_FORMAT_R8_TYPELESS: return 1;
    case DXGI_FORMAT_R16_FLOAT: case DXGI_FORMAT_R16_TYPELESS: case DXGI_FORMAT_R8G8_UNORM: case DXGI_FORMAT_R8G8_TYPELESS: return 2;
    case DXGI_FORMAT_R16G16B16A16_FLOAT: case DXGI_FORMAT_R32G32_FLOAT: return 8;
    case DXGI_FORMAT_R32G32B32A32_FLOAT: return 16;
    default: return 0;
    }
}
const char* FmtNameAny(DXGI_FORMAT f)
{
    switch (f) {
    case DXGI_FORMAT_R16G16_FLOAT: return "DXGI_FORMAT_R16G16_FLOAT"; case DXGI_FORMAT_R16G16_UNORM: return "DXGI_FORMAT_R16G16_UNORM";
    case DXGI_FORMAT_R16G16_SNORM: return "DXGI_FORMAT_R16G16_SNORM"; case DXGI_FORMAT_R32G32_FLOAT: return "DXGI_FORMAT_R32G32_FLOAT";
    case DXGI_FORMAT_R32G32B32A32_FLOAT: return "DXGI_FORMAT_R32G32B32A32_FLOAT";
    case DXGI_FORMAT_R16G16_TYPELESS: return "DXGI_FORMAT_R16G16_TYPELESS"; case DXGI_FORMAT_R32_TYPELESS: return "DXGI_FORMAT_R32_TYPELESS";
    case DXGI_FORMAT_B8G8R8A8_TYPELESS: return "DXGI_FORMAT_B8G8R8A8_TYPELESS"; case DXGI_FORMAT_B8G8R8A8_UNORM: return "DXGI_FORMAT_B8G8R8A8_UNORM";
    case DXGI_FORMAT_B8G8R8A8_UNORM_SRGB: return "DXGI_FORMAT_B8G8R8A8_UNORM_SRGB"; case DXGI_FORMAT_R11G11B10_FLOAT: return "DXGI_FORMAT_R11G11B10_FLOAT";
    case DXGI_FORMAT_R16G16B16A16_TYPELESS: return "DXGI_FORMAT_R16G16B16A16_TYPELESS"; case DXGI_FORMAT_R8_TYPELESS: return "DXGI_FORMAT_R8_TYPELESS";
    case DXGI_FORMAT_R16_TYPELESS: return "DXGI_FORMAT_R16_TYPELESS"; case DXGI_FORMAT_R8G8_UNORM: return "DXGI_FORMAT_R8G8_UNORM";
    case DXGI_FORMAT_R8G8_TYPELESS: return "DXGI_FORMAT_R8G8_TYPELESS";
    default: return nullptr;
    }
}
std::mutex       g_mu;            // g_cap fields touched by main + worker; render thread writes recs only
Cap              g_cap;
std::atomic<int> g_state{RT_CAPTURE_IDLE};
std::atomic<int> g_error{0};
std::atomic<bool> g_cancel{false}, g_shutdown{false};
std::atomic<uint64_t> g_bytesWritten{0};
std::atomic<uint32_t> g_recorded{0}, g_complete{0};
std::atomic<float> g_gpuMean{-1.0f}, g_cpuMax{0}, g_cpuMean{0};
std::thread      g_worker;
HANDLE           g_wakeEv = nullptr;
std::mutex       g_textMu;
std::string      g_lastDir, g_lastErr, g_lastReplay;
struct SlotInfo { uint32_t unityFrame; float timeS, dtS; uint32_t seq; };
std::mutex g_infoMu; SlotInfo g_info[RT_RING] = {};

void SetErr(int code, const char* fmt, ...)
{
    char b[600];
    va_list ap; va_start(ap, fmt); vsnprintf(b, sizeof(b), fmt, ap); va_end(ap);
    if (code) g_error.store(code);
    { std::lock_guard<std::mutex> lk(g_textMu); g_lastErr = b; }
    Log("capture: %s", b);
}

uint64_t AlignUp(uint64_t v, uint64_t a) { return (v + a - 1) / a * a; }

// Build the item table + per-frame size for the geometry and crop.
void BuildItems(Cap& c)
{
    c.items.clear(); c.perFrame = 0;
    for (int i = 0; i < kItemCount; ++i) {
        const ItemSpec& s = kItems[i];
        if (!(c.sets & s.set)) continue;
        if (s.src == SRC_RRDBG && !c.rrDebug) continue;
        if (s.src == SRC_GIPARTS && (c.flags & RT_CAP_NO_GI_PARTS)) continue;
        Item it = {};
        it.spec = i; it.aliasOf = -1;
        it.resW = s.traceW ? c.traceW : c.w; it.resH = c.h;
        if (c.cropped) {
            const bool half = s.traceW && c.traceW != c.w;
            it.cx = half ? c.cropX / 2 : c.cropX; it.cw = half ? (c.cropW + 1) / 2 : c.cropW;
            it.cy = c.cropY; it.ch = c.cropH;
            if (it.cx + it.cw > it.resW) it.cw = it.resW - it.cx;
        } else { it.cx = 0; it.cy = 0; it.cw = it.resW; it.ch = it.resH; }
        if (s.aliasOf) {
            for (size_t k = 0; k < c.items.size(); ++k) if (!strcmp(kItems[c.items[k].spec].name, s.aliasOf)) it.aliasOf = (int)k;
            if (it.aliasOf >= 0) { c.items.push_back(it); continue; }
        }
        it.rowPitch = (uint32_t)AlignUp((uint64_t)it.cw * s.bpp, D3D12_TEXTURE_DATA_PITCH_ALIGNMENT);
        it.offset = AlignUp(c.perFrame, D3D12_TEXTURE_DATA_PLACEMENT_ALIGNMENT);
        it.bytes = (uint64_t)it.rowPitch * it.ch;
        c.perFrame = it.offset + it.bytes;
        c.items.push_back(it);
    }
    c.perFrame = AlignUp(c.perFrame, 65536);
}

// ================================================================================================================
// worker
bool WaitFence(uint64_t v, DWORD ms)
{
    ID3D12Fence* f = G().fence12.Get();
    if (!f || !v) return true;
    if (f->GetCompletedValue() >= v) return true;
    HANDLE e = CreateEventW(nullptr, FALSE, FALSE, nullptr);
    if (!e) return false;
    bool ok = SUCCEEDED(f->SetEventOnCompletion(v, e)) && WaitForSingleObject(e, ms) == WAIT_OBJECT_0;
    CloseHandle(e);
    return ok || f->GetCompletedValue() >= v;
}

// The GI parts array lives for the session (per size) instead of per capture. Per-capture arrays hung the GPU on
// capture #6 of a raid at the first GI capture dispatch, the u11 write landing at a GPU address of 5 freed and 0 live allocations
// (the per-capture arrays of captures 1-5); a 1280x720 test hung the same way on its second capture. Keeping one array
// means u11 never points at freed memory, whatever re-use of object addresses or memory the allocator does. Cost: traceW x H x
// 32 bytes of VRAM (35 MB at 1147x960) from the first capture on; released at CapShutdown or replaced on a size change.
ComPtr<ID3D12Resource> g_giKeep; uint32_t g_giKeepW = 0, g_giKeepH = 0;   // under g_mu
uint64_t    g_giGen = 0;         // +1 per GI parts array made (outside Cap: the arm resets g_cap); u11 compares it
const void* g_lastGiObj = nullptr;   // the previous capture's array (address only, never used): reuse log
void FreeGpu(Cap& c)
{
    c.rb.clear(); c.giParts.Reset(); c.qh.Reset(); c.qrb.Reset();
}
// a capture whose last fence was not seen complete keeps an extra reference to its GPU objects here (under g_mu),
// so the writer's "free as we go" and FreeGpu never free them under the GPU; released once the fence has passed (next arm's
// worker, CapShutdown after the GPU went idle; GetCompletedValue is UINT64_MAX after a device removal).
struct Parked { std::vector<ComPtr<ID3D12Resource>> rb; ComPtr<ID3D12Resource> gi, qrb; ComPtr<ID3D12QueryHeap> qh; uint64_t fence = 0; };
std::vector<Parked> g_parked;
void Park(const Cap& c, uint64_t fence)   // under g_mu
{
    Parked k; k.rb = c.rb; k.gi = c.giParts; k.qh = c.qh; k.qrb = c.qrb; k.fence = fence;
    g_parked.push_back(std::move(k));
    Log("capture: GPU objects kept until fence %llu passes (the GPU may still use them)", (unsigned long long)fence);
}
void ReleaseParked()   // under g_mu
{
    ID3D12Fence* f = G().fence12.Get();
    const uint64_t done = f ? f->GetCompletedValue() : UINT64_MAX;   // UINT64_MAX after a device removal: nothing runs any more
    for (size_t i = 0; i < g_parked.size();)
        if (done >= g_parked[i].fence) g_parked.erase(g_parked.begin() + (ptrdiff_t)i); else ++i;
}

void MatRowMajor(const RtMatrix4& m, float out[16]) { for (int r = 0; r < 4; ++r) for (int col = 0; col < 4; ++col) out[r * 4 + col] = m.m[col * 4 + r]; }
// column-major 4x4 helpers (Unity memory)
void MatMul(const float* a, const float* b, float* o) { for (int c = 0; c < 4; ++c) for (int r = 0; r < 4; ++r) { float s = 0; for (int k = 0; k < 4; ++k) s += a[k * 4 + r] * b[c * 4 + k]; o[c * 4 + r] = s; } }
bool MatInv(const float* m, float* inv)
{
    double a[4][8];
    for (int r = 0; r < 4; ++r) for (int c = 0; c < 4; ++c) { a[r][c] = m[c * 4 + r]; a[r][c + 4] = r == c ? 1.0 : 0.0; }
    for (int i = 0; i < 4; ++i) {
        int p = i; for (int r = i + 1; r < 4; ++r) if (std::fabs(a[r][i]) > std::fabs(a[p][i])) p = r;
        if (std::fabs(a[p][i]) < 1e-20) return false;
        if (p != i) for (int c = 0; c < 8; ++c) std::swap(a[i][c], a[p][c]);
        const double d = a[i][i]; for (int c = 0; c < 8; ++c) a[i][c] /= d;
        for (int r = 0; r < 4; ++r) if (r != i) { const double f = a[r][i]; for (int c = 0; c < 8; ++c) a[r][c] -= f * a[i][c]; }
    }
    for (int r = 0; r < 4; ++r) for (int c = 0; c < 4; ++c) inv[c * 4 + r] = (float)a[r][c + 4];
    return true;
}

void JsonConstants(JOut& j, const RtFrameConstants& g)
{
    float t[16];
    j.Open("constants", '{');
    const struct { const char* n; const RtMatrix4* m; } mats[] = { {"worldToView", &g.worldToView}, {"viewToWorld", &g.viewToWorld},
        {"viewToClip", &g.viewToClip}, {"clipToViewJittered", &g.clipToViewJittered}, {"worldToClip", &g.worldToClip},
        {"prevWorldToClip", &g.prevWorldToClip}, {"prevWorldToView", &g.prevWorldToView} };
    for (auto& e : mats) { MatRowMajor(*e.m, t); j.Arr(e.n, t, 16); }
    j.Arr("cameraPos", &g.cameraPos.x, 4); j.Arr("cameraDelta", &g.cameraDelta.x, 4); j.Arr("sunDir", &g.sunDir.x, 4);
    j.Arr("sunColor", &g.sunColor.x, 4);
    j.Open("sh", '['); for (int i = 0; i < 7; ++i) { j.s += i ? "," : ""; char b[160]; snprintf(b, sizeof(b), "[%.9g,%.9g,%.9g,%.9g]", g.sh[i].x, g.sh[i].y, g.sh[i].z, g.sh[i].w); j.s += b; } j.Close(']');
    j.ArrU("size", &g.size.x, 4); j.ArrU("mode", &g.mode.x, 4); j.ArrU("knobs", &g.knobs.x, 4);
    j.Arr("jitter", &g.jitter.x, 4); j.Arr("trace", &g.trace.x, 4); j.Arr("gi", &g.gi.x, 4); j.Arr("gi2", &g.gi2.x, 4); j.Arr("sun", &g.sun.x, 4);
    j.ArrU("lights", &g.lights.x, 4); j.Arr("lamp", &g.lamp.x, 4); j.ArrU("masks", &g.masks.x, 4); j.ArrU("ray", &g.ray.x, 4);
    j.Arr("foliage", &g.foliage.x, 4); j.Arr("dyn", &g.dyn.x, 4); j.ArrU("reserved0", &g.reserved0.x, 4); j.Arr("reserved1", &g.reserved1.x, 4);
    j.Close('}');
}

void JsonRr(JOut& j, const char* ctx, const RrRecord& r, bool sun)
{
    j.Open(ctx, '{');
    j.B("dispatched", r.valid != 0);
    j.Open("create", '{'); j.U("version", r.version); j.ArrU("maxRenderSize", &r.maxW, 2); j.U("signalFlags", r.signals);
    j.U("checkerboardSignalFlags", r.cbSignals); j.U("flags", r.createFlags); j.Close('}');
    j.Open("keyValue", '{'); for (int k = 1; k <= 7; ++k) { char n[4]; snprintf(n, sizeof(n), "%d", k); j.Num(n, r.kv[k]); } j.Close('}');
    j.Open("motionVectorScale", '{'); j.Num("x", r.motionVectorScale[0]); j.Num("y", r.motionVectorScale[1]); j.Num("z", r.motionVectorScale[2]); j.Close('}');
    j.Open("jitterOffsets", '{'); j.Num("x", r.jitter[0]); j.Num("y", r.jitter[1]); j.Close('}');
    j.Open("cameraPositionDelta", '{'); j.Num("x", r.cameraDelta[0]); j.Num("y", r.cameraDelta[1]); j.Num("z", r.cameraDelta[2]); j.Close('}');
    j.Arr("view", r.view, 16); j.Arr("projection", r.projection, 16);
    j.Open("linearDepthBounds", '{'); j.Num("min", r.depthMin); j.Num("max", r.depthMax); j.Close('}');
    j.Open("renderSize", '{'); j.U("width", r.renderWidth); j.U("height", r.renderHeight); j.Close('}');
    j.U("frameIndex", r.frameIndex); j.U("flags", r.flags);
    if (!sun) {
        j.Open("ambientOcclusion", '{'); j.U("checkerboardOrigin", r.cbOriginAo); j.Close('}');
        j.Open("indirectDiffuse", '{'); j.U("checkerboardOrigin", r.cbOriginGi); j.Close('}');
    } else {
        j.Open("dominantLight", '{');
        j.Open("direction", '{'); j.Num("x", r.direction[0]); j.Num("y", r.direction[1]); j.Num("z", r.direction[2]); j.Close('}');
        j.Open("emission", '{'); j.Num("x", r.emission[0]); j.Num("y", r.emission[1]); j.Num("z", r.emission[2]); j.Close('}');
        j.Num("angularRadius", r.angularRadius);
        j.Open("signal", '{'); j.U("checkerboardOrigin", r.cbOriginSun); j.Close('}');
        j.Close('}');
    }
    j.Open("debugView", '{'); j.B("on", r.debugOn != 0); j.U("mode", r.debugMode); j.U("viewportIndex", r.debugViewport);
    j.ArrU("outputSize", &r.debugW, 2); j.Close('}');
    j.Close('}');
}

void JsonCamera(JOut& j, const RtFrameConstants& g)
{
    float t[16], tmp[16], inv[16], pr[16];
    j.Open("camera", '{');
    j.Arr("pos", &g.cameraPos.x, 3);
    MatRowMajor(g.worldToView, t); j.Arr("view", t, 16);
    float proj[16];
    const bool okJ = MatInv(g.clipToViewJittered.m, proj);   // jittered GPU projection = inverse(clipToViewJittered)
    if (okJ) { RtMatrix4 m; memcpy(m.m, proj, 64); MatRowMajor(m, t); j.Arr("proj", t, 16); } else j.Raw("proj", "null");
    MatRowMajor(g.viewToClip, t); j.Arr("proj_unjittered", t, 16);
    MatRowMajor(g.prevWorldToView, t); j.Arr("prev_view", t, 16);
    if (MatInv(g.prevWorldToView.m, inv)) { MatMul(g.prevWorldToClip.m, inv, pr); RtMatrix4 m; memcpy(m.m, pr, 64); MatRowMajor(m, t); j.Arr("prev_proj_unjittered", t, 16); }
    else j.Raw("prev_proj_unjittered", "null");
    (void)tmp;
    j.Arr("jitter_px", &g.jitter.z, 2);
    j.Arr("jitter_ndc", &g.jitter.x, 2);
    // reversed-Z GPU projection: z_ndc = (A z + B) / -z with A = P[2][2], B = P[2][3]  ->  near = B / (1 + A), far = B / A
    const float A = g.viewToClip.m[2 * 4 + 2], B = g.viewToClip.m[3 * 4 + 2], P11 = g.viewToClip.m[1 * 4 + 1];
    j.Num("near", std::fabs(1.0f + A) > 1e-12f ? B / (1.0f + A) : NAN);
    j.Num("far", std::fabs(A) > 1e-12f ? B / A : INFINITY);
    j.Num("fov_y_deg", std::fabs(P11) > 1e-12f ? 2.0 * std::atan(1.0 / std::fabs(P11)) * 57.29577951308232 : NAN);
    j.Close('}');
}

std::string NowUtc()
{
    SYSTEMTIME st; GetSystemTime(&st);
    char b[40]; snprintf(b, sizeof(b), "%04u-%02u-%02uT%02u:%02u:%02uZ", st.wYear, st.wMonth, st.wDay, st.wHour, st.wMinute, st.wSecond);
    return b;
}

bool WriteCapture(Cap& c, std::string& err)
{
    std::vector<uint8_t> tmp;
    const uint32_t n = (uint32_t)c.recs.size();
    // GPU times of the copies
    std::vector<double> gpuMs(n, -1.0);
    if (c.qrb) {
        void* m = nullptr; D3D12_RANGE rr = { 0, (SIZE_T)n * 8 * 8 };
        if (SUCCEEDED(c.qrb->Map(0, &rr, &m)) && m) {
            const uint64_t* q = (const uint64_t*)m; const double f = (double)G().timestampFreq;
            for (uint32_t i = 0; i < n; ++i) {
                double s = 0; bool any = false;
                for (int k = 0; k < 4; ++k) { const uint64_t a = q[i * 8 + k * 2], b = q[i * 8 + k * 2 + 1]; if (b > a && f > 0 && (c.recs[i].lists & (k < 2 ? (1u << k) : 4u))) { s += (double)(b - a) * 1000.0 / f; any = true; } }
                gpuMs[i] = any ? s : -1.0;
            }
            D3D12_RANGE none = { 0, 0 }; c.qrb->Unmap(0, &none);
        }
        double sum = 0; int cnt = 0; for (double v : gpuMs) if (v >= 0) { sum += v; ++cnt; }
        g_gpuMean.store(cnt ? (float)(sum / cnt) : -1.0f);
    }
    for (uint32_t i = 0; i < n && !g_cancel.load(); ++i) {
        FrameRec& fr = c.recs[i];
        wchar_t sub[16]; swprintf(sub, 16, L"\\f%03u", i);
        const std::wstring fdir = c.dir + sub;
        if (!MkDirs(fdir)) { err = "cannot create " + U8(fdir.c_str()); return false; }
        WriteFileAll(fdir + L"\\frame.bin", &fr, sizeof(fr));
        void* m = nullptr; D3D12_RANGE rr = { 0, (SIZE_T)c.perFrame };
        if (i < c.rb.size() && c.rb[i] && fr.copiedMask && SUCCEEDED(c.rb[i]->Map(0, &rr, &m)) && m) {
            for (size_t k = 0; k < c.items.size(); ++k) {
                const Item& it = c.items[k];
                if (it.aliasOf >= 0 || !(fr.copiedMask & (1ull << it.spec))) continue;
                const ItemSpec& s = kItems[it.spec];
                const size_t row = (size_t)it.cw * s.bpp;
                tmp.resize(row * it.ch);
                for (uint32_t y = 0; y < it.ch; ++y) memcpy(tmp.data() + y * row, (const uint8_t*)m + it.offset + (uint64_t)y * it.rowPitch, row);
                if (!WriteFileAll(fdir + L"\\" + Wide(s.name) + L".raw", tmp.data(), tmp.size())) { err = "write failed in " + U8(fdir.c_str()) + " (disk full?)"; D3D12_RANGE none = {0, 0}; c.rb[i]->Unmap(0, &none); return false; }
                g_bytesWritten += tmp.size();
            }
            D3D12_RANGE none = { 0, 0 }; c.rb[i]->Unmap(0, &none);
        }
        c.rb[i].Reset();   // free as we go
        for (int k = 0; k < kGameTex; ++k) {          // game textures (1..3 = post.*)
            Cap::GameTex& g = c.gt[k];
            if (i >= g.host.size() || g.host[i].empty()) continue;
            if (!WriteFileAll(fdir + L"\\" + Wide(kGameTexSpec[k].name) + L".raw", g.host[i].data(), g.host[i].size())) { err = std::string("write failed (") + kGameTexSpec[k].name + ")"; return false; }
            g_bytesWritten += g.host[i].size();
            std::vector<uint8_t>().swap(g.host[i]);
            c.gtWritten[i] |= (uint8_t)(1u << k);
            if (k == 0) fr.copiedMask |= 1ull << 62;  // bit 62 = in.motion written
        }
    }
    if (g_cancel.load()) { err = "cancelled while writing"; return false; }
    // capture.json
    JOut j; j.Open(nullptr, '{');
    j.Str("format", "toastrt-capture/1");
    j.Str("created_utc", NowUtc());
    // caller's members (meta), minus the ones native owns
    if (!c.meta.empty()) {
        JVal mv; std::string e2;
        if (JParse(c.meta.c_str(), mv, e2) && mv.t == JVal::OBJ) {
            static const char* own[] = { "format", "created_utc", "render_size", "crop", "frames", "notes", "native" };
            for (auto& kv : mv.o) {
                bool skip = false; for (const char* o : own) if (kv.first == o) skip = true;
                if (skip) continue;
                std::string raw; JWrite(raw, kv.second); j.Raw(kv.first.c_str(), raw);
            }
        }
    }
    { const uint32_t rs[2] = { c.w, c.h }; j.ArrU("render_size", rs, 2); }
    if (c.cropped) { const uint32_t cr[4] = { c.cropX, c.cropY, c.cropW, c.cropH }; j.ArrU("crop", cr, 4); } else j.Raw("crop", "null");
    j.Open("native", '{'); j.U("rt_api_version", RT_ABI_VERSION); j.U("frames_requested", c.requested); j.U("frames_chosen", c.frames);
    j.U("flags", c.flags); j.U("trace_width", c.traceW); j.Num("mb_per_frame", c.perFrame / 1048576.0);
    j.Num("cpu_ms_capture_max", g_cpuMax.load()); j.Num("gpu_ms_capture_mean", g_gpuMean.load()); j.U("frame_bin_version", kBinVersion);
    j.U("frame_bin_bytes", sizeof(FrameRec));
    j.Open("game_textures", '{');                     // frames each game texture was recorded for (0 = not registered / failed)
    for (int k = 0; k < kGameTex; ++k) {
        uint64_t nk = 0; for (uint8_t m : c.gtWritten) if (m & (1u << k)) ++nk;
        j.U(kGameTexSpec[k].name, nk);
    }
    j.Close('}');
    j.Close('}');
    j.Open("frames", '[');
    for (uint32_t i = 0; i < n; ++i) {
        const FrameRec& fr = c.recs[i];
        const RtFrameConstants& g = fr.params.gpu;
        j.Open(nullptr, '{');
        j.U("index", i); j.U("unity_frame", fr.unityFrame); j.Num("time_s", fr.timeS); j.Num("dt_s", fr.dtS);
        j.Str("time_source", fr.haveInfo ? "RtDebugCaptureFrameInfo" : "native FRAME_BEGIN clock; unity_frame = gpu.size.w");
        j.Num("cpu_ms_capture_overhead", fr.cpuMs); j.Num("gpu_ms_capture_copies", gpuMs[i]);
        j.B("complete", (fr.lists & 7u) == 7u); j.U("lists", fr.lists); j.U("ring_slot", fr.slot);
        j.U("rt_ff_flags", fr.params.flags); j.U("gi_kernel_lamps", fr.giKernel);
        JsonCamera(j, g);
        JsonConstants(j, g);
        j.Open("ffx", '{'); JsonRr(j, "A_gi_ao", fr.rr[0], false); JsonRr(j, "B_sun", fr.rr[1], true); j.Close('}');
        j.Open("textures", '{');
        for (const Item& it : c.items) {
            const ItemSpec& s = kItems[it.spec];
            const Item& tgt = it.aliasOf >= 0 ? c.items[it.aliasOf] : it;
            if (!(fr.copiedMask & (1ull << tgt.spec))) continue;
            j.Open(s.name, '{');
            char file[160]; snprintf(file, sizeof(file), "f%03u/%s.raw", i, kItems[tgt.spec].name); j.Str("file", file);
            j.U("width", it.cw); j.U("height", it.ch); j.Str("format", FmtName(s.viewFmt)); j.Str("resource_format", FmtName(s.resFmt));
            j.U("bytes_per_pixel", s.bpp); j.Str("space", s.space); j.Str("meaning", s.meaning);
            if (it.aliasOf >= 0) j.Str("alias_of", kItems[tgt.spec].name);
            if (s.traceW && c.traceW != c.w) j.B("checkerboard_packed", true);
            j.Close('}');
        }
        for (int k = 0; k < kGameTex; ++k) {          // game textures (in.motion, post.*)
            if (i >= c.gtWritten.size() || !(c.gtWritten[i] & (1u << k))) continue;
            const Cap::GameTex& g = c.gt[k];
            const char* rn = FmtNameAny(g.desc.Format); if (!rn) rn = FmtName(g.desc.Format);
            const DXGI_FORMAT vf = GameViewFmt(g.desc.Format);
            const char* vn = k == 0 ? rn : FmtNameAny(vf) ? FmtNameAny(vf) : FmtName(vf);   // in.motion: as before (both = the resource format)
            j.Open(kGameTexSpec[k].name, '{');
            char file[96]; snprintf(file, sizeof(file), "f%03u/%s.raw", i, kGameTexSpec[k].name); j.Str("file", file);
            j.U("width", g.desc.Width); j.U("height", g.desc.Height); j.Str("format", vn); j.Str("resource_format", rn);
            j.U("bytes_per_pixel", g.bpp); j.Str("space", kGameTexSpec[k].space);
            j.Str("meaning", kGameTexSpec[k].meaning);
            j.Close('}');
        }
        j.Close('}');
        j.B("stencil_written", (fr.params.flags & RT_FF_STENCIL) != 0u);   // C# drew RT_SHARED_STENCIL this frame
        j.Close('}');
    }
    j.Close(']');
    j.Open("notes", '[');
    const char* notes[] = {
        "Matrices under camera and constants are row-major (converted from Unity column-major memory); ffx.*.view/projection are the 16 floats exactly as memcpy'd into the RR description (Unity column-major memory order).",
        "camera.proj = inverse(constants.clipToViewJittered) (the jittered GPU projection the depth was rendered with); camera.proj_unjittered = constants.viewToClip (what RR got); prev_proj_unjittered = prevWorldToClip x inverse(prevWorldToView).",
        "jitter_ndc = constants.jitter.xy as C# computed it; ffx.*.jitterOffsets = what RR got (after a clamp to [-1,1]); jitter_px = constants.jitter.zw (TemporalAntialiasing.jitterPixelSpace as is).",
        "The ray tracing never feeds the game's motion vectors to the denoiser: rr.*.motionVectors = our own camera motion from depth + matrices (CSPrepare). in.motion (only when C# registered the game's MV texture with RtDebugCaptureGameTexture) is the game's own, for comparison and the replay's motion.source game.",
        "constants.viewToWorld = cam.cameraToWorldMatrix and constants.cameraPos = cam.transform.position, both as C# read them, separately from constants.worldToView = cam.worldToCameraMatrix.",
        "in.indoor_traced = the indoor mask the GI trace of this frame read (one frame old); in.indoor = the copy this frame's composite read.",
        "Several texture names share one file (alias_of): rr.B_sun.* guides are the same GPU textures as rr.A_gi_ao.*.",
        "rt.gi.* come from the GI trace's capture variant, dispatched in addition after the normal kernel on recorded frames (same inputs, seeds, constants); it writes only those parts, so every rr.* input is the release kernel's own output.",
        "Seeds: PCG white noise per pixel from constants.size[3] (frame index) ^ constants.mode[3] (seed), one stream per ray kind; no blue-noise textures or sequences exist.",
        "fNNN/frame.bin = FrameRec (Capture.cpp, version frame_bin_version): the replay reads it.",
        "Capture changes timing only: extra copy commands + barriers at the end of lists A/B and around the composite in list C, plus the GI parts kernel; dispatch order and inputs of every live kernel are unchanged.",
        "in.stencil = RT_SHARED_STENCIL (t26) copied before the composite, only on frames with stencil_written (C# drew the game's character / hands stencil at BeforeLighting): 0 none, 0.5 character, 1 first-person hands; render size, crop applies.",
        "post.* = the game's post chain at output size, never cropped (host copies registered with RtDebugCaptureGameTexture 1..3, copied at the next FRAME_BEGIN): post.prism_in what PrismEffects read (HDR, gamma values), post.prism_out what it wrote (LDR display codes, before BloomAndFlares / CC_Vintage / sharpen), post.prism_adapt its adaptation texture, post.scope_mask the game's _ScopeMask (where the optic picture is). Recorded for the first native.game_textures.<name> frames (RT_CAP_POST_ALL: every frame)."
    };
    for (size_t k = 0; k < sizeof(notes) / sizeof(notes[0]); ++k) { j.s += k ? "," : ""; JEsc(j.s, notes[k]); }
    j.Close(']');
    j.Close('}');
    if (!WriteFileAll(c.dir + L"\\capture.json", j.s.data(), j.s.size())) { err = "cannot write capture.json"; return false; }
    return true;
}

void WorkerMain()
{
    Cap& c = g_cap;
    { std::lock_guard<std::mutex> lk(g_mu); ReleaseParked(); }
    // 1. allocate
    std::vector<ComPtr<ID3D12Resource>> rb;
    uint32_t got = 0;
    for (uint32_t i = 0; i < c.frames && !g_cancel.load() && !g_shutdown.load(); ++i) {
        ComPtr<ID3D12Resource> r = CreateBuffer(c.perFrame, D3D12_HEAP_TYPE_READBACK, D3D12_RESOURCE_STATE_COPY_DEST, D3D12_RESOURCE_FLAG_NONE, "capture readback");
        if (!r) break;
        rb.push_back(r); ++got;
    }
    const uint32_t minFrames = std::min<uint32_t>(24u, c.requested);
    if (g_cancel.load() || g_shutdown.load()) { g_state.store(RT_CAPTURE_CANCELLED); return; }
    if (got < c.frames) {
        if (got < minFrames || got == 0) { SetErr(RT_CAPERR_NO_MEMORY, "readback allocation failed after %u of %u frames", got, c.frames); g_state.store(RT_CAPTURE_FAILED); return; }
        Log("capture: readback allocation stopped at %u of %u frames: recording %u", got, c.frames, got);
        c.frames = got;
    }
    ComPtr<ID3D12Resource> gp;
    bool gpKept = false;
    if (c.sets & RT_CAP_SET_RT && !(c.flags & RT_CAP_NO_GI_PARTS)) {
        {   // one GI parts array per size for the session, never freed between captures (see g_giKeep)
            std::lock_guard<std::mutex> lk(g_mu);
            if (g_giKeep && g_giKeepW == c.traceW && g_giKeepH == c.h) { gp = g_giKeep; gpKept = true; }
        }
    }
    if (!gpKept && c.sets & RT_CAP_SET_RT && !(c.flags & RT_CAP_NO_GI_PARTS)) {
        D3D12_RESOURCE_DESC d = {};
        d.Dimension = D3D12_RESOURCE_DIMENSION_TEXTURE2D; d.Width = c.traceW; d.Height = c.h; d.DepthOrArraySize = 4; d.MipLevels = 1;
        d.Format = DXGI_FORMAT_R16G16B16A16_FLOAT; d.SampleDesc.Count = 1; d.Flags = D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS;
        D3D12_HEAP_PROPERTIES hp = {}; hp.Type = D3D12_HEAP_TYPE_DEFAULT;
        if (FAILED(G().d12->CreateCommittedResource(&hp, D3D12_HEAP_FLAG_NONE, &d, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, nullptr, IID_PPV_ARGS(&gp))))
            Log("capture: GI parts array %ux%ux4 failed: no rt.gi.* this capture", c.traceW, c.h);
        else gp->SetName(L"capture GI parts");   // named in DRED's allocation lists
    }
    std::vector<ComPtr<ID3D11Texture2D>> mvs[kGameTex];
    for (int k = 0; k < kGameTex; ++k) {   // ID3D11Device is free-threaded: staging copies of the game textures, one per recorded frame
        if (!c.gt[k].tex || !G().d11) continue;
        D3D11_TEXTURE2D_DESC d = c.gt[k].desc;
        d.MipLevels = 1; d.ArraySize = 1; d.SampleDesc.Count = 1; d.SampleDesc.Quality = 0; d.Usage = D3D11_USAGE_STAGING;
        d.BindFlags = 0; d.CPUAccessFlags = D3D11_CPU_ACCESS_READ; d.MiscFlags = 0;
        const uint32_t n = c.gt[k].frames ? std::min(c.gt[k].frames, c.frames) : c.frames;
        for (uint32_t i = 0; i < n; ++i) { ComPtr<ID3D11Texture2D> t; if (FAILED(G().d11->CreateTexture2D(&d, nullptr, &t))) { mvs[k].clear(); Log("capture: staging for game texture %d failed: no %s", k, kGameTexSpec[k].name); break; } mvs[k].push_back(t); }
    }
    ComPtr<ID3D12QueryHeap> qh; ComPtr<ID3D12Resource> qrb;
    {
        D3D12_QUERY_HEAP_DESC qd = {}; qd.Type = D3D12_QUERY_HEAP_TYPE_TIMESTAMP; qd.Count = c.frames * 8;
        if (SUCCEEDED(G().d12->CreateQueryHeap(&qd, IID_PPV_ARGS(&qh))))
            qrb = CreateBuffer((uint64_t)c.frames * 64, D3D12_HEAP_TYPE_READBACK, D3D12_RESOURCE_STATE_COPY_DEST, D3D12_RESOURCE_FLAG_NONE, "capture timestamps");
        if (!qrb) qh.Reset();
    }
    {
        std::lock_guard<std::mutex> lk(g_mu);
        c.rb = rb; c.giParts = gp; c.qh = qh; c.qrb = qrb;
        if (gp && !gpKept) {   // a new array (first capture, or a new size): new identity for the u11 compare
            ++g_giGen;
            g_giKeep = gp; g_giKeepW = c.traceW; g_giKeepH = c.h;   // the old one (other size) goes: its last capture's fence has passed
        }                                                           // (a parked capture holds its own reference)
        for (int k = 0; k < kGameTex; ++k) {
            Cap::GameTex& g = c.gt[k];
            g.stage = mvs[k];
            if (!g.tex || !mvs[k].empty()) continue;
            if (g.frames) c.fileFixed -= std::min<uint64_t>(c.fileFixed, g.Bytes() * std::min(g.frames, c.frames)); else c.filePerFrame -= g.Bytes();
            g.tex.Reset();
        }
        c.gtCopied.assign(c.frames, 0); c.gtWritten.assign(c.frames, 0);
        if (!gp) for (const Item& it : c.items) if (kItems[it.spec].src == SRC_GIPARTS) c.filePerFrame -= (uint64_t)it.cw * it.ch * kItems[it.spec].bpp;
        c.recs.assign(c.frames, FrameRec{});
        c.next = 0; c.finished = false; c.wake = Wake::NONE;
        for (int& s : c.slotIdx) s = -1;
    }
    rb.clear();
    int expect = RT_CAPTURE_ALLOCATING;
    if (!g_state.compare_exchange_strong(expect, RT_CAPTURE_ARMED)) { std::lock_guard<std::mutex> lk(g_mu); FreeGpu(c); return; }
    Log("capture: ARMED: %u frames x %.1f MB = %.0f MB readback (%ux%u%s), GI parts %s; recording starts at the next frame",
        c.frames, c.perFrame / 1048576.0, c.frames * (c.perFrame / 1048576.0), c.cropW, c.cropH, c.cropped ? " crop" : "",
        gp ? (gpKept ? "on (the session's array, kept)" : "on (new array)") : "off");
    g_capHot.store(1);
    // 2. wait for the render thread (finish / abort) or a cancel while ARMED
    Wake wake = Wake::NONE; uint64_t fence = 0; const char* why = "";
    for (;;) {
        WaitForSingleObject(g_wakeEv, 250);
        std::lock_guard<std::mutex> lk(g_mu);
        if (c.wake != Wake::NONE) { wake = c.wake; fence = c.fence; why = c.abortWhy; break; }
        if (g_state.load() == RT_CAPTURE_CANCELLED) { wake = Wake::ABORT; why = "cancelled"; break; }
        if (g_shutdown.load() && g_state.load() == RT_CAPTURE_ARMED) { g_capHot.store(0); wake = Wake::ABORT; why = "shutdown"; break; }
    }
    // 3. the GPU must be done with the copies before anything is read or freed
    if (!WaitFence(fence, 15000)) {   // not reached = the GPU objects are parked, never freed under the GPU
        Log("capture: WARNING fence %llu not reached in 15 s", (unsigned long long)fence);
        std::lock_guard<std::mutex> lk(g_mu); Park(c, fence);
    }
    if (wake == Wake::FINISH) {
        g_state.store(RT_CAPTURE_WRITING);
        const double t0 = ClockMs();
        std::string err;
        const bool ok = WriteCapture(c, err);
        { std::lock_guard<std::mutex> lk(g_mu); FreeGpu(c); }
        if (ok) {
            Log("capture: DONE %s: %u frames (%u complete), %.0f MB written in %.1f s; capture overhead CPU max %.2f ms / mean %.2f ms, GPU copies mean %.2f ms per frame",
                c.dirU8.c_str(), (unsigned)c.recs.size(), g_complete.load(), g_bytesWritten.load() / 1048576.0, (ClockMs() - t0) / 1000.0,
                g_cpuMax.load(), g_cpuMean.load(), g_gpuMean.load());
            g_state.store(RT_CAPTURE_DONE);
        } else {
            SetErr(g_cancel.load() ? RT_CAPERR_ABORTED : RT_CAPERR_IO, "writing %s failed: %s", c.dirU8.c_str(), err.c_str());
            g_state.store(g_cancel.load() ? RT_CAPTURE_CANCELLED : RT_CAPTURE_FAILED);
        }
    } else {
        { std::lock_guard<std::mutex> lk(g_mu); FreeGpu(c); }
        if (g_state.load() != RT_CAPTURE_CANCELLED) {
            SetErr(RT_CAPERR_ABORTED, "capture aborted: %s", why);
            g_state.store(g_cancel.load() ? RT_CAPTURE_CANCELLED : RT_CAPTURE_FAILED);
        } else Log("capture: cancelled");
    }
}

// ---- render-thread helpers ----------------------------------------------------------------------------------------
void Finish(uint64_t fence, Wake w, const char* why)
{
    Cap& c = g_cap;
    if (c.finished) return;
    c.finished = true;
    c.rGiParts = nullptr;
    for (int& s : c.slotIdx) s = -1;
    g_capHot.store(0);
    { std::lock_guard<std::mutex> lk(g_mu); c.fence = fence; c.wake = w; c.abortWhy = why; }
    for (int k = 0; k < kGameTex; ++k) {              // game textures: D3D11 staging -> host (render thread, blocking once)
        Cap::GameTex& g = c.gt[k];
        if (w != Wake::FINISH || g.stage.empty()) { g.stage.clear(); continue; }
        const double t0 = ClockMs();
        g.host.assign(c.recs.size(), std::vector<uint8_t>());
        const uint32_t row = g.desc.Width * g.bpp;
        for (size_t i = 0; i < g.stage.size() && i < c.recs.size(); ++i) {
            if (!g.stage[i] || i >= c.gtCopied.size() || !(c.gtCopied[i] & (1u << k))) continue;
            D3D11_MAPPED_SUBRESOURCE ms = {};
            if (FAILED(G().ctx11->Map(g.stage[i].Get(), 0, D3D11_MAP_READ, 0, &ms)) || !ms.pData) continue;
            g.host[i].resize((size_t)row * g.desc.Height);
            for (uint32_t y = 0; y < g.desc.Height; ++y) memcpy(g.host[i].data() + (size_t)y * row, (const uint8_t*)ms.pData + (size_t)y * ms.RowPitch, row);
            G().ctx11->Unmap(g.stage[i].Get(), 0);
        }
        const size_t n = g.stage.size();
        g.stage.clear();
        Log("capture: game texture %s (%u frames) read back on the render thread in %.1f ms (once, after the last frame)", kGameTexSpec[k].name, (unsigned)n, ClockMs() - t0);
    }
    for (Cap::GameTex& g : c.gt) g.tex.Reset();       // no reference to a host / game texture outlives the recording (desc stays for the JSON)
    if (w == Wake::FINISH) {
        // the exact bytes the writer will put on disk (every copied item and game texture, incl. optional ones
        // such as in.stencil or the RR debug view), so RtCaptureStatus.mbTotal = mbWritten at DONE
        uint64_t exact = 0;
        for (size_t i = 0; i < c.recs.size(); ++i) {
            for (const Item& it : c.items) if (it.aliasOf < 0 && (c.recs[i].copiedMask & (1ull << it.spec)) && i < c.rb.size() && c.rb[i]) exact += (uint64_t)it.cw * it.ch * kItems[it.spec].bpp;
            for (int k = 0; k < kGameTex; ++k) if (i < c.gt[k].host.size()) exact += c.gt[k].host[i].size();
        }
        { std::lock_guard<std::mutex> lk(g_mu); c.fileExact = exact; c.exactKnown = true; }
        g_state.store(RT_CAPTURE_WRITING);
        uint32_t complete = 0; for (const FrameRec& r : c.recs) if ((r.lists & 7u) == 7u) ++complete;
        g_complete.store(complete);
    }
    SetEvent(g_wakeEv);
}

ID3D12Resource* SrcRes(const CapLive& l, int src)
{
    if (src < 16) return l.shared[src];
    switch (src) {
    case SRC_LIN: return l.linDepth; case SRC_MOT: return l.motion; case SRC_NRM: return l.normals; case SRC_DIF: return l.diffAlb;
    case SRC_SPC: return l.specAlb; case SRC_GIN: return l.giNoisy; case SRC_AON: return l.aoNoisy; case SRC_SUNN: return l.sunNoisy;
    case SRC_GID: return l.giDen; case SRC_AOD: return l.aoDen; case SRC_SUND: return l.sunDen; case SRC_RRDBG: return l.rrDebug;
    case SRC_GIPARTS: return g_cap.rGiParts;
    case SRC_STENCIL: return l.stencil;   // (null when the optional texture does not exist)
    default: return nullptr;
    }
}
D3D12_RESOURCE_STATES RestState(int src) { return src < 16 || src == SRC_STENCIL ? D3D12_RESOURCE_STATE_COMMON : src == SRC_GIPARTS ? D3D12_RESOURCE_STATE_UNORDERED_ACCESS : D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE; }

// Copy every item of `when` into the frame's readback buffer, framed by two timestamps (query pair q).
void CopyAt(ID3D12GraphicsCommandList* cl, int slot, const CapLive& live, int when, int q, bool rrView)
{
    Cap& c = g_cap;
    const int idx = c.slotIdx[slot];
    if (idx < 0 || (uint32_t)idx >= c.rb.size() || !c.rb[idx]) return;
    FrameRec& fr = c.recs[idx];
    if (c.qh) cl->EndQuery(c.qh.Get(), D3D12_QUERY_TYPE_TIMESTAMP, (UINT)idx * 8 + q * 2);
    D3D12_RESOURCE_BARRIER bb[32]; UINT nb = 0;
    const Item* todo[32]; ID3D12Resource* res[32]; UINT nt = 0;
    for (const Item& it : c.items) {
        if (it.aliasOf >= 0) continue;
        const ItemSpec& s = kItems[it.spec];
        if (s.when != when) continue;
        if (s.src == SRC_RRDBG && !rrView) continue;
        if (s.src == SRC_STENCIL && !(fr.params.flags & RT_FF_STENCIL)) continue;   // only what C# drew this frame
        ID3D12Resource* r = SrcRes(live, s.src);
        if (!r || nt >= 32) continue;
        bool dup = false; for (UINT k = 0; k < nt; ++k) if (res[k] == r) dup = true;   // GI parts: 4 slices, one barrier
        todo[nt] = &it; res[nt++] = r;
        if (dup) continue;
        D3D12_RESOURCE_BARRIER& b = bb[nb++]; b = {};
        b.Type = D3D12_RESOURCE_BARRIER_TYPE_TRANSITION; b.Transition.pResource = r; b.Transition.Subresource = D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES;
        b.Transition.StateBefore = RestState(s.src); b.Transition.StateAfter = D3D12_RESOURCE_STATE_COPY_SOURCE;
    }
    if (nb) cl->ResourceBarrier(nb, bb);
    for (UINT k = 0; k < nt; ++k) {
        const Item& it = *todo[k]; const ItemSpec& s = kItems[it.spec];
        D3D12_TEXTURE_COPY_LOCATION dst = {}, src = {};
        dst.pResource = c.rb[idx].Get(); dst.Type = D3D12_TEXTURE_COPY_TYPE_PLACED_FOOTPRINT;
        dst.PlacedFootprint.Offset = it.offset;
        dst.PlacedFootprint.Footprint.Format = s.resFmt; dst.PlacedFootprint.Footprint.Width = it.cw;
        dst.PlacedFootprint.Footprint.Height = it.ch; dst.PlacedFootprint.Footprint.Depth = 1; dst.PlacedFootprint.Footprint.RowPitch = it.rowPitch;
        src.pResource = res[k]; src.Type = D3D12_TEXTURE_COPY_TYPE_SUBRESOURCE_INDEX; src.SubresourceIndex = s.slice;
        D3D12_BOX box = { it.cx, it.cy, 0, it.cx + it.cw, it.cy + it.ch, 1 };
        cl->CopyTextureRegion(&dst, 0, 0, 0, &src, &box);
        fr.copiedMask |= 1ull << it.spec;
    }
    for (UINT k = 0; k < nb; ++k) std::swap(bb[k].Transition.StateBefore, bb[k].Transition.StateAfter);
    if (nb) cl->ResourceBarrier(nb, bb);
    if (c.qh) {
        cl->EndQuery(c.qh.Get(), D3D12_QUERY_TYPE_TIMESTAMP, (UINT)idx * 8 + q * 2 + 1);
        cl->ResolveQueryData(c.qh.Get(), D3D12_QUERY_TYPE_TIMESTAMP, (UINT)idx * 8 + q * 2, 2, c.qrb.Get(), ((UINT64)idx * 8 + q * 2) * 8);
    }
}

} // namespace

// =================================================================================================================
namespace rt {

int CapFrameBegin(int slot, const RtFrameParams& p, const CapLive& live, uint64_t lastD12)
{
    Cap& c = g_cap;
    slot &= RT_RING - 1;
    const int st = g_state.load();
    if (st == RT_CAPTURE_ARMED) {
        if (live.w != c.w || live.h != c.h || live.traceW != c.traceW) {
            int e = RT_CAPTURE_ARMED;
            if (g_state.compare_exchange_strong(e, RT_CAPTURE_FAILED)) {
                SetErr(RT_CAPERR_ABORTED, "render size changed between arm (%ux%u) and the first frame (%ux%u)", c.w, c.h, live.w, live.h);
                c.finished = false; Finish(lastD12, Wake::ABORT, "size changed before recording");
            }
            return -1;
        }
        int e = RT_CAPTURE_ARMED;
        if (!g_state.compare_exchange_strong(e, RT_CAPTURE_RECORDING)) return -1;   // cancelled meanwhile
        c.rGiParts = c.giParts.Get(); c.rGiGen = g_giGen;   // (g_giGen is the kept array's: set under g_mu before ARMED)
        c.startQpc = ClockMs(); c.lastQpc = 0; c.cpuMax = 0; c.cpuSum = 0;
        g_recorded.store(0);
        const bool same = c.rGiParts && c.rGiParts == g_lastGiObj;   // diagnostics for u11
        if (c.rGiParts) g_lastGiObj = c.rGiParts;
        char ru[128] = "";
        if (c.rGiParts) snprintf(ru, sizeof(ru), "; GI parts array %llu (%s)", (unsigned long long)c.rGiGen, same ? "same object as the previous capture's" : "a new object");
        Log("capture: RECORDING %u frames from FRAME_BEGIN slot %d (frame index %u)%s", c.frames, slot, p.gpu.size.w, ru);
    } else if (st != RT_CAPTURE_RECORDING) return -1;
    if (c.finished) return -1;
    if (g_cancel.load()) { Finish(lastD12, Wake::ABORT, "cancelled while recording"); return -1; }
    // A previous use of this slot that never reached FrameEnd (E3) just stays incomplete.
    c.slotIdx[slot] = -1;
    // Game textures: EFT writes its motion vectors after lighting, and the post chain (post.*) runs after our
    // FRAME_END, so at this FRAME_BEGIN each texture holds the previous frame's.
    for (int k = 0; k < kGameTex; ++k) {
        Cap::GameTex& g = c.gt[k];
        if (!g.tex || c.next == 0 || c.next - 1 >= g.stage.size() || !g.stage[c.next - 1]) continue;
        G().ctx11->CopySubresourceRegion(g.stage[c.next - 1].Get(), 0, 0, 0, 0, g.tex.Get(), 0, nullptr);
        c.gtCopied[c.next - 1] |= (uint8_t)(1u << k);
        if (k == 0) c.recs[c.next - 1].copiedMask |= 1ull << 63;     // bit 63 = in.motion copied
    }
    if (c.next >= c.frames) { Finish(lastD12, Wake::FINISH, ""); return -1; }
    const int idx = (int)c.next++;
    c.slotIdx[slot] = idx;
    FrameRec& fr = c.recs[idx];
    fr = FrameRec{};
    fr.magic = kBinMagic; fr.version = kBinVersion; fr.sizeofParams = sizeof(RtFrameParams); fr.sizeofRr = sizeof(RrRecord);
    fr.index = (uint32_t)idx; fr.slot = (uint32_t)slot;
    fr.params = p;
    fr.params.gpu.mode.x |= FrameNativeModeBits();   // the constants exactly as the GPU read them
    const double now = ClockMs();
    fr.qpcMs = now;
    {
        std::lock_guard<std::mutex> lk(g_infoMu);
        if (g_info[slot].seq) { fr.unityFrame = g_info[slot].unityFrame; fr.timeS = g_info[slot].timeS; fr.dtS = g_info[slot].dtS; fr.haveInfo = 1; g_info[slot].seq = 0; }
    }
    if (!fr.haveInfo) { fr.unityFrame = p.gpu.size.w; fr.timeS = (float)((now - c.startQpc) / 1000.0); fr.dtS = c.lastQpc ? (float)((now - c.lastQpc) / 1000.0) : 0.0f; }
    c.lastQpc = now;
    const uint32_t nl = (p.gpu.mode.x & RT_CF_LAMPS) ? p.gpu.lights.x : 0u;
    fr.giKernel = nl == 0 ? 0u : nl <= 8u ? 1u : 2u;
    g_recorded.store(c.next);
    return idx;
}

int CapSlot(int slot) { return g_cap.slotIdx[slot & (RT_RING - 1)]; }
ID3D12Resource* CapGiParts() { return g_cap.rGiParts; }
uint64_t CapGiPartsGen() { return g_cap.rGiParts ? g_cap.rGiGen : 0; }
bool CapWantGiParts() { return g_cap.rGiParts != nullptr; }
RrRecord* CapRrRecord(int slot, int which)
{
    const int idx = CapSlot(slot);
    if (idx < 0 || g_cap.finished) return nullptr;
    return &g_cap.recs[idx].rr[which ? 1 : 0];
}
void CapRecordA(ID3D12GraphicsCommandList* cl, int slot, const CapLive& live) { CopyAt(cl, slot & 3, live, AT_A, 0, false); }
void CapRecordB(ID3D12GraphicsCommandList* cl, int slot, const CapLive& live, bool rrView) { CopyAt(cl, slot & 3, live, AT_B, 1, rrView); }
void CapRecordCBefore(ID3D12GraphicsCommandList* cl, int slot, const CapLive& live) { CopyAt(cl, slot & 3, live, AT_C_BEFORE, 2, false); }
void CapRecordCAfter(ID3D12GraphicsCommandList* cl, int slot, const CapLive& live) { CopyAt(cl, slot & 3, live, AT_C_AFTER, 3, false); }
void CapListsDone(int slot, uint32_t lists, uint64_t)
{
    const int idx = CapSlot(slot);
    if (idx >= 0 && !g_cap.finished) g_cap.recs[idx].lists |= lists;
}
void CapFrameEnd(int slot, uint64_t lastD12)
{
    Cap& c = g_cap;
    const int idx = CapSlot(slot);
    if (idx < 0 || c.finished) return;
    bool later = false;                               // a game texture of the last frame is copied at the next FRAME_BEGIN
    for (const Cap::GameTex& g : c.gt) if (g.tex && (uint32_t)idx < g.stage.size()) later = true;
    if ((uint32_t)idx + 1 == c.frames && !later) Finish(lastD12, Wake::FINISH, "");
}
void CapAddCpu(int slot, double ms)
{
    Cap& c = g_cap;
    const int idx = CapSlot(slot);
    if (idx < 0 || (uint32_t)idx >= c.recs.size()) return;
    FrameRec& fr = c.recs[idx];
    fr.cpuMs += ms;
    if (fr.cpuMs > c.cpuMax) { c.cpuMax = fr.cpuMs; g_cpuMax.store((float)c.cpuMax); }
    c.cpuSum += ms;
    if (c.next) g_cpuMean.store((float)(c.cpuSum / c.next));
}
void CapAbort(const char* why, uint64_t lastD12)
{
    const int st = g_state.load();
    if (st == RT_CAPTURE_ARMED) {
        int e = RT_CAPTURE_ARMED;
        if (g_state.compare_exchange_strong(e, RT_CAPTURE_FAILED)) { SetErr(RT_CAPERR_ABORTED, "capture aborted before recording: %s", why); Finish(lastD12, Wake::ABORT, why); }
        return;
    }
    if (st != RT_CAPTURE_RECORDING || g_cap.finished) return;
    SetErr(RT_CAPERR_ABORTED, "capture aborted while recording: %s", why);
    g_state.store(RT_CAPTURE_FAILED);
    Finish(lastD12, Wake::ABORT, why);
}
void CapShutdown()
{
    g_shutdown.store(true);
    if (g_wakeEv) SetEvent(g_wakeEv);
    if (g_worker.joinable()) {
        if (g_state.load() == RT_CAPTURE_WRITING) Log("capture: SHUTDOWN waits for the capture files to be written");
        g_worker.join();
    }
    { std::lock_guard<std::mutex> lk(g_mu); g_giKeep.Reset(); g_giKeepW = g_giKeepH = 0; }   // (pipelines go too: u11 unused)
    { std::lock_guard<std::mutex> lk(g_mu); ReleaseParked(); if (!g_parked.empty()) { Log("capture: SHUTDOWN: %u parked capture(s) still behind the GPU fence: kept (leaked) rather than freed under it", (unsigned)g_parked.size()); for (Parked& k : g_parked) { for (auto& r : k.rb) r.Detach(); k.gi.Detach(); k.qrb.Detach(); k.qh.Detach(); } g_parked.clear(); } }
    g_shutdown.store(false);
}

} // namespace rt

// =================================================================================================================
// Replay
namespace {

struct TexInfo { std::string name, file; uint32_t w = 0, h = 0, bpp = 0; DXGI_FORMAT fmt = DXGI_FORMAT_UNKNOWN; };
struct CapFile {
    std::wstring dir; JVal json; uint32_t w = 0, h = 0, traceW = 0; bool cropped = false;
    std::vector<std::vector<TexInfo>> tex;   // per frame
    std::vector<FrameRec> recs;
    const TexInfo* Find(uint32_t f, const char* n) const { for (const TexInfo& t : tex[f]) if (t.name == n) return &t; return nullptr; }
};

bool LoadCapture(const std::wstring& dir, CapFile& cf, std::string& err)
{
    std::vector<uint8_t> b;
    if (!ReadFileAll(dir + L"\\capture.json", b)) { err = "no capture.json in " + U8(dir.c_str()); return false; }
    b.push_back(0);
    if (!JParse((const char*)b.data(), cf.json, err)) { err = "capture.json: " + err; return false; }
    const JVal* fmt = cf.json.Get("format");
    if (!fmt || fmt->s != "toastrt-capture/1") { err = "capture.json: format is not toastrt-capture/1"; return false; }
    const JVal* rs = cf.json.Get("render_size");
    if (!rs || rs->a.size() != 2) { err = "capture.json: render_size"; return false; }
    cf.w = (uint32_t)rs->a[0].n; cf.h = (uint32_t)rs->a[1].n;
    const JVal* cr = cf.json.Get("crop"); cf.cropped = cr && cr->t == JVal::ARR;
    const JVal* nat = cf.json.Get("native"); const JVal* tw = nat ? nat->Get("trace_width") : nullptr;
    cf.traceW = tw ? (uint32_t)tw->n : cf.w;
    const JVal* fr = cf.json.Get("frames");
    if (!fr || fr->t != JVal::ARR || fr->a.empty()) { err = "capture.json: no frames"; return false; }
    cf.dir = dir;
    for (size_t i = 0; i < fr->a.size(); ++i) {
        std::vector<TexInfo> ts;
        if (const JVal* t = fr->a[i].Get("textures"))
            for (auto& kv : t->o) {
                TexInfo ti; ti.name = kv.first;
                if (const JVal* v = kv.second.Get("file")) ti.file = v->s;
                if (const JVal* v = kv.second.Get("width")) ti.w = (uint32_t)v->n;
                if (const JVal* v = kv.second.Get("height")) ti.h = (uint32_t)v->n;
                if (const JVal* v = kv.second.Get("bytes_per_pixel")) ti.bpp = (uint32_t)v->n;
                if (const JVal* v = kv.second.Get("resource_format")) ti.fmt = FmtByName(v->s);
                ts.push_back(ti);
            }
        cf.tex.push_back(ts);
        wchar_t sub[32]; swprintf(sub, 32, L"\\f%03u\\frame.bin", (unsigned)i);
        std::vector<uint8_t> fb;
        if (!ReadFileAll(dir + sub, fb) || fb.size() != sizeof(FrameRec)) { err = "frame.bin missing or of another build in frame " + std::to_string(i); return false; }
        FrameRec r; memcpy(&r, fb.data(), sizeof(r));
        if (r.magic != kBinMagic || r.version != kBinVersion || r.sizeofParams != sizeof(RtFrameParams) || r.sizeofRr != sizeof(RrRecord)) { err = "frame.bin version mismatch"; return false; }
        cf.recs.push_back(r);
    }
    return true;
}

bool LoadTex(const CapFile& cf, uint32_t f, const char* name, std::vector<uint8_t>& out, const TexInfo** info = nullptr)
{
    const TexInfo* t = cf.Find(f, name);
    if (info) *info = t;
    if (!t) return false;
    if (!ReadFileAll(cf.dir + L"\\" + Wide(t->file), out)) return false;
    return out.size() == (size_t)t->w * t->h * t->bpp;
}

// ---- override application ------------------------------------------------------------------------------------------
struct Ov {
    JVal root; std::vector<std::string> unknown, applied;
    bool Has(const char* k) const { return root.Get(k) != nullptr; }
    bool Bool(const char* k, bool def = false) const { const JVal* v = root.Get(k); return v ? (v->t == JVal::BOOL ? v->b : v->t == JVal::NUM ? v->n != 0 : def) : def; }
    double Num(const char* k, double def) const { const JVal* v = root.Get(k); return v && v->t == JVal::NUM ? v->n : def; }
};
double EditScalar(const JVal& v, double cur)
{
    if (v.t == JVal::NUM) return v.n;
    if (v.t == JVal::BOOL) return v.b ? 1.0 : 0.0;
    if (v.t == JVal::OBJ) {
        if (const JVal* s = v.Get("set")) cur = s->n;
        if (const JVal* m = v.Get("mul")) cur *= m->n;
        if (const JVal* a = v.Get("add")) cur += a->n;
    }
    return cur;
}
// path in an RrRecord -> pointer (float or uint)
bool RrField(RrRecord& r, const std::string& path, float** fp, uint32_t** up)
{
    *fp = nullptr; *up = nullptr;
    struct { const char* n; float* f; uint32_t* u; } t[] = {
        {"jitterOffsets.x", &r.jitter[0], nullptr}, {"jitterOffsets.y", &r.jitter[1], nullptr},
        {"motionVectorScale.x", &r.motionVectorScale[0], nullptr}, {"motionVectorScale.y", &r.motionVectorScale[1], nullptr}, {"motionVectorScale.z", &r.motionVectorScale[2], nullptr},
        {"cameraPositionDelta.x", &r.cameraDelta[0], nullptr}, {"cameraPositionDelta.y", &r.cameraDelta[1], nullptr}, {"cameraPositionDelta.z", &r.cameraDelta[2], nullptr},
        {"linearDepthBounds.min", &r.depthMin, nullptr}, {"linearDepthBounds.max", &r.depthMax, nullptr},
        {"frameIndex", nullptr, &r.frameIndex}, {"flags", nullptr, &r.flags},
        {"indirectDiffuse.checkerboardOrigin", nullptr, &r.cbOriginGi}, {"ambientOcclusion.checkerboardOrigin", nullptr, &r.cbOriginAo},
        {"dominantLight.signal.checkerboardOrigin", nullptr, &r.cbOriginSun},
        {"dominantLight.direction.x", &r.direction[0], nullptr}, {"dominantLight.direction.y", &r.direction[1], nullptr}, {"dominantLight.direction.z", &r.direction[2], nullptr},
        {"dominantLight.emission.x", &r.emission[0], nullptr}, {"dominantLight.emission.y", &r.emission[1], nullptr}, {"dominantLight.emission.z", &r.emission[2], nullptr},
        {"dominantLight.angularRadius", &r.angularRadius, nullptr},
        {"createFlags", nullptr, &r.createFlags}, {"debugView.mode", nullptr, &r.debugMode}, {"debugView.viewport", nullptr, &r.debugViewport},
    };
    for (auto& e : t) if (path == e.n) { *fp = e.f; *up = e.u; return true; }
    if (!path.compare(0, 5, "view.")) { int i = atoi(path.c_str() + 5); if (i >= 0 && i < 16) { *fp = &r.view[i]; return true; } }
    if (!path.compare(0, 11, "projection.")) { int i = atoi(path.c_str() + 11); if (i >= 0 && i < 16) { *fp = &r.projection[i]; return true; } }
    if (!path.compare(0, 9, "keyValue.")) { int i = atoi(path.c_str() + 9); if (i >= 1 && i <= 7) { *fp = &r.kv[i]; return true; } }
    return false;
}
bool ConstField(RtFrameConstants& g, const std::string& path, float** fp, uint32_t** up)
{
    *fp = nullptr; *up = nullptr;
    struct { const char* n; void* p; int count; bool isU; } t[] = {
        {"worldToView", g.worldToView.m, 16, false}, {"viewToWorld", g.viewToWorld.m, 16, false}, {"viewToClip", g.viewToClip.m, 16, false},
        {"clipToViewJittered", g.clipToViewJittered.m, 16, false}, {"worldToClip", g.worldToClip.m, 16, false},
        {"prevWorldToClip", g.prevWorldToClip.m, 16, false}, {"prevWorldToView", g.prevWorldToView.m, 16, false},
        {"cameraPos", &g.cameraPos, 4, false}, {"cameraDelta", &g.cameraDelta, 4, false}, {"sunDir", &g.sunDir, 4, false}, {"sunColor", &g.sunColor, 4, false},
        {"sh", g.sh, 28, false}, {"size", &g.size, 4, true}, {"mode", &g.mode, 4, true}, {"knobs", &g.knobs, 4, true},
        {"jitter", &g.jitter, 4, false}, {"trace", &g.trace, 4, false}, {"gi", &g.gi, 4, false}, {"gi2", &g.gi2, 4, false}, {"sun", &g.sun, 4, false},
        {"lights", &g.lights, 4, true}, {"lamp", &g.lamp, 4, false}, {"masks", &g.masks, 4, true}, {"ray", &g.ray, 4, true},
        {"foliage", &g.foliage, 4, false}, {"dyn", &g.dyn, 4, false}, {"reserved0", &g.reserved0, 4, true}, {"reserved1", &g.reserved1, 4, false},
    };
    const size_t dot = path.find('.');
    const std::string base = path.substr(0, dot);
    int idx = 0;
    if (dot != std::string::npos) {
        const std::string c = path.substr(dot + 1);
        if (c == "x") idx = 0; else if (c == "y") idx = 1; else if (c == "z") idx = 2; else if (c == "w") idx = 3; else idx = atoi(c.c_str());
    }
    for (auto& e : t) if (base == e.n) {
        if (idx < 0 || idx >= e.count) return false;
        if (e.isU) *up = (uint32_t*)e.p + idx; else *fp = (float*)e.p + idx;
        return true;
    }
    return false;
}

// R10G10B10A2 decode / encode
void Unpack1010102(uint32_t v, float o[4]) { o[0] = (v & 1023) / 1023.0f; o[1] = ((v >> 10) & 1023) / 1023.0f; o[2] = ((v >> 20) & 1023) / 1023.0f; o[3] = (v >> 30) / 3.0f; }
uint32_t Pack1010102(const float c[4])
{
    auto q = [](float x, float m) { x = x < 0 ? 0 : x > 1 ? 1 : x; return (uint32_t)std::lround(x * m); };
    return q(c[0], 1023) | (q(c[1], 1023) << 10) | (q(c[2], 1023) << 20) | (q(c[3], 3) << 30);
}
void OctDecode(float u, float v, float n[3])
{
    float ex = u * 2 - 1, ey = v * 2 - 1, ez = 1 - std::fabs(ex) - std::fabs(ey);
    const float t = std::max(-ez, 0.0f);
    ex += ex >= 0 ? -t : t; ey += ey >= 0 ? -t : t;
    const float l = std::sqrt(ex * ex + ey * ey + ez * ez);
    n[0] = ex / l; n[1] = ey / l; n[2] = ez / l;
}
void OctEncode(const float nIn[3], float& u, float& v)
{
    float n[3] = { nIn[0], nIn[1], nIn[2] };
    const float s = std::fabs(n[0]) + std::fabs(n[1]) + std::fabs(n[2]);
    n[0] /= s; n[1] /= s; n[2] /= s;
    float ex = n[0], ey = n[1];
    if (n[2] < 0) { ex = (1 - std::fabs(n[1])) * (n[0] >= 0 ? 1 : -1); ey = (1 - std::fabs(n[0])) * (n[1] >= 0 ? 1 : -1); }
    u = ex * 0.5f + 0.5f; v = ey * 0.5f + 0.5f;
}
void MulCM(const float* m, const float v[4], float o[4]) { for (int r = 0; r < 4; ++r) o[r] = m[0 * 4 + r] * v[0] + m[1 * 4 + r] * v[1] + m[2 * 4 + r] * v[2] + m[3 * 4 + r] * v[3]; }

// CSPrepare's motion without the first-person fix (motion.camera_only)
void CameraMotion(const RtFrameConstants& g, const std::vector<uint8_t>& depth, std::vector<uint8_t>& motion, uint32_t W, uint32_t H)
{
    const float* d = (const float*)depth.data();
    uint16_t* m = (uint16_t*)motion.data();
    const bool flipY = (g.mode.x & RT_CF_MV_FLIP_Y) != 0;
    const float zs = (g.mode.x & RT_CF_DEPTH_SIGN) ? -1.0f : 1.0f;
    for (uint32_t y = 0; y < H; ++y) for (uint32_t x = 0; x < W; ++x) {
        const size_t i = (size_t)y * W + x;
        float out[4] = { 0, 0, 0, 0 };
        const float dd = d[i];
        if (dd > 1.0e-7f) {
            const float ndc[4] = { ((x + 0.5f) / W) * 2 - 1, 1 - ((y + 0.5f) / H) * 2, dd, 1 };
            float vp[4]; MulCM(g.clipToViewJittered.m, ndc, vp);
            const float view[4] = { vp[0] / vp[3], vp[1] / vp[3], vp[2] / vp[3], 1 };
            float wp[4]; MulCM(g.viewToWorld.m, view, wp); wp[3] = 1;
            float cc[4]; MulCM(g.worldToClip.m, wp, cc);
            const float cu = (cc[0] / cc[3]) * 0.5f + 0.5f, cv = 0.5f - (cc[1] / cc[3]) * 0.5f;
            float pc[4]; MulCM(g.prevWorldToClip.m, wp, pc);
            float pu = -1, pv = -1;
            if (pc[3] > 1.0e-5f) { pu = (pc[0] / pc[3]) * 0.5f + 0.5f; pv = 0.5f - (pc[1] / pc[3]) * 0.5f; }
            out[0] = pu - cu; out[1] = pv - cv; if (flipY) out[1] = -out[1];
            float pv4[4]; MulCM(g.prevWorldToView.m, wp, pv4);
            out[2] = (pv4[2] - view[2]) * zs;
        }
        for (int k = 0; k < 4; ++k) m[i * 4 + k] = FToHalf(out[k]);
    }
}

// normals.source depth: world normals from the captured device depth (cross product of the smaller-step neighbours),
// facing the camera; roughness (b) kept from the captured guide, a = 0.
void DepthNormals(const RtFrameConstants& g, const std::vector<uint8_t>& depth, std::vector<uint8_t>& nrm, uint32_t W, uint32_t H)
{
    const float* d = (const float*)depth.data();
    uint32_t* o = (uint32_t*)nrm.data();
    std::vector<float> P((size_t)W * H * 3, 0.0f);
    for (uint32_t y = 0; y < H; ++y) for (uint32_t x = 0; x < W; ++x) {
        const size_t i = (size_t)y * W + x;
        const float ndc[4] = { ((x + 0.5f) / W) * 2 - 1, 1 - ((y + 0.5f) / H) * 2, d[i], 1 };
        float v[4]; MulCM(g.clipToViewJittered.m, ndc, v);
        P[i * 3] = v[0] / v[3]; P[i * 3 + 1] = v[1] / v[3]; P[i * 3 + 2] = v[2] / v[3];
    }
    for (uint32_t y = 0; y < H; ++y) for (uint32_t x = 0; x < W; ++x) {
        const size_t i = (size_t)y * W + x;
        if (d[i] <= 1.0e-7f) continue;
        auto at = [&](uint32_t xx, uint32_t yy) { return &P[((size_t)yy * W + xx) * 3]; };
        const float* c = at(x, y);
        const float* l = at(x > 0 ? x - 1 : x, y); const float* r = at(x + 1 < W ? x + 1 : x, y);
        const float* u = at(x, y > 0 ? y - 1 : y); const float* b = at(x, y + 1 < H ? y + 1 : y);
        float dx[3], dy[3];
        const bool useR = std::fabs(r[2] - c[2]) < std::fabs(c[2] - l[2]), useB = std::fabs(b[2] - c[2]) < std::fabs(c[2] - u[2]);
        for (int k = 0; k < 3; ++k) { dx[k] = useR ? r[k] - c[k] : c[k] - l[k]; dy[k] = useB ? b[k] - c[k] : c[k] - u[k]; }
        float n[3] = { dx[1] * dy[2] - dx[2] * dy[1], dx[2] * dy[0] - dx[0] * dy[2], dx[0] * dy[1] - dx[1] * dy[0] };
        if (n[0] * -c[0] + n[1] * -c[1] + n[2] * -c[2] < 0) { n[0] = -n[0]; n[1] = -n[1]; n[2] = -n[2]; }
        const float* M = g.viewToWorld.m; float w[3];
        for (int k = 0; k < 3; ++k) w[k] = M[0 * 4 + k] * n[0] + M[1 * 4 + k] * n[1] + M[2 * 4 + k] * n[2];
        const float len = std::sqrt(w[0] * w[0] + w[1] * w[1] + w[2] * w[2]);
        if (!(len > 0)) continue;
        for (int k = 0; k < 3; ++k) w[k] /= len;
        float c4[4]; Unpack1010102(o[i], c4);
        OctEncode(w, c4[0], c4[1]); c4[3] = 0;
        o[i] = Pack1010102(c4);
    }
}

// float view of a captured / replayed texture for the fidelity numbers (rgb only for 4-channel half, all for 8-bit)
void Decode(const std::vector<uint8_t>& b, DXGI_FORMAT f, std::vector<float>& out, int& ch)
{
    out.clear();
    if (f == DXGI_FORMAT_R16G16B16A16_FLOAT) { ch = 3; const uint16_t* p = (const uint16_t*)b.data(); size_t n = b.size() / 8; out.resize(n * 3); for (size_t i = 0; i < n; ++i) for (int k = 0; k < 3; ++k) out[i * 3 + k] = HalfToF(p[i * 4 + k]); }
    else if (f == DXGI_FORMAT_R8_UNORM) { ch = 1; out.resize(b.size()); for (size_t i = 0; i < b.size(); ++i) out[i] = b[i] / 255.0f; }
    else if (f == DXGI_FORMAT_R8G8B8A8_UNORM) { ch = 4; out.resize(b.size()); for (size_t i = 0; i < b.size(); ++i) out[i] = b[i] / 255.0f; }
    else { ch = 1; out.resize(b.size() / 4); memcpy(out.data(), b.data(), out.size() * 4); }
}
struct Diff { double meanAbs = 0, maxAbs = 0, relRmse = 0; bool ok = false; };
Diff Compare(const std::vector<uint8_t>& a, const std::vector<uint8_t>& b, DXGI_FORMAT f)
{
    Diff d;
    if (a.size() != b.size() || a.empty()) return d;
    std::vector<float> fa, fb; int ch;
    Decode(a, f, fa, ch); Decode(b, f, fb, ch);
    double sa = 0, s2 = 0, r2 = 0; size_t n = 0;
    for (size_t i = 0; i < fa.size(); ++i) {
        if (!std::isfinite(fa[i]) || !std::isfinite(fb[i])) continue;
        const double e = (double)fa[i] - fb[i];
        sa += std::fabs(e); s2 += e * e; r2 += (double)fb[i] * fb[i]; ++n;
        if (std::fabs(e) > d.maxAbs) d.maxAbs = std::fabs(e);
    }
    if (!n) return d;
    d.meanAbs = sa / n; d.relRmse = std::sqrt(s2 / n) / std::max(std::sqrt(r2 / n), 1e-9); d.ok = true;
    return d;
}

// ---- GPU objects of one replay ----------------------------------------------------------------------------------
enum RIn { R_DEPTH, R_GB0, R_GB1, R_GB2, R_INDOOR, R_COLOR, R_LIN, R_MOT, R_NRM, R_DIF, R_SPC, R_GIN, R_AON, R_SUNN,
           R_GID, R_AOD, R_SUND, R_DBG, R_SUNAPPLY, R_CAPARR, R_COUNT };
struct RTex { const char* capName; DXGI_FORMAT fmt; bool traceW; bool uav; DXGI_FORMAT srvFmt; int srv; int uavReg; };
const RTex kR[R_COUNT] = {
    { "in.depth",    DXGI_FORMAT_R32_FLOAT,             false, false, DXGI_FORMAT_R32_FLOAT,             0, -1 },
    { "in.albedo",   DXGI_FORMAT_R8G8B8A8_TYPELESS,     false, false, DXGI_FORMAT_R8G8B8A8_UNORM_SRGB,   1, -1 },
    { "in.specular", DXGI_FORMAT_R8G8B8A8_TYPELESS,     false, false, DXGI_FORMAT_R8G8B8A8_UNORM_SRGB,   2, -1 },
    { "in.normals",  DXGI_FORMAT_R10G10B10A2_TYPELESS,  false, false, DXGI_FORMAT_R10G10B10A2_UNORM,     3, -1 },
    { "in.indoor",   DXGI_FORMAT_R16G16B16A16_FLOAT,    false, false, DXGI_FORMAT_R16G16B16A16_FLOAT,   17, -1 },
    { "in.color",    DXGI_FORMAT_R16G16B16A16_FLOAT,    false, true,  DXGI_FORMAT_R16G16B16A16_FLOAT,   -1,  8 },
    { "rr.A_gi_ao.linearDepth",    DXGI_FORMAT_R32_FLOAT,          false, false, DXGI_FORMAT_R32_FLOAT,          4, -1 },
    { "rr.A_gi_ao.motionVectors",  DXGI_FORMAT_R16G16B16A16_FLOAT, false, false, DXGI_FORMAT_R16G16B16A16_FLOAT, 5, -1 },
    { "rr.A_gi_ao.normals",        DXGI_FORMAT_R10G10B10A2_UNORM,  false, false, DXGI_FORMAT_R10G10B10A2_UNORM,  6, -1 },
    { "rr.A_gi_ao.diffuseAlbedo",  DXGI_FORMAT_R8G8B8A8_UNORM,     false, false, DXGI_FORMAT_R8G8B8A8_UNORM,     7, -1 },
    { "rr.A_gi_ao.specularAlbedo", DXGI_FORMAT_R8G8B8A8_UNORM,     false, false, DXGI_FORMAT_R8G8B8A8_UNORM,     8, -1 },
    { "rr.A_gi_ao.indirectDiffuse.input",  DXGI_FORMAT_R16G16B16A16_FLOAT, true, false, DXGI_FORMAT_R16G16B16A16_FLOAT, 9, -1 },
    { "rr.A_gi_ao.ambientOcclusion.input", DXGI_FORMAT_R8_UNORM,           true, false, DXGI_FORMAT_R8_UNORM,          10, -1 },
    { "rr.B_sun.dominantLightVisibility.input", DXGI_FORMAT_R16_FLOAT,     false, false, DXGI_FORMAT_R16_FLOAT,        11, -1 },
    { "rr.A_gi_ao.indirectDiffuse.output",  DXGI_FORMAT_R16G16B16A16_FLOAT, false, true, DXGI_FORMAT_R16G16B16A16_FLOAT, 12, -1 },
    { "rr.A_gi_ao.ambientOcclusion.output", DXGI_FORMAT_R8_UNORM,           false, true, DXGI_FORMAT_R8_UNORM,          13, -1 },
    { "rr.B_sun.dominantLightVisibility.output", DXGI_FORMAT_R8_UNORM,      false, true, DXGI_FORMAT_R8_UNORM,          14, -1 },
    { "rr.A_gi_ao.debugView.output", DXGI_FORMAT_R8G8B8A8_UNORM,            false, true, DXGI_FORMAT_R8G8B8A8_UNORM,    15, -1 },
    { "rt.sunApply", DXGI_FORMAT_R8G8B8A8_UNORM,                            false, true, DXGI_FORMAT_R8G8B8A8_UNORM,    -1,  9 },
    { "rt.composite", DXGI_FORMAT_R16G16B16A16_FLOAT,                       false, true, DXGI_FORMAT_R16G16B16A16_FLOAT, -1, 11 },
};
uint32_t BppOf(DXGI_FORMAT f) { return f == DXGI_FORMAT_R16G16B16A16_FLOAT ? 8 : f == DXGI_FORMAT_R16_FLOAT ? 2 : f == DXGI_FORMAT_R8_UNORM ? 1 : 4; }
const char* kCompSlices[4] = { "rt.composite.gameMatch", "rt.composite.aFar", "rt.composite.added", "rt.composite.E" };

void Transition(ID3D12GraphicsCommandList* cl, ID3D12Resource* r, D3D12_RESOURCE_STATES a, D3D12_RESOURCE_STATES b)
{
    if (!r || a == b) return;
    D3D12_RESOURCE_BARRIER x = {}; x.Type = D3D12_RESOURCE_BARRIER_TYPE_TRANSITION; x.Transition.pResource = r;
    x.Transition.Subresource = D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES; x.Transition.StateBefore = a; x.Transition.StateAfter = b;
    cl->ResourceBarrier(1, &x);
}

int ReplayImpl(const std::wstring& capDir, const char* ovJson, const std::wstring& outDir, std::string& summary)
{
    std::string err;
    if (!G().d12 || !G().queue || !FrameRootSignature() || !FramePso(CAPK_COMPOSITE_CAP) || !FramePso(CAPK_SUN_APPLY)) { SetErr(RT_CAPERR_NOT_INIT, "replay: INIT has not run (no device / pipelines)"); return RT_CAPERR_NOT_INIT; }
    CapFile cf;
    if (!LoadCapture(capDir, cf, err)) { SetErr(RT_CAPERR_FORMAT, "replay: %s", err.c_str()); return RT_CAPERR_FORMAT; }
    if (cf.cropped) { SetErr(RT_CAPERR_CROPPED, "replay: the capture is cropped (replay needs full frames)"); return RT_CAPERR_CROPPED; }
    Ov ov;
    if (ovJson && *ovJson) {
        if (!JParse(ovJson, ov.root, err) || ov.root.t != JVal::OBJ) { SetErr(RT_CAPERR_BAD_PARAMS, "replay: overrides are not a JSON object (%s)", err.c_str()); return RT_CAPERR_BAD_PARAMS; }
    } else ov.root.t = JVal::OBJ;
    static const char* known[] = { "motion.flip_x", "motion.flip_y", "motion.scale", "motion.zero", "motion.zero_depth_delta", "motion.camera_only",
        "jitter.negate", "jitter.zero", "jitter.scale", "jitter.swap", "normals.renormalise", "normals.flip", "normals.space", "normals.roughness",
        "depth.positive", "albedo.non_encoded", "reset_every", "reset_frames", "reset_first", "zero", "neutral", "gi.clamp", "gi.scale_miss_sky",
        "gi.scale_hit_sky", "gi.scale_sun", "gi.scale_lamp", "inputs.freeze", "inputs.freeze_scalars", "frames", "composite",
        // diagnostic overrides for checking the denoiser inputs
        "rr.debug_view", "motion.source", "motion.jitter_delta", "motion.z.scale", "depth.sign", "jitter.units", "world.mirror_z", "normals.source",
        "rr.A_gi_ao.indirectDiffuse.input.scale", "rr.A_gi_ao.indirectDiffuse.input.clamp", "composite.ao_after_gamma", "composite.gamma",
        "composite.ao_strength", "composite.game_match", "composite.game_match_tint", "composite.hue_toe", "composite.ao_post",
        "checkerboard",   // emulate checkerboard GI on a full-resolution capture
        "dn.scale" };   // context A at a reduced resolution (DnScale)
    for (auto& kv : ov.root.o) {
        bool ok = false; for (const char* k : known) if (kv.first == k) ok = true;
        if (!kv.first.compare(0, 4, "ffx.") || !kv.first.compare(0, 10, "constants.")) ok = true;
        if (!ok) ov.unknown.push_back(kv.first);
    }
    if (!ov.unknown.empty()) { std::string u; for (auto& k : ov.unknown) u += k + " "; SetErr(RT_CAPERR_BAD_PARAMS, "replay: unknown override keys: %s", u.c_str()); return RT_CAPERR_BAD_PARAMS; }

    const uint32_t N = (uint32_t)cf.recs.size(), W = cf.w, H = cf.h, TW = cf.traceW;
    // "checkerboard": true on a full-resolution capture emulates "Checkerboard GI": context A is created with the
    // GI + AO checkerboard flags and gets half-width packed inputs, packed[x, y] = captured[2x + ((y & 1) ^ origin), y] with
    // origin = RR frameIndex & 1. Exact: the GI kernel seeds each ray by its full-resolution pixel, so the checkerboard kernel
    // traces exactly these samples at the traced pixels (trace_gi.hlsl RtCheckerPixel); the other half is simply not given.
    const bool cbEmu = ov.Bool("checkerboard") && TW == W;
    const uint32_t TWr = cbEmu ? (W + 1u) / 2u : TW;   // width of the traceW textures in this replay
    uint32_t f0 = 0, f1 = N - 1;
    if (const JVal* fr = ov.root.Get("frames")) if (fr->t == JVal::ARR && fr->a.size() == 2) { f0 = (uint32_t)std::max(0.0, fr->a[0].n); f1 = (uint32_t)std::min<double>(N - 1, fr->a[1].n); }
    if (f0 > f1) { SetErr(RT_CAPERR_BAD_PARAMS, "replay: empty frame range"); return RT_CAPERR_BAD_PARAMS; }
    if (!MkDirs(outDir)) { SetErr(RT_CAPERR_IO, "replay: cannot create %s", U8(outDir.c_str()).c_str()); return RT_CAPERR_IO; }

    // records with the ffx.* overrides (curConsts = the frame's constants, for "from_view")
    RtFrameConstants curConsts = cf.recs[f0].params.gpu;
    auto applyRr = [&](RrRecord& r, int ctx) {
        const char* pre = ctx ? "ffx.B_sun." : "ffx.A_gi_ao.";
        for (auto& kv : ov.root.o) {
            if (kv.first.compare(0, strlen(pre), pre)) continue;
            std::string path = kv.first.substr(strlen(pre));
            if (path == "skip") continue;
            if (path == "projection.flip_y") { if (EditScalar(kv.second, 0) != 0) for (int c4 = 0; c4 < 4; ++c4) r.projection[c4 * 4 + 1] = -r.projection[c4 * 4 + 1]; continue; }
            if (path == "cameraPositionDelta" && kv.second.t == JVal::STR && kv.second.s == "from_view") {
                // eye = -R^T t of the (column-major) world->view matrices; delta = previous eye - current eye
                const RtFrameConstants& gg = curConsts;
                float e0[3], e1[3];
                for (int i = 0; i < 3; ++i) {
                    e1[i] = -(gg.worldToView.m[i * 4 + 0] * gg.worldToView.m[12] + gg.worldToView.m[i * 4 + 1] * gg.worldToView.m[13] + gg.worldToView.m[i * 4 + 2] * gg.worldToView.m[14]);
                    e0[i] = -(gg.prevWorldToView.m[i * 4 + 0] * gg.prevWorldToView.m[12] + gg.prevWorldToView.m[i * 4 + 1] * gg.prevWorldToView.m[13] + gg.prevWorldToView.m[i * 4 + 2] * gg.prevWorldToView.m[14]);
                }
                for (int i = 0; i < 3; ++i) r.cameraDelta[i] = e0[i] - e1[i];
                continue;
            }
            if (!path.compare(0, 4, "key.")) {   // named keys: ffx.<ctx>.key.<FFX_API_CONFIGURE_DENOISER_KEY_ suffix>
                static const char* kn[8] = { "", "CROSS_BILATERAL_NORMAL_STRENGTH", "STABILITY_BIAS", "MAX_RADIANCE", "RADIANCE_CLIP_STD_K",
                                             "GAUSSIAN_KERNEL_RELAXATION", "DISOCCLUSION_THRESHOLD", "DEBUG_VIEW_LINEAR_DEPTH_BOUNDS" };
                int ki = 0; for (int i = 1; i < 8; ++i) if (path.substr(4) == kn[i]) ki = i;
                if (!ki) { ov.unknown.push_back(kv.first); continue; }
                path = "keyValue." + std::to_string(ki);
            }
            // vector fields take [x, y(, z)] or a {"mul"/"add"/"set"} applied to every component
            static const char* vecs[] = { "jitterOffsets", "motionVectorScale", "cameraPositionDelta", "dominantLight.direction", "dominantLight.emission" };
            bool vec = false;
            for (const char* vn : vecs) if (path == vn) {
                vec = true;
                const char* comp[3] = { ".x", ".y", ".z" };
                for (int i = 0; i < 3; ++i) {
                    float* fq; uint32_t* uq;
                    if (!RrField(r, path + comp[i], &fq, &uq) || !fq) continue;
                    if (kv.second.t == JVal::ARR) { if ((size_t)i < kv.second.a.size()) *fq = (float)kv.second.a[i].n; }
                    else *fq = (float)EditScalar(kv.second, *fq);
                }
            }
            if (vec) continue;
            float* fp; uint32_t* up;
            if (!RrField(r, path, &fp, &up)) { ov.unknown.push_back(kv.first); continue; }
            if (fp) *fp = (float)EditScalar(kv.second, *fp); else *up = (uint32_t)EditScalar(kv.second, *up);
        }
        // jitter edits (all contexts)
        if (ov.Bool("jitter.zero")) { r.jitter[0] = r.jitter[1] = 0; }
        if (const JVal* n = ov.root.Get("jitter.negate")) if (n->t == JVal::ARR && n->a.size() == 2) { if (n->a[0].b) r.jitter[0] = -r.jitter[0]; if (n->a[1].b) r.jitter[1] = -r.jitter[1]; }
        if (ov.Has("jitter.scale")) { const float s = (float)ov.Num("jitter.scale", 1); r.jitter[0] *= s; r.jitter[1] *= s; }
        if (ov.Bool("jitter.swap")) std::swap(r.jitter[0], r.jitter[1]);
        if (const JVal* ju = ov.root.Get("jitter.units")) if (ju->s == "pixels") { r.jitter[0] *= 0.5f * (float)W; r.jitter[1] *= -0.5f * (float)H; }
        if (ov.Bool("world.mirror_z")) {   // view x diag(1,1,-1,1): a right-handed world like Cauldron; delta.z negated (normals: in the guide)
            for (int i = 0; i < 4; ++i) r.view[2 * 4 + i] = -r.view[2 * 4 + i];
            r.cameraDelta[2] = -r.cameraDelta[2];
        }
        if (ctx == 0) if (const JVal* dvw = ov.root.Get("rr.debug_view")) {
            r.createFlags |= 1u;   // FFX_DENOISER_ENABLE_DEBUGGING
            if (dvw->t == JVal::NUM) { r.debugMode = 1; r.debugViewport = (uint32_t)dvw->n; }
            else if (!dvw->s.compare(0, 10, "fullscreen")) { r.debugMode = 1; r.debugViewport = (uint32_t)atoi(dvw->s.c_str() + (dvw->s.size() > 11 ? 11 : 10)); }
            else { r.debugMode = 0; r.debugViewport = 0; }
        }
        if (ov.Bool("albedo.non_encoded")) r.flags |= 2u;   // FFX_DENOISER_DISPATCH_NON_ENCODED_ALBEDO
    };
    const bool skipA = ov.Bool("ffx.A_gi_ao.skip"), skipB = ov.Bool("ffx.B_sun.skip");

    // contexts: create from the first frame that dispatched (with the overrides)
    RrRecord base[2] = {};
    bool haveCtx[2] = { false, false };
    for (int k = 0; k < 2; ++k)
        for (uint32_t i = f0; i <= f1; ++i) if (cf.recs[i].rr[k].valid) { base[k] = cf.recs[i].rr[k]; applyRr(base[k], k); haveCtx[k] = true; break; }
    const uint32_t cbSig = base[0].signals & (uint32_t)(FFX_DENOISER_SIGNAL_INDIRECT_DIFFUSE | FFX_DENOISER_SIGNAL_AMBIENT_OCCLUSION);
    if (cbEmu) base[0].cbSignals = cbSig;   // checkerboard emulation
    if (!ov.unknown.empty()) { std::string u; for (auto& k : ov.unknown) u += k + " "; SetErr(RT_CAPERR_BAD_PARAMS, "replay: unknown ffx override paths: %s", u.c_str()); return RT_CAPERR_BAD_PARAMS; }
    // "dn.scale" s < 1 -> context A created and dispatched at the low-res size (DnScale's replay set)
    uint32_t dnWl = 0, dnHl = 0;
    // Without the override, a capture whose context A was created below the render size (recorded with the reduced
    // denoiser resolution on) replays at that recorded size, so a low-res context never gets full-res inputs.
    const bool dnCapLo = !ov.Has("dn.scale") && haveCtx[0] && base[0].maxW > 0 && base[0].maxW < W;
    const float dnS = dnCapLo ? (float)((double)base[0].maxW / W) : (float)ov.Num("dn.scale", 1.0);
    // Also with checkerboard (emulated or a packed capture): CSDnDown takes the low-res GI / AO from the traced half and
    // context A is created without the checkerboard flag, exactly as the live frame does.
    const bool cbLayout = cbEmu || TW != W;
    const bool dnOn = haveCtx[0] && !skipA && DnScaleLoFor(W, H, 0u, dnS, dnWl, dnHl);
    const uint32_t recAW = base[0].maxW, recAH = base[0].maxH;
    if (dnOn) { base[0].maxW = dnWl; base[0].maxH = dnHl; base[0].cbSignals = 0; }
    if (dnCapLo) Log("replay: context A recorded at %ux%u (reduced denoiser resolution): replayed at %ux%u%s", recAW, recAH, dnWl, dnHl, dnOn ? "" : " FAILED");
    if (haveCtx[0] && !skipA && !RrReplayCreate(0, base[0])) { SetErr(RT_CAPERR_DEVICE, "replay: context A creation failed"); return RT_CAPERR_DEVICE; }
    if (haveCtx[1] && !skipB && !RrReplayCreate(1, base[1])) { RrReplayDestroy(); SetErr(RT_CAPERR_DEVICE, "replay: context B creation failed"); return RT_CAPERR_DEVICE; }

    // textures
    ComPtr<ID3D12Resource> tex[R_COUNT];
    D3D12_RESOURCE_STATES state[R_COUNT];
    for (int i = 0; i < R_COUNT; ++i) {
        const uint32_t tw = kR[i].traceW ? TWr : W;
        if (i == R_CAPARR) {
            D3D12_RESOURCE_DESC d = {}; d.Dimension = D3D12_RESOURCE_DIMENSION_TEXTURE2D; d.Width = W; d.Height = H; d.DepthOrArraySize = 4; d.MipLevels = 1;
            d.Format = kR[i].fmt; d.SampleDesc.Count = 1; d.Flags = D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS;
            D3D12_HEAP_PROPERTIES hp = {}; hp.Type = D3D12_HEAP_TYPE_DEFAULT;
            G().d12->CreateCommittedResource(&hp, D3D12_HEAP_FLAG_NONE, &d, D3D12_RESOURCE_STATE_COMMON, nullptr, IID_PPV_ARGS(&tex[i]));
        } else tex[i] = CreateTex(tw, H, kR[i].fmt, kR[i].uav, D3D12_RESOURCE_STATE_COMMON, kR[i].capName);
        state[i] = D3D12_RESOURCE_STATE_COMMON;
        if (!tex[i]) { RrReplayDestroy(); SetErr(RT_CAPERR_NO_MEMORY, "replay: texture %s failed", kR[i].capName); return RT_CAPERR_NO_MEMORY; }
    }
    // heap with Frame.cpp's table layout: SRV 0..kSrvCount-1, UAV kSrvCount.., scene after them (null); 1.4: t24 / t27 / u30 typed nulls
    ComPtr<ID3D12DescriptorHeap> heap;
    D3D12_DESCRIPTOR_HEAP_DESC hd = {}; hd.Type = D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV; hd.NumDescriptors = kSrvCount + kUavCount + kSceneSrvCount;
    hd.Flags = D3D12_DESCRIPTOR_HEAP_FLAG_SHADER_VISIBLE;
    if (FAILED(G().d12->CreateDescriptorHeap(&hd, IID_PPV_ARGS(&heap)))) { RrReplayDestroy(); SetErr(RT_CAPERR_DEVICE, "replay: descriptor heap failed"); return RT_CAPERR_DEVICE; }
    const UINT inc = G().d12->GetDescriptorHandleIncrementSize(D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV);
    auto cpuH = [&](UINT i) { D3D12_CPU_DESCRIPTOR_HANDLE h = heap->GetCPUDescriptorHandleForHeapStart(); h.ptr += (SIZE_T)i * inc; return h; };
    auto gpuH = [&](UINT i) { D3D12_GPU_DESCRIPTOR_HANDLE h = heap->GetGPUDescriptorHandleForHeapStart(); h.ptr += (UINT64)i * inc; return h; };
    for (UINT i = 0; i < kSrvCount + kSceneSrvCount; ++i) {
        const UINT at = i < kSrvCount ? i : kSrvCount + kUavCount + (i - kSrvCount);
        D3D12_SHADER_RESOURCE_VIEW_DESC d = {}; d.Shader4ComponentMapping = D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING;
        if (i == 16 || i == kSrvMaterialEmission || i == kSrvMaterialSpec || i >= kSrvCount) { d.Format = DXGI_FORMAT_UNKNOWN; d.ViewDimension = D3D12_SRV_DIMENSION_BUFFER; d.Buffer.NumElements = 1; d.Buffer.StructureByteStride = i == 16 ? 80 : 16; }   // t16 lights, t22 material emission, t24 material spec (1.4): structured
        else if (i == kSrvSkinPrevPos) { d.Format = DXGI_FORMAT_R32_TYPELESS; d.ViewDimension = D3D12_SRV_DIMENSION_BUFFER; d.Buffer.NumElements = 1; d.Buffer.Flags = D3D12_BUFFER_SRV_FLAG_RAW; }   // t27 (1.4): raw
        else { d.Format = DXGI_FORMAT_R8G8B8A8_UNORM; d.ViewDimension = D3D12_SRV_DIMENSION_TEXTURE2D; d.Texture2D.MipLevels = 1; }
        G().d12->CreateShaderResourceView(nullptr, &d, cpuH(at));
    }
    for (UINT i = 0; i < kUavCount; ++i) {
        D3D12_UNORDERED_ACCESS_VIEW_DESC d = {};
        if (i == 10 || i == 13 || i == kUavSunState) { d.Format = DXGI_FORMAT_R32_TYPELESS; d.ViewDimension = D3D12_UAV_DIMENSION_BUFFER; d.Buffer.NumElements = 1; d.Buffer.Flags = D3D12_BUFFER_UAV_FLAG_RAW; }
        else { d.Format = i == kUavSkinMotion ? DXGI_FORMAT_R16G16_FLOAT : DXGI_FORMAT_R8G8B8A8_UNORM; d.ViewDimension = D3D12_UAV_DIMENSION_TEXTURE2D; }   // u30 (1.4): RG16F
        G().d12->CreateUnorderedAccessView(nullptr, nullptr, &d, cpuH(kSrvCount + i));
    }
    for (int i = 0; i < R_COUNT; ++i) {
        if (kR[i].srv >= 0) {
            D3D12_SHADER_RESOURCE_VIEW_DESC d = {}; d.Shader4ComponentMapping = D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING;
            d.Format = kR[i].srvFmt; d.ViewDimension = D3D12_SRV_DIMENSION_TEXTURE2D; d.Texture2D.MipLevels = 1;
            G().d12->CreateShaderResourceView(tex[i].Get(), &d, cpuH((UINT)kR[i].srv));
        }
        if (kR[i].uavReg >= 0) {
            D3D12_UNORDERED_ACCESS_VIEW_DESC d = {}; d.Format = kR[i].srvFmt;
            if (i == R_CAPARR) { d.ViewDimension = D3D12_UAV_DIMENSION_TEXTURE2DARRAY; d.Texture2DArray.ArraySize = 4; }
            else d.ViewDimension = D3D12_UAV_DIMENSION_TEXTURE2D;
            G().d12->CreateUnorderedAccessView(tex[i].Get(), nullptr, &d, cpuH(kSrvCount + (UINT)kR[i].uavReg));
        }
    }
    if (dnOn) {   // the low-res set reads this replay's full-res guides / noisy inputs (no reflections in captures)
        const DnSources src = { tex[R_LIN].Get(), tex[R_MOT].Get(), tex[R_NRM].Get(), tex[R_DIF].Get(), tex[R_SPC].Get(), tex[R_GIN].Get(), tex[R_AON].Get(), nullptr };
        uint32_t a = 0, b = 0;
        if (!DnScaleReplayEnsure(W, H, dnS, src, a, b) || a != dnWl || b != dnHl) { RrReplayDestroy(); SetErr(RT_CAPERR_DEVICE, "replay: dn.scale set failed"); return RT_CAPERR_DEVICE; }
    }
    // upload (constants + every uploaded texture of one frame) and readback (outputs of one frame)
    struct Up { int r; uint64_t off; uint32_t pitch, w, h, bpp, cw; };   // cw = captured width (w = uploaded width)
    std::vector<Up> ups; uint64_t upBytes = 1024;
    const int upList[] = { R_DEPTH, R_GB0, R_GB1, R_GB2, R_INDOOR, R_COLOR, R_LIN, R_MOT, R_NRM, R_DIF, R_SPC, R_GIN, R_AON, R_SUNN, R_GID, R_AOD, R_SUND };
    for (int r : upList) {
        Up u; u.r = r; u.w = kR[r].traceW ? TWr : W; u.cw = kR[r].traceW ? TW : W; u.h = H; u.bpp = BppOf(kR[r].fmt);
        u.pitch = (uint32_t)AlignUp((uint64_t)u.w * u.bpp, 256); u.off = AlignUp(upBytes, 512); upBytes = u.off + (uint64_t)u.pitch * u.h; ups.push_back(u);
    }
    struct Rd { int r; uint32_t slice; const char* name; uint64_t off; uint32_t pitch, w, h, bpp; };
    std::vector<Rd> rds; uint64_t rdBytes = 0;
    auto addRd = [&](int r, uint32_t slice, const char* name) { Rd d; d.r = r; d.slice = slice; d.name = name; d.w = W; d.h = H; d.bpp = BppOf(kR[r].fmt);
        d.pitch = (uint32_t)AlignUp((uint64_t)d.w * d.bpp, 256); d.off = AlignUp(rdBytes, 512); rdBytes = d.off + (uint64_t)d.pitch * d.h; rds.push_back(d); };
    addRd(R_GID, 0, "rr.A_gi_ao.indirectDiffuse.output"); addRd(R_AOD, 0, "rr.A_gi_ao.ambientOcclusion.output");
    addRd(R_SUND, 0, "rr.B_sun.dominantLightVisibility.output"); addRd(R_DBG, 0, "rr.A_gi_ao.debugView.output");
    addRd(R_SUNAPPLY, 0, "rt.sunApply"); addRd(R_COLOR, 0, "out.final");
    for (uint32_t s = 0; s < 4; ++s) addRd(R_CAPARR, s, kCompSlices[s]);
    ComPtr<ID3D12Resource> up = CreateBuffer(upBytes, D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_STATE_GENERIC_READ, D3D12_RESOURCE_FLAG_NONE, "replay upload");
    ComPtr<ID3D12Resource> rd = CreateBuffer(rdBytes, D3D12_HEAP_TYPE_READBACK, D3D12_RESOURCE_STATE_COPY_DEST, D3D12_RESOURCE_FLAG_NONE, "replay readback");
    uint8_t* upPtr = nullptr;
    { D3D12_RANGE none = { 0, 0 }; if (!up || !rd || FAILED(up->Map(0, &none, (void**)&upPtr)) || !upPtr) { RrReplayDestroy(); SetErr(RT_CAPERR_NO_MEMORY, "replay: upload/readback buffers failed"); return RT_CAPERR_NO_MEMORY; } }

    const bool doComposite = !ov.Has("composite") || ov.Bool("composite", true);
    const int freezeF = ov.Has("inputs.freeze") ? (int)ov.Num("inputs.freeze", 0) : -1;
    const bool freezeScalars = ov.Bool("inputs.freeze_scalars");
    const int resetEvery = (int)ov.Num("reset_every", 0);
    const bool resetFirst = !ov.Has("reset_first") || ov.Bool("reset_first", true);
    std::vector<uint32_t> resetFrames;
    if (const JVal* rf = ov.root.Get("reset_frames")) for (auto& v : rf->a) resetFrames.push_back((uint32_t)v.n);
    auto inList = [&](const char* key, const char* name) { const JVal* l = ov.root.Get(key); if (!l) return false; for (auto& v : l->a) if (v.s == name) return true; return false; };
    const bool depthPositive = ov.Bool("depth.positive") || (ov.root.Get("depth.sign") && ov.root.Get("depth.sign")->s == "positive");
    const double giInScale = ov.Num("rr.A_gi_ao.indirectDiffuse.input.scale", 1.0);
    uint32_t compBits = 0;
    if (ov.Bool("composite.ao_after_gamma")) compBits |= 1u;
    if (ov.root.Get("composite.gamma") && ov.root.Get("composite.gamma")->s == "power") compBits |= 2u;
    const bool giRebuild = ov.Has("gi.clamp") || ov.Has("gi.scale_miss_sky") || ov.Has("gi.scale_hit_sky") || ov.Has("gi.scale_sun") || ov.Has("gi.scale_lamp");

    JOut rj; rj.Open(nullptr, '{');
    rj.Str("format", "toastrt-replay/1"); rj.Str("created_utc", NowUtc()); rj.Str("capture", U8(capDir.c_str()));
    if (cbEmu) { rj.B("checkerboard_emulated", true); rj.U("checkerboard_signals", cbSig); rj.U("trace_width", TWr); }
    { std::string raw; JWrite(raw, ov.root); rj.Raw("overrides", raw); }
    rj.Open("frames", '[');
    struct Fid { uint32_t frame; double rel[6]; bool have[6]; };
    std::vector<Fid> fid;
    const char* cmpNames[6] = { "rr.A_gi_ao.indirectDiffuse.output", "rr.A_gi_ao.ambientOcclusion.output", "rr.B_sun.dominantLightVisibility.output", "rt.sunApply", "out.final", "rr.A_gi_ao.debugView.output" };
    int rc = 0;
    std::vector<uint8_t> buf, buf2;
    const double t0 = ClockMs();
    for (uint32_t fi = f0; fi <= f1 && rc == 0; ++fi) {
        if ((cf.recs[fi].lists & 7u) != 7u) {   // a frame whose list C (or A/B) was not recorded: skipped, listed
            rj.Open(nullptr, '{'); rj.U("index", fi); rj.B("skipped_incomplete", true); rj.U("lists", cf.recs[fi].lists); rj.Close('}');
            continue;
        }
        const uint32_t src = freezeF >= 0 ? (uint32_t)std::min<int>(freezeF, (int)N - 1) : fi;
        FrameRec rec = cf.recs[(freezeScalars && freezeF >= 0) ? src : fi];
        RtFrameConstants g = rec.params.gpu;
        for (auto& kv : ov.root.o) {
            if (kv.first.compare(0, 10, "constants.")) continue;
            float* fp; uint32_t* upp;
            if (!ConstField(g, kv.first.substr(10), &fp, &upp)) { SetErr(RT_CAPERR_BAD_PARAMS, "replay: unknown constants field %s", kv.first.c_str()); rc = RT_CAPERR_BAD_PARAMS; break; }
            if (fp) *fp = (float)EditScalar(kv.second, *fp); else *upp = (uint32_t)EditScalar(kv.second, *upp);
        }
        if (rc) break;
        if (ov.Has("composite.ao_post")) { if (ov.Bool("composite.ao_post")) g.mode.x |= RT_CF_AO_POST; else g.mode.x &= ~RT_CF_AO_POST; }
        if (ov.Has("composite.hue_toe")) { if (ov.Bool("composite.hue_toe")) g.mode.x |= RT_CF_HUE_TOE; else g.mode.x &= ~RT_CF_HUE_TOE; }
        if (ov.Has("composite.ao_strength")) g.gi.z = (float)ov.Num("composite.ao_strength", g.gi.z);
        if (ov.Has("composite.game_match")) g.reserved1.x = (float)ov.Num("composite.game_match", g.reserved1.x);
        if (ov.Has("composite.game_match_tint")) g.reserved1.w = (float)ov.Num("composite.game_match_tint", g.reserved1.w);
        RrRecord rr[2] = { rec.rr[0], rec.rr[1] };
        uint32_t cbOrigin = 0;   // checkerboard origin of the emulation
        if (cbEmu && dnOn) {   // packed inputs, context A without the checkerboard flag (CSDnDown fills the low-res input)
            cbOrigin = rr[0].frameIndex & 1u;
            g.mode.x |= RT_CF_CHECKERBOARD; g.mode.z = cbOrigin;
        } else if (cbEmu) {
            cbOrigin = rr[0].frameIndex & 1u;
            rr[0].cbSignals = cbSig; rr[0].cbOriginGi = (cbSig & FFX_DENOISER_SIGNAL_INDIRECT_DIFFUSE) ? cbOrigin : 0u;
            rr[0].cbOriginAo = (cbSig & FFX_DENOISER_SIGNAL_AMBIENT_OCCLUSION) ? cbOrigin : 0u;
            g.mode.x |= RT_CF_CHECKERBOARD; g.mode.z = cbOrigin;   // the composite's noisy reads use the packed layout
        }
        curConsts = rec.params.gpu;
        if (freezeF >= 0 && !freezeScalars) { /* inputs from frame src, scalars from frame fi */ }
        for (int k = 0; k < 2; ++k) {
            applyRr(rr[k], k);
            const uint32_t rel = fi - f0;
            bool reset = (rel == 0 && resetFirst) || (resetEvery > 0 && rel % (uint32_t)resetEvery == 0);
            for (uint32_t x : resetFrames) if (x == fi) reset = true;
            if (reset) rr[k].flags |= 1u;   // FFX_DENOISER_DISPATCH_RESET
        }
        // CPU inputs
        memcpy(upPtr, &g, sizeof(g));
        memset(upPtr + RT_FRAME_EXT_CB_OFFSET, 0, 1024u - RT_FRAME_EXT_CB_OFFSET);   // 1.4 ext block: off in replays
        bool have[R_COUNT] = {};
        for (const Up& u : ups) {
            const char* nm = kR[u.r].capName;
            const bool isOut = u.r == R_GID || u.r == R_AOD || u.r == R_SUND;
            if (isOut) {   // only needed when that context does not dispatch: the captured output stands in
                const bool disp = (u.r == R_SUND) ? (rr[1].valid && haveCtx[1] && !skipB) : (rr[0].valid && haveCtx[0] && !skipA);
                if (disp) continue;
            }
            const TexInfo* ti = nullptr;
            const uint32_t from = isOut ? fi : src;
            if (!LoadTex(cf, from, nm, buf, &ti)) {
                if (u.r == R_COLOR || u.r == R_DEPTH || u.r == R_LIN) { SetErr(RT_CAPERR_FORMAT, "replay: frame %u has no %s", from, nm); rc = RT_CAPERR_FORMAT; break; }
                buf.assign((size_t)u.cw * u.h * u.bpp, 0);
            }
            const size_t px = (size_t)u.cw * u.h;   // the overrides below work on the captured layout
            // ---- overrides on the CPU copy ----
            if (u.r == R_MOT) {
                uint16_t* m = (uint16_t*)buf.data();
                const JVal* msrc = ov.root.Get("motion.source");
                if (ov.Bool("motion.camera_only") || (msrc && msrc->s == "recompute")) { std::vector<uint8_t> dep; if (LoadTex(cf, src, "in.depth", dep)) CameraMotion(g, dep, buf, W, H); }
                if (msrc && msrc->s == "game") {   // rg = -(the game's MV), b (depth delta) stays ours
                    std::vector<uint8_t> gm; const TexInfo* gi2 = nullptr;
                    if (!LoadTex(cf, src, "in.motion", gm, &gi2) || gi2->w != W || gi2->h != H) { SetErr(RT_CAPERR_FORMAT, "replay: motion.source game needs in.motion at render size (frame %u)", src); rc = RT_CAPERR_FORMAT; break; }
                    for (size_t i = 0; i < px; ++i) {
                        float gx = 0, gy = 0;
                        if (gi2->bpp == 4) { const uint16_t* q = (const uint16_t*)gm.data(); gx = HalfToF(q[i * 2]); gy = HalfToF(q[i * 2 + 1]); }
                        else if (gi2->bpp == 8 && gi2->name.size()) { const float* q = (const float*)gm.data(); gx = q[i * 2]; gy = q[i * 2 + 1]; }
                        m[i * 4] = FToHalf(-gx); m[i * 4 + 1] = FToHalf(-gy);
                    }
                }
                double sc[3] = { 1, 1, 1 };
                if (const JVal* s = ov.root.Get("motion.scale")) { if (s->t == JVal::NUM) sc[0] = sc[1] = sc[2] = s->n; else if (s->t == JVal::ARR && s->a.size() == 3) for (int k = 0; k < 3; ++k) sc[k] = s->a[k].n; }
                if (ov.Bool("motion.flip_x")) sc[0] = -sc[0];
                if (ov.Bool("motion.flip_y")) sc[1] = -sc[1];
                if (ov.Bool("motion.zero")) sc[0] = sc[1] = sc[2] = 0;
                if (ov.Bool("motion.zero_depth_delta")) sc[2] = 0;
                if (ov.Has("motion.z.scale")) sc[2] *= ov.Num("motion.z.scale", 1);
                // motion.jitter_delta s | [sx, sy]: mv += s x (this frame's jitter - the previous frame's) in UV (constants.jitter.zw
                // = pixel-space jitter; / W, / H): pixel-centre to pixel-centre motion for a denoiser that ignores jitterOffsets.
                if (const JVal* jd = ov.root.Get("motion.jitter_delta")) if (src > 0) {
                    double sxj = 0, syj = 0;
                    if (jd->t == JVal::NUM) sxj = syj = jd->n; else if (jd->t == JVal::ARR && jd->a.size() == 2) { sxj = jd->a[0].n; syj = jd->a[1].n; }
                    const RtFloat4& j1 = cf.recs[src].params.gpu.jitter; const RtFloat4& j0 = cf.recs[src - 1].params.gpu.jitter;
                    const float ax = (float)(sxj * (j1.z - j0.z) / W), ay = (float)(syj * (j1.w - j0.w) / H);
                    for (size_t i = 0; i < px; ++i) { m[i * 4] = FToHalf(HalfToF(m[i * 4]) * (float)sc[0] + ax); m[i * 4 + 1] = FToHalf(HalfToF(m[i * 4 + 1]) * (float)sc[1] + ay); }
                    sc[0] = sc[1] = 1;   // applied
                }
                if (depthPositive) sc[2] = -sc[2];
                if (sc[0] != 1 || sc[1] != 1 || sc[2] != 1)
                    for (size_t i = 0; i < px; ++i) for (int k = 0; k < 3; ++k) m[i * 4 + k] = FToHalf((float)(HalfToF(m[i * 4 + k]) * sc[k]));
            }
            if (u.r == R_LIN && depthPositive) { float* d = (float*)buf.data(); for (size_t i = 0; i < px; ++i) if (d[i] > -0.99e7f) d[i] = std::fabs(d[i]); }
            if (u.r == R_NRM) if (const JVal* ns = ov.root.Get("normals.source")) if (ns->s == "depth") {
                std::vector<uint8_t> dep;
                if (!LoadTex(cf, src, "in.depth", dep)) { SetErr(RT_CAPERR_FORMAT, "replay: normals.source depth needs in.depth"); rc = RT_CAPERR_FORMAT; break; }
                DepthNormals(g, dep, buf, W, H);
            }
            if (u.r == R_NRM && (ov.Bool("normals.renormalise") || ov.Bool("normals.flip") || ov.Has("normals.space") || ov.Has("normals.roughness") || ov.Bool("world.mirror_z"))) {
                uint32_t* p = (uint32_t*)buf.data();
                const bool toView = ov.root.Get("normals.space") && ov.root.Get("normals.space")->s == "view";
                const double rough = ov.Num("normals.roughness", -1);
                std::vector<uint8_t> dep; const bool haveDepth = LoadTex(cf, src, "rr.A_gi_ao.linearDepth", dep);
                for (size_t i = 0; i < px; ++i) {
                    if (haveDepth && ((const float*)dep.data())[i] <= -0.99e7f) continue;   // sky: zero guide
                    float c4[4]; Unpack1010102(p[i], c4);
                    float n[3]; OctDecode(c4[0], c4[1], n);
                    if (ov.Bool("normals.flip")) { n[0] = -n[0]; n[1] = -n[1]; n[2] = -n[2]; }
                    if (ov.Bool("world.mirror_z")) n[2] = -n[2];
                    if (toView) { const float* M = g.worldToView.m; float v[3]; for (int r = 0; r < 3; ++r) v[r] = M[0 * 4 + r] * n[0] + M[1 * 4 + r] * n[1] + M[2 * 4 + r] * n[2]; memcpy(n, v, 12); }
                    const float l = std::sqrt(n[0] * n[0] + n[1] * n[1] + n[2] * n[2]); if (l > 0) { n[0] /= l; n[1] /= l; n[2] /= l; }
                    OctEncode(n, c4[0], c4[1]);
                    if (rough >= 0) c4[2] = (float)rough;
                    p[i] = Pack1010102(c4);
                }
            }
            if ((u.r == R_DIF || u.r == R_SPC) && ov.Bool("albedo.non_encoded"))
                for (size_t i = 0; i < px; ++i) for (int k = 0; k < 3; ++k) { const float v = buf[i * 4 + k] / 255.0f; buf[i * 4 + k] = (uint8_t)std::lround(v * v * 255.0f); }
            if (u.r == R_GIN && giRebuild) {
                std::vector<uint8_t> parts[4]; bool okParts = true;
                const char* pn[4] = { "rt.gi.missSky", "rt.gi.hitSky", "rt.gi.sunAtHit", "rt.gi.lamps" };
                for (int k = 0; k < 4; ++k) okParts = okParts && LoadTex(cf, src, pn[k], parts[k]) && parts[k].size() == buf.size();
                if (!okParts) { SetErr(RT_CAPERR_FORMAT, "replay: gi.* overrides need rt.gi.* parts (frame %u)", src); rc = RT_CAPERR_FORMAT; break; }
                const double s[4] = { ov.Num("gi.scale_miss_sky", 1), ov.Num("gi.scale_hit_sky", 1), ov.Num("gi.scale_sun", 1), ov.Num("gi.scale_lamp", 1) };
                const double clampV = ov.Num("gi.clamp", g.gi2.z);
                uint16_t* o = (uint16_t*)buf.data();
                for (size_t i = 0; i < px; ++i) {
                    if (HalfToF(o[i * 4 + 3]) >= 65504.0f && HalfToF(o[i * 4]) == 0 && HalfToF(o[i * 4 + 1]) == 0 && HalfToF(o[i * 4 + 2]) == 0 &&
                        HalfToF(((uint16_t*)parts[0].data())[i * 4]) == 0) continue;   // untraced pixel (sky / far / padding)
                    for (int k = 0; k < 3; ++k) {
                        double v = 0; for (int q = 0; q < 4; ++q) v += s[q] * HalfToF(((uint16_t*)parts[q].data())[i * 4 + k]);
                        v = v < 0 ? 0 : v > clampV ? clampV : v;
                        o[i * 4 + k] = FToHalf((float)v);
                    }
                }
            }
            if (u.r == R_GIN && (giInScale != 1.0 || ov.Has("rr.A_gi_ao.indirectDiffuse.input.clamp"))) {
                const double cl = ov.Num("rr.A_gi_ao.indirectDiffuse.input.clamp", 1.0e30);
                uint16_t* o = (uint16_t*)buf.data();
                for (size_t i = 0; i < px; ++i) for (int k = 0; k < 3; ++k) { double v = HalfToF(o[i * 4 + k]); v = std::min(v, cl) * giInScale; o[i * 4 + k] = FToHalf((float)std::min(v, 65504.0)); }
            }
            if (inList("zero", nm)) std::fill(buf.begin(), buf.end(), 0);
            if (inList("neutral", nm)) {
                if (u.r == R_GIN) { uint16_t* o = (uint16_t*)buf.data(); for (size_t i = 0; i < px; ++i) { o[i * 4] = o[i * 4 + 1] = o[i * 4 + 2] = 0; o[i * 4 + 3] = FToHalf(65504.0f); } }
                else if (u.r == R_AON) std::fill(buf.begin(), buf.end(), 255);
                else if (u.r == R_SUNN) { uint16_t* o = (uint16_t*)buf.data(); for (size_t i = 0; i < px; ++i) o[i] = FToHalf(65504.0f); }
                else if (u.r == R_LIN) { float* d = (float*)buf.data(); for (size_t i = 0; i < px; ++i) d[i] = -1.0e7f; }
                else std::fill(buf.begin(), buf.end(), 0);
            }
            if (u.cw != u.w && buf.size() >= (size_t)u.cw * u.h * u.bpp) {   // pack the traced half (checkerboard emulation)
                buf2.resize((size_t)u.w * u.h * u.bpp);
                for (uint32_t y = 0; y < u.h; ++y)
                    for (uint32_t x = 0; x < u.w; ++x) {
                        const uint32_t sx = 2u * x + ((y & 1u) ^ cbOrigin);
                        uint8_t* d = buf2.data() + ((size_t)y * u.w + x) * u.bpp;
                        if (sx < u.cw) memcpy(d, buf.data() + ((size_t)y * u.cw + sx) * u.bpp, u.bpp);
                        else if (u.r == R_GIN) { uint16_t* o = (uint16_t*)d; o[0] = o[1] = o[2] = 0; o[3] = FToHalf(65504.0f); }   // padding column
                        else memset(d, 0xFF, u.bpp);                                                                              // AO 1
                    }
                buf.swap(buf2);
            }
            for (uint32_t y = 0; y < u.h; ++y) memcpy(upPtr + u.off + (uint64_t)y * u.pitch, buf.data() + (size_t)y * u.w * u.bpp, (size_t)u.w * u.bpp);
            have[u.r] = true;
        }
        if (rc) break;
        // GPU
        ID3D12GraphicsCommandList4* cl = OneShotBegin();
        if (!cl) { SetErr(RT_CAPERR_DEVICE, "replay: command list"); rc = RT_CAPERR_DEVICE; break; }
        const D3D12_RESOURCE_STATES NPSR = D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, UAVS = D3D12_RESOURCE_STATE_UNORDERED_ACCESS,
                                    CD = D3D12_RESOURCE_STATE_COPY_DEST, CS = D3D12_RESOURCE_STATE_COPY_SOURCE;
        for (const Up& u : ups) {
            if (!have[u.r]) continue;
            Transition(cl, tex[u.r].Get(), state[u.r], CD); state[u.r] = CD;
            D3D12_TEXTURE_COPY_LOCATION dst = {}, s = {};
            dst.pResource = tex[u.r].Get(); dst.Type = D3D12_TEXTURE_COPY_TYPE_SUBRESOURCE_INDEX;
            s.pResource = up.Get(); s.Type = D3D12_TEXTURE_COPY_TYPE_PLACED_FOOTPRINT; s.PlacedFootprint.Offset = u.off;
            s.PlacedFootprint.Footprint = { kR[u.r].fmt, u.w, u.h, 1, u.pitch };
            cl->CopyTextureRegion(&dst, 0, 0, 0, &s, nullptr);
        }
        for (int r = 0; r < R_COUNT; ++r) {
            const bool out = kR[r].uav;
            const D3D12_RESOURCE_STATES want = (out && !have[r]) ? UAVS : (r == R_COLOR ? UAVS : NPSR);
            Transition(cl, tex[r].Get(), state[r], want); state[r] = want;
        }
        DenoiserIo io = {};
        io.linearDepth = tex[R_LIN].Get(); io.motion = tex[R_MOT].Get(); io.normals = tex[R_NRM].Get(); io.diffuseAlbedo = tex[R_DIF].Get();
        io.specularAlbedo = tex[R_SPC].Get(); io.giIn = tex[R_GIN].Get(); io.giOut = tex[R_GID].Get(); io.aoIn = tex[R_AON].Get();
        io.aoOut = tex[R_AOD].Get(); io.sunIn = tex[R_SUNN].Get(); io.sunOut = tex[R_SUND].Get();
        bool dispA = false, dispB = false;
        if (rr[1].valid && haveCtx[1] && !skipB) { dispB = RrReplayDispatch(1, cl, rr[1], io, nullptr); if (!dispB) { rc = RT_CAPERR_DEVICE; } }
        DenoiserIo ioA = io;   // dn.scale -> the low-res guides / inputs, RR size Wl x Hl (outputs: top-left of the full-size ones)
        if (dnOn && rc == 0 && rr[0].valid) {
            // checkerboard layout -> the traced half of this frame (emulated: cbOrigin; a packed capture: its gMode.z)
            const int dnCb = cbLayout ? (int)((cbEmu ? cbOrigin : g.mode.z) & 1u) : -1;
            DnScaleReplayRecord(cl, false, dnCb); DnScaleReplayIo(ioA);
            rr[0].renderWidth = dnWl; rr[0].renderHeight = dnHl; rr[0].maxW = dnWl; rr[0].maxH = dnHl;
            rr[0].cbSignals = 0; rr[0].cbOriginGi = 0; rr[0].cbOriginAo = 0;
        }
        if (rc == 0 && rr[0].valid && haveCtx[0] && !skipA) { dispA = RrReplayDispatch(0, cl, rr[0], ioA, (base[0].createFlags & 1u) ? tex[R_DBG].Get() : nullptr); if (!dispA) rc = RT_CAPERR_DEVICE; }
        if (rc) { OneShotSubmitAndWait(); SetErr(rc, "replay: ffxDispatch failed in frame %u", fi); break; }
        if (giInScale != 1.0 && dispA) {   // undo the input scale on the denoised GI before the composite (CPU round trip)
            const Rd& g0 = rds[0]; const Up* ug = nullptr; for (const Up& u : ups) if (u.r == R_GID) ug = &u;
            Transition(cl, tex[R_GID].Get(), state[R_GID], CS); state[R_GID] = CS;
            D3D12_TEXTURE_COPY_LOCATION dst = {}, s0 = {};
            dst.pResource = rd.Get(); dst.Type = D3D12_TEXTURE_COPY_TYPE_PLACED_FOOTPRINT; dst.PlacedFootprint.Offset = g0.off;
            dst.PlacedFootprint.Footprint = { kR[R_GID].fmt, g0.w, g0.h, 1, g0.pitch };
            s0.pResource = tex[R_GID].Get(); s0.Type = D3D12_TEXTURE_COPY_TYPE_SUBRESOURCE_INDEX;
            cl->CopyTextureRegion(&dst, 0, 0, 0, &s0, nullptr);
            if (!OneShotSubmitAndWait(20000)) { SetErr(RT_CAPERR_DEVICE, "replay: GPU timeout (scale pass)"); rc = RT_CAPERR_DEVICE; break; }
            void* mm = nullptr; D3D12_RANGE all0 = { 0, (SIZE_T)rdBytes };
            if (FAILED(rd->Map(0, &all0, &mm)) || !mm) { rc = RT_CAPERR_DEVICE; break; }
            const float inv = (float)(1.0 / giInScale);
            for (uint32_t y = 0; y < g0.h; ++y) {
                const uint16_t* srow = (const uint16_t*)((const uint8_t*)mm + g0.off + (uint64_t)y * g0.pitch);
                uint16_t* drow = (uint16_t*)(upPtr + ug->off + (uint64_t)y * ug->pitch);
                for (uint32_t x = 0; x < g0.w; ++x) { for (int k = 0; k < 3; ++k) drow[x * 4 + k] = FToHalf(HalfToF(srow[x * 4 + k]) * inv); drow[x * 4 + 3] = srow[x * 4 + 3]; }
            }
            { D3D12_RANGE none = { 0, 0 }; rd->Unmap(0, &none); }
            cl = OneShotBegin();
            if (!cl) { rc = RT_CAPERR_DEVICE; break; }
            Transition(cl, tex[R_GID].Get(), CS, CD); state[R_GID] = CD;
            D3D12_TEXTURE_COPY_LOCATION d1 = {}, s1 = {};
            d1.pResource = tex[R_GID].Get(); d1.Type = D3D12_TEXTURE_COPY_TYPE_SUBRESOURCE_INDEX;
            s1.pResource = up.Get(); s1.Type = D3D12_TEXTURE_COPY_TYPE_PLACED_FOOTPRINT; s1.PlacedFootprint.Offset = ug->off;
            s1.PlacedFootprint.Footprint = { kR[R_GID].fmt, ug->w, ug->h, 1, ug->pitch };
            cl->CopyTextureRegion(&d1, 0, 0, 0, &s1, nullptr);
        }
        for (int r : { R_GID, R_AOD, R_SUND, R_DBG }) { Transition(cl, tex[r].Get(), state[r], NPSR); state[r] = NPSR; }
        Transition(cl, tex[R_SUNAPPLY].Get(), state[R_SUNAPPLY], UAVS); state[R_SUNAPPLY] = UAVS;
        Transition(cl, tex[R_CAPARR].Get(), state[R_CAPARR], UAVS); state[R_CAPARR] = UAVS;
        if (doComposite) {
            ID3D12DescriptorHeap* hs[] = { heap.Get() };
            cl->SetDescriptorHeaps(1, hs);
            cl->SetComputeRootSignature(FrameRootSignature());
            cl->SetComputeRootConstantBufferView(RP_FRAME_CBV, up->GetGPUVirtualAddress());
            cl->SetComputeRootShaderResourceView(RP_TLAS, 0);
            cl->SetComputeRootDescriptorTable(RP_SRV_TABLE, gpuH(0));
            cl->SetComputeRootDescriptorTable(RP_UAV_TABLE, gpuH(kSrvCount));
            cl->SetComputeRootDescriptorTable(RP_SCENE_TABLE, gpuH(kSrvCount + kUavCount));
            const uint32_t passSun[4] = { 2, 0, 0, 0 }, passComp[4] = { 4, 0, compBits, dnOn ? (dnWl | (dnHl << 16)) : 0u };   // w: low-res denoiser size (0 = full)
            cl->SetPipelineState(FramePso(CAPK_SUN_APPLY));
            cl->SetComputeRoot32BitConstants(RP_PASS_CONSTANTS, 4, passSun, 0);
            cl->Dispatch((W + 7) / 8, (H + 7) / 8, 1);
            cl->SetPipelineState(FramePso(CAPK_COMPOSITE_CAP));
            cl->SetComputeRoot32BitConstants(RP_PASS_CONSTANTS, 4, passComp, 0);
            cl->Dispatch((W + 7) / 8, (H + 7) / 8, 1);
        }
        for (const Rd& d : rds) { Transition(cl, tex[d.r].Get(), state[d.r], CS); state[d.r] = CS; }
        for (const Rd& d : rds) {
            D3D12_TEXTURE_COPY_LOCATION dst = {}, s = {};
            dst.pResource = rd.Get(); dst.Type = D3D12_TEXTURE_COPY_TYPE_PLACED_FOOTPRINT; dst.PlacedFootprint.Offset = d.off;
            dst.PlacedFootprint.Footprint = { kR[d.r].fmt, d.w, d.h, 1, d.pitch };
            s.pResource = tex[d.r].Get(); s.Type = D3D12_TEXTURE_COPY_TYPE_SUBRESOURCE_INDEX; s.SubresourceIndex = d.slice;
            cl->CopyTextureRegion(&dst, 0, 0, 0, &s, nullptr);
        }
        if (!OneShotSubmitAndWait(20000)) { SetErr(RT_CAPERR_DEVICE, "replay: GPU timeout in frame %u", fi); rc = RT_CAPERR_DEVICE; break; }
        // files + fidelity
        wchar_t sub[16]; swprintf(sub, 16, L"\\f%03u", fi);
        const std::wstring fdir = outDir + sub;
        MkDirs(fdir);
        void* m = nullptr; D3D12_RANGE all = { 0, (SIZE_T)rdBytes };
        if (FAILED(rd->Map(0, &all, &m)) || !m) { SetErr(RT_CAPERR_DEVICE, "replay: readback map"); rc = RT_CAPERR_DEVICE; break; }
        rj.Open(nullptr, '{'); rj.U("index", fi); rj.U("inputs_from", src); rj.B("dispatched_A", dispA); rj.B("dispatched_B", dispB);
        rj.U("flags_A", rr[0].flags); rj.U("flags_B", rr[1].flags);
        rj.Open("textures", '{');
        Fid fd = {}; fd.frame = fi;
        for (const Rd& d : rds) {
            if (d.r == R_DBG && !(dispA && (base[0].createFlags & 1u))) continue;   // rr.debug_view / ffx.A_gi_ao.createFlags 1
            if ((d.r == R_SUNAPPLY || d.r == R_COLOR || d.r == R_CAPARR) && !doComposite) continue;
            const size_t row = (size_t)d.w * d.bpp;
            buf.resize(row * d.h);
            for (uint32_t y = 0; y < d.h; ++y) memcpy(buf.data() + y * row, (const uint8_t*)m + d.off + (uint64_t)y * d.pitch, row);
            WriteFileAll(fdir + L"\\" + Wide(d.name) + L".raw", buf.data(), buf.size());
            rj.Open(d.name, '{');
            char file[160]; snprintf(file, sizeof(file), "f%03u/%s.raw", fi, d.name); rj.Str("file", file);
            rj.U("width", d.w); rj.U("height", d.h); rj.Str("format", FmtName(kR[d.r].fmt)); rj.U("bytes_per_pixel", d.bpp);
            for (int k = 0; k < 6; ++k) if (!strcmp(d.name, cmpNames[k])) {
                if (LoadTex(cf, fi, d.name, buf2)) {
                    const Diff df = Compare(buf, buf2, kR[d.r].fmt);
                    if (df.ok) { rj.Open("vs_capture", '{'); rj.Num("mean_abs", df.meanAbs); rj.Num("max_abs", df.maxAbs); rj.Num("rel_rmse", df.relRmse); rj.Close('}'); fd.rel[k] = df.relRmse; fd.have[k] = true; }
                }
            }
            rj.Close('}');
        }
        rj.Close('}'); rj.Close('}');
        fid.push_back(fd);
        { D3D12_RANGE none = { 0, 0 }; rd->Unmap(0, &none); }
    }
    rj.Close(']');
    // fidelity summary: per output, first frame from which every later frame has rel_rmse < 1 %
    rj.Open("fidelity", '{');
    char sumLine[1024]; size_t at = (size_t)snprintf(sumLine, sizeof(sumLine), "{\"replay\":\"%s\",\"rc\":%d", U8(outDir.c_str()).c_str(), rc);
    for (int k = 0; k < 5; ++k) {
        int from = -1; double worstAfter = 0, last = -1;
        for (size_t i = fid.size(); i-- > 0;) {
            if (!fid[i].have[k]) continue;
            if (fid[i].rel[k] < 0.01) { from = (int)fid[i].frame; if (fid[i].rel[k] > worstAfter) worstAfter = fid[i].rel[k]; }
            else break;
        }
        for (size_t i = fid.size(); i-- > 0;) if (fid[i].have[k]) { last = fid[i].rel[k]; break; }
        rj.Open(cmpNames[k], '{'); rj.Num("stable_below_1pct_from_frame", from); rj.Num("worst_rel_rmse_after", worstAfter); rj.Num("last_rel_rmse", last); rj.Close('}');
        if (at < sizeof(sumLine)) at += (size_t)snprintf(sumLine + at, sizeof(sumLine) - at, ",\"%s\":{\"from\":%d,\"last\":%.5g}", cmpNames[k], from, last);
    }
    rj.Close('}');
    rj.Num("seconds", (ClockMs() - t0) / 1000.0); rj.Num("rc", rc);
    rj.Close('}');
    if (at < sizeof(sumLine)) snprintf(sumLine + at, sizeof(sumLine) - at, "}");
    summary = sumLine;
    WriteFileAll(outDir + L"\\replay.json", rj.s.data(), rj.s.size());
    QuiesceGpu();
    RrReplayDestroy();
    DnScaleReplayRelease();
    { D3D12_RANGE none = { 0, 0 }; up->Unmap(0, &none); }
    Log("replay: %s -> %s: %u frames, rc %d, %.1f s; %s", U8(capDir.c_str()).c_str(), U8(outDir.c_str()).c_str(), f1 - f0 + 1, rc, (ClockMs() - t0) / 1000.0, summary.c_str());
    return rc;
}

struct ReplayCall { const wchar_t* cap; const char* ov; const wchar_t* out; int rc; std::string* sum; };
void ReplayBody(void* p) { ReplayCall& c = *(ReplayCall*)p; c.rc = ReplayImpl(c.cap, c.ov, c.out, *c.sum); }

} // namespace

// =================================================================================================================
// exports
extern "C" {

RT_API int32_t RtDebugCaptureArm(const wchar_t* dir, int32_t frames, int32_t cropX, int32_t cropY, int32_t cropW, int32_t cropH,
                                 uint32_t flags, const char* metaJson)
{
    if (!dir || !*dir) return RT_CAPERR_BAD_PARAMS;
    if (!G().d12) return RT_CAPERR_NOT_INIT;
    const int st = g_state.load();
    if (st == RT_CAPTURE_ALLOCATING || st == RT_CAPTURE_ARMED || st == RT_CAPTURE_RECORDING || st == RT_CAPTURE_WRITING) return RT_CAPERR_BUSY;
    if (g_worker.joinable()) g_worker.join();
    uint32_t w = 0, h = 0, tw = 0; bool dbg = false;
    if (!FrameCapGeometry(w, h, tw, dbg) || !w || !h) { SetErr(RT_CAPERR_NO_FRAME, "arm: no frame resources yet (no frame / PREWARM ran)"); return RT_CAPERR_NO_FRAME; }
    std::string meta;
    if (metaJson && *metaJson) {
        JVal v; std::string e;
        if (!JParse(metaJson, v, e) || v.t != JVal::OBJ) { SetErr(RT_CAPERR_BAD_PARAMS, "arm: metaJson is not a JSON object (%s)", e.c_str()); return RT_CAPERR_BAD_PARAMS; }
        meta = metaJson;
    }
    Cap& c = g_cap;
    {
        std::lock_guard<std::mutex> lk(g_mu);
        c = Cap();
        c.dir = dir; while (!c.dir.empty() && (c.dir.back() == L'\\' || c.dir.back() == L'/')) c.dir.pop_back();
        c.dirU8 = U8(c.dir.c_str()); c.meta = meta;
        c.requested = frames <= 0 ? 64u : (uint32_t)std::min(frames, 1000);   // 64 by default (enough for the denoiser history to settle), lowered to fit
        c.flags = flags; c.sets = (flags & 0xFFu) ? (flags & RT_CAP_SET_ALL) : RT_CAP_SET_ALL;
        c.w = w; c.h = h; c.traceW = tw; c.rrDebug = dbg;
        if (cropW > 0 && cropH > 0) {
            c.cropX = (uint32_t)std::max(0, std::min<int32_t>(cropX, (int32_t)w - 1)); c.cropY = (uint32_t)std::max(0, std::min<int32_t>(cropY, (int32_t)h - 1));
            c.cropW = std::min<uint32_t>((uint32_t)cropW, w - c.cropX); c.cropH = std::min<uint32_t>((uint32_t)cropH, h - c.cropY);
            c.cropped = !(c.cropX == 0 && c.cropY == 0 && c.cropW == w && c.cropH == h);
        } else { c.cropW = w; c.cropH = h; }
        BuildItems(c);
        void* gtp[kGameTex]; { std::lock_guard<std::mutex> lg(g_gameMu); for (int k = 0; k < kGameTex; ++k) gtp[k] = g_gameTex[k]; }
        for (int k = 0; k < kGameTex; ++k) {          // 0 in.motion (set IN); 1..4 post.* (set OUT)
            if (!gtp[k] || !(c.sets & (k == 0 ? RT_CAP_SET_IN : RT_CAP_SET_OUT))) continue;
            Cap::GameTex& g = c.gt[k];
            ComPtr<ID3D11Texture2D> t;
            if (SUCCEEDED(((IUnknown*)gtp[k])->QueryInterface(IID_PPV_ARGS(&t)))) {
                t->GetDesc(&g.desc);
                g.bpp = BppOfD11(g.desc.Format);
                if (g.bpp && g.desc.SampleDesc.Count == 1 && g.desc.Width && g.desc.Height) g.tex = t;
                else Log("capture: game texture %d format %d / %u samples not supported: no %s", k, (int)g.desc.Format, g.desc.SampleDesc.Count, kGameTexSpec[k].name);
                g.frames = k == 0 || (flags & RT_CAP_POST_ALL) ? 0u : (uint32_t)RT_CAP_POST_FRAMES;
            }
        }
    }
    if (!MkDirs(c.dir)) { SetErr(RT_CAPERR_IO, "arm: cannot create %s", c.dirU8.c_str()); return RT_CAPERR_IO; }
    // memory: at most half the available physical memory; disk: the files (+ 1 % slack)
    MEMORYSTATUSEX ms = {}; ms.dwLength = sizeof(ms);
    uint64_t memCap = GlobalMemoryStatusEx(&ms) ? ms.ullAvailPhys / 2 : 0;
    ULARGE_INTEGER freeB = {};
    const uint64_t diskCap = GetDiskFreeSpaceExW(c.dir.c_str(), &freeB, nullptr, nullptr) ? freeB.QuadPart / 101 * 100 : UINT64_MAX;
    uint64_t fileBytes = 0;
    for (const Item& it : c.items) if (it.aliasOf < 0) fileBytes += (uint64_t)it.cw * it.ch * kItems[it.spec].bpp;
    uint64_t mvBytes = 0, fixedBytes = 0;              // game textures on every frame / on the first n frames only (post.*)
    for (const Cap::GameTex& g : c.gt) if (g.tex) { if (g.frames) fixedBytes += g.Bytes() * std::min(g.frames, c.requested); else mvBytes += g.Bytes(); }
    fileBytes += mvBytes;
    const uint64_t perFrameMem = c.perFrame + 2 * mvBytes;   // readback + (D3D11 staging + host copy)
    memCap = memCap > 2 * fixedBytes ? memCap - 2 * fixedBytes : 0;
    const uint64_t diskCapF = diskCap > fixedBytes ? diskCap - fixedBytes : 0;
    c.filePerFrame = mvBytes;
    for (const Item& it : c.items) if (it.aliasOf < 0 && kItems[it.spec].src != SRC_RRDBG) c.filePerFrame += (uint64_t)it.cw * it.ch * kItems[it.spec].bpp;
    const uint32_t byMem = perFrameMem ? (uint32_t)std::min<uint64_t>(memCap / perFrameMem, 100000) : 0;
    const uint32_t byDisk = fileBytes ? (uint32_t)std::min<uint64_t>(diskCapF / fileBytes, 100000) : 0;
    const uint32_t minF = std::min<uint32_t>(24u, c.requested);
    uint32_t chosen = std::min(c.requested, std::min(byMem, byDisk));
    if (chosen < minF) {
        const bool disk = byDisk < byMem;
        SetErr(disk ? RT_CAPERR_NO_DISK : RT_CAPERR_NO_MEMORY, "arm: %u frames x %.1f MB do not fit (%s allows %u; min %u): use a crop or fewer sets",
               c.requested, c.perFrame / 1048576.0, disk ? "free disk" : "half of the available memory", disk ? byDisk : byMem, minF);
        return disk ? RT_CAPERR_NO_DISK : RT_CAPERR_NO_MEMORY;
    }
    c.frames = chosen;
    for (const Cap::GameTex& g : c.gt) if (g.tex && g.frames) c.fileFixed += g.Bytes() * std::min(g.frames, chosen);
    if (!g_wakeEv) g_wakeEv = CreateEventW(nullptr, FALSE, FALSE, nullptr);
    g_error.store(0); g_cancel.store(false); g_bytesWritten.store(0); g_recorded.store(0); g_complete.store(0);
    g_gpuMean.store(-1.0f); g_cpuMax.store(0); g_cpuMean.store(0);
    { std::lock_guard<std::mutex> lk(g_textMu); g_lastDir = c.dirU8; g_lastErr.clear(); }
    Log("capture: arm %s: %u of %u frames (memory allows %u, disk %u), %ux%u%s, sets 0x%x, flags 0x%x, %.1f MB/frame readback, %.1f MB/frame files, GI trace width %u",
        c.dirU8.c_str(), chosen, c.requested, byMem, byDisk, c.cropW, c.cropH, c.cropped ? " (crop)" : "", c.sets, flags,
        c.perFrame / 1048576.0, fileBytes / 1048576.0, c.traceW);
    g_state.store(RT_CAPTURE_ALLOCATING);
    try { g_worker = std::thread(WorkerMain); }
    catch (...) { g_state.store(RT_CAPTURE_FAILED); SetErr(RT_CAPERR_NO_MEMORY, "arm: worker thread failed"); return RT_CAPERR_NO_MEMORY; }
    return (int32_t)chosen;
}

RT_API int32_t RtDebugCaptureStatus(RtCaptureStatus* out)
{
    if (!out || out->structSize != sizeof(RtCaptureStatus)) return RT_CAPERR_BAD_PARAMS;
    RtCaptureStatus s = {};
    s.structSize = sizeof(s);
    s.state = g_state.load(); s.error = g_error.load();
    {
        std::lock_guard<std::mutex> lk(g_mu);
        s.framesRequested = g_cap.requested; s.framesChosen = g_cap.frames; s.width = g_cap.cropW; s.height = g_cap.cropH;
        s.mbPerFrame = (float)(g_cap.perFrame / 1048576.0);
        s.mbTotal = (float)((g_cap.exactKnown ? (double)g_cap.fileExact : (double)g_cap.filePerFrame * g_cap.frames + (double)g_cap.fileFixed) / 1048576.0);   // exact from WRITING on = mbWritten at DONE
    }
    s.framesRecorded = g_recorded.load(); s.framesComplete = g_complete.load();
    s.mbWritten = (float)(g_bytesWritten.load() / 1048576.0);
    s.cpuMsMax = g_cpuMax.load(); s.cpuMsMean = g_cpuMean.load(); s.gpuMsMean = g_gpuMean.load();
    *out = s;
    return s.state;
}

RT_API int32_t RtDebugCaptureCancel(void)
{
    const int st = g_state.load();
    g_cancel.store(true);
    int e = RT_CAPTURE_ARMED;
    if (g_state.compare_exchange_strong(e, RT_CAPTURE_CANCELLED)) g_capHot.store(0);   // never recorded: the worker frees
    e = RT_CAPTURE_ALLOCATING;
    g_state.compare_exchange_strong(e, RT_CAPTURE_CANCELLED);
    if (g_wakeEv) SetEvent(g_wakeEv);
    return st;
}

RT_API int32_t RtDebugCaptureFrameInfo(int32_t slot, uint32_t unityFrame, float timeS, float dtS)
{
    if (!CapHot()) return 0;
    std::lock_guard<std::mutex> lk(g_infoMu);
    SlotInfo& i = g_info[slot & (RT_RING - 1)];
    i.unityFrame = unityFrame; i.timeS = timeS; i.dtS = dtS; ++i.seq; if (!i.seq) i.seq = 1;
    return 0;
}

RT_API int32_t RtDebugCaptureGameTexture(int32_t which, void* tex11)
{
    if (which < 0 || which >= kGameTex) return RT_CAPERR_BAD_PARAMS;   // 1..3 = post.prism_in / _out / _adapt, 4 = post.scope_mask
    std::lock_guard<std::mutex> lk(g_gameMu);
    g_gameTex[which] = tex11;
    return 0;
}

RT_API int32_t RtDebugGetText(int32_t what, char* buf, int32_t cap)
{
    std::string s;
    { std::lock_guard<std::mutex> lk(g_textMu); s = what == 0 ? g_lastDir : what == 1 ? g_lastErr : what == 2 ? g_lastReplay : std::string(); }
    const int32_t len = (int32_t)s.size();
    if (!buf || cap <= 0) return len;
    const int32_t n = len < cap - 1 ? len : cap - 1;
    memcpy(buf, s.data(), (size_t)n); buf[n] = 0;
    return n;
}

RT_API int32_t RtDebugReplay(const wchar_t* captureDir, const char* overridesJson, const wchar_t* outDir)
{
    if (!captureDir || !*captureDir || !outDir || !*outDir) return RT_CAPERR_BAD_PARAMS;
    if (!Healthy()) return RT_CAPERR_NOT_INIT;
    const int st = g_state.load();
    if (st == RT_CAPTURE_ARMED || st == RT_CAPTURE_RECORDING) return RT_CAPERR_BUSY;
    std::string sum;
    ReplayCall c{captureDir, overridesJson, outDir, RT_CAPERR_DEVICE, &sum};
    if (!Guarded(&ReplayBody, &c)) return RT_CAPERR_DEVICE;
    { std::lock_guard<std::mutex> lk(g_textMu); g_lastReplay = sum; }
    return c.rc;
}

} // extern "C"
