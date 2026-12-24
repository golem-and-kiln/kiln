#include "golem_overlay_internal.h"

#if defined(__has_include)
#if __has_include("imgui_internal.h")
#include "imgui_internal.h"
#define GOLEM_HAS_IMGUI_INTERNAL 1
#endif
#endif

#include <SDL.h>
#include <algorithm>
#include <cctype>
#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <mutex>
#include <vector>

#ifdef _WIN32
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <windows.h>
#endif

namespace {

struct TabMeta {
    GolemOverlayTab tab;
    const char* label;
    GolemIcon icon;
};

constexpr TabMeta kTabs[] = {
    {GolemOverlayTab::QuickMenu, "Quick Menu", GolemIcon::Play},
    {GolemOverlayTab::Display,   "Display",    GolemIcon::Display},
    {GolemOverlayTab::Audio,     "Audio",      GolemIcon::Audio},
    {GolemOverlayTab::Controls,  "Controls",   GolemIcon::Controls},
    {GolemOverlayTab::Hotkeys,   "Hotkeys",    GolemIcon::Hotkeys},
    {GolemOverlayTab::Saves,     "Saves",      GolemIcon::Saves},
    {GolemOverlayTab::Mods,      "Mods",       GolemIcon::Mods},
    {GolemOverlayTab::System,    "System",     GolemIcon::System},
    {GolemOverlayTab::Debug,     "Debug",      GolemIcon::Debug},
};

const char* platform_label(GolemPlatform p) {
    switch (p) {
        case GolemPlatform::N64: return "N64";
        case GolemPlatform::PS1: return "PS1";
        case GolemPlatform::PS2: return "PS2";
        default:                 return "PORT";
    }
}

void format_size_bytes(uint64_t bytes, char* out, size_t cap) {
    if (bytes >= 1048576ULL) {
        std::snprintf(out, cap, "%.2f MB", (double)bytes / 1048576.0);
    } else {
        uint64_t kb = (bytes + 512ULL) / 1024ULL;
        if (kb == 0 && bytes > 0) kb = 1;
        std::snprintf(out, cap, "%llu KB", (unsigned long long)kb);
    }
}

bool any_input_capture_active(const GolemOverlayState& st) {
    for (const auto& b : st.controls.custom_bindings) {
        if (b.is_capturing) return true;
    }
    for (const auto& h : st.hotkeys.entries) {
        if (h.capturing) return true;
    }
    return false;
}

#ifdef ImGuiInputTextFlags_WordWrap
int bug_note_wrap_noop(ImGuiInputTextCallbackData*) { return 0; }
#endif

float key_pill_width(const char* key_label, const char* action_label, float s) {
    ImVec2 ks = ImGui::CalcTextSize(key_label);
    ImVec2 as = ImGui::CalcTextSize(action_label);
    float pad_x = 6.0f * s;
    return ks.x + pad_x * 2.0f + 5.0f * s + as.x;
}

void compute_overlay_box(float avail_w, float avail_h, float* out_w, float* out_h) {
    float max_w = std::max(320.0f, (avail_w - 16.0f) * 0.94f);
    float max_h = std::max(240.0f, (avail_h - 16.0f) * 0.93f);
    float target_w = std::min(max_w, max_h * (16.0f / 9.0f));
    float target_h = std::min(max_h, target_w * (10.0f / 16.0f));
    if (out_w) *out_w = target_w;
    if (out_h) *out_h = target_h;
}

/* ---- Filtered Single-Controller Gamepad Navigation --------------------------------------------- */
enum class NavDir : int { None = 0, Up, Down, Left, Right };

NavDir opposite_nav_dir(NavDir d) {
    switch (d) {
        case NavDir::Up:    return NavDir::Down;
        case NavDir::Down:  return NavDir::Up;
        case NavDir::Left:  return NavDir::Right;
        case NavDir::Right: return NavDir::Left;
        default:            return NavDir::None;
    }
}

struct NavStickFilter {
    NavDir active_dir = NavDir::None;
    NavDir blocked_opposite = NavDir::None;
    uint32_t release_ms = 0;

    static constexpr int kEngage = 18000;
    static constexpr int kRelease = 10500;
    static constexpr float kEnterDominance = 1.25f;
    static constexpr float kSwitchDominance = 1.35f;
    static constexpr uint32_t kSnapbackGuardMs = 85u;

    void Reset() {
        active_dir = NavDir::None;
        blocked_opposite = NavDir::None;
        release_ms = 0;
    }

    NavDir Update(int raw_x, int raw_y, uint32_t now_ms) {
        int clamped_x = std::max(-32767, std::min(32767, raw_x));
        int clamped_y = std::max(-32767, std::min(32767, raw_y));
        int ax = std::abs(clamped_x);
        int ay = std::abs(clamped_y);

        if (active_dir != NavDir::None) {
            bool is_horiz = (active_dir == NavDir::Left || active_dir == NavDir::Right);
            int cur_val = is_horiz ? clamped_x : clamped_y;
            int expected_sign = (active_dir == NavDir::Right || active_dir == NavDir::Down) ? 1 : -1;
            int cur_signed = cur_val * expected_sign;
            int perp_abs = is_horiz ? ay : ax;

            if (cur_signed < kRelease) {
                blocked_opposite = opposite_nav_dir(active_dir);
                release_ms = now_ms;
                active_dir = NavDir::None;
            } else if (perp_abs >= kEngage && (float)perp_abs >= (float)cur_signed * kSwitchDominance) {
                active_dir = is_horiz
                    ? (clamped_y < 0 ? NavDir::Up : NavDir::Down)
                    : (clamped_x < 0 ? NavDir::Left : NavDir::Right);
                return active_dir;
            } else {
                return active_dir;
            }
        }

        if (ax < kEngage && ay < kEngage) {
            return NavDir::None;
        }

        NavDir cand = NavDir::None;
        if (ax >= ay && (float)ax >= (float)ay * kEnterDominance && ax >= kEngage) {
            cand = (clamped_x < 0) ? NavDir::Left : NavDir::Right;
        } else if (ay > ax && (float)ay >= (float)ax * kEnterDominance && ay >= kEngage) {
            cand = (clamped_y < 0) ? NavDir::Up : NavDir::Down;
        }
        if (cand == NavDir::None) {
            return NavDir::None;
        }
        if (cand == blocked_opposite && (now_ms - release_ms) < kSnapbackGuardMs) {
            return NavDir::None;
        }
        blocked_opposite = NavDir::None;
        active_dir = cand;
        return active_dir;
    }
};

SDL_GameController* s_nav_controller = nullptr;
SDL_JoystickID s_nav_instance_id = -1;
uint32_t s_last_ctrl_scan_ms = 0;
int s_last_joy_count = -1;
bool s_quiet_until_release = false;
uint32_t s_quiet_start_ms = 0;
NavStickFilter s_stick_filter;

bool str_contains_ci(const char* hay, const char* needle) {
    if (!hay || !needle || !needle[0]) return false;
    size_t nlen = std::strlen(needle);
    for (const char* p = hay; *p; ++p) {
        size_t i = 0;
        while (i < nlen && p[i] &&
               std::tolower(static_cast<unsigned char>(p[i])) ==
                   std::tolower(static_cast<unsigned char>(needle[i]))) {
            ++i;
        }
        if (i == nlen) return true;
    }
    return false;
}

bool is_non_gamepad_sensor_device(const char* name) {
    if (!name || !name[0]) return false;
    return str_contains_ci(name, "motion") ||
           str_contains_ci(name, "gyro") ||
           str_contains_ci(name, "imu") ||
           str_contains_ci(name, "touchpad") ||
           str_contains_ci(name, "accel") ||
           str_contains_ci(name, "sensor");
}

int score_controller_name(const char* name) {
    if (!name || !name[0]) return 10;
    if (str_contains_ci(name, "steam virtual gamepad")) return 120;
    if (str_contains_ci(name, "steam deck")) return 80;
    if (str_contains_ci(name, "xinput") || str_contains_ci(name, "xbox") || str_contains_ci(name, "valve")) return 60;
    return 20;
}

SDL_GameController* ensure_nav_controller(uint32_t now_ms) {
    if (SDL_WasInit(SDL_INIT_GAMECONTROLLER) == 0) {
        if (SDL_InitSubSystem(SDL_INIT_GAMECONTROLLER) != 0) {
            return nullptr;
        }
    }

    int joy_count = SDL_NumJoysticks();
    bool attached = s_nav_controller && SDL_GameControllerGetAttached(s_nav_controller);
    bool need_scan = !attached || joy_count != s_last_joy_count || (now_ms - s_last_ctrl_scan_ms) >= 350u;
    if (!need_scan) {
        return s_nav_controller;
    }

    s_last_ctrl_scan_ms = now_ms;
    s_last_joy_count = joy_count;

    int best_idx = -1;
    int best_score = -1;
    for (int i = 0; i < joy_count; ++i) {
        if (!SDL_IsGameController(i)) continue;
        const char* name = SDL_GameControllerNameForIndex(i);
        if (!name || !name[0]) name = SDL_JoystickNameForIndex(i);
        if (is_non_gamepad_sensor_device(name)) continue;
        int sc = score_controller_name(name);
        if (sc > best_score) {
            best_score = sc;
            best_idx = i;
        }
    }

    if (best_idx < 0) {
        if (s_nav_controller) {
            SDL_GameControllerClose(s_nav_controller);
            s_nav_controller = nullptr;
            s_nav_instance_id = -1;
        }
        return nullptr;
    }

    SDL_JoystickID best_id = SDL_JoystickGetDeviceInstanceID(best_idx);
    if (attached && best_id >= 0 && best_id == s_nav_instance_id) {
        return s_nav_controller;
    }

    if (s_nav_controller) {
        SDL_GameControllerClose(s_nav_controller);
        s_nav_controller = nullptr;
        s_nav_instance_id = -1;
    }

    s_nav_controller = SDL_GameControllerOpen(best_idx);
    if (s_nav_controller) {
        SDL_Joystick* joy = SDL_GameControllerGetJoystick(s_nav_controller);
        s_nav_instance_id = joy ? SDL_JoystickInstanceID(joy) : best_id;
    }
    return s_nav_controller;
}

void clear_all_imgui_gamepad_keys(ImGuiIO& io) {
    static constexpr ImGuiKey kDigitalKeys[] = {
        ImGuiKey_GamepadStart,
        ImGuiKey_GamepadBack,
        ImGuiKey_GamepadFaceLeft,
        ImGuiKey_GamepadFaceRight,
        ImGuiKey_GamepadFaceUp,
        ImGuiKey_GamepadFaceDown,
        ImGuiKey_GamepadDpadLeft,
        ImGuiKey_GamepadDpadRight,
        ImGuiKey_GamepadDpadUp,
        ImGuiKey_GamepadDpadDown,
        ImGuiKey_GamepadL1,
        ImGuiKey_GamepadR1,
        ImGuiKey_GamepadL3,
        ImGuiKey_GamepadR3,
    };
    static constexpr ImGuiKey kAnalogKeys[] = {
        ImGuiKey_GamepadL2,
        ImGuiKey_GamepadR2,
        ImGuiKey_GamepadLStickLeft,
        ImGuiKey_GamepadLStickRight,
        ImGuiKey_GamepadLStickUp,
        ImGuiKey_GamepadLStickDown,
        ImGuiKey_GamepadRStickLeft,
        ImGuiKey_GamepadRStickRight,
        ImGuiKey_GamepadRStickUp,
        ImGuiKey_GamepadRStickDown,
    };
    for (ImGuiKey k : kDigitalKeys) {
        io.AddKeyEvent(k, false);
    }
    for (ImGuiKey k : kAnalogKeys) {
        io.AddKeyAnalogEvent(k, false, 0.0f);
    }
}

bool any_digital_nav_button_held(SDL_GameController* gc) {
    if (!gc) return false;
    static constexpr SDL_GameControllerButton kButtons[] = {
        SDL_CONTROLLER_BUTTON_A,
        SDL_CONTROLLER_BUTTON_B,
        SDL_CONTROLLER_BUTTON_X,
        SDL_CONTROLLER_BUTTON_Y,
        SDL_CONTROLLER_BUTTON_BACK,
        SDL_CONTROLLER_BUTTON_START,
        SDL_CONTROLLER_BUTTON_LEFTSTICK,
        SDL_CONTROLLER_BUTTON_RIGHTSTICK,
        SDL_CONTROLLER_BUTTON_LEFTSHOULDER,
        SDL_CONTROLLER_BUTTON_RIGHTSHOULDER,
        SDL_CONTROLLER_BUTTON_DPAD_UP,
        SDL_CONTROLLER_BUTTON_DPAD_DOWN,
        SDL_CONTROLLER_BUTTON_DPAD_LEFT,
        SDL_CONTROLLER_BUTTON_DPAD_RIGHT,
    };
    for (SDL_GameControllerButton b : kButtons) {
        if (SDL_GameControllerGetButton(gc, b) != 0) {
            return true;
        }
    }
    return false;
}

} // namespace

