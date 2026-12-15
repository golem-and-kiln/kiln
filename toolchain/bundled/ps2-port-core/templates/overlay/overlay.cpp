// The settings overlay (port/include/port/overlay.h): F1 opens a menu bar and the Settings window,
// drawn with Dear ImGui (third_party/imgui) over the game's picture, on the window's SDL_Renderer or by
// the Vulkan presenter (port/platform/present_vk.cpp, --presenter vulkan) with ImGui's Vulkan backend. The
// pages (the table `pages`): Display, Graphics, Controls, Gameplay, Saves, General, and Developer for
// testing. Settings every player wants as the port has them are not offered; they stay in settings.json.
//
// While it is open the keyboard, the mouse and the controller go to it, not to the game; the game
// runs on unless "Pause the game while the overlay is open" is on (port/platform/kernel.c holds it).
// Settings are kept in settings.json (port/overlay/settings.c). Everything here runs on the game's
// thread, at the vblank (port_pad_poll's events, port_video_present's drawing).
//
// ER_OVERLAY_SHOT=page@vblank,... opens the overlay on that page at that vblank, even with a pad
// script, and writes the window's whole picture a few vblanks later as overlay_<page>.png in
// --dump-dir: pictures of each page, for checking it draws, without anyone at the screen.
#include <SDL.h>

#include <algorithm>
#include <cfloat>
#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <ctime>
#include <filesystem>
#include <string>
#include <vector>

#ifdef _WIN32
#include <windows.h>
#include <shellapi.h>
#endif

#include "backends/imgui_impl_sdl2.h"
#include "backends/imgui_impl_sdlrenderer2.h"
#ifdef KF4_HAVE_VULKAN_PRESENTER
#include "backends/imgui_impl_vulkan.h"
#endif
#include "golem_overlay/golem_overlay.h"
#include "golem_overlay/golem_platform_dialogs.h"
#include "imgui.h"

#include "cursor_tex.h"
#include "profiler.h"     // Shift+P

extern "C" {
#include "port/adaptive_sync.h"
#include "port/audio.h"
#include "port/bug_media.h"
#include "port/controls.h"
#include "port/twin_stick.h"
#include "port/debug.h"
#include "port/overlay.h"
#include "port/platform.h"
#include "port/present_vk.h"
#include "port/host.h"
#include "port/live_settings.h"
#include "port/render.h"
#include "port/savestate.h"
#include "port/settings.h"
}

