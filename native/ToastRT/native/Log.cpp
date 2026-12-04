// Log.cpp - log queue (RtNextLogLine), verbose switch, status (the first fatal status wins) and status text.
// Threads: Log/Fail are called from the render thread and the main thread; RtNextLogLine / RtGetStatus* from the main thread.
// Locks are timed (never block forever): a fault caught by the SEH guard can leave a lock held by the faulting frame
// (C++ destructors do not run), and the dispatcher's Fail(RT_STATUS_CRASHED) must still get through.
#include "RtInternal.h"
#include <atomic>
#include <chrono>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <deque>
#include <mutex>
#include <string>

namespace rt {
namespace n1 {   // private to the device module, shared by Device.cpp / Exports.cpp / Seh.cpp / Log.cpp (declared again where used)
bool DevicePresent();                       // Device.cpp: d12 exists and was not removed
void SetLogDetail(bool on);
bool LogDetail();
int32_t NextLogLine(char* buf, int32_t cap);
int32_t StatusText(char* buf, int32_t cap);
void SetInitDone(bool done);
void SetSoftStatus(int32_t s);              // non-fatal status (RT_STATUS_SCENE_FAILED); 0 clears
void ResetForReinit();                      // after SHUTDOWN: back to NOT_INIT unless fatal
const char* StatusName(int32_t s);
}

namespace {
constexpr size_t kMaxLines = 256;
constexpr size_t kMaxLine = 1024;

std::timed_mutex g_logMx;
std::deque<std::string> g_lines;
uint32_t g_dropped = 0;
std::atomic<bool> g_logDetail{false};

std::atomic<int32_t> g_fatal{0};            // first fatal status, 0 = none
std::atomic<int32_t> g_soft{0};             // RT_STATUS_SCENE_FAILED or 0
std::atomic<bool> g_initDone{false};
std::timed_mutex g_textMx;
char g_text[512] = "";

struct TimedLock {                          // try for up to ms; .ok tells whether we own it
    std::timed_mutex& m; bool ok;
    TimedLock(std::timed_mutex& mx, int ms) : m(mx), ok(mx.try_lock_for(std::chrono::milliseconds(ms))) {}
    ~TimedLock() { if (ok) m.unlock(); }
};

void Push(const char* msg)
{
    char line[kMaxLine];
    snprintf(line, sizeof(line), "[ToastRT] %s", msg);
    OutputDebugStringA(line);
    OutputDebugStringA("\n");
    TimedLock l(g_logMx, 50);
    if (!l.ok) return;                      // lock lost to a crashed frame: drop the line rather than hang
    if (g_lines.size() >= kMaxLines) { g_lines.pop_front(); ++g_dropped; }   // bounded: drop the oldest
    g_lines.emplace_back(line);
}

void VFormat(char* out, size_t cap, const char* fmt, va_list ap)
{
    int n = vsnprintf(out, cap, fmt ? fmt : "", ap);
    if (n < 0) snprintf(out, cap, "(bad log format)");
}
} // namespace

const char* n1::StatusName(int32_t s)
{
    switch (s) {
    case RT_STATUS_OK: return "OK";
    case RT_STATUS_NOT_INIT: return "NOT_INIT";
    case RT_STATUS_SCENE_FAILED: return "SCENE_FAILED";
    case RT_STATUS_FILES_MISSING: return "FILES_MISSING";
    case RT_STATUS_NO_DEVICE: return "NO_DEVICE";
    case RT_STATUS_NO_DXR11: return "NO_DXR11";
    case RT_STATUS_NO_SM66: return "NO_SM66";
    case RT_STATUS_NO_INTEROP: return "NO_INTEROP";
    case RT_STATUS_NO_RR: return "NO_RR";
    case RT_STATUS_PIPELINE_FAILED: return "PIPELINE_FAILED";
    case RT_STATUS_CONTEXT_FAILED: return "CONTEXT_FAILED";
    case RT_STATUS_DISPATCH_FAILED: return "DISPATCH_FAILED";
    case RT_STATUS_OUT_OF_MEMORY: return "OUT_OF_MEMORY";
    case RT_STATUS_DEVICE_LOST: return "DEVICE_LOST";
    case RT_STATUS_CRASHED: return "CRASHED";
    case RT_STATUS_BAD_PARAMS: return "BAD_PARAMS";
    default: return "UNKNOWN";
    }
}

void Log(const char* fmt, ...)
{
    char msg[kMaxLine - 16];
    va_list ap; va_start(ap, fmt); VFormat(msg, sizeof(msg), fmt, ap); va_end(ap);
    Push(msg);
}

void LogV(const char* fmt, ...)
{
    if (!g_logDetail.load(std::memory_order_relaxed)) return;
    char msg[kMaxLine - 16];
    va_list ap; va_start(ap, fmt); VFormat(msg, sizeof(msg), fmt, ap); va_end(ap);
    Push(msg);
}

void Fail(int32_t status, const char* fmt, ...)
{
    char msg[400];
    va_list ap; va_start(ap, fmt); VFormat(msg, sizeof(msg), fmt, ap); va_end(ap);
    if (status >= RT_STATUS_FATAL_FIRST) {
        int32_t expected = 0;
        if (!g_fatal.compare_exchange_strong(expected, status)) {
            LogV("later failure ignored (status already %s): %s: %s", n1::StatusName(expected), n1::StatusName(status), msg);
            return;
        }
        {
            TimedLock l(g_textMx, 50);
            if (l.ok) snprintf(g_text, sizeof(g_text), "%s (%d): %s", n1::StatusName(status), (int)status, msg);
        }
        Log("FATAL %s (%d): %s - ray tracing is off for this session", n1::StatusName(status), (int)status, msg);
        return;
    }
    // Non-fatal (RT_STATUS_SCENE_FAILED): shown until the next scene build / release clears it. Never hides a fatal.
    if (g_fatal.load() != 0) { LogV("non-fatal %s after a fatal status: %s", n1::StatusName(status), msg); return; }
    g_soft.store(status);
    {
        TimedLock l(g_textMx, 50);
        if (l.ok) snprintf(g_text, sizeof(g_text), "%s (%d): %s", n1::StatusName(status), (int)status, msg);
    }
    Log("%s (%d): %s", n1::StatusName(status), (int)status, msg);
}

int32_t Status()
{
    int32_t f = g_fatal.load();
    if (f) return f;
    if (!g_initDone.load()) return RT_STATUS_NOT_INIT;
    int32_t s = g_soft.load();
    return s ? s : RT_STATUS_OK;
}

bool Healthy()
{
    return Status() < RT_STATUS_FATAL_FIRST && n1::DevicePresent();
}

void n1::SetLogDetail(bool on) { g_logDetail.store(on); }
bool n1::LogDetail() { return g_logDetail.load(); }
void n1::SetInitDone(bool done) { g_initDone.store(done); }

void n1::SetSoftStatus(int32_t s)
{
    if (s == 0 && g_soft.exchange(0) != 0 && g_fatal.load() == 0) {
        TimedLock l(g_textMx, 50);
        if (l.ok) g_text[0] = 0;
    } else if (s) {
        g_soft.store(s);
    }
}

void n1::ResetForReinit()
{
    g_initDone.store(false);
    g_soft.store(0);
}

int32_t n1::NextLogLine(char* buf, int32_t cap)
{
    if (!buf || cap <= 1) return 0;
    std::string line;
    {
        TimedLock l(g_logMx, 20);
        if (!l.ok || (g_lines.empty() && !g_dropped)) { buf[0] = 0; return 0; }
        if (g_dropped) {                    // the reader learns once per burst that older lines were lost
            char d[96]; snprintf(d, sizeof(d), "[ToastRT] (log queue full: %u older lines dropped)", g_dropped);
            g_dropped = 0;
            line = d;
        } else {
            line.swap(g_lines.front());
            g_lines.pop_front();
        }
    }
    size_t n = line.size();
    if (n > (size_t)cap - 1) {
        n = (size_t)cap - 1;
        while (n > 0 && ((unsigned char)line[n] & 0xC0) == 0x80) --n;   // do not cut a UTF-8 sequence
    }
    memcpy(buf, line.data(), n);
    buf[n] = 0;
    return (int32_t)n;
}

int32_t n1::StatusText(char* buf, int32_t cap)
{
    if (!buf || cap <= 0) return 0;
    char tmp[512];
    tmp[0] = 0;
    {
        TimedLock l(g_textMx, 20);
        if (l.ok) memcpy(tmp, g_text, sizeof(tmp));
    }
    int32_t s = Status();
    if (!tmp[0] || s == RT_STATUS_OK || s == RT_STATUS_NOT_INIT) {
        if (s == RT_STATUS_OK) snprintf(tmp, sizeof(tmp), "OK");
        else if (s == RT_STATUS_NOT_INIT) snprintf(tmp, sizeof(tmp), "NOT_INIT (1): RtInit or the INIT render event has not run yet");
        else if (!tmp[0]) snprintf(tmp, sizeof(tmp), "%s (%d)", n1::StatusName(s), (int)s);
    }
    size_t n = strlen(tmp);
    if (n > (size_t)cap - 1) {
        n = (size_t)cap - 1;
        while (n > 0 && ((unsigned char)tmp[n] & 0xC0) == 0x80) --n;
    }
    memcpy(buf, tmp, n);
    buf[n] = 0;
    return (int32_t)n;
}

} // namespace rt
