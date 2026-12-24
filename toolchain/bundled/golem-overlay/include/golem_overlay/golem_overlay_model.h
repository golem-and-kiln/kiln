#pragma once

#include <cstdint>
#include <functional>
#include <string>
#include <vector>

enum class GolemPlatform {
    N64 = 0,
    PS1 = 1,
    PS2 = 2,
};

enum class GolemOverlayTab {
    QuickMenu = 0,
    Display = 1,
    Audio = 2,
    Controls = 3,
    Hotkeys = 4,
    Saves = 5,
    Mods = 6,
    System = 7,
    Debug = 8,
    Count = 9,
};

enum class GolemHudMode {
    Off = 0,
    FpsOnly = 1,
    CompactGraph = 2,
};

enum class GolemPresentationMode {
    InGameOverlay = 0,
    PopOutWindow = 1,
};

enum class GolemThemePreset {
    Obsidian = 0,
    Cobalt = 1,
    Emerald = 2,
    Crimson = 3,
    Amber = 4,
    Count = 5,
};

struct GolemThemeConfig {
    GolemThemePreset preset = GolemThemePreset::Obsidian;
    bool use_custom_accent = false;
    float custom_accent[3] = {0.22f, 0.78f, 0.90f};
    float ui_scale = 1.0f;       /* 0.50 .. 1.75 (user multiplier on top of resolution scale) */
    float rounding = 7.0f;       /* 0 .. 12 */
    float density = 1.0f;        /* 0.8 .. 1.25 */
    float panel_alpha = 0.96f;   /* 0.70 .. 1.0 */
    float backdrop_dim = 0.62f;  /* 0.0 .. 0.85 */
    float dpi_scale = 1.0f;      /* auto-computed resolution scale (720p..4K -> ~1.5x..4.5x) */
};

struct GolemPadLiveState {
    /* Generic controller mask (bit 0..15):
       0:A/Cross 1:B/Circle 2:X/Square 3:Y/Triangle
       4:LB/L1 5:RB/R1 6:Back/Select 7:Start
       8:L3 9:R3 10:Up 11:Down 12:Left 13:Right
       14:Z/L2 15:C-Mode */
    uint32_t buttons_mask = 0;
    float lx = 0.0f; /* -1..+1, +Right */
    float ly = 0.0f; /* -1..+1, +Up */
    float rx = 0.0f;
    float ry = 0.0f;
    float lt = 0.0f; /* 0..1 */
    float rt = 0.0f; /* 0..1 */
    bool has_right_stick = true;
};

struct GolemOverlayHostInfo {
    std::string game_title = "Golem PC Port";
    std::string rom_id = "PORT";
    GolemPlatform platform = GolemPlatform::N64;
    std::string renderer_name = "Vulkan";
    std::string port_version = "1.0";
    bool pause_while_open = true;
    bool game_is_paused = false;
    bool show_fast_forward_btn = true;
    bool show_bug_report_btn = true;
    GolemPresentationMode presentation_mode = GolemPresentationMode::InGameOverlay;
    bool allow_presentation_toggle = false;
    std::function<void(bool pause)> on_pause_while_open_changed;
    std::function<void(GolemPresentationMode mode)> on_presentation_mode_changed;
};

struct GolemDisplayState {
    std::string graphics_api = "vulkan"; /* "auto", "vulkan", "d3d12" */
    bool show_graphics_api = true;
    int display_mode = 1; /* 0=Windowed, 1=Borderless, 2=Fullscreen */
    bool native_res = true;
    int width = 0;
    int height = 0;
    int internal_scale = 4; /* 1..4 */
    int msaa = 1;           /* 1, 2, 4, 8 */
    bool widescreen = true;
    bool has_widescreen_hud_option = false;
    bool widescreen_hud_centered = false;
    float fov = 60.0f;
    float fov_min = 45.0f;
    float fov_max = 90.0f;
    float fov_default = 60.0f;
    bool has_fov = true;
    bool show_hfov_calc = true;
    bool has_first_person = false;
    bool first_person = false;
    bool enhanced_visuals = true;
    const char* enhanced_visuals_label = "Enhanced Visuals (32-bit Color / Hi-Res)";
    bool vsync = true;
    int fps_cap = 60; /* 0 = Native / Uncapped */
    int texture_filter = 0; /* 0=Smooth, 1=Sharp */
    float sharpen = 0.0f;
    GolemHudMode hud_mode = GolemHudMode::Off;
    std::function<void()> on_reset_defaults;
    std::function<void()> custom_page_draw;
};

