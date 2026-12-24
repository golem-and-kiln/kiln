#include "golem_overlay_internal.h"
#include "golem_overlay/golem_platform_dialogs.h"

#include <algorithm>
#include <cctype>
#include <cmath>
#include <cstdio>
#include <cstring>

const GolemResPreset kGolemResPresets[] = {
    {"Desktop Native (Default)", "Desktop Native (Default)", 0,    0,    0,    0,    4},
    {"320 x 240 (240p)",         "426 x 240 (240p)",         320,  240,  426,  240,  1},
    {"640 x 480 (480p)",         "854 x 480 (480p)",         640,  480,  854,  480,  2},
    {"960 x 720 (720p)",         "1280 x 720 (720p)",        960,  720,  1280, 720,  3},
    {"1200 x 900 (900p)",        "1600 x 900 (900p)",        1200, 900,  1600, 900,  4},
    {"1440 x 1080 (1080p)",      "1920 x 1080 (1080p)",      1440, 1080, 1920, 1080, 4},
    {"1920 x 1440 (1440p)",      "2560 x 1440 (1440p)",      1920, 1440, 2560, 1440, 4},
    {"2880 x 2160 (4K)",         "3840 x 2160 (4K)",         2880, 2160, 3840, 2160, 4},
};
const int kGolemResPresetCount = (int)(sizeof(kGolemResPresets) / sizeof(kGolemResPresets[0]));

namespace {

int match_res_preset(const GolemDisplayState& d) {
    if (d.native_res || (d.width <= 0 && d.height <= 0)) return 0;
    for (int i = 1; i < kGolemResPresetCount; i++) {
        int pw = d.widescreen ? kGolemResPresets[i].w_16x9 : kGolemResPresets[i].w_4x3;
        int ph = d.widescreen ? kGolemResPresets[i].h_16x9 : kGolemResPresets[i].h_4x3;
        if (d.width == pw && d.height == ph) return i;
    }
    return -1;
}

void format_bytes(uint64_t bytes, char* out, size_t cap) {
    if (bytes >= 1048576ULL) {
        std::snprintf(out, cap, "%.2f MB", (double)bytes / 1048576.0);
    } else if (bytes >= 1024ULL) {
        std::snprintf(out, cap, "%llu KB", (unsigned long long)((bytes + 512ULL) / 1024ULL));
    } else {
        std::snprintf(out, cap, "%llu B", (unsigned long long)bytes);
    }
}

bool icontains(const std::string& hay, const char* needle) {
    if (!needle || !needle[0]) return true;
    std::string h = hay;
    std::string n = needle;
    for (char& c : h) c = (char)std::tolower((unsigned char)c);
    for (char& c : n) c = (char)std::tolower((unsigned char)c);
    return h.find(n) != std::string::npos;
}

} // namespace

unsigned GolemOverlay_DrawQuickMenuPage(GolemOverlayState& st, const GolemPalette& pal, bool focus_first_button) {
    unsigned flags = GOLEM_ACT_NONE;
    const float s = ImGui::GetFontSize() / 16.0f;
    const float btn_h = 36.0f * s;
    const bool focus_first = focus_first_button | GolemOverlay_ConsumeFirstContentFocus();

    auto highlight_if_focused = [&]() {
        if (ImGui::IsItemFocused()) {
            ImVec2 rmin = ImGui::GetItemRectMin();
            ImVec2 rmax = ImGui::GetItemRectMax();
            ImDrawList* dl = ImGui::GetWindowDrawList();
            GolemUI::DrawFocusHighlightRect(dl, rmin, rmax, ImGui::GetStyle().FrameRounding, s);
            dl->AddRectFilled(ImVec2(rmin.x + 2.0f * s, rmin.y + 5.0f * s),
                              ImVec2(rmin.x + 6.0f * s, rmax.y - 5.0f * s),
                              IM_COL32(56, 189, 248, 255), 2.0f * s);
        }
    };

    if (GolemUI::BeginCard("CardQuickMenu", "Quick Menu", "D-Pad / Left Stick to move, A to select, B to return", GolemIcon::Play)) {
        ImGui::PushStyleVar(ImGuiStyleVar_ItemSpacing, ImVec2(8.0f * s, 8.0f * s));
        ImGui::PushStyleColor(ImGuiCol_NavCursor, ImVec4(0, 0, 0, 0));

        ImGui::PushStyleColor(ImGuiCol_Button, ImVec4(pal.accent.x, pal.accent.y, pal.accent.z, 0.28f));
        ImGui::PushStyleColor(ImGuiCol_ButtonHovered, ImVec4(pal.accent.x, pal.accent.y, pal.accent.z, 0.44f));
        if (focus_first) {
            ImGui::SetKeyboardFocusHere();
        }
        if (ImGui::Button("Continue", ImVec2(-1.0f, btn_h))) {
            flags |= GOLEM_ACT_CLOSE_OVERLAY;
        }
        ImGui::SetItemDefaultFocus();
        ImGui::PopStyleColor(2);
        highlight_if_focused();
        GolemUI::RegisterHelp("Close the Quick Menu and return to the game.");

        char save_lbl[64];
        std::snprintf(save_lbl, sizeof(save_lbl), "Save State  (Slot %d)", st.saves.active_slot);
        if (ImGui::Button(save_lbl, ImVec2(-1.0f, btn_h))) {
            if (st.saves.on_save) st.saves.on_save(st.saves.active_slot);
            flags |= GOLEM_ACT_SAVE_SLOT | GOLEM_ACT_CLOSE_OVERLAY;
        }
        highlight_if_focused();
        GolemUI::RegisterHelp("Save the current state into the active slot and resume gameplay.");

        char load_lbl[64];
        std::snprintf(load_lbl, sizeof(load_lbl), "Load State  (Slot %d)", st.saves.active_slot);
        if (ImGui::Button(load_lbl, ImVec2(-1.0f, btn_h))) {
            if (st.saves.on_load) st.saves.on_load(st.saves.active_slot);
            flags |= GOLEM_ACT_LOAD_SLOT | GOLEM_ACT_CLOSE_OVERLAY;
        }
        highlight_if_focused();
        GolemUI::RegisterHelp("Load the saved state from the active slot and resume gameplay.");

        if (ImGui::Button("Reset", ImVec2(-1.0f, btn_h))) {
            flags |= GOLEM_ACT_RESET_PORT | GOLEM_ACT_CLOSE_OVERLAY;
        }
        highlight_if_focused();
        GolemUI::RegisterHelp("Restart this PC port cleanly from the beginning (boot/logos).");

        ImGui::PushStyleColor(ImGuiCol_Button, ImVec4(0.55f, 0.14f, 0.14f, 0.55f));
        ImGui::PushStyleColor(ImGuiCol_ButtonHovered, ImVec4(0.72f, 0.18f, 0.18f, 0.78f));
        if (ImGui::Button("Quit", ImVec2(-1.0f, btn_h))) {
            flags |= GOLEM_ACT_QUIT_PORT | GOLEM_ACT_CLOSE_OVERLAY;
        }
        ImGui::PopStyleColor(2);
        highlight_if_focused();
        GolemUI::RegisterHelp("Close this PC port window cleanly (returns to Golem Play / Golem).");

        ImGui::PopStyleColor();
        ImGui::PopStyleVar();
    }
    GolemUI::EndCard();
    return flags;
}