void GolemOverlay_ResetGamepadNav(bool wait_for_release, uint32_t now_ms) {
    s_quiet_until_release = wait_for_release;
    s_quiet_start_ms = now_ms;
    s_stick_filter.Reset();
}

void GolemOverlay_ShutdownGamepadNav(void) {
    s_quiet_until_release = false;
    s_stick_filter.Reset();
    if (s_nav_controller) {
        SDL_GameControllerClose(s_nav_controller);
        s_nav_controller = nullptr;
        s_nav_instance_id = -1;
    }
    s_last_joy_count = -1;
}

void GolemOverlay_PollGamepadNav(uint32_t now_ms, bool suppress_input) {
    ImGuiIO& io = ImGui::GetIO();
    SDL_GameControllerUpdate();
    SDL_GameController* gc = ensure_nav_controller(now_ms);
    if (!gc) {
        io.BackendFlags &= ~ImGuiBackendFlags_HasGamepad;
        s_quiet_until_release = false;
        s_stick_filter.Reset();
        clear_all_imgui_gamepad_keys(io);
        return;
    }

    io.BackendFlags |= ImGuiBackendFlags_HasGamepad;
    io.ConfigFlags |= ImGuiConfigFlags_NavEnableGamepad;

    if (suppress_input) {
        s_quiet_until_release = true;
        s_quiet_start_ms = now_ms;
        s_stick_filter.Reset();
        clear_all_imgui_gamepad_keys(io);
        return;
    }

    if (s_quiet_until_release) {
        bool held = any_digital_nav_button_held(gc);
        if (!held || (now_ms - s_quiet_start_ms) >= 350u) {
            s_quiet_until_release = false;
        } else {
            s_stick_filter.Reset();
            clear_all_imgui_gamepad_keys(io);
            return;
        }
    }

    const int lx = SDL_GameControllerGetAxis(gc, SDL_CONTROLLER_AXIS_LEFTX);
    const int ly = SDL_GameControllerGetAxis(gc, SDL_CONTROLLER_AXIS_LEFTY);
    const NavDir stick_dir = s_stick_filter.Update(lx, ly, now_ms);

    const bool dpad_up    = SDL_GameControllerGetButton(gc, SDL_CONTROLLER_BUTTON_DPAD_UP) != 0;
    const bool dpad_down  = SDL_GameControllerGetButton(gc, SDL_CONTROLLER_BUTTON_DPAD_DOWN) != 0;
    const bool dpad_left  = SDL_GameControllerGetButton(gc, SDL_CONTROLLER_BUTTON_DPAD_LEFT) != 0;
    const bool dpad_right = SDL_GameControllerGetButton(gc, SDL_CONTROLLER_BUTTON_DPAD_RIGHT) != 0;

    io.AddKeyEvent(ImGuiKey_GamepadDpadUp,    dpad_up    || (stick_dir == NavDir::Up));
    io.AddKeyEvent(ImGuiKey_GamepadDpadDown,  dpad_down  || (stick_dir == NavDir::Down));
    io.AddKeyEvent(ImGuiKey_GamepadDpadLeft,  dpad_left  || (stick_dir == NavDir::Left));
    io.AddKeyEvent(ImGuiKey_GamepadDpadRight, dpad_right || (stick_dir == NavDir::Right));

    io.AddKeyEvent(ImGuiKey_GamepadFaceDown,  SDL_GameControllerGetButton(gc, SDL_CONTROLLER_BUTTON_A) != 0);
    io.AddKeyEvent(ImGuiKey_GamepadFaceRight, SDL_GameControllerGetButton(gc, SDL_CONTROLLER_BUTTON_B) != 0);
    io.AddKeyEvent(ImGuiKey_GamepadFaceLeft,  SDL_GameControllerGetButton(gc, SDL_CONTROLLER_BUTTON_X) != 0);
    io.AddKeyEvent(ImGuiKey_GamepadFaceUp,    SDL_GameControllerGetButton(gc, SDL_CONTROLLER_BUTTON_Y) != 0);
    io.AddKeyEvent(ImGuiKey_GamepadL1,        SDL_GameControllerGetButton(gc, SDL_CONTROLLER_BUTTON_LEFTSHOULDER) != 0);
    io.AddKeyEvent(ImGuiKey_GamepadR1,        SDL_GameControllerGetButton(gc, SDL_CONTROLLER_BUTTON_RIGHTSHOULDER) != 0);
    io.AddKeyEvent(ImGuiKey_GamepadStart,     SDL_GameControllerGetButton(gc, SDL_CONTROLLER_BUTTON_START) != 0);
    io.AddKeyEvent(ImGuiKey_GamepadBack,      SDL_GameControllerGetButton(gc, SDL_CONTROLLER_BUTTON_BACK) != 0);
    io.AddKeyEvent(ImGuiKey_GamepadL3,        SDL_GameControllerGetButton(gc, SDL_CONTROLLER_BUTTON_LEFTSTICK) != 0);
    io.AddKeyEvent(ImGuiKey_GamepadR3,        SDL_GameControllerGetButton(gc, SDL_CONTROLLER_BUTTON_RIGHTSTICK) != 0);

    io.AddKeyAnalogEvent(ImGuiKey_GamepadL2,          false, 0.0f);
    io.AddKeyAnalogEvent(ImGuiKey_GamepadR2,          false, 0.0f);
    io.AddKeyAnalogEvent(ImGuiKey_GamepadLStickLeft,  false, 0.0f);
    io.AddKeyAnalogEvent(ImGuiKey_GamepadLStickRight, false, 0.0f);
    io.AddKeyAnalogEvent(ImGuiKey_GamepadLStickUp,    false, 0.0f);
    io.AddKeyAnalogEvent(ImGuiKey_GamepadLStickDown,  false, 0.0f);
    io.AddKeyAnalogEvent(ImGuiKey_GamepadRStickLeft,  false, 0.0f);
    io.AddKeyAnalogEvent(ImGuiKey_GamepadRStickRight, false, 0.0f);
    io.AddKeyAnalogEvent(ImGuiKey_GamepadRStickUp,    false, 0.0f);
    io.AddKeyAnalogEvent(ImGuiKey_GamepadRStickDown,  false, 0.0f);
}

bool GolemOverlay_IsBugReportingEnabled(void) {
    const char* v = std::getenv("GOLEM_BUG_REPORT_ENABLED");
    if (!v || !v[0]) return false;
    if (v[0] == '1' && v[1] == '\0') return true;
    auto eq_ci = [](const char* a, const char* b) {
        while (*a && *b) {
            if (std::tolower(static_cast<unsigned char>(*a)) != std::tolower(static_cast<unsigned char>(*b))) return false;
            ++a;
            ++b;
        }
        return *a == '\0' && *b == '\0';
    };
    return eq_ci(v, "true") || eq_ci(v, "yes") || eq_ci(v, "on");
}

float GolemOverlay_ComputeResolutionScale(float target_ovl_w, float target_ovl_h) {
    float eff_h = std::min(target_ovl_h, target_ovl_w * (9.0f / 16.0f));
    if (eff_h <= 1.0f) return 1.0f;
    return std::clamp(eff_h / 580.0f, 0.85f, 4.5f);
}

void GolemOverlay_GetRecommendedWindowSize(void* ref_sdl_window, bool bug_report_modal, int* out_w, int* out_h) {
    int disp = ref_sdl_window ? SDL_GetWindowDisplayIndex(static_cast<SDL_Window*>(ref_sdl_window)) : 0;
    if (disp < 0) disp = 0;

    SDL_Rect usable{0, 0, 1920, 1080};
    if (SDL_GetDisplayUsableBounds(disp, &usable) != 0 || usable.w <= 0 || usable.h <= 0) {
        SDL_DisplayMode dm{};
        if (SDL_GetCurrentDisplayMode(disp, &dm) == 0 && dm.w > 0 && dm.h > 0) {
            usable = {0, 0, dm.w, dm.h};
        }
    }

    int rw = 0;
    int rh = 0;
    if (bug_report_modal) {
        const float eff_h = std::min((float)usable.h * 0.90f, (float)usable.w * 0.92f * (9.0f / 16.0f));
        rw = (int)std::lround(eff_h * 1.52f);
        rh = (int)std::lround(eff_h * 0.98f);
    } else {
        float tw = 0.0f, th = 0.0f;
        compute_overlay_box((float)usable.w, (float)usable.h, &tw, &th);
        rw = (int)std::lround(tw);
        rh = (int)std::lround(th);
    }
    const int max_w = std::max(640, usable.w - 32);
    const int max_h = std::max(420, usable.h - 32);
    if (out_w) *out_w = std::clamp(rw, 640, max_w);
    if (out_h) *out_h = std::clamp(rh, 420, max_h);
}