namespace {

const ImVec4 colour_note(0.95f, 0.8f, 0.45f, 1.0f);
const ImVec4 colour_good(0.55f, 0.85f, 0.55f, 1.0f);

SDL_Window *window;
SDL_Renderer *renderer; // NULL on the Vulkan presenter
ImGuiContext *main_ctx;
bool ready;
bool drawn; // the Vulkan presenter: this vblank's draw lists are ImGui's draw data
bool text_input_active;
bool overlay_open;
bool debug_f8_open;
Uint32 pad_absorb_until_ms = 0;
bool bug_staging;
bool bug_report_open;
bool bug_note_focus;
bool bug_shot_taken;
bool bug_inc_shot = true;
bool bug_inc_audio = false;
bool bug_inc_state = true;
bool bug_inc_sav = true;
uint64_t bug_staging_start_vblank;
Uint32 bug_staging_start_ticks;
char bug_shot_path[1280];
char bug_note[8192];
bool show_settings = true;
bool show_about;
int page; // an index in `pages`
float applied_scale = 1.0f;
float applied_ui_scale = 1.0f;
std::string ini_path;
Uint32 toast_until;
const char *(*toast_text)(void) = port_state_message; // the message the toast shows
char ff_toast_buf[64];
bool has_mouse_activity = false;
Uint32 last_mouse_activity_ticks = 0;
int last_poll_mx = -99999;
int last_poll_my = -99999;
Uint32 last_poll_mbtn = 0;
GolemFonts g_main_fonts{};
GolemFonts g_ext_fonts{};
GolemOverlayState g_state{};
bool g_state_ready = false;
uint64_t g_last_perf_counter = 0;

// Secondary OS window hosting interactive UI when in regular bordered windowed mode
SDL_Window *ext_win;
SDL_Renderer *ext_ren;
ImGuiContext *ext_ctx;
Uint32 ext_win_id;
bool ext_shown;
bool ext_atexit_registered;
float ext_applied_scale = 1.0f;
float ext_applied_ui_scale = 1.0f;
int ext_mode; // 0=none, 1=settings/about, 2=bug_report, 3=debug_f8

const char *ff_toast_message() {
    return ff_toast_buf;
}

void toggle_fast_forward() {
    bool on = !port_fast_forward();
    port_set_fast_forward(on ? 1 : 0);
    if (on)
        std::snprintf(ff_toast_buf, sizeof(ff_toast_buf), "Fast-forward %.1fx ON (F8)",
                      port_fast_forward_target_speed());
    else
        std::snprintf(ff_toast_buf, sizeof(ff_toast_buf), "Fast-forward OFF");
    toast_text = ff_toast_message;
    toast_until = SDL_GetTicks() + 1800;
}

// the Developer page's rates, sampled once a second
struct Rates {
    double wall;
    uint64_t vblanks;
    unsigned frames;
    PortStats stats;
};
Rates last_sample;
double vblanks_per_second, frames_per_second;
double vu1_ms, gif_ms, vsync_ms, vu1_runs, vu1_insns;

// KF4_OVERLAY_SHOT
struct Shot {
    int page;
    uint64_t vblank;
};
std::vector<Shot> shots;
size_t shot_next;
bool shot_mode;

// ---- Looks ---------------------------------------------------------------------------------------
float current_scale() {
    if (ext_ctx != nullptr && ImGui::GetCurrentContext() == ext_ctx)
        return ext_applied_scale;
    return applied_scale;
}

void sync_scale_for_target(SDL_Window *target, bool docked, float &out_scale, float &out_ui_scale) {
    int ww = 1280, wh = 720;
    if (target != nullptr) {
        SDL_GetWindowSize(target, &ww, &wh);
    } else {
        const ImGuiViewport *vp = ImGui::GetMainViewport();
        if (vp && vp->WorkSize.x > 1.0f && vp->WorkSize.y > 1.0f) {
            ww = (int)vp->WorkSize.x;
            wh = (int)vp->WorkSize.y;
        }
    }
    g_state.theme.ui_scale = std::clamp(port_settings.ui_scale, 0.50f, 1.75f);
    GolemOverlay_SyncScaleForSize(g_state.theme, (float)ww, (float)wh, docked);
    out_ui_scale = port_settings.ui_scale;
    out_scale = ImGui::GetStyle().FontScaleMain;
}

void relaunch_current_process() {
#ifdef _WIN32
    wchar_t exe_path[MAX_PATH] = {};
    if (GetModuleFileNameW(nullptr, exe_path, MAX_PATH) > 0) {
        STARTUPINFOW si{};
        si.cb = sizeof(si);
        PROCESS_INFORMATION pi{};
        std::wstring cmd = GetCommandLineW();
        std::vector<wchar_t> mut(cmd.begin(), cmd.end());
        mut.push_back(L'\0');
        if (CreateProcessW(exe_path, mut.data(), nullptr, nullptr, FALSE, 0, nullptr, nullptr, &si, &pi)) {
            CloseHandle(pi.hThread);
            CloseHandle(pi.hProcess);
        }
    }
#endif
}

void tooltip(const char *text) {
    ImGui::SetItemTooltip("%s", text);
}

// ---- Opening and closing -------------------------------------------------------------------------
bool has_interactive_ui() {
    return overlay_open || debug_f8_open || bug_report_open;
}

bool use_external_window() {
    return !shot_mode && !port_settings.fullscreen && port_settings.window_height > 0;
}

bool want_ext_window() {
    return ready && use_external_window() && has_interactive_ui();
}

int current_ext_mode() {
    if (bug_report_open)
        return 2;
    if (overlay_open)
        return 1;
    if (debug_f8_open)
        return 3;
    return 0;
}

void destroy_ext_window() {
    if (ext_ctx != nullptr) {
        ImGuiContext *prev = ImGui::GetCurrentContext();
        ImGui::SetCurrentContext(ext_ctx);
        ImGui_ImplSDLRenderer2_Shutdown();
        ImGui_ImplSDL2_Shutdown();
        ImGui::DestroyContext(ext_ctx);
        ext_ctx = nullptr;
        ImGui::SetCurrentContext(prev != nullptr && prev != ext_ctx ? prev : main_ctx);
    }
    if (ext_ren != nullptr) {
        SDL_DestroyRenderer(ext_ren);
        ext_ren = nullptr;
    }
    if (ext_win != nullptr) {
        SDL_DestroyWindow(ext_win);
        ext_win = nullptr;
    }
    ext_win_id = 0;
    ext_shown = false;
    ext_mode = 0;
}

bool ensure_ext_window() {
    if (ext_win != nullptr && ext_ren != nullptr && ext_ctx != nullptr)
        return true;
    int init_w = 1280, init_h = 720;
    GolemOverlay_GetRecommendedWindowSize(window, false, &init_w, &init_h);
    ext_win = SDL_CreateWindow("Eternal Ring — Settings", SDL_WINDOWPOS_CENTERED, SDL_WINDOWPOS_CENTERED, init_w, init_h,
                               SDL_WINDOW_RESIZABLE | SDL_WINDOW_HIDDEN);
    if (ext_win == nullptr)
        return false;
    SDL_StopTextInput();
    ext_ren = SDL_CreateRenderer(ext_win, -1, SDL_RENDERER_ACCELERATED);
    if (ext_ren == nullptr)
        ext_ren = SDL_CreateRenderer(ext_win, -1, 0);
    if (ext_ren == nullptr) {
        destroy_ext_window();
        return false;
    }
    ext_ctx = ImGui::CreateContext();
    if (ext_ctx == nullptr) {
        destroy_ext_window();
        return false;
    }
    ImGuiContext *prev = ImGui::GetCurrentContext();
    ImGui::SetCurrentContext(ext_ctx);
    ImGuiIO &io = ImGui::GetIO();
    io.IniFilename = nullptr;
    io.ConfigFlags |= ImGuiConfigFlags_NavEnableKeyboard | ImGuiConfigFlags_NavEnableGamepad;
    GolemOverlay_InitContext(&g_ext_fonts, g_state.theme, ext_win);
    sync_scale_for_target(ext_win, true, ext_applied_scale, ext_applied_ui_scale);
    if (!ImGui_ImplSDL2_InitForSDLRenderer(ext_win, ext_ren) || !ImGui_ImplSDLRenderer2_Init(ext_ren)) {
        ImGui::SetCurrentContext(prev != nullptr ? prev : main_ctx);
        destroy_ext_window();
        return false;
    }
    ImGui_ImplSDL2_SetGamepadMode(ImGui_ImplSDL2_GamepadMode_Manual, nullptr, 0);
    ImGui::SetCurrentContext(prev != nullptr ? prev : main_ctx);
    ext_win_id = SDL_GetWindowID(ext_win);
    if (!ext_atexit_registered) {
        std::atexit(destroy_ext_window);
        ext_atexit_registered = true;
    }
    return true;
}

void position_and_show_ext_window(int mode) {
    if (ext_win == nullptr)
        return;
    const char *title = mode == 2   ? "Evergrace — Bug Report (Game Paused)"
                        : mode == 3 ? "Evergrace — Debug"
                        : mode == 4 ? "Evergrace — Export Bug Reports"
                                    : "Evergrace — Settings";
    SDL_SetWindowTitle(ext_win, title);
    int display = window != nullptr ? SDL_GetWindowDisplayIndex(window) : SDL_GetWindowDisplayIndex(ext_win);
    if (display < 0)
        display = 0;
    SDL_Rect usable = {0, 0, 1920, 1080};
    SDL_GetDisplayUsableBounds(display, &usable);

    int w = 1280, h = 720;
    if (mode == 1 || mode == 2) {
        GolemOverlay_GetRecommendedWindowSize(window ? (void *)window : (void *)ext_win, mode == 2, &w, &h);
    } else {
        int base_w = (mode == 3) ? 520 : 540;
        int base_h = (mode == 3) ? 230 : 240;
        float sc = std::max(1.0f, ext_applied_scale);
        w = int(std::lround(base_w * sc));
        h = int(std::lround(base_h * sc));
        int max_w = usable.w > 80 ? usable.w - 40 : usable.w;
        int max_h = usable.h > 80 ? usable.h - 60 : usable.h;
        if (w > max_w) w = max_w;
        if (h > max_h) h = max_h;
    }
    SDL_SetWindowMinimumSize(ext_win, std::min(w, 420), std::min(h, 200));
    if (!ext_shown || ext_mode != mode) {
        SDL_SetWindowSize(ext_win, w, h);
    }
    if (!ext_shown) {
        int gx = usable.x, gy = usable.y, gw = 0, gh = 0;
        if (window != nullptr) {
            SDL_GetWindowPosition(window, &gx, &gy);
            SDL_GetWindowSize(window, &gw, &gh);
        }
        int px = usable.x + (usable.w - w) / 2;
        int py = usable.y + (usable.h - h) / 2;
        if (window != nullptr && gw > 0) {
            if (gx + gw + 16 + w <= usable.x + usable.w) {
                px = gx + gw + 16;
                py = gy;
            } else if (gx - 16 - w >= usable.x) {
                px = gx - 16 - w;
                py = gy;
            }
        }
        if (px < usable.x)
            px = usable.x;
        if (px + w > usable.x + usable.w)
            px = usable.x + usable.w - w;
        if (py < usable.y)
            py = usable.y;
        if (py + h > usable.y + usable.h)
            py = usable.y + usable.h - h;
        SDL_SetWindowPosition(ext_win, px, py);
        SDL_ShowWindow(ext_win);
        SDL_RaiseWindow(ext_win);
    } else if (ext_mode != mode) {
        SDL_RaiseWindow(ext_win);
    }
    ext_shown = true;
    ext_mode = mode;
}

void hide_ext_window() {
    if (ext_win != nullptr && ext_shown) {
        SDL_HideWindow(ext_win);
        ext_shown = false;
        ext_mode = 0;
        if (window != nullptr)
            SDL_RaiseWindow(window);
    }
}

void update_controls_block() {
    const bool absorbing = pad_absorb_until_ms != 0 && (int32_t)(pad_absorb_until_ms - SDL_GetTicks()) > 0;
    if (!absorbing) pad_absorb_until_ms = 0;
    port_controls_block(overlay_open || debug_f8_open || bug_report_open || absorbing);
}

void set_text_input(bool want) {
    if (want == text_input_active)
        return;
    text_input_active = want;
    if (want)
        SDL_StartTextInput();
    else
        SDL_StopTextInput();
}

void set_open(bool value) {
    if (overlay_open == value)
        return;
    overlay_open = value;
    if (overlay_open) {
        GolemOverlay_ResetGamepadNav(true, SDL_GetTicks());
        pad_absorb_until_ms = 0;
        if (!shot_mode) {
            g_state.active_tab = GolemOverlayTab::QuickMenu;
        }
    } else {
        GolemOverlay_ResetGamepadNav(false, SDL_GetTicks());
        pad_absorb_until_ms = SDL_GetTicks() + 240u;
    }
    if (overlay_open && !show_settings && !show_about)
        show_settings = true;
    update_controls_block();
    if (!overlay_open) {
        port_controls_listen_cancel();
        port_settings_save();
    }
}

void set_debug_f8_open(bool value) {
    if (value && !port_debug_f8())
        value = false;
    if (debug_f8_open == value)
        return;
    debug_f8_open = value;
    update_controls_block();
}

void open_bug_report_modal() {
    bug_staging = false;
    bug_report_open = true;
    bug_note_focus = true;
    bug_note[0] = '\0';
    bug_inc_shot = bug_shot_taken;
    bug_inc_audio = false;
    bug_inc_state = port_bug_report_has_state() != 0;
    bug_inc_sav = false;
    g_state.bug_report.note[0] = '\0';
    g_state.bug_report.focus_note = true;
    g_state.bug_report.include_shot = bug_shot_taken;
    g_state.bug_report.include_audio = bug_inc_audio;
    g_state.bug_report.include_state_json = bug_inc_state;
    g_state.bug_report.include_savestate = false;
    update_controls_block();
    set_text_input(true);
}

bool bug_shot_due() {
    return bug_staging && !bug_shot_taken && port_gs_enabled() != 0;
}

void changed() {
    port_settings_changed();
}

// ---- Display -------------------------------------------------------------------------------------
struct ResPreset {
    const char *label_4x3;
    const char *label_16x9;
    int w_4x3, h_4x3, w_16x9, h_16x9;
};

static const ResPreset k_res_presets[] = {
    {"Native (Game Default)", "Native (Game Default)", 0, 0, 0, 0},
    {"320 x 240 (240p)",      "426 x 240 (240p)",      320, 240, 426, 240},
    {"640 x 480 (480p)",      "854 x 480 (480p)",      640, 480, 854, 480},
    {"960 x 720 (720p)",      "1280 x 720 (720p)",     960, 720, 1280, 720},
    {"1200 x 900 (900p)",     "1600 x 900 (900p)",     1200, 900, 1600, 900},
    {"1440 x 1080 (1080p)",   "1920 x 1080 (1080p)",   1440, 1080, 1920, 1080},
    {"1920 x 1440 (1440p)",   "2560 x 1440 (1440p)",   1920, 1440, 2560, 1440},
    {"2880 x 2160 (4K)",      "3840 x 2160 (4K)",      2880, 2160, 3840, 2160},
};
static const int k_res_preset_count = (int)(sizeof(k_res_presets) / sizeof(k_res_presets[0]));

int match_res_preset(int rw, int rh, bool wide) {
    if (rw <= 0 && rh <= 0)
        return 0;
    for (int i = 1; i < k_res_preset_count; i++) {
        int pw = wide ? k_res_presets[i].w_16x9 : k_res_presets[i].w_4x3;
        int ph = wide ? k_res_presets[i].h_16x9 : k_res_presets[i].h_4x3;
        if (rw == pw && rh == ph)
            return i;
    }
    return -1;
}

void apply_render_resolution(int rw, int rh) {
    PortSettings &s = port_settings;
    s.render_width = rw;
    s.render_height = rh;
    int scale = 1;
    if (rh > 0) {
        scale = (rh + 224) / 448;
        if (scale < 1)
            scale = 1;
        if (scale > 4)
            scale = 4;
    }
    port_live_set(PORT_LIVE_NATIVE_SCALE, scale);
    if (s.display_mode == 0) {
        s.window_width = rw;
        s.window_height = (rh > 0) ? (rh < 448 ? 448 : rh) : 448;
        port_video_apply_settings();
    }
    changed();
}

void toggle_widescreen_live(bool wide) {
    PortSettings &s = port_settings;
    int prev_idx = match_res_preset(s.render_width, s.render_height, port_options.widescreen != 0);
    if (prev_idx > 0) {
        s.render_width = wide ? k_res_presets[prev_idx].w_16x9 : k_res_presets[prev_idx].w_4x3;
        s.render_height = wide ? k_res_presets[prev_idx].h_16x9 : k_res_presets[prev_idx].h_4x3;
        if (s.display_mode == 0) {
            s.window_width = s.render_width;
            s.window_height = s.render_height < 448 ? 448 : s.render_height;
        }
    }
    port_live_set(PORT_LIVE_WIDESCREEN, wide ? 1 : 0);
}

void display_mode_combo() {
    PortSettings &s = port_settings;
    static const char *const modes[] = {"Windowed", "Borderless Windowed", "Fullscreen"};
    int mode = s.display_mode;
    if (mode < 0 || mode > 2)
        mode = s.fullscreen ? 2 : (s.window_height <= 0 ? 1 : 0);
    if (ImGui::Combo("Display mode", &mode, modes, 3)) {
        s.display_mode = mode;
        s.fullscreen = (mode == 2);
        if (mode == 1) {
            s.window_width = 0;
            s.window_height = 0;
        } else if (mode == 0) {
            s.window_width = s.render_width;
            s.window_height = (s.render_height > 0) ? (s.render_height < 448 ? 448 : s.render_height) : 448;
        }
        port_video_apply_settings();
        changed();
    }
    tooltip("Windowed, Borderless Windowed (monitor resolution), or Fullscreen. Also F11 toggles Fullscreen.");
}

void render_resolution_combo() {
    PortSettings &s = port_settings;
    const bool wide = port_options.widescreen != 0;
    int current = match_res_preset(s.render_width, s.render_height, wide);
    char shown[64];
    if (current >= 0) {
        snprintf(shown, sizeof(shown), "%s", wide ? k_res_presets[current].label_16x9 : k_res_presets[current].label_4x3);
    } else {
        snprintf(shown, sizeof(shown), "%d x %d (Custom)", s.render_width, s.render_height);
    }
    if (ImGui::BeginCombo("Render resolution", shown)) {
        for (int i = 0; i < k_res_preset_count; i++) {
            const char *lbl = wide ? k_res_presets[i].label_16x9 : k_res_presets[i].label_4x3;
            if (ImGui::Selectable(lbl, i == current)) {
                int rw = wide ? k_res_presets[i].w_16x9 : k_res_presets[i].w_4x3;
                int rh = wide ? k_res_presets[i].h_16x9 : k_res_presets[i].h_4x3;
                apply_render_resolution(rw, rh);
            }
        }
        ImGui::EndCombo();
    }
    tooltip("Changes the internal render resolution live mid-game across Windowed, Borderless, and Fullscreen\n"
            "modes (and resizes the window when Windowed).");
}

void scaling_controls() {
    PortSettings &s = port_settings;
    static const char *const scalings[] = {"Sharp pixels", "Smooth (bilinear)", "Best"};
    int scaling = s.scaling;
    if (ImGui::Combo("Scaling to the window", &scaling, scalings, 3)) {
        s.scaling = scaling;
        s.smooth = scaling != PORT_SCALING_SHARP;
        changed();
    }
    tooltip("How the picture is fitted to the window.\nSharp pixels: each pixel repeated, blocky.\n"
            "Smooth (the default): bilinear filtering; clear at native or scaled sizes.\n"
            "Best: a cubic filter on linear light that averages every pixel covered when\n"
            "made smaller and keeps edges sharp when made larger. (--present-scaling sharp|smooth|best)");
    if (port_options.present_scaling >= 0 && port_options.present_scaling != s.scaling) {
        ImGui::SameLine();
        ImGui::TextColored(colour_note, "(for this run: command line)");
    }
    if (port_options.renderer == PORT_RENDERER_GS)
        return;
    float sharpen = s.sharpen;
    if (ImGui::SliderFloat("Sharpen", &sharpen, 0.0f, 1.0f, sharpen > 0 ? "%.2f" : "off")) {
        s.sharpen = sharpen < 0.02f ? 0.0f : sharpen;
        changed();
    }
    tooltip("Contrast-adaptive sharpening after the scaling: fine detail crisper, hard edges left\n"
            "alone. Off (0) by default. (--present-sharpen 0 to 1)");
}

void frame_rate_combo() {
    static const int rates[] = {30, 60, 120, 144, 165, 240, PORT_FRAME_RATE_MONITOR, PORT_FRAME_RATE_UNLOCKED};
    static const char *const names[] = {"30 (the PS2's)", "60", "120", "144", "165", "240", "The screen's refresh rate",
                                        "Unlocked"};
    const int count = int(sizeof(rates) / sizeof(rates[0]));
    char shown[48];
    int at = -1;

    for (int i = 0; i < count; i++)
        at = rates[i] == port_options.frame_rate ? i : at;
    if (port_options.frame_rate == PORT_FRAME_RATE_MONITOR) {
        snprintf(shown, sizeof(shown), "The screen's refresh rate (%d)", port_frame_rate_hz());
    } else if (port_options.frame_rate == PORT_FRAME_RATE_UNLOCKED) {
        snprintf(shown, sizeof(shown), "Unlocked (%.0f now)", port_video_pictures_per_second());
    } else {
        snprintf(shown, sizeof(shown), "%d", port_options.frame_rate);
    }
    if (ImGui::BeginCombo("Pictures a second", shown)) {
        for (int i = 0; i < count; i++) {
            if (ImGui::Selectable(names[i], i == at))
                port_live_set(PORT_LIVE_FRAME_RATE, rates[i]);
        }
        ImGui::EndCombo();
    }
    tooltip("30: the PS2's 30 pictures a second in play.\nMore: pictures between each two of the game's, the "
            "camera, models, the HUD and fades where\nthey are at that time, so turning and walking look "
            "smooth. The game still runs at 30: what\nit does is the same, and the picture is no later. The "
            "menus are as they were. Applies at once.\nUnlocked: as many as the renderer keeps up with. A "
            "fixed rate that is not the screen's judders\nwithout adaptive sync. (--frame-rate "
            "30|60|120|144|240|monitor|unlocked)");
    if (port_options.frame_rate != port_settings.frame_rate) {
        ImGui::SameLine();
        ImGui::TextColored(colour_note, "(for this run: command line)");
    }
    if (port_options.frame_rate != PORT_FRAME_RATE_UNLOCKED)
        return;
    int cap = port_options.frame_rate_cap;
    if (ImGui::SliderInt("Unlocked's cap", &cap, 0, 500, cap > 0 ? "%d a second" : "none")) {
        cap = cap > 0 && cap < 60 ? 60 : cap;
        port_settings.frame_rate_cap = port_options.frame_rate_cap = cap;
        changed();
    }
    tooltip("Unlocked no faster than this. 0: none. (--frame-rate-cap N)");
}

// VSync, adaptive sync and unlocked's tearing as one choice; settings.json keeps the three as they were
enum Sync { SYNC_OFF, SYNC_VSYNC, SYNC_ADAPTIVE };

Sync sync_now() {
    if (port_options.adaptive_sync)
        return SYNC_ADAPTIVE;
    // unlocked shows the newest picture each refresh (mailbox) unless tearing is allowed; other rates follow VSync
    if (port_options.frame_rate == PORT_FRAME_RATE_UNLOCKED)
        return port_options.tearing ? SYNC_OFF : SYNC_VSYNC;
    return port_settings.vsync ? SYNC_VSYNC : SYNC_OFF;
}

void sync_set(Sync sync) {
    PortSettings &s = port_settings;
    s.adaptive_sync = port_options.adaptive_sync = sync == SYNC_ADAPTIVE;
    if (sync != SYNC_ADAPTIVE) {
        s.vsync = sync == SYNC_VSYNC;
        s.tearing = port_options.tearing = sync == SYNC_OFF;
    }
    port_video_apply_settings();
    changed();
}

void sync_combo() {
    static const char *const names[] = {"Off (least latency, may tear)", "VSync (no tearing)",
                                        "Adaptive sync (FreeSync, G-Sync)"};
    int sync = sync_now();
    if (ImGui::Combo("Sync", &sync, names, 3))
        sync_set(Sync(sync));
    tooltip("Off: each picture is shown at once, part way down the screen if need be (tearing).\n"
            "VSync: each picture waits for the screen's refresh; unlocked, the screen shows the newest\n"
            "picture at each refresh. On a 60 Hz screen a picture is shown twice about every 17 seconds.\n"
            "Adaptive sync: for a VRR screen, which refreshes when each picture comes, so any rate is\n"
            "shown evenly, without tearing or judder; every rate is kept a little under the screen's.\n"
            "VRR must be on for the screen and the system too (on Linux the desktop's display settings;\n"
            "most only for a full-screen window). (--adaptive-sync, --tearing)");
    if (port_options.adaptive_sync && port_video_refresh_rate() > 0) {
        ImGui::SameLine();
        ImGui::TextColored(colour_note, "(up to %d a second)", adaptive_sync_cap_hz(port_video_refresh_rate()));
    }
    if (port_options.adaptive_sync != port_settings.adaptive_sync) {
        ImGui::SameLine();
        ImGui::TextColored(colour_note, "(for this run: command line)");
    }
}

void display_page() {
    PortSettings &s = port_settings;

    ImGui::SeparatorText("Window");
    render_resolution_combo();
    display_mode_combo();
    bool widescreen = port_options.widescreen != 0;
    if (ImGui::Checkbox("Widescreen (16:9)##disp", &widescreen))
        toggle_widescreen_live(widescreen);
    tooltip("Widens the 3D view to 16:9 while keeping menus and HUD in their clean proportions. (--widescreen)");
    {
        float fov = port_fov();
        if (ImGui::SliderFloat("Field of View (FOV)##disp", &fov, 70.0f, 120.0f, "%.0f deg", ImGuiSliderFlags_AlwaysClamp)) {
            port_set_fov(fov);
            changed();
        }
        tooltip("3D camera horizontal field of view (70 to 120 degrees). 80 degrees is the PS2\n"
                "native default (wider values may expose frustum culling at screen edges). Applies immediately. (--fov)");
        ImGui::SameLine();
        if (ImGui::Button("80 (Default / PS2)##disp_fov80")) {
            port_set_fov(80.0f);
            changed();
        }
        ImGui::SameLine();
        if (ImGui::Button("100 (Wide)##disp_fov100")) {
            port_set_fov(100.0f);
            changed();
        }
    }
    const char *const aspects[] = {port_options.widescreen ? "Keep 16:9" : "Keep 4:3, as on a TV (PS2)",
                                   "Stretch to fill the monitor / window"};
    if (ImGui::Combo("Picture shape", &s.aspect, aspects, 2))
        changed();
    tooltip("Keep: the picture keeps its shape, with black bars at the sides or top.\nStretch fills the window "
            "and distorts the picture.");
    scaling_controls();

    ImGui::SeparatorText("Frame rate");
    frame_rate_combo();
    sync_combo();
}

// ---- Graphics ------------------------------------------------------------------------------------
// The texture detail (mipmap level) and anisotropic filtering as one choice; "custom" for any other mix
struct TextureQuality {
    const char *name;
    int lod;   // port_options.native_lod: 0 the PS2's, 1 matched to the resolution, 2 finest
    int aniso; // port_options.native_aniso
};
const TextureQuality texture_qualities[] = {
    {"PS2's", 0, 1}, {"Standard", 1, 1}, {"High (anisotropic 16x)", 1, 16}, {"Maximum (finest, 16x)", 2, 16}};
const int TEXTURE_QUALITY_COUNT = int(sizeof(texture_qualities) / sizeof(texture_qualities[0]));

void texture_quality_combo() {
    int at = -1;
    for (int i = 0; i < TEXTURE_QUALITY_COUNT; i++) {
        if (texture_qualities[i].lod == port_options.native_lod && texture_qualities[i].aniso == port_options.native_aniso)
            at = i;
    }
    if (ImGui::BeginCombo("Texture quality", at >= 0 ? texture_qualities[at].name : "Custom (settings file)")) {
        for (int i = 0; i < TEXTURE_QUALITY_COUNT; i++) {
            if (!ImGui::Selectable(texture_qualities[i].name, i == at))
                continue;
            port_gs_set_native_lod(texture_qualities[i].lod);
            port_gs_set_native_aniso(texture_qualities[i].aniso);
            port_settings.native_lod = texture_qualities[i].lod;
            port_settings.native_aniso = port_options.native_aniso;
            changed();
        }
        ImGui::EndCombo();
    }
    tooltip("How sharp textures stay with distance.\nPS2's: the PS2's mipmap levels, made for 640 x 448: far "
            "surfaces blur at a higher resolution.\nStandard (the default): the level the PS2 would pick at "
            "this resolution.\nHigh: also anisotropic filtering, so floors and walls seen at a grazing angle "
            "stay sharp;\na little GPU time.\nMaximum: the whole texture at every distance, sharpest, but far "
            "surfaces can shimmer.\nOnly mipmapped surfaces (about two thirds of the maps). (--native-lod, "
            "--native-aniso)");
}

void graphics_page() {
    PortSettings &s = port_settings;
    const bool pc = port_options.renderer != PORT_RENDERER_GS;

    ImGui::SeparatorText("Picture");
    bool widescreen = port_options.widescreen != 0;
    if (ImGui::Checkbox("Widescreen (16:9)", &widescreen))
        toggle_widescreen_live(widescreen);
    tooltip("Off: the PS2's 4:3 picture.\nOn: the game's view is widened to 16:9 (the same height, more at the "
            "sides), and the\nmenus, the message boxes and the HUD keep their 4:3 shape. Applies at once. "
            "(--widescreen)");
    if (widescreen) {
        static const char *const huds[] = {"In the corner of the 16:9 picture", "Centred, where it is at 4:3"};
        int hud = port_options.widescreen_hud_centred != 0;
        ImGui::Indent();
        if (ImGui::Combo("HUD", &hud, huds, 2)) {
            s.widescreen_hud_centred = port_options.widescreen_hud_centred = hud;
            changed();
        }
        tooltip("Where the widescreen picture puts the HUD (the gauges of the top left).");
        ImGui::Unindent();
    }
    {
        float fov = port_fov();
        if (ImGui::SliderFloat("Field of View (FOV)##gfx", &fov, 70.0f, 120.0f, "%.0f deg", ImGuiSliderFlags_AlwaysClamp)) {
            port_set_fov(fov);
            changed();
        }
        tooltip("3D camera horizontal field of view (70 to 120 degrees). 80 degrees is the PS2\n"
                "native default (wider values may expose frustum culling at screen edges). Applies immediately. (--fov)");
        ImGui::SameLine();
        if (ImGui::Button("80 (Default / PS2)##gfx_fov80")) {
            port_set_fov(80.0f);
            changed();
        }
        ImGui::SameLine();
        if (ImGui::Button("100 (Wide)##gfx_fov100")) {
            port_set_fov(100.0f);
            changed();
        }
    }
    if (pc) {
        int scale = port_options.native_scale;
        char scale_name[32];
        if (scale >= 1) {
            snprintf(scale_name, sizeof(scale_name), "%dx", scale);
        } else {
            snprintf(scale_name, sizeof(scale_name), "Auto (%dx)", port_gs_native_scale());
        }
        if (ImGui::SliderInt("Resolution", &scale, 0, 4, scale_name, ImGuiSliderFlags_AlwaysClamp))
            port_live_set(PORT_LIVE_NATIVE_SCALE, scale);
        tooltip("The game is drawn at this many times the PS2's 640 x 448 (2x: 1280 x 896, 4x: 2560 x 1792).\n"
                "1x (the default) is the PS2's native picture. Auto (all the way left): the multiple of 448 lines\n"
                "nearest the height the window shows the picture at (1080: 2x, 1440: 3x, 2160: 4x), at most\n"
                "2x on an integrated GPU. Applies from the next picture. (--native-scale auto|1-4)");
        static const char *const msaa_names[] = {"Off", "2x", "4x", "8x"};
        int msaa_at = s.native_msaa >= 8 ? 3 : s.native_msaa >= 4 ? 2 : s.native_msaa >= 2 ? 1 : 0;
        if (ImGui::Combo("Anti-aliasing (MSAA)", &msaa_at, msaa_names, 4))
            port_live_set(PORT_LIVE_MSAA, 1 << msaa_at);
        tooltip("Smooths the edges of what the game draws, see-through cut-outs (netting, foliage, fences)\n"
                "included. Off is the PS2's picture. Costs GPU time, more with a higher resolution. Applies\n"
                "from the next picture. (--native-msaa 1|2|4|8)");
        if (s.native_msaa != port_options.native_msaa)
            ImGui::TextDisabled("This GPU has at most %s", port_options.native_msaa > 1
                                                                ? msaa_names[port_options.native_msaa >= 8 ? 3 : port_options.native_msaa >= 4 ? 2 : 1]
                                                                : "none");
        texture_quality_combo();
    }

    ImGui::SeparatorText("World");
    static const char *const distances[PORT_DRAW_DISTANCE_COUNT] = {"1x (PS2)", "1.5x", "2x", "4x", "Max (no distance fog)"};
    int distance = port_options.draw_distance;
    if (ImGui::Combo("Draw distance", &distance, distances, PORT_DRAW_DISTANCE_COUNT))
        port_live_set(PORT_LIVE_DRAW_DISTANCE, distance);
    tooltip("1x: the PS2's fog.\nFurther: the fog starts and ends that many times as far away, so more of "
            "the world\nshows through it. Max removes the distance fog, also the mist that is part of a\n"
            "place's look (the Holy Forest). Where the game draws nothing, the background shows in\n"
            "the fog's colour. Applies at once. (--draw-distance)");
    if (port_options.draw_distance != s.draw_distance) {
        ImGui::SameLine();
        ImGui::TextColored(colour_note, "(for this run: command line)");
    }
    if (port_options.draw_distance != PORT_DRAW_DISTANCE_1) {
        ImGui::Indent();
        bool sky_fog = port_options.draw_distance_sky != 0;
        if (ImGui::Checkbox("Push the sky's fog out too", &sky_fog)) {
            s.draw_distance_sky = port_options.draw_distance_sky = sky_fog;
            changed();
        }
        tooltip("Off: the sky keeps the PS2's fog (the sky is a dome around you, not further away).\nOn: its "
                "fog goes out as well, which lightens it: the dark sky of the Village Ruins\nshows its clouds. "
                "(--draw-distance-sky push)");
        ImGui::Unindent();
    }
    static const char *const skies[] = {"PS2 (at the feet, its real distance)", "Modern (around the eye, behind everything)"};
    int sky = port_options.native_sky == PORT_SKY_PS2 ? 0 : 1;
    if (ImGui::Combo("Sky", &sky, skies, 2))
        port_live_set(PORT_LIVE_SKY, sky == 0 ? PORT_SKY_PS2 : PORT_SKY_MODERN);
    tooltip("Modern (the default): the sky's dome is centred on the eye and drawn behind everything, as a\n"
            "modern game's sky: what lies beyond it shows (the tops of far hills on a few maps).\nPS2: the dome "
            "at the feet with its real distance, as the PS2 draws it: it hides what lies\nbeyond it. Applies at "
            "once. (--sky modern|ps2)");
    if (port_options.native_sky != s.native_sky) {
        ImGui::SameLine();
        ImGui::TextColored(colour_note, "(for this run: command line)");
    }
    bool clip = port_options.reflection_clip != 0;
    if (ImGui::Checkbox("Cut the water's reflection at the water", &clip)) {
        s.reflection_clip = port_options.reflection_clip = clip;
        changed();
    }
    tooltip("On (the default): what is under the water, a zombie's feet in a pond, is not in its\nreflection. "
            "Off: as on the PS2, which mirrors the whole scene, the feet sticking up above\nthe water. With "
            "native draw only. Applies at once. (--reflection-clip on|off)");
    if (port_options.reflection_clip != s.reflection_clip) {
        ImGui::SameLine();
        ImGui::TextColored(colour_note, "(for this run: command line)");
    }
    if (pc) {
        if (port_gs_rt_supported()) {
            static const char *const rt_modes[] = {"Off", "On (Soft Shadows)", "High (Shadows + AO)"};
            int rt_mode = port_options.rt_shadows;
            if (rt_mode < PORT_RT_OFF || rt_mode > PORT_RT_HIGH) {
                rt_mode = PORT_RT_HIGH;
            }
            if (ImGui::Combo("Ray-traced shadows", &rt_mode, rt_modes, 3)) {
                port_live_set(PORT_LIVE_RT_SHADOWS, rt_mode);
            }
            tooltip("Hardware Vulkan ray-query firelight shadows and ambient occlusion:\n"
                    "Off: PS2/vanilla point lights.\n"
                    "On: pillars, doorways, and arches cast soft shadows from point lights.\n"
                    "High: adds ray-traced crevice ambient occlusion (RTAO). Applies live. (--rt-shadows off|on|high)");
            if (port_options.rt_shadows != s.rt_shadows) {
                ImGui::SameLine();
                ImGui::TextColored(colour_note, "(for this run: command line)");
            }
        } else {
            ImGui::TextDisabled("Ray-traced shadows: unavailable (GPU/driver lacks VK_KHR_ray_query)");
        }
    }
}

// The PS2's TV picture fixes, each on by default (Developer > Renderer): all off shows the picture as the PS2 sent it
void ps2_picture_section() {
    PortSettings &s = port_settings;
    ImGui::TextUnformatted("The PS2's picture: fixes for what it made for a TV");
    struct Switch {
        const char *label;
        const char *tip;
        int *setting;
        int *option;
        bool ps2_when_on; /* the option on is the PS2's way: the box shows it off */
        bool gs_only;     /* paraLLEl-GS's scanout's (--renderer gs): the PC renderer has no such step */
    } switches[] = {
        {"Weave the two fields (deinterlace)",
         "The game draws each field as its own 224-line picture, half a line apart.\nOn: the two are woven "
         "into one, as a TV shows them. Off: each field alone,\nwhich breaks up text. (--no-deinterlace)",
         &s.deinterlace, &port_options.deinterlace},
        {"Read a whole-frame picture whole (progressive)",
         "On: a frame-mode interlaced picture is read whole.\nOff: a field at a time, as the GS scans it out. "
         "(--no-progressive)",
         &s.progressive, &port_options.progressive},
        {"Undo the blur of blended fields (anti-blur)",
         "On: undoes the blur of a game that blends its two read circuits.\nOff: keeps it, as on a TV. "
         "(--no-anti-blur)",
         &s.anti_blur, &port_options.anti_blur, false, true},
        {"Picture width follows the game's (adapt width)",
         "On: the picture is scanned out at the game's width.\nOff: at the TV's width. (--no-adapt-width)",
         &s.adapt_width, &port_options.adapt_width, false, true},
        {"Whole frames only (no interlace comb)",
         "On: the game leaves out the picture between it draws over every other line while the view\n"
         "turns, for the other field of an interlaced TV, which on a PC screen is a comb trailing what\n"
         "moves, and shows the movies' and the menus' pictures whole. Off: as on the PS2. (--no-whole-frame)",
         &s.whole_frame, &port_options.whole_frame},
        {"Scrolling textures without a seam",
         "On: the sky's clouds, the lava and the water repeat evenly. Off: as on the PS2, with a line\n"
         "where the clouds or the lava warp. (--no-seamless-scroll)",
         &s.seamless_scroll, &port_options.seamless_scroll},
        {"No flicker filter (no up-and-down blur)",
         "On (the default): the rows as the game drew them. Off: as on the PS2, each row blended half\n"
         "with the row above, against an interlaced TV's flicker. (--flicker-filter)",
         &s.flicker_filter, &port_options.flicker_filter, true},
    };
    for (Switch &item : switches) {
        if (item.gs_only && port_options.renderer != PORT_RENDERER_GS)
            continue;
        bool value = (*item.option != 0) != item.ps2_when_on;
        if (ImGui::Checkbox(item.label, &value)) {
            *item.setting = *item.option = value != item.ps2_when_on;
            changed();
        }
        tooltip(item.tip);
        if (*item.option != *item.setting) {
            ImGui::SameLine();
            ImGui::TextColored(colour_note, "(off for this run: command line)");
        }
    }
    if (ImGui::Button("All off: as the PS2 shows it")) {
        for (Switch &item : switches)
            *item.setting = *item.option = item.ps2_when_on;
        changed();
    }
    ImGui::SameLine();
    if (ImGui::Button("All on: the PC's picture")) {
        for (Switch &item : switches)
            *item.setting = *item.option = !item.ps2_when_on;
        changed();
    }
}

// ---- Controls ------------------------------------------------------------------------------------
void binding_button(int layout, int action, int slot) {
    int listen_action, listen_slot;
    bool listening = port_controls_listening(&listen_action, &listen_slot) && listen_action == action &&
                     listen_slot == slot;
    char label[96];

    if (listening) {
        std::snprintf(label, sizeof(label), "%s###b%d_%d", slot == BINDING_PAD_SLOT ? "Press a button..." : "Press a key...",
                      action, slot);
    } else {
        char name[64];
        port_controls_binding_label(port_controls_binding(layout, action, slot), name, sizeof(name));
        std::snprintf(label, sizeof(label), "%s###b%d_%d", name, action, slot);
    }
    if (listening)
        ImGui::PushStyleColor(ImGuiCol_Button, ImGui::GetStyle().Colors[ImGuiCol_ButtonActive]);
    if (ImGui::Button(label, ImVec2(-FLT_MIN, 0)))
        port_controls_listen(action, slot);
    if (listening)
        ImGui::PopStyleColor();
    if (!listening && ImGui::IsItemClicked(ImGuiMouseButton_Right)) {
        port_controls_bind(layout, action, slot, BINDING_NONE);
        changed();
    }
}

// The mouse's buttons outside play (Modern PC / mouse-look layout): which pad button each presses
void mouse_in_menus() {
    static const int menu_actions[] = {-1, ACTION_CROSS, ACTION_CIRCLE, ACTION_SQUARE, ACTION_TRIANGLE,
                                       ACTION_START, ACTION_SELECT};
    static const char *const menu_labels[] = {"Nothing", "Cross", "Circle", "Square", "Triangle", "Start", "Select"};
    static const char *const buttons[3] = {"Left button", "Right button", "Middle button"};
    for (int button = 0; button < 3; button++) {
        int current = 0;
        for (int i = 0; i < 7; i++)
            if (menu_actions[i] == port_controls_menu_mouse(button))
                current = i;
        ImGui::SetNextItemWidth(ImGui::CalcTextSize("Triangle").x * 2.0f);
        if (ImGui::Combo(buttons[button], &current, menu_labels, 7)) {
            port_controls_set_menu_mouse(button, menu_actions[current]);
            changed();
        }
    }
}

void controls_page() {
    PortSettings &s = port_settings;
    int layout = port_controls_layout();
    int listen_action, listen_slot;
    static int was_listening;
    bool listening = port_controls_listening(&listen_action, &listen_slot);

    // a binding was made (or cleared) since the last frame
    if (was_listening && !listening)
        changed();
    was_listening = listening;

    ImGui::SeparatorText("Smart Control Filter");
    {
        const int active_dev = port_controls_active_device();
        const int active_mode = port_controls_active_mode();
        const char *dev_label =
            (active_dev == PORT_INPUT_DEVICE_CONTROLLER) ? "Controller" : "Mouse & Keyboard";
        const char *mode_desc =
            (active_mode == PORT_CTRL_MODE_CUSTOM)  ? "Custom (Manual Bindings)" :
            (active_mode == PORT_CTRL_MODE_CLASSIC) ? "Classic (1:1 PS2 Controls)" :
            (active_mode == PORT_CTRL_MODE_MODERN)  ? "Modern (Right-Stick Camera)" :
                                                      "MKB (WASD + Mouse)";
        ImGui::Text("Detected Input: %s  ->  Active Mode:", dev_label);
        ImGui::SameLine();
        ImGui::TextColored(colour_note, "%s", mode_desc);

        bool classic = s.classic_controls != 0;
        if (ImGui::Checkbox("Classic Controls (1:1 PS2 controller, no tweaks)", &classic)) {
            s.classic_controls = classic ? 1 : 0;
            if (classic) {
                s.custom_controls = 0;
                port_controls_set_custom_mode(0);
            }
            port_controls_set_classic_mode(s.classic_controls);
            changed();
        }
        bool custom_ctrl = s.custom_controls != 0;
        if (ImGui::Checkbox("Custom Control Profile (Manual Rebinding, bypasses Smart Filter)", &custom_ctrl)) {
            s.custom_controls = custom_ctrl ? 1 : 0;
            if (custom_ctrl) {
                s.classic_controls = 0;
                port_controls_set_classic_mode(0);
            }
            port_controls_set_custom_mode(s.custom_controls);
            std::snprintf(s.layout, sizeof(s.layout), "%s", port_controls_layout_name(port_controls_layout()));
            changed();
        }
        tooltip("Enables your fully customized keyboard/controller binding profile below (stored in userdata/settings.json).");
        tooltip("When using a controller: OFF (default) uses Modern (right-stick free camera + enhancements).\n"
                "ON forces 1:1 original PS2 DualShock 2 controls with zero gameplay or camera tweaks.\n"
                "Mouse & Keyboard input automatically switches to MKB mode.");
    }

    ImGui::SeparatorText("MKB Layout Preset");
    if (ImGui::RadioButton("PS2 pad (keyboard as the pad)", layout == CONTROLS_PS2)) {
        port_controls_set_layout(CONTROLS_PS2);
        std::snprintf(s.layout, sizeof(s.layout), "%s", port_controls_layout_name(CONTROLS_PS2));
        changed();
    }
    tooltip("Arrows, W A S D and I J K L, Z X C V as the face buttons: the keyboard as a pad. (--controls ps2)");
    ImGui::SameLine();
    if (ImGui::RadioButton("Modern PC (mouse look)", layout == CONTROLS_VERDITE)) {
        port_controls_set_layout(CONTROLS_VERDITE);
        std::snprintf(s.layout, sizeof(s.layout), "%s", port_controls_layout_name(CONTROLS_VERDITE));
        changed();
    }
    tooltip("W A S D to move, mouse to turn and look (~ / Escape releases or captures it),\n"
            "Left/Right mouse or Space to act. (--controls verdite)");
    ImGui::SameLine();
    if (ImGui::RadioButton("Eternal Ring PC (WASD + Mouse)", layout == CONTROLS_ETERNAL_RING)) {
        port_controls_set_layout(CONTROLS_ETERNAL_RING);
        std::snprintf(s.layout, sizeof(s.layout), "%s", port_controls_layout_name(CONTROLS_ETERNAL_RING));
        changed();
    }
    tooltip("WASD move/strafe, E interact/confirm, LMB cast ring, RMB melee strike, F/Tab cycle ring,\n"
            "Q/R look up/down, C/MMB recenter, Escape pause/ring menu. (--controls eternal_ring)");
    layout = port_controls_layout();

    bool twin_stick = port_twin_stick_setting() != 0;
    if (ImGui::Checkbox("Twin-stick controls", &twin_stick)) {
        port_twin_stick_set(twin_stick);
        if (!twin_stick) {
            s.camera_mode = 0;
            s.mouse_mode = port_options.mouse_mode = 0;
            port_controls_set_mouse_mode(0);
        } else if (s.camera_mode == 0) {
            s.camera_mode = 1;
        }
        changed();
    }
    tooltip("The left stick walks and steps sideways, the right stick turns and looks, each as far as it\n"
            "is pushed, up to the game's own speeds. Off, the sticks are the PS2's: the left one is the\n"
            "d-pad (walk and turn), the right one only looks up and down.");
    bool separate_run = port_options.separate_run != 0;
    if (ImGui::Checkbox("Separate run key", &separate_run)) {
        s.separate_run = port_options.separate_run = separate_run;
        changed();
    }
    tooltip("Run while Run's key (Left Shift, or a controller's left stick press) is held, instead of\n"
            "while the action button is: the action button then only talks, picks up and opens.\n"
            "Applies at once. (--separate-run)");
    if (port_options.separate_run != s.separate_run) {
        ImGui::SameLine();
        ImGui::TextColored(colour_note, "(on for this run: command line)");
    }
    ImGui::SeparatorText("Mouse Look & Camera");
    {
        static const char *const cam_modes[] = {
            "Classic (L1/R1 only)",
            "Right Analog Stick",
            "Right Stick + Mouse",
        };
        int cam_mode = s.camera_mode;
        if (cam_mode < 0 || cam_mode > 2)
            cam_mode = 2;
        if (ImGui::Combo("Camera mode", &cam_mode, cam_modes, 3)) {
            s.camera_mode = cam_mode;
            port_twin_stick_set(cam_mode >= 1 ? 1 : 0);
            s.mouse_mode = port_options.mouse_mode = (cam_mode == 2 ? 1 : 0);
            port_controls_set_mouse_mode(s.mouse_mode);
            changed();
        }
        tooltip("Classic: original L1/R1 turning.\n"
                "Right Analog Stick: 2-axis free camera on controller right stick.\n"
                "Right Stick + Mouse: free camera on both right stick and mouse (~ / F10 releases cursor).");
    }

    {
        float sensitivity = (float)port_controls_mouse_sensitivity();
        bool invert_x = port_controls_invert_x() != 0;
        bool invert = port_controls_mouse_invert() != 0;
        if (ImGui::SliderFloat("Mouse sensitivity", &sensitivity, 0.05f, 10.0f, "%.2fx",
                               ImGuiSliderFlags_AlwaysClamp | ImGuiSliderFlags_Logarithmic)) {
            port_controls_set_mouse(sensitivity, invert);
            changed();
        }
        tooltip("How fast moving the mouse turns and looks (1.00x = 0.15 degrees per pixel; Ctrl+Click the slider to\n"
                "type an exact number, or press [ / ] or - / = in play to adjust sensitivity on the fly).");
        ImGui::SameLine();
        if (ImGui::Button("-##sens_dec")) {
            port_controls_step_mouse_sensitivity(-1);
        }
        ImGui::SameLine();
        if (ImGui::Button("+##sens_inc")) {
            port_controls_step_mouse_sensitivity(1);
        }
        ImGui::SameLine();
        if (ImGui::Button("0.5x (Default)##sens_rst")) {
            port_controls_step_mouse_sensitivity(0);
        }
        if (ImGui::Checkbox("Invert camera X (left / right)", &invert_x)) {
            port_controls_set_invert_x(invert_x);
            port_twin_stick_set_invert(invert_x, invert);
            changed();
        }
        if (ImGui::Checkbox("Invert camera Y (up / down)", &invert)) {
            port_controls_set_mouse(sensitivity, invert);
            port_twin_stick_set_invert(invert_x, invert);
            changed();
        }
        ImGui::SameLine();
        ImGui::TextDisabled("(Hotkeys in play: [ / ] or - / =)");
        ImGui::TextDisabled("Wheel: Zoom camera  |  C / Middle Click / R3: Recenter  |  ~ / F10: Release mouse");
        float fov = port_fov();
        if (ImGui::SliderFloat("Field of View (FOV)##ctrl", &fov, 70.0f, 120.0f, "%.0f deg", ImGuiSliderFlags_AlwaysClamp)) {
            port_set_fov(fov);
            changed();
        }
        tooltip("3D camera horizontal field of view (70 to 120 degrees; 100 degrees is the default, 80 degrees on PS2). (--fov)");
        ImGui::SameLine();
        if (ImGui::Button("100 (Default)##ctrl_fov100")) {
            port_set_fov(100.0f);
            changed();
        }
        ImGui::SameLine();
        if (ImGui::Button("80 (PS2)##ctrl_fov80")) {
            port_set_fov(80.0f);
            changed();
        }
        bool menus_open = ImGui::TreeNode("Mouse buttons in menus");
        tooltip("Outside play (Title Screen, menus, pause, talking), Left/Right/Middle click press these, vertical\n"
                "wheel scrolls Up/Down, and horizontal wheel or mouse side buttons move Left/Right.");
        if (menus_open) {
            mouse_in_menus();
            bool side_keys = port_controls_menu_side_keys() != 0;
            if (ImGui::Checkbox("A / D move left and right in menus", &side_keys)) {
                port_controls_set_menu_side_keys(side_keys);
                changed();
            }
            ImGui::TreePop();
        }
    }

    ImGui::SeparatorText("Bindings");
    ImGui::TextWrapped("Click a slot and press a key, mouse button or controller button. Delete or a right click "
                       "clears it; F1 or five seconds cancel. A controller's sticks are the pad's sticks.");
    if (listening) {
        ImGui::TextColored(colour_note, "Waiting for %s, slot %d...", port_controls_action_label(listen_action),
                           listen_slot + 1);
    }
    // the table scrolls in what is left of the page, and the page scrolls when that is too little
    float table_height = ImGui::GetContentRegionAvail().y - ImGui::GetFrameHeightWithSpacing() * 1.4f;
    if (table_height < ImGui::GetFrameHeightWithSpacing() * 8)
        table_height = ImGui::GetFrameHeightWithSpacing() * 8;
    if (ImGui::BeginTable("bindings", 4, ImGuiTableFlags_RowBg | ImGuiTableFlags_BordersInnerV | ImGuiTableFlags_ScrollY,
                          ImVec2(0, table_height))) {
        ImGui::TableSetupScrollFreeze(0, 1);
        ImGui::TableSetupColumn("Action", ImGuiTableColumnFlags_WidthStretch, 1.6f);
        ImGui::TableSetupColumn("Key", ImGuiTableColumnFlags_WidthStretch, 1.0f);
        ImGui::TableSetupColumn("Key", ImGuiTableColumnFlags_WidthStretch, 1.0f);
        ImGui::TableSetupColumn("Controller", ImGuiTableColumnFlags_WidthStretch, 1.0f);
        ImGui::TableHeadersRow();
        for (int action = 0; action < ACTION_COUNT; action++) {
            if (!port_controls_action_used(layout, action))
                continue;
            ImGui::TableNextRow();
            ImGui::TableNextColumn();
            ImGui::AlignTextToFramePadding();
            if (port_controls_is_default(layout, action))
                ImGui::TextUnformatted(port_controls_action_label(action));
            else
                ImGui::TextColored(colour_note, "%s *", port_controls_action_label(action));
            for (int slot = 0; slot < BINDING_SLOTS; slot++) {
                ImGui::TableNextColumn();
                binding_button(layout, action, slot);
            }
        }
        ImGui::EndTable();
    }
    if (ImGui::Button("Defaults")) {
        port_controls_reset(layout);
        port_twin_stick_set_invert(port_controls_invert_x(), port_controls_mouse_invert());
        changed();
    }
    tooltip("Puts this layout's keys, buttons and mouse settings back as they were.");
    ImGui::SameLine();
    ImGui::TextDisabled("* changed from the default");
}

// ---- Saves ---------------------------------------------------------------------------------------
void key_name(int action, char *out, size_t size) {
    port_controls_binding_label(port_controls_binding(port_controls_layout(), action, 0), out, size);
}

void saves_page() {
    ImGui::SeparatorText("Saves");
    ImGui::TextWrapped("Eternal Ring uses PlayStation 2 memory card saves.");
    ImGui::TextDisabled("Build-specific save states are under Developer -> Save states (slot %d).",
                        port_settings.save_slot);
}

// Save states (Developer): the whole running game, exact but for this build only
void save_states_section() {
    PortSettings &s = port_settings;
    char save_key[64], load_key[64];

    if (!ImGui::CollapsingHeader("Save states"))
        return;
    key_name(ACTION_QUICK_SAVE, save_key, sizeof(save_key));
    key_name(ACTION_QUICK_LOAD, load_key, sizeof(load_key));
    ImGui::TextWrapped("A save state is the whole running game, written to a file and read back: exact, but it "
                       "loads only in the build that made it, so an update makes it useless. %s saves to the "
                       "quick slot and %s loads it (Controls rebinds them).",
                       save_key, load_key);
    ImGui::Spacing();
    if (ImGui::BeginTable("slots", 2, ImGuiTableFlags_RowBg | ImGuiTableFlags_BordersInnerV)) {
        ImGui::TableSetupColumn("Slot", ImGuiTableColumnFlags_WidthStretch, 1.0f);
        ImGui::TableSetupColumn("Saved", ImGuiTableColumnFlags_WidthStretch, 1.4f);
        ImGui::TableHeadersRow();
        for (int slot = 0; slot < 10; slot++) {
            char label[48];
            char when[64] = "empty";
            ImGui::TableNextRow();
            ImGui::TableNextColumn();
            if (slot == 0)
                std::snprintf(label, sizeof(label), "Quick slot");
            else
                std::snprintf(label, sizeof(label), "Slot %d", slot);
            if (ImGui::Selectable(label, s.save_slot == slot, ImGuiSelectableFlags_SpanAllColumns)) {
                s.save_slot = slot;
                changed();
            }
            ImGui::TableNextColumn();
            if (port_state_exists(slot)) {
                time_t time = (time_t)port_state_time(slot);
                struct tm *local = std::localtime(&time);
                if (local != nullptr)
                    std::strftime(when, sizeof(when), "%Y-%m-%d %H:%M:%S", local);
                else
                    std::snprintf(when, sizeof(when), "saved");
                ImGui::TextUnformatted(when);
            } else {
                ImGui::TextDisabled("%s", when);
            }
        }
        ImGui::EndTable();
    }
    ImGui::Spacing();
    char button[48];
    std::snprintf(button, sizeof(button), "Save to %s", s.save_slot == 0 ? "the quick slot" : "the slot");
    if (ImGui::Button(button))
        port_state_request_save(s.save_slot);
    ImGui::SameLine();
    ImGui::BeginDisabled(!port_state_exists(s.save_slot));
    if (ImGui::Button("Load it"))
        port_state_request_load(s.save_slot);
    ImGui::EndDisabled();
    if (port_overlay_paused())
        ImGui::TextColored(colour_note, "The game is paused: a request is taken when the overlay closes.");
    ImGui::Spacing();
    ImGui::TextDisabled("%s", port_state_message());
}

// ---- Debug ---------------------------------------------------------------------------------------
void sample_rates() {
    double now = port_wall_seconds();
    double span = now - last_sample.wall;
    PortGameReadout game;

    if (span < 1.0)
        return;
    er_game_readout(&game);
    uint64_t vblanks = port_vblank_count();
    PortStats stats = port_stats;
    if (last_sample.wall > 0.0) {
        double per_second = port_ticks_per_second();
        vblanks_per_second = (double)(vblanks - last_sample.vblanks) / span;
        frames_per_second = (double)(game.frame - last_sample.frames) / span;
        vu1_ms = (double)(stats.vu1_ticks - last_sample.stats.vu1_ticks) / per_second * 1000.0 / span;
        gif_ms = (double)(stats.gif_ticks - last_sample.stats.gif_ticks) / per_second * 1000.0 / span;
        vsync_ms = (double)(stats.vsync_ticks - last_sample.stats.vsync_ticks) / per_second * 1000.0 / span;
        vu1_runs = (double)(stats.vu1_runs - last_sample.stats.vu1_runs) / span;
        vu1_insns = (double)(stats.vu1_insns - last_sample.stats.vu1_insns) / span;
    }
    last_sample.wall = now;
    last_sample.vblanks = vblanks;
    last_sample.frames = game.frame;
    last_sample.stats = stats;
}

std::string bug_report() {
    char line[512];
    std::string text = "evergrace-pc (Evergrace PC port)\n";

    std::snprintf(line, sizeof(line), "vblank %llu, %.1f pictures/s, %.2f vblanks/s, %.1f game frames/s\n",
                  (unsigned long long)port_vblank_count(), port_video_pictures_per_second(), vblanks_per_second, frames_per_second);
    text += line;
    er_game_state(line, sizeof(line));
    text += line;
    text += "\n";
    std::snprintf(line, sizeof(line),
                  "options: controls=%s unpaced=%d deinterlace=%d progressive=%d anti_blur=%d adapt_width=%d "
                  "no_audio=%d device_clock=%d\n",
                  port_controls_layout_name(port_controls_layout()), port_options.fast, port_options.deinterlace,
                  port_options.progressive, port_options.anti_blur, port_options.adapt_width, port_options.no_audio,
                  port_audio_device_clock());
    text += line;
    std::snprintf(line, sizeof(line),
                  "renderer: %s scale=%d (%dx) widescreen=%d sharper_widescreen=%d native_draw=0x%x frame_rate=%d "
                  "draw_distance=%d sky=%d presenter=%d\n",
                  port_options.renderer == PORT_RENDERER_GS ? "gs" : "pc", port_options.native_scale,
                  port_gs_native_scale(), port_options.widescreen, port_options.native_widescreen,
                  port_options.native_draw, port_options.frame_rate, port_options.draw_distance, port_options.native_sky,
                  port_video_presenter());
    text += line;
    return text;
}

// Native draw's kinds (docs/port/NATIVE_DRAW.md): the game's 3D drawn by the PC renderer's shaders, or each kind by
// VU1 and its packets as on the PS2, one by one
void native_draw_kinds() {
    static const struct {
        const char *name;
        int bits;
        const char *what;
    } kinds[] = {{"Map", PORT_ND_MAP, "The map's own geometry (Map_DrawRecords, Map_DrawLateRecords) but the sky."},
                 {"Sky", PORT_ND_SKY, "The sky's dome (the map record with flag bit 31), drawn as Display's Sky says."},
                 {"Items", PORT_ND_ITEMS, "The items lying in the maps (MapItem_DrawAll)."},
                 {"Picked item", PORT_ND_PICKED, "The item being picked up, after its depth clear."},
                 {"Map objects", PORT_ND_OBJECTS, "Doors, chests, levers ... (Model_DrawPosedWithAlpha, MapObject_DrawAll)."},
                 {"Creatures", PORT_ND_SKINNED, "Enemies and NPCs (Entity_DrawAll, the draw list)."},
                 {"Arm", PORT_ND_ARM, "The arm, the held weapon and its trail (Player_DrawArm)."},
                 {"Gold", PORT_ND_GOLD, "The gold lying in the maps (Gold_Draw, the draw list)."},
                 {"Effects", PORT_ND_EFFECTS, "Fire, glows, magic (the draw list's effects, VU1 program 0x700)."},
                 {"Shadows", PORT_ND_SHADOWS, "The creatures' shadows (Entity_DrawPoolModels, VU1 program 0x5A0)."},
                 {"Water", PORT_ND_WATER, "The reflection's rippled water on maps 008, 009 and 014 (Wobble_DrawRippledModel)."},
                 {"Screen passes", PORT_ND_PASSES,
                  "The brightness, tints, fills and fades, the flicker filter, the frame before, haze, the wobble."}};
    const int drawable = port_gs_native_kinds();
    if (drawable == 0) {
        ImGui::TextDisabled("Native draw: needs the PC renderer.");
        return;
    }
    ImGui::TextUnformatted("Native draw: the game's 3D by the renderer's own shaders");
    tooltip("On (every kind, the default): the game's 3D is drawn by the PC renderer's vertex shaders doing VU1's\n"
            "maths; between the game's frames moving models move smoothly. A kind turned off is drawn as on the\n"
            "PS2: VU1 and its packets. All on or all off is saved; a choice of kinds is for this run.\n"
            "(--native-draw on|off|KINDS)");
    int kinds_on = port_options.native_draw;
    int shown = 0;
    ImGui::PushID("native_draw"); // (the kinds' labels, "Map" above all, also name widgets elsewhere in the window)
    for (const auto &k : kinds) {
        if ((drawable & k.bits) == 0)
            continue;
        if (shown++ % 5 != 0)
            ImGui::SameLine();
        bool on = (kinds_on & k.bits) != 0;
        if (ImGui::Checkbox(k.name, &on))
            kinds_on = on ? kinds_on | k.bits : kinds_on & ~k.bits;
        tooltip(k.what);
    }
    ImGui::PopID();
    if (ImGui::Button("All (the default)"))
        kinds_on = drawable;
    ImGui::SameLine();
    if (ImGui::Button("None (the PS2's way)"))
        kinds_on = 0;
    if (kinds_on != port_options.native_draw)
        port_live_set(PORT_LIVE_NATIVE_DRAW, kinds_on);
    ImGui::TextDisabled("Not drawn natively yet: the water's ripple and the screen passes (VU1's way).");
    if (port_options.native_draw)
        ImGui::TextDisabled("%llu draws queued, %llu lost, %llu meshes held, %llu parsed", (unsigned long long)rd_stats.draws,
                            (unsigned long long)rd_stats.lost, (unsigned long long)rd_stats.meshes_held,
                            (unsigned long long)rd_stats.meshes_parsed);
}

// The renderer, for testing (docs/port/PC_RENDERER.md): who draws this run, native draw's kinds, the presenter, and
// the settings the PC renderer does not apply yet
void renderer_section() {
    if (!ImGui::CollapsingHeader("Renderer"))
        return;
    if (port_options.renderer == PORT_RENDERER_GS)
        ImGui::TextColored(colour_note, "This run: paraLLEl-GS (--renderer gs), the exact GS, to compare pictures with.");
    else
        ImGui::TextUnformatted("This run: the PC renderer.");
    tooltip("The PC renderer is the one players get. --renderer gs runs paraLLEl-GS instead, the accurate GS\n"
            "emulator, to compare pictures against; it is never chosen here or in settings.json.");
    native_draw_kinds();
    ImGui::Spacing();
    static const char *const presenters[] = {"SDL_Renderer (sdl)", "Vulkan, on the renderer's device (vulkan, the default)"};
    int presenter = port_video_presenter();
    if (port_options.presenter == PORT_PRESENTER_VULKAN && presenter != PORT_PRESENTER_VULKAN)
        ImGui::Text("Presenter this run: %s (vulkan %s)", presenters[presenter],
                    port_options.renderer == PORT_RENDERER_GS ? "needs the PC renderer" : "did not start");
    else
        ImGui::Text("Presenter this run: %s", presenters[presenter]);
    int next_presenter = port_settings.presenter;
    if (ImGui::Combo("Presenter, from the next start", &next_presenter, presenters, 2)) {
        port_settings.presenter = next_presenter;
        port_settings_changed();
    }
    tooltip("How the picture reaches the window. SDL_Renderer copies each picture through the CPU into\n"
            "a texture. Vulkan presents on the renderer's own device: the picture goes to\n"
            "the window without leaving the GPU (faster, most of all at higher resolutions). Vulkan needs\n"
            "the PC renderer (not --renderer gs); without it, or if it fails, the window is\n"
            "SDL_Renderer's. --presenter on the command line wins over this.");
    ImGui::Spacing();
    ps2_picture_section();
}

// The debugging tools (port/include/port/debug.h): files for a bug report, in the captures folder
void debug_tools() {
    char keys[3][64];
    const int actions[3] = {ACTION_GS_CAPTURE, ACTION_STATE_DUMP, ACTION_AUDIO_TAIL};
    for (int i = 0; i < 3; i++)
        port_controls_binding_label(port_controls_binding(port_controls_layout(), actions[i], 0), keys[i],
                                    sizeof(keys[i]));

    if (!ImGui::CollapsingHeader("Debugging tools"))
        return;
    ImGui::BeginDisabled(!port_gs_enabled() || port_debug_gs_capture_busy());
    if (ImGui::Button("GS frame capture"))
        port_debug_request_gs_capture();
    ImGui::EndDisabled();
    tooltip("The GS's and VU1's state and everything drawn in the next two vblanks, for er-gsreplay\n"
            "(docs/port/README.md, \"Debugging\"). Any build reads it.");
    ImGui::SameLine();
    ImGui::TextDisabled("%s", keys[0]);
    ImGui::SameLine();
    if (ImGui::Button("Game state dump"))
        port_debug_write_state_dump();
    tooltip("The map, the player, the entities and map objects near, the story's flags and the last\n"
            "events, as JSON.");
    ImGui::SameLine();
    ImGui::TextDisabled("%s", keys[1]);
    ImGui::SameLine();
    if (ImGui::Button("Last 20 s of sound"))
        port_debug_write_audio_tail();
    tooltip("The sound as the game made it (before the volume), as a WAV.");
    ImGui::SameLine();
    ImGui::TextDisabled("%s", keys[2]);
    if (GolemOverlay_IsBugReportingEnabled()) {
        char rkey[64];
        port_controls_binding_label(port_controls_binding(port_controls_layout(), ACTION_BUG_REPORT, 0), rkey,
                                    sizeof(rkey));
        if (ImGui::Button("Report a bug..."))
            port_overlay_open_bug_report();
        tooltip("Captures screenshot, last 20s audio, game state, and optional savestate, pauses\n"
                "the game so you can type a description, and bundles everything into a .zip in the\n"
                "reports folder.");
        ImGui::SameLine();
        ImGui::TextDisabled("%s", rkey);
    }
#ifdef KF4_HAVE_VULKAN_PRESENTER
    // the flash recorder (port/include/port/present_vk.h): the last pictures shown, kept on the GPU
    {
        char key[64];
        port_controls_binding_label(port_controls_binding(port_controls_layout(), ACTION_FLASH_RECORD, 0), key, sizeof(key));
        bool on = port_options.flash_seconds > 0;
        if (ImGui::Checkbox("Flash recorder", &on))
            port_options.flash_seconds = on ? 2.0f : 0.0f;
        tooltip("Keeps the last 2 seconds of pictures shown (each scaled to 540 rows) on the GPU. Its key\n"
                "writes them as numbered PNGs into a folder of their own in the captures folder, with a GS\n"
                "capture of the next vblanks, a quick save and a save state: press it right after seeing a\n"
                "picture flash wrong. tools/flash_find.py finds the pictures that differ from both\n"
                "neighbours. Costs one small copy a picture (--flash-recorder SECONDS,HEIGHT). Not saved.");
        ImGui::SameLine();
        ImGui::BeginDisabled(!on);
        if (ImGui::Button("Write the last pictures"))
            port_debug_flash_record();
        ImGui::EndDisabled();
        ImGui::SameLine();
        ImGui::TextDisabled("%s", key);
        int pictures, width, height;
        double megabytes;
        bool writing = port_vk_flash_info(&pictures, &width, &height, &megabytes) != 0;
        if (on && width > 0)
            ImGui::TextDisabled("%s%d pictures of %d x %d kept (%.0f MB of GPU memory)", writing ? "writing; " : "", pictures,
                                width, height, megabytes);
    }
#endif
    ImGui::TextWrapped("Captures: %s", port_debug_folder());
    if (GolemOverlay_IsBugReportingEnabled()) {
        ImGui::TextWrapped("Reports: %s", port_bug_report_folder());
    }
    ImGui::TextWrapped("%s", port_debug_message());
}

// ---- Gameplay ------------------------------------------------------------------------------------
void gameplay_page() {
    static bool s_boot_mods_captured = false;
    static std::string s_boot_disabled_mods;
    if (!s_boot_mods_captured) {
        s_boot_mods_captured = true;
        s_boot_disabled_mods = port_settings.disabled_mods;
    }
    const char *mods_root = port_root_mods_dir();
    struct ModEntry {
        std::string folder;
        std::string name;
        bool is_blueprint;
    };
    std::vector<ModEntry> blueprints;
    std::vector<ModEntry> custom_mods;
    std::error_code ec;

    for (const auto &entry : std::filesystem::directory_iterator(mods_root, ec)) {
        if (!entry.is_directory(ec))
            continue;
        std::string folder = entry.path().filename().string();
        if (folder.empty() || folder[0] == '.')
            continue;
        bool is_bp = false;
        std::string disp = folder;
        std::filesystem::path mj = entry.path() / "mod.json";
        if (std::filesystem::is_regular_file(mj, ec)) {
            if (FILE *f = std::fopen(mj.string().c_str(), "rb")) {
                char buf[2048]{};
                size_t n = std::fread(buf, 1, sizeof(buf) - 1, f);
                std::fclose(f);
                std::string raw(buf, n);
                if (raw.find("\"blueprint\"") != std::string::npos)
                    is_bp = true;
            }
        }
        ModEntry m{folder, disp, is_bp};
        if (is_bp)
            blueprints.push_back(std::move(m));
        else
            custom_mods.push_back(std::move(m));
    }
    auto by_name = [](const ModEntry &a, const ModEntry &b) { return a.folder < b.folder; };
    std::sort(blueprints.begin(), blueprints.end(), by_name);
    std::sort(custom_mods.begin(), custom_mods.end(), by_name);

    ImGui::TextWrapped("Mods load strictly A -> Z from mods/ (prefix Z_ to override earlier mods). Toggle folders below:");
    int order_idx = 1;
    auto draw_mod_list = [&](const char *header, const std::vector<ModEntry> &list) {
        ImGui::SeparatorText(header);
        if (list.empty()) {
            ImGui::TextDisabled("  (None installed in %s)", mods_root);
            return;
        }
        for (const auto &m : list) {
            bool en = port_settings_mod_disabled(m.folder.c_str()) == 0;
            char label[256];
            std::snprintf(label, sizeof(label), "#%d  %s##mod_%s", order_idx++, m.name.c_str(), m.folder.c_str());
            if (ImGui::Checkbox(label, &en)) {
                port_settings_set_mod_disabled(m.folder.c_str(), en ? 0 : 1);
            }
        }
    };
    draw_mod_list("Blueprints", blueprints);
    draw_mod_list("Custom Mods", custom_mods);

    bool pending_reload = (s_boot_disabled_mods != port_settings.disabled_mods);
    if (pending_reload) {
        ImGui::Spacing();
        ImGui::TextColored(colour_note, "RELOAD REQUIRED: Active mods are latched at boot. F5/F9 quick-save states do NOT transfer across a reload — save in-game first!");
        if (ImGui::Button("Save & Reload Port")) {
            port_settings_save();
            set_open(false);
            relaunch_current_process();
            SDL_Event q{};
            q.type = SDL_QUIT;
            SDL_PushEvent(&q);
        }
        ImGui::SameLine();
        if (ImGui::Button("Discard Pending Changes")) {
            std::snprintf(port_settings.disabled_mods, sizeof(port_settings.disabled_mods), "%s", s_boot_disabled_mods.c_str());
            changed();
        }
    }

    ImGui::Spacing();
    if (ImGui::Button("Open mods/ Folder")) {
#ifdef _WIN32
        ShellExecuteA(nullptr, "open", mods_root, nullptr, nullptr, SW_SHOWNORMAL);
#endif
    }
    ImGui::SameLine();
    ImGui::TextDisabled("%s (%d override file(s) active)", mods_root, port_disc_mod_file_count());
}

// ---- Developer -----------------------------------------------------------------------------------
void speed_section() {
    if (!ImGui::CollapsingHeader("Speed", ImGuiTreeNodeFlags_DefaultOpen))
        return;
    ImGui::Text("Pictures shown: %.1f a second", port_video_pictures_per_second());
    tooltip("The new pictures the window presented, whichever thread showed them (the game's, or the\n"
            "pictures between's own at --frame-rate above 60).");
    ImGui::Text("Vblanks: %.2f a second (%.0f%% of the PS2's 59.94)", vblanks_per_second,
                vblanks_per_second * 100.0 / 59.94);
    ImGui::Text("Game frames: %.1f a second", frames_per_second);
    bool stats = port_options.stats != 0;
    if (ImGui::Checkbox("Count VU1's, the GIF's and the scanout's time (--stats)", &stats))
        port_options.stats = stats;
    tooltip("Counts the time spent running VU1, handing packets to the GS and scanning out.\nIt costs a little "
            "time itself, so it is off unless asked for.");
    if (port_options.stats) {
        ImGui::Text("VU1: %.1f ms a second, %.0f runs, %.2f M instructions", vu1_ms, vu1_runs, vu1_insns / 1e6);
        ImGui::Text("GIF hand-off: %.1f ms a second    Scanout: %.1f ms a second", gif_ms, vsync_ms);
        ImGui::TextDisabled("VU1 cycles %llu, PATH1 hash %016llx", (unsigned long long)port_stats.vu1_cycles,
                            (unsigned long long)port_stats.path1_hash);
    }
}

void game_section() {
    PortGameReadout game;
    er_game_readout(&game);

    if (!ImGui::CollapsingHeader("Game", ImGuiTreeNodeFlags_DefaultOpen))
        return;
    ImGui::Text("Map: %03d (tag %02X, slot %d)%s", game.map_tag & 0xFF,
                game.map_tag & 0xFF, game.map_slot, game.map_loaded ? "" : " (not loaded)");
    ImGui::Text("Position: %.2f, %.2f, %.2f   heading %.3f", game.x, game.y, game.z, game.heading);
    ImGui::Text("HP %d / %d    MP %d / %d    Level %d    Gold %d", game.hp, game.hp_max, game.mp, game.mp_max,
                game.level, game.gold);
    ImGui::TextDisabled("Frame %u   vblank %llu   status %08X   menu %d", game.frame,
                        (unsigned long long)port_vblank_count(), game.status, game.menu);
    ImGui::Spacing();
    if (ImGui::Button("Copy for a bug report"))
        ImGui::SetClipboardText(bug_report().c_str());
    tooltip("Copies the numbers above, the map and position, and this run's options.");
}

void cheats_section() {
    if (!ImGui::CollapsingHeader("Cheats"))
        return;
    bool invincible = port_options.invincible != 0;
    if (ImGui::Checkbox("Invincible", &invincible))
        port_options.invincible = invincible;
    tooltip("Debug invincibility flag (--invincible). Not saved: off at the next start.");
}

void developer_page() {
    ImGui::TextWrapped("For testing and bug reports.");
    speed_section();
    game_section();
    cheats_section();
    save_states_section();
    renderer_section();
    debug_tools();
}

// ---- General -------------------------------------------------------------------------------------
void audio_section() {
    PortSettings &s = port_settings;

    ImGui::SeparatorText("Audio");
    if (ImGui::SliderInt("Volume", &s.volume, 0, 100, "%d%%", ImGuiSliderFlags_AlwaysClamp)) {
        port_settings_apply_audio();
        changed();
    }
    bool mute = s.mute != 0;
    if (ImGui::Checkbox("Mute", &mute)) {
        s.mute = mute;
        port_settings_apply_audio();
        changed();
    }
    if (port_options.no_audio)
        ImGui::TextColored(colour_note, "No sound device this run (--no-audio).");
}

void fast_forward_section() {
    ImGui::SeparatorText("Fast-Forward (F8)");
    bool ff_on = port_fast_forward() != 0;
    if (ImGui::Checkbox("Fast-forward active (F8)", &ff_on))
        port_set_fast_forward(ff_on ? 1 : 0);
    tooltip("Emulator-style speed-up of the entire PS2 machine clock (F8 to toggle in play).");

    float spd = port_fast_forward_target_speed();
    if (ImGui::SliderFloat("Speed", &spd, 1.5f, 8.0f, "%.1fx", ImGuiSliderFlags_AlwaysClamp)) {
        spd = std::round(spd * 2.0f) * 0.5f;
        port_set_fast_forward_speed(spd);
    }
    tooltip("Target speed multiplier when F8 fast-forward is active (default 3.0x).");

    const float presets[] = {2.0f, 3.0f, 4.0f, 6.0f};
    for (int i = 0; i < 4; i++) {
        if (i > 0)
            ImGui::SameLine();
        char label[16];
        std::snprintf(label, sizeof(label), "%.0fx##ff_preset", presets[i]);
        if (ImGui::Button(label))
            port_set_fast_forward_speed(presets[i]);
    }

    bool ff_audio = port_fast_forward_audio() != 0;
    if (ImGui::Checkbox("Play audio during fast-forward", &ff_audio))
        port_set_fast_forward_audio(ff_audio ? 1 : 0);
    tooltip("On: plays sped-up audio in lockstep (default). Off: mutes audio while fast-forwarding.");
}

void overlay_section() {
    PortSettings &s = port_settings;

    ImGui::SeparatorText("Overlay");
    bool pause = s.pause_when_open != 0;
    if (ImGui::Checkbox("Pause the game while the overlay is open", &pause)) {
        s.pause_when_open = pause;
        changed();
    }
    tooltip("Off: the game runs on behind the overlay.");
    bool fps = port_options.show_fps != 0;
    char fps_key[64];
    port_controls_binding_label(port_controls_binding(port_controls_layout(), ACTION_SHOW_FPS, 0), fps_key,
                                sizeof(fps_key));
    if (ImGui::Checkbox("Frame-rate counter", &fps)) {
        s.show_fps = port_options.show_fps = fps;
        changed();
    }
    tooltip("The pictures the window shows a second, in the picture's top right corner, with the\n"
            "overlay closed too; below it the game's own frames a second when they differ. Its key\n"
            "shows and hides it in play. (--show-fps)");
    ImGui::SameLine();
    ImGui::TextDisabled("%s", fps_key);
    {
        bool dbg_f8 = port_debug_f8() != 0;
        if (ImGui::Checkbox("Enable Debug window (Shift+F8)", &dbg_f8))
            port_set_debug_f8(dbg_f8);
        tooltip("Allows Shift+F8 to toggle the dedicated Debug window in play (F8 toggles Fast-Forward).");
    }
    static float scale = -1.0f;
    if (!ImGui::IsAnyItemActive() || scale < 0.0f)
        scale = s.ui_scale;
    ImGui::SliderFloat("Overlay size", &scale, 0.50f, 1.75f, "%.2fx", ImGuiSliderFlags_AlwaysClamp);
    if (ImGui::IsItemDeactivatedAfterEdit()) {
        s.ui_scale = std::round(scale * 20.0f) / 20.0f;
        g_state.theme.ui_scale = s.ui_scale;
        changed();
    }
    tooltip("Applies when you let go of the slider.");
}

void general_page() {
    audio_section();
    fast_forward_section();
    overlay_section();
    ImGui::SeparatorText("Settings file");
    ImGui::TextWrapped("%s", port_settings_path());
    ImGui::TextDisabled("Options on the command line override it for one run.");
}

// ---- Windows -------------------------------------------------------------------------------------
// The Settings window's pages, in the sidebar's order; the id names a page for KF4_OVERLAY_SHOT
struct PageEntry {
    const char *name;
    const char *id;
    void (*draw)();
};
const PageEntry pages[] = {
    {"Display", "display", display_page},    {"Graphics", "graphics", graphics_page},
    {"Controls", "controls", controls_page}, {"Gameplay", "gameplay", gameplay_page},
    {"Saves", "saves", saves_page},          {"General", "general", general_page},
    {"Developer", "developer", developer_page},
};
const int PAGE_COUNT = int(sizeof(pages) / sizeof(pages[0]));

GolemOverlayTab map_shot_page_to_tab(int p) {
    switch (p) {
        case 0:
        case 1: return GolemOverlayTab::Display;
        case 2: return GolemOverlayTab::Controls;
        case 3: return GolemOverlayTab::Mods;
        case 4: return GolemOverlayTab::Saves;
        case 5: return GolemOverlayTab::Audio;
        case 6: return GolemOverlayTab::Debug;
        default: return GolemOverlayTab::QuickMenu;
    }
}

void format_bug_system_info(char *buf, size_t size);

void init_golem_overlay_state() {
    if (g_state_ready) return;
    g_state.theme.preset = GolemThemePreset::Obsidian;
    g_state.theme.ui_scale = std::clamp(port_settings.ui_scale, 0.50f, 1.75f);
    g_state.active_tab = GolemOverlayTab::QuickMenu;

    g_state.host.game_title = "Eternal Ring";
    g_state.host.rom_id = "SLUS-20015";
    g_state.host.platform = GolemPlatform::PS2;
    g_state.host.port_version = "Unified Port";
    g_state.host.allow_presentation_toggle = false;
    g_state.host.show_fast_forward_btn = true;
    g_state.host.show_bug_report_btn = true;
    g_state.host.on_pause_while_open_changed = [](bool pause) {
        port_settings.pause_when_open = pause ? 1 : 0;
        changed();
    };

    g_state.audio.on_toggle_fast_forward = [](bool active) {
        port_set_fast_forward(active ? 1 : 0);
    };

    g_state.saves.slots.resize(1);
    g_state.saves.on_save = [](int slot) {
        port_state_request_save(slot);
        port_overlay_notify_state();
    };
    g_state.saves.on_load = [](int slot) {
        port_state_request_load(slot);
        port_overlay_notify_state();
    };

    g_state.display.custom_page_draw = []() {
        if (GolemUI::BeginCard("CardERDisp", "Window & Display Mode", "Window size, aspect, scaling, and frame pacing", GolemIcon::Display)) {
            display_page();
        }
        GolemUI::EndCard();
        if (GolemUI::BeginCard("CardERGfx", "Graphics & World Enhancements", "16:9 widescreen, FOV, resolution scale, MSAA, and world effects", GolemIcon::Palette)) {
            graphics_page();
        }
        GolemUI::EndCard();
        if (GolemUI::BeginCard("CardEROverlay", "Overlay & Corner HUD", "Pause behavior, FPS counter, and Shift+F8 Debug toggle", GolemIcon::Display)) {
            overlay_section();
        }
        GolemUI::EndCard();
    };

    g_state.audio.custom_page_draw = []() {
        if (GolemUI::BeginCard("CardERAudio", "Sound Output (SPU2)", "Master volume, mute, and device telemetry", GolemIcon::Audio)) {
            audio_section();
        }
        GolemUI::EndCard();
        if (GolemUI::BeginCard("CardERFF", "Fast-Forward (F8)", "Speed multiplier and lockstep audio", GolemIcon::FastForward)) {
            fast_forward_section();
        }
        GolemUI::EndCard();
    };

    g_state.controls.custom_page_draw = []() {
        if (GolemUI::BeginCard("CardERCtrl", "Controls & Input Bindings", "Smart Control Filter, Classic/Modern/MKB, Twin-Stick, and bindings", GolemIcon::Controls)) {
            controls_page();
        }
        GolemUI::EndCard();
    };

    g_state.saves.custom_page_draw = []() {
        if (GolemUI::BeginCard("CardERSaves", "Memory Card & Quick Save States", "PS2 folder memory card + instant save state slots", GolemIcon::Saves)) {
            saves_page();
            ImGui::Spacing();
            ImGui::SetNextItemOpen(true, ImGuiCond_Appearing);
            save_states_section();
        }
        GolemUI::EndCard();
    };

    g_state.mods.custom_page_draw = []() {
        if (GolemUI::BeginCard("CardERMods", "Mod Packs & Loose-File Overrides", "Select loose-file mods from userdata/mods/", GolemIcon::Mods)) {
            gameplay_page();
        }
        GolemUI::EndCard();
    };

    g_state.system.custom_page_draw = []() {
        if (GolemUI::BeginCard("CardERSys", "Configuration & User Data", "Portable settings.json and data folder", GolemIcon::Folder)) {
            ImGui::TextDisabled("Settings file:");
            if (ImFont *mono_f = GolemUI::GetMonoFont()) ImGui::PushFont(mono_f, 0.0f);
            ImGui::TextWrapped("%s", port_settings_path());
            if (GolemUI::GetMonoFont()) ImGui::PopFont();
            ImGui::Spacing();
            if (ImGui::Button("Open userdata/ Folder")) {
                GolemDialog_OpenFolder(port_data_dir());
            }
        }
        GolemUI::EndCard();
        if (GolemUI::BeginCard("CardERAbout", "About Evergrace PC Port", "Unified Golem F1 Overlay", GolemIcon::System)) {
            ImGui::TextUnformatted("island-of-no-return: Eternal Ring on the PC, built over er-decomp");
            ImGui::Separator();
            ImGui::BulletText("The game's code: er-decomp (Eternal Ring semantic C99 + PS2Recomp)");
            ImGui::BulletText("The GS: paraLLEl-GS (Arntzen Software, LGPL-3.0+)");
            ImGui::BulletText("The SPU2: ico-audio, from ico-pc (MIT)");
            ImGui::BulletText("The Verdite layout and mouse indicator: Verdite2 (Voicedrew11, MIT)");
            ImGui::BulletText("Dear ImGui (MIT), cJSON (MIT), SDL2 (zlib)");
        }
        GolemUI::EndCard();
    };

    g_state.debug.custom_draw = []() {
        developer_page();
    };
    g_state.debug.on_open_bug_report = []() {
        port_overlay_open_bug_report();
    };

    g_state.bug_report.on_save_ex = [](const char *note, bool inc_shot, bool inc_audio, bool inc_state_json, bool inc_sav) -> bool {
        char sys_info[1024];
        char saved_zip[1280];
        format_bug_system_info(sys_info, sizeof(sys_info));
        port_bug_report_save(note, sys_info, inc_shot, inc_audio, inc_state_json, inc_sav, saved_zip, sizeof(saved_zip));
        port_overlay_notify_debug();
        return true;
    };
    g_state.bug_report.on_cancel = []() {
        port_bug_report_cancel();
    };

    g_state_ready = true;
}

void sync_golem_overlay_state() {
    init_golem_overlay_state();
    g_state.host.renderer_name = (port_options.renderer == PORT_RENDERER_GS)
        ? "paraLLEl-GS"
        : (renderer ? "PC Renderer (SDL)" : "PC Renderer (Vulkan)");
    g_state.host.pause_while_open = (port_settings.pause_when_open != 0);
    g_state.host.game_is_paused = (port_overlay_paused() != 0);

    g_state.audio.fast_forward_active = (port_fast_forward() != 0);
    g_state.audio.fast_forward_speed = port_fast_forward_target_speed();
    g_state.hud.fast_forward_active = g_state.audio.fast_forward_active;
    g_state.hud.fast_forward_speed = g_state.audio.fast_forward_speed;

    g_state.saves.active_slot = port_settings.save_slot;
    if (g_state.saves.slots.size() == 1) {
        g_state.saves.slots[0].slot_index = port_settings.save_slot;
        g_state.saves.slots[0].exists = (port_state_exists(port_settings.save_slot) != 0);
    }

    if (g_state.hotkeys.entries.empty()) {
        char k_save[64], k_load[64], k_fps[64], k_bug[64];
        key_name(ACTION_QUICK_SAVE, k_save, sizeof(k_save));
        key_name(ACTION_QUICK_LOAD, k_load, sizeof(k_load));
        key_name(ACTION_SHOW_FPS, k_fps, sizeof(k_fps));
        key_name(ACTION_BUG_REPORT, k_bug, sizeof(k_bug));
        g_state.hotkeys.entries = {
            {"overlay",    "Settings Menu",     "Toggle F1 settings overlay",        "F1",      "F1",      false},
            {"quicksave",  "Quick Save",        "Save state into active slot",       k_save,    "F5",      false},
            {"fastfwd",    "Fast-Forward",      "Toggle EE/SPU2 speed-up",           "F8",      "F8",      false},
            {"quickload",  "Quick Load",        "Load state from active slot",       k_load,    "F9",      false},
            {"showfps",    "FPS Counter",       "Toggle top-right FPS readout",      k_fps,     k_fps,     false},
            {"fullscreen", "Toggle Fullscreen", "Switch Windowed / Fullscreen",      "F11",     "F11",     false},
            {"profiler",   "Frame Profiler",    "Toggle live EE/GS/VU1 profiler",    "Shift+P", "Shift+P", false},
        };
        if (GolemOverlay_IsBugReportingEnabled()) {
            g_state.hotkeys.entries.push_back(
                {"bugreport",  "Bug Report",        "Capture screenshot + 20s audio ZIP",k_bug,     "F12",     false});
        }
    }

    uint64_t now_c = SDL_GetPerformanceCounter();
    uint64_t freq = SDL_GetPerformanceFrequency();
    if (g_last_perf_counter != 0 && freq > 0) {
        float dt_ms = (float)(((double)(now_c - g_last_perf_counter) * 1000.0) / (double)freq);
        g_state.debug.frame_time_ms = dt_ms;
        g_state.debug.fps = (float)port_video_pictures_per_second();
        if (g_state.debug.fps <= 0.1f && dt_ms > 0.05f) g_state.debug.fps = 1000.0f / dt_ms;
        g_state.debug.frame_times[g_state.debug.frame_time_offset] = dt_ms;
        g_state.debug.frame_time_offset = (g_state.debug.frame_time_offset + 1) % 120;
    }
    g_last_perf_counter = now_c;
    g_state.debug.frame_count = port_vblank_count();
    g_state.debug.dl_or_draw_calls = rd_stats.draws;
}

void draw_golem_overlay_shell(bool docked) {
    sync_golem_overlay_state();
    unsigned acts = GolemOverlay_RenderMain(g_state, docked, SDL_GetTicks());
    if (g_state.theme_inspector_open) {
        if (GolemOverlay_RenderThemeInspector(g_state, &g_state.theme_inspector_open)) {
            acts |= GOLEM_ACT_THEME_CHANGED;
        }
    }
    if (acts & GOLEM_ACT_THEME_CHANGED) {
        port_settings.ui_scale = std::round(std::clamp(g_state.theme.ui_scale, 0.50f, 1.75f) * 20.0f) / 20.0f;
        GolemOverlay_ApplyTheme(g_state.theme);
        changed();
    }
    if (acts & GOLEM_ACT_RESET_PORT) {
        port_settings_save();
        set_open(false);
        relaunch_current_process();
        SDL_Event q{};
        q.type = SDL_QUIT;
        SDL_PushEvent(&q);
        return;
    }
    if (acts & GOLEM_ACT_QUIT_PORT) {
        port_settings_save();
        set_open(false);
        if (!port_overlay_handle_quit()) {
            SDL_Event q{};
            q.type = SDL_QUIT;
            SDL_PushEvent(&q);
        }
        return;
    }
    if (acts & GOLEM_ACT_CLOSE_OVERLAY) {
        set_open(false);
    }
}

void settings_window(bool docked) {
    draw_golem_overlay_shell(docked);
}

void about_window(bool) {}

void clamp_window_to_viewport() {
    const ImGuiViewport *viewport = ImGui::GetMainViewport();
    ImVec2 work_pos = viewport->WorkPos;
    ImVec2 work_size = viewport->WorkSize;
    if (work_size.x <= 0.0f || work_size.y <= 0.0f)
        return;
    ImVec2 pos = ImGui::GetWindowPos();
    ImVec2 size = ImGui::GetWindowSize();
    float max_w = work_size.x > 32.0f ? work_size.x - 16.0f : work_size.x;
    float max_h = work_size.y > 32.0f ? work_size.y - 16.0f : work_size.y;
    ImVec2 clamped_size = size;
    if (clamped_size.x > max_w) clamped_size.x = max_w;
    if (clamped_size.y > max_h) clamped_size.y = max_h;
    if (clamped_size.x != size.x || clamped_size.y != size.y)
        ImGui::SetWindowSize(clamped_size);
    float max_x = work_pos.x + (work_size.x > clamped_size.x ? work_size.x - clamped_size.x : 0.0f);
    float max_y = work_pos.y + (work_size.y > clamped_size.y ? work_size.y - clamped_size.y : 0.0f);
    ImVec2 clamped_pos = pos;
    if (clamped_pos.x < work_pos.x) clamped_pos.x = work_pos.x;
    if (clamped_pos.x > max_x) clamped_pos.x = max_x;
    if (clamped_pos.y < work_pos.y) clamped_pos.y = work_pos.y;
    if (clamped_pos.y > max_y) clamped_pos.y = max_y;
    if (clamped_pos.x != pos.x || clamped_pos.y != pos.y)
        ImGui::SetWindowPos(clamped_pos);
}

void debug_f8_window(bool docked) {
    PortGameReadout game;
    er_game_readout(&game);
    const ImGuiViewport *viewport = ImGui::GetMainViewport();
    const float sc = current_scale();
    bool open = debug_f8_open;
    ImGuiWindowFlags flags = ImGuiWindowFlags_AlwaysAutoResize;
    if (docked) {
        ImGui::SetNextWindowPos(viewport->WorkPos, ImGuiCond_Always);
        ImGui::SetNextWindowSize(viewport->WorkSize, ImGuiCond_Always);
        ImGui::PushStyleVar(ImGuiStyleVar_WindowRounding, 0.0f);
        ImGui::PushStyleVar(ImGuiStyleVar_WindowBorderSize, 0.0f);
        flags = ImGuiWindowFlags_NoTitleBar | ImGuiWindowFlags_NoResize | ImGuiWindowFlags_NoMove |
                ImGuiWindowFlags_NoCollapse | ImGuiWindowFlags_NoBringToFrontOnFocus;
    } else {
        ImGui::SetNextWindowPos(ImVec2(viewport->WorkPos.x + 24.0f * sc,
                                       viewport->WorkPos.y + 24.0f * sc),
                                ImGuiCond_FirstUseEver);
    }
    bool visible = ImGui::Begin("Debug (F8)", docked ? nullptr : &open, flags);
    if (docked)
        ImGui::PopStyleVar(2);
    if (!visible) {
        ImGui::End();
        if (!open)
            set_debug_f8_open(false);
        return;
    }
    if (!docked)
        clamp_window_to_viewport();
    ImGui::Text("Map: %03d (tag %02X, slot %d)%s", game.map_tag & 0xFF,
                game.map_tag & 0xFF, game.map_slot, game.map_loaded ? "" : " (not loaded)");
    ImGui::Text("Position: %.2f, %.2f, %.2f   heading %.3f", game.x, game.y, game.z, game.heading);
    ImGui::Text("HP %d / %d    MP %d / %d    Level %d    Gold %d", game.hp, game.hp_max, game.mp, game.mp_max,
                game.level, game.gold);
    ImGui::TextDisabled("Frame %u   vblank %llu   status %08X   menu %d", game.frame,
                        (unsigned long long)port_vblank_count(), game.status, game.menu);
    ImGui::Separator();
    ImGui::TextDisabled("Debug overlay mode active (F1 still opens full Settings).");
    if (ImGui::Button("Close (F8)"))
        open = false;
    ImGui::End();
    if (!open)
        set_debug_f8_open(false);
}

void format_bug_system_info(char *buf, size_t size) {
    const char *ren = port_options.renderer == PORT_RENDERER_PC   ? "pc"
                      : port_options.renderer == PORT_RENDERER_GS ? "gs (paraLLEl-GS)"
                                                                  : "none";
    const char *pres = port_options.presenter == PORT_PRESENTER_VULKAN ? "vulkan" : "sdl";
    std::snprintf(buf, size,
                  "Game: evergrace-pc\n"
                  "Platform: %s\n"
                  "CPU cores: %d\n"
                  "System RAM: %d MB\n"
                  "Renderer: %s\n"
                  "Presenter: %s\n"
                  "Native scale: %dx\n"
                  "Widescreen: %s\n"
                  "Frame rate setting: %d\n"
                  "Native draw: %d\n"
                  "VBlank: %llu\n",
                  SDL_GetPlatform(), SDL_GetCPUCount(), SDL_GetSystemRAM(), ren, pres, port_options.native_scale,
                  port_options.widescreen ? "on" : "off", port_options.frame_rate, port_options.native_draw,
                  (unsigned long long)port_vblank_count());
}

void bug_report_window(bool docked) {
    init_golem_overlay_state();
    auto &br = g_state.bug_report;
    br.active = true;
    br.has_shot = bug_shot_taken;
    br.has_audio = (port_bug_report_has_audio() != 0);
    br.has_state_json = (port_bug_report_has_state() != 0);
    br.has_savestate = (port_bug_report_has_sav() != 0);
    br.shot_bytes = br.has_shot ? port_bug_report_shot_bytes() : 0;
    br.audio_bytes = br.has_audio ? port_bug_report_audio_bytes() : 0;
    br.state_json_bytes = br.has_state_json ? port_bug_report_state_bytes() : 0;
    br.savestate_bytes = br.has_savestate ? port_bug_report_sav_bytes() : 0;
    br.base_bytes = port_bug_report_base_bytes();
    br.reports_dir = port_bug_report_folder();

    unsigned acts = GolemOverlay_RenderBugReportModal(g_state, docked);
    if (acts & GOLEM_ACT_CLOSE_OVERLAY) {
        bug_report_open = false;
        update_controls_block();
        set_text_input(false);
    }
}

void menu_bar(bool docked) {
    if (!ImGui::BeginMainMenuBar())
        return;
    if (docked) {
        if (ImGui::MenuItem("Settings", nullptr, show_settings && !show_about)) {
            show_settings = true;
            show_about = false;
        }
        if (ImGui::MenuItem("About", nullptr, show_about)) {
            show_about = true;
            show_settings = false;
        }
    } else {
        ImGui::MenuItem("Settings", nullptr, &show_settings);
        ImGui::MenuItem("About", nullptr, &show_about);
    }
    char ff_label[40];
    if (port_fast_forward())
        std::snprintf(ff_label, sizeof(ff_label), "Fast-Forward %.1fx (F8)", port_fast_forward_target_speed());
    else
        std::snprintf(ff_label, sizeof(ff_label), "Fast-Forward (F8)");
    bool ff_on = port_fast_forward() != 0;
    if (ImGui::MenuItem(ff_label, nullptr, &ff_on))
        port_set_fast_forward(ff_on ? 1 : 0);
    char status[96];
    std::snprintf(status, sizeof(status), "F1 to close%s", port_overlay_paused() ? "   (game paused)" : "");
    ImGui::SameLine(ImGui::GetWindowWidth() - ImGui::CalcTextSize(status).x - 16);
    ImGui::TextDisabled("%s", status);
    ImGui::EndMainMenuBar();
}

// The last save state request's message, a while after its key was pressed
void draw_toast() {
    Uint32 now = SDL_GetTicks();
    if (toast_until == 0 || (int32_t)(toast_until - now) <= 0)
        return;
    const char *text = toast_text();
    float alpha = (int32_t)(toast_until - now) < 400 ? (float)(int32_t)(toast_until - now) / 400.0f : 1.0f;
    const ImGuiViewport *viewport = ImGui::GetMainViewport();
    ImFont *font = ImGui::GetFont();
    float size = viewport->Size.y / 30.0f > 18.0f ? viewport->Size.y / 30.0f : 18.0f;
    ImVec2 extent = font->CalcTextSizeA(size, FLT_MAX, 0.0f, text);
    ImVec2 at((viewport->Size.x - extent.x) * 0.5f, viewport->Size.y * 0.2f);
    ImDrawList *draw = ImGui::GetForegroundDrawList();
    draw->AddRectFilled(ImVec2(at.x - size * 0.6f, at.y - size * 0.3f),
                        ImVec2(at.x + extent.x + size * 0.6f, at.y + extent.y + size * 0.3f),
                        IM_COL32(0, 0, 0, (int)(150 * alpha)), size * 0.3f);
    draw->AddText(font, size, at, IM_COL32(255, 235, 170, (int)(255 * alpha)), text);
}

void draw_fast_forward_badge() {
    if (!port_fast_forward() || overlay_open || shot_mode)
        return;
    char text[32];
    float spd = port_fast_forward_target_speed();
    if (std::fabs(spd - std::round(spd)) < 0.05f)
        std::snprintf(text, sizeof(text), ">> %.0fx", spd);
    else
        std::snprintf(text, sizeof(text), ">> %.1fx", spd);
    const ImGuiViewport *viewport = ImGui::GetMainViewport();
    ImFont *font = ImGui::GetFont();
    float size = viewport->Size.y / 38.0f > 16.0f ? viewport->Size.y / 38.0f : 16.0f;
    ImVec2 extent = font->CalcTextSizeA(size, FLT_MAX, 0.0f, text);
    ImVec2 at(viewport->Pos.x + size * 0.9f, viewport->Pos.y + size * 0.8f);
    ImDrawList *draw = ImGui::GetForegroundDrawList();
    draw->AddRectFilled(ImVec2(at.x - size * 0.45f, at.y - size * 0.2f),
                        ImVec2(at.x + extent.x + size * 0.45f, at.y + extent.y + size * 0.2f),
                        IM_COL32(0, 0, 0, 150), size * 0.25f);
    draw->AddText(font, size, at, IM_COL32(255, 225, 130, 235), text);
}

// "Preparing shaders": the renderer's pipelines made before play (port_gs_shaders_building), the game waiting
bool building_shown() {
    int done, total;
    return port_gs_shaders_building(&done, &total) != 0 && total > 0;
}

void draw_building() {
    int done, total;
    if (!port_gs_shaders_building(&done, &total) || total <= 0)
        return;
    char text[64];
    std::snprintf(text, sizeof(text), "Preparing shaders... %d%%", done * 100 / total);
    const ImGuiViewport *viewport = ImGui::GetMainViewport();
    ImFont *font = ImGui::GetFont();
    float size = viewport->Size.y / 30.0f > 18.0f ? viewport->Size.y / 30.0f : 18.0f;
    ImVec2 extent = font->CalcTextSizeA(size, FLT_MAX, 0.0f, text);
    ImVec2 at((viewport->Size.x - extent.x) * 0.5f, (viewport->Size.y - extent.y) * 0.5f);
    ImDrawList *draw = ImGui::GetForegroundDrawList();
    draw->AddRectFilled(ImVec2(at.x - size * 0.5f, at.y - size * 0.25f),
                        ImVec2(at.x + extent.x + size * 0.5f, at.y + extent.y + size * 0.25f), IM_COL32(0, 0, 0, 150),
                        size * 0.3f);
    draw->AddText(font, size, at, IM_COL32(255, 235, 170, 255), text);
}

// ---- KF4_OVERLAY_SHOT ----------------------------------------------------------------------------
// The pages' ids before November 2026's reorganization, so older scripts still find a page
const struct {
    const char *old_id;
    const char *id;
} page_aliases[] = {{"audio", "general"}, {"interface", "general"}, {"savestates", "saves"},
                    {"mods", "gameplay"}, {"debug", "developer"}};

int page_index(const char *id) {
    for (int i = 0; i < PAGE_COUNT; i++)
        if (std::strcmp(pages[i].id, id) == 0)
            return i;
    return -1;
}

void parse_shots(const char *text) {
    std::string spec = text;
    size_t at = 0;

    while (at < spec.size()) {
        size_t end = spec.find(',', at);
        std::string item = spec.substr(at, end == std::string::npos ? std::string::npos : end - at);
        size_t sign = item.find('@');
        at = end == std::string::npos ? spec.size() : end + 1;
        if (sign == std::string::npos)
            continue;
        std::string name = item.substr(0, sign);
        Shot shot = {-1, std::strtoull(item.c_str() + sign + 1, nullptr, 0)};
        for (int i = 0; i < PAGE_COUNT; i++)
            if (name == pages[i].id)
                shot.page = i;
        for (const auto &alias : page_aliases)
            if (name == alias.old_id)
                shot.page = page_index(alias.id);
        if (name == "closed")
            shot.page = PAGE_COUNT;
        if (name == "map") // the automap mod's full map, the overlay closed
            shot.page = PAGE_COUNT + 1;
        if (name == "mini") // the automap mod's minimap: the overlay closed, one picture a vblank
            shot.page = PAGE_COUNT + 2;
        if (name == "menu") // the game's menu with the extended stats mod's lines: the overlay closed, one a vblank
            shot.page = PAGE_COUNT + 3;
        if (name == "profiler") // the profiler's panel (Shift+P), the overlay closed: one a vblank
            shot.page = PAGE_COUNT + 4;
        if (shot.page < 0) {
            std::fprintf(stderr, "[overlay] KF4_OVERLAY_SHOT: no page called %s (display, graphics, controls, "
                                 "gameplay, saves, general, developer, closed, map, mini, menu, profiler)\n",
                         name.c_str());
            continue;
        }
        shots.push_back(shot);
    }
    shot_mode = !shots.empty();
}

// Opens the page at its vblank; the picture is taken 4 vblanks on, once the windows have their sizes
const uint64_t SHOT_SETTLE = 4;

void shot_open() {
    if (shot_next >= shots.size())
        return;
    const Shot &shot = shots[shot_next];
    if (port_vblank_count() < shot.vblank)
        return;
    profiler_show_for_shot(shot.page == PAGE_COUNT + 4);
    if (shot.page >= PAGE_COUNT) {
        overlay_open = false;
    } else {
        overlay_open = true;
        show_settings = true;
        page = shot.page;
        g_state.active_tab = map_shot_page_to_tab(shot.page);
    }
}

bool shot_due() {
    return ready &&
           (bug_shot_due() || (shot_next < shots.size() && port_vblank_count() >= shots[shot_next].vblank + SHOT_SETTLE));
}

// The window's picture (NULL: it could not be read back) as the next test picture
void shot_write(const uint32_t *pixels, int width, int height) {
    if (bug_shot_due()) {
        if (pixels != nullptr && width > 0 && height > 0)
            bug_shot_taken = port_bug_write_jpeg(bug_shot_path, pixels, (uint32_t)width, (uint32_t)height, 1600, 900,
                                                 82, 350u * 1024u) != 0;
        else
            bug_shot_taken = false;
        if (!bug_shot_taken)
            std::fprintf(stderr, "[bug_report] screenshot capture unavailable for %s\n", bug_shot_path);
        return;
    }
    const Shot &shot = shots[shot_next];
    if (pixels != nullptr) {
        char path[4096];
        if (shot.page > PAGE_COUNT) // the automap's, the menu's and the profiler's: one a vblank
            std::snprintf(path, sizeof(path), "%s/overlay_%s_%llu.png", port_options.dump_dir ? port_options.dump_dir : ".",
                          shot.page == PAGE_COUNT + 1   ? "map"
                          : shot.page == PAGE_COUNT + 2 ? "mini"
                          : shot.page == PAGE_COUNT + 3 ? "menu"
                                                        : "profiler",
                          (unsigned long long)shot.vblank);
        else // (pages has the settings' pages only)
            std::snprintf(path, sizeof(path), "%s/overlay_%s.png", port_options.dump_dir ? port_options.dump_dir : ".",
                          shot.page == PAGE_COUNT ? "closed" : pages[shot.page].id);
        if (port_png_write(path, pixels, (uint32_t)width, (uint32_t)height))
            std::fprintf(stderr, "[overlay] vblank %llu: %dx%d, %s\n", (unsigned long long)port_vblank_count(), width,
                         height, path);
    }
    shot_next++;
    // the last picture taken, settings.json is written back at exit, so a test sees it round-trip
    if (shot_next == shots.size())
        port_settings_changed();
}

void shot_take() {
    if (!shot_due())
        return;
    int width = 0, height = 0;
    SDL_GetRendererOutputSize(renderer, &width, &height);
    std::vector<uint32_t> pixels((size_t)width * height);
    if (SDL_RenderReadPixels(renderer, nullptr, SDL_PIXELFORMAT_ABGR8888, pixels.data(), width * 4) != 0) {
        std::fprintf(stderr, "[overlay] cannot read the window back: %s\n", SDL_GetError());
        shot_write(nullptr, 0, 0);
    } else {
        shot_write(pixels.data(), width, height);
    }
}

#ifdef KF4_HAVE_VULKAN_PRESENTER
// The mouse indicator's squares (port_controls_draw) into ImGui's draw list, under the windows
void fill_rect(void *context, int x, int y, int width, int height, unsigned int rgba) {
    ImDrawList *list = static_cast<ImDrawList *>(context);
    ImVec2 scale = ImGui::GetIO().DisplayFramebufferScale;
    float sx = scale.x > 0.0f ? scale.x : 1.0f, sy = scale.y > 0.0f ? scale.y : 1.0f;
    list->AddRectFilled(ImVec2(x / sx, y / sy), ImVec2((x + width) / sx, (y + height) / sy), rgba);
}
#endif

bool shot_pending() {
    return bug_shot_due() || (shot_next < shots.size() && port_vblank_count() >= shots[shot_next].vblank);
}

bool is_input_event(Uint32 type) {
    switch (type) {
    case SDL_KEYDOWN:
    case SDL_KEYUP:
    case SDL_TEXTINPUT:
    case SDL_TEXTEDITING:
    case SDL_MOUSEMOTION:
    case SDL_MOUSEBUTTONDOWN:
    case SDL_MOUSEBUTTONUP:
    case SDL_MOUSEWHEEL:
    case SDL_CONTROLLERBUTTONDOWN:
    case SDL_CONTROLLERBUTTONUP:
    case SDL_CONTROLLERAXISMOTION:
        return true;
    default:
        return false;
    }
}

bool mouse_idle_hidden() {
    return !has_mouse_activity || (Uint32)(SDL_GetTicks() - last_mouse_activity_ticks) >= 1000u;
}

bool menu_cursor_visible() {
    if (!ready || shot_mode || want_ext_window() || mouse_idle_hidden())
        return false;
    return overlay_open || debug_f8_open || bug_report_open ||
           (!port_controls_mouse_captured() && !port_controls_in_gameplay());
}

void update_mouse_cursor_idle() {
    if (!ready)
        return;
    const bool captured = port_controls_mouse_captured() != 0;
    if (!captured) {
        int mx = 0, my = 0;
        Uint32 btn = SDL_GetMouseState(&mx, &my);
        if (last_poll_mx == -99999) {
            last_poll_mx = mx;
            last_poll_my = my;
            last_poll_mbtn = btn;
        } else if (mx != last_poll_mx || my != last_poll_my || btn != last_poll_mbtn) {
            last_poll_mx = mx;
            last_poll_my = my;
            last_poll_mbtn = btn;
            port_overlay_note_mouse_activity();
        }
    } else {
        last_poll_mx = -99999;
    }

    const bool idle_hidden = mouse_idle_hidden();
    const bool custom_cur = menu_cursor_visible();
    const bool want_os_cursor = !captured && !idle_hidden && !custom_cur;

    auto apply_imgui_cursor_flag = [&](ImGuiContext *ctx) {
        if (ctx == nullptr)
            return;
        ImGuiContext *prev = ImGui::GetCurrentContext();
        ImGui::SetCurrentContext(ctx);
        ImGuiIO &cio = ImGui::GetIO();
        if (captured || idle_hidden || custom_cur) {
            cio.ConfigFlags |= ImGuiConfigFlags_NoMouseCursorChange;
        } else {
            cio.ConfigFlags &= ~ImGuiConfigFlags_NoMouseCursorChange;
        }
        ImGui::SetCurrentContext(prev != nullptr ? prev : main_ctx);
    };
    apply_imgui_cursor_flag(main_ctx);
    apply_imgui_cursor_flag(ext_ctx);

    int want_sdl = want_os_cursor ? SDL_ENABLE : SDL_DISABLE;
    if (SDL_ShowCursor(SDL_QUERY) != want_sdl) {
        SDL_ShowCursor(want_sdl);
    }
}

ImFontAtlasRectId cursor_rect_id = ImFontAtlasRectId_Invalid;

void ensure_custom_cursor_rect() {
    ImFontAtlas *atlas = ImGui::GetIO().Fonts;
    if (atlas == nullptr)
        return;
    atlas->TexPixelsUseColors = true;
    if (atlas->TexData != nullptr)
        atlas->TexData->UseColors = true;
    ImFontAtlasRect r;
    if (cursor_rect_id != ImFontAtlasRectId_Invalid && atlas->GetCustomRect(cursor_rect_id, &r))
        return;
    cursor_rect_id = atlas->AddCustomRect(CURSOR_TEX_W, CURSOR_TEX_H, &r);
    if (cursor_rect_id == ImFontAtlasRectId_Invalid || atlas->TexData == nullptr)
        return;
    ImTextureData *tex = atlas->TexData;
    tex->UseColors = true;
    if (tex->Format == ImTextureFormat_RGBA32 && tex->Pixels != nullptr) {
        for (int row = 0; row < CURSOR_TEX_H; row++) {
            ImU32 *dst = (ImU32 *)tex->GetPixelsAt(r.x, r.y + row);
            std::memcpy(dst, &cursor_tex_rgba[row * CURSOR_TEX_W], sizeof(uint32_t) * CURSOR_TEX_W);
        }
    }
}

void draw_custom_cursor() {
    if (!menu_cursor_visible())
        return;
    ImGui::SetMouseCursor(ImGuiMouseCursor_None);
    ImGuiIO &io = ImGui::GetIO();
    ImFontAtlas *atlas = io.Fonts;
    ImFontAtlasRect r;
    if (atlas == nullptr || cursor_rect_id == ImFontAtlasRectId_Invalid || !atlas->GetCustomRect(cursor_rect_id, &r))
        return;
    if (!ImGui::IsMousePosValid(&io.MousePos))
        return;
    float disp_h = io.DisplaySize.y > 0.0f ? io.DisplaySize.y : 1080.0f;
    float ui_mult = port_settings.ui_scale > 0.25f ? port_settings.ui_scale : 1.0f;
    float target_h = disp_h * 0.05f * ui_mult;
    float min_h = 36.0f;
    if (target_h < min_h)
        target_h = min_h;
    float target_w = target_h * ((float)CURSOR_TEX_W / (float)CURSOR_TEX_H);
    float hot_x = target_w * CURSOR_HOTSPOT_NORM_X;
    float hot_y = target_h * CURSOR_HOTSPOT_NORM_Y;
    ImVec2 p0(std::round(io.MousePos.x - hot_x), std::round(io.MousePos.y - hot_y));
    ImVec2 p1(std::round(p0.x + target_w), std::round(p0.y + target_h));
    ImDrawList *fg = ImGui::GetForegroundDrawList();
    fg->AddImage(atlas->TexRef, p0, p1, r.uv0, r.uv1, IM_COL32_WHITE);
}

} // namespace