unsigned GolemOverlay_DrawDisplayPage(GolemOverlayState& st, const GolemPalette& pal) {
    if (st.display.custom_page_draw) {
        st.display.custom_page_draw();
        return GOLEM_ACT_NONE;
    }
    unsigned flags = GOLEM_ACT_NONE;
    auto& d = st.display;

    if (GolemUI::BeginCard("CardScreen", "Screen & View", "Display mode, resolution, widescreen, and FOV", GolemIcon::Display)) {
        const char* modes[] = {"Windowed", "Borderless", "Fullscreen"};
        if (GolemUI::SegmentedControl("disp_mode", "Display Mode", &d.display_mode, modes, 3, d.display_mode != 1,
                                      "Borderless Fullscreen uses desktop native resolution. F11 toggles fullscreen.")) {
            flags |= GOLEM_ACT_SETTINGS_CHANGED | GOLEM_ACT_VIDEO_CHANGED;
        }

        int cur_res = match_res_preset(d);
        const char* res_labels[16] = {};
        char custom_buf[64] = {};
        int res_count = kGolemResPresetCount;
        for (int i = 0; i < kGolemResPresetCount && i < 15; i++) {
            res_labels[i] = d.widescreen ? kGolemResPresets[i].label_16x9 : kGolemResPresets[i].label_4x3;
        }
        int combo_idx = cur_res;
        if (combo_idx < 0) {
            std::snprintf(custom_buf, sizeof(custom_buf), "%d x %d (Custom)", d.width, d.height);
            res_labels[res_count] = custom_buf;
            combo_idx = res_count;
            res_count++;
        }
        if (GolemUI::ComboRow("render_res", "Render Resolution", &combo_idx, res_labels, res_count, !d.native_res,
                              "Output & render target resolution. Desktop Native adapts automatically to your display.")) {
            if (combo_idx == 0) {
                d.native_res = true;
                d.width = 0;
                d.height = 0;
                d.internal_scale = 4;
            } else if (combo_idx < kGolemResPresetCount) {
                d.native_res = false;
                d.width = d.widescreen ? kGolemResPresets[combo_idx].w_16x9 : kGolemResPresets[combo_idx].w_4x3;
                d.height = d.widescreen ? kGolemResPresets[combo_idx].h_16x9 : kGolemResPresets[combo_idx].h_4x3;
                d.internal_scale = kGolemResPresets[combo_idx].internal_scale;
            }
            flags |= GOLEM_ACT_SETTINGS_CHANGED | GOLEM_ACT_VIDEO_CHANGED;
        }

        if (GolemUI::ToggleSwitch("widescreen", "16:9 Widescreen", &d.widescreen, !d.widescreen,
                                  "Widens the 3D viewport to 16:9 while keeping HUD and menus aligned cleanly.")) {
            if (cur_res > 0) {
                d.width = d.widescreen ? kGolemResPresets[cur_res].w_16x9 : kGolemResPresets[cur_res].w_4x3;
            }
            flags |= GOLEM_ACT_SETTINGS_CHANGED | GOLEM_ACT_VIDEO_CHANGED;
        }

        if (d.has_widescreen_hud_option && d.widescreen) {
            const char* hud_pos[] = {"16:9 Corners", "Centered 4:3"};
            int idx = d.widescreen_hud_centered ? 1 : 0;
            if (GolemUI::SegmentedControl("ws_hud", "Widescreen HUD", &idx, hud_pos, 2, d.widescreen_hud_centered,
                                          "Controls whether HUD gauges anchor to the outer 16:9 corners or stay in the 4:3 safe zone.")) {
                d.widescreen_hud_centered = (idx == 1);
                flags |= GOLEM_ACT_SETTINGS_CHANGED | GOLEM_ACT_VIDEO_CHANGED;
            }
        }

        if (d.has_fov) {
            char fov_fmt[64];
            if (d.show_hfov_calc) {
                const float aspect = d.widescreen ? (16.0f / 9.0f) : (4.0f / 3.0f);
                const float hfov = 2.0f * std::atan(std::tan(d.fov * 0.5f * (3.14159265f / 180.0f)) * aspect) * (180.0f / 3.14159265f);
                std::snprintf(fov_fmt, sizeof(fov_fmt), "%%.0f deg (%.0f H)", hfov);
            } else {
                std::snprintf(fov_fmt, sizeof(fov_fmt), "%%.0f deg");
            }
            if (GolemUI::SliderFloat("fov", "Field of View", &d.fov, d.fov_min, d.fov_max, 2.0f, fov_fmt,
                                     std::fabs(d.fov - d.fov_default) > 0.5f,
                                     "Adjusts the 3D camera field of view live. Use Left/Right to step.")) {
                flags |= GOLEM_ACT_SETTINGS_CHANGED | GOLEM_ACT_VIDEO_CHANGED;
            }
        }

        if (d.has_first_person) {
            if (GolemUI::ToggleSwitch("first_person", "First-Person Perspective", &d.first_person, d.first_person,
                                      "Switches gameplay to first-person view with visible hands and weapon (hides the rest of the body).")) {
                flags |= GOLEM_ACT_SETTINGS_CHANGED | GOLEM_ACT_VIDEO_CHANGED;
            }
        }
    }
    GolemUI::EndCard();

    if (GolemUI::BeginCard("CardQuality", "Quality & Performance", "Resolution scale, anti-aliasing, frame rate, and HUD", GolemIcon::Palette)) {
        const char* scales[] = {"1x", "2x", "3x", "4x"};
        int scale_idx = std::clamp(d.internal_scale - 1, 0, 3);
        if (GolemUI::SegmentedControl("int_scale", "Internal Scale", &scale_idx, scales, 4, scale_idx != 3,
                                      "Multiplies internal 3D rendering resolution above native hardware.")) {
            d.internal_scale = scale_idx + 1;
            flags |= GOLEM_ACT_SETTINGS_CHANGED | GOLEM_ACT_VIDEO_CHANGED;
        }

        const char* msaa_items[] = {"Off", "2x", "4x", "8x"};
        int msaa_idx = (d.msaa == 2) ? 1 : (d.msaa == 4 ? 2 : (d.msaa == 8 ? 3 : 0));
        if (GolemUI::SegmentedControl("msaa", "MSAA Anti-Aliasing", &msaa_idx, msaa_items, 4, msaa_idx != 0,
                                      "Hardware multisampling smooths polygon edges at a modest GPU cost.")) {
            const int vals[] = {1, 2, 4, 8};
            d.msaa = vals[msaa_idx];
            flags |= GOLEM_ACT_SETTINGS_CHANGED | GOLEM_ACT_VIDEO_CHANGED;
        }

        if (GolemUI::ToggleSwitch("vsync", "VSync", &d.vsync, !d.vsync,
                                  "Synchronizes frame presentation to monitor refresh to eliminate screen tearing.")) {
            flags |= GOLEM_ACT_SETTINGS_CHANGED | GOLEM_ACT_VIDEO_CHANGED;
        }

        if (GolemUI::SliderInt("fps_cap", "Frame Rate Cap", &d.fps_cap, 0, 240, 15,
                               d.fps_cap == 0 ? "Native / Unlocked" : "%d FPS", d.fps_cap != 60,
                               "Caps host presentation frame rate (0 = Native / Unlocked).")) {
            flags |= GOLEM_ACT_SETTINGS_CHANGED | GOLEM_ACT_VIDEO_CHANGED;
        }

        const char* hud_modes[] = {"Off", "FPS Only", "Frame Graph"};
        int hud_idx = (int)d.hud_mode;
        if (GolemUI::SegmentedControl("hud_mode", "Performance HUD", &hud_idx, hud_modes, 3, hud_idx != 0,
                                      "Displays a lightweight FPS counter or live frame-time sparkline in the corner.")) {
            d.hud_mode = (GolemHudMode)hud_idx;
            st.hud.hud_mode = d.hud_mode;
            flags |= GOLEM_ACT_SETTINGS_CHANGED;
        }
    }
    GolemUI::EndCard();

    if (GolemUI::BeginDrawer("DispAdv", "Advanced Display Options", false, "Graphics API, scaling filter, sharpening, and reset")) {
        if (d.show_graphics_api) {
            const char* apis[] = {"Auto", "Vulkan", "D3D12"};
            int api_idx = 1;
            if (d.graphics_api == "auto") api_idx = 0;
            else if (d.graphics_api == "d3d12") api_idx = 2;
            if (GolemUI::SegmentedControl("gfx_api", "Graphics API", &api_idx, apis, 3, api_idx != 1,
                                          "Vulkan + SPIR-V is recommended on all GPUs.")) {
                const char* vals[] = {"auto", "vulkan", "d3d12"};
                d.graphics_api = vals[api_idx];
                flags |= GOLEM_ACT_SETTINGS_CHANGED | GOLEM_ACT_VIDEO_CHANGED;
            }
        }

        const char* filters[] = {"Smooth (Bilinear)", "Sharp (Nearest)"};
        if (GolemUI::SegmentedControl("tex_filter", "Scaling Filter", &d.texture_filter, filters, 2, d.texture_filter != 0,
                                      "Smooth blends pixels softly; Sharp preserves crisp retro pixel edges.")) {
            flags |= GOLEM_ACT_SETTINGS_CHANGED | GOLEM_ACT_VIDEO_CHANGED;
        }

        if (GolemUI::SliderFloat("sharpen", "Sharpen", &d.sharpen, 0.0f, 1.0f, 0.05f,
                                 d.sharpen > 0.01f ? "%.2f" : "Off", d.sharpen > 0.01f,
                                 "Post-process contrast-adaptive sharpening applied after upscaling.")) {
            if (d.sharpen < 0.02f) d.sharpen = 0.0f;
            flags |= GOLEM_ACT_SETTINGS_CHANGED;
        }

        if (GolemUI::ToggleSwitch("enh_vis", d.enhanced_visuals_label ? d.enhanced_visuals_label : "Enhanced Visuals",
                                  &d.enhanced_visuals, !d.enhanced_visuals,
                                  "Enables 32-bit color depth and Expansion Pak / high-res rendering enhancements.")) {
            flags |= GOLEM_ACT_SETTINGS_CHANGED | GOLEM_ACT_VIDEO_CHANGED;
        }

        ImGui::Spacing();
        if (ImGui::Button("Reset Display & Video to Defaults")) {
            if (d.on_reset_defaults) {
                d.on_reset_defaults();
            } else {
                d.graphics_api = "vulkan";
                d.display_mode = 1;
                d.native_res = true;
                d.width = 0;
                d.height = 0;
                d.internal_scale = 4;
                d.msaa = 1;
                d.widescreen = true;
                d.fov = d.fov_default;
                d.first_person = false;
                d.enhanced_visuals = true;
                d.vsync = true;
                d.fps_cap = 60;
                d.texture_filter = 0;
                d.sharpen = 0.0f;
            }
            flags |= GOLEM_ACT_SETTINGS_CHANGED | GOLEM_ACT_VIDEO_CHANGED;
        }
        GolemUI::RegisterHelp("Restores recommended borderless native Vulkan defaults for this page.");
    }
    GolemUI::EndDrawer();

    (void)pal;
    return flags;
}

