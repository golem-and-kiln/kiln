/* Clean-room Wii U PowerPC Espresso memory map & address-space constants. */
#ifndef ESPRESSO_REGS_H
#define ESPRESSO_REGS_H

#include <stdint.h>

#define WIIU_CODE_BASE   0x02000000u
#define WIIU_MEM2_BASE   0x10000000u
#define WIIU_MEM2_END    0x50000000u
#define WIIU_FG_BASE     0xE0000000u
#define WIIU_MEM1_BASE   0xF4000000u
#define WIIU_MEM1_SIZE   0x02000000u
#define WIIU_RDRAM_MASK  0x7FFFFFFFu

#endif /* ESPRESSO_REGS_H */
