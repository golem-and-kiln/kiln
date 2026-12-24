#!/usr/bin/env python3
"""
Cross-Console Semantic Bridge & Shadow-Run Oracle Generator (`semantic_bridge_gen.py`)
=====================================================================================
Generates clean, warning-free C99 ABI bridge shims (`semantic_bridge.h` + `semantic_bridge.c`)
connecting an untouched static-recompilation Truth Oracle (`N64Recomp` or `PS2Recomp`) to pure
Studio C99 semantic functions in `decomp/src/`.

When compiled with `-DVERIFY_SEMANTIC=1`, each bridge with `verify_mode` set to `shadow_pure`
or `shadow_struct` snapshots `inout` struct buffers + input registers, runs the untouched recomp
oracle, restores the snapshot, runs the semantic C function, and asserts/logs on any divergence.
"""
from __future__ import annotations

import argparse
import json
import sys
from pathlib import Path
from typing import Any


VALID_PLATFORMS = ("n64", "ps1", "ps2", "wiiu")
VALID_RETURNS = ("void", "s32", "u32", "f32", "ptr")
VALID_REG_KINDS = ("gpr", "fpr", "ptr")
VALID_VERIFY_MODES = ("shadow_pure", "shadow_struct", "trace_only", "skip")


def make_example_manifest(platform: str) -> dict[str, Any]:
    if platform == "n64":
        return {
            "platform": "n64",
            "headers": ["../include/common.h", "../include/door.h"],
            "float_epsilon": 0.0,
            "functions": [
                {
                    "name": "Door_Update",
                    "address": "0x8004A120",
                    "oracle_symbol": "recomp_func_8004A120",
                    "return_type": "s32",
                    "verify_mode": "shadow_struct",
                    "args": [
                        {
                            "name": "door",
                            "type": "DoorWork *",
                            "reg_kind": "ptr",
                            "struct_size": 128,
                            "inout": True,
                        },
                        {
                            "name": "room_id",
                            "type": "int32_t",
                            "reg_kind": "gpr",
                        },
                    ],
                },
                {
                    "name": "Math_NormalizeAngle",
                    "address": "0x80012340",
                    "oracle_symbol": "recomp_func_80012340",
                    "return_type": "f32",
                    "verify_mode": "shadow_pure",
                    "args": [
                        {
                            "name": "angle",
                            "type": "float",
                            "reg_kind": "fpr",
                        }
                    ],
                },
            ],
        }
    if platform == "ps1":
        return {
            "platform": "ps1",
            "headers": ["../include/common.h", "../include/camera.h"],
            "float_epsilon": 0.0,
            "functions": [
                {
                    "name": "Camera_StepYaw",
                    "address": "0x80034120",
                    "oracle_symbol": "oracle_func_80034120",
                    "return_type": "s32",
                    "verify_mode": "shadow_struct",
                    "args": [
                        {
                            "name": "camera",
                            "type": "CameraState *",
                            "reg_kind": "ptr",
                            "struct_size": 96,
                            "inout": True,
                        },
                        {
                            "name": "delta_yaw",
                            "type": "int32_t",
                            "reg_kind": "gpr",
                        },
                    ],
                }
            ],
        }
    if platform == "wiiu":
        return {
            "platform": "wiiu",
            "headers": ["../include/common.h", "../include/types/dt_wiiu_layouts.h"],
            "float_epsilon": 0.0,
            "functions": [
                {
                    "name": "Math_ClampUnit",
                    "address": "0x02001000",
                    "oracle_symbol": "sub_02001000",
                    "return_type": "f32",
                    "verify_mode": "shadow_pure",
                    "args": [
                        {
                            "name": "value",
                            "type": "float",
                            "reg_kind": "fpr",
                        }
                    ],
                },
            ],
        }
    return {
        "platform": "ps2",
        "headers": ["../include/common.h", "../include/entity.h"],
        "float_epsilon": 0.0,
        "functions": [
            {
                "name": "Entity_TickCooldown",
                "address": "0x00124560",
                "oracle_symbol": "sub_00124560",
                "return_type": "s32",
                "verify_mode": "shadow_struct",
                "args": [
                    {
                        "name": "entity",
                        "type": "EntityWork *",
                        "reg_kind": "ptr",
                        "struct_size": 256,
                        "inout": True,
                    },
                    {
                        "name": "delta_ticks",
                        "type": "int32_t",
                        "reg_kind": "gpr",
                    },
                ],
            },
            {
                "name": "Camera_ClampPitch",
                "address": "0x00108910",
                "oracle_symbol": "sub_00108910",
                "return_type": "f32",
                "verify_mode": "shadow_pure",
                "args": [
                    {
                        "name": "pitch",
                        "type": "float",
                        "reg_kind": "fpr",
                    }
                ],
            },
        ],
    }


def validate_manifest(data: dict[str, Any], cli_platform: str | None) -> tuple[str, dict[str, Any]]:
    platform = (cli_platform or data.get("platform") or "").lower()
    if platform not in VALID_PLATFORMS:
        raise ValueError(f"Unsupported or missing platform {platform!r}; expected one of {VALID_PLATFORMS}")
    funcs = data.get("functions")
    if not isinstance(funcs, list) or not funcs:
        raise ValueError("Manifest must contain a non-empty 'functions' list.")
    for idx, fn in enumerate(funcs):
        for req in ("name", "address", "oracle_symbol", "return_type"):
            if not fn.get(req):
                raise ValueError(f"Function entry #{idx} missing required field {req!r}")
        if fn["return_type"] not in VALID_RETURNS:
            raise ValueError(f"{fn['name']}: invalid return_type {fn['return_type']!r}")
        vmode = fn.get("verify_mode", "shadow_pure")
        if vmode not in VALID_VERIFY_MODES:
            raise ValueError(f"{fn['name']}: invalid verify_mode {vmode!r}")
        args = fn.get("args", [])
        if platform in ("ps2", "wiiu"):
            if len(args) > 24:
                raise ValueError(f"{fn['name']}: >24 {platform.upper()} args ({len(args)}) exceeds bridge stack limit")
        elif len(args) > 4:
            raise ValueError(f"{fn['name']}: >4 register args ({len(args)}) requires custom stack marshalling")
        for a_idx, arg in enumerate(args):
            if not arg.get("name") or not arg.get("type"):
                raise ValueError(f"{fn['name']} arg #{a_idx}: missing 'name' or 'type'")
            rk = arg.get("reg_kind", "gpr")
            if rk not in VALID_REG_KINDS:
                raise ValueError(f"{fn['name']} arg {arg['name']}: invalid reg_kind {rk!r}")
    return platform, data


