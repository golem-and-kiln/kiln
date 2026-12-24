#include "golem_overlay/golem_overlay.h"

#include "imgui.h"
#include "imgui_internal.h"
#include "imgui_impl_sdl2.h"
#include "imgui_impl_sdlrenderer2.h"

#include <SDL.h>
#include <algorithm>
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <filesystem>
#include <string>
#include <vector>

#ifdef _WIN32
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>
#endif

namespace {

/* ---- Minimal Uncompressed PNG Writer (for --screenshot-dir) ----------------------------------- */
uint32_t crc32_update(uint32_t crc, const uint8_t* data, size_t len) {
    crc = ~crc;
    for (size_t i = 0; i < len; i++) {
        crc ^= data[i];
        for (int b = 0; b < 8; b++) {
            crc = (crc >> 1) ^ ((crc & 1u) ? 0xEDB88320u : 0u);
        }
    }
    return ~crc;
}

uint32_t adler32_calc(const uint8_t* data, size_t len) {
    uint32_t s1 = 1, s2 = 0;
    for (size_t i = 0; i < len; i++) {
        s1 = (s1 + data[i]) % 65521u;
        s2 = (s2 + s1) % 65521u;
    }
    return (s2 << 16) | s1;
}

void push_be32(std::vector<uint8_t>& out, uint32_t v) {
    out.push_back((uint8_t)((v >> 24) & 0xFF));
    out.push_back((uint8_t)((v >> 16) & 0xFF));
    out.push_back((uint8_t)((v >> 8) & 0xFF));
    out.push_back((uint8_t)(v & 0xFF));
}

void push_chunk(std::vector<uint8_t>& out, const char type[4], const uint8_t* data, uint32_t len) {
    push_be32(out, len);
    size_t start = out.size();
    out.insert(out.end(), type, type + 4);
    if (len > 0 && data) out.insert(out.end(), data, data + len);
    uint32_t crc = crc32_update(0, out.data() + start, 4 + len);
    push_be32(out, crc);
}

bool write_png_rgba(const char* path, const uint8_t* rgba, int w, int h) {
    if (!path || !rgba || w <= 0 || h <= 0) return false;
    std::vector<uint8_t> raw;
    raw.reserve((size_t)h * (1 + (size_t)w * 4));
    for (int y = 0; y < h; y++) {
        raw.push_back(0); /* filter=None */
        const uint8_t* row = rgba + (size_t)y * (size_t)w * 4;
        raw.insert(raw.end(), row, row + (size_t)w * 4);
    }

    std::vector<uint8_t> zlib;
    zlib.push_back(0x78);
    zlib.push_back(0x01);
    size_t pos = 0;
    while (pos < raw.size()) {
        size_t blk = std::min<size_t>(65535, raw.size() - pos);
        bool last = (pos + blk == raw.size());
        zlib.push_back(last ? 0x01 : 0x00);
        uint16_t len16 = (uint16_t)blk;
        uint16_t nlen16 = (uint16_t)(~len16);
        zlib.push_back((uint8_t)(len16 & 0xFF));
        zlib.push_back((uint8_t)((len16 >> 8) & 0xFF));
        zlib.push_back((uint8_t)(nlen16 & 0xFF));
        zlib.push_back((uint8_t)((nlen16 >> 8) & 0xFF));
        zlib.insert(zlib.end(), raw.data() + pos, raw.data() + pos + blk);
        pos += blk;
    }
    push_be32(zlib, adler32_calc(raw.data(), raw.size()));

    std::vector<uint8_t> png = {0x89, 'P', 'N', 'G', 0x0D, 0x0A, 0x1A, 0x0A};
    uint8_t ihdr[13] = {};
    ihdr[0] = (uint8_t)((w >> 24) & 0xFF); ihdr[1] = (uint8_t)((w >> 16) & 0xFF);
    ihdr[2] = (uint8_t)((w >> 8) & 0xFF);  ihdr[3] = (uint8_t)(w & 0xFF);
    ihdr[4] = (uint8_t)((h >> 24) & 0xFF); ihdr[5] = (uint8_t)((h >> 16) & 0xFF);
    ihdr[6] = (uint8_t)((h >> 8) & 0xFF);  ihdr[7] = (uint8_t)(h & 0xFF);
    ihdr[8] = 8; ihdr[9] = 6; /* RGBA8 */
    push_chunk(png, "IHDR", ihdr, 13);
    push_chunk(png, "IDAT", zlib.data(), (uint32_t)zlib.size());
    push_chunk(png, "IEND", nullptr, 0);

    FILE* f = std::fopen(path, "wb");
    if (!f) return false;
    bool ok = std::fwrite(png.data(), 1, png.size(), f) == png.size();
    std::fclose(f);
    return ok;
}

bool capture_renderer_png(SDL_Renderer* ren, const std::filesystem::path& out_path) {
    int w = 0, h = 0;
    if (SDL_GetRendererOutputSize(ren, &w, &h) != 0 || w <= 0 || h <= 0) return false;
    std::vector<uint8_t> pixels((size_t)w * (size_t)h * 4);
    if (SDL_RenderReadPixels(ren, nullptr, SDL_PIXELFORMAT_ABGR8888, pixels.data(), w * 4) != 0) return false;
    for (size_t i = 3; i < pixels.size(); i += 4) {
        pixels[i] = 255;
    }
    return write_png_rgba(out_path.string().c_str(), pixels.data(), w, h);
}

/* ---- Procedural Thumbnails ------------------------------------------------------------------- */
SDL_Texture* create_mock_thumbnail(SDL_Renderer* ren, int w, int h, int variant) {
    if (!ren) return nullptr;
    std::vector<uint32_t> px((size_t)w * (size_t)h);
    for (int y = 0; y < h; y++) {
        float ny = (float)y / (float)h;
        for (int x = 0; x < w; x++) {
            float nx = (float)x / (float)w;
            uint8_t r = 18, g = 24, b = 36;
            if (ny < 0.55f) {
                float k = ny / 0.55f;
                if (variant == 0) { r = (uint8_t)(18 + 30 * k); g = (uint8_t)(38 + 65 * k); b = (uint8_t)(72 + 90 * k); }
                else if (variant == 1) { r = (uint8_t)(40 + 70 * k); g = (uint8_t)(24 + 35 * k); b = (uint8_t)(60 + 80 * k); }
                else if (variant == 2) { r = (uint8_t)(16 + 24 * k); g = (uint8_t)(52 + 78 * k); b = (uint8_t)(48 + 62 * k); }
                else { r = (uint8_t)(64 + 80 * k); g = (uint8_t)(38 + 52 * k); b = (uint8_t)(22 + 28 * k); }
            } else {
                float gx = std::fmod(std::fabs((nx - 0.5f) / std::max(0.06f, ny - 0.52f)), 0.35f);
                float gy = std::fmod(1.0f / std::max(0.06f, ny - 0.52f), 0.8f);
                bool line = (gx < 0.04f) || (gy < 0.12f);
                if (line) {
                    r = (variant == 1) ? 235 : 70;
                    g = (variant == 3) ? 185 : 210;
                    b = 240;
                } else {
                    r = 14; g = 18; b = 26;
                }
            }
            float dx = nx - 0.5f;
            float dy = ny - 0.38f;
            if (dx * dx + dy * dy < 0.015f) {
                r = (uint8_t)std::min(255, (int)r + 95);
                g = (uint8_t)std::min(255, (int)g + 120);
                b = (uint8_t)std::min(255, (int)b + 130);
            }
            px[(size_t)y * (size_t)w + (size_t)x] = (0xFFu << 24) | ((uint32_t)b << 16) | ((uint32_t)g << 8) | (uint32_t)r;
        }
    }
    SDL_Texture* tex = SDL_CreateTexture(ren, SDL_PIXELFORMAT_ABGR8888, SDL_TEXTUREACCESS_STATIC, w, h);
    if (tex) SDL_UpdateTexture(tex, nullptr, px.data(), w * 4);
    return tex;
}

/* ---- Animated Mock 3D Viewport --------------------------------------------------------------- */
void draw_animated_scene(SDL_Renderer* ren, int w, int h, float t_sec, const GolemOverlayState& st) {
    SDL_SetRenderDrawColor(ren, 11, 14, 21, 255);
    SDL_RenderClear(ren);

    const float horizon_y = h * 0.48f;
    for (int y = 0; y < (int)horizon_y; y += 2) {
        float k = (float)y / horizon_y;
        uint8_t r = (uint8_t)(10 + 18 * k);
        uint8_t g = (uint8_t)(16 + 34 * k);
        uint8_t b = (uint8_t)(28 + 60 * k);
        SDL_SetRenderDrawColor(ren, r, g, b, 255);
        SDL_RenderDrawLine(ren, 0, y, w, y);
        SDL_RenderDrawLine(ren, 0, y + 1, w, y + 1);
    }

    /* Perspective floor grid */
    SDL_SetRenderDrawColor(ren, 34, 118, 150, 190);
    for (int i = -14; i <= 14; i++) {
        float x0 = w * 0.5f + i * 24.0f;
        float x1 = w * 0.5f + i * 220.0f;
        SDL_RenderDrawLineF(ren, x0, horizon_y, x1, (float)h);
    }
    float phase = std::fmod(t_sec * (st.hud.fast_forward_active ? 2.4f : 0.8f), 1.0f);
    for (int j = 0; j < 14; j++) {
        float z = (j + (1.0f - phase)) / 14.0f;
        float y = horizon_y + (h - horizon_y) * (z * z);
        SDL_RenderDrawLineF(ren, 0.0f, y, (float)w, y);
    }

    /* Rotating 3D wireframe cube */
    struct Vec3 { float x, y, z; };
    const Vec3 verts[8] = {
        {-1,-1,-1}, {1,-1,-1}, {1,1,-1}, {-1,1,-1},
        {-1,-1, 1}, {1,-1, 1}, {1,1, 1}, {-1,1, 1}
    };
    const int edges[12][2] = {
        {0,1},{1,2},{2,3},{3,0},{4,5},{5,6},{6,7},{7,4},{0,4},{1,5},{2,6},{3,7}
    };
    float ay = t_sec * (st.hud.fast_forward_active ? 2.6f : 0.9f);
    float ax = t_sec * 0.55f;
    float cy = std::cos(ay), sy = std::sin(ay);
    float cx = std::cos(ax), sx = std::sin(ax);
    float fov_scale = (60.0f / std::max(35.0f, st.display.fov)) * std::min(w, h) * 0.34f;

    SDL_FPoint proj[8];
    for (int i = 0; i < 8; i++) {
        float x1 = verts[i].x * cy - verts[i].z * sy;
        float z1 = verts[i].x * sy + verts[i].z * cy;
        float y2 = verts[i].y * cx - z1 * sx;
        float z2 = verts[i].y * sx + z1 * cx + 3.8f;
        proj[i].x = w * 0.5f + (x1 / z2) * fov_scale;
        proj[i].y = h * 0.42f + (y2 / z2) * fov_scale;
    }

    SDL_SetRenderDrawColor(ren, 85, 225, 250, 255);
    for (int e = 0; e < 12; e++) {
        SDL_RenderDrawLineF(ren, proj[edges[e][0]].x, proj[edges[e][0]].y,
                            proj[edges[e][1]].x, proj[edges[e][1]].y);
    }
}

/* ---- Mock Platform Presets ------------------------------------------------------------------- */
struct PreviewApp {
    SDL_Window* main_win = nullptr;
    SDL_Renderer* main_ren = nullptr;
    ImGuiContext* main_ctx = nullptr;
    GolemFonts main_fonts{};

