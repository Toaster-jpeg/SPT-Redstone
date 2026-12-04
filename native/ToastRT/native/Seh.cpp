// Seh.cpp - Guarded(): runs a function under a structured-exception (SEH) guard (seh_guard_x64.S, linked by build/build.sh).
// GCC has no __try/__except (and clang-mingw silently drops them), so they must not be used here.
// SehGuardCall only forwards an int, so the (fn, ctx) pair travels through a thread-local frame pointer (nesting-safe).
#include "RtInternal.h"

extern "C" int SehGuardCall(void (*fn)(int), int arg);   // 0 = returned, 1 = an SEH exception was caught

namespace rt {
namespace {
struct GuardFrame {
    GuardedFn fn;
    void* ctx;
    bool cxxException;
};
thread_local GuardFrame* t_frame = nullptr;

void Trampoline(int)
{
    GuardFrame* f = t_frame;
    if (!f || !f->fn) return;
    // A C++ exception would also be caught by the SEH frame (its filter accepts every code), but catching it here keeps
    // the unwind inside C++ (destructors run) and lets us name it.
    try { f->fn(f->ctx); } catch (...) { f->cxxException = true; }
}
} // namespace

bool Guarded(GuardedFn fn, void* ctx)
{
    GuardFrame frame{fn, ctx, false};
    GuardFrame* prev = t_frame;
    t_frame = &frame;
    int caught = SehGuardCall(Trampoline, 0);
    t_frame = prev;
    if (caught) {
        Fail(RT_STATUS_CRASHED, "SEH exception (access violation or similar) caught in a render event body");
        return false;
    }
    if (frame.cxxException) {
        // libgcc's SEH personality may also hand a foreign (hardware) exception to catch(...): same outcome.
        Fail(RT_STATUS_CRASHED, "exception caught in a render event body (C++ or SEH via catch(...))");
        return false;
    }
    return true;
}

} // namespace rt