unsigned GolemOverlay_DrawAudioPage(GolemOverlayState& st, const GolemPalette& pal) {
    if (st.audio.custom_page_draw) {
        st.audio.custom_page_draw();
        return GOLEM_ACT_NONE;
    }
    unsigned flags = GOLEM_ACT_NONE;
    auto& a = st.audio;

    if (GolemUI::BeginCard("CardAudio", "Sound Output", "Master mixing, mute, and live device telemetry", GolemIcon::Audio)) {
        if (GolemUI::SliderInt("master_vol", "Master Volume", &a.master_volume, 0, 100, 5, "%d%%", a.master_volume != 100,
                               "Adjusts overall SDL2 audio output gain (0% to 100%).")) {
            flags |= GOLEM_ACT_SETTINGS_CHANGED;
        }

        if (GolemUI::ToggleSwitch("mute_audio", "Mute Audio", &a.mute, a.mute,
                                  "Silences all game and fast-forward audio output without changing master volume.")) {
            flags |= GOLEM_ACT_SETTINGS_CHANGED;
        }

        ImGui::Spacing();
        ImGui::TextDisabled("Output Stream: %u Hz  |  Queued Audio Buffers: %llu",
                            a.sample_rate, (unsigned long long)a.queued_calls);
    }
    GolemUI::EndCard();

    if (GolemUI::BeginCard("CardFastForward", "Fast-Forward (F8)", "Speed multiplier and audio pacing", GolemIcon::FastForward)) {
        bool ff = a.fast_forward_active;
        if (GolemUI::ToggleSwitch("ff_active", "Fast-Forward Active", &ff, ff,
                                  "Runs CPU/emulation faster while throttling display scanouts to 60 Hz.")) {
            a.fast_forward_active = ff;
            st.hud.fast_forward_active = ff;
            if (a.on_toggle_fast_forward) a.on_toggle_fast_forward(ff);
        }

        if (GolemUI::SliderFloat("ff_speed", "Fast-Forward Speed", &a.fast_forward_speed, 1.5f, 6.0f, 0.5f, "%.1fx",
                                 std::fabs(a.fast_forward_speed - 3.0f) > 0.05f,
                                 "Target emulation speed multiplier when F8 Fast-Forward is toggled on.")) {
            st.hud.fast_forward_speed = a.fast_forward_speed;
            flags |= GOLEM_ACT_SETTINGS_CHANGED;
        }

        if (GolemUI::ToggleSwitch("ff_audio", "Play Audio During Fast-Forward", &a.fast_forward_audio, !a.fast_forward_audio,
                                  "Box-averages audio in lockstep during fast-forward, or mutes cleanly if turned off.")) {
            flags |= GOLEM_ACT_SETTINGS_CHANGED;
        }

        ImGui::Spacing();
        if (ImGui::Button("Reset Audio to Defaults")) {
            if (a.on_reset_defaults) {
                a.on_reset_defaults();
            } else {
                a.master_volume = 100;
                a.mute = false;
                a.fast_forward_speed = 3.0f;
                a.fast_forward_audio = true;
            }
            flags |= GOLEM_ACT_SETTINGS_CHANGED;
        }
    }
    GolemUI::EndCard();

    (void)pal;
    return flags;
}