def _c_ret_type(ret_kind: str) -> str:
    return {
        "void": "void",
        "s32": "int32_t",
        "u32": "uint32_t",
        "f32": "float",
        "ptr": "void *",
    }[ret_kind]


def _assign_registers(platform: str, args: list[dict[str, Any]]) -> list[dict[str, Any]]:
    """Map arguments to O32 (N64/PS1) or EABI (PS2) MIPS register slots."""
    out: list[dict[str, Any]] = []
    if platform == "n64":
        # N64 O32: leading floats use f12/f14, GPR/ptr use a0..a3 (4..7)
        gpr_idx = 4
        fpr_slots = [12, 14]
        fpr_used = 0
        leading_floats = True
        for arg in args:
            rk = arg.get("reg_kind", "gpr")
            if rk == "fpr" and leading_floats and fpr_used < len(fpr_slots):
                slot = fpr_slots[fpr_used]
                fpr_used += 1
                gpr_idx += 1
                reg_expr = f"ctx->f{slot}.fl"
            else:
                leading_floats = False
                if gpr_idx > 7:
                    raise ValueError(f"Exceeded 4 N64 argument registers at {arg['name']}")
                if rk == "fpr":
                    # Float passed in GPR slot when preceded by non-float
                    reg_expr = f"semantic_u32_to_f32((uint32_t)ctx->r{gpr_idx})"
                else:
                    reg_expr = f"ctx->r{gpr_idx}"
                gpr_idx += 1
            out.append({**arg, "reg_expr": reg_expr})
    elif platform == "ps1":
        # PS1 R3000A O32: $a0..$a3 = r[4..7] (no hardware FPU)
        gpr_idx = 4
        for arg in args:
            rk = arg.get("reg_kind", "gpr")
            if gpr_idx > 7:
                raise ValueError(f"Exceeded 4 PS1 argument registers at {arg['name']}")
            if rk == "fpr":
                reg_expr = f"semantic_u32_to_f32(ctx->r[{gpr_idx}])"
            else:
                reg_expr = f"ctx->r[{gpr_idx}]"
            gpr_idx += 1
            out.append({**arg, "reg_expr": reg_expr})
    elif platform == "wiiu":
        # Wii U PowerPC Espresso EABI: r3..r10 (8 GPR/ptr args), f1..f8 (8 FPR args),
        # stack overflow at r1 + 8 + stack_offset in 4-byte slots.
        gpr_idx = 3
        fpr_idx = 1
        stack_offset = 0
        for arg in args:
            rk = arg.get("reg_kind", "gpr")
            if rk == "fpr":
                if fpr_idx <= 8:
                    reg_expr = f"(float)ctx->f[{fpr_idx}]"
                    fpr_idx += 1
                else:
                    reg_expr = f"semantic_u32_to_f32(semantic_read_u32(rdram, ctx->r[1] + 8u + {stack_offset}u))"
                    stack_offset += 4
            else:
                if gpr_idx <= 10:
                    reg_expr = f"ctx->r[{gpr_idx}]"
                    gpr_idx += 1
                else:
                    reg_expr = f"semantic_read_u32(rdram, ctx->r[1] + 8u + {stack_offset}u)"
                    stack_offset += 4
            out.append({**arg, "reg_expr": reg_expr})
    else:
        # PS2 EABI64: separate GPR ($a0..$a3 = r[4..7], $t0..$t3 = r[8..11]) & FPR ($f12..$f19),
        # with overflow args pushed onto caller stack ($sp + 0, +8, +16, ... in 8-byte slots)
        gpr_idx = 4
        fpr_idx = 12
        stack_offset = 0
        for arg in args:
            rk = arg.get("reg_kind", "gpr")
            if rk == "fpr":
                if fpr_idx <= 19:
                    reg_expr = f"ctx->f[{fpr_idx}]"
                    fpr_idx += 1
                else:
                    reg_expr = f"semantic_u32_to_f32(semantic_read_u32(rdram, ctx->r[29].u32[0] + {stack_offset}u))"
                    stack_offset += 8
            else:
                if gpr_idx <= 11:
                    reg_expr = f"ctx->r[{gpr_idx}].u32[0]"
                    gpr_idx += 1
                else:
                    reg_expr = f"semantic_read_u32(rdram, ctx->r[29].u32[0] + {stack_offset}u)"
                    stack_offset += 8
            out.append({**arg, "reg_expr": reg_expr})
    return out


