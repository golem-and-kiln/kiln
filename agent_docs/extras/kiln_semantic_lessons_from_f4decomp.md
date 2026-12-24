# Kiln Semantic Decompilation — Lessons Extrapolated from Fallout 4 Decomp Standards

> **Source Reference:** [fallout4_decomp_standards_2026-12-23.1.md](fallout4_decomp_standards_2026-12-23.1.md) (`version 2026-12-23.1`, archived verbatim).
>
> **Status:** **Adopted into Kiln (`standards 2026-12-24.1`)** — all recommended non-byte-matching upgrades below are wired into [semantic_verify.py](../../toolchain/bundled/golem-semantic-scripts/semantic_verify.py), [audit_all_decomps.py](../../toolchain/bundled/golem-semantic-scripts/audit_all_decomps.py), [SEMANTIC_WORKFLOW.md](../SEMANTIC_WORKFLOW.md), and [AGENTS.md](../../AGENTS.md). Kiln remains **100% Semantic-Only** (no byte-for-byte matching).

---

## 1. Core Thesis

The Fallout 4 decomp team's headline philosophy translates directly to Kiln:

| Fallout 4 (Byte-Matching) | Kiln (Semantic-Only) |
| :--- | :--- |
| **"Matching the bytes is not enough."** | **"Compiling & passing shadow checks is not enough."** |
| Bytes decide whether code is *right*; standards decide whether it is *acceptable*. | `recomp/` shadow-runs decide whether behavior is *right*; semantic/readability/hygiene rules decide whether the C99 is *acceptable*. |
| `refuse` vs. `flag` (counted debt) | Hard verifier failure (`--strict`) vs. honest tracked debt (`TODO` fields, `Partial`, `trace_only` overrides, not-yet-shared types). |

A huge insight from their changelog (`250,000+` functions integrated) is **how disciplined governance prevents multi-agent / batch entropy** without resorting to fragile heuristics. Most of their highest-value engineering rules have nothing to do with byte-matching — they are about **shared type truth, symbol bijection, provenance, clean comments, regression re-checks, and honest debt tracking**.

---

## 2. Rule-by-Rule Audit (`Q1`–`Q14` → Kiln Status & Action)

