/* seh_guard_x64.S - MSVC-style __try/__except(EXCEPTION_EXECUTE_HANDLER) for GCC/MinGW-w64, x86-64 only.
 *
 *   extern "C" int SehGuardCall(void (*fn)(int), int arg);   // 0 = fn returned, 1 = a hardware/SEH exception was caught
 *
 * GCC has no __try/__except, and clang's x86_64-w64-mingw32 target ACCEPTS the syntax but silently emits a C++ (gxx)
 * handler that does NOT catch access violations (verified under Wine: unhandled page fault). This stub builds the
 * exact frame MSVC would emit: a scope table handled by __C_specific_handler (msvcrt.dll / ntdll), so the OS unwinds
 * back here and we return 1. Frames between (fn and its callees) are unwound by RtlUnwind; their GCC SEH unwind
 * info is honoured.
 */
        .text
        .p2align 4
        .globl  SehGuardFilterAll
        .def    SehGuardFilterAll; .scl 2; .type 32; .endef
/* LONG filter(EXCEPTION_POINTERS*, void* EstablisherFrame) -> EXCEPTION_EXECUTE_HANDLER (1). Leaf: no unwind info. */
SehGuardFilterAll:
        movl    $1, %eax
        ret

        .p2align 4
        .globl  SehGuardCall
        .def    SehGuardCall; .scl 2; .type 32; .endef
        .seh_proc SehGuardCall
SehGuardCall:
        subq    $40, %rsp               /* 32 bytes shadow space + 8 to realign rsp to 16 */
        .seh_stackalloc 40
        .seh_endprologue
        movq    %rcx, %rax              /* fn  */
        movl    %edx, %ecx              /* arg -> first parameter */
.Lseh_begin:
        callq   *%rax
        nop                             /* keeps the return address inside [begin, end) */
.Lseh_end:
        xorl    %eax, %eax
        addq    $40, %rsp
        ret
.Lseh_target:                           /* __C_specific_handler unwinds to here after the filter says EXECUTE_HANDLER */
        movl    $1, %eax
        addq    $40, %rsp
        ret
        .seh_handler __C_specific_handler, @except
        .seh_handlerdata
        .long   1                                                   /* scope count */
        .rva    .Lseh_begin, .Lseh_end, SehGuardFilterAll, .Lseh_target /* Begin, End, Filter, JumpTarget */
        .text
        .seh_endproc