unsigned GolemOverlay_DrawControlsPage(GolemOverlayState& st, const GolemPalette& pal) {
    if (st.controls.custom_page_draw) {
        st.controls.custom_page_draw();
        return GOLEM_ACT_NONE;
    }
    unsigned flags = GOLEM_ACT_NONE;
    auto& c = st.controls;
    const float s = ImGui::GetFontSize() / 16.0f;

    /* 1. Camera & Look right at the top (zero scrolling required) */
    if (GolemUI::BeginCard("CardCameraLook", "Camera & Look", "X/Y axis inversion and stick / mouse sensitivity", GolemIcon::Controls)) {
        if (c.has_invert_look_x) {
            if (GolemUI::ToggleSwitch("inv_x", "Invert Camera X (Left / Right)", &c.invert_look_x, c.invert_look_x,
                                      "Reverses horizontal camera look / turn on both Right Stick and Mouse.")) {
                flags |= GOLEM_ACT_SETTINGS_CHANGED;
            }
        }
        if (GolemUI::ToggleSwitch("inv_y", "Invert Camera Y (Up / Down)", &c.invert_look_y, c.invert_look_y,
                                  "Reverses vertical camera pitch / look on both Right Stick and Mouse.")) {
            flags |= GOLEM_ACT_SETTINGS_CHANGED;
        }
        if (c.has_twin_stick_tuning && !c.classic_controls) {
            if (GolemUI::SliderFloat("stick_sens", "Right Stick Sensitivity", &c.twin_stick_sensitivity, 0.20f, 3.00f, 0.10f,
                                     "%.2fx", std::fabs(c.twin_stick_sensitivity - 1.0f) > 0.01f,
                                     "Scales Right Stick look/turn speed in Modern mode.")) {
                flags |= GOLEM_ACT_SETTINGS_CHANGED;
            }
        }
        if (GolemUI::SliderFloat("mouse_sens", "Mouse Sensitivity", &c.mouse_sensitivity, 0.20f, 3.00f, 0.10f,
                                 "%.2fx", std::fabs(c.mouse_sensitivity - 1.0f) > 0.01f,
                                 "Scales mouse look speed (ADS scales proportionally).")) {
            flags |= GOLEM_ACT_SETTINGS_CHANGED;
        }
    }
    GolemUI::EndCard();

    /* 2. Control Style & Feel */
    if (GolemUI::BeginCard("CardControlStyle", "Control Style & Feel", "Mode selection, device status, and rumble", GolemIcon::Controls)) {
        ImGui::AlignTextToFramePadding();
        ImGui::TextDisabled("Active Device:");
        ImGui::SameLine();
        GolemUI::Badge(c.active_controller_name.empty() ? "Keyboard / Mouse" : c.active_controller_name.c_str(),
                       pal.accent_soft, pal.text_primary);
        if (c.on_test_rumble) {
            ImGui::SameLine();
            if (ImGui::SmallButton("Test Rumble")) {
                c.on_test_rumble();
            }
            if (ImGui::IsItemFocused()) GolemOverlay_NotifyFocusedItemConsumesLeft();
            GolemUI::RegisterHelp("Pulses the connected controller's rumble motors for 350 ms.");
        }

        if (c.smart_filter_enabled) {
            int mode_idx = (c.custom_controls || c.is_custom_profile) ? 2 : (c.classic_controls ? 1 : 0);
            const char* mode_items[] = {"Modern", "Classic", "Custom"};
            if (GolemUI::SegmentedControl("ctrl_mode", "Control Mode", &mode_idx, mode_items, 3, mode_idx != 0,
                                          "Modern: twin-stick + mouse look. Classic: 1:1 original console layout. Custom: manual bindings.")) {
                if (mode_idx == 0) {
                    c.classic_controls = false;
                    c.custom_controls = false;
                    if (c.on_classic_changed) c.on_classic_changed(false);
                    if (c.on_custom_changed) c.on_custom_changed(false);
                } else if (mode_idx == 1) {
                    c.classic_controls = true;
                    c.custom_controls = false;
                    if (c.on_custom_changed) c.on_custom_changed(false);
                    if (c.on_classic_changed) c.on_classic_changed(true);
                } else {
                    c.classic_controls = false;
                    c.custom_controls = true;
                    if (c.on_classic_changed) c.on_classic_changed(false);
                    if (c.on_custom_changed) c.on_custom_changed(true);
                }
                flags |= GOLEM_ACT_SETTINGS_CHANGED;
            }
        } else if (!c.profile_names.empty()) {
            const char* prof_ptrs[16] = {};
            int n = std::min((int)c.profile_names.size(), 16);
            for (int i = 0; i < n; i++) prof_ptrs[i] = c.profile_names[i].c_str();
            if (GolemUI::ComboRow("ctrl_prof", "Control Profile", &c.active_profile_idx, prof_ptrs, n,
                                  c.active_profile_idx != 0, "Switch control profile.")) {
                if (c.on_profile_changed) c.on_profile_changed(c.active_profile_idx);
                flags |= GOLEM_ACT_SETTINGS_CHANGED;
            }
        }

        if (GolemUI::ToggleSwitch("rumble", "Controller Rumble", &c.rumble_enabled, !c.rumble_enabled,
                                  "Enables force-feedback rumble effects on supported controllers.")) {
            flags |= GOLEM_ACT_SETTINGS_CHANGED;
        }
    }
    GolemUI::EndCard();

    /* 3. Game Controls (in-game actions with side-by-side Keyboard & Mouse and Controller bindings) */
    if (!c.action_bindings.empty()) {
        if (GolemUI::BeginCard("CardGameControls", "Game Controls",
                               "Click any Keyboard & Mouse or Controller binding to rebind (Right-click to clear, Esc to cancel)",
                               GolemIcon::Controls)) {
            if (ImGui::Button("Reset Game Controls to Defaults")) {
                if (c.on_cancel_action_bind) c.on_cancel_action_bind();
                if (c.on_reset_action_bindings) c.on_reset_action_bindings();
                flags |= GOLEM_ACT_SETTINGS_CHANGED;
            }
            if (ImGui::IsItemFocused()) GolemOverlay_NotifyFocusedItemConsumesLeft();
            ImGui::Spacing();

            if (ImGui::BeginTable("GameActionsTbl", 3,
                                  ImGuiTableFlags_RowBg | ImGuiTableFlags_BordersInnerV | ImGuiTableFlags_SizingStretchProp)) {
                ImGui::TableSetupColumn("Game Action", ImGuiTableColumnFlags_WidthFixed, 225.0f * s);
                ImGui::TableSetupColumn("Keyboard & Mouse", ImGuiTableColumnFlags_WidthStretch);
                ImGui::TableSetupColumn("Controller", ImGuiTableColumnFlags_WidthStretch);
                ImGui::TableHeadersRow();

                for (int i = 0; i < (int)c.action_bindings.size(); i++) {
                    auto& row = c.action_bindings[i];
                    ImGui::PushID(i);
                    ImGui::TableNextRow();

                    ImGui::TableSetColumnIndex(0);
                    ImGui::AlignTextToFramePadding();
                    ImGui::TextUnformatted(row.action_name.c_str());
                    if (!row.note.empty()) {
                        GolemUI::RegisterHelp(row.note.c_str());
                    }

                    ImGui::TableSetColumnIndex(1);
                    if (!row.kbm_rebindable) {
                        ImGui::AlignTextToFramePadding();
                        GolemUI::Badge(row.kbm_text.c_str(), pal.accent_soft, pal.text_muted);
                    } else if (row.is_capturing_kbm) {
                        ImGui::PushStyleColor(ImGuiCol_Button, pal.accent_soft);
                        ImGui::PushStyleColor(ImGuiCol_Text, pal.warning);
                        if (ImGui::Button("Press key / mouse... (Esc)##kbm", ImVec2(-1.0f, 0.0f))) {
                            if (c.on_cancel_action_bind) c.on_cancel_action_bind();
                        }
                        ImGui::PopStyleColor(2);
                        if (ImGui::IsItemFocused()) GolemOverlay_NotifyFocusedItemConsumesLeft();
                    } else {
                        std::string lbl = (row.kbm_text.empty() ? std::string("Unbound") : row.kbm_text) + "##kbm";
                        if (ImGui::Button(lbl.c_str(), ImVec2(-1.0f, 0.0f))) {
                            if (c.on_begin_action_bind) c.on_begin_action_bind(i, false);
                        }
                        if (ImGui::IsItemClicked(ImGuiMouseButton_Right)) {
                            if (c.on_clear_action_bind) c.on_clear_action_bind(i, false);
                            flags |= GOLEM_ACT_SETTINGS_CHANGED;
                        }
                        if (ImGui::IsItemFocused()) GolemOverlay_NotifyFocusedItemConsumesLeft();
                    }

                    ImGui::TableSetColumnIndex(2);
                    if (!row.controller_rebindable) {
                        ImGui::AlignTextToFramePadding();
                        GolemUI::Badge(row.controller_text.c_str(), pal.accent_soft, pal.text_muted);
                    } else if (row.is_capturing_controller) {
                        ImGui::PushStyleColor(ImGuiCol_Button, pal.accent_soft);
                        ImGui::PushStyleColor(ImGuiCol_Text, pal.warning);
                        if (ImGui::Button("Press button... (Esc)##ctrl", ImVec2(-1.0f, 0.0f))) {
                            if (c.on_cancel_action_bind) c.on_cancel_action_bind();
                        }
                        ImGui::PopStyleColor(2);
                        if (ImGui::IsItemFocused()) GolemOverlay_NotifyFocusedItemConsumesLeft();
                    } else {
                        std::string lbl = (row.controller_text.empty() ? std::string("Unbound") : row.controller_text) + "##ctrl";
                        if (ImGui::Button(lbl.c_str(), ImVec2(-1.0f, 0.0f))) {
                            if (c.on_begin_action_bind) c.on_begin_action_bind(i, true);
                        }
                        if (ImGui::IsItemClicked(ImGuiMouseButton_Right)) {
                            if (c.on_clear_action_bind) c.on_clear_action_bind(i, true);
                            flags |= GOLEM_ACT_SETTINGS_CHANGED;
                        }
                        if (ImGui::IsItemFocused()) GolemOverlay_NotifyFocusedItemConsumesLeft();
                    }

                    ImGui::PopID();
                }
                ImGui::EndTable();
            }
        }
        GolemUI::EndCard();
    }

    /* 4. Collapsible Drawer: Rebind Controls (raw console overrides in Custom mode) */
    const bool is_custom = c.custom_controls || c.is_custom_profile;
    const char* rebind_title = !c.action_bindings.empty()
        ? "Raw Console Button Remapping (Custom Mode)"
        : "Rebind Controls";
    const char* rebind_sub = !c.action_bindings.empty()
        ? "Low-level original console button overrides used only when Control Mode is Custom"
        : "Click Bind then press any gamepad button, axis, hat, or keyboard key";
    if (GolemUI::BeginDrawer("CtrlRebind", rebind_title, is_custom, rebind_sub)) {
        if (!c.custom_bindings.empty()) {
            if (ImGui::Button("Reset Custom Bindings to Defaults")) {
                if (c.on_cancel_bind) c.on_cancel_bind();
                if (c.on_reset_bindings) c.on_reset_bindings();
                flags |= GOLEM_ACT_SETTINGS_CHANGED;
            }
            ImGui::Spacing();
            if (ImGui::BeginTable("CustomBindsTbl", 4,
                                  ImGuiTableFlags_RowBg | ImGuiTableFlags_BordersInnerV | ImGuiTableFlags_SizingStretchProp)) {
                ImGui::TableSetupColumn("Action", ImGuiTableColumnFlags_WidthFixed, 170.0f * s);
                ImGui::TableSetupColumn("Assigned Input", ImGuiTableColumnFlags_WidthStretch);
                ImGui::TableSetupColumn("Bind", ImGuiTableColumnFlags_WidthFixed, 130.0f * s);
                ImGui::TableSetupColumn("Clear", ImGuiTableColumnFlags_WidthFixed, 70.0f * s);
                ImGui::TableHeadersRow();

                for (int i = 0; i < (int)c.custom_bindings.size(); i++) {
                    auto& row = c.custom_bindings[i];
                    ImGui::PushID(i);
                    ImGui::TableNextRow();
                    ImGui::TableSetColumnIndex(0);
                    ImGui::AlignTextToFramePadding();
                    ImGui::TextUnformatted(row.action_name.c_str());

                    ImGui::TableSetColumnIndex(1);
                    ImGui::AlignTextToFramePadding();
                    if (row.is_capturing) {
                        ImGui::TextColored(pal.warning, "Waiting for input...");
                    } else {
                        ImGui::TextUnformatted(row.assigned_text.c_str());
                    }

                    ImGui::TableSetColumnIndex(2);
                    if (row.is_capturing) {
                        if (ImGui::Button("Listening... (Esc)", ImVec2(-1.0f, 0.0f))) {
                            if (c.on_cancel_bind) c.on_cancel_bind();
                        }
                    } else {
                        if (ImGui::Button("Bind", ImVec2(-1.0f, 0.0f))) {
                            if (c.on_begin_bind) c.on_begin_bind(i);
                        }
                    }

                    ImGui::TableSetColumnIndex(3);
                    if (ImGui::Button("Clear", ImVec2(-1.0f, 0.0f))) {
                        if (c.on_clear_bind) c.on_clear_bind(i);
                        flags |= GOLEM_ACT_SETTINGS_CHANGED;
                    }
                    if (ImGui::IsItemFocused()) GolemOverlay_NotifyFocusedItemConsumesLeft();
                    ImGui::PopID();
                }
                ImGui::EndTable();
            }
        } else {
            ImGui::TextDisabled("No custom binding slots exposed for this profile.");
        }
    }
    GolemUI::EndDrawer();

    /* 4. Collapsible Drawer: Advanced Tuning & Controller Tester */
    if (GolemUI::BeginDrawer("CtrlAdv", "Advanced Tuning & Controller Tester", false,
                             "Deadzones, thresholds, button swaps, active mapping, and live controller visualizer")) {
        if (GolemUI::SliderFloat("stick_dz", "Left Stick Deadzone", &c.stick_deadzone, 0.0f, 0.45f, 0.05f,
                                 "%.2f", std::fabs(c.stick_deadzone - 0.15f) > 0.01f,
                                 "Inner deadzone shown as the amber ring inside the live stick visualizer.")) {
            flags |= GOLEM_ACT_SETTINGS_CHANGED;
        }
        if (c.has_c_stick_threshold) {
            if (GolemUI::SliderFloat("c_thresh", "Right Stick -> C-Buttons", &c.c_stick_threshold, 0.15f, 0.85f, 0.05f,
                                     "%.2f", std::fabs(c.c_stick_threshold - 0.45f) > 0.01f,
                                     "Threshold at which Right Stick triggers digital C-buttons in Classic mode.")) {
                flags |= GOLEM_ACT_SETTINGS_CHANGED;
            }
        }
        if (GolemUI::SliderFloat("trig_thresh", "Trigger Threshold (LT/RT)", &c.trigger_threshold, 0.05f, 0.80f, 0.05f,
                                 "%.2f", std::fabs(c.trigger_threshold - 0.25f) > 0.01f,
                                 "Trigger pull distance required to register as pressed.")) {
            flags |= GOLEM_ACT_SETTINGS_CHANGED;
        }
        if (c.has_swap_z_and_l) {
            if (GolemUI::ToggleSwitch("swap_zl", "Swap Z and L (LT <-> Select)", &c.swap_z_and_l, c.swap_z_and_l,
                                      "Swaps N64 Z trigger and L shoulder button on modern controllers.")) {
                flags |= GOLEM_ACT_SETTINGS_CHANGED;
            }
        }
        if (c.has_swap_stick_and_dpad) {
            if (GolemUI::ToggleSwitch("swap_sd", "Swap Left Stick and D-Pad", &c.swap_stick_and_dpad, c.swap_stick_and_dpad,
                                      "Uses the controller D-Pad for analog movement and Left Stick for D-Pad.")) {
                flags |= GOLEM_ACT_SETTINGS_CHANGED;
            }
        }

        if (!c.mapping_bullets.empty()) {
            ImGui::Spacing();
            ImGui::SeparatorText(c.controller_mapping_title.empty() ? "Active Controller Mapping" : c.controller_mapping_title.c_str());
            for (const auto& line : c.mapping_bullets) {
                ImGui::BulletText("%s", line.c_str());
            }
        }
        if (!c.mkb_mapping_bullets.empty()) {
            ImGui::Spacing();
            ImGui::SeparatorText("Active MKB Mapping");
            for (const auto& line : c.mkb_mapping_bullets) {
                ImGui::BulletText("%s", line.c_str());
            }
        }

        ImGui::Spacing();
        GolemUI::DrawControllerVisualizer(c.live_pad, c.stick_deadzone, st.host.platform, pal);
        ImGui::TextDisabled("Live Output: Buttons=0x%04llX  |  Stick=(%d, %d)",
                            (unsigned long long)c.live_buttons_raw, c.live_stick_x, c.live_stick_y);
    }
    GolemUI::EndDrawer();

    return flags;
}

