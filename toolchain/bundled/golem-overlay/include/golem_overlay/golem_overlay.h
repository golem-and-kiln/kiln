#pragma once

#include "golem_overlay/golem_overlay_model.h"
#include "golem_overlay/golem_overlay_theme.h"

/* Initialize fonts/theme on the currently bound ImGuiContext. */
void GolemOverlay_InitContext(GolemFonts* out_fonts, const GolemThemeConfig& theme, void* sdl_window = nullptr);

/* Filtered single-controller SDL2 gamepad navigation for the currently bound ImGuiContext.
 * Ports must call ImGui_ImplSDL2_SetGamepadMode(ImGui_ImplSDL2_GamepadMode_Manual, nullptr, 0)
 * and call GolemOverlay_PollGamepadNav(SDL_GetTicks(), is_capturing) after ImGui_ImplSDL2_NewFrame(). */
void GolemOverlay_ResetGamepadNav(bool wait_for_release, uint32_t now_ms);
void GolemOverlay_PollGamepadNav(uint32_t now_ms, bool suppress_input = false);
void GolemOverlay_ShutdownGamepadNav(void);

/* Returns true when GOLEM_BUG_REPORT_ENABLED=1 (dev launches only). */
bool GolemOverlay_IsBugReportingEnabled(void);

/* Compute resolution-independent scale factor (~3x on 1440p, proportional across 720p..4K). */
float GolemOverlay_ComputeResolutionScale(float target_ovl_w, float target_ovl_h);

/* Recommended pop-out window size for the monitor hosting ref_sdl_window (or display 0 if null). */
void GolemOverlay_GetRecommendedWindowSize(void* ref_sdl_window, bool bug_report_modal, int* out_w, int* out_h);

/* Sync theme.dpi_scale + ImGuiStyle to ref_w x ref_h. Call BEFORE ImGui::NewFrame()! */
bool GolemOverlay_SyncScaleForSize(GolemThemeConfig& theme, float ref_w, float ref_h, bool docked_fill_viewport);

/* Render the full F1 Settings window (either centered over a dimmed game viewport or docked to fill a pop-out OS window). */
unsigned GolemOverlay_RenderMain(GolemOverlayState& st, bool docked_fill_viewport, uint32_t now_ms);

/* Render the F12 Bug Report modal. Returns GOLEM_ACT_* flags (GOLEM_ACT_CLOSE_OVERLAY when saved/cancelled). */
unsigned GolemOverlay_RenderBugReportModal(GolemOverlayState& st, bool docked_fill_viewport);

/* Render in-game HUD overlays (toasts always; corner FPS/graph, >> FF badge, and shader bar when !overlay_open). */
void GolemOverlay_RenderHudOverlays(const GolemOverlayState& st, uint32_t now_ms, bool overlay_open = false);

/* Render the standalone Theme Studio inspector window for live visual tuning. Returns true if theme changed. */
bool GolemOverlay_RenderThemeInspector(GolemOverlayState& st, bool* open);

/* Push an auto-expiring toast notification onto st.hud.toasts. */
void GolemOverlay_PushToast(GolemOverlayState& st, const char* text, uint32_t now_ms, int kind = 0, uint32_t duration_ms = 2400);

/* Notify the overlay frame that the currently focused widget consumes Left D-Pad input (e.g. a secondary horizontal button or slider). */
void GolemOverlay_NotifyFocusedItemConsumesLeft();

/* Process-wide recursive lock & RAII context scope for Dear ImGui.
 * Dear ImGui's GImGui pointer is process-global (not thread_local), so any port with a
 * secondary ImGuiContext on a render/present thread MUST hold GolemImGuiContextScope
 * across CreateContext/DestroyContext/SetCurrentContext, all ImGui calls, AND all
 * backend resource helpers (ImGui_ImplVulkan_AddTexture, ImGui_ImplVulkan_RemoveTexture,
 * ImGui_ImplDX12_*, etc.). Keep GPU fence/idle waits outside the scope. */
struct ImGuiContext;
void GolemOverlay_LockImGui(void);
void GolemOverlay_UnlockImGui(void);
ImGuiContext* GolemOverlay_SwapImGuiContext(ImGuiContext* ctx);
bool GolemOverlay_HasBoundRendererBackend(const ImGuiContext* expected_ctx);

struct GolemImGuiContextScope {
    ImGuiContext* prev = nullptr;
    bool bind = false;
    explicit GolemImGuiContextScope(ImGuiContext* ctx, bool bind_ctx = true) : bind(bind_ctx) {
        GolemOverlay_LockImGui();
        if (bind) {
            prev = GolemOverlay_SwapImGuiContext(ctx);
        }
    }
    ~GolemImGuiContextScope() {
        if (bind) {
            GolemOverlay_SwapImGuiContext(prev);
        }
        GolemOverlay_UnlockImGui();
    }
    GolemImGuiContextScope(const GolemImGuiContextScope&) = delete;
    GolemImGuiContextScope& operator=(const GolemImGuiContextScope&) = delete;
};