// ---- The port's side -----------------------------------------------------------------------------
extern "C" void port_overlay_init(void *sdl_window, void *sdl_renderer) {
    if (!port_settings_active())
        return;
    window = static_cast<SDL_Window *>(sdl_window);
    renderer = static_cast<SDL_Renderer *>(sdl_renderer);
    if (const char *spec = std::getenv("ER_OVERLAY_SHOT") ? std::getenv("ER_OVERLAY_SHOT")
                                                             : std::getenv("KF4_OVERLAY_SHOT"))
        parse_shots(spec);

    IMGUI_CHECKVERSION();
    main_ctx = ImGui::CreateContext();
    ImGuiIO &io = ImGui::GetIO();
    io.IniFilename = nullptr;
    io.ConfigFlags |= ImGuiConfigFlags_NavEnableKeyboard | ImGuiConfigFlags_NavEnableGamepad;
    init_golem_overlay_state();
    GolemOverlay_InitContext(&g_main_fonts, g_state.theme, window);
    ensure_custom_cursor_rect();
    sync_scale_for_target(window, false, applied_scale, applied_ui_scale);
    bool started;
    if (renderer != nullptr) {
        started = ImGui_ImplSDL2_InitForSDLRenderer(window, renderer) && ImGui_ImplSDLRenderer2_Init(renderer);
    } else {
#ifdef KF4_HAVE_VULKAN_PRESENTER
        started = ImGui_ImplSDL2_InitForVulkan(window) && port_vk_imgui_init();
#else
        started = false;
#endif
    }
    if (!started) {
        std::fprintf(stderr, "[overlay] Dear ImGui did not start: no overlay\n");
        return;
    }
    ImGui_ImplSDL2_SetGamepadMode(ImGui_ImplSDL2_GamepadMode_Manual, nullptr, 0);
    ready = true;
    std::fprintf(stderr, "[overlay] F1 opens the settings\n");
}