struct GolemAudioState {
    int master_volume = 100; /* 0..100 */
    bool mute = false;
    uint32_t sample_rate = 48000;
    uint64_t queued_calls = 0;
    float fast_forward_speed = 3.0f;
    bool fast_forward_audio = true;
    bool fast_forward_active = false;
    std::function<void(bool active)> on_toggle_fast_forward;
    std::function<void()> on_reset_defaults;
    std::function<void()> custom_page_draw;
};

struct GolemControlBindingRow {
    std::string action_name;
    std::string assigned_text;
    bool is_capturing = false;
};

struct GolemGameActionBindingRow {
    std::string id;
    std::string action_name;
    std::string note;
    std::string kbm_text;
    std::string controller_text;
    bool kbm_rebindable = true;
    bool controller_rebindable = true;
    bool is_capturing_kbm = false;
    bool is_capturing_controller = false;
};

struct GolemControlsState {
    std::vector<std::string> profile_names;
    int active_profile_idx = 0;
    std::string active_controller_name = "None detected";
    bool swap_z_and_l = false;
    bool has_swap_z_and_l = true;
    bool swap_stick_and_dpad = false;
    bool has_swap_stick_and_dpad = true;
    float stick_deadzone = 0.15f;
    float c_stick_threshold = 0.45f;
    bool has_c_stick_threshold = true;
    float trigger_threshold = 0.25f;
    bool rumble_enabled = true;
    float mouse_sensitivity = 1.0f;
    float ads_sensitivity_ratio = 0.80f;
    bool invert_look_y = false;
    bool is_mouse_keyboard_profile = false;
    bool is_custom_profile = false;
    bool smart_filter_enabled = true;
    bool classic_controls = false;
    bool custom_controls = false;
    std::string active_mode_label;
    std::string controller_mapping_title = "Active Controller Mapping";
    std::vector<std::string> mapping_bullets;
    std::vector<std::string> mkb_mapping_bullets;
    bool has_twin_stick_tuning = false;
    float twin_stick_sensitivity = 1.0f;
    bool has_invert_look_x = true;
    bool invert_look_x = false;
    std::vector<GolemGameActionBindingRow> action_bindings;
    std::vector<GolemControlBindingRow> custom_bindings;
    GolemPadLiveState live_pad;
    uint64_t live_buttons_raw = 0;
    int live_stick_x = 0;
    int live_stick_y = 0;

    std::function<void(int new_idx)> on_profile_changed;
    std::function<void(bool classic)> on_classic_changed;
    std::function<void(bool custom)> on_custom_changed;
    std::function<void(int row_idx, bool is_controller)> on_begin_action_bind;
    std::function<void()> on_cancel_action_bind;
    std::function<void(int row_idx, bool is_controller)> on_clear_action_bind;
    std::function<void()> on_reset_action_bindings;
    std::function<void(int row_idx)> on_begin_bind;
    std::function<void()> on_cancel_bind;
    std::function<void(int row_idx)> on_clear_bind;
    std::function<void()> on_reset_bindings;
    std::function<void()> on_test_rumble;
    std::function<void()> on_reset_defaults;
    std::function<void()> custom_page_draw;
};

struct GolemHotkeyEntry {
    std::string id;
    std::string label;
    std::string description;
    std::string binding_text;
    std::string default_text;
    bool capturing = false;
};

struct GolemHotkeysState {
    std::vector<GolemHotkeyEntry> entries;
    int gamepad_chord_idx = 2; /* 0=Off, 1=L3+R3, 2=Select+Start, 3=LB+RB+Start */
    std::function<void(int idx)> on_begin_capture;
    std::function<void(int idx)> on_clear_capture;
    std::function<void()> on_cancel_capture;
    std::function<void()> on_reset_defaults;
    std::function<void()> custom_page_draw;
};

struct GolemSaveSlot {
    int slot_index = 0;
    bool exists = false;
    std::string label;
    std::string timestamp;
    uint64_t size_bytes = 0;
    uint64_t thumb_tex_id = 0;
    int thumb_w = 0;
    int thumb_h = 0;
};

struct GolemSavesState {
    int active_slot = 0;
    std::vector<GolemSaveSlot> slots;
    std::function<void(int slot)> on_save;
    std::function<void(int slot)> on_load;
    std::function<void(int slot)> on_delete;
    std::function<void()> on_open_folder;
    std::function<void()> custom_page_draw;
};

struct GolemModItem {
    std::string folder_name;
    std::string display_name;
    std::string source; /* "blueprint" or "custom" */
    std::string version;
    std::string author;
    int load_order = 1;
    bool enabled = true;
    std::string vanilla_behavior;
    std::string modded_behavior;
    bool has_dll = false;
    bool has_overrides = false;
};