unsigned GolemOverlay_DrawHotkeysPage(GolemOverlayState& st, const GolemPalette& pal) {
    if (st.hotkeys.custom_page_draw) {
        st.hotkeys.custom_page_draw();
        return GOLEM_ACT_NONE;
    }
    unsigned flags = GOLEM_ACT_NONE;
    auto& hk = st.hotkeys;
    const float s = ImGui::GetFontSize() / 16.0f;

    if (GolemUI::BeginCard("CardPadChord", "Couch / Controller Overlay Shortcut",
                           "Open and close the F1 overlay directly from a gamepad", GolemIcon::Hotkeys)) {
        const char* chords[] = {"Off", "L3 + R3", "Back + Start", "LB + RB + Start"};
        if (GolemUI::SegmentedControl("gp_chord", "Gamepad Toggle Chord", &hk.gamepad_chord_idx, chords, 4, hk.gamepad_chord_idx != 1,
                                      "Hold this button combination on your controller to toggle the F1 menu from the couch.")) {
            flags |= GOLEM_ACT_SETTINGS_CHANGED;
        }
    }
    GolemUI::EndCard();

    if (GolemUI::BeginCard("CardHotkeys", "Keyboard Hotkeys", "Global emulator & PC port shortcuts", GolemIcon::Hotkeys)) {
        if (ImGui::Button("Reset Hotkeys to Defaults")) {
            if (hk.on_reset_defaults) {
                hk.on_reset_defaults();
            } else {
                for (auto& e : hk.entries) {
                    e.binding_text = e.default_text;
                    e.capturing = false;
                }
            }
            flags |= GOLEM_ACT_SETTINGS_CHANGED;
        }
        ImGui::Spacing();

        if (ImGui::BeginTable("HotkeysTbl", 4,
                              ImGuiTableFlags_RowBg | ImGuiTableFlags_BordersInnerV | ImGuiTableFlags_SizingStretchProp)) {
            ImGui::TableSetupColumn("Action", ImGuiTableColumnFlags_WidthFixed, 175.0f * s);
            ImGui::TableSetupColumn("Description", ImGuiTableColumnFlags_WidthStretch);
            ImGui::TableSetupColumn("Shortcut", ImGuiTableColumnFlags_WidthFixed, 120.0f * s);
            ImGui::TableSetupColumn("Edit", ImGuiTableColumnFlags_WidthFixed, 115.0f * s);
            ImGui::TableHeadersRow();

            for (int i = 0; i < (int)hk.entries.size(); i++) {
                auto& e = hk.entries[i];
                ImGui::PushID(i);
                ImGui::TableNextRow();
                ImGui::TableSetColumnIndex(0);
                ImGui::AlignTextToFramePadding();
                ImGui::TextUnformatted(e.label.c_str());

                ImGui::TableSetColumnIndex(1);
                ImGui::AlignTextToFramePadding();
                ImGui::TextDisabled("%s", e.description.c_str());

                ImGui::TableSetColumnIndex(2);
                ImGui::AlignTextToFramePadding();
                if (e.capturing) {
                    ImGui::TextColored(pal.warning, "Press key...");
                } else {
                    GolemUI::Badge(e.binding_text.c_str(), pal.accent_soft, pal.text_primary);
                }

                ImGui::TableSetColumnIndex(3);
                if (e.capturing) {
                    if (ImGui::Button("Cancel", ImVec2(-1.0f, 0.0f))) {
                        e.capturing = false;
                        if (hk.on_cancel_capture) hk.on_cancel_capture();
                    }
                } else {
                    if (ImGui::Button("Rebind", ImVec2(-1.0f, 0.0f))) {
                        for (auto& o : hk.entries) o.capturing = false;
                        e.capturing = true;
                        if (hk.on_begin_capture) hk.on_begin_capture(i);
                    }
                }
                ImGui::PopID();
            }
            ImGui::EndTable();
        }
    }
    GolemUI::EndCard();

    return flags;
}

unsigned GolemOverlay_DrawSavesPage(GolemOverlayState& st, const GolemPalette& pal, uint32_t now_ms) {
    if (st.saves.custom_page_draw) {
        st.saves.custom_page_draw();
        return GOLEM_ACT_NONE;
    }
    unsigned flags = GOLEM_ACT_NONE;
    auto& sv = st.saves;
    const float s = ImGui::GetFontSize() / 16.0f;

    if (GolemUI::BeginCard("CardSaveHeader", "Quick Save Slots",
                           "Instant RAM + overlay snapshots (F5 saves active slot, F9 loads active slot)", GolemIcon::Saves)) {
        if (ImGui::Button("Quick Save Active Slot (F5)")) {
            if (sv.on_save) sv.on_save(sv.active_slot);
            flags |= GOLEM_ACT_SAVE_SLOT;
            GolemOverlay_PushToast(st, "Saved Quick Save state", now_ms, 1);
        }
        ImGui::SameLine();
        if (ImGui::Button("Quick Load Active Slot (F9)")) {
            if (sv.on_load) sv.on_load(sv.active_slot);
            flags |= GOLEM_ACT_LOAD_SLOT;
            GolemOverlay_PushToast(st, "Loaded Quick Save state", now_ms, 0);
        }
        if (ImGui::IsItemFocused()) GolemOverlay_NotifyFocusedItemConsumesLeft();
        if (sv.on_open_folder) {
            ImGui::SameLine();
            if (ImGui::Button("Open Saves Folder")) {
                sv.on_open_folder();
            }
            if (ImGui::IsItemFocused()) GolemOverlay_NotifyFocusedItemConsumesLeft();
        }
    }
    GolemUI::EndCard();

    float avail_w = ImGui::GetContentRegionAvail().x;
    int cols = (avail_w > 540.0f * s) ? 2 : 1;
    float gap = 10.0f * s;
    float card_w = (avail_w - gap * (cols - 1)) / (float)cols;

    for (int i = 0; i < (int)sv.slots.size(); i++) {
        const auto& slot = sv.slots[i];
        if (cols > 1 && (i % cols) != 0) ImGui::SameLine(0.0f, gap);

        ImGui::PushID(i);
        bool is_active = (sv.active_slot == slot.slot_index);
        if (is_active) {
            ImGui::PushStyleColor(ImGuiCol_Border, pal.accent);
        }
        ImGuiChildFlags scflags = ImGuiChildFlags_Borders | ImGuiChildFlags_AutoResizeY | ImGuiChildFlags_AlwaysUseWindowPadding;
#if IMGUI_VERSION_NUM >= 19090
        scflags |= ImGuiChildFlags_NavFlattened;
#endif
        ImGui::BeginChild("SaveSlotCard", ImVec2(card_w, 0.0f), scflags);
        if (is_active) ImGui::PopStyleColor();

        char slot_lbl[32];
        std::snprintf(slot_lbl, sizeof(slot_lbl), "SLOT %d", slot.slot_index);
        GolemUI::Badge(slot_lbl, is_active ? pal.accent_soft : pal.control_bg,
                       is_active ? pal.accent_hover : pal.text_primary);
        if (is_active) {
            ImGui::SameLine();
            GolemUI::Badge("ACTIVE (F5/F9)", pal.accent_soft, pal.accent_hover);
        } else {
            ImGui::SameLine();
            if (ImGui::SmallButton("Set Active")) {
                sv.active_slot = slot.slot_index;
            }
        }

        ImGui::Spacing();
        float thumb_w = std::max(120.0f * s, ImGui::GetContentRegionAvail().x);
        float thumb_h = thumb_w * (9.0f / 16.0f);
        if (slot.exists && slot.thumb_tex_id != 0) {
            ImGui::Image(ImTextureRef((ImTextureID)(uintptr_t)slot.thumb_tex_id), ImVec2(thumb_w, thumb_h));
        } else {
            ImVec2 tp = ImGui::GetCursorScreenPos();
            ImGui::Dummy(ImVec2(thumb_w, thumb_h));
            ImDrawList* dl = ImGui::GetWindowDrawList();
            dl->AddRectFilled(tp, ImVec2(tp.x + thumb_w, tp.y + thumb_h),
                              ImGui::ColorConvertFloat4ToU32(ImVec4(0.06f, 0.07f, 0.09f, 1.0f)), 5.0f * s);
            dl->AddRect(tp, ImVec2(tp.x + thumb_w, tp.y + thumb_h),
                        ImGui::ColorConvertFloat4ToU32(pal.card_border), 5.0f * s);
            const char* msg = slot.exists ? "Snapshot Ready" : "Empty Slot";
            ImVec2 ms = ImGui::CalcTextSize(msg);
            dl->AddText(ImVec2(tp.x + (thumb_w - ms.x) * 0.5f, tp.y + (thumb_h - ms.y) * 0.5f),
                        ImGui::ColorConvertFloat4ToU32(pal.text_muted), msg);
        }

        ImGui::Spacing();
        if (slot.exists) {
            ImGui::TextUnformatted(slot.label.empty() ? "Saved State" : slot.label.c_str());
            char sz_buf[32];
            format_bytes(slot.size_bytes, sz_buf, sizeof(sz_buf));
            ImGui::TextDisabled("%s  |  %s", slot.timestamp.empty() ? "Recorded" : slot.timestamp.c_str(), sz_buf);
        } else {
            ImGui::TextDisabled("No snapshot stored in Slot %d", slot.slot_index);
            ImGui::TextDisabled("Press Save or F5 while playing");
        }

        ImGui::Spacing();
        float bw = (ImGui::GetContentRegionAvail().x - 12.0f * s) / 3.0f;
        if (ImGui::Button("Save", ImVec2(bw, 0.0f))) {
            sv.active_slot = slot.slot_index;
            if (sv.on_save) sv.on_save(slot.slot_index);
            flags |= GOLEM_ACT_SAVE_SLOT;
            char msg[64];
            std::snprintf(msg, sizeof(msg), "Saved Slot %d", slot.slot_index);
            GolemOverlay_PushToast(st, msg, now_ms, 1);
        }
        ImGui::SameLine();
        if (!slot.exists) ImGui::BeginDisabled();
        if (ImGui::Button("Load", ImVec2(bw, 0.0f))) {
            sv.active_slot = slot.slot_index;
            if (sv.on_load) sv.on_load(slot.slot_index);
            flags |= GOLEM_ACT_LOAD_SLOT;
            char msg[64];
            std::snprintf(msg, sizeof(msg), "Loaded Slot %d", slot.slot_index);
            GolemOverlay_PushToast(st, msg, now_ms, 0);
        }
        if (ImGui::IsItemFocused()) GolemOverlay_NotifyFocusedItemConsumesLeft();
        ImGui::SameLine();
        if (ImGui::Button("Delete", ImVec2(bw, 0.0f))) {
            if (sv.on_delete) sv.on_delete(slot.slot_index);
        }
        if (ImGui::IsItemFocused()) GolemOverlay_NotifyFocusedItemConsumesLeft();
        if (!slot.exists) ImGui::EndDisabled();

        ImGui::EndChild();
        ImGui::PopID();
        if (cols == 1 || (i % cols) == (cols - 1)) ImGui::Spacing();
    }

    return flags;
}