extern "C" void port_overlay_note_mouse_activity(void) {
    has_mouse_activity = true;
    last_mouse_activity_ticks = SDL_GetTicks();
}

extern "C" int port_overlay_event(const void *sdl_event) {
    const SDL_Event *event = static_cast<const SDL_Event *>(sdl_event);

    if (!ready)
        return 0;
    if ((event->type == SDL_MOUSEMOTION && (event->motion.xrel != 0 || event->motion.yrel != 0)) ||
        event->type == SDL_MOUSEBUTTONDOWN || event->type == SDL_MOUSEBUTTONUP ||
        event->type == SDL_MOUSEWHEEL) {
        port_overlay_note_mouse_activity();
    }
    if (event->type == SDL_WINDOWEVENT && event->window.event == SDL_WINDOWEVENT_CLOSE) {
        if (ext_win != nullptr && event->window.windowID == ext_win_id) {
            if (bug_report_open) {
                port_bug_report_cancel();
                bug_report_open = false;
                update_controls_block();
                set_text_input(false);
            } else if (overlay_open) {
                set_open(false);
            } else if (debug_f8_open) {
                set_debug_f8_open(false);
            }
            hide_ext_window();
            return 1;
        }
        if (ext_win != nullptr && window != nullptr && event->window.windowID == SDL_GetWindowID(window)) {
            if (port_overlay_handle_quit())
                return 1;
            destroy_ext_window();
            SDL_Event q{};
            q.type = SDL_QUIT;
            SDL_PushEvent(&q);
            return 1;
        }
    }
    auto active_want_text_input = []() {
        ImGuiContext *ctx = (ext_shown && ext_ctx != nullptr) ? ext_ctx : main_ctx;
        if (ctx == nullptr)
            return false;
        ImGuiContext *prev = ImGui::GetCurrentContext();
        ImGui::SetCurrentContext(ctx);
        bool want = ImGui::GetIO().WantTextInput;
        ImGui::SetCurrentContext(prev != nullptr ? prev : main_ctx);
        return want;
    };
    if (event->type == SDL_KEYDOWN && !event->key.repeat) {
        SDL_Scancode key = event->key.keysym.scancode;
        if ((key == SDL_SCANCODE_F1 && !bug_report_open) ||
            (overlay_open && key == SDL_SCANCODE_ESCAPE && !active_want_text_input())) {
            set_open(!overlay_open);
            return 1;
        }
        if (key == SDL_SCANCODE_F8 && !active_want_text_input() && !bug_report_open) {
            if ((event->key.keysym.mod & (KMOD_CTRL | KMOD_SHIFT)) != 0 && port_debug_f8()) {
                set_debug_f8_open(!debug_f8_open);
                return 1;
            }
            toggle_fast_forward();
            return 1;
        }
        if (!overlay_open && debug_f8_open && key == SDL_SCANCODE_ESCAPE && !active_want_text_input()) {
            set_debug_f8_open(false);
            return 1;
        }
        if (bug_report_open && key == SDL_SCANCODE_ESCAPE && !active_want_text_input()) {
            port_bug_report_cancel();
            bug_report_open = false;
            update_controls_block();
            set_text_input(false);
            return 1;
        }
        if (key == SDL_SCANCODE_F11) {
            if (port_settings.display_mode == 2 || port_settings.fullscreen) {
                port_settings.display_mode = 0;
                port_settings.fullscreen = 0;
                port_settings.window_width = port_settings.render_width;
                port_settings.window_height = (port_settings.render_height > 0)
                                                  ? (port_settings.render_height < 448 ? 448 : port_settings.render_height)
                                                  : 448;
            } else {
                port_settings.display_mode = 2;
                port_settings.fullscreen = 1;
            }
            port_video_apply_settings();
            changed();
            if (!want_ext_window())
                hide_ext_window();
            return 1;
        }
        if (!active_want_text_input() && profiler_key(*event))
            return 1;
    }
    if (event->type == SDL_KEYUP &&
        (event->key.keysym.scancode == SDL_SCANCODE_F1 || event->key.keysym.scancode == SDL_SCANCODE_F11 ||
         event->key.keysym.scancode == SDL_SCANCODE_F8))
        return 1;
    if (event->type == SDL_CONTROLLERDEVICEADDED || event->type == SDL_CONTROLLERDEVICEREMOVED) {
        ImGuiContext *prev = ImGui::GetCurrentContext();
        if (main_ctx != nullptr) {
            ImGui::SetCurrentContext(main_ctx);
            ImGui_ImplSDL2_ProcessEvent(event);
        }
        if (ext_ctx != nullptr) {
            ImGui::SetCurrentContext(ext_ctx);
            ImGui_ImplSDL2_ProcessEvent(event);
        }
        ImGui::SetCurrentContext(prev != nullptr ? prev : main_ctx);
    }
    // closed, it takes nothing more (and ImGui's queue is only emptied by a frame drawn)
    if (!has_interactive_ui())
        return 0;
    if (ext_shown && ext_ctx != nullptr) {
        ImGuiContext *prev = ImGui::GetCurrentContext();
        ImGui::SetCurrentContext(ext_ctx);
        ImGui_ImplSDL2_ProcessEvent(event);
        ImGui::SetCurrentContext(prev != nullptr ? prev : main_ctx);
    } else {
        ImGui_ImplSDL2_ProcessEvent(event);
    }
    return is_input_event(event->type);
}