struct GolemModsState {
    std::vector<GolemModItem> items;
    bool pending_reload = false;
    std::function<void(int index, bool enabled)> on_toggle;
    std::function<void()> on_enable_all;
    std::function<void()> on_disable_all;
    std::function<void()> on_save_and_reload;
    std::function<void()> on_discard_pending;
    std::function<void()> on_open_mods_folder;
    std::function<void()> custom_page_draw;
};

struct GolemSystemState {
    std::string media_label = "Retail N64 ROM (.v64 / .z64 / .n64)";
    std::string media_path;
    bool media_valid = false;
    std::string rom_or_disc_id;
    std::string settings_path;
    std::string userdata_dir;
    std::string memcard_dir;
    std::vector<std::string> about_lines;
    std::function<void()> on_browse_media;
    std::function<void(const char* path)> on_apply_media_path;
    std::function<void()> on_reset_media_path;
    std::function<void()> on_open_userdata;
    std::function<void()> on_open_memcard;
    std::function<void()> custom_page_draw;
};

struct GolemDebugState {
    float fps = 60.0f;
    float frame_time_ms = 16.67f;
    float frame_times[120] = {};
    int frame_time_offset = 0;
    uint64_t dl_or_draw_calls = 0;
    uint64_t frame_count = 0;
    uint64_t audio_buffers = 0;
    std::vector<std::string> extra_lines;
    std::function<void()> custom_draw;
    std::function<void()> on_open_bug_report;
};

struct GolemBugReportState {
    bool active = false;
    std::string report_id;
    char note[2048] = {};
    bool focus_note = false;
    bool has_shot = false;
    bool has_audio = false;
    bool has_state_json = false;
    bool has_savestate = false;
    bool include_shot = true;
    bool include_audio = false;
    bool include_state_json = true;
    bool include_savestate = false;
    uint64_t shot_bytes = 0;
    uint64_t audio_bytes = 0;
    uint64_t state_json_bytes = 0;
    uint64_t savestate_bytes = 0;
    uint64_t base_bytes = 0;
    std::string reports_dir;
    uint64_t shot_thumb_tex_id = 0;
    int shot_thumb_w = 0;
    int shot_thumb_h = 0;
    std::function<bool(const char* note, bool inc_shot, bool inc_audio, bool inc_savestate)> on_save;
    std::function<bool(const char* note, bool inc_shot, bool inc_audio, bool inc_state_json, bool inc_savestate)> on_save_ex;
    std::function<void()> on_cancel;
};

struct GolemToast {
    std::string text;
    uint32_t created_ms = 0;
    uint32_t duration_ms = 2400;
    int kind = 0; /* 0=info, 1=success, 2=warn */
};

struct GolemHudState {
    std::vector<GolemToast> toasts;
    bool fast_forward_active = false;
    float fast_forward_speed = 3.0f;
    bool shader_compiling = false;
    int shader_done = 0;
    int shader_total = 0;
    GolemHudMode hud_mode = GolemHudMode::Off;
    float fps = 60.0f;
    float frame_time_ms = 16.67f;
    float frame_times[120] = {};
    int frame_time_offset = 0;
};

enum GolemOverlayActionFlags : unsigned {
    GOLEM_ACT_NONE            = 0u,
    GOLEM_ACT_SETTINGS_CHANGED = 1u << 0,
    GOLEM_ACT_VIDEO_CHANGED    = 1u << 1,
    GOLEM_ACT_ROM_APPLY        = 1u << 2,
    GOLEM_ACT_SAVE_SLOT        = 1u << 3,
    GOLEM_ACT_LOAD_SLOT        = 1u << 4,
    GOLEM_ACT_BUG_REPORT       = 1u << 5,
    GOLEM_ACT_RELOAD_PORT      = 1u << 6,
    GOLEM_ACT_THEME_CHANGED    = 1u << 7,
    GOLEM_ACT_CLOSE_OVERLAY    = 1u << 8,
    GOLEM_ACT_RESET_PORT       = 1u << 9,
    GOLEM_ACT_QUIT_PORT        = 1u << 10,
};

struct GolemOverlayState {
    GolemOverlayTab active_tab = GolemOverlayTab::QuickMenu;
    char search_query[128] = {};
    char status_msg[512] = {};
    std::string hovered_help;
    bool theme_inspector_open = false;

    GolemThemeConfig theme;
    GolemOverlayHostInfo host;
    GolemDisplayState display;
    GolemAudioState audio;
    GolemControlsState controls;
    GolemHotkeysState hotkeys;
    GolemSavesState saves;
    GolemModsState mods;
    GolemSystemState system;
    GolemDebugState debug;
    GolemBugReportState bug_report;
    GolemHudState hud;
};