unsigned GolemOverlay_DrawModsPage(GolemOverlayState& st, const GolemPalette& pal) {
    if (st.mods.custom_page_draw) {
        st.mods.custom_page_draw();
        return GOLEM_ACT_NONE;
    }
    unsigned flags = GOLEM_ACT_NONE;
    auto& m = st.mods;
    const float s = ImGui::GetFontSize() / 16.0f;

    int active_cnt = 0;
    for (const auto& it : m.items) {
        if (it.enabled) active_cnt++;
    }

    if (m.pending_reload) {
        ImGui::PushStyleColor(ImGuiCol_ChildBg, ImVec4(0.27f, 0.16f, 0.05f, 0.96f));
        ImGui::PushStyleColor(ImGuiCol_Border, pal.warning);
        ImGuiChildFlags rcflags = ImGuiChildFlags_Borders | ImGuiChildFlags_AutoResizeY | ImGuiChildFlags_AlwaysUseWindowPadding;
#if IMGUI_VERSION_NUM >= 19090
        rcflags |= ImGuiChildFlags_NavFlattened;
#endif
        ImGui::BeginChild("ReloadBanner", ImVec2(-1.0f, 0.0f), rcflags);
        ImGui::PopStyleColor(2);

        ImVec2 ic = ImGui::GetCursorScreenPos();
        GolemUI::DrawIcon(ImGui::GetWindowDrawList(), GolemIcon::Warning,
                          ImVec2(ic.x + 9.0f * s, ic.y + 9.0f * s), 18.0f * s, ImGui::ColorConvertFloat4ToU32(pal.warning));
        ImGui::SetCursorPosX(ImGui::GetCursorPosX() + 26.0f * s);
        ImGui::TextColored(pal.warning, "RELOAD REQUIRED TO APPLY MOD CHANGES");
        ImGui::TextWrapped(
            "WARNING: F5/F9 Quick Save states do NOT transfer when changing enabled mods. "
            "Save inside the game's normal Save / Memory Card / Controller Pak menu before reloading.");
        ImGui::Spacing();
        if (ImGui::Button("Save & Reload Port")) {
            if (m.on_save_and_reload) m.on_save_and_reload();
            flags |= GOLEM_ACT_SETTINGS_CHANGED | GOLEM_ACT_RELOAD_PORT;
        }
        ImGui::SameLine();
        if (ImGui::Button("Discard Pending Changes")) {
            if (m.on_discard_pending) m.on_discard_pending();
            flags |= GOLEM_ACT_SETTINGS_CHANGED;
        }
        if (ImGui::IsItemFocused()) GolemOverlay_NotifyFocusedItemConsumesLeft();
        ImGui::EndChild();
        ImGui::Spacing();
    }

    if (GolemUI::BeginCard("CardModsHeader", "Mod Override House (mods/)",
                           "Discovered strictly A -> Z; prefix Z_ to override earlier mods", GolemIcon::Mods)) {
        char cnt_buf[64];
        std::snprintf(cnt_buf, sizeof(cnt_buf), "%d / %d ENABLED", active_cnt, (int)m.items.size());
        GolemUI::Badge(cnt_buf, pal.accent_soft, pal.accent_hover);
        ImGui::SameLine();
        if (ImGui::SmallButton("Enable All")) {
            for (int i = 0; i < (int)m.items.size(); i++) {
                m.items[i].enabled = true;
                if (m.on_toggle) m.on_toggle(i, true);
            }
            if (m.on_enable_all) m.on_enable_all();
            flags |= GOLEM_ACT_SETTINGS_CHANGED;
        }
        ImGui::SameLine();
        if (ImGui::SmallButton("Disable All")) {
            for (int i = 0; i < (int)m.items.size(); i++) {
                m.items[i].enabled = false;
                if (m.on_toggle) m.on_toggle(i, false);
            }
            if (m.on_disable_all) m.on_disable_all();
            flags |= GOLEM_ACT_SETTINGS_CHANGED;
        }
        if (ImGui::IsItemFocused()) GolemOverlay_NotifyFocusedItemConsumesLeft();
        if (m.on_open_mods_folder) {
            ImGui::SameLine();
            if (ImGui::SmallButton("Open mods/ Folder")) {
                m.on_open_mods_folder();
            }
            if (ImGui::IsItemFocused()) GolemOverlay_NotifyFocusedItemConsumesLeft();
        }
    }
    GolemUI::EndCard();

    auto draw_mod_section = [&](const char* card_id, const char* title, const char* subtitle, bool want_blueprint) {
        int count = 0;
        for (const auto& it : m.items) {
            bool is_bp = (it.source == "blueprint");
            if (is_bp == want_blueprint) count++;
        }
        if (count == 0 && want_blueprint) return;

        if (GolemUI::BeginCard(card_id, title, subtitle, GolemIcon::Mods)) {
            if (count == 0) {
                ImGui::TextDisabled("No custom mod folders found in mods/.");
            } else {
                int drawn = 0;
                for (int i = 0; i < (int)m.items.size(); i++) {
                    auto& it = m.items[i];
                    if ((it.source == "blueprint") != want_blueprint) continue;
                    if (drawn > 0) ImGui::Separator();
                    drawn++;

                    ImGui::PushID(i);
                    char ord[24];
                    std::snprintf(ord, sizeof(ord), "#%d", it.load_order);
                    GolemUI::Badge(ord, pal.control_bg, pal.text_muted);
                    ImGui::SameLine();
                    if (!it.version.empty()) {
                        GolemUI::Badge(it.version.c_str(), pal.accent_soft, pal.text_primary);
                        ImGui::SameLine();
                    }
                    if (it.has_dll) {
                        GolemUI::Badge("DLL", ImVec4(0.32f, 0.22f, 0.48f, 0.9f), pal.text_primary);
                        ImGui::SameLine();
                    }
                    if (it.has_overrides) {
                        GolemUI::Badge("OVERRIDES", ImVec4(0.18f, 0.34f, 0.28f, 0.9f), pal.text_primary);
                        ImGui::SameLine();
                    }
                    ImGui::TextDisabled("mods/%s/", it.folder_name.c_str());

                    bool en = it.enabled;
                    if (GolemUI::ToggleSwitch("mod_en", it.display_name.c_str(), &en, !en,
                                              "Toggle this siloed mod folder. Changes take effect cleanly on Reload.")) {
                        it.enabled = en;
                        if (m.on_toggle) m.on_toggle(i, en);
                        flags |= GOLEM_ACT_SETTINGS_CHANGED;
                    }
                    if (!it.vanilla_behavior.empty() || !it.modded_behavior.empty()) {
                        ImGui::TextDisabled("  Original: %s  ->  Modded: %s",
                                            it.vanilla_behavior.empty() ? "Retail behavior" : it.vanilla_behavior.c_str(),
                                            it.modded_behavior.empty() ? "Mod override" : it.modded_behavior.c_str());
                    }
                    ImGui::PopID();
                }
            }
        }
        GolemUI::EndCard();
    };

    draw_mod_section("CardBlueprints", "Blueprints (A -> Z)", "Reusable Golem genre/control blueprints", true);
    draw_mod_section("CardCustomMods", "Custom Mods (A -> Z)", "Siloed gameplay & asset overrides", false);
    return flags;
}