def generate_header(platform: str, manifest: dict[str, Any]) -> str:
    funcs = manifest["functions"]
    ptr_mask = (
        "0x1FFFFFFFu" if platform == "n64"
        else "0x001FFFFFu" if platform == "ps1"
        else "0x7FFFFFFFu" if platform == "wiiu"
        else "0x01FFFFFFu"
    )

    lines = [
        "/* Auto-generated by semantic_bridge_gen.py — DO NOT HAND-EDIT. */",
        "#ifndef SEMANTIC_BRIDGE_H",
        "#define SEMANTIC_BRIDGE_H",
        "",
        "#include <stdint.h>",
        "#include <stddef.h>",
        "",
        "#ifndef VERIFY_SEMANTIC",
        "#define VERIFY_SEMANTIC 0",
        "#endif",
        "",
        f"#define SEMANTIC_BRIDGE_PLATFORM_{platform.upper()} 1",
        f"#define SEMANTIC_RDRAM_MASK {ptr_mask}",
        "",
        "#ifdef __cplusplus",
        'extern "C" {',
        "#endif",
        "",
        "#ifndef SEMANTIC_BRIDGE_CUSTOM_CTX",
    ]
    if platform == "n64":
        lines.extend([
            "typedef union {",
            "    float fl;",
            "    double d;",
            "    uint32_t u32;",
            "    uint64_t u64;",
            "} SemanticFprSlot;",
            "",
            "typedef struct RecompCtx {",
            "    uint64_t r0, r1, r2, r3, r4, r5, r6, r7;",
            "    uint64_t r8, r9, r10, r11, r12, r13, r14, r15;",
            "    uint64_t r16, r17, r18, r19, r20, r21, r22, r23;",
            "    uint64_t r24, r25, r26, r27, r28, r29, r30, r31;",
            "    SemanticFprSlot f0, f2, f4, f6, f8, f10, f12, f14;",
            "    uint32_t pc;",
            "} RecompCtx;",
            "",
            "/* N64Recomp stores RDRAM byte-swizzled by 32-bit word (XOR 3 for bytes, XOR 2 for halfwords). */",
            "#define N64_MEM_B(rdram, vaddr) ((rdram)[((uint32_t)(vaddr) & SEMANTIC_RDRAM_MASK) ^ 3u])",
            "#define N64_MEM_H(rdram, vaddr) (*(uint16_t *)&(rdram)[((uint32_t)(vaddr) & SEMANTIC_RDRAM_MASK) ^ 2u])",
            "#define N64_MEM_W(rdram, vaddr) (*(uint32_t *)&(rdram)[(uint32_t)(vaddr) & SEMANTIC_RDRAM_MASK])",
        ])
    elif platform == "ps1":
        lines.extend([
            "typedef struct RecompCtx {",
            "    uint32_t r[32];",
            "    uint32_t pc;",
            "} RecompCtx;",
        ])
    elif platform == "wiiu":
        lines.extend([
            "typedef struct RecompCtx {",
            "    uint32_t r[32];",
            "    double   f[32];",
            "    uint32_t lr;",
            "    uint32_t ctr;",
            "    uint32_t cr;",
            "    uint32_t pc;",
            "} RecompCtx;",
        ])
    else:
        lines.extend([
            "typedef union {",
            "    uint64_t u64;",
            "    uint32_t u32[2];",
            "    int32_t  s32[2];",
            "} SemanticGprSlot;",
            "",
            "typedef struct RecompCtx {",
            "    SemanticGprSlot r[32];",
            "    float f[32];",
            "    uint32_t pc;",
            "} RecompCtx;",
        ])
    lines.extend([
        "#endif /* SEMANTIC_BRIDGE_CUSTOM_CTX */",
        "",
        "typedef struct SemanticMismatchInfo {",
        "    const char *func_name;",
        "    uint32_t    guest_addr;",
        "    const char *reason;",
        "    uint64_t    oracle_bits;",
        "    uint64_t    semantic_bits;",
        "    size_t      byte_offset;",
        "} SemanticMismatchInfo;",
        "",
        "extern int      g_semantic_verify_enabled;",
        "extern uint64_t g_semantic_verify_calls;",
        "extern uint64_t g_semantic_verify_mismatches;",
        "",
        "void SemanticVerify_OnMismatch(const SemanticMismatchInfo *info);",
        "int  SemanticVerify_WriteReport(const char *path);",
        "",
    ])

    extra_headers = manifest.get("headers", [])
    if extra_headers:
        lines.append("#if defined(SEMANTIC_BRIDGE_INCLUDE_HEADERS)")
        for hdr in extra_headers:
            lines.append(f'#include "{hdr}"')
        lines.extend(["#endif", ""])

    for fn in funcs:
        c_ret = _c_ret_type(fn["return_type"])
        args = fn.get("args", [])
        c_args = ", ".join(f"{a['type']} {a['name']}" for a in args) if args else "void"
        lines.append(f"/* Oracle & Semantic declarations for {fn['name']} ({fn['address']}) */")
        lines.append(f"void {fn['oracle_symbol']}(uint8_t *rdram, RecompCtx *ctx);")
        lines.append("#if !defined(SEMANTIC_BRIDGE_INCLUDE_HEADERS)")
        lines.append(f"{c_ret} {fn['name']}({c_args});")
        lines.append("#endif")
        lines.append(f"void bridge_{fn['name']}(uint8_t *rdram, RecompCtx *ctx);")
        lines.append("")

    lines.extend([
        "#ifdef __cplusplus",
        "}",
        "#endif",
        "",
        "#endif /* SEMANTIC_BRIDGE_H */",
        "",
    ])
    return "\n".join(lines)


