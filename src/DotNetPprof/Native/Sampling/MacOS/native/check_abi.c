// Not part of the library: compiled on a Mac by CI (scripts/build-native-macos.sh --check-abi), to compare macos_abi.h
// with the headers of Apple's SDK.
#include <mach/mach.h>
#include <mach/mach_time.h>
#include <mach/mach_vm.h>
#include <mach/thread_policy.h>
#include <pthread.h>
#include <signal.h>
#include <stddef.h>
#define DPP_CHECK_ABI
#include "macos_abi.h"

#define SAME(a, b) _Static_assert((a) == (b), #a " is not " #b)
#define FIELD(ours, field, theirs, their_field) SAME(offsetof(ours, field), offsetof(theirs, their_field)); \
    SAME(sizeof(((ours *)0)->field), sizeof(((theirs *)0)->their_field))

SAME(sizeof(dpp_port), sizeof(thread_t)); SAME(sizeof(dpp_return), sizeof(kern_return_t)); SAME(KERN_SUCCESS, 0);
SAME(DPP_THREAD_IDENTIFIER_INFO, THREAD_IDENTIFIER_INFO); SAME(DPP_THREAD_EXTENDED_INFO, THREAD_EXTENDED_INFO);
SAME(DPP_TH_STATE_RUNNING, TH_STATE_RUNNING); SAME(DPP_VM_REGION_BASIC_INFO_64, VM_REGION_BASIC_INFO_64);
SAME(DPP_VM_PROT_READ, VM_PROT_READ); SAME(DPP_THREAD_TIME_CONSTRAINT_POLICY, THREAD_TIME_CONSTRAINT_POLICY);
SAME(DPP_SIG_BLOCK, SIG_BLOCK); SAME(sizeof(sigset_t), 4); SAME(sizeof(pthread_t), 8);

SAME(DPP_THREAD_BASIC_INFO, THREAD_BASIC_INFO); SAME(DPP_COUNT(dpp_thread_basic_info, int32_t), THREAD_BASIC_INFO_COUNT);
FIELD(dpp_thread_basic_info, suspend_count, thread_basic_info_data_t, suspend_count);
SAME(DPP_COUNT(dpp_thread_identifier_info, int32_t), THREAD_IDENTIFIER_INFO_COUNT);
FIELD(dpp_thread_identifier_info, thread_id, thread_identifier_info_data_t, thread_id);
SAME(DPP_COUNT(dpp_thread_extended_info, int32_t), THREAD_EXTENDED_INFO_COUNT);
FIELD(dpp_thread_extended_info, user_time, thread_extended_info_data_t, pth_user_time);
FIELD(dpp_thread_extended_info, system_time, thread_extended_info_data_t, pth_system_time);
FIELD(dpp_thread_extended_info, run_state, thread_extended_info_data_t, pth_run_state);
FIELD(dpp_thread_extended_info, name, thread_extended_info_data_t, pth_name);
SAME(DPP_COUNT(dpp_vm_region_basic_info_64, int32_t), VM_REGION_BASIC_INFO_COUNT_64);
FIELD(dpp_vm_region_basic_info_64, protection, vm_region_basic_info_data_64_t, protection);
SAME(DPP_COUNT(dpp_time_constraint_policy, int32_t), THREAD_TIME_CONSTRAINT_POLICY_COUNT);
FIELD(dpp_time_constraint_policy, period, thread_time_constraint_policy_data_t, period);
FIELD(dpp_time_constraint_policy, computation, thread_time_constraint_policy_data_t, computation);
FIELD(dpp_time_constraint_policy, constraint, thread_time_constraint_policy_data_t, constraint);
FIELD(dpp_time_constraint_policy, preemptible, thread_time_constraint_policy_data_t, preemptible);
FIELD(dpp_timebase, numer, mach_timebase_info_data_t, numer);
FIELD(dpp_timebase, denom, mach_timebase_info_data_t, denom);
#if defined(__arm64__)
SAME(DPP_ARM_THREAD_STATE64, ARM_THREAD_STATE64); SAME(DPP_COUNT(dpp_arm_thread_state64, uint32_t), ARM_THREAD_STATE64_COUNT);
FIELD(dpp_arm_thread_state64, fp, arm_thread_state64_t, __fp); FIELD(dpp_arm_thread_state64, lr, arm_thread_state64_t, __lr);
FIELD(dpp_arm_thread_state64, sp, arm_thread_state64_t, __sp); FIELD(dpp_arm_thread_state64, pc, arm_thread_state64_t, __pc);
#else
SAME(DPP_X86_THREAD_STATE64, x86_THREAD_STATE64); SAME(DPP_COUNT(dpp_x86_thread_state64, uint32_t), x86_THREAD_STATE64_COUNT);
FIELD(dpp_x86_thread_state64, rbp, x86_thread_state64_t, __rbp); FIELD(dpp_x86_thread_state64, rsp, x86_thread_state64_t, __rsp);
FIELD(dpp_x86_thread_state64, rip, x86_thread_state64_t, __rip);
#endif
// The functions: a call with our types compiles only if the parameters have the same sizes.
SAME(sizeof(mach_vm_address_t), 8); SAME(sizeof(mach_vm_size_t), 8); SAME(sizeof(vm_address_t), sizeof(uintptr_t));
SAME(sizeof(thread_flavor_t), 4); SAME(sizeof(mach_msg_type_number_t), 4); SAME(sizeof(thread_state_flavor_t), 4); SAME(sizeof(vm_region_flavor_t), 4);

int main(void) { return 0; }