unsigned GolemOverlay_DrawSystemPage(GolemOverlayState& st, const GolemPalette& pal) {
    if (st.system.custom_page_draw) {
        st.system.custom_page_draw();
        return GOLEM_ACT_NONE;
    }
    unsigned flags = GOLEM_ACT_NONE;
    auto& sys = st.system;
    const float s = ImGui::GetFontSize() / 16.0f;

    if (GolemUI::BeginCard("CardAppearance", "Overlay & Appearance", "Pause behavior, color theme, and menu scale", GolemIcon::Palette)) {
        if (GolemUI::ToggleSwitch("pause_on_f1", "Pause Game While Menu Is Open", &st.host.pause_while_open, !st.host.pause_while_open,
                                  "Automatically freezes gameplay and audio while configuring settings.")) {
            if (st.host.on_pause_while_open_changed) st.host.on_pause_while_open_changed(st.host.pause_while_open);
            flags |= GOLEM_ACT_SETTINGS_CHANGED;
        }

        const char* theme_names[(int)GolemThemePreset::Count] = {};
        for (int p = 0; p < (int)GolemThemePreset::Count; p++) {
            theme_names[p] = GolemOverlay_ThemePresetName((GolemThemePreset)p);
        }
        int preset_idx = (int)st.theme.preset;
        if (GolemUI::ComboRow("theme_preset", "Theme Preset", &preset_idx, theme_names, (int)GolemThemePreset::Count,
                              preset_idx != 0 || st.theme.use_custom_accent,
                              "Switch the F1 overlay accent color theme.")) {
            st.theme.preset = (GolemThemePreset)preset_idx;
            st.theme.use_custom_accent = false;
            flags |= GOLEM_ACT_THEME_CHANGED;
        }

        if (GolemUI::SliderFloat("menu_scale", "Menu Scale", &st.theme.ui_scale, 0.75f, 1.50f, 0.05f, "%.2fx",
                                 std::fabs(st.theme.ui_scale - 1.0f) > 0.02f,
                                 "Adjusts overall F1 overlay text and widget sizing.")) {
            flags |= GOLEM_ACT_THEME_CHANGED;
        }

        if (st.host.allow_presentation_toggle) {
            const char* pres_modes[] = {"In-Game Overlay", "Pop-Out Window"};
            int pidx = (int)st.host.presentation_mode;
            if (GolemUI::SegmentedControl("pres_mode", "F1 Window Style", &pidx, pres_modes, 2, pidx != 0,
                                          "Switch between drawing over the game frame or docking in a secondary OS window.")) {
                st.host.presentation_mode = (GolemPresentationMode)pidx;
                if (st.host.on_presentation_mode_changed) st.host.on_presentation_mode_changed(st.host.presentation_mode);
            }
        }

        ImGui::Spacing();
        if (ImGui::Button("Open Theme Studio (F3)")) {
            st.theme_inspector_open = !st.theme_inspector_open;
        }
        GolemUI::RegisterHelp("Opens a live Theme Studio panel to fine-tune accent colors, rounding, and backdrop.");
    }
    GolemUI::EndCard();

    if (GolemUI::BeginCard("CardMedia", "Read-Only Retail Media", sys.media_label.c_str(), GolemIcon::System)) {
        GolemUI::Badge(sys.media_valid ? "VERIFIED READ-ONLY" : "NOT LOADED",
                       sys.media_valid ? ImVec4(0.16f, 0.36f, 0.24f, 0.95f) : ImVec4(0.38f, 0.16f, 0.16f, 0.95f),
                       pal.text_primary);
        if (!sys.rom_or_disc_id.empty()) {
            ImGui::SameLine();
            GolemUI::Badge(sys.rom_or_disc_id.c_str(), pal.accent_soft, pal.text_primary);
        }
        ImGui::Spacing();

        static char s_path_buf[512] = {};
        static std::string s_last_synced;
        if (s_last_synced != sys.media_path) {
            std::snprintf(s_path_buf, sizeof(s_path_buf), "%s", sys.media_path.c_str());
            s_last_synced = sys.media_path;
        }

        float browse_w = 100.0f * s;
        ImGui::SetNextItemWidth(std::max(140.0f * s, ImGui::GetContentRegionAvail().x - browse_w - 8.0f * s));
        ImGui::InputText("##MediaPath", s_path_buf, sizeof(s_path_buf));
        GolemUI::RegisterHelp("External path to your retail ROM or disc image. Never copied into pc port/.");
        ImGui::SameLine();
        if (ImGui::Button("Browse...", ImVec2(browse_w, 0.0f))) {
            if (sys.on_browse_media) {
                sys.on_browse_media();
                std::snprintf(s_path_buf, sizeof(s_path_buf), "%s", sys.media_path.c_str());
                s_last_synced = sys.media_path;
                flags |= GOLEM_ACT_SETTINGS_CHANGED | GOLEM_ACT_ROM_APPLY;
            } else {
                const char* pat = (st.host.platform == GolemPlatform::N64) ? "*.z64;*.v64;*.n64"
                                : (st.host.platform == GolemPlatform::PS2) ? "*.iso;*.chd;*.bin"
                                                                           : "*.bin;*.cue;*.chd;*.iso";
                if (GolemDialog_OpenFile("Select Retail Media", "Supported Game Media", pat, s_path_buf, sizeof(s_path_buf))) {
                    sys.media_path = s_path_buf;
                    s_last_synced = sys.media_path;
                    if (sys.on_apply_media_path) sys.on_apply_media_path(sys.media_path.c_str());
                    flags |= GOLEM_ACT_SETTINGS_CHANGED | GOLEM_ACT_ROM_APPLY;
                }
            }
        }
        if (ImGui::IsItemFocused()) GolemOverlay_NotifyFocusedItemConsumesLeft();

        if (ImGui::Button("Apply Media Path")) {
            sys.media_path = s_path_buf;
            s_last_synced = sys.media_path;
            if (sys.on_apply_media_path) sys.on_apply_media_path(sys.media_path.c_str());
            flags |= GOLEM_ACT_SETTINGS_CHANGED | GOLEM_ACT_ROM_APPLY;
        }
        ImGui::SameLine();
        if (ImGui::Button("Reset Default Path")) {
            if (sys.on_reset_media_path) sys.on_reset_media_path();
            std::snprintf(s_path_buf, sizeof(s_path_buf), "%s", sys.media_path.c_str());
            s_last_synced = sys.media_path;
            flags |= GOLEM_ACT_SETTINGS_CHANGED | GOLEM_ACT_ROM_APPLY;
        }
        if (ImGui::IsItemFocused()) GolemOverlay_NotifyFocusedItemConsumesLeft();
    }
    GolemUI::EndCard();

    if (GolemUI::BeginCard("CardFolders", "User Data & Saves", "Portable configuration and memory card folders", GolemIcon::Folder)) {
        if (!sys.settings_path.empty()) {
            ImGui::TextDisabled("settings.json:");
            if (ImFont* mono_f = GolemUI::GetMonoFont()) ImGui::PushFont(mono_f, 0.0f);
            ImGui::TextWrapped("%s", sys.settings_path.c_str());
            if (GolemUI::GetMonoFont()) ImGui::PopFont();
        }
        ImGui::Spacing();
        if (ImGui::Button("Open userdata/ Folder")) {
            if (sys.on_open_userdata) sys.on_open_userdata();
            else if (!sys.userdata_dir.empty()) GolemDialog_OpenFolder(sys.userdata_dir.c_str());
        }
        ImGui::SameLine();
        if (ImGui::Button("Open memcard/ Folder")) {
            if (sys.on_open_memcard) sys.on_open_memcard();
            else if (!sys.memcard_dir.empty()) GolemDialog_OpenFolder(sys.memcard_dir.c_str());
        }
        if (ImGui::IsItemFocused()) GolemOverlay_NotifyFocusedItemConsumesLeft();
    }
    GolemUI::EndCard();

    if (GolemUI::BeginCard("CardAbout", "About This Port", st.host.port_version.c_str(), GolemIcon::System)) {
        ImGui::Text("%s  (%s)", st.host.game_title.c_str(), st.host.rom_id.c_str());
        for (const auto& line : sys.about_lines) {
            ImGui::BulletText("%s", line.c_str());
        }
        if (sys.about_lines.empty()) {
            ImGui::BulletText("Built with Golem Semantic Decompilation & Shared Overlay Kit");
            ImGui::BulletText("Renderer: %s  |  Dear ImGui + SDL2", st.host.renderer_name.c_str());
        }
    }
    GolemUI::EndCard();

    return flags;
}