bool GolemOverlay_SyncScaleForSize(GolemThemeConfig& theme, float ref_w, float ref_h, bool docked_fill_viewport) {
    if (ref_w <= 1.0f || ref_h <= 1.0f) return false;
    float ovl_w = ref_w;
    float ovl_h = ref_h;
    if (!docked_fill_viewport) {
        compute_overlay_box(ref_w, ref_h, &ovl_w, &ovl_h);
    }
    const float new_dpi = GolemOverlay_ComputeResolutionScale(ovl_w, ovl_h);
    const float target_total = std::clamp(theme.ui_scale, 0.50f, 1.75f) * std::clamp(new_dpi, 0.75f, 4.5f);
    const float current_total = ImGui::GetStyle().FontScaleMain;
    if (std::fabs(theme.dpi_scale - new_dpi) > 0.01f || std::fabs(current_total - target_total) > 0.01f) {
        theme.dpi_scale = new_dpi;
        GolemOverlay_ApplyTheme(theme);
        return true;
    }
    return false;
}

#ifdef _WIN32
static BOOL CALLBACK enum_stamp_window_icon_cb(HWND hwnd, LPARAM lparam) {
    struct IconCtx {
        DWORD pid;
        HICON big_icon;
        HICON small_icon;
        std::vector<HWND>* stamped;
    };
    auto* ctx = reinterpret_cast<IconCtx*>(lparam);
    DWORD wpid = 0;
    GetWindowThreadProcessId(hwnd, &wpid);
    if (wpid != ctx->pid) return TRUE;
    if (!IsWindowVisible(hwnd) && GetWindow(hwnd, GW_OWNER) != nullptr) return TRUE;
    if (std::find(ctx->stamped->begin(), ctx->stamped->end(), hwnd) != ctx->stamped->end()) {
        return TRUE;
    }
    if (ctx->big_icon) SendMessageW(hwnd, WM_SETICON, ICON_BIG, reinterpret_cast<LPARAM>(ctx->big_icon));
    if (ctx->small_icon) SendMessageW(hwnd, WM_SETICON, ICON_SMALL, reinterpret_cast<LPARAM>(ctx->small_icon));
    ctx->stamped->push_back(hwnd);
    return TRUE;
}

static void apply_exe_icon_to_process_windows(bool force_scan = false) {
    static bool s_loaded = false;
    static HICON s_big = nullptr;
    static HICON s_small = nullptr;
    static std::vector<HWND> s_stamped;
    static uint32_t s_last_scan_ms = 0;

    if (!s_loaded) {
        s_loaded = true;
        HINSTANCE hinst = GetModuleHandleW(nullptr);
        const int bx = GetSystemMetrics(SM_CXICON);
        const int by = GetSystemMetrics(SM_CYICON);
        const int sx = GetSystemMetrics(SM_CXSMICON);
        const int sy = GetSystemMetrics(SM_CYSMICON);
        s_big = static_cast<HICON>(LoadImageW(hinst, MAKEINTRESOURCEW(101), IMAGE_ICON, bx, by, LR_DEFAULTCOLOR));
        s_small = static_cast<HICON>(LoadImageW(hinst, MAKEINTRESOURCEW(101), IMAGE_ICON, sx, sy, LR_DEFAULTCOLOR));
    }
    if (!s_big && !s_small) return;

    const uint32_t now = SDL_GetTicks();
    if (!force_scan && s_last_scan_ms != 0 && (now - s_last_scan_ms) < 500u) {
        return;
    }
    s_last_scan_ms = now;

    /* Drop destroyed window handles so recycled HWNDs get stamped fresh */
    s_stamped.erase(
        std::remove_if(s_stamped.begin(), s_stamped.end(), [](HWND h) { return !IsWindow(h); }),
        s_stamped.end());

    struct IconCtx {
        DWORD pid;
        HICON big_icon;
        HICON small_icon;
        std::vector<HWND>* stamped;
    } ctx{GetCurrentProcessId(), s_big, s_small, &s_stamped};
    EnumWindows(enum_stamp_window_icon_cb, reinterpret_cast<LPARAM>(&ctx));
}
#else
static void apply_exe_icon_to_process_windows(bool = false) {}
#endif

void GolemOverlay_InitContext(GolemFonts* out_fonts, const GolemThemeConfig& theme, void* sdl_window) {
    GolemThemeConfig cfg = theme;
    if (sdl_window && cfg.dpi_scale <= 1.01f) {
        int rw = 0, rh = 0;
        GolemOverlay_GetRecommendedWindowSize(sdl_window, false, &rw, &rh);
        cfg.dpi_scale = GolemOverlay_ComputeResolutionScale((float)rw, (float)rh);
    }
    if (out_fonts) {
        GolemOverlay_LoadFonts(*out_fonts);
        GolemUI::SetContextFonts(out_fonts);
    }
    GolemOverlay_ApplyTheme(cfg);
    apply_exe_icon_to_process_windows(true);
}

void GolemOverlay_PushToast(GolemOverlayState& st, const char* text, uint32_t now_ms, int kind, uint32_t duration_ms) {
    if (!text || !text[0]) return;
    if (st.hud.toasts.size() >= 4) {
        st.hud.toasts.erase(st.hud.toasts.begin());
    }
    GolemToast t{};
    t.text = text;
    t.created_ms = now_ms;
    t.duration_ms = duration_ms;
    t.kind = kind;
    st.hud.toasts.push_back(std::move(t));
}