extern "C" int port_overlay_visible(void) {
    return ready && (overlay_open || debug_f8_open || bug_report_open || shot_pending() ||
                     port_fast_forward() != 0 ||
                     (toast_until != 0 && (int32_t)(toast_until - SDL_GetTicks()) > 0) || building_shown() ||
                     (renderer == nullptr && port_controls_indicator_shown()) || profiler_visible() ||
                     menu_cursor_visible());
}

extern "C" void *port_overlay_draw_data(void) {
    return drawn ? ImGui::GetDrawData() : nullptr;
}

extern "C" int port_overlay_shot_due(void) {
    return shot_due();
}

extern "C" void port_overlay_shot(const unsigned int *rgba, int width, int height) {
    if (shot_due())
        shot_write(rgba, width, height);
}

extern "C" int port_overlay_open(void) {
    return ready && (overlay_open || debug_f8_open || bug_report_open);
}

extern "C" int port_overlay_paused(void) {
    return ready && !shot_mode && ((overlay_open && port_settings.pause_when_open) || bug_report_open);
}

extern "C" void port_overlay_open_bug_report(void) {
    if (!GolemOverlay_IsBugReportingEnabled() || !ready || bug_staging || bug_report_open)
        return;
    if (overlay_open)
        set_open(false);
    if (debug_f8_open)
        set_debug_f8_open(false);
    bug_shot_taken = false;
    bug_staging_start_vblank = port_vblank_count();
    bug_staging_start_ticks = SDL_GetTicks();
    port_bug_report_begin(bug_shot_path, sizeof(bug_shot_path));
    bug_staging = true;
}

