/* Clean-room Cafe OS SDK forward declarations (coreinit / gx2 / vpad / sndcore2). */
#ifndef CAFE_SDK_H
#define CAFE_SDK_H

#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

typedef int32_t  CafeBool;
typedef uint32_t CafeTick;
typedef int64_t  CafeTime;

typedef struct CafeOSThread CafeOSThread;
typedef struct CafeOSMutex CafeOSMutex;
typedef struct CafeOSMessageQueue CafeOSMessageQueue;
typedef struct CafeGX2Surface CafeGX2Surface;
typedef struct CafeGX2ContextState CafeGX2ContextState;
typedef struct CafeVPADStatus CafeVPADStatus;

/* coreinit */
void     CafeOS_Report(const char *fmt, ...);
CafeTime CafeOS_GetTime(void);
CafeTick CafeOS_GetTick(void);
void     CafeOS_SleepTicks(int64_t ticks);
void     CafeOS_InitMutex(CafeOSMutex *mutex);
void     CafeOS_LockMutex(CafeOSMutex *mutex);
void     CafeOS_UnlockMutex(CafeOSMutex *mutex);

/* gx2 */
void CafeGX2_SwapScanBuffers(void);
void CafeGX2_Flush(void);
void CafeGX2_WaitForVsync(void);

/* vpad */
int32_t CafeVPAD_Read(int32_t chan, CafeVPADStatus *buffers, uint32_t count, int32_t *error);

/* sndcore2 */
int32_t CafeAX_IsInit(void);

#ifdef __cplusplus
}
#endif

#endif /* CAFE_SDK_H */