unsigned GolemOverlay_RenderMain(GolemOverlayState& st, bool docked_fill_viewport, uint32_t now_ms) {
    apply_exe_icon_to_process_windows(false);
    static uint32_t s_last_render_ms = 0;
    static uint32_t s_opened_ms = 0;
    static GolemOverlayTab s_prev_tab = GolemOverlayTab::Count;
    static bool s_focus_sidebar_next = false;
    static bool s_focus_content_next = false;
    static bool s_reset_content_scroll = false;
    static bool s_last_pane_is_content = true;
    static ImGuiDir s_pending_wrap_dir = ImGuiDir_None;
    static int s_pending_wrap_wait = 0;
    bool need_content_focus = false;
    bool opened_fresh_frame = false;
    if (s_last_render_ms == 0 || (now_ms - s_last_render_ms) > 250u) {
        s_opened_ms = now_ms;
        need_content_focus = true;
        opened_fresh_frame = true;
        s_focus_sidebar_next = false;
        s_focus_content_next = true;
        s_reset_content_scroll = true;
        s_pending_wrap_dir = ImGuiDir_None;
        s_pending_wrap_wait = 0;
    }
    if (st.active_tab != s_prev_tab) {
        s_prev_tab = st.active_tab;
        s_reset_content_scroll = true;
        s_pending_wrap_dir = ImGuiDir_None;
        s_pending_wrap_wait = 0;
        if (!s_focus_sidebar_next) {
            need_content_focus = true;
        }
    }
    s_last_render_ms = now_ms;

    const bool nav_key_pressed =
        ImGui::IsKeyPressed(ImGuiKey_GamepadDpadUp, false) ||
        ImGui::IsKeyPressed(ImGuiKey_GamepadDpadDown, false) ||
        ImGui::IsKeyPressed(ImGuiKey_GamepadDpadLeft, false) ||
        ImGui::IsKeyPressed(ImGuiKey_GamepadDpadRight, false) ||
        ImGui::IsKeyPressed(ImGuiKey_GamepadLStickUp, false) ||
        ImGui::IsKeyPressed(ImGuiKey_GamepadLStickDown, false) ||
        ImGui::IsKeyPressed(ImGuiKey_GamepadLStickLeft, false) ||
        ImGui::IsKeyPressed(ImGuiKey_GamepadLStickRight, false) ||
        ImGui::IsKeyPressed(ImGuiKey_GamepadFaceDown, false) ||
        ImGui::IsKeyPressed(ImGuiKey_GamepadFaceRight, false) ||
        ImGui::IsKeyPressed(ImGuiKey_GamepadL1, false) ||
        ImGui::IsKeyPressed(ImGuiKey_GamepadR1, false) ||
        ImGui::IsKeyPressed(ImGuiKey_UpArrow, false) ||
        ImGui::IsKeyPressed(ImGuiKey_DownArrow, false) ||
        ImGui::IsKeyPressed(ImGuiKey_LeftArrow, false) ||
        ImGui::IsKeyPressed(ImGuiKey_RightArrow, false);
#if defined(GOLEM_HAS_IMGUI_INTERNAL) && IMGUI_VERSION_NUM >= 19190
    if (GImGui && (opened_fresh_frame || need_content_focus || s_focus_content_next || s_focus_sidebar_next || nav_key_pressed)) {
        GImGui->NavCursorVisible = true;
    }
#endif

    unsigned flags = GOLEM_ACT_NONE;
    const GolemPalette pal = GolemOverlay_GetPalette(st.theme);
    ImFont* bold_font = GolemUI::GetBoldFont();
    ImFont* title_font = GolemUI::GetTitleFont();
    const ImGuiViewport* vp = ImGui::GetMainViewport();
    const float s = ImGui::GetFontSize() / 16.0f;

    if (!docked_fill_viewport && st.theme.backdrop_dim > 0.01f) {
        ImDrawList* bg_dl = ImGui::GetBackgroundDrawList();
        bg_dl->AddRectFilled(vp->Pos, ImVec2(vp->Pos.x + vp->Size.x, vp->Pos.y + vp->Size.y),
                             IM_COL32(5, 7, 11, (int)(st.theme.backdrop_dim * 255.0f)));
    }

    ImGuiWindowFlags wflags = ImGuiWindowFlags_NoCollapse | ImGuiWindowFlags_NoTitleBar
                            | ImGuiWindowFlags_NoScrollbar | ImGuiWindowFlags_NoScrollWithMouse;
    if (docked_fill_viewport) {
        ImGui::SetNextWindowPos(vp->WorkPos, ImGuiCond_Always);
        ImGui::SetNextWindowSize(vp->WorkSize, ImGuiCond_Always);
        ImGui::PushStyleVar(ImGuiStyleVar_WindowRounding, 0.0f);
        ImGui::PushStyleVar(ImGuiStyleVar_WindowBorderSize, 0.0f);
        wflags |= ImGuiWindowFlags_NoMove | ImGuiWindowFlags_NoResize | ImGuiWindowFlags_NoBringToFrontOnFocus;
    } else {
        float target_w = 0.0f, target_h = 0.0f;
        compute_overlay_box(vp->WorkSize.x, vp->WorkSize.y, &target_w, &target_h);
        target_w = std::min(vp->WorkSize.x - 16.0f, target_w);
        target_h = std::min(vp->WorkSize.y - 16.0f, target_h);
        ImGui::SetNextWindowPos(ImVec2(vp->WorkPos.x + vp->WorkSize.x * 0.5f,
                                       vp->WorkPos.y + vp->WorkSize.y * 0.5f),
                                ImGuiCond_Always, ImVec2(0.5f, 0.5f));
        ImGui::SetNextWindowSize(ImVec2(target_w, target_h), ImGuiCond_Always);
        wflags |= ImGuiWindowFlags_NoMove | ImGuiWindowFlags_NoResize;
    }

    ImGui::PushStyleVar(ImGuiStyleVar_WindowPadding, ImVec2(0.0f, 0.0f));
    ImGui::PushStyleVar(ImGuiStyleVar_ItemSpacing, ImVec2(0.0f, 0.0f));
    bool open = ImGui::Begin("##GolemF1Overlay", nullptr, wflags);
    ImGui::PopStyleVar(2);
    if (docked_fill_viewport) ImGui::PopStyleVar(2);

    if (!open) {
        ImGui::End();
        return flags;
    }

    const bool capturing = any_input_capture_active(st);
    const bool typing = ImGui::GetIO().WantTextInput;
    if (!capturing && !typing) {
        int tab_idx = (int)st.active_tab;
        if (ImGui::IsKeyPressed(ImGuiKey_GamepadL1) ||
            (ImGui::GetIO().KeyCtrl && ImGui::GetIO().KeyShift && ImGui::IsKeyPressed(ImGuiKey_Tab))) {
            tab_idx = (tab_idx + (int)GolemOverlayTab::Count - 1) % (int)GolemOverlayTab::Count;
            st.active_tab = (GolemOverlayTab)tab_idx;
            s_prev_tab = st.active_tab;
            s_reset_content_scroll = true;
            s_focus_sidebar_next = false;
            s_focus_content_next = true;
#ifdef GOLEM_HAS_IMGUI_INTERNAL
            ImGui::NavMoveRequestCancel();
#endif
        } else if (ImGui::IsKeyPressed(ImGuiKey_GamepadR1) ||
                   (ImGui::GetIO().KeyCtrl && ImGui::IsKeyPressed(ImGuiKey_Tab))) {
            tab_idx = (tab_idx + 1) % (int)GolemOverlayTab::Count;
            st.active_tab = (GolemOverlayTab)tab_idx;
            s_prev_tab = st.active_tab;
            s_reset_content_scroll = true;
            s_focus_sidebar_next = false;
            s_focus_content_next = true;
#ifdef GOLEM_HAS_IMGUI_INTERNAL
            ImGui::NavMoveRequestCancel();
#endif
        }
        const bool popup_or_active = ImGui::IsPopupOpen(nullptr, ImGuiPopupFlags_AnyPopupId) || ImGui::IsAnyItemActive();
        if (!popup_or_active && (now_ms - s_opened_ms) >= 200u &&
            (ImGui::IsKeyPressed(ImGuiKey_Escape, false) || ImGui::IsKeyPressed(ImGuiKey_GamepadFaceRight, false))) {
            if (st.theme_inspector_open) {
                st.theme_inspector_open = false;
            } else if (s_last_pane_is_content && st.active_tab != GolemOverlayTab::QuickMenu) {
                s_focus_sidebar_next = true;
#ifdef GOLEM_HAS_IMGUI_INTERNAL
                ImGui::NavMoveRequestCancel();
#endif
            } else if (st.active_tab != GolemOverlayTab::QuickMenu) {
                st.active_tab = GolemOverlayTab::QuickMenu;
                s_prev_tab = st.active_tab;
                s_reset_content_scroll = true;
                s_focus_sidebar_next = false;
                s_focus_content_next = true;
#ifdef GOLEM_HAS_IMGUI_INTERNAL
                ImGui::NavMoveRequestCancel();
#endif
            } else {
                flags |= GOLEM_ACT_CLOSE_OVERLAY;
            }
        }
    }

#ifdef GOLEM_HAS_IMGUI_INTERNAL
    /* Never leave nav focus stranded on the parent overlay shell (which causes ImGui's
     * EndChild() to treat whole child panes as selectable nav boxes). */
    if (GImGui &&
        (flags & GOLEM_ACT_CLOSE_OVERLAY) == 0 &&
        !s_focus_sidebar_next && !s_focus_content_next &&
        !ImGui::IsPopupOpen(nullptr, ImGuiPopupFlags_AnyPopupId) &&
        GImGui->NavWindow == ImGui::GetCurrentWindow()) {
        if (s_last_pane_is_content) {
            s_focus_content_next = true;
        } else {
            s_focus_sidebar_next = true;
        }
        ImGui::NavMoveRequestCancel();
    }
#endif

    /* ---- Top Header Bar ---------------------------------------------------------------------- */
    ImGui::PushStyleVar(ImGuiStyleVar_ItemSpacing, ImVec2(0.0f, 0.0f));
    const float header_h = 44.0f * s;
    ImGui::PushStyleColor(ImGuiCol_NavCursor, ImVec4(0, 0, 0, 0));
    ImGui::PushStyleColor(ImGuiCol_ChildBg, pal.header_bg);
    ImGui::PushStyleVar(ImGuiStyleVar_WindowPadding, ImVec2(14.0f * s, 8.0f * s));
    ImGui::BeginChild("##GolemHeader", ImVec2(-1.0f, header_h),
                      ImGuiChildFlags_AlwaysUseWindowPadding,
                      ImGuiWindowFlags_NoScrollbar | ImGuiWindowFlags_NoNavInputs | ImGuiWindowFlags_NoNavFocus);
    {
        const float pad_x = ImGui::GetStyle().FramePadding.x;
        const float item_sp = ImGui::GetStyle().ItemSpacing.x;
        const char* ff_lbl = st.audio.fast_forward_active ? "FF ON (F8)" : "FF (F8)";
        const char* br_lbl = "Report (F12)";
        const char* res_lbl = "Resume";

        const bool show_br = st.host.show_bug_report_btn && GolemOverlay_IsBugReportingEnabled();
        float ff_w = st.host.show_fast_forward_btn ? (ImGui::CalcTextSize(ff_lbl).x + pad_x * 2.0f + 6.0f * s) : 0.0f;
        float br_w = show_br ? (ImGui::CalcTextSize(br_lbl).x + pad_x * 2.0f + 6.0f * s) : 0.0f;
        float res_w = ImGui::CalcTextSize(res_lbl).x + pad_x * 2.0f + 10.0f * s;
        float right_btns_w = res_w
                           + (st.host.show_fast_forward_btn ? (ff_w + item_sp) : 0.0f)
                           + (show_br ? (br_w + item_sp) : 0.0f);
        float right_x = std::max(120.0f * s, ImGui::GetWindowWidth() - right_btns_w - 12.0f * s);

        ImVec2 clip_min = ImGui::GetWindowPos();
        ImVec2 clip_max(clip_min.x + right_x - 8.0f * s, clip_min.y + header_h);
        ImGui::PushClipRect(clip_min, clip_max, true);

        if (title_font) ImGui::PushFont(title_font, 18.5f);
        ImGui::AlignTextToFramePadding();
        ImGui::TextUnformatted(st.host.game_title.c_str());
        if (title_font) ImGui::PopFont();

        ImGui::SameLine(0.0f, 10.0f * s);
        GolemUI::Badge(platform_label(st.host.platform), pal.accent_soft, pal.accent_hover);
        if (!st.host.renderer_name.empty()) {
            float badge_est = ImGui::CalcTextSize(st.host.renderer_name.c_str()).x + 22.0f * s;
            if (ImGui::GetCursorPosX() + badge_est < right_x - 8.0f * s) {
                ImGui::SameLine(0.0f, 6.0f * s);
                GolemUI::Badge(st.host.renderer_name.c_str(), pal.control_bg, pal.text_muted);
            }
        }
        if (st.host.game_is_paused) {
            float paused_est = ImGui::CalcTextSize("PAUSED").x + 22.0f * s;
            if (ImGui::GetCursorPosX() + paused_est < right_x - 8.0f * s) {
                ImGui::SameLine(0.0f, 6.0f * s);
                GolemUI::Badge("PAUSED", ImVec4(0.32f, 0.24f, 0.08f, 0.95f), pal.warning);
            }
        }
        ImGui::PopClipRect();

        ImGui::SameLine(right_x);

        if (st.host.show_fast_forward_btn) {
            if (st.audio.fast_forward_active) {
                ImGui::PushStyleColor(ImGuiCol_Button, ImVec4(0.34f, 0.24f, 0.07f, 0.95f));
            }
            if (ImGui::Button(ff_lbl, ImVec2(ff_w, 0.0f))) {
                st.audio.fast_forward_active = !st.audio.fast_forward_active;
                st.hud.fast_forward_active = st.audio.fast_forward_active;
                if (st.audio.on_toggle_fast_forward) st.audio.on_toggle_fast_forward(st.audio.fast_forward_active);
            }
            if (st.audio.fast_forward_active) ImGui::PopStyleColor();
            ImGui::SameLine();
        }

        if (show_br) {
            if (ImGui::Button(br_lbl, ImVec2(br_w, 0.0f))) {
                if (st.debug.on_open_bug_report) st.debug.on_open_bug_report();
                flags |= GOLEM_ACT_BUG_REPORT | GOLEM_ACT_CLOSE_OVERLAY;
            }
            ImGui::SameLine();
        }

        ImGui::PushStyleColor(ImGuiCol_Button, ImVec4(pal.accent.x, pal.accent.y, pal.accent.z, 0.25f));
        ImGui::PushStyleColor(ImGuiCol_ButtonHovered, ImVec4(pal.accent.x, pal.accent.y, pal.accent.z, 0.40f));
        if (ImGui::Button(res_lbl, ImVec2(res_w, 0.0f))) {
            flags |= GOLEM_ACT_CLOSE_OVERLAY;
        }
        ImGui::PopStyleColor(2);
    }
    ImGui::EndChild();
    ImGui::PopStyleVar();
    ImGui::PopStyleColor(2);

    ImGui::Separator();

    /* ---- Body: Sidebar + Content ------------------------------------------------------------- */
    const float footer_h = 40.0f * s;
    const float body_h = std::max(120.0f * s, ImGui::GetContentRegionAvail().y - footer_h - 2.0f);
    const float sidebar_w = 192.0f * s;

    /* Left Sidebar (strictly the 9 navigation tabs — zero scrollbar or nav traps) */
    ImGui::PushStyleColor(ImGuiCol_NavCursor, ImVec4(0, 0, 0, 0));
    ImGui::PushStyleColor(ImGuiCol_ChildBg, pal.sidebar_bg);
    ImGui::PushStyleVar(ImGuiStyleVar_WindowPadding, ImVec2(10.0f * s, 10.0f * s));
    const bool sidebar_focus_req = s_focus_sidebar_next;
    if (sidebar_focus_req) {
        ImGui::SetNextWindowFocus();
    }
    ImGui::BeginChild("##GolemSidebar", ImVec2(sidebar_w, body_h),
                      ImGuiChildFlags_AlwaysUseWindowPadding,
                      ImGuiWindowFlags_NoScrollbar | ImGuiWindowFlags_NoScrollWithMouse);
    ImGui::PopStyleVar();
    bool sidebar_window_focused = false;
    {
        sidebar_window_focused = ImGui::IsWindowFocused(ImGuiFocusedFlags_ChildWindows);
        if (sidebar_window_focused) {
            s_last_pane_is_content = false;
        }
        if (sidebar_focus_req) {
            s_focus_sidebar_next = false;
        }

        int active_mods = 0;
        for (const auto& m : st.mods.items) {
            if (m.enabled) active_mods++;
        }

        ImGui::PushStyleVar(ImGuiStyleVar_ItemSpacing, ImVec2(6.0f * s, 4.0f * s));
        for (const auto& tm : kTabs) {
            const bool selected = (st.active_tab == tm.tab);
            const float btn_h = 32.0f * s;
            float bw = ImGui::GetContentRegionAvail().x;

            ImGui::PushID((int)tm.tab);
            ImGuiButtonFlags nav_flags = ImGuiButtonFlags_None;
#if IMGUI_VERSION_NUM >= 19100
            nav_flags |= ImGuiButtonFlags_EnableNav;
#endif
            if (sidebar_focus_req && st.active_tab == tm.tab) {
                ImGui::SetKeyboardFocusHere();
            }
            ImGui::PushStyleColor(ImGuiCol_NavCursor, ImVec4(0, 0, 0, 0));
            bool pressed = ImGui::InvisibleButton("##NavItem", ImVec2(bw, btn_h), nav_flags);
            ImGui::PopStyleColor();
            if (pressed) {
                st.active_tab = tm.tab;
                s_prev_tab = tm.tab;
                s_reset_content_scroll = true;
                if (!ImGui::IsMouseReleased(ImGuiMouseButton_Left)) {
                    s_focus_content_next = true;
                }
            }
            ImVec2 item_min = ImGui::GetItemRectMin();
            ImVec2 item_max = ImGui::GetItemRectMax();
            bool hovered = ImGui::IsItemHovered();
            bool focused = ImGui::IsItemFocused();
            if (focused && sidebar_window_focused && !sidebar_focus_req && !capturing && !typing) {
                if (st.active_tab != tm.tab) {
                    st.active_tab = tm.tab;
                    s_prev_tab = tm.tab;
                    s_reset_content_scroll = true;
                }
                if (ImGui::IsKeyPressed(ImGuiKey_GamepadDpadRight, false) ||
                    ImGui::IsKeyPressed(ImGuiKey_GamepadLStickRight, false) ||
                    ImGui::IsKeyPressed(ImGuiKey_RightArrow, false)) {
                    st.active_tab = tm.tab;
                    s_prev_tab = tm.tab;
                    s_focus_content_next = true;
#ifdef GOLEM_HAS_IMGUI_INTERNAL
                    ImGui::NavMoveRequestCancel();
#endif
                }
            }
            ImDrawList* dl = ImGui::GetWindowDrawList();

            if (selected) {
                dl->AddRectFilled(item_min, item_max,
                                  ImGui::ColorConvertFloat4ToU32(pal.accent_soft), 6.0f * s);
                dl->AddRectFilled(ImVec2(item_min.x, item_min.y + 5.0f * s), ImVec2(item_min.x + 3.5f * s, item_max.y - 5.0f * s),
                                  ImGui::ColorConvertFloat4ToU32(pal.accent), 2.0f * s);
            } else if (hovered || focused) {
                dl->AddRectFilled(item_min, item_max,
                                  ImGui::ColorConvertFloat4ToU32(ImVec4(1, 1, 1, 0.06f)), 6.0f * s);
            }
            if (focused) {
                GolemUI::DrawFocusHighlightRect(dl, item_min, item_max, 6.0f * s, s);
            }

            ImU32 icon_col = ImGui::ColorConvertFloat4ToU32(selected ? pal.accent_hover : pal.text_muted);
            ImU32 text_col = ImGui::ColorConvertFloat4ToU32(selected ? pal.text_primary : (hovered ? pal.text_primary : pal.text_muted));
            GolemUI::DrawIcon(dl, tm.icon, ImVec2(item_min.x + 17.0f * s, item_min.y + btn_h * 0.5f), 15.0f * s, icon_col);

            if (selected && bold_font) ImGui::PushFont(bold_font, 0.0f);
            dl->AddText(ImVec2(item_min.x + 34.0f * s, item_min.y + (btn_h - ImGui::GetTextLineHeight()) * 0.5f), text_col, tm.label);
            if (selected && bold_font) ImGui::PopFont();

            if (tm.tab == GolemOverlayTab::Mods && (!st.mods.items.empty() || st.mods.pending_reload)) {
                char mbuf[16];
                std::snprintf(mbuf, sizeof(mbuf), "%d", active_mods);
                ImVec2 ts = ImGui::CalcTextSize(mbuf);
                float bx = item_max.x - ts.x - 12.0f * s;
                float by = item_min.y + (btn_h - ts.y - 2.0f * s) * 0.5f;
                ImVec4 bcol = st.mods.pending_reload ? ImVec4(0.85f, 0.55f, 0.12f, 0.35f) : pal.control_bg;
                ImVec4 tcol = st.mods.pending_reload ? pal.warning : pal.text_muted;
                dl->AddRectFilled(ImVec2(bx, by), ImVec2(bx + ts.x + 8.0f * s, by + ts.y + 2.0f * s),
                                  ImGui::ColorConvertFloat4ToU32(bcol), 5.0f * s);
                dl->AddText(ImVec2(bx + 4.0f * s, by + 1.0f * s), ImGui::ColorConvertFloat4ToU32(tcol), mbuf);
            }
            ImGui::PopID();
        }
        ImGui::PopStyleVar();
#ifdef GOLEM_HAS_IMGUI_INTERNAL
        if (sidebar_window_focused && !sidebar_focus_req && !capturing && !typing) {
            ImGui::NavMoveRequestTryWrapping(ImGui::GetCurrentWindow(), ImGuiNavMoveFlags_LoopY);
        }
#endif
    }
    ImGui::EndChild();
    ImGui::PopStyleColor(2);

    ImGui::SameLine(0.0f, 0.0f);
    ImGui::Dummy(ImVec2(std::max(2.0f, 2.0f * s), body_h));
    const ImVec2 div_min = ImGui::GetItemRectMin();
    const ImVec2 div_max = ImGui::GetItemRectMax();
    ImGui::SameLine(0.0f, 0.0f);

    /* Right Content Pane — keep container NavCursor transparent so EndChild() never outlines the whole segment */
    const ImVec4 active_nav_cursor_col = ImGui::GetStyleColorVec4(ImGuiCol_NavCursor);
    ImGui::PushStyleColor(ImGuiCol_NavCursor, ImVec4(0, 0, 0, 0));
    ImGui::PushStyleColor(ImGuiCol_ChildBg, pal.canvas_bg);
    ImGui::PushStyleVar(ImGuiStyleVar_WindowPadding, ImVec2(14.0f * s, 12.0f * s));
    const bool content_focus_req = need_content_focus || s_focus_content_next;
    if (content_focus_req) {
        ImGui::SetNextWindowFocus();
    }
    ImGui::BeginChild("##GolemContent", ImVec2(-1.0f, body_h), ImGuiChildFlags_AlwaysUseWindowPadding);
    ImGui::PopStyleVar();
    ImGui::PushStyleColor(ImGuiCol_NavCursor, active_nav_cursor_col);
    bool content_window_focused = false;
    {
        s_focus_content_next = false;
        if (s_reset_content_scroll) {
            ImGui::SetScrollY(0.0f);
            s_reset_content_scroll = false;
        }
        content_window_focused = ImGui::IsWindowFocused(ImGuiFocusedFlags_ChildWindows);
        if (content_window_focused) {
            s_last_pane_is_content = true;
        }
        if (content_focus_req) {
            GolemOverlay_RequestFirstContentFocus();
        }
        ImGui::PushStyleVar(ImGuiStyleVar_ItemSpacing, ImVec2(8.0f * s, 7.0f * s));
        GolemUI::BeginHelpTracking(&st.hovered_help);
        switch (st.active_tab) {
            case GolemOverlayTab::QuickMenu:
                flags |= GolemOverlay_DrawQuickMenuPage(st, pal, content_focus_req);
                break;
            case GolemOverlayTab::Display:   flags |= GolemOverlay_DrawDisplayPage(st, pal); break;
            case GolemOverlayTab::Audio:    flags |= GolemOverlay_DrawAudioPage(st, pal); break;
            case GolemOverlayTab::Controls: flags |= GolemOverlay_DrawControlsPage(st, pal); break;
            case GolemOverlayTab::Hotkeys:  flags |= GolemOverlay_DrawHotkeysPage(st, pal); break;
            case GolemOverlayTab::Saves:    flags |= GolemOverlay_DrawSavesPage(st, pal, now_ms); break;
            case GolemOverlayTab::Mods:     flags |= GolemOverlay_DrawModsPage(st, pal); break;
            case GolemOverlayTab::System:   flags |= GolemOverlay_DrawSystemPage(st, pal); break;
            case GolemOverlayTab::Debug:    flags |= GolemOverlay_DrawDebugPage(st, pal); break;
            default: break;
        }
        GolemOverlay_ConsumeFirstContentFocus();
        if (content_window_focused &&
            !content_focus_req && !capturing && !typing &&
            !ImGui::IsPopupOpen(nullptr, ImGuiPopupFlags_AnyPopupId) &&
            !ImGui::IsAnyItemActive() &&
            !GolemOverlay_FocusedItemConsumedLeftThisFrame() &&
            (ImGui::IsKeyPressed(ImGuiKey_GamepadDpadLeft, false) ||
             ImGui::IsKeyPressed(ImGuiKey_GamepadLStickLeft, false) ||
             ImGui::IsKeyPressed(ImGuiKey_LeftArrow, false))) {
            s_focus_sidebar_next = true;
#ifdef GOLEM_HAS_IMGUI_INTERNAL
            ImGui::NavMoveRequestCancel();
#endif
        }
        GolemUI::EndHelpTracking();
        ImGui::PopStyleVar();
#ifdef GOLEM_HAS_IMGUI_INTERNAL
        {
            ImGuiContext& g = *GImGui;
            ImGuiWindow* content_win = ImGui::GetCurrentWindow();
            if (s_pending_wrap_dir != ImGuiDir_None) {
                if (!content_window_focused || capturing || typing ||
                    ImGui::IsPopupOpen(nullptr, ImGuiPopupFlags_AnyPopupId) ||
                    ImGui::IsAnyItemActive()) {
                    s_pending_wrap_dir = ImGuiDir_None;
                    s_pending_wrap_wait = 0;
                } else if (s_pending_wrap_wait > 0) {
                    s_pending_wrap_wait--;
                } else {
                    const ImGuiDir wdir = s_pending_wrap_dir;
                    s_pending_wrap_dir = ImGuiDir_None;
                    const bool wrap_to_bottom = (wdir == ImGuiDir_Up);
                    const float target_local_y = wrap_to_bottom
                        ? (content_win->ContentSize.y + content_win->WindowPadding.y + 8.0f)
                        : (-content_win->WindowPadding.y - 8.0f);
                    ImGui::FocusWindow(content_win);
                    content_win->NavRectRel[ImGuiNavLayer_Main] =
                        ImRect(0.0f, target_local_y, std::max(1.0f, content_win->Size.x), target_local_y);
                    ImGui::NavClearPreferredPosForAxis(ImGuiAxis_X);
                    ImGui::NavClearPreferredPosForAxis(ImGuiAxis_Y);
                    ImGui::NavMoveRequestForward(wdir, wdir,
                                                 ImGuiNavMoveFlags_LoopY | ImGuiNavMoveFlags_Forwarded | ImGuiNavMoveFlags_AllowCurrentNavId,
                                                 ImGuiScrollFlags_KeepVisibleEdgeY);
                }
            } else if (content_window_focused &&
                       !content_focus_req && !capturing && !typing &&
                       !ImGui::IsPopupOpen(nullptr, ImGuiPopupFlags_AnyPopupId) &&
                       !ImGui::IsAnyItemActive() &&
                       g.NavWindow &&
                       (g.NavMoveFlags & ImGuiNavMoveFlags_Forwarded) == 0 &&
                       ImGui::NavMoveRequestButNoResultYet() &&
                       (g.NavMoveDir == ImGuiDir_Up || g.NavMoveDir == ImGuiDir_Down)) {
                const ImGuiDir wdir = g.NavMoveDir;
                const bool wrap_to_bottom = (wdir == ImGuiDir_Up);
                const float target_scroll = wrap_to_bottom ? content_win->ScrollMax.y : 0.0f;
                if (std::fabs(content_win->Scroll.y - target_scroll) <= 1.0f) {
                    const float target_abs_y = wrap_to_bottom
                        ? (content_win->Pos.y - content_win->Scroll.y + content_win->ContentSize.y + content_win->WindowPadding.y + 8.0f)
                        : (content_win->Pos.y - content_win->Scroll.y - content_win->WindowPadding.y - 8.0f);
                    const float nav_local_y = target_abs_y - (g.NavWindow->Pos.y - g.NavWindow->Scroll.y);
                    ImRect bb_rel = g.NavWindow->NavRectRel[g.NavLayer];
                    bb_rel.Min.y = bb_rel.Max.y = nav_local_y;
                    g.NavWindow->NavRectRel[g.NavLayer] = bb_rel;
                    ImGui::NavClearPreferredPosForAxis(ImGuiAxis_X);
                    ImGui::NavClearPreferredPosForAxis(ImGuiAxis_Y);
                    ImGui::NavMoveRequestForward(wdir, wdir,
                                                 g.NavMoveFlags | ImGuiNavMoveFlags_LoopY | ImGuiNavMoveFlags_Forwarded,
                                                 g.NavMoveScrollFlags);
                } else {
                    ImGui::SetScrollY(target_scroll);
                    s_pending_wrap_dir = wdir;
                    s_pending_wrap_wait = 1;
                }
            }
        }
#endif
    }
    ImGui::PopStyleColor(); /* active_nav_cursor_col */
    ImGui::EndChild();
    ImGui::PopStyleColor(2);

    {
        ImDrawList* parent_dl = ImGui::GetWindowDrawList();
        const ImVec4 div_col = ImVec4(pal.card_border.x, pal.card_border.y, pal.card_border.z, 0.85f);
        parent_dl->AddRectFilled(div_min, div_max, ImGui::ColorConvertFloat4ToU32(div_col));
    }

    ImGui::Separator();

    /* ---- Bottom Context Footer Bar ----------------------------------------------------------- */
    ImGui::PushStyleColor(ImGuiCol_NavCursor, ImVec4(0, 0, 0, 0));
    ImGui::PushStyleColor(ImGuiCol_ChildBg, pal.header_bg);
    ImGui::PushStyleVar(ImGuiStyleVar_WindowPadding, ImVec2(14.0f * s, 5.0f * s));
    ImGui::BeginChild("##GolemFooter", ImVec2(-1.0f, footer_h),
                      ImGuiChildFlags_AlwaysUseWindowPadding,
                      ImGuiWindowFlags_NoScrollbar | ImGuiWindowFlags_NoNavInputs | ImGuiWindowFlags_NoNavFocus);
    ImGui::PopStyleVar();
    {
        const float pills_full_w = key_pill_width("D-Pad", "Move", s) +
                                   key_pill_width("L/R", "Adjust", s) +
                                   key_pill_width("LB/RB", "Tab", s) +
                                   key_pill_width("A", "Select", s) +
                                   key_pill_width("B", "Back", s) + 42.0f * s;
        const float pills_compact_w = key_pill_width("LB/RB", "Tab", s) +
                                      key_pill_width("A", "Select", s) +
                                      key_pill_width("B", "Back", s) + 22.0f * s;
        const float win_w = ImGui::GetWindowWidth();
        const bool show_move_pill = (win_w - pills_full_w) > 200.0f * s;
        const float pills_w = show_move_pill ? pills_full_w : pills_compact_w;
        const float avail_x = win_w - pills_w - 14.0f * s;

        const char* footer_text = !st.hovered_help.empty() ? st.hovered_help.c_str()
                                : (st.status_msg[0] ? st.status_msg : "D-Pad / Left Stick to highlight, Left/Right to adjust.");
        ImVec2 fmin = ImGui::GetWindowPos();
        ImVec2 fmax(fmin.x + std::max(80.0f * s, avail_x - 8.0f * s), fmin.y + footer_h);
        ImGui::PushClipRect(fmin, fmax, true);
        ImGui::AlignTextToFramePadding();
        ImGui::TextColored(pal.text_muted, "%s", footer_text);
        ImGui::PopClipRect();

        if (avail_x > 120.0f * s) {
            ImGui::SameLine(avail_x);
            ImGui::SetCursorPosY(ImGui::GetCursorPosY() + 3.0f * s);
            if (show_move_pill) {
                GolemUI::KeyPill("D-Pad", "Move");
                ImGui::SameLine(0.0f, 8.0f * s);
                GolemUI::KeyPill("L/R", "Adjust");
                ImGui::SameLine(0.0f, 8.0f * s);
            }
            GolemUI::KeyPill("LB/RB", "Tab");
            ImGui::SameLine(0.0f, 8.0f * s);
            GolemUI::KeyPill("A", "Select");
            ImGui::SameLine(0.0f, 8.0f * s);
            GolemUI::KeyPill("B", st.active_tab == GolemOverlayTab::QuickMenu ? "Close" : "Back");
        }
    }
    ImGui::EndChild();
    ImGui::PopStyleColor(2);
    ImGui::PopStyleVar();

    ImGui::End();
    return flags;
}