extern "C" int port_overlay_handle_quit(void) {
    if (!ready)
        return 0;
    if (bug_staging) {
        port_bug_report_cancel();
        bug_staging = false;
    }
    if (bug_report_open) {
        port_bug_report_cancel();
        bug_report_open = false;
        set_text_input(false);
    }
    return 0;
}

extern "C" void port_overlay_notify_state(void) {
    toast_text = port_state_message;
    toast_until = SDL_GetTicks() + 2500;
}

extern "C" void port_overlay_notify_debug(void) {
    toast_text = port_debug_message;
    toast_until = SDL_GetTicks() + 4000;
}

extern "C" void port_overlay_notify_controls(void) {
    toast_text = port_controls_message;
    toast_until = SDL_GetTicks() + 2000;
}

extern "C" void port_overlay_vblank(void) {
    if (!ready)
        return;
    update_controls_block();
    update_mouse_cursor_idle();
    if (ext_shown && !want_ext_window())
        hide_ext_window();
    profiler_step();             // Shift+P (port/overlay/profiler.cpp)
    if (bug_staging) {
        bool shot_done =
            bug_shot_taken || !port_gs_enabled() || (SDL_GetTicks() - bug_staging_start_ticks) >= 350;
        bool sav_done = port_mpeg_state_busy() != nullptr || port_bug_report_has_sav();
        bool timed_out = (port_vblank_count() - bug_staging_start_vblank) >= 4 &&
                         (SDL_GetTicks() - bug_staging_start_ticks) >= 350;
        if ((shot_done && sav_done) || timed_out)
            open_bug_report_modal();
    }
}