def generate_source(platform: str, manifest: dict[str, Any]) -> str:
    funcs = manifest["functions"]
    float_eps = float(manifest.get("float_epsilon", 0.0))
    float_eps_lit = f"{float_eps:.8g}"
    if "." not in float_eps_lit and "e" not in float_eps_lit.lower():
        float_eps_lit += ".0"
    lines = [
        "/* Auto-generated by semantic_bridge_gen.py — DO NOT HAND-EDIT. */",
        '#include "semantic_bridge.h"',
        "#include <stdio.h>",
        "#include <stdlib.h>",
        "#include <string.h>",
        "#include <math.h>",
        "",
        "int      g_semantic_verify_enabled = 1;",
        "uint64_t g_semantic_verify_calls = 0u;",
        "uint64_t g_semantic_verify_mismatches = 0u;",
        "",
        "#if defined(__GNUC__) || defined(__clang__)",
        "#define SEMANTIC_MAYBE_UNUSED __attribute__((unused))",
        "#else",
        "#define SEMANTIC_MAYBE_UNUSED",
        "#endif",
        "",
        "SEMANTIC_MAYBE_UNUSED static inline float semantic_u32_to_f32(uint32_t bits) {",
        "    float val = 0.0f;",
        "    memcpy(&val, &bits, sizeof(val));",
        "    return val;",
        "}",
        "",
        "SEMANTIC_MAYBE_UNUSED static inline uint32_t semantic_f32_to_u32(float val) {",
        "    uint32_t bits = 0u;",
        "    memcpy(&bits, &val, sizeof(bits));",
        "    return bits;",
        "}",
        "",
        "SEMANTIC_MAYBE_UNUSED static inline uint32_t semantic_ptr_to_guest(const uint8_t *rdram, const void *ptr) {",
        "    if (ptr == NULL) {",
        "        return 0u;",
        "    }",
        "    return (uint32_t)((const uint8_t *)ptr - rdram);",
        "}",
        "",
        "SEMANTIC_MAYBE_UNUSED static inline uint32_t semantic_read_u32(const uint8_t *rdram, uint32_t vaddr) {",
        "    uint32_t v = 0u;",
        "    memcpy(&v, rdram + (vaddr & SEMANTIC_RDRAM_MASK), sizeof(v));",
        "    return v;",
        "}",
        "",
        "#if defined(__GNUC__) || defined(__clang__)",
        "__attribute__((weak))",
        "#endif",
        "void SemanticVerify_OnMismatch(const SemanticMismatchInfo *info) {",
        '    fprintf(stderr, "[VERIFY_SEMANTIC] MISMATCH %s (0x%08X): %s | oracle=0x%llX semantic=0x%llX offset=%zu\\n",',
        "            info->func_name, info->guest_addr, info->reason,",
        "            (unsigned long long)info->oracle_bits,",
        "            (unsigned long long)info->semantic_bits,",
        "            info->byte_offset);",
        "}",
        "",
        "int SemanticVerify_WriteReport(const char *path) {",
        "    FILE *fp = (path != NULL) ? fopen(path, \"w\") : NULL;",
        "    if (fp == NULL) {",
        "        return -1;",
        "    }",
        "    fprintf(fp, \"{\\n  \\\"shadow_calls\\\": %llu,\\n  \\\"shadow_mismatches\\\": %llu\\n}\\n\",",
        "            (unsigned long long)g_semantic_verify_calls,",
        "            (unsigned long long)g_semantic_verify_mismatches);",
        "    fclose(fp);",
        "    return 0;",
        "}",
        "",
        "#if VERIFY_SEMANTIC",
        "SEMANTIC_MAYBE_UNUSED static size_t semantic_find_first_diff(const uint8_t *a, const uint8_t *b, size_t n) {",
        "    for (size_t i = 0; i < n; ++i) {",
        "        if (a[i] != b[i]) {",
        "            return i;",
        "        }",
        "    }",
        "    return n;",
        "}",
        "",
        "SEMANTIC_MAYBE_UNUSED static int semantic_float_equal(float a, float b, float eps) {",
        "    if (semantic_f32_to_u32(a) == semantic_f32_to_u32(b)) {",
        "        return 1;",
        "    }",
        "    if (eps <= 0.0f) {",
        "        return 0;",
        "    }",
        "    return fabsf(a - b) <= eps;",
        "}",
        "#endif",
        "",
    ]

    for fn in funcs:
        name = fn["name"]
        addr = fn["address"]
        oracle = fn["oracle_symbol"]
        ret_kind = fn["return_type"]
        c_ret = _c_ret_type(ret_kind)
        vmode = fn.get("verify_mode", "shadow_pure")
        assigned = _assign_registers(platform, fn.get("args", []))

        lines.append(f"void bridge_{name}(uint8_t *rdram, RecompCtx *ctx) {{")
        lines.append("    (void)rdram;")

        # Decode arguments cleanly
        call_args: list[str] = []
        inout_structs: list[dict[str, Any]] = []
        for idx, arg in enumerate(assigned):
            aname = arg["name"]
            atype = arg["type"]
            rk = arg.get("reg_kind", "gpr")
            reg_expr = arg["reg_expr"]
            if rk == "ptr":
                lines.append(f"    uint32_t guest_ptr_{idx} = (uint32_t)({reg_expr});")
                lines.append(
                    f"    {atype} {aname} = (guest_ptr_{idx} != 0u) ? "
                    f"({atype})(rdram + (guest_ptr_{idx} & SEMANTIC_RDRAM_MASK)) : NULL;"
                )
                if arg.get("inout") and int(arg.get("struct_size", 0)) > 0:
                    inout_structs.append({**arg, "idx": idx})
            elif rk == "fpr":
                lines.append(f"    {atype} {aname} = ({atype})({reg_expr});")
            else:
                lines.append(f"    {atype} {aname} = ({atype})({reg_expr});")
            call_args.append(aname)

        call_expr = f"{name}({', '.join(call_args)})"

        # Verify block (shadow_pure / shadow_struct)
        use_shadow = vmode in ("shadow_pure", "shadow_struct")
        if use_shadow:
            lines.append("#if VERIFY_SEMANTIC")
            lines.append("    if (g_semantic_verify_enabled) {")
            lines.append("        g_semantic_verify_calls++;")
            lines.append("        RecompCtx saved_ctx = *ctx;")

            # Snapshot inout structs before oracle runs
            for st in inout_structs:
                sz = int(st["struct_size"])
                sidx = st["idx"]
                sname = st["name"]
                lines.append(f"        uint8_t *in_snap_{sidx} = NULL;")
                lines.append(f"        uint8_t *oracle_out_{sidx} = NULL;")
                lines.append(f"        if ({sname} != NULL) {{")
                lines.append(f"            in_snap_{sidx} = (uint8_t *)malloc({sz}u);")
                lines.append(f"            oracle_out_{sidx} = (uint8_t *)malloc({sz}u);")
                lines.append(f"            if (in_snap_{sidx} && oracle_out_{sidx}) {{")
                lines.append(f"                memcpy(in_snap_{sidx}, {sname}, {sz}u);")
                lines.append("            }")
                lines.append("        }")

            # Run oracle
            lines.append(f"        {oracle}(rdram, ctx);")

            # Capture oracle return
            if platform == "n64":
                if ret_kind == "f32":
                    lines.append("        float oracle_ret = ctx->f0.fl;")
                elif ret_kind in ("s32", "u32", "ptr"):
                    lines.append("        uint32_t oracle_ret_u32 = (uint32_t)ctx->r2;")
            elif platform == "ps1":
                if ret_kind == "f32":
                    lines.append("        float oracle_ret = semantic_u32_to_f32(ctx->r[2]);")
                elif ret_kind in ("s32", "u32", "ptr"):
                    lines.append("        uint32_t oracle_ret_u32 = ctx->r[2];")
            elif platform == "wiiu":
                if ret_kind == "f32":
                    lines.append("        float oracle_ret = (float)ctx->f[1];")
                elif ret_kind in ("s32", "u32", "ptr"):
                    lines.append("        uint32_t oracle_ret_u32 = ctx->r[3];")
            else:
                if ret_kind == "f32":
                    lines.append("        float oracle_ret = ctx->f[0];")
                elif ret_kind in ("s32", "u32", "ptr"):
                    lines.append("        uint32_t oracle_ret_u32 = ctx->r[2].u32[0];")

            # Save oracle struct outputs & restore input snapshot
            for st in inout_structs:
                sz = int(st["struct_size"])
                sidx = st["idx"]
                sname = st["name"]
                lines.append(f"        if ({sname} != NULL && in_snap_{sidx} && oracle_out_{sidx}) {{")
                lines.append(f"            memcpy(oracle_out_{sidx}, {sname}, {sz}u);")
                lines.append(f"            memcpy({sname}, in_snap_{sidx}, {sz}u);")
                lines.append("        }")
            lines.append("        *ctx = saved_ctx;")

            # Run semantic C function
            if ret_kind == "void":
                lines.append(f"        {call_expr};")
            else:
                lines.append(f"        {c_ret} sem_ret = {call_expr};")

            # Compare return value
            if ret_kind == "f32":
                lines.append(f"        if (!semantic_float_equal(oracle_ret, sem_ret, {float_eps_lit}f)) {{")
                lines.append("            g_semantic_verify_mismatches++;")
                lines.append("            SemanticMismatchInfo info = {")
                lines.append(f'                "{name}", (uint32_t){addr}u, "f32 return mismatch",')
                lines.append("                (uint64_t)semantic_f32_to_u32(oracle_ret),")
                lines.append("                (uint64_t)semantic_f32_to_u32(sem_ret), 0u")
                lines.append("            };")
                lines.append("            SemanticVerify_OnMismatch(&info);")
                lines.append("        }")
            elif ret_kind in ("s32", "u32"):
                lines.append("        if (oracle_ret_u32 != (uint32_t)sem_ret) {")
                lines.append("            g_semantic_verify_mismatches++;")
                lines.append("            SemanticMismatchInfo info = {")
                lines.append(f'                "{name}", (uint32_t){addr}u, "integer return mismatch",')
                lines.append("                (uint64_t)oracle_ret_u32, (uint64_t)(uint32_t)sem_ret, 0u")
                lines.append("            };")
                lines.append("            SemanticVerify_OnMismatch(&info);")
                lines.append("        }")
            elif ret_kind == "ptr":
                lines.append("        uint32_t sem_ret_u32 = semantic_ptr_to_guest(rdram, sem_ret);")
                lines.append("        if ((oracle_ret_u32 & SEMANTIC_RDRAM_MASK) != (sem_ret_u32 & SEMANTIC_RDRAM_MASK)) {")
                lines.append("            g_semantic_verify_mismatches++;")
                lines.append("            SemanticMismatchInfo info = {")
                lines.append(f'                "{name}", (uint32_t){addr}u, "pointer return mismatch",')
                lines.append("                (uint64_t)oracle_ret_u32, (uint64_t)sem_ret_u32, 0u")
                lines.append("            };")
                lines.append("            SemanticVerify_OnMismatch(&info);")
                lines.append("        }")

            # Compare inout structs
            for st in inout_structs:
                sz = int(st["struct_size"])
                sidx = st["idx"]
                sname = st["name"]
                lines.append(f"        if ({sname} != NULL && oracle_out_{sidx}) {{")
                lines.append(f"            size_t diff_off = semantic_find_first_diff(oracle_out_{sidx}, (const uint8_t *){sname}, {sz}u);")
                lines.append(f"            if (diff_off < {sz}u) {{")
                lines.append("                g_semantic_verify_mismatches++;")
                lines.append("                SemanticMismatchInfo info = {")
                lines.append(f'                    "{name}", (uint32_t){addr}u, "inout struct mismatch ({sname})",')
                lines.append(f"                    (uint64_t)oracle_out_{sidx}[diff_off], (uint64_t)((const uint8_t *){sname})[diff_off], diff_off")
                lines.append("                };")
                lines.append("                SemanticVerify_OnMismatch(&info);")
                lines.append("            }")
                lines.append("        }")
                lines.append(f"        free(in_snap_{sidx});")
                lines.append(f"        free(oracle_out_{sidx});")

            # Write semantic return back to ctx
            _emit_writeback(lines, platform, ret_kind, "sem_ret", indent="        ")
            lines.append("        return;")
            lines.append("    }")
            lines.append("#endif /* VERIFY_SEMANTIC */")

        # Normal execution path
        if ret_kind == "void":
            lines.append(f"    {call_expr};")
            if not assigned:
                lines.append("    (void)ctx;")
        else:
            lines.append(f"    {c_ret} ret = {call_expr};")
            _emit_writeback(lines, platform, ret_kind, "ret", indent="    ")

        lines.append("}")
        lines.append("")

    return "\n".join(lines)