    SDL_Window* pop_win = nullptr;
    SDL_Renderer* pop_ren = nullptr;
    ImGuiContext* pop_ctx = nullptr;
    GolemFonts pop_fonts{};
    bool pop_visible = false;

    SDL_GameController* gc = nullptr;
    std::vector<SDL_Texture*> main_thumbs;
    std::vector<SDL_Texture*> pop_thumbs;
    SDL_Texture* main_shot_thumb = nullptr;
    SDL_Texture* pop_shot_thumb = nullptr;

    GolemOverlayState st;
    int platform_preset_idx = 0;
    bool menu_open = true;
    bool bug_modal_open = false;
    bool pending_bug_modal = false;
    bool show_harness_bar = true;
    int capture_bind_row = -1;
    int capture_hotkey_row = -1;
    bool running = true;
    bool chord_prev = false;
};

void sync_thumb_ids(PreviewApp& app, bool use_pop_textures) {
    auto& vec = use_pop_textures ? app.pop_thumbs : app.main_thumbs;
    for (size_t i = 0; i < app.st.saves.slots.size(); i++) {
        if (app.st.saves.slots[i].exists && i < vec.size()) {
            app.st.saves.slots[i].thumb_tex_id = (uint64_t)(uintptr_t)vec[i];
            app.st.saves.slots[i].thumb_w = 240;
            app.st.saves.slots[i].thumb_h = 135;
        } else {
            app.st.saves.slots[i].thumb_tex_id = 0;
        }
    }
    SDL_Texture* shot = use_pop_textures ? app.pop_shot_thumb : app.main_shot_thumb;
    app.st.bug_report.shot_thumb_tex_id = (uint64_t)(uintptr_t)shot;
    app.st.bug_report.shot_thumb_w = 240;
    app.st.bug_report.shot_thumb_h = 135;
}

void apply_platform_preset(PreviewApp& app, int preset_idx) {
    app.platform_preset_idx = preset_idx;
    auto& st = app.st;

    st.controls.profile_names.clear();
    st.controls.custom_bindings.clear();
    st.controls.mapping_bullets.clear();
    st.controls.mkb_mapping_bullets.clear();
    st.controls.smart_filter_enabled = true;
    st.controls.classic_controls = false;
    st.controls.custom_controls = false;
    st.controls.has_twin_stick_tuning = true;
    st.controls.has_invert_look_x = true;
    st.mods.items.clear();
    st.saves.slots.clear();
    st.system.about_lines.clear();
    st.debug.extra_lines.clear();

    if (preset_idx == 0) {
        st.host.game_title = "007: The World Is Not Enough";
        st.host.rom_id = "NO7E";
        st.host.platform = GolemPlatform::N64;
        st.host.renderer_name = "RT64 Vulkan";
        st.host.port_version = "v1.0 Unified";
        st.display.show_graphics_api = true;
        st.display.has_widescreen_hud_option = false;
        st.display.fov = 60.0f; st.display.fov_min = 45.0f; st.display.fov_max = 90.0f; st.display.fov_default = 60.0f;
        st.display.enhanced_visuals_label = "Enhanced Visuals (32-bit Color / Hi-Res)";
        st.controls.profile_names = {"Classic", "Modern", "MKB", "Custom"};
        st.controls.active_mode_label = "Modern (Controller)";
        st.controls.controller_mapping_title = "Modern Controller Mapping";
        st.controls.has_swap_z_and_l = true;
        st.controls.has_swap_stick_and_dpad = true;
        st.controls.has_c_stick_threshold = true;
        st.controls.mapping_bullets = {
            "A -> A  |  X -> B  |  Start -> Start  |  RT -> R",
            "Right Stick -> C-Buttons  |  LT -> Z  |  Select -> L",
        };
        st.controls.mkb_mapping_bullets = {
            "Mouse: Camera Look  |  LMB: Fire  |  RMB: Aim  |  WASD: Move / Strafe",
            "Space: Jump  |  C: Crouch  |  F: Use  |  R: Reload  |  Scroll: Weapons",
        };
        const char* n64_actions[] = {
            "Stick Up", "Stick Down", "Stick Left", "Stick Right",
            "A Button", "B Button", "C-Up", "C-Down", "C-Left", "C-Right",
            "Z Trigger", "R Shoulder", "L Shoulder", "Start",
            "D-Pad Up", "D-Pad Down", "D-Pad Left", "D-Pad Right"
        };
        const char* n64_defs[] = {
            "Key: W", "Key: S", "Key: A", "Key: D",
            "Pad: A", "Pad: X", "Key: Up", "Key: Down", "Key: Left", "Key: Right",
            "Pad: LT", "Pad: RT", "Pad: Back", "Pad: Start",
            "Pad: D-Up", "Pad: D-Down", "Pad: D-Left", "Pad: D-Right"
        };
        for (int i = 0; i < 18; i++) {
            st.controls.custom_bindings.push_back({n64_actions[i], n64_defs[i], false});
        }
        st.mods.items = {
            {"00_n64_fps_blueprint", "N64 FPS Mouse & Aiming", "blueprint", "1.2", "Golem", 1, true,
             "GoldenEye-style auto-aim & crouch-strafe", "True mouse look + WASD strafe while aiming", true, false},
            {"10_split_use_reload", "Split Interact & Reload", "custom", "1.0", "sheeshfr", 2, true,
             "Shared B button for interact/reload", "Dedicated F (Use) and R (Reload)", true, false},
            {"Z_hd_scope_reticles", "Crisp Scope Reticles", "custom", "0.9", "Community", 3, true,
             "Low-res N64 scope overlay", "Vector-clean high-res scope crosshairs", false, true},
        };
        st.system.media_label = "External Read-Only Retail ROM (.v64 / .z64 / .n64)";
        st.system.media_path = "R:\\Golem and Kiln\\Kiln\\roms\\n64\\007 The World Is Not Enough.v64";
        st.system.media_valid = true;
        st.system.rom_or_disc_id = "NO7E";
        st.system.settings_path = "R:\\Golem and Kiln\\Kiln\\pc port\\007 The World Is Not Enough\\userdata\\settings.json";
        st.system.about_lines = {
            "Semantic C99 Decompilation + N64Recomp + RSPRecomp (MusyX)",
            "RT64 Vulkan/SPIR-V Renderer + Shared Golem F1 Overlay",
        };
        st.debug.extra_lines = {
            "RSP Audio: MusyX HLE  |  RDRAM: 8 MB Expansion Pak",
            "Active Overlays: 24 segments registered",
        };
    } else if (preset_idx == 1) {
        st.host.game_title = "Evergrace";
        st.host.rom_id = "SLUS-20046";
        st.host.platform = GolemPlatform::PS2;
        st.host.renderer_name = "Granite / paraLLEl-GS";
        st.host.port_version = "v1.4";
        st.display.show_graphics_api = false;
        st.display.has_widescreen_hud_option = true;
        st.display.fov = 80.0f; st.display.fov_min = 70.0f; st.display.fov_max = 120.0f; st.display.fov_default = 80.0f;
        st.display.enhanced_visuals_label = "Frame Interpolation (60/120+ FPS)";
        st.controls.profile_names = {"Classic", "Modern", "MKB", "Custom"};
        st.controls.active_mode_label = "Modern (Controller)";
        st.controls.controller_mapping_title = "Modern Controller Mapping";
        st.controls.has_swap_z_and_l = false;
        st.controls.has_swap_stick_and_dpad = false;
        st.controls.has_c_stick_threshold = false;
        st.controls.has_twin_stick_tuning = true;
        st.controls.mapping_bullets = {
            "Cross -> Confirm / Interact  |  Circle -> Back / Dodge",
            "Right Stick -> Smooth Orbit Camera  |  L1/R1 -> Lock-On / Guard",
        };
        st.controls.mkb_mapping_bullets = {
            "WASD: Move / Strafe  |  Mouse: Look  |  LShift: Run  |  Space: Dodge",
        };
        const char* ps2_actions[] = {"Move Forward", "Move Back", "Strafe Left", "Strafe Right", "Cross", "Circle", "Square", "Triangle", "L1", "R1", "L2", "R2", "Start", "Select"};
        const char* ps2_defs[] = {"Pad: L-Up", "Pad: L-Down", "Pad: L-Left", "Pad: L-Right", "Pad: A", "Pad: B", "Pad: X", "Pad: Y", "Pad: LB", "Pad: RB", "Pad: LT", "Pad: RT", "Pad: Start", "Pad: Back"};
        for (int i = 0; i < 14; i++) {
            st.controls.custom_bindings.push_back({ps2_actions[i], ps2_defs[i], false});
        }
        st.mods.items = {
            {"00_verdite_mouse_ux", "Verdite Menu Mouse UX", "blueprint", "1.1", "Golem", 1, true,
             "D-pad only menus", "Point-to-select + scroll wheel + drag sliders", true, false},
            {"10_twin_stick_orbit", "Smooth Twin-Stick Camera", "custom", "1.0", "Golem", 2, true,
             "L2/R2 stepped shoulder turn", "Full analog right-stick & mouse camera", true, false},
        };
        st.system.media_label = "External Read-Only PS2 Disc Image (.iso / .chd)";
        st.system.media_path = "R:\\Golem and Kiln\\Kiln\\roms\\ps2\\Evergrace (USA).iso";
        st.system.media_valid = true;
        st.system.rom_or_disc_id = "SLUS-20046";
        st.system.settings_path = "R:\\Golem and Kiln\\Kiln\\pc port\\Evergrace\\userdata\\settings.json";
        st.system.about_lines = {
            "Semantic C99 + PS2Recomp EE/VU1 Recompiler",
            "Granite Vulkan + paraLLEl-GS + ico-audio SPU2",
        };
        st.debug.extra_lines = {
            "GS Mode: Native PC Renderer (pcr)  |  VU1 HLE: Active",
            "Memory Card: 8 MB Folder Memcard (userdata/memcard/)",
        };
    } else {
        st.host.game_title = "PS1 Sample Port";
        st.host.rom_id = "SLUS-00551";
        st.host.platform = GolemPlatform::PS1;
        st.host.renderer_name = "PsyCross Vulkan/GL";
        st.host.port_version = "v0.9";
        st.display.show_graphics_api = false;
        st.display.has_widescreen_hud_option = false;
        st.display.fov = 60.0f; st.display.fov_min = 45.0f; st.display.fov_max = 90.0f; st.display.fov_default = 60.0f;
        st.display.enhanced_visuals_label = "PGXP Subpixel Precision";
        st.controls.profile_names = {"Classic", "Modern", "MKB", "Custom"};
        st.controls.active_mode_label = "Modern (Controller)";
        st.controls.controller_mapping_title = "Modern Controller Mapping";
        st.controls.has_swap_z_and_l = false;
        st.controls.has_swap_stick_and_dpad = false;
        st.controls.has_c_stick_threshold = false;
        st.controls.mapping_bullets = {"Cross -> Confirm  |  Circle -> Cancel  |  L1/R1 -> Strafe"};
        st.controls.mkb_mapping_bullets = {"WASD: Move  |  Mouse: Look"};
        st.mods.items = {
            {"Z_widescreen_hack", "16:9 Widescreen GTE Patch", "custom", "1.0", "Golem", 1, true,
             "4:3 GTE viewport", "Expanded 16:9 aspect projection", false, true},
        };
        st.system.media_label = "External Read-Only PS1 Disc (.bin / .cue / .chd)";
        st.system.media_path = "R:\\Golem and Kiln\\Kiln\\roms\\ps1\\Game.chd";
        st.system.media_valid = false;
        st.system.rom_or_disc_id = "SLUS-00551";
        st.system.settings_path = "R:\\Golem and Kiln\\Kiln\\pc port\\SamplePS1\\userdata\\settings.json";
        st.system.about_lines = {"PsyCross Native PS1 HAL + Shared Golem F1 Overlay"};
        st.debug.extra_lines = {"GTE PGXP: Enabled  |  SPU: 44.1 kHz"};
    }

    const char* slot_labels[6] = {
        "01 - Mission Start", "02 - Courtyard Checkpoint", "03 - Boss Room",
        "04 - Secret Armory", "", ""
    };
    const char* slot_times[6] = {
        "Today 10:24 AM", "Today 09:58 AM", "Yesterday 11:12 PM",
        "Yesterday 08:40 PM", "", ""
    };
    for (int i = 0; i < 6; i++) {
        GolemSaveSlot sl{};
        sl.slot_index = i;
        sl.exists = (i < 4);
        sl.label = slot_labels[i];
        sl.timestamp = slot_times[i];
        sl.size_bytes = sl.exists ? (1420000ULL + (uint64_t)i * 185000ULL) : 0ULL;
        st.saves.slots.push_back(std::move(sl));
    }

    st.hotkeys.entries = {
        {"overlay",    "Toggle F1 Settings",    "Opens/closes the F1 overlay",          "F1",  "F1",  false},
        {"quicksave",  "Quick Save",            "Saves active quick-save slot",         "F5",  "F5",  false},
        {"quickload",  "Quick Load",            "Restores active quick-save slot",      "F9",  "F9",  false},
        {"fastfwd",    "Fast-Forward",          "Toggles speed multiplier",             "F8",  "F8",  false},
        {"fullscreen", "Toggle Fullscreen",     "Switches Windowed / Borderless",       "F11", "F11", false},
        {"bugreport",  "Bug Report Modal",      "Captures screenshot + 20s audio ZIP",  "F12", "F12", false},
    };
    st.mods.pending_reload = false;
}

void setup_callbacks(PreviewApp& app) {
    auto& st = app.st;

    st.host.allow_presentation_toggle = true;
    st.host.on_presentation_mode_changed = [&app](GolemPresentationMode mode) {
        if (mode == GolemPresentationMode::PopOutWindow && app.pop_win) {
            SDL_ShowWindow(app.pop_win);
            SDL_RaiseWindow(app.pop_win);
            app.pop_visible = true;
        } else if (app.pop_win) {
            SDL_HideWindow(app.pop_win);
            app.pop_visible = false;
            if (app.main_win) SDL_RaiseWindow(app.main_win);
        }
    };

    st.audio.on_toggle_fast_forward = [&app](bool active) {
        app.st.hud.fast_forward_active = active;
        GolemOverlay_PushToast(app.st, active ? "Fast-Forward ON (3.0x)" : "Fast-Forward OFF", SDL_GetTicks(), active ? 2 : 0);
    };

    st.controls.on_classic_changed = [&app](bool classic) {
        app.st.controls.active_mode_label = app.st.controls.custom_controls
            ? "Custom"
            : (classic ? "Classic (Controller)" : "Modern (Controller)");
    };
    st.controls.on_custom_changed = [&app](bool custom) {
        app.st.controls.is_custom_profile = custom;
        app.st.controls.active_mode_label = custom
            ? "Custom"
            : (app.st.controls.classic_controls ? "Classic (Controller)" : "Modern (Controller)");
    };
    st.controls.on_profile_changed = [&app](int idx) {
        if (idx >= 0 && idx < (int)app.st.controls.profile_names.size()) {
            const std::string& name = app.st.controls.profile_names[idx];
            app.st.controls.is_mouse_keyboard_profile = (name.find("Mouse") != std::string::npos);
            app.st.controls.is_custom_profile = (name.find("Custom") != std::string::npos);
        }
    };
    st.controls.on_begin_bind = [&app](int row) {
        for (auto& b : app.st.controls.custom_bindings) b.is_capturing = false;
        if (row >= 0 && row < (int)app.st.controls.custom_bindings.size()) {
            app.st.controls.custom_bindings[row].is_capturing = true;
            app.capture_bind_row = row;
        }
    };
    st.controls.on_cancel_bind = [&app]() {
        for (auto& b : app.st.controls.custom_bindings) b.is_capturing = false;
        app.capture_bind_row = -1;
    };
    st.controls.on_clear_bind = [&app](int row) {
        if (row >= 0 && row < (int)app.st.controls.custom_bindings.size()) {
            app.st.controls.custom_bindings[row].assigned_text = "Unbound";
        }
    };
    st.controls.on_test_rumble = [&app]() {
        if (app.gc) {
            SDL_GameControllerRumble(app.gc, 0xA000, 0xE000, 350);
            GolemOverlay_PushToast(app.st, "Rumble pulsed for 350 ms", SDL_GetTicks(), 1);
        } else {
            GolemOverlay_PushToast(app.st, "No physical controller connected for rumble", SDL_GetTicks(), 2);
        }
    };

    st.hotkeys.on_begin_capture = [&app](int idx) {
        app.capture_hotkey_row = idx;
    };
    st.hotkeys.on_cancel_capture = [&app]() {
        for (auto& e : app.st.hotkeys.entries) e.capturing = false;
        app.capture_hotkey_row = -1;
    };

    st.saves.on_save = [&app](int slot) {
        if (slot >= 0 && slot < (int)app.st.saves.slots.size()) {
            auto& s = app.st.saves.slots[slot];
            s.exists = true;
            if (s.label.empty()) s.label = "Live Preview Snapshot";
            s.timestamp = "Just now";
            s.size_bytes = 1584000ULL;
            sync_thumb_ids(app, app.pop_visible);
        }
    };
    st.saves.on_delete = [&app](int slot) {
        if (slot >= 0 && slot < (int)app.st.saves.slots.size()) {
            app.st.saves.slots[slot].exists = false;
            app.st.saves.slots[slot].thumb_tex_id = 0;
            app.st.saves.slots[slot].size_bytes = 0;
            GolemOverlay_PushToast(app.st, "Deleted quick-save slot", SDL_GetTicks(), 2);
        }
    };

    st.mods.on_toggle = [&app](int, bool) {
        app.st.mods.pending_reload = true;
    };
    st.mods.on_enable_all = [&app]() { app.st.mods.pending_reload = true; };
    st.mods.on_disable_all = [&app]() { app.st.mods.pending_reload = true; };
    st.mods.on_save_and_reload = [&app]() {
        app.st.mods.pending_reload = false;
        GolemOverlay_PushToast(app.st, "Simulated Clean Reload complete (mods latched)", SDL_GetTicks(), 1);
    };
    st.mods.on_discard_pending = [&app]() {
        app.st.mods.pending_reload = false;
        for (auto& m : app.st.mods.items) m.enabled = true;
        GolemOverlay_PushToast(app.st, "Discarded pending mod changes", SDL_GetTicks(), 0);
    };

    st.debug.on_open_bug_report = [&app]() {
        app.st.bug_report.include_audio = false;
        app.pending_bug_modal = true;
    };
    st.bug_report.on_save = [&app](const char*, bool, bool, bool) -> bool {
        app.bug_modal_open = false;
        app.st.bug_report.active = false;
        GolemOverlay_PushToast(app.st, "Saved mock bug report golem_br-preview-04821.zip", SDL_GetTicks(), 1);
        return true;
    };
    st.bug_report.on_cancel = [&app]() {
        app.bug_modal_open = false;
        app.st.bug_report.active = false;
    };
}

void update_live_gamepad(PreviewApp& app) {
    auto& pad = app.st.controls.live_pad;
    pad = GolemPadLiveState{};
    if (!app.gc) {
        app.st.controls.active_controller_name = "None detected (Plug in Xbox/PS pad)";
        return;
    }
    const char* name = SDL_GameControllerName(app.gc);
    app.st.controls.active_controller_name = name ? name : "SDL GameController";
    auto axis_f = [&](SDL_GameControllerAxis ax) {
        return std::clamp((float)SDL_GameControllerGetAxis(app.gc, ax) / 32767.0f, -1.0f, 1.0f);
    };
    pad.lx = axis_f(SDL_CONTROLLER_AXIS_LEFTX);
    pad.ly = -axis_f(SDL_CONTROLLER_AXIS_LEFTY);
    pad.rx = axis_f(SDL_CONTROLLER_AXIS_RIGHTX);
    pad.ry = -axis_f(SDL_CONTROLLER_AXIS_RIGHTY);
    pad.lt = std::max(0.0f, axis_f(SDL_CONTROLLER_AXIS_TRIGGERLEFT));
    pad.rt = std::max(0.0f, axis_f(SDL_CONTROLLER_AXIS_TRIGGERRIGHT));

    const SDL_GameControllerButton btns[14] = {
        SDL_CONTROLLER_BUTTON_A, SDL_CONTROLLER_BUTTON_B, SDL_CONTROLLER_BUTTON_X, SDL_CONTROLLER_BUTTON_Y,
        SDL_CONTROLLER_BUTTON_LEFTSHOULDER, SDL_CONTROLLER_BUTTON_RIGHTSHOULDER,
        SDL_CONTROLLER_BUTTON_BACK, SDL_CONTROLLER_BUTTON_START,
        SDL_CONTROLLER_BUTTON_LEFTSTICK, SDL_CONTROLLER_BUTTON_RIGHTSTICK,
        SDL_CONTROLLER_BUTTON_DPAD_UP, SDL_CONTROLLER_BUTTON_DPAD_DOWN,
        SDL_CONTROLLER_BUTTON_DPAD_LEFT, SDL_CONTROLLER_BUTTON_DPAD_RIGHT
    };
    for (int i = 0; i < 14; i++) {
        if (SDL_GameControllerGetButton(app.gc, btns[i])) pad.buttons_mask |= (1u << i);
    }
    app.st.controls.live_buttons_raw = pad.buttons_mask;
    app.st.controls.live_stick_x = (int)std::lround(pad.lx * 80.0f);
    app.st.controls.live_stick_y = (int)std::lround(pad.ly * 80.0f);

    bool chord = false;
    int cidx = app.st.hotkeys.gamepad_chord_idx;
    if (cidx == 1) chord = ((pad.buttons_mask & ((1u << 8) | (1u << 9))) == ((1u << 8) | (1u << 9)));
    else if (cidx == 2) chord = ((pad.buttons_mask & ((1u << 6) | (1u << 7))) == ((1u << 6) | (1u << 7)));
    else if (cidx == 3) chord = ((pad.buttons_mask & ((1u << 4) | (1u << 5) | (1u << 7))) == ((1u << 4) | (1u << 5) | (1u << 7)));

    if (chord && !app.chord_prev) {
        app.menu_open = !app.menu_open;
    }
    app.chord_prev = chord;
}

void draw_harness_bar(PreviewApp& app) {
    if (!app.show_harness_bar) return;
    ImGui::SetNextWindowPos(ImVec2(14.0f, 12.0f), ImGuiCond_FirstUseEver);
    ImGui::SetNextWindowBgAlpha(0.88f);
    ImGuiWindowFlags flags = ImGuiWindowFlags_NoTitleBar | ImGuiWindowFlags_AlwaysAutoResize | ImGuiWindowFlags_NoSavedSettings;
    if (ImGui::Begin("##PreviewHarnessBar", nullptr, flags)) {
        ImGui::TextDisabled("GOLEM F1 SANDBOX");
        ImGui::SameLine();
        const char* pnames[] = {"N64: 007 TWINE", "PS2: Evergrace", "PS1: Sample"};
        ImGui::SetNextItemWidth(160.0f);
        if (ImGui::Combo("##PlatPreset", &app.platform_preset_idx, pnames, 3)) {
            apply_platform_preset(app, app.platform_preset_idx);
            sync_thumb_ids(app, app.pop_visible);
            GolemOverlay_PushToast(app.st, "Switched platform preset", SDL_GetTicks(), 0);
        }
        ImGui::SameLine();
        if (ImGui::Button(app.menu_open ? "Hide F1" : "Show F1")) app.menu_open = !app.menu_open;
        ImGui::SameLine();
        bool pop = (app.st.host.presentation_mode == GolemPresentationMode::PopOutWindow);
        if (ImGui::Button(pop ? "Mode: Pop-Out" : "Mode: Overlay")) {
            auto next = pop ? GolemPresentationMode::InGameOverlay : GolemPresentationMode::PopOutWindow;
            app.st.host.presentation_mode = next;
            if (app.st.host.on_presentation_mode_changed) app.st.host.on_presentation_mode_changed(next);
        }
        ImGui::SameLine();
        if (ImGui::Button("Theme Studio (F3)")) app.st.theme_inspector_open = !app.st.theme_inspector_open;
        ImGui::SameLine();
        if (ImGui::Button("Bug Modal (F12)")) {
            if (app.st.debug.on_open_bug_report) app.st.debug.on_open_bug_report();
        }
        ImGui::SameLine();
        if (ImGui::Button("Toast")) GolemOverlay_PushToast(app.st, "Saved Slot 0 (1.58 MB)", SDL_GetTicks(), 1);
        ImGui::SameLine();
        if (ImGui::Button("Sim Shaders")) {
            app.st.hud.shader_compiling = !app.st.hud.shader_compiling;
            app.st.hud.shader_done = 0;
            app.st.hud.shader_total = 120;
        }
        ImGui::SameLine();
        if (ImGui::Button("F2 Hide Bar")) app.show_harness_bar = false;
    }
    ImGui::End();
}

void open_preview_bug_modal(PreviewApp& app) {
    app.pending_bug_modal = false;
    app.bug_modal_open = true;
    app.st.bug_report.active = true;
    app.st.bug_report.report_id = "04821";
    app.st.bug_report.focus_note = true;
    app.st.bug_report.has_shot = true;
    app.st.bug_report.has_audio = true;
    app.st.bug_report.has_savestate = true;
    app.st.bug_report.include_shot = true;
    app.st.bug_report.include_audio = false;
    app.st.bug_report.include_savestate = false;
    app.st.bug_report.shot_bytes = 186400;
    app.st.bug_report.audio_bytes = 412000;
    app.st.bug_report.savestate_bytes = 1650000;
    app.st.bug_report.base_bytes = 18400;
    app.st.bug_report.reports_dir = "userdata/reports/";
    sync_thumb_ids(app, app.pop_visible);
}

void render_one_frame(PreviewApp& app, float t_sec, uint32_t now_ms, const std::filesystem::path* capture_path = nullptr) {
    if (app.pending_bug_modal && !app.menu_open) {
        open_preview_bug_modal(app);
    }
    int mw = 1280, mh = 720;
    SDL_GetRendererOutputSize(app.main_ren, &mw, &mh);

    ImGui::SetCurrentContext(app.main_ctx);
    GolemOverlay_SyncScaleForSize(app.st.theme, (float)mw, (float)mh, false);
    ImGui_ImplSDLRenderer2_NewFrame();
    ImGui_ImplSDL2_NewFrame();
    GolemOverlay_PollGamepadNav(now_ms);
    ImGui::NewFrame();

    bool want_text = ImGui::GetIO().WantTextInput;
    if (want_text && !SDL_IsTextInputActive()) SDL_StartTextInput();
    else if (!want_text && SDL_IsTextInputActive()) SDL_StopTextInput();

    if (!app.pop_visible) {
        sync_thumb_ids(app, false);
        if (app.bug_modal_open) {
            unsigned acts = GolemOverlay_RenderBugReportModal(app.st, false);
            if (acts & GOLEM_ACT_CLOSE_OVERLAY) {
                app.bug_modal_open = false;
                app.st.bug_report.active = false;
            }
        } else if (app.menu_open) {
            unsigned acts = GolemOverlay_RenderMain(app.st, false, now_ms);
            if (acts & GOLEM_ACT_THEME_CHANGED) {
                GolemOverlay_ApplyTheme(app.st.theme);
                if (app.pop_ctx) {
                    ImGui::SetCurrentContext(app.pop_ctx);
                    GolemOverlay_ApplyTheme(app.st.theme);
                    ImGui::SetCurrentContext(app.main_ctx);
                }
            }
            if (acts & GOLEM_ACT_CLOSE_OVERLAY) app.menu_open = false;
        }
        if (app.st.theme_inspector_open) {
            if (GolemOverlay_RenderThemeInspector(app.st, &app.st.theme_inspector_open)) {
                GolemOverlay_ApplyTheme(app.st.theme);
                if (app.pop_ctx) {
                    ImGui::SetCurrentContext(app.pop_ctx);
                    GolemOverlay_ApplyTheme(app.st.theme);
                    ImGui::SetCurrentContext(app.main_ctx);
                }
            }
        }
    }

    draw_harness_bar(app);
    GolemOverlay_RenderHudOverlays(app.st, now_ms, !app.pop_visible && (app.menu_open || app.bug_modal_open));

    ImGui::Render();
    draw_animated_scene(app.main_ren, mw, mh, t_sec, app.st);
    ImGui_ImplSDLRenderer2_RenderDrawData(ImGui::GetDrawData(), app.main_ren);
    if (capture_path) {
        bool ok = capture_renderer_png(app.main_ren, *capture_path);
        std::fprintf(stdout, "[Screenshot] %s -> %s\n", capture_path->string().c_str(), ok ? "OK" : "FAIL");
    }
    SDL_RenderPresent(app.main_ren);

    if (app.pop_visible && app.pop_ctx && app.pop_ren) {
        int pw = 960, ph = 650;
        SDL_GetWindowSize(app.pop_win, &pw, &ph);
        ImGui::SetCurrentContext(app.pop_ctx);
        GolemOverlay_SyncScaleForSize(app.st.theme, (float)pw, (float)ph, true);
        ImGui_ImplSDLRenderer2_NewFrame();
        ImGui_ImplSDL2_NewFrame();
        GolemOverlay_PollGamepadNav(now_ms);
        ImGui::NewFrame();
        sync_thumb_ids(app, true);

        if (app.bug_modal_open) {
            unsigned acts = GolemOverlay_RenderBugReportModal(app.st, true);
            if (acts & GOLEM_ACT_CLOSE_OVERLAY) {
                app.bug_modal_open = false;
                app.st.bug_report.active = false;
            }
        } else if (app.menu_open) {
            unsigned acts = GolemOverlay_RenderMain(app.st, true, now_ms);
            if (acts & GOLEM_ACT_THEME_CHANGED) {
                GolemOverlay_ApplyTheme(app.st.theme);
                ImGui::SetCurrentContext(app.main_ctx);
                GolemOverlay_ApplyTheme(app.st.theme);
                ImGui::SetCurrentContext(app.pop_ctx);
            }
            if (acts & GOLEM_ACT_CLOSE_OVERLAY) {
                app.menu_open = false;
                SDL_HideWindow(app.pop_win);
                app.pop_visible = false;
                app.st.host.presentation_mode = GolemPresentationMode::InGameOverlay;
            }
        }
        ImGui::Render();
        SDL_SetRenderDrawColor(app.pop_ren, 15, 18, 24, 255);
        SDL_RenderClear(app.pop_ren);
        ImGui_ImplSDLRenderer2_RenderDrawData(ImGui::GetDrawData(), app.pop_ren);
        SDL_RenderPresent(app.pop_ren);
        ImGui::SetCurrentContext(app.main_ctx);
    }
}

void run_screenshot_suite(PreviewApp& app, const std::filesystem::path& out_dir) {
    std::error_code ec;
    std::filesystem::create_directories(out_dir, ec);
    app.show_harness_bar = false;
    app.st.host.presentation_mode = GolemPresentationMode::InGameOverlay;
    app.pop_visible = false;
    app.st.hud.hud_mode = GolemHudMode::CompactGraph;
    app.st.display.hud_mode = GolemHudMode::CompactGraph;
    app.st.hud.fast_forward_active = true;
    app.st.hud.fast_forward_speed = 3.0f;
    app.st.hud.shader_compiling = true;
    app.st.hud.shader_done = 78;
    app.st.hud.shader_total = 120;
    GolemOverlay_PushToast(app.st, "Quick Saved Slot 0 (1.58 MB)", SDL_GetTicks(), 1);

    auto snap = [&](const char* name) {
        std::filesystem::path p = out_dir / name;
        for (int f = 0; f < 3; f++) {
            render_one_frame(app, 2.4f + f * 0.016f, SDL_GetTicks(), (f == 2) ? &p : nullptr);
        }
    };

    app.menu_open = true; app.bug_modal_open = false; app.st.theme_inspector_open = false;
    app.st.active_tab = GolemOverlayTab::QuickMenu;
    snap("00_quick_menu.png");

    app.st.active_tab = GolemOverlayTab::Display;
    snap("01_display_overlay.png");

    app.st.active_tab = GolemOverlayTab::Controls;
    app.st.controls.live_pad.lx = 0.62f; app.st.controls.live_pad.ly = 0.48f;
    app.st.controls.live_pad.rx = -0.35f; app.st.controls.live_pad.ry = 0.72f;
    app.st.controls.live_pad.lt = 0.85f; app.st.controls.live_pad.rt = 0.30f;
    app.st.controls.live_pad.buttons_mask = (1u << 0) | (1u << 4) | (1u << 10);
    snap("02_controls_visualizer.png");

    app.st.active_tab = GolemOverlayTab::Saves;
    snap("03_saves_grid.png");

    app.st.active_tab = GolemOverlayTab::Mods;
    app.st.mods.pending_reload = true;
    snap("04_mods_reload.png");

    app.st.active_tab = GolemOverlayTab::System;
    snap("08_system_appearance.png");

    app.menu_open = false;
    open_preview_bug_modal(app);
    snap("05_bug_report.png");

    app.bug_modal_open = false;
    app.menu_open = true;
    app.st.active_tab = GolemOverlayTab::Display;
    app.st.theme_inspector_open = true;
    snap("06_theme_studio.png");

    app.st.theme_inspector_open = false;
    app.menu_open = false;
    app.bug_modal_open = false;
    GolemOverlay_PushToast(app.st, "Fast-Forward 3.0x ON (F8)", SDL_GetTicks(), 2);
    snap("07_gameplay_hud.png");
}

bool run_wrap_test(PreviewApp& app) {
    app.show_harness_bar = false;
    app.st.host.presentation_mode = GolemPresentationMode::InGameOverlay;
    app.pop_visible = false;
    app.menu_open = true;
    app.bug_modal_open = false;
    app.st.theme_inspector_open = false;

    uint32_t fake_ms = 1000u;
    auto pump_key = [&](ImGuiKey key, int settle_frames = 4) {
        for (int f = 0; f < settle_frames; f++) {
            ImGui::GetIO().AddKeyEvent(key, f == 0);
            fake_ms += 16u;
            render_one_frame(app, 1.0f + fake_ms * 0.001f, fake_ms);
        }
    };
    auto settle = [&](int frames = 4) {
        for (int f = 0; f < frames; f++) {
            fake_ms += 16u;
            render_one_frame(app, 1.0f + fake_ms * 0.001f, fake_ms);
        }
    };

    /* 1. Quick Menu content pane: Up from top item (Continue) should wrap to bottom (Quit) */
    app.st.active_tab = GolemOverlayTab::QuickMenu;
    settle(6);
    std::printf("[WRAP] QM init: win=%s nav_id=0x%08X focus_id=0x%08X scroll=%.1f/%.1f\n",
                GImGui->NavWindow ? GImGui->NavWindow->Name : "(null)",
                (unsigned)GImGui->NavId, (unsigned)(GImGui->NavWindow ? GImGui->NavWindow->ID : 0),
                GImGui->NavWindow ? GImGui->NavWindow->Scroll.y : -1.0f,
                GImGui->NavWindow ? GImGui->NavWindow->ScrollMax.y : -1.0f);
    ImGuiID qm_top_id = GImGui->NavId;
    pump_key(ImGuiKey_UpArrow, 5);
    ImGuiID qm_after_up = GImGui->NavId;
    std::printf("[WRAP] QM after Up: win=%s nav_id=0x%08X scroll=%.1f\n",
                GImGui->NavWindow ? GImGui->NavWindow->Name : "(null)",
                (unsigned)qm_after_up,
                GImGui->NavWindow ? GImGui->NavWindow->Scroll.y : -1.0f);
    pump_key(ImGuiKey_DownArrow, 5);
    ImGuiID qm_after_down = GImGui->NavId;
    std::printf("[WRAP] QM after Down: win=%s nav_id=0x%08X scroll=%.1f\n",
                GImGui->NavWindow ? GImGui->NavWindow->Name : "(null)",
                (unsigned)qm_after_down,
                GImGui->NavWindow ? GImGui->NavWindow->Scroll.y : -1.0f);
    bool qm_ok = (qm_top_id != 0) && (qm_after_up != qm_top_id) && (qm_after_down == qm_top_id);

    /* 2. Sidebar: Left from Quick Menu -> Sidebar, Up from Quick Menu -> Debug, Down -> Quick Menu */
    pump_key(ImGuiKey_LeftArrow, 4);
    GolemOverlayTab sb_start = app.st.active_tab;
    pump_key(ImGuiKey_UpArrow, 5);
    GolemOverlayTab sb_after_up = app.st.active_tab;
    pump_key(ImGuiKey_DownArrow, 5);
    GolemOverlayTab sb_after_down = app.st.active_tab;
    std::printf("[WRAP] Sidebar: start=%d  after_up=%d (expect %d)  after_down=%d (expect %d)\n",
                (int)sb_start, (int)sb_after_up, (int)GolemOverlayTab::Debug,
                (int)sb_after_down, (int)GolemOverlayTab::QuickMenu);
    bool sb_ok = (sb_start == GolemOverlayTab::QuickMenu) &&
                 (sb_after_up == GolemOverlayTab::Debug) &&
                 (sb_after_down == GolemOverlayTab::QuickMenu);

    /* 3. Scrollable Display page: move down 1 tab in Sidebar to Display, enter content pane, wrap Up & Down */
    pump_key(ImGuiKey_DownArrow, 4); /* Sidebar: QuickMenu -> Display */
    settle(4);
    pump_key(ImGuiKey_RightArrow, 5); /* Enter Display content pane */
    settle(4);
    ImGuiID disp_top_id = GImGui->NavId;
    float disp_scroll_top = GImGui->NavWindow ? GImGui->NavWindow->Scroll.y : -1.0f;
    float disp_scroll_max = GImGui->NavWindow ? GImGui->NavWindow->ScrollMax.y : -1.0f;
    std::string disp_win = GImGui->NavWindow ? GImGui->NavWindow->Name : "(null)";
    pump_key(ImGuiKey_UpArrow, 8);
    ImGuiID disp_after_up = GImGui->NavId;
    float disp_scroll_after_up = GImGui->NavWindow ? GImGui->NavWindow->Scroll.y : -1.0f;
    std::string disp_win_up = GImGui->NavWindow ? GImGui->NavWindow->Name : "(null)";
    pump_key(ImGuiKey_DownArrow, 8);
    ImGuiID disp_after_down = GImGui->NavId;
    float disp_scroll_after_down = GImGui->NavWindow ? GImGui->NavWindow->Scroll.y : -1.0f;
    std::printf("[WRAP] Display(tab=%d %s): top=0x%08X(y=%.1f/max=%.1f)  after_up=0x%08X(%s,y=%.1f)  after_down=0x%08X(y=%.1f)\n",
                (int)app.st.active_tab, disp_win.c_str(),
                (unsigned)disp_top_id, disp_scroll_top, disp_scroll_max,
                (unsigned)disp_after_up, disp_win_up.c_str(), disp_scroll_after_up,
                (unsigned)disp_after_down, disp_scroll_after_down);
    bool disp_ok = (app.st.active_tab == GolemOverlayTab::Display) &&
                   (disp_top_id != 0) && (disp_after_up != disp_top_id) &&
                   (disp_after_down == disp_top_id);

    /* 4. Tall scrollable Controls page (ScrollMax.y > 0) wrap Up -> bottom card & Down -> top card */
    SDL_SetWindowSize(app.main_win, 1280, 720);
    settle(4);
    pump_key(ImGuiKey_LeftArrow, 4);   /* Display -> Sidebar */
    pump_key(ImGuiKey_DownArrow, 4);   /* Sidebar: Display -> Audio */
    pump_key(ImGuiKey_DownArrow, 4);   /* Sidebar: Audio -> Controls */
    pump_key(ImGuiKey_RightArrow, 5);  /* Enter Controls content pane */
    settle(5);
    auto get_content_win = []() -> ImGuiWindow* {
        ImGuiWindow* w = GImGui->NavWindow;
        while (w && w->ParentWindow && std::strstr(w->Name, "##GolemContent") != nullptr &&
               std::strstr(w->ParentWindow->Name, "##GolemContent") != nullptr) {
            w = w->ParentWindow;
        }
        return w;
    };
    ImGuiID ctrl_top_id = GImGui->NavId;
    ImGuiWindow* cw0 = get_content_win();
    float ctrl_y0 = cw0 ? cw0->Scroll.y : -1.0f;
    float ctrl_max = cw0 ? cw0->ScrollMax.y : -1.0f;
    pump_key(ImGuiKey_UpArrow, 10);
    ImGuiID ctrl_up_id = GImGui->NavId;
    ImGuiWindow* cw1 = get_content_win();
    float ctrl_y_up = cw1 ? cw1->Scroll.y : -1.0f;
    pump_key(ImGuiKey_DownArrow, 10);
    ImGuiID ctrl_down_id = GImGui->NavId;
    ImGuiWindow* cw2 = get_content_win();
    float ctrl_y_down = cw2 ? cw2->Scroll.y : -1.0f;
    std::printf("[WRAP] Controls(tab=%d, max=%.1f): top=0x%08X(y=%.1f,%s)  after_up=0x%08X(y=%.1f,%s)  after_down=0x%08X(y=%.1f,%s)\n",
                (int)app.st.active_tab, ctrl_max,
                (unsigned)ctrl_top_id, ctrl_y0, GImGui->NavWindow ? GImGui->NavWindow->Name : "(null)",
                (unsigned)ctrl_up_id, ctrl_y_up, cw1 && GImGui->NavWindow ? GImGui->NavWindow->Name : "(null)",
                (unsigned)ctrl_down_id, ctrl_y_down, cw2 && GImGui->NavWindow ? GImGui->NavWindow->Name : "(null)");
    /* Note: Down from bottom item wraps back to top scroll edge (y=0) and top card */
    bool ctrl_ok = (app.st.active_tab == GolemOverlayTab::Controls) &&
                   (ctrl_top_id != 0) && (ctrl_up_id != ctrl_top_id) &&
                   (ctrl_y_up > 0.0f || ctrl_max == 0.0f) &&
                   (ctrl_y_down <= 1.0f);

    /* 5. Gamepad D-Pad Up on Quick Menu (use B / GamepadFaceRight to return cleanly to QuickMenu) */
    bool gp_ok = false;
    {
        pump_key(ImGuiKey_Escape, 4); /* Controls content -> Sidebar */
        pump_key(ImGuiKey_Escape, 4); /* Sidebar -> QuickMenu content */
        settle(4);
        ImGuiID gp_top_id = GImGui->NavId;
        for (int f = 0; f < 5; f++) {
            fake_ms += 16u;
            int w = 0, h = 0;
            SDL_GetWindowSize(app.main_win, &w, &h);
            ImGui::SetCurrentContext(app.main_ctx);
            GolemOverlay_SyncScaleForSize(app.st.theme, (float)w, (float)h, false);
            ImGui_ImplSDLRenderer2_NewFrame();
            ImGui_ImplSDL2_NewFrame();
            ImGui::GetIO().BackendFlags |= ImGuiBackendFlags_HasGamepad;
            ImGui::GetIO().AddKeyEvent(ImGuiKey_GamepadDpadUp, f == 0);
            ImGui::NewFrame();
            GolemOverlay_RenderMain(app.st, false, fake_ms);
            ImGui::Render();
        }
        ImGuiID gp_after_up = GImGui->NavId;
        std::printf("[WRAP] QuickMenu DPadUp(tab=%d): top=0x%08X  after_up=0x%08X (expect 0x%08X)\n",
                    (int)app.st.active_tab, (unsigned)gp_top_id, (unsigned)gp_after_up, (unsigned)qm_after_up);
        gp_ok = (app.st.active_tab == GolemOverlayTab::QuickMenu) &&
                (gp_after_up == qm_after_up) && (gp_after_up != gp_top_id);
    }

    /* 5b. Pane-focus transition check: never strand nav focus on parent shell ##GolemF1Overlay */
    bool pane_ok = true;
    {
        auto is_shell_focused = []() -> bool {
            return GImGui && GImGui->NavWindow && std::strcmp(GImGui->NavWindow->Name, "##GolemF1Overlay") == 0;
        };
        pump_key(ImGuiKey_LeftArrow, 4); /* QuickMenu -> Sidebar */
        if (is_shell_focused()) pane_ok = false;
        pump_key(ImGuiKey_DownArrow, 4); /* Sidebar -> Display */
        if (is_shell_focused()) pane_ok = false;
        pump_key(ImGuiKey_RightArrow, 4); /* Sidebar -> Display content */
        if (is_shell_focused()) pane_ok = false;
        pump_key(ImGuiKey_Escape, 4); /* Display content -> Sidebar */
        if (is_shell_focused()) pane_ok = false;
        pump_key(ImGuiKey_RightArrow, 4); /* Sidebar -> Display content */
        if (is_shell_focused()) pane_ok = false;
        pump_key(ImGuiKey_LeftArrow, 4); /* Display content -> Sidebar */
        if (is_shell_focused()) pane_ok = false;
        std::printf("[WRAP] PaneFocus: final_win=%s shell_stranded=%d\n",
                    (GImGui && GImGui->NavWindow) ? GImGui->NavWindow->Name : "(null)",
                    pane_ok ? 0 : 1);
    }

    /* 6. Verify Win32 icon stamped on main window */
    bool icon_ok = true;
#ifdef _WIN32
    HINSTANCE hinst = GetModuleHandleW(nullptr);
    HICON test_ico = static_cast<HICON>(LoadImageW(hinst, MAKEINTRESOURCEW(101), IMAGE_ICON, 32, 32, LR_DEFAULTCOLOR));
    icon_ok = (test_ico != nullptr);
    std::printf("[ICON] PE Resource 101 loaded: %s\n", icon_ok ? "OK" : "MISSING");
#endif

    std::printf("[WRAP] RESULT: qm=%d sb=%d disp=%d ctrl=%d gp=%d pane=%d icon=%d\n",
                qm_ok ? 1 : 0, sb_ok ? 1 : 0, disp_ok ? 1 : 0, ctrl_ok ? 1 : 0, gp_ok ? 1 : 0, pane_ok ? 1 : 0, icon_ok ? 1 : 0);
    return qm_ok && sb_ok && disp_ok && ctrl_ok && gp_ok && pane_ok && icon_ok;
}

} // namespace

