/* Clean-room common C99 primitive types & helpers for Wii U (PowerPC Espresso) semantic decompilation. */
#ifndef COMMON_H
#define COMMON_H

#include <stddef.h>
#include <stdint.h>

typedef uint8_t  u8;
typedef int8_t   s8;
typedef uint16_t u16;
typedef int16_t  s16;
typedef uint32_t u32;
typedef int32_t  s32;
typedef uint64_t u64;
typedef int64_t  s64;
typedef float    f32;
typedef double   f64;

#ifndef TRUE
#define TRUE 1
#endif

#ifndef FALSE
#define FALSE 0
#endif

#ifndef ARRAY_COUNT
#define ARRAY_COUNT(arr) ((s32)(sizeof(arr) / sizeof((arr)[0])))
#endif

#ifndef UNUSED
#define UNUSED(x) ((void)(x))
#endif

#endif /* COMMON_H */