def generate_harness(platform: str, manifest: dict[str, Any]) -> str:
    """Emit a C99 differential shadow runner (`main`) exercising all manifest bridges."""
    funcs = manifest["functions"]
    if platform == "ps2":
        rdram_bytes = "(32u * 1024u * 1024u)"
        scratch_base = "0x00200000u"
        sp_default = "0x01FFF000u"
    elif platform == "wiiu":
        rdram_bytes = "(64u * 1024u * 1024u)"
        scratch_base = "0x00200000u"
        sp_default = "0x03FFF000u"
    elif platform == "n64":
        rdram_bytes = "(8u * 1024u * 1024u)"
        scratch_base = "0x00100000u"
        sp_default = "0x807FF000u"
    else:
        rdram_bytes = "(2u * 1024u * 1024u)"
        scratch_base = "0x00100000u"
        sp_default = "0x801FFF00u"

    lines = [
        "/* Auto-generated Stage 4 differential shadow verification runner (`semantic_bridge_gen.py --emit-harness`). */",
        '#include "semantic_bridge.h"',
        "",
        "#include <stdio.h>",
        "#include <stdlib.h>",
        "#include <string.h>",
        "",
        f"#define HARNESS_RDRAM_BYTES {rdram_bytes}",
        f"#define HARNESS_SCRATCH_BASE {scratch_base}",
        "#define HARNESS_SCRATCH_STRIDE 0x1000u",
        f"#define HARNESS_SP_DEFAULT {sp_default}",
        "",
        "static uint32_t harness_prng(uint32_t *state) {",
        "    uint32_t x = *state;",
        "    x ^= x << 13;",
        "    x ^= x >> 17;",
        "    x ^= x << 5;",
        "    *state = x;",
        "    return x;",
        "}",
        "",
        "static void harness_seed_buffer(uint8_t *rdram, uint32_t guest_addr, uint32_t size, uint32_t *rng) {",
        "    uint32_t off;",
        "    for (off = 0u; off + 4u <= size; off += 4u) {",
        "        uint32_t v = harness_prng(rng);",
        "        memcpy(rdram + ((guest_addr + off) & SEMANTIC_RDRAM_MASK), &v, sizeof(v));",
        "    }",
        "}",
        "",
        "int main(int argc, char **argv) {",
        '    const char *report_path = (argc > 1 && argv[1] && argv[1][0]) ? argv[1] : "build/semantic_verify_report.json";',
        "    static const int32_t kIntVectors[8] = {0, 1, -1, 2, -5, 16, 255, 0x00010000};",
        "    static const float kFloatVectors[8] = {0.0f, -0.0f, 1.0f, -1.0f, 0.5f, -0.25f, 3.1415927f, 100.0f};",
        "    uint32_t rng = 0x2468ACE1u;",
        "    uint8_t *rdram = (uint8_t *)calloc(1u, HARNESS_RDRAM_BYTES);",
        "    if (rdram == NULL) {",
        '        fprintf(stderr, "[stage4_shadow] failed to allocate guest RDRAM\\n");',
        "        return 2;",
        "    }",
        "",
        "    g_semantic_verify_enabled = 1;",
        "    g_semantic_verify_calls = 0u;",
        "    g_semantic_verify_mismatches = 0u;",
        "    (void)kIntVectors;",
        "    (void)kFloatVectors;",
        "",
    ]

    for fn in funcs:
        vmode = fn.get("verify_mode", "shadow_pure")
        if vmode not in ("shadow_pure", "shadow_struct"):
            continue
        name = fn["name"]
        args = fn.get("args", [])
        lines.append(f"    /* Test 8 vectors for {name} ({fn['address']}) */")
        lines.append("    {")
        lines.append("        size_t vec;")
        lines.append("        for (vec = 0u; vec < 8u; ++vec) {")
        lines.append("            RecompCtx ctx;")
        lines.append("            memset(&ctx, 0, sizeof(ctx));")
        if platform == "ps2":
            lines.append("            ctx.r[29].u32[0] = HARNESS_SP_DEFAULT;")
        elif platform == "ps1":
            lines.append("            ctx.r[29] = HARNESS_SP_DEFAULT;")
        elif platform == "wiiu":
            lines.append("            ctx.r[1] = HARNESS_SP_DEFAULT;")
        else:
            lines.append("            ctx.r29 = (uint64_t)(int64_t)(int32_t)HARNESS_SP_DEFAULT;")

        gpr_idx = 3 if platform == "wiiu" else 4
        fpr_idx = 1 if platform == "wiiu" else 12
        fpr_slots_n64 = [12, 14]
        n64_fpr_used = 0
        leading_floats = True
        stack_off = 0
        ptr_buf_idx = 0

        for arg in args:
            rk = arg.get("reg_kind", "gpr")
            sz = max(64, int(arg.get("struct_size", 256) or 256))
            if platform == "n64":
                if rk == "fpr" and leading_floats and n64_fpr_used < 2:
                    slot = fpr_slots_n64[n64_fpr_used]
                    n64_fpr_used += 1
                    gpr_idx += 1
                    lines.append(f"            ctx.f{slot}.fl = kFloatVectors[(vec + {n64_fpr_used}u) & 7u];")
                else:
                    leading_floats = False
                    if rk == "ptr":
                        gaddr = f"(HARNESS_SCRATCH_BASE + ({ptr_buf_idx}u * HARNESS_SCRATCH_STRIDE))"
                        ptr_buf_idx += 1
                        lines.append(f"            harness_seed_buffer(rdram, {gaddr}, {sz}u, &rng);")
                        lines.append(f"            ctx.r{gpr_idx} = (uint64_t)(int64_t)(int32_t)(0x80000000u | {gaddr});")
                    elif rk == "fpr":
                        lines.append("            {")
                        lines.append("                uint32_t fb = 0u;")
                        lines.append("                float fv = kFloatVectors[vec & 7u];")
                        lines.append("                memcpy(&fb, &fv, sizeof(fb));")
                        lines.append(f"                ctx.r{gpr_idx} = (uint64_t)(int64_t)(int32_t)fb;")
                        lines.append("            }")
                    else:
                        lines.append(f"            ctx.r{gpr_idx} = (uint64_t)(int64_t)kIntVectors[(vec + {gpr_idx}u) & 7u];")
                    gpr_idx += 1
            elif platform == "ps1":
                if rk == "ptr":
                    gaddr = f"(HARNESS_SCRATCH_BASE + ({ptr_buf_idx}u * HARNESS_SCRATCH_STRIDE))"
                    ptr_buf_idx += 1
                    lines.append(f"            harness_seed_buffer(rdram, {gaddr}, {sz}u, &rng);")
                    lines.append(f"            ctx.r[{gpr_idx}] = 0x80000000u | {gaddr};")
                elif rk == "fpr":
                    lines.append("            {")
                    lines.append("                uint32_t fb = 0u;")
                    lines.append("                float fv = kFloatVectors[vec & 7u];")
                    lines.append("                memcpy(&fb, &fv, sizeof(fb));")
                    lines.append(f"                ctx.r[{gpr_idx}] = fb;")
                    lines.append("            }")
                else:
                    lines.append(f"            ctx.r[{gpr_idx}] = (uint32_t)kIntVectors[(vec + {gpr_idx}u) & 7u];")
                gpr_idx += 1
            elif platform == "wiiu":
                if rk == "fpr":
                    if fpr_idx <= 8:
                        lines.append(f"            ctx.f[{fpr_idx}] = (double)kFloatVectors[(vec + {fpr_idx}u) & 7u];")
                        fpr_idx += 1
                    else:
                        lines.append("            {")
                        lines.append("                uint32_t fb = 0u;")
                        lines.append("                float fv = kFloatVectors[vec & 7u];")
                        lines.append("                memcpy(&fb, &fv, sizeof(fb));")
                        lines.append(f"                memcpy(rdram + ((HARNESS_SP_DEFAULT + 8u + {stack_off}u) & SEMANTIC_RDRAM_MASK), &fb, sizeof(fb));")
                        lines.append("            }")
                        stack_off += 4
                elif rk == "ptr":
                    gaddr = f"(HARNESS_SCRATCH_BASE + ({ptr_buf_idx}u * HARNESS_SCRATCH_STRIDE))"
                    ptr_buf_idx += 1
                    lines.append(f"            harness_seed_buffer(rdram, {gaddr}, {sz}u, &rng);")
                    if gpr_idx <= 10:
                        lines.append(f"            ctx.r[{gpr_idx}] = {gaddr};")
                        gpr_idx += 1
                    else:
                        lines.append("            {")
                        lines.append(f"                uint32_t pv = {gaddr};")
                        lines.append(f"                memcpy(rdram + ((HARNESS_SP_DEFAULT + 8u + {stack_off}u) & SEMANTIC_RDRAM_MASK), &pv, sizeof(pv));")
                        lines.append("            }")
                        stack_off += 4
                else:
                    if gpr_idx <= 10:
                        lines.append(f"            ctx.r[{gpr_idx}] = (uint32_t)kIntVectors[(vec + {gpr_idx}u) & 7u];")
                        gpr_idx += 1
                    else:
                        lines.append("            {")
                        lines.append(f"                uint32_t iv = (uint32_t)kIntVectors[(vec + {stack_off}u) & 7u];")
                        lines.append(f"                memcpy(rdram + ((HARNESS_SP_DEFAULT + 8u + {stack_off}u) & SEMANTIC_RDRAM_MASK), &iv, sizeof(iv));")
                        lines.append("            }")
                        stack_off += 4
            else:
                if rk == "fpr":
                    if fpr_idx <= 19:
                        lines.append(f"            ctx.f[{fpr_idx}] = kFloatVectors[(vec + {fpr_idx}u) & 7u];")
                        fpr_idx += 1
                    else:
                        lines.append("            {")
                        lines.append("                uint32_t fb = 0u;")
                        lines.append("                float fv = kFloatVectors[vec & 7u];")
                        lines.append("                memcpy(&fb, &fv, sizeof(fb));")
                        lines.append(f"                memcpy(rdram + ((HARNESS_SP_DEFAULT + {stack_off}u) & SEMANTIC_RDRAM_MASK), &fb, sizeof(fb));")
                        lines.append("            }")
                        stack_off += 8
                elif rk == "ptr":
                    gaddr = f"(HARNESS_SCRATCH_BASE + ({ptr_buf_idx}u * HARNESS_SCRATCH_STRIDE))"
                    ptr_buf_idx += 1
                    lines.append(f"            harness_seed_buffer(rdram, {gaddr}, {sz}u, &rng);")
                    if gpr_idx <= 11:
                        lines.append(f"            ctx.r[{gpr_idx}].u64 = (uint64_t){gaddr};")
                        gpr_idx += 1
                    else:
                        lines.append("            {")
                        lines.append(f"                uint32_t pv = {gaddr};")
                        lines.append(f"                memcpy(rdram + ((HARNESS_SP_DEFAULT + {stack_off}u) & SEMANTIC_RDRAM_MASK), &pv, sizeof(pv));")
                        lines.append("            }")
                        stack_off += 8
                else:
                    if gpr_idx <= 11:
                        lines.append(f"            ctx.r[{gpr_idx}].u64 = (uint64_t)(int64_t)kIntVectors[(vec + {gpr_idx}u) & 7u];")
                        gpr_idx += 1
                    else:
                        lines.append("            {")
                        lines.append(f"                uint32_t iv = (uint32_t)kIntVectors[(vec + {stack_off}u) & 7u];")
                        lines.append(f"                memcpy(rdram + ((HARNESS_SP_DEFAULT + {stack_off}u) & SEMANTIC_RDRAM_MASK), &iv, sizeof(iv));")
                        lines.append("            }")
                        stack_off += 8

        if ptr_buf_idx == 0:
            lines.append("            (void)rng;")
        lines.append(f"            bridge_{name}(rdram, &ctx);")
        lines.append("        }")
        lines.append("    }")
        lines.append("")

    lines.extend([
        "    if (SemanticVerify_WriteReport(report_path) != 0) {",
        '        fprintf(stderr, "[stage4_shadow] warning: could not write report to %s\\n", report_path);',
        "    }",
        '    printf("[stage4_shadow] calls=%llu mismatches=%llu report=%s\\n",',
        "           (unsigned long long)g_semantic_verify_calls,",
        "           (unsigned long long)g_semantic_verify_mismatches,",
        "           report_path);",
        "    free(rdram);",
        "    return (g_semantic_verify_calls > 0u && g_semantic_verify_mismatches == 0u) ? 0 : 1;",
        "}",
        "",
    ])
    return "\n".join(lines)