unsigned GolemOverlay_RenderBugReportModal(GolemOverlayState& st, bool docked_fill_viewport) {
    unsigned flags = GOLEM_ACT_NONE;
    auto& br = st.bug_report;
    const GolemPalette pal = GolemOverlay_GetPalette(st.theme);
    const ImGuiViewport* vp = ImGui::GetMainViewport();
    const float s = ImGui::GetFontSize() / 16.0f;

    if (!docked_fill_viewport && st.theme.backdrop_dim > 0.01f) {
        ImDrawList* bg_dl = ImGui::GetBackgroundDrawList();
        bg_dl->AddRectFilled(vp->Pos, ImVec2(vp->Pos.x + vp->Size.x, vp->Pos.y + vp->Size.y),
                             IM_COL32(5, 7, 11, (int)(st.theme.backdrop_dim * 255.0f)));
    }

    ImGuiWindowFlags wflags = ImGuiWindowFlags_NoCollapse | ImGuiWindowFlags_NoTitleBar;
    if (docked_fill_viewport) {
        ImGui::SetNextWindowPos(vp->WorkPos, ImGuiCond_Always);
        ImGui::SetNextWindowSize(vp->WorkSize, ImGuiCond_Always);
        ImGui::PushStyleVar(ImGuiStyleVar_WindowRounding, 0.0f);
        ImGui::PushStyleVar(ImGuiStyleVar_WindowBorderSize, 0.0f);
        wflags |= ImGuiWindowFlags_NoMove | ImGuiWindowFlags_NoResize | ImGuiWindowFlags_NoBringToFrontOnFocus;
    } else {
        float eff_h = std::min((vp->WorkSize.y - 16.0f) * 0.90f, (vp->WorkSize.x - 16.0f) * 0.92f * (9.0f / 16.0f));
        float w = std::min(vp->WorkSize.x - 16.0f, std::max(340.0f, eff_h * 1.52f));
        float min_h = std::min(vp->WorkSize.y - 16.0f, std::max(280.0f, eff_h * 0.98f));
        float max_h = vp->WorkSize.y - 16.0f;
        ImGui::SetNextWindowSizeConstraints(ImVec2(w, min_h), ImVec2(w, max_h));
        ImGui::SetNextWindowPos(ImVec2(vp->WorkPos.x + vp->WorkSize.x * 0.5f,
                                       vp->WorkPos.y + vp->WorkSize.y * 0.5f),
                                ImGuiCond_Always, ImVec2(0.5f, 0.5f));
        wflags |= ImGuiWindowFlags_NoMove | ImGuiWindowFlags_NoResize | ImGuiWindowFlags_AlwaysAutoResize;
    }

    if (ImGui::Begin("##GolemBugReportModal", nullptr, wflags)) {
        if (docked_fill_viewport) ImGui::PopStyleVar(2);

        ImVec2 ic = ImGui::GetCursorScreenPos();
        GolemUI::DrawIcon(ImGui::GetWindowDrawList(), GolemIcon::Bug,
                          ImVec2(ic.x + 10.0f * s, ic.y + 11.0f * s), 18.0f * s, ImGui::ColorConvertFloat4ToU32(pal.accent));
        ImGui::SetCursorPosX(ImGui::GetCursorPosX() + 28.0f * s);
        ImGui::TextColored(pal.accent_hover, "Report Bug (F12)");
        if (!br.report_id.empty()) {
            ImGui::SameLine();
            GolemUI::Badge(br.report_id.c_str(), pal.control_bg, pal.text_muted);
        }
        ImGui::Separator();

        if (br.has_shot && br.shot_thumb_tex_id != 0) {
            float avail_w = ImGui::GetContentRegionAvail().x;
            float thumb_w = 136.0f * s;
            float thumb_h = thumb_w * (9.0f / 16.0f);
            float note_w = std::max(160.0f * s, avail_w - thumb_w - 12.0f * s);

            ImGui::BeginGroup();
            ImGui::TextWrapped("Describe what went wrong (visual artifact, softlock, audio crackle, input issue):");
            if (br.focus_note) {
                ImGui::SetKeyboardFocusHere();
                br.focus_note = false;
            }
#ifdef ImGuiInputTextFlags_WordWrap
            ImGui::InputTextMultiline("##BugNote", br.note, sizeof(br.note), ImVec2(note_w, thumb_h),
                                      ImGuiInputTextFlags_WordWrap | ImGuiInputTextFlags_CallbackEdit, bug_note_wrap_noop);
#else
            ImGui::InputTextMultiline("##BugNote", br.note, sizeof(br.note), ImVec2(note_w, thumb_h));
#endif
            ImGui::EndGroup();

            ImGui::SameLine(0.0f, 12.0f * s);
            ImGui::BeginGroup();
            ImGui::TextDisabled("Captured Frame:");
            ImGui::Image(ImTextureRef((ImTextureID)(uintptr_t)br.shot_thumb_tex_id), ImVec2(thumb_w, thumb_h));
            ImGui::EndGroup();
        } else {
            ImGui::TextWrapped("Describe what went wrong (visual artifact, softlock, audio crackle, input issue):");
            if (br.focus_note) {
                ImGui::SetKeyboardFocusHere();
                br.focus_note = false;
            }
#ifdef ImGuiInputTextFlags_WordWrap
            ImGui::InputTextMultiline("##BugNote", br.note, sizeof(br.note), ImVec2(-1.0f, 72.0f * s),
                                      ImGuiInputTextFlags_WordWrap | ImGuiInputTextFlags_CallbackEdit, bug_note_wrap_noop);
#else
            ImGui::InputTextMultiline("##BugNote", br.note, sizeof(br.note), ImVec2(-1.0f, 72.0f * s));
#endif
        }

        ImGui::Spacing();
        char s_shot[32], s_aud[32], s_st[32], s_sav[32], s_base[32], s_est[32];
        format_size_bytes(br.shot_bytes, s_shot, sizeof(s_shot));
        format_size_bytes(br.audio_bytes, s_aud, sizeof(s_aud));
        format_size_bytes(br.state_json_bytes, s_st, sizeof(s_st));
        format_size_bytes(br.savestate_bytes, s_sav, sizeof(s_sav));
        format_size_bytes(br.base_bytes, s_base, sizeof(s_base));

        char lbl_shot[96], lbl_aud[96], lbl_st[96], lbl_sav[96];
        std::snprintf(lbl_shot, sizeof(lbl_shot), "Screenshot (screenshot.jpg - %s)", br.has_shot ? s_shot : "unavailable");
        std::snprintf(lbl_aud, sizeof(lbl_aud), "Include Last 20s Audio (optional - %s)", br.has_audio ? s_aud : "unavailable");
        std::snprintf(lbl_st, sizeof(lbl_st), "State & Events (state.json - %s)", br.has_state_json ? s_st : "unavailable");
        std::snprintf(lbl_sav, sizeof(lbl_sav), "Full RAM Savestate (state.sav - %s)", br.has_savestate ? s_sav : "unavailable");

        if (!br.has_shot) ImGui::BeginDisabled();
        ImGui::Checkbox(lbl_shot, &br.include_shot);
        if (!br.has_shot) ImGui::EndDisabled();

        if (!br.has_audio) ImGui::BeginDisabled();
        ImGui::Checkbox(lbl_aud, &br.include_audio);
        if (!br.has_audio) ImGui::EndDisabled();

        if (br.has_state_json) {
            ImGui::Checkbox(lbl_st, &br.include_state_json);
        }

        if (br.has_savestate) {
            ImGui::Checkbox(lbl_sav, &br.include_savestate);
        }

        uint64_t est = br.base_bytes + std::strlen(br.note)
                     + ((br.include_shot && br.has_shot) ? br.shot_bytes : 0)
                     + ((br.include_audio && br.has_audio) ? br.audio_bytes : 0)
                     + ((br.include_state_json && br.has_state_json) ? br.state_json_bytes : 0)
                     + ((br.include_savestate && br.has_savestate) ? br.savestate_bytes : 0);
        format_size_bytes(est, s_est, sizeof(s_est));

        float budget_frac = std::clamp((float)est / (float)(2u * 1024u * 1024u), 0.0f, 1.0f);
        ImVec4 est_col = (est > 10u * 1024u * 1024u) ? pal.danger
                       : (est > 2u * 1024u * 1024u)  ? pal.warning
                                                     : pal.success;
        ImGui::Spacing();
        ImGui::TextColored(est_col, "Estimated .zip size: %s  (target <= 2 MB)", s_est);
        ImGui::PushStyleColor(ImGuiCol_PlotHistogram, est_col);
        ImGui::ProgressBar(budget_frac, ImVec2(-1.0f, 7.0f * s), "");
        ImGui::PopStyleColor();
        ImGui::TextDisabled("Always included: note.txt, system.txt, state.json, settings.json (%s)", s_base);
        if (!br.reports_dir.empty()) {
            ImGui::TextWrapped("Output Folder: %s", br.reports_dir.c_str());
        }

        ImGui::Separator();

        float save_bw = ImGui::CalcTextSize("Save Bug Report (Ctrl+Enter)").x + ImGui::GetStyle().FramePadding.x * 2.0f + 16.0f * s;
        float cancel_bw = ImGui::CalcTextSize("Cancel (Esc)").x + ImGui::GetStyle().FramePadding.x * 2.0f + 16.0f * s;
        bool submit = ImGui::Button("Save Bug Report (Ctrl+Enter)", ImVec2(save_bw, 28.0f * s));
        if (ImGui::IsWindowFocused(ImGuiFocusedFlags_RootAndChildWindows) &&
            ImGui::GetIO().KeyCtrl && ImGui::IsKeyPressed(ImGuiKey_Enter, false)) {
            submit = true;
        }
        ImGui::SameLine();
        const bool br_can_pad_cancel = !ImGui::GetIO().WantTextInput && !ImGui::IsPopupOpen(nullptr, ImGuiPopupFlags_AnyPopupId);
        bool cancel = ImGui::Button("Cancel (Esc)", ImVec2(cancel_bw, 28.0f * s)) ||
                      ImGui::IsKeyPressed(ImGuiKey_Escape) ||
                      (br_can_pad_cancel && ImGui::IsKeyPressed(ImGuiKey_GamepadFaceRight));

        if (submit) {
            if (br.on_save_ex) {
                br.on_save_ex(br.note, br.include_shot && br.has_shot, br.include_audio && br.has_audio,
                              br.include_state_json && br.has_state_json,
                              br.include_savestate && br.has_savestate);
            } else if (br.on_save) {
                br.on_save(br.note, br.include_shot && br.has_shot, br.include_audio && br.has_audio,
                           br.include_savestate && br.has_savestate);
            }
            flags |= GOLEM_ACT_CLOSE_OVERLAY;
        } else if (cancel) {
            if (br.on_cancel) br.on_cancel();
            flags |= GOLEM_ACT_CLOSE_OVERLAY;
        }
    } else if (docked_fill_viewport) {
        ImGui::PopStyleVar(2);
    }
    ImGui::End();
    return flags;
}