unsigned GolemOverlay_DrawDebugPage(GolemOverlayState& st, const GolemPalette& pal) {
    unsigned flags = GOLEM_ACT_NONE;
    auto& dbg = st.debug;
    const float s = ImGui::GetFontSize() / 16.0f;

    if (GolemUI::BeginCard("CardPerf", "Live Frame Telemetry", "Real-time frame pacing and renderer counters", GolemIcon::Debug)) {
        ImGui::Text("Frame Rate: %.1f FPS  (%.2f ms)", dbg.fps, dbg.frame_time_ms);
        ImGui::TextDisabled("Display Lists / Draw Calls: %llu   |   Frames: %llu   |   Audio Buffers: %llu",
                            (unsigned long long)dbg.dl_or_draw_calls,
                            (unsigned long long)dbg.frame_count,
                            (unsigned long long)dbg.audio_buffers);
        ImGui::Spacing();
        ImGui::PlotLines("##FrameTimesPlot", dbg.frame_times, 120, dbg.frame_time_offset,
                         "Frame Time (ms)", 0.0f, 35.0f, ImVec2(-1.0f, 72.0f * s));

        for (const auto& line : dbg.extra_lines) {
            ImGui::BulletText("%s", line.c_str());
        }
    }
    GolemUI::EndCard();

    const bool bug_report_on = GolemOverlay_IsBugReportingEnabled();
    if (GolemUI::BeginCard("CardDiagActions", "Diagnostics & Styling",
                           bug_report_on ? "Bug reports, live theme editor, and custom port hooks"
                                         : "Live theme editor and custom port hooks",
                           GolemIcon::Bug)) {
        if (bug_report_on) {
            if (ImGui::Button("Report Bug... (F12)")) {
                if (dbg.on_open_bug_report) dbg.on_open_bug_report();
                flags |= GOLEM_ACT_BUG_REPORT | GOLEM_ACT_CLOSE_OVERLAY;
            }
            GolemUI::RegisterHelp("Returns to the game, captures the next frame, and opens the Bug Report dialog.");
            ImGui::SameLine();
        }
        if (ImGui::Button("Open Theme Studio")) {
            st.theme_inspector_open = !st.theme_inspector_open;
        }
        GolemUI::RegisterHelp("Opens a live Theme Studio panel to test accent colors, rounding, density, and scale.");

        if (dbg.custom_draw) {
            ImGui::Spacing();
            ImGui::Separator();
            dbg.custom_draw();
        }
    }
    GolemUI::EndCard();

    (void)pal;
    return flags;
}

unsigned GolemOverlay_DrawSearchResults(GolemOverlayState& st, const GolemPalette& pal) {
    unsigned flags = GOLEM_ACT_NONE;
    const float s = ImGui::GetFontSize() / 16.0f;
    const char* q = st.search_query;

    struct SearchEntry {
        const char* title;
        const char* keywords;
        GolemOverlayTab tab;
        const char* tab_name;
    };
    const bool bug_report_on = GolemOverlay_IsBugReportingEnabled();
    static const SearchEntry kEntriesAll[] = {
        {"Display Mode & Resolution", "windowed borderless fullscreen resolution 4k 1080p 720p vulkan d3d12", GolemOverlayTab::Display, "Display"},
        {"16:9 Widescreen & FOV", "widescreen aspect ratio fov field of view hud", GolemOverlayTab::Display, "Display"},
        {"Internal Scale & MSAA", "internal scale 2x 4x msaa anti aliasing smooth sharp sharpen vsync fps cap", GolemOverlayTab::Display, "Display"},
        {"Performance HUD & Pausing", "fps graph hud pause f1 popout window", GolemOverlayTab::Display, "Display"},
        {"Master Volume & Mute", "audio volume mute sound sample rate", GolemOverlayTab::Audio, "Audio"},
        {"Fast-Forward (F8)", "fast forward speed f8 turbo audio", GolemOverlayTab::Audio, "Audio"},
        {"Control Profile & Visualizer", "controls gamepad xbox mouse keyboard custom deadzone rumble", GolemOverlayTab::Controls, "Controls"},
        {"Keyboard & Controller Hotkeys", "hotkeys shortcut f1 f5 f8 f9 f11 f12 l3 r3 chord", GolemOverlayTab::Hotkeys, "Hotkeys"},
        {"Quick Save Slots (F5 / F9)", "save load state slot screenshot memcard", GolemOverlayTab::Saves, "Saves"},
        {"Mods & Blueprints (A -> Z)", "mods blueprint override reload z_ vanilla", GolemOverlayTab::Mods, "Mods"},
        {"Retail ROM / ISO Path & Folders", "rom iso path browse userdata memcard about", GolemOverlayTab::System, "System"},
        {"Telemetry & Bug Report (F12)", "debug fps frame time graph bug report f12 theme", GolemOverlayTab::Debug, "Debug"},
    };
    static const SearchEntry kEntriesPlayer[] = {
        {"Display Mode & Resolution", "windowed borderless fullscreen resolution 4k 1080p 720p vulkan d3d12", GolemOverlayTab::Display, "Display"},
        {"16:9 Widescreen & FOV", "widescreen aspect ratio fov field of view hud", GolemOverlayTab::Display, "Display"},
        {"Internal Scale & MSAA", "internal scale 2x 4x msaa anti aliasing smooth sharp sharpen vsync fps cap", GolemOverlayTab::Display, "Display"},
        {"Performance HUD & Pausing", "fps graph hud pause f1 popout window", GolemOverlayTab::Display, "Display"},
        {"Master Volume & Mute", "audio volume mute sound sample rate", GolemOverlayTab::Audio, "Audio"},
        {"Fast-Forward (F8)", "fast forward speed f8 turbo audio", GolemOverlayTab::Audio, "Audio"},
        {"Control Profile & Visualizer", "controls gamepad xbox mouse keyboard custom deadzone rumble", GolemOverlayTab::Controls, "Controls"},
        {"Keyboard & Controller Hotkeys", "hotkeys shortcut f1 f5 f8 f9 f11 l3 r3 chord", GolemOverlayTab::Hotkeys, "Hotkeys"},
        {"Quick Save Slots (F5 / F9)", "save load state slot screenshot memcard", GolemOverlayTab::Saves, "Saves"},
        {"Mods & Blueprints (A -> Z)", "mods blueprint override reload z_ vanilla", GolemOverlayTab::Mods, "Mods"},
        {"Retail ROM / ISO Path & Folders", "rom iso path browse userdata memcard about", GolemOverlayTab::System, "System"},
        {"Telemetry & Theme Studio", "debug fps frame time graph theme", GolemOverlayTab::Debug, "Debug"},
    };

    if (GolemUI::BeginCard("CardSearch", "Search Results", "Jump directly to matching settings or toggle common options", GolemIcon::Search)) {
        int matches = 0;
        const auto& entries = bug_report_on ? kEntriesAll : kEntriesPlayer;
        for (const auto& e : entries) {
            std::string hay = std::string(e.title) + " " + e.keywords + " " + e.tab_name;
            if (!icontains(hay, q)) continue;
            matches++;
            ImGui::PushID(matches);
            GolemUI::Badge(e.tab_name, pal.accent_soft, pal.accent_hover);
            ImGui::SameLine();
            ImGui::AlignTextToFramePadding();
            ImGui::TextUnformatted(e.title);
            ImGui::SameLine(std::max(ImGui::GetCursorPosX() + 12.0f * s, ImGui::GetWindowContentRegionMax().x - 115.0f * s));
            if (ImGui::SmallButton("Open Page ->")) {
                st.active_tab = e.tab;
                st.search_query[0] = '\0';
            }
            ImGui::PopID();
        }
        if (matches == 0) {
            ImGui::TextDisabled("No settings matched \"%s\".", q);
        }
    }
    GolemUI::EndCard();

    if (icontains("widescreen 16:9", q)) {
        if (GolemUI::ToggleSwitch("srch_ws", "Quick Toggle: 16:9 Widescreen", &st.display.widescreen, !st.display.widescreen)) {
            flags |= GOLEM_ACT_SETTINGS_CHANGED | GOLEM_ACT_VIDEO_CHANGED;
        }
    }
    if (icontains("vsync tearing", q)) {
        if (GolemUI::ToggleSwitch("srch_vsync", "Quick Toggle: VSync", &st.display.vsync, !st.display.vsync)) {
            flags |= GOLEM_ACT_SETTINGS_CHANGED | GOLEM_ACT_VIDEO_CHANGED;
        }
    }
    if (icontains("mute audio sound volume", q)) {
        if (GolemUI::ToggleSwitch("srch_mute", "Quick Toggle: Mute Audio", &st.audio.mute, st.audio.mute)) {
            flags |= GOLEM_ACT_SETTINGS_CHANGED;
        }
    }
    if (icontains("rumble vibration controller", q)) {
        if (GolemUI::ToggleSwitch("srch_rumble", "Quick Toggle: Controller Rumble", &st.controls.rumble_enabled, !st.controls.rumble_enabled)) {
            flags |= GOLEM_ACT_SETTINGS_CHANGED;
        }
    }

    return flags;
}