def _emit_writeback(lines: list[str], platform: str, ret_kind: str, var_name: str, indent: str) -> None:
    if ret_kind == "void":
        return
    if platform == "n64":
        if ret_kind == "f32":
            lines.append(f"{indent}ctx->f0.fl = {var_name};")
        elif ret_kind == "s32":
            lines.append(f"{indent}ctx->r2 = (uint64_t)(int64_t){var_name};")
        elif ret_kind == "u32":
            lines.append(f"{indent}ctx->r2 = (uint64_t)(int64_t)(int32_t){var_name};")
        elif ret_kind == "ptr":
            lines.append(f"{indent}uint32_t ret_guest = semantic_ptr_to_guest(rdram, {var_name});")
            lines.append(f"{indent}ctx->r2 = (ret_guest != 0u) ? (uint64_t)(int64_t)(int32_t)(0x80000000u | ret_guest) : 0u;")
    elif platform == "ps1":
        if ret_kind == "f32":
            lines.append(f"{indent}ctx->r[2] = semantic_f32_to_u32({var_name});")
        elif ret_kind == "s32":
            lines.append(f"{indent}ctx->r[2] = (uint32_t)(int32_t){var_name};")
        elif ret_kind == "u32":
            lines.append(f"{indent}ctx->r[2] = (uint32_t){var_name};")
        elif ret_kind == "ptr":
            lines.append(f"{indent}uint32_t ret_guest = semantic_ptr_to_guest(rdram, {var_name});")
            lines.append(f"{indent}ctx->r[2] = (ret_guest != 0u) ? (0x80000000u | ret_guest) : 0u;")
    elif platform == "wiiu":
        if ret_kind == "f32":
            lines.append(f"{indent}ctx->f[1] = (double){var_name};")
        elif ret_kind == "s32":
            lines.append(f"{indent}ctx->r[3] = (uint32_t)(int32_t){var_name};")
        elif ret_kind == "u32":
            lines.append(f"{indent}ctx->r[3] = (uint32_t){var_name};")
        elif ret_kind == "ptr":
            lines.append(f"{indent}ctx->r[3] = semantic_ptr_to_guest(rdram, {var_name});")
    else:
        if ret_kind == "f32":
            lines.append(f"{indent}ctx->f[0] = {var_name};")
        elif ret_kind == "s32":
            lines.append(f"{indent}ctx->r[2].u64 = (uint64_t)(int64_t){var_name};")
        elif ret_kind == "u32":
            lines.append(f"{indent}ctx->r[2].u64 = (uint64_t){var_name};")
        elif ret_kind == "ptr":
            lines.append(f"{indent}ctx->r[2].u64 = (uint64_t)semantic_ptr_to_guest(rdram, {var_name});")