int main(int argc, char** argv) {
#ifdef _WIN32
    _putenv_s("GOLEM_BUG_REPORT_ENABLED", "1");
    if (HMODULE u32 = GetModuleHandleA("user32.dll")) {
        using Fn = BOOL(WINAPI*)(HANDLE);
        if (auto* fn = reinterpret_cast<Fn>(GetProcAddress(u32, "SetProcessDpiAwarenessContext"))) {
            fn(reinterpret_cast<HANDLE>(static_cast<intptr_t>(-4)));
        }
    }
#endif

    std::string screenshot_dir;
    bool test_wrap = false;
    int init_w = 1920;
    int init_h = 1080;
    for (int i = 1; i < argc; i++) {
        if (std::strcmp(argv[i], "--screenshot-dir") == 0 && i + 1 < argc) {
            screenshot_dir = argv[++i];
        } else if (std::strcmp(argv[i], "--test-wrap") == 0) {
            test_wrap = true;
        } else if (std::strcmp(argv[i], "--width") == 0 && i + 1 < argc) {
            init_w = std::max(640, std::atoi(argv[++i]));
        } else if (std::strcmp(argv[i], "--height") == 0 && i + 1 < argc) {
            init_h = std::max(420, std::atoi(argv[++i]));
        }
    }

    if (SDL_Init(SDL_INIT_VIDEO | SDL_INIT_GAMECONTROLLER | SDL_INIT_TIMER) != 0) {
        std::fprintf(stderr, "SDL_Init failed: %s\n", SDL_GetError());
        return 1;
    }

    PreviewApp app{};
    app.main_win = SDL_CreateWindow("Golem F1 Overlay — Live Preview Sandbox",
                                    SDL_WINDOWPOS_CENTERED, SDL_WINDOWPOS_CENTERED,
                                    init_w, init_h, SDL_WINDOW_RESIZABLE | SDL_WINDOW_SHOWN);
    app.main_ren = SDL_CreateRenderer(app.main_win, -1, SDL_RENDERER_ACCELERATED | SDL_RENDERER_PRESENTVSYNC);
    if (!app.main_ren) app.main_ren = SDL_CreateRenderer(app.main_win, -1, SDL_RENDERER_SOFTWARE);

    int pop_w = 1280, pop_h = 720;
    GolemOverlay_GetRecommendedWindowSize(app.main_win, false, &pop_w, &pop_h);
    app.pop_win = SDL_CreateWindow("Golem F1 Overlay — Pop-Out Settings",
                                   SDL_WINDOWPOS_CENTERED, SDL_WINDOWPOS_CENTERED,
                                   pop_w, pop_h, SDL_WINDOW_RESIZABLE | SDL_WINDOW_HIDDEN);
    app.pop_ren = SDL_CreateRenderer(app.pop_win, -1, SDL_RENDERER_ACCELERATED | SDL_RENDERER_PRESENTVSYNC);
    if (!app.pop_ren) app.pop_ren = SDL_CreateRenderer(app.pop_win, -1, SDL_RENDERER_SOFTWARE);

    IMGUI_CHECKVERSION();
    app.main_ctx = ImGui::CreateContext();
    ImGui::SetCurrentContext(app.main_ctx);
    ImGui::GetIO().ConfigFlags |= ImGuiConfigFlags_NavEnableKeyboard | ImGuiConfigFlags_NavEnableGamepad;
    ImGui::GetIO().IniFilename = nullptr;
    GolemOverlay_InitContext(&app.main_fonts, app.st.theme, app.main_win);
    ImGui_ImplSDL2_InitForSDLRenderer(app.main_win, app.main_ren);
    ImGui_ImplSDL2_SetGamepadMode(ImGui_ImplSDL2_GamepadMode_Manual, nullptr, 0);
    ImGui_ImplSDLRenderer2_Init(app.main_ren);

    app.pop_ctx = ImGui::CreateContext();
    ImGui::SetCurrentContext(app.pop_ctx);
    ImGui::GetIO().ConfigFlags |= ImGuiConfigFlags_NavEnableKeyboard | ImGuiConfigFlags_NavEnableGamepad;
    ImGui::GetIO().IniFilename = nullptr;
    GolemOverlay_InitContext(&app.pop_fonts, app.st.theme, app.pop_win);
    ImGui_ImplSDL2_InitForSDLRenderer(app.pop_win, app.pop_ren);
    ImGui_ImplSDL2_SetGamepadMode(ImGui_ImplSDL2_GamepadMode_Manual, nullptr, 0);
    ImGui_ImplSDLRenderer2_Init(app.pop_ren);

    ImGui::SetCurrentContext(app.main_ctx);
    SDL_StopTextInput();

    for (int i = 0; i < 4; i++) {
        app.main_thumbs.push_back(create_mock_thumbnail(app.main_ren, 240, 135, i));
        app.pop_thumbs.push_back(create_mock_thumbnail(app.pop_ren, 240, 135, i));
    }
    app.main_shot_thumb = create_mock_thumbnail(app.main_ren, 240, 135, 0);
    app.pop_shot_thumb  = create_mock_thumbnail(app.pop_ren, 240, 135, 0);

    for (int i = 0; i < SDL_NumJoysticks(); i++) {
        if (SDL_IsGameController(i)) {
            app.gc = SDL_GameControllerOpen(i);
            if (app.gc) break;
        }
    }

    apply_platform_preset(app, 0);
    setup_callbacks(app);

    for (int i = 0; i < 120; i++) {
        app.st.debug.frame_times[i] = 16.5f + std::sin(i * 0.25f) * 1.4f;
        app.st.hud.frame_times[i] = app.st.debug.frame_times[i];
    }

    int exit_code = 0;
    if (test_wrap) {
        exit_code = run_wrap_test(app) ? 0 : 1;
    } else if (!screenshot_dir.empty()) {
        run_screenshot_suite(app, screenshot_dir);
    } else {
        uint64_t freq = SDL_GetPerformanceFrequency();
        uint64_t t0 = SDL_GetPerformanceCounter();
        uint64_t prev = t0;
        while (app.running) {
            uint64_t now_c = SDL_GetPerformanceCounter();
            float dt_ms = (float)(((double)(now_c - prev) * 1000.0) / (double)freq);
            prev = now_c;
            float t_sec = (float)((double)(now_c - t0) / (double)freq);

            app.st.debug.frame_time_ms = dt_ms;
            app.st.debug.fps = (dt_ms > 0.01f) ? (1000.0f / dt_ms) : 60.0f;
            app.st.debug.frame_times[app.st.debug.frame_time_offset] = dt_ms;
            app.st.debug.frame_time_offset = (app.st.debug.frame_time_offset + 1) % 120;
            app.st.hud.fps = app.st.debug.fps;
            app.st.hud.frame_time_ms = dt_ms;
            app.st.hud.frame_times[app.st.hud.frame_time_offset] = dt_ms;
            app.st.hud.frame_time_offset = app.st.debug.frame_time_offset;
            app.st.debug.frame_count++;
            app.st.debug.dl_or_draw_calls += 42;
            app.st.audio.queued_calls += 2;
            if (app.st.hud.shader_compiling) {
                app.st.hud.shader_done++;
                if (app.st.hud.shader_done >= app.st.hud.shader_total) {
                    app.st.hud.shader_compiling = false;
                    GolemOverlay_PushToast(app.st, "Vulkan shader pipelines ready", SDL_GetTicks(), 1);
                }
            }

            SDL_Event ev{};
            while (SDL_PollEvent(&ev)) {
                if (ev.type == SDL_QUIT) {
                    app.running = false;
                    break;
                }
                if (ev.type == SDL_WINDOWEVENT && ev.window.event == SDL_WINDOWEVENT_CLOSE) {
                    if (app.pop_win && ev.window.windowID == SDL_GetWindowID(app.pop_win)) {
                        SDL_HideWindow(app.pop_win);
                        app.pop_visible = false;
                        app.menu_open = false;
                        app.st.host.presentation_mode = GolemPresentationMode::InGameOverlay;
                        continue;
                    }
                    app.running = false;
                    break;
                }
                if (ev.type == SDL_CONTROLLERDEVICEADDED && !app.gc && SDL_IsGameController(ev.cdevice.which)) {
                    app.gc = SDL_GameControllerOpen(ev.cdevice.which);
                } else if (ev.type == SDL_CONTROLLERDEVICEREMOVED && app.gc) {
                    SDL_Joystick* j = SDL_GameControllerGetJoystick(app.gc);
                    if (j && SDL_JoystickInstanceID(j) == ev.cdevice.which) {
                        SDL_GameControllerClose(app.gc);
                        app.gc = nullptr;
                    }
                }

                if (ev.type == SDL_KEYDOWN && !ev.key.repeat) {
                    if (app.capture_bind_row >= 0) {
                        if (ev.key.keysym.scancode != SDL_SCANCODE_ESCAPE) {
                            app.st.controls.custom_bindings[app.capture_bind_row].assigned_text =
                                std::string("Key: ") + SDL_GetScancodeName(ev.key.keysym.scancode);
                        }
                        app.st.controls.on_cancel_bind();
                        continue;
                    }
                    if (app.capture_hotkey_row >= 0) {
                        if (ev.key.keysym.scancode != SDL_SCANCODE_ESCAPE) {
                            app.st.hotkeys.entries[app.capture_hotkey_row].binding_text =
                                SDL_GetScancodeName(ev.key.keysym.scancode);
                        }
                        app.st.hotkeys.on_cancel_capture();
                        continue;
                    }

                    if (ev.key.keysym.scancode == SDL_SCANCODE_F1) {
                        app.menu_open = !app.menu_open;
                        if (app.st.host.presentation_mode == GolemPresentationMode::PopOutWindow && app.pop_win) {
                            if (app.menu_open) { SDL_ShowWindow(app.pop_win); SDL_RaiseWindow(app.pop_win); app.pop_visible = true; }
                            else { SDL_HideWindow(app.pop_win); app.pop_visible = false; }
                        }
                    } else if (ev.key.keysym.scancode == SDL_SCANCODE_F2) {
                        app.show_harness_bar = !app.show_harness_bar;
                    } else if (ev.key.keysym.scancode == SDL_SCANCODE_F3) {
                        app.st.theme_inspector_open = !app.st.theme_inspector_open;
                    } else if (ev.key.keysym.scancode == SDL_SCANCODE_F8) {
                        app.st.audio.fast_forward_active = !app.st.audio.fast_forward_active;
                        if (app.st.audio.on_toggle_fast_forward) app.st.audio.on_toggle_fast_forward(app.st.audio.fast_forward_active);
                    } else if (ev.key.keysym.scancode == SDL_SCANCODE_F5) {
                        if (app.st.saves.on_save) app.st.saves.on_save(app.st.saves.active_slot);
                        GolemOverlay_PushToast(app.st, "Quick Saved active slot (F5)", SDL_GetTicks(), 1);
                    } else if (ev.key.keysym.scancode == SDL_SCANCODE_F9) {
                        GolemOverlay_PushToast(app.st, "Quick Loaded active slot (F9)", SDL_GetTicks(), 0);
                    } else if (ev.key.keysym.scancode == SDL_SCANCODE_F12) {
                        if (app.st.debug.on_open_bug_report) app.st.debug.on_open_bug_report();
                    }
                } else if (ev.type == SDL_CONTROLLERBUTTONDOWN && app.capture_bind_row >= 0) {
                    app.st.controls.custom_bindings[app.capture_bind_row].assigned_text =
                        std::string("Pad: ") + SDL_GameControllerGetStringForButton((SDL_GameControllerButton)ev.cbutton.button);
                    app.st.controls.on_cancel_bind();
                    continue;
                }

                bool to_pop = app.pop_visible && app.pop_win &&
                              ((ev.type == SDL_WINDOWEVENT && ev.window.windowID == SDL_GetWindowID(app.pop_win)) ||
                               (ev.type == SDL_KEYDOWN && ev.key.windowID == SDL_GetWindowID(app.pop_win)) ||
                               (ev.type == SDL_KEYUP && ev.key.windowID == SDL_GetWindowID(app.pop_win)) ||
                               (ev.type == SDL_TEXTINPUT && ev.text.windowID == SDL_GetWindowID(app.pop_win)) ||
                               (ev.type == SDL_MOUSEBUTTONDOWN && ev.button.windowID == SDL_GetWindowID(app.pop_win)) ||
                               (ev.type == SDL_MOUSEBUTTONUP && ev.button.windowID == SDL_GetWindowID(app.pop_win)) ||
                               (ev.type == SDL_MOUSEMOTION && ev.motion.windowID == SDL_GetWindowID(app.pop_win)) ||
                               (ev.type == SDL_MOUSEWHEEL && ev.wheel.windowID == SDL_GetWindowID(app.pop_win)));
                if (to_pop) {
                    ImGui::SetCurrentContext(app.pop_ctx);
                    ImGui_ImplSDL2_ProcessEvent(&ev);
                    ImGui::SetCurrentContext(app.main_ctx);
                } else {
                    ImGui::SetCurrentContext(app.main_ctx);
                    ImGui_ImplSDL2_ProcessEvent(&ev);
                }
            }

            update_live_gamepad(app);
            render_one_frame(app, t_sec, SDL_GetTicks());
        }
    }

    if (app.gc) SDL_GameControllerClose(app.gc);
    for (SDL_Texture* t : app.main_thumbs) if (t) SDL_DestroyTexture(t);
    for (SDL_Texture* t : app.pop_thumbs) if (t) SDL_DestroyTexture(t);
    if (app.main_shot_thumb) SDL_DestroyTexture(app.main_shot_thumb);
    if (app.pop_shot_thumb) SDL_DestroyTexture(app.pop_shot_thumb);

    ImGui::SetCurrentContext(app.pop_ctx);
    ImGui_ImplSDLRenderer2_Shutdown();
    ImGui_ImplSDL2_Shutdown();
    ImGui::DestroyContext(app.pop_ctx);

    ImGui::SetCurrentContext(app.main_ctx);
    ImGui_ImplSDLRenderer2_Shutdown();
    ImGui_ImplSDL2_Shutdown();
    ImGui::DestroyContext(app.main_ctx);

    if (app.pop_ren) SDL_DestroyRenderer(app.pop_ren);
    if (app.pop_win) SDL_DestroyWindow(app.pop_win);
    if (app.main_ren) SDL_DestroyRenderer(app.main_ren);
    if (app.main_win) SDL_DestroyWindow(app.main_win);
    SDL_Quit();
    return exit_code;
}