void GolemOverlay_RenderHudOverlays(const GolemOverlayState& st, uint32_t now_ms, bool overlay_open) {
    apply_exe_icon_to_process_windows(false);
    const GolemPalette pal = GolemOverlay_GetPalette(st.theme);
    const ImGuiViewport* vp = ImGui::GetMainViewport();
    ImDrawList* dl = ImGui::GetForegroundDrawList();
    ImFont* font = ImGui::GetFont();
    const float raw_s = ImGui::GetFontSize() / 16.0f;
    const float s = std::max(1.0f, raw_s * 0.68f);

    /* 1. Fast-forward pill (top-left, when gameplay is visible) */
    if (!overlay_open && st.hud.fast_forward_active) {
        char buf[32];
        std::snprintf(buf, sizeof(buf), ">> %.1fx", st.hud.fast_forward_speed);
        float fsz = 16.0f * s;
        ImVec2 ts = font->CalcTextSizeA(fsz, FLT_MAX, 0.0f, buf);
        ImVec2 p0(vp->WorkPos.x + 14.0f * s, vp->WorkPos.y + 14.0f * s);
        ImVec2 p1(p0.x + ts.x + 18.0f * s, p0.y + ts.y + 10.0f * s);
        dl->AddRectFilled(p0, p1, IM_COL32(16, 19, 25, 215), 8.0f * s);
        dl->AddRect(p0, p1, ImGui::ColorConvertFloat4ToU32(pal.warning), 8.0f * s, 0, 1.2f);
        dl->AddText(font, fsz, ImVec2(p0.x + 9.0f * s, p0.y + 5.0f * s),
                    ImGui::ColorConvertFloat4ToU32(pal.warning), buf);
    }

    /* 2. Performance HUD (top-right, when gameplay is visible) */
    if (!overlay_open && st.hud.hud_mode != GolemHudMode::Off) {
        char fbuf[64];
        std::snprintf(fbuf, sizeof(fbuf), "%.1f FPS  |  %.2f ms", st.hud.fps, st.hud.frame_time_ms);
        float fsz = 14.0f * s;
        ImVec2 ts = font->CalcTextSizeA(fsz, FLT_MAX, 0.0f, fbuf);
        float box_w = (st.hud.hud_mode == GolemHudMode::CompactGraph) ? std::max(176.0f * s, ts.x + 20.0f * s) : (ts.x + 20.0f * s);
        float box_h = (st.hud.hud_mode == GolemHudMode::CompactGraph) ? (ts.y + 42.0f * s) : (ts.y + 10.0f * s);
        ImVec2 p0(vp->WorkPos.x + vp->WorkSize.x - box_w - 14.0f * s, vp->WorkPos.y + 14.0f * s);
        ImVec2 p1(p0.x + box_w, p0.y + box_h);
        dl->AddRectFilled(p0, p1, IM_COL32(14, 17, 23, 210), 8.0f * s);
        dl->AddRect(p0, p1, ImGui::ColorConvertFloat4ToU32(pal.card_border), 8.0f * s);
        dl->AddText(font, fsz, ImVec2(p0.x + 10.0f * s, p0.y + 5.0f * s),
                    ImGui::ColorConvertFloat4ToU32(pal.accent_hover), fbuf);

        if (st.hud.hud_mode == GolemHudMode::CompactGraph) {
            float gx0 = p0.x + 10.0f * s;
            float gy0 = p0.y + ts.y + 10.0f * s;
            float gw = box_w - 20.0f * s;
            float gh = 24.0f * s;
            dl->AddRectFilled(ImVec2(gx0, gy0), ImVec2(gx0 + gw, gy0 + gh), IM_COL32(10, 12, 16, 180), 4.0f * s);
            float bar_w = gw / 60.0f;
            for (int i = 0; i < 60; i++) {
                int idx = (st.hud.frame_time_offset + 60 + i) % 120;
                float ms = st.hud.frame_times[idx];
                float frac = std::clamp(ms / 33.33f, 0.05f, 1.0f);
                float bx = gx0 + i * bar_w;
                float bh = gh * frac;
                ImU32 bcol = (ms > 22.0f) ? ImGui::ColorConvertFloat4ToU32(pal.warning)
                                          : ImGui::ColorConvertFloat4ToU32(pal.accent);
                dl->AddRectFilled(ImVec2(bx, gy0 + gh - bh), ImVec2(bx + std::max(1.0f, bar_w - 0.5f), gy0 + gh), bcol);
            }
        }
    }

    /* 3. Shader compilation banner (center-bottom, when gameplay is visible) */
    if (!overlay_open && st.hud.shader_compiling && st.hud.shader_total > 0) {
        int pct = std::clamp((st.hud.shader_done * 100) / st.hud.shader_total, 0, 100);
        char sbuf[64];
        std::snprintf(sbuf, sizeof(sbuf), "Preparing Vulkan pipelines... %d%% (%d/%d)",
                      pct, st.hud.shader_done, st.hud.shader_total);
        float fsz = 15.0f * s;
        ImVec2 ts = font->CalcTextSizeA(fsz, FLT_MAX, 0.0f, sbuf);
        float w = std::max(280.0f * s, ts.x + 30.0f * s);
        float h = ts.y + 22.0f * s;
        ImVec2 p0(vp->WorkPos.x + (vp->WorkSize.x - w) * 0.5f, vp->WorkPos.y + vp->WorkSize.y - h - 22.0f * s);
        ImVec2 p1(p0.x + w, p0.y + h);
        dl->AddRectFilled(p0, p1, IM_COL32(15, 18, 24, 225), 8.0f * s);
        dl->AddRect(p0, p1, ImGui::ColorConvertFloat4ToU32(pal.accent), 8.0f * s);
        dl->AddText(font, fsz, ImVec2(p0.x + 14.0f * s, p0.y + 6.0f * s), IM_COL32(238, 242, 248, 255), sbuf);
        dl->AddRectFilled(ImVec2(p0.x + 14.0f * s, p1.y - 8.0f * s),
                          ImVec2(p0.x + 14.0f * s + (w - 28.0f * s) * (pct / 100.0f), p1.y - 4.0f * s),
                          ImGui::ColorConvertFloat4ToU32(pal.accent), 2.0f * s);
    }

    /* 4. Toast stack (top-center) */
    float toast_y = vp->WorkPos.y + 18.0f * s;
    for (int i = (int)st.hud.toasts.size() - 1; i >= 0; i--) {
        const auto& t = st.hud.toasts[i];
        uint32_t age = now_ms - t.created_ms;
        if (age >= t.duration_ms) continue;
        float alpha = (t.duration_ms - age < 400) ? ((float)(t.duration_ms - age) / 400.0f) : 1.0f;
        float fsz = 15.0f * s;
        ImVec2 ts = font->CalcTextSizeA(fsz, FLT_MAX, 0.0f, t.text.c_str());
        float w = ts.x + 28.0f * s;
        float h = ts.y + 12.0f * s;
        ImVec2 p0(vp->WorkPos.x + (vp->WorkSize.x - w) * 0.5f, toast_y);
        ImVec2 p1(p0.x + w, p0.y + h);
        ImVec4 accent_col = (t.kind == 1) ? pal.success : (t.kind == 2 ? pal.warning : pal.accent);
        accent_col.w *= alpha;
        dl->AddRectFilled(p0, p1, IM_COL32(16, 19, 25, (int)(225 * alpha)), 8.0f * s);
        dl->AddRect(p0, p1, ImGui::ColorConvertFloat4ToU32(accent_col), 8.0f * s);
        dl->AddRectFilled(ImVec2(p0.x, p0.y + 4.0f * s), ImVec2(p0.x + 4.0f * s, p1.y - 4.0f * s),
                          ImGui::ColorConvertFloat4ToU32(accent_col), 2.0f * s);
        dl->AddText(font, fsz, ImVec2(p0.x + 14.0f * s, p0.y + 6.0f * s),
                    IM_COL32(242, 246, 252, (int)(255 * alpha)), t.text.c_str());
        toast_y += h + 8.0f * s;
    }
}