extern "C" void port_overlay_draw(int x, int y, int width, int height) {
    drawn = false;
    if (!ready)
        return;
    ImGui::SetCurrentContext(main_ctx);
    sample_rates();
    port_settings_poll();
    shot_open();
    if (debug_f8_open && !port_debug_f8())
        set_debug_f8_open(false);
    update_mouse_cursor_idle();
    ImGuiIO &io = ImGui::GetIO();
    static int last_imgui_capture_disabled = -1;
    const bool captured = port_controls_mouse_captured() != 0;
    if (last_imgui_capture_disabled != (captured ? 1 : 0)) {
        last_imgui_capture_disabled = captured ? 1 : 0;
        ImGui_ImplSDL2_SetMouseCaptureMode(captured ? ImGui_ImplSDL2_MouseCaptureMode_Disabled
                                                    : ImGui_ImplSDL2_MouseCaptureMode_Enabled);
    }
    if (!port_overlay_visible()) {
        if (ext_shown)
            hide_ext_window();
        set_text_input(false);
        return;
    }
    sync_scale_for_target(window, false, applied_scale, applied_ui_scale);

    // the controller does not steer the overlay while a slot waits for its button, nor until that
    // button is let go (else the press that binds it would also press the slot again)
    bool listening = port_controls_listening(nullptr, nullptr) != 0;

    const bool use_ext = want_ext_window() && ensure_ext_window();
    if (use_ext) {
        bool main_hud = shot_pending() || port_fast_forward() != 0 ||
                        (toast_until != 0 && (int32_t)(toast_until - SDL_GetTicks()) > 0) || building_shown() ||
                        (renderer == nullptr && port_controls_indicator_shown()) || profiler_visible();
        if (main_hud) {
            io.MouseDrawCursor = false;
            if (renderer != nullptr) {
                ImGui_ImplSDLRenderer2_NewFrame();
            } else {
#ifdef KF4_HAVE_VULKAN_PRESENTER
                ImGui_ImplVulkan_NewFrame();
#endif
            }
            ImGui_ImplSDL2_NewFrame();
            ImGui::NewFrame();
            draw_toast();
            draw_fast_forward_badge();
            draw_building();
            profiler_draw(false);
#ifdef KF4_HAVE_VULKAN_PRESENTER
            if (renderer == nullptr)
                port_controls_draw(fill_rect, ImGui::GetBackgroundDrawList(), x, y, width, height);
#else
            (void)x, (void)y, (void)width, (void)height;
#endif
            ImGui::Render();
            if (renderer == nullptr) {
                drawn = true;
            } else {
                ImGui_ImplSDLRenderer2_RenderDrawData(ImGui::GetDrawData(), renderer);
                shot_take();
            }
        }

        position_and_show_ext_window(current_ext_mode());
        ImGui::SetCurrentContext(ext_ctx);
        sync_scale_for_target(ext_win, true, ext_applied_scale, ext_applied_ui_scale);
        ImGuiIO &ext_io = ImGui::GetIO();
        ext_io.MouseDrawCursor = false;
        ImGui_ImplSDLRenderer2_NewFrame();
        ImGui_ImplSDL2_NewFrame();
        GolemOverlay_PollGamepadNav(SDL_GetTicks(), listening);
        ImGui::NewFrame();
        if (bug_report_open) {
            bug_report_window(true);
        } else if (overlay_open) {
            draw_golem_overlay_shell(true);
        } else if (debug_f8_open) {
            debug_f8_window(true);
        }
        ImGui::Render();
        SDL_SetRenderDrawColor(ext_ren, 18, 18, 22, 255);
        SDL_RenderClear(ext_ren);
        ImGui_ImplSDLRenderer2_RenderDrawData(ImGui::GetDrawData(), ext_ren);
        SDL_RenderPresent(ext_ren);
        bool want_text = bug_report_open || (port_overlay_open() && ext_io.WantTextInput);
        ImGui::SetCurrentContext(main_ctx);
        set_text_input(want_text);
        if (!want_ext_window())
            hide_ext_window();
        return;
    }

    if (ext_shown)
        hide_ext_window();

    bool show_cursor = menu_cursor_visible();
    if (show_cursor) {
        ensure_custom_cursor_rect();
        ImGui::SetMouseCursor(ImGuiMouseCursor_None);
    }
    io.MouseDrawCursor = false;

    if (renderer != nullptr) {
        ImGui_ImplSDLRenderer2_NewFrame();
    } else {
#ifdef KF4_HAVE_VULKAN_PRESENTER
        ImGui_ImplVulkan_NewFrame();
#endif
    }
    ImGui_ImplSDL2_NewFrame();
    GolemOverlay_PollGamepadNav(SDL_GetTicks(), listening);
    if (show_cursor) {
        int mx = 0, my = 0;
        SDL_GetMouseState(&mx, &my);
        io.AddMousePosEvent((float)mx, (float)my);
    }
    ImGui::NewFrame();
    if (show_cursor) {
        ImGui::SetMouseCursor(ImGuiMouseCursor_None);
    }
    draw_toast();
    draw_fast_forward_badge();
    draw_building();
    profiler_draw(overlay_open);                                // Shift+P (port/overlay/profiler.cpp)
    if (overlay_open) {
        draw_golem_overlay_shell(false);
    }
    if (debug_f8_open)
        debug_f8_window(false);
    if (bug_report_open)
        bug_report_window(false);
#ifdef KF4_HAVE_VULKAN_PRESENTER
    // (SDL_Renderer's window draws the indicator itself, port/platform/video.c)
    if (renderer == nullptr)
        port_controls_draw(fill_rect, ImGui::GetBackgroundDrawList(), x, y, width, height);
#else
    (void)x, (void)y, (void)width, (void)height;
#endif
    draw_custom_cursor();
    ImGui::Render();
    set_text_input(bug_report_open || (port_overlay_open() && io.WantTextInput));
    if (renderer == nullptr) {
        drawn = true; // the presenter records it, and takes the test picture
        return;
    }
    ImGui_ImplSDLRenderer2_RenderDrawData(ImGui::GetDrawData(), renderer);
    shot_take();
}
