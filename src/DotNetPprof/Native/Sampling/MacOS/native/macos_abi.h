// What the sampler uses of macOS, declared here so that it builds on any OS without Apple's SDK (which may not be
// copied). check_abi.c compares every size, offset and value with the SDK's own headers; CI runs it on a Mac.
#pragma once
#include <stdint.h>

typedef uint32_t dpp_port;   // mach_port_t, thread_t, task_t
typedef int32_t dpp_return;  // kern_return_t, 0 = KERN_SUCCESS

enum {
    DPP_THREAD_BASIC_INFO = 3,
    DPP_THREAD_IDENTIFIER_INFO = 4,
    DPP_THREAD_EXTENDED_INFO = 5,
    DPP_TH_STATE_RUNNING = 1,
    DPP_VM_REGION_BASIC_INFO_64 = 9,
    DPP_VM_PROT_READ = 1,
    DPP_THREAD_TIME_CONSTRAINT_POLICY = 2,
    DPP_SIG_BLOCK = 1,
    DPP_ARM_THREAD_STATE64 = 6,
    DPP_X86_THREAD_STATE64 = 4,
};

typedef struct { int32_t user_time[2], system_time[2], cpu_usage, policy, run_state, flags, suspend_count, sleep_time; } dpp_thread_basic_info;
typedef struct { uint64_t thread_id, thread_handle, dispatch_qaddr; } dpp_thread_identifier_info;
typedef struct {
    uint64_t user_time, system_time; // nanoseconds
    int32_t cpu_usage, policy, run_state, flags, sleep_time, curpri, priority, maxpriority;
    char name[64];
} dpp_thread_extended_info;
#pragma pack(push, 4)
typedef struct {
    int32_t protection, max_protection;
    uint32_t inheritance, shared, reserved;
    uint64_t offset;
    int32_t behavior;
    uint16_t user_wired_count;
} dpp_vm_region_basic_info_64;
#pragma pack(pop)
typedef struct { uint32_t period, computation, constraint; int32_t preemptible; } dpp_time_constraint_policy;
typedef struct { uint32_t numer, denom; } dpp_timebase;
typedef struct { uint64_t x[29], fp, lr, sp, pc; uint32_t cpsr, pad; } dpp_arm_thread_state64;
typedef struct { uint64_t rax, rbx, rcx, rdx, rdi, rsi, rbp, rsp, r8, r9, r10, r11, r12, r13, r14, r15, rip, rflags, cs, fs, gs; } dpp_x86_thread_state64;

#define DPP_COUNT(type, unit) ((uint32_t)(sizeof(type) / sizeof(unit)))

#ifndef DPP_CHECK_ABI
extern dpp_port mach_task_self_;
dpp_return task_threads(dpp_port task, dpp_port **threads, uint32_t *count);
dpp_return thread_info(dpp_port thread, uint32_t flavor, int32_t *info, uint32_t *count);
dpp_return thread_suspend(dpp_port thread);
dpp_return thread_resume(dpp_port thread);
dpp_return thread_get_state(dpp_port thread, int32_t flavor, uint32_t *state, uint32_t *count);
dpp_return thread_policy_set(dpp_port thread, uint32_t flavor, int32_t *policy, uint32_t count);
dpp_return mach_port_deallocate(dpp_port task, dpp_port name);
dpp_return vm_deallocate(dpp_port task, uintptr_t address, uintptr_t size);
dpp_return mach_vm_region(dpp_port task, uint64_t *address, uint64_t *size, int32_t flavor, int32_t *info, uint32_t *count, dpp_port *object);
dpp_return mach_vm_read_overwrite(dpp_port task, uint64_t address, uint64_t size, uint64_t data, uint64_t *out_size);
uint64_t mach_absolute_time(void);
dpp_return mach_wait_until(uint64_t deadline);
dpp_return mach_timebase_info(dpp_timebase *info);

typedef void *dpp_pthread;
int pthread_create(dpp_pthread *thread, const void *attributes, void *(*start)(void *), void *argument);
int pthread_join(dpp_pthread thread, void **result);
dpp_pthread pthread_self(void);
dpp_port pthread_mach_thread_np(dpp_pthread thread);
int pthread_setname_np(const char *name);
int pthread_sigmask(int how, const uint32_t *set, uint32_t *old);

void *calloc(uintptr_t count, uintptr_t size);
void *malloc(uintptr_t size);
void *realloc(void *memory, uintptr_t size);
void free(void *memory);
#endif