bool GolemOverlay_RenderThemeInspector(GolemOverlayState& st, bool* open) {
    if (open && !*open) return false;
    bool changed = false;
    const float s = ImGui::GetFontSize() / 16.0f;
    const ImGuiViewport* vp = ImGui::GetMainViewport();
    float tw = std::min(340.0f * s, std::max(260.0f, vp->WorkSize.x - 24.0f));
    float th = std::min(360.0f * s, std::max(240.0f, vp->WorkSize.y - 24.0f));

    ImGui::SetNextWindowSize(ImVec2(tw, th), ImGuiCond_FirstUseEver);
    if (ImGui::Begin("Golem Theme Studio", open)) {
        auto& t = st.theme;
        if (ImGui::BeginCombo("Preset", GolemOverlay_ThemePresetName(t.preset))) {
            for (int i = 0; i < (int)GolemThemePreset::Count; i++) {
                auto p = (GolemThemePreset)i;
                if (ImGui::Selectable(GolemOverlay_ThemePresetName(p), t.preset == p)) {
                    t.preset = p;
                    t.use_custom_accent = false;
                    changed = true;
                }
            }
            ImGui::EndCombo();
        }
        if (ImGui::Checkbox("Custom Accent RGB", &t.use_custom_accent)) changed = true;
        if (t.use_custom_accent) {
            if (ImGui::ColorEdit3("Accent", t.custom_accent)) changed = true;
        }
        if (ImGui::SliderFloat("UI Scale", &t.ui_scale, 0.50f, 1.75f, "%.2fx")) changed = true;
        if (ImGui::SliderFloat("Corner Rounding", &t.rounding, 0.0f, 12.0f, "%.1f px")) changed = true;
        if (ImGui::SliderFloat("Density", &t.density, 0.80f, 1.25f, "%.2f")) changed = true;
        if (ImGui::SliderFloat("Panel Alpha", &t.panel_alpha, 0.70f, 1.0f, "%.2f")) changed = true;
        if (ImGui::SliderFloat("Backdrop Dim", &t.backdrop_dim, 0.0f, 0.85f, "%.2f")) changed = true;

        ImGui::Separator();
        if (ImGui::Button("Copy Theme Snippet")) {
            char clip[512];
            std::snprintf(clip, sizeof(clip),
                          "GolemThemeConfig{ preset=%d, custom_accent={%.2ff, %.2ff, %.2ff}, use_custom=%s, "
                          "ui_scale=%.2ff, rounding=%.1ff, density=%.2ff, panel_alpha=%.2ff, backdrop_dim=%.2ff }",
                          (int)t.preset, t.custom_accent[0], t.custom_accent[1], t.custom_accent[2],
                          t.use_custom_accent ? "true" : "false",
                          t.ui_scale, t.rounding, t.density, t.panel_alpha, t.backdrop_dim);
            SDL_SetClipboardText(clip);
            GolemOverlay_PushToast(st, "Copied Theme Config to clipboard", SDL_GetTicks(), 1);
        }
        ImGui::SameLine();
        if (ImGui::Button("Reset")) {
            float dpi = t.dpi_scale;
            t = GolemThemeConfig{};
            t.dpi_scale = dpi;
            changed = true;
        }
    }
    ImGui::End();
    return changed;
}

namespace {
std::recursive_mutex& imgui_ctx_mutex() {
    static std::recursive_mutex s_mutex;
    return s_mutex;
}
} // namespace

void GolemOverlay_LockImGui(void) {
    imgui_ctx_mutex().lock();
}

void GolemOverlay_UnlockImGui(void) {
    imgui_ctx_mutex().unlock();
}

ImGuiContext* GolemOverlay_SwapImGuiContext(ImGuiContext* ctx) {
    ImGuiContext* prev = ImGui::GetCurrentContext();
    ImGui::SetCurrentContext(ctx);
    return prev;
}

bool GolemOverlay_HasBoundRendererBackend(const ImGuiContext* expected_ctx) {
    ImGuiContext* cur = ImGui::GetCurrentContext();
    if (!cur || (expected_ctx && cur != expected_ctx)) {
        return false;
    }
    return ImGui::GetIO().BackendRendererUserData != nullptr;
}