| F4 Rule | F4 Mode | What Kiln Already Does | Action for Kiln Semantic Pipeline |
| :--- | :--- | :--- | :--- |
| **Q1 · No codegen steering** (`volatile` locals, `#pragma optimize`, `noinline` hacks) | `REFUSE` | Bans `goto-emulation`, `ptr-box-wrapper`, and `dead-store-suppression`; does not explicitly scan for spurious `volatile` / `#pragma` / `noinline` in `src/game/`. | **Adapt:** Keep `src/game/` free of spurious `volatile`, `#pragma optimize`, and compiler-steering hacks. Restrict `volatile` strictly to `include/hw/` MMIO register definitions or proven interrupt/DMA/hardware-polled flags (with a factual comment citing why). |
| **Q2 · No assembly** (inline asm / hand-written `.asm` outside `third_party/`) | `REFUSE` | Semantic pipeline emits C99 only; no explicit lint blocking `__asm` / `asm(...)` in `src/game/`. | **Adopt / Reinforce:** Keep `src/game/` 100% pure portable C99. Isolate any unavoidable console HW/VU0/GTE/RSP intrinsics behind `include/hw/` or `include/sdk/` HAL headers. |
| **Q3 · No decompiler leftovers** (`undefined1/2/4/8`, `CONCAT`/`SUB`/`ZEXT`, `param_N`, `uVar`, `local_10`, `in_EAX`, Geiger-1 `argument1`/`value1`, ordinary-English allowlist) | `REFUSE` | `semantic_verify.py` enforces `m2c-name`, `ptr-box-wrapper`, `auto-func-name`, `unresolved-unk`, and `dead-store-suppression` (catches `uVar\d+`, `param_\d+`, `local_10`, `saved_val_2`, etc.). | **Enhance:** Add Ghidra/Hex-Rays leftovers not yet covered: `undefined1/2/4/8`, `CONCAT*`, `SUB*`, `ZEXT*`, `SEXT*`, `in_[A-Z0-9]+` register inputs, and Geiger-1 renamer shapes (`argument\d+`, `value\d+` paired with raw offset casts). Preserve F4's **ordinary-English allowlist** lesson so real names like `local_face` or `in_out_count` never trigger false positives. |
| **Q4 · Fields by name** (no `*(int*)((char*)this + 0x48)` on known shared types) | `REFUSE` | `semantic_verify.py` enforces `offset-cast` and `ptr-box-wrapper`, and `AGENTS.md` enforces 32-bit guest layout headers (`guest_layout_gen.py`) with `_Static_assert(offsetof(...))`. | **Enhance:** Keep hard-refusing raw offset casts in `src/game/`. Pair with a canonical header registry so missing fields can be temporarily flagged as honest `TODO` debt while waiting for a shared header wave rather than worked around with pointer math. |
| **Q5 · Shared types only** (no private redefinition of shared headers; missing types arrive in **Header Waves** with tree migration + full re-check) | `REFUSE` (shared) / `FLAG` (not yet shared) | `semantic_verify.py` enforces `local-struct` and `wave-struct-dup` (`*W7*`..`*W15*`, `*PartXX*`), and `init_clean_headers.py` scaffolds `include/sdk/` + `include/hw/`. | **Enhance (High Value):** Adopt F4's **Header Wave** discipline: promote the highest-fanout core structs into `include/types/` first (verified with `_Static_assert(offsetof(...))`), migrate all existing `.c` TUs onto the new header, run a whole-tree re-check (`N/N units, 0 broken`), and distinguish hard-refused duplicates of already-canonical headers (`REFUSE`) from temporary private types not yet promoted (`FLAG` debt). |
| **Q6 · One name, one address, one definition** (symbol bijection + single ODR definition; multiple alias names *may* share one address) | `REFUSE` | `llvm-nm` check catches `unresolved-extern` (undefined refs not in repo or `symbol_addrs.txt`), **but does not yet reject**: (1) duplicate non-static definitions across `.c` units (ODR collisions), or (2) one symbol name mapped to two different addresses in `config/symbol_addrs.txt`. | **Adopt (High Value Gap):** Add both checks to `semantic_verify.py`: (1) flag duplicate strong definitions (`T`/`D`/`B`/`R`) across compiled `.o` files via `llvm-nm`, and (2) enforce in `parse_symbol_addrs()` that one symbol name maps to **exactly one** address (while still allowing alias names pointing to one folded/thunk address, matching F4's `2026-12-03.7` rule). |
| **Q7 · Matched in its real file** (byte-exact alongside neighbors) | `REFUSE` | Not applicable — Kiln compiles uniformly with Clang `-std=gnu99` and verifies behavior against `recomp/`. | **Skip (Byte-Matching Only).** Semantic fidelity is checked by Clang `-Wall -Wextra -Werror` + untouched `recomp/` oracle differential shadow-runs (`-DVERIFY_SEMANTIC=1`). |
| **Q8 · Real translation units** (original source files & per-TU compiler flags) | `REFUSE` | Kiln intentionally groups code by gameplay/engine feature (`src/game/<subsystem>/<topic>.c`) and compiles uniformly with modern Clang C99. | **Skip (Byte-Matching Only).** Do not chase original address windows or per-TU vintage flags; keep Kiln's feature/subsystem folder organization. |
| **Q9 · Real names with provenance tags** (`// src: STRING "..."`, `// src: PC_PDB_2019 <addr>`, RTTI, sibling twins, reasoned name; `FUN_` flagged) | `FLAG` | Kiln has the "Earn the Name" law, "Evidence-Backed Constant Naming," and "Living Mod-Backport," plus `named_functions` / `named_globals` metrics — but no standardized provenance tag syntax in `symbol_addrs.txt` or headers. | **Adopt (High Value Gap):** Standardize provenance tags in `config/symbol_addrs.txt` comments and struct/enum docstrings: `src:STRING`, `src:RTTI` / `src:SYMTAB` / `src:DWARF`, `src:SDK`, `src:SIBLING`, `src:RUNTIME`, `src:REASONED`. Agents and reviewers can instantly tell proven binary truth from reasoned guesses — and in-game discoveries cleanly upgrade to `src:RUNTIME`. |
| **Q10 · Clean comments** (no AI model, tool, pipeline, internal path, email, pack, or checkpoint IDs; ordinary English allowed) | `REFUSE` | Not currently checked by `semantic_verify.py`. | **Adopt (High Value Gap):** Add a `REFUSE` lint rule (`dirty-comment`) scanning comments in authored `.c`/`.h` files for AI model/tool names, wave/batch/checkpoint chatter, emails, and local machine paths (`R:\...`, `C:\Users\...`, `/run/media/...`, `/home/...`), while keeping ordinary English safe (mirroring F4's `2026-11-21.5` false-positive fix). |
| **Q11 · Builds clean + `clang-format`** (`/W3` clean + repo style) | `REFUSE` | `semantic_verify.py --strict` already enforces Clang `-std=gnu99 -Wall -Wextra -Werror`. No automated `clang-format` check yet. | **Already Strong + Optional Format Gate:** Keep `-Wall -Wextra -Werror` as default strict gate. Optionally add a shared `.clang-format` check/pass right before `Kiln.exe --export-decomp`. |
| **Q12 · Third-party code vendored** (public libraries unmodified in `third_party/` with checksums) | `REFUSE` | Kiln already tracks 3-tier quarantine (`Game` / `Engine` / `SDK`) in `symbol_addrs.txt` (`sdk_quarantined`, `engine_quarantined`) and `src/libultra\|psyq\|sce/`. | **Already Aligned + Enhance:** When a game bundles known open-source middleware (`zlib`, `libpng`, `Lua`, `expat`, etc.), explicitly tag and quarantine it (or record upstream version/license/checksums) instead of hand-lifting stock library functions into `src/game/`. |
| **Q13 · Second-executable cross-check** (same source matches another build) | `FLAG` | Kiln uses sibling builds for semantic symbol/struct transfer (`cross_binary_transfer.py`), not opcode matching. | **Skip (Byte-Matching Only).** Cross-binary semantic transfer is already covered without matching bytes. |
| **Q14 · Semantics-neutral shaping debt** (`((a)) + ((b))`, `throw()` order hacks, `// Q14:` markers, hand-written compiler-generated boilerplate) | `FLAG` | Not applicable — semantic C99 never needs redundant parentheses, `throw()`, or statement reordering for byte parity. | **Skip (Byte-Matching Only).** Always write the cleanest idiomatic expression directly. (Only borrow the side lesson of classifying compiler-generated init/atexit stubs separately from studio code — see §3 below.) |

---

## 3. High-Impact Architectural & Scale Lessons (Beyond `Q1`–`Q14`)

These came out of F4's **`HOW YOU SEE THEM`** section and **`CHANGES`** log — lessons forged at 250,000+ functions:

### A. Formal `REFUSE` (Hard Gate) vs. `FLAG` (Honest Tracked Debt)
Right now, Kiln's anti-cheat rules and honest partial-work states can blur visually if everything is lumped under a single lint count. F4's clean two-tier split protects honesty:
- **`REFUSE` (hard fail):** anti-cheat violations (`ptr-box-wrapper`, `m2c-name`, `goto-emulation`, `dead-store-suppression`), `dirty-comment`, duplicate ODR definitions, symbol name collisions, NUL-byte corruption, Clang `-Werror` failures.
- **`FLAG` (accepted, visibly tracked debt):** `TODO` struct fields, unproven magic constants with neutral factual comments, `trace_only` shadow overrides, private types not yet migrated into `include/types/`, unrenamed `func_`/`D_` placeholders.
- **Payoff:** Agents never feel pressured to invent fake names or hide unknowns behind macros just to turn a counter green — debt is explicitly surfaced in `docs/progress/summary.json` and Decomp Observer.

### B. Audited Exceptions Manifest (`config/verify_exceptions.json`)
Instead of scattering ad-hoc inline suppressions across `.c` files, F4 keeps a small, auditable JSON list (`standards_exceptions.json`) that the linter reads.
- Every exception names: **rule ID**, **target file or symbol**, **reason**, and **approval/date**.
- For Kiln, this cleanly replaces ad-hoc `/* match: */` suppressions or broad repo-level `--allow-*` flags when only one specific file/symbol legitimately needs an exception (e.g., an unavoidable hardware `volatile` or third-party signature quirk).

### C. Whole-Tree Regression Re-Check After Header or Symbol Waves
Nearly every F4 changelog entry ends with the same line: *"Full re-check of the live tree: N units re-checked, 0 broken."*
- Whenever Kiln promotes a new shared struct wave into `include/types/` or applies a bulk symbol rename map, run `semantic_verify.py --strict` across **the entire repo** and log the before/after delta (`units checked, 0 broken`), catching cross-TU fallout immediately rather than discovering it three batches later.

### D. Actionable Local Diagnostics & `--doctor` Preflight
Two huge quality-of-life wins from F4 (`f4lint` + `f4check --doctor`):
1. **Per-finding diagnostics:** Upgrade `semantic_verify.py` output from mostly aggregate counts (`lint_by_rule: foo=12`) to emit exact `file:line`, rule ID, offending text snippet, and a one-line fix hint (optionally behind `--details` or capped cleanly so stdout stays concise).
2. **`--doctor` preflight:** Add `semantic_verify.py --doctor --repo <decomp_dir>` to quickly check only what is missing or broken: `clang`, `llvm-nm`, `config/symbol_addrs.txt`, `config/decomp_mode.json`, `docs/*_inspect.json`/`elf_summary.json`, `recomp/` oracle presence, and NUL-byte sanity.

### E. Function Boundary & Compiler-Boilerplate Hygiene
Several F4 changelog entries (`2026-11-27.1`, `2026-12-03.8`, `2026-12-06.6`, `2026-12-09.3`) caught metric distortion caused by:
- **Linker import stubs / thunks** lumped in with real game functions (`import_stubs`).
- **Two adjacent functions merged** in the function index, or **trailing alignment padding** inflating reported byte sizes.
- **Compiler-generated boilerplate** (dynamic static initializers, exit-time destructors, scalar deleting destructors) counted alongside authored studio functions.
- **Takeaway for Kiln:** During Step 00–01 intake, explicitly tag thunks, stubs, and compiler-generated init/atexit wrappers so `game_total_funcs` and `complete_code_percent` measure real studio gameplay/engine code honestly.

### F. Region / Checkpoint Debugging for Giant Functions
When a `>= 1 KB` function fails comparison, F4 prints which `0x100`-byte chunks match vs. differ (`2026-12-02.4`) so contributors keep the working parts and isolate the bug.
- **Semantic equivalent for Kiln:** During Stage 4 shadow-run mismatches on large functions (`> 150` lines), decompose or add temporary local checkpoint assertions / state snapshots at logical phase boundaries (e.g., input parse, transform, state writeback) so debugging pinpoints the exact diverging branch instead of guessing across the whole function.

### G. Keep-Out-Of-Limits Safety Note on Giant Functions
F4 exempted `>= 1 KB` functions from daily submission caps (`2026-11-23.4`) so huge complex functions don't get deferred forever. In Kiln's batch workflow, that mirrors handling large core loops in dedicated single-function or 2-function fresh-context passes rather than cramming them into a 10-function batch where context degrades.

---

## 4. Explicit "Do Not Import" List (Zero Byte-Matching Boundary)

To prevent future agents from drifting back into matching-decomp habits, **explicitly do NOT import**:
- Vintage compiler routes (`cl 14` / `VS2005`, `cl 15` / `VS2008`, `cl 16` / `VS2010`, `cl 17` / `VS2012`) or SHA-1 pinned compiler ISO downloaders.
- Opt-in header ABI/codegen switches (`*_SPECIAL_MEMBERS`, `HK_DISABLE_MATH_CONSTRUCTORS`, `NIPOINT3OPS_SPECIAL_MEMBERS`, etc.) created purely to alter aggregate classification or inlining bytes.
- Compiler name-mangling workarounds (anonymous-namespace `?A0x<hash>` rules, `??_7` vftable mangling tricks, reverse overload-group ordering for VC++ 2012 vtable slots).
- Instruction-level / relocation-level diffing, `// @f4-second-body`, or byte-exact in-file neighbor matching (`Q7`).
- Semantics-neutral byte-shaping (`Q14`: `((a)) + ((b))`, `throw()` hacks, artificial temp ordering).
- Original TU address-window splitting (`Q8`) — keep Kiln's clean feature/subsystem folders.

---

## 5. Implemented Upgrades (`standards 2026-12-24.1`)

All 7 items from the original distillation menu are now implemented:

1. **`[DONE]` `semantic_verify.py` — Q6 Symbol Bijection & ODR Duplicate Check (`REFUSE`)**
   - Rejects duplicate strong definitions across compiled `.o` files via `llvm-nm` (`duplicate-def`), with a non-static function fallback when `llvm-nm` is absent.
   - Rejects one symbol name bound to multiple addresses in `config/symbol_addrs.txt` (`symbol-collision`), while allowing alias names on one address.
2. **`[DONE]` `semantic_verify.py` — Q10 Clean Comments Check (`REFUSE`)**
   - Blocks AI model/tool/pipeline names, checkpoint/batch IDs, emails, and absolute local paths inside authored `.c`/`.h` comments (safe for ordinary English and game titles like *Jet Force Gemini*).
3. **`[DONE]` `semantic_verify.py` — Q3 Ghidra/Hex-Rays & Geiger-1 Leftovers Expansion (`REFUSE`)**
   - Checks `undefined[1248]?`, `CONCAT*`/`SUB*`/`ZEXT*`/`SEXT*`/`CARRY*`/`SCARRY*`/`SBORROW*`, `in_<REG>`, and Geiger-1 `argument\d+`/`value\d+` shapes while keeping `local_face` and `in_out_count` safe.
4. **`[DONE]` `semantic_verify.py` — `--doctor` Preflight + `file:line` Actionable Output + `audit_all_decomps.py`**
   - Added `--doctor`, `--dry-run`, `--max-diagnostics`, `--json-summary`, and concise `[REFUSE] <rel>:<line> (<rule>): <detail> -> <hint>` diagnostics.
   - Added [audit_all_decomps.py](../../toolchain/bundled/golem-semantic-scripts/audit_all_decomps.py) for batch dry-run previewing and `--apply` re-scoring across `semantic/<Game>/decomp`.
5. **`[DONE]` `SEMANTIC_WORKFLOW.md` & `AGENTS.md` — Q9 Provenance Tag Convention**
   - Standardized `src:<TAG>` (`STRING`, `RTTI`, `SYMTAB`, `DWARF`, `PDB`, `SDK`, `SIBLING`, `RUNTIME`, `MODDING`, `REASONED`) and tracked `tagged_symbols` vs. `untagged_named_symbols` in `summary.json -> standards.provenance`.
6. **`[DONE]` `semantic_verify.py` — Formal `REFUSE` vs. `FLAG` Debt Split + `config/verify_exceptions.json`**
   - Added `standards` object in `summary.json` & `build/readability.json` separating hard `REFUSE` violations from `FLAG` debt (`todo_fields`, `trace_only_overrides`, `untagged_provenance`, `local_volatile`, `raw_case_labels`, `plain_pointer_casts`, `partial_files`), plus audited per-repo exceptions via `config/verify_exceptions.json`.
7. **`[DONE]` Q1/Q2 Guardrails, Q5 `shared-type-dup` & Optional `--check-format`**
   - Blocks `inline-asm` and `codegen-steering` in `src/game/`, flags duplicate struct definitions across canonical headers (`shared-type-dup`, opt-out via `"allow_shared_type_dups": true`), and supports optional `clang-format --dry-run --Werror` via `--check-format`.

---

## 6. Fleet Rollout & Tooling Refinements (2026-12-24)

### Rollout Result
- Cleared **1,999 → 0** `REFUSE` violations across all 11 Tier 1–3 finished games (`13/13` finished games verified at **`100.00%`**, `refuse=0`, **`4,143/4,143`** Clang files passing under `--strict`).
- Generated clean sanitized Stage 5 exports for 7 games showing `96%–98%` in Kiln UI (`Michigan`, `Armorines`, `Body Harvest`, `Jet Force Gemini`, `Evergrace`, `Kabus 22`, `Midgard`), bringing every one to **Steps `0–5 = 100%`** (`polish=100.0%`, `5/5` gates, sanitizer `rc=0`, post-export `--strict --require-polish` `rc=0`).
- Left active WIPs and read-only `reference_library/` untouched.

### Tooling Fixes Landed from Real-World Friction
1. **`audit_all_decomps.py` usability & responsiveness:**
   - Added `--fast` (lint-only dry-run skipping Clang/`llvm-nm`), live `flush=True` per-project timing, `--timeout` (default `240s`), and graceful `Ctrl+C` partial Markdown table output so large fleet audits never appear hung.
2. **`semantic_verify.py` accuracy & performance:**
   - Added `TOP_LEVEL_STRUCT_RE` to skip indented/anonymous nested member structs (`shared-type-dup` false-positive elimination).
   - Tightened email comment regex (`{0,63}` prefix) to eliminate backtracking and reused read/comment-stripped `.c` contents across loop checks.
   - Expanded `STD_CRT_SYMS` with standard C/POSIX/MSVC CRT routines (`time`, `localtime`, `gmtime`, `mktime`, `strftime`, `difftime`, `strtok`, `ctime`, `fileno`, `_fileno`, `_itoa`, `_ultoa`, `_stricmp`, `_strnicmp`, `_strupr`, `_strlwr`, `_strdup`, `_findfirst`, `_findnext`, `_findclose`, `_getcwd`, `_mkdir`, `_chdir`, `_access`, `_unlink`, `_rmdir`, `_open`, `_close`, `_read`, `_write`, `_lseek`).
   - Changed `polish.export_dir` from raw absolute host path (`str(export_dir)`) to portable `f"exports/{export_dir.name}"`, preventing Linux `/run/media/<user>/...` host-username leakage in `docs/progress/summary.json` during `--export-decomp` sanitizer audits.