def main() -> int:
    parser = argparse.ArgumentParser(
        description="Generate pure-C99 ABI bridge shims + VERIFY_SEMANTIC shadow-run harness for N64 / PS1 / PS2."
    )
    parser.add_argument("--platform", choices=VALID_PLATFORMS, help="Target platform (n64, ps1, ps2, or wiiu)")
    parser.add_argument("--manifest", type=Path, help="Input overrides.json manifest")
    parser.add_argument("--out-dir", type=Path, help="Output directory for semantic_bridge.h/.c")
    parser.add_argument("--emit-harness", type=Path, help="Optional output path for Stage 4 standalone shadow harness C99 file")
    parser.add_argument("--init-example", type=Path, help="Write a starter example manifest JSON and exit")
    args = parser.parse_args()

    if args.init_example:
        plat = args.platform or "n64"
        args.init_example.parent.mkdir(parents=True, exist_ok=True)
        args.init_example.write_text(json.dumps(make_example_manifest(plat), indent=2) + "\n", encoding="utf-8")
        print(f"Wrote example {plat.upper()} manifest: {args.init_example}")
        return 0

    if not args.manifest or not args.out_dir:
        parser.error("Provide --manifest and --out-dir (or --init-example).")

    raw = json.loads(args.manifest.read_text(encoding="utf-8"))
    platform, manifest = validate_manifest(raw, args.platform)

    args.out_dir.mkdir(parents=True, exist_ok=True)
    hdr_path = args.out_dir / "semantic_bridge.h"
    src_path = args.out_dir / "semantic_bridge.c"
    hdr_path.write_text(generate_header(platform, manifest), encoding="utf-8")
    src_path.write_text(generate_source(platform, manifest), encoding="utf-8")

    harness_note = ""
    if args.emit_harness:
        args.emit_harness.parent.mkdir(parents=True, exist_ok=True)
        args.emit_harness.write_text(generate_harness(platform, manifest), encoding="utf-8")
        harness_note = f" , {args.emit_harness}"

    print(
        f"Generated {platform.upper()} semantic bridge ({len(manifest['functions'])} functions): "
        f"{hdr_path} , {src_path}{harness_note}"
    )
    return 0


if __name__ == "__main__":
    sys.exit(main())
