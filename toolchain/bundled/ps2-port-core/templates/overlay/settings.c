/* settings.json (port/include/port/settings.h): the player's settings, in the user's data folder.

     {
       "version":  3,
       "display":  {"window_height": 896, "window_width": 0, "fullscreen": false, "aspect": "4:3", "vsync": false, "smooth": true,
                    "deinterlace": true, "progressive": true, "anti_blur": true, "adapt_width": true,
                    "whole_frame": true, "seamless_scroll": true, "flicker_filter": false,
                    "widescreen": false, "widescreen_hud": "corner", "frame_rate": 30, "frame_rate_cap": 0, "tearing": false,
                    "adaptive_sync": false,
                    "draw_distance": "1", "draw_distance_sky": "ps2",
                    "native_scale": "auto", "native_widescreen": true, "native_msaa": 1, "native_lod": "scale", "native_aniso": 1,
                    "native_cutout_aa": "ssaa", "native_2d": "smooth",
                    "native_layer_z": "tolerant", "native_draw": "on", "native_sky": "modern",
                    "reflection_clip": true,
                    "presenter": "vulkan"},
       "audio":    {"volume": 100, "mute": false},
       "controls": {"layout": "ps2", "mouse_sensitivity": 0.5, "invert_y": false,
                    "instant_mouse_look": true, "twin_stick": true,
                    "menu_mouse": ["cross", "circle", "cross"], "menu_side_keys": true,
                    "bindings": {"verdite": {"square": ["key:Space", "mouse:left", "pad:x"]}}},
       "mods":     {"myus_necklace": false, "separate_run": false, "no_hit_jolt": false},
       "overlay":  {"pause_when_open": true, "show_fps": false, "scale": 1.0, "save_slot": 0, "quick_slot": 0}
     }

   "bindings" holds only the actions that differ from their layout's defaults (port/sdk/controls.c),
   each as its three slots: two keys or mouse buttons, and a controller button. Keys this version does
   not know are kept as they are. A missing or broken file means the defaults.

   "version" is the file's: 2 from stage 4 (docs/port/STEP3.md), when the Vulkan presenter became the
   default. Every save writes every setting out, so a file from before (no "version") says
   "presenter": "sdl" whether the player chose it or never looked: there that value is read as the old
   default, and the new one is used (and the file written again, as version 2). A file from before that
   says "vulkan" is kept as it is; from version 2 on, "sdl" is the player's choice and kept too. A
   "renderer" key from any version is ignored and left in the file.

   3 from October 2026, when "native_scale" got "auto" (port_gs_native_scale: the picture drawn about as
   tall as the window shows it) and it and "native_widescreen": true became the defaults. A file from
   before says "native_scale": 1 and "native_widescreen": false whether the player chose them or not:
   there the two are read as the new defaults. Other scales, and native widescreen on, are kept. */
#define SETTINGS_VERSION 11
#include <errno.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/stat.h>

#ifdef _WIN32
#include <direct.h>
#include <windows.h>
#else
#include <limits.h>
#include <unistd.h>
#endif

#include "cJSON.h"
#include "port/audio.h"
#include "port/controls.h"
#include "port/twin_stick.h"
#include "port/host.h"
#include "port/platform.h"
#include "port/settings.h"

PortSettings port_settings = {
    .window_height = 0,
    .window_width = 0,
    .display_mode = 1,
    .render_width = 0,
    .render_height = 0,
    .fullscreen = 0,
    .vsync = 1,
    .widescreen = 1,
    .smooth = 1,
    .scaling = PORT_SCALING_SMOOTH,
    .sharpen = 0.0f,
    .deinterlace = 1,
    .progressive = 1,
    .anti_blur = 1,
    .adapt_width = 1,
    .whole_frame = 1,
    .seamless_scroll = 1,
    .frame_rate = 30,
    .draw_distance = PORT_DRAW_DISTANCE_1,
    .volume = 100,
    .layout = "eternal_ring",
    .custom_controls = 0,
    .classic_controls = 0,
    .camera_mode = 2,
    .mouse_mode = 1,
    .input_api = "auto",
    .rumble = 1,
    .deadzone = 0.15f,
    .active_mod = "",
    .disabled_mods = "",
    .run_speed = 1.0f,
    .fov = 80.0f,
    .responsive_movement = 0,
    .half_lava_damage = 0,
    .graceful_durability = 0,
    .ui_scale = 1.0f,
    .pause_when_open = 1,
    .presenter = PORT_PRESENTER_VULKAN,
    .native_lod = 1, /* GSN_LOD_SCALE */
    .native_scale = 1, /* 1x native PS2 */
    .native_widescreen = 1,
    .native_msaa = 1,
    .native_aniso = 1,
    .native_cutout_aa = 1, /* GSN_CUTOUT_AA_SSAA */
    .native_2d = 1, /* GSN_2D_SMOOTH */
    .native_layer_z = 1, /* GSN_LAYER_Z_TOLERANT */
    .native_draw = 0, /* KF4-specific native VU1 draw disabled by default on Eternal Ring */
    .native_sky = PORT_SKY_MODERN,
    .reflection_clip = 1,
    .rt_shadows = PORT_RT_OFF,
    .fast_forward_speed = 3.0f,
    .fast_forward_audio = 1,
};

static int active;
static cJSON *document;
static int dirty;
static double dirty_since;

/* ---- The data folder -------------------------------------------------------------------------- */
static void make_folders(const char *folder);

static int path_exists(const char *p) {
    if (p == NULL || *p == 0) {
        return 0;
    }
#ifdef _WIN32
    return GetFileAttributesA(p) != INVALID_FILE_ATTRIBUTES;
#else
    struct stat st;
    return stat(p, &st) == 0;
#endif
}

static int dir_exists(const char *p) {
    if (p == NULL || *p == 0) {
        return 0;
    }
#ifdef _WIN32
    DWORD attrs = GetFileAttributesA(p);
    return attrs != INVALID_FILE_ATTRIBUTES && (attrs & FILE_ATTRIBUTE_DIRECTORY) != 0;
#else
    struct stat st;
    return stat(p, &st) == 0 && S_ISDIR(st.st_mode);
#endif
}

static void join_path2(char *out, size_t size, const char *a, const char *b) {
#ifdef _WIN32
    snprintf(out, size, "%s\\%s", a, b);
#else
    snprintf(out, size, "%s/%s", a, b);
#endif
}

const char *port_exe_dir(void) {
    static char exe_dir[1024];

    if (exe_dir[0] != 0) {
        return exe_dir;
    }
    {
        char raw[1024];
        size_t len = 0;
        char *sep;

        raw[0] = 0;
#ifdef _WIN32
        {
            DWORD n = GetModuleFileNameA(NULL, raw, (DWORD)(sizeof(raw) - 1));
            if (n > 0 && n < sizeof(raw)) {
                raw[n] = 0;
                len = (size_t)n;
            }
        }
#else
        {
            ssize_t n = readlink("/proc/self/exe", raw, sizeof(raw) - 1);
            if (n > 0) {
                raw[n] = 0;
                len = (size_t)n;
            }
        }
#endif
        if (len > 0) {
            for (sep = raw + len; sep > raw; sep--) {
                if (sep[-1] == '\\' || sep[-1] == '/') {
                    sep[-1] = 0;
                    break;
                }
            }
            if (raw[0] != 0) {
#ifdef _WIN32
                if (_fullpath(exe_dir, raw, sizeof(exe_dir)) == NULL) {
                    snprintf(exe_dir, sizeof(exe_dir), "%s", raw);
                }
#else
                if (realpath(raw, exe_dir) == NULL) {
                    snprintf(exe_dir, sizeof(exe_dir), "%s", raw);
                }
#endif
                return exe_dir;
            }
        }
    }
    snprintf(exe_dir, sizeof(exe_dir), ".");
    return exe_dir;
}

const char *port_data_dir(void) {
    static char path[1024];
    const char *base;

    if (path[0] != 0) {
        return path;
    }
    base = getenv("ER_DATA_DIR");
    if (base == NULL || *base == 0) {
        base = getenv("ER_DATA_DIR");
    }
    if (base == NULL || *base == 0) {
        base = getenv("KF4_DATA_DIR");
    }
    if (base != NULL && *base != 0) {
        snprintf(path, sizeof(path), "%s", base);
        make_folders(path);
        return path;
    }
    {
        const char *exe = port_exe_dir();
        char probe_local[1536];
        char probe_cmake[1536];
        char probe_settings[1536];

        join_path2(probe_local, sizeof(probe_local), exe, "userdata");
        if (dir_exists(probe_local)) {
            snprintf(path, sizeof(path), "%s", probe_local);
        } else {
            snprintf(probe_cmake, sizeof(probe_cmake), "%s/../../CMakeLists.txt", exe);
            snprintf(probe_settings, sizeof(probe_settings), "%s/../../port/overlay/settings.c", exe);
            if (path_exists(probe_cmake) && path_exists(probe_settings)) {
                char probe_root[1536];
                char resolved[1024];

                snprintf(probe_root, sizeof(probe_root), "%s/../..", exe);
#ifdef _WIN32
                if (_fullpath(resolved, probe_root, sizeof(resolved)) == NULL) {
                    snprintf(resolved, sizeof(resolved), "%s", probe_root);
                }
#else
                if (realpath(probe_root, resolved) == NULL) {
                    snprintf(resolved, sizeof(resolved), "%s", probe_root);
                }
#endif
                join_path2(path, sizeof(path), resolved, "userdata");
            } else {
                snprintf(path, sizeof(path), "%s", probe_local);
            }
        }
    }
    make_folders(path);
    return path;
}

const char *port_default_disc_path(void) {
    static char found[2048];
    const char *exe = port_exe_dir();
    char candidate[2048];
    const char *rel_candidates[] = {
        "%s/Eternal Ring.iso",
        "%s/disc",
        "%s/../../Eternal Ring.iso",
        "%s/../../disc",
        "%s/../../../Eternal Ring.iso",
        "%s/../../../disc",
        "%s/../../../../roms/ps2/Eternal Ring.iso",
        "%s/../../../roms/ps2/Eternal Ring.iso",
        "%s/../../roms/ps2/Eternal Ring.iso",
        "%s/../../../../../../ISO/Eternal Ring.iso",
        "%s/../../../../../ISO/Eternal Ring.iso",
        "%s/../../../ISO/Eternal Ring.iso",
    };
    size_t i;

    for (i = 0; i < sizeof(rel_candidates) / sizeof(rel_candidates[0]); i++) {
        snprintf(candidate, sizeof(candidate), rel_candidates[i], exe);
        if (path_exists(candidate)) {
#ifdef _WIN32
            if (_fullpath(found, candidate, sizeof(found)) != NULL) {
                return found;
            }
#else
            if (realpath(candidate, found) != NULL) {
                return found;
            }
#endif
            snprintf(found, sizeof(found), "%s", candidate);
            return found;
        }
    }
#ifdef _WIN32
    if (((exe[0] >= 'A' && exe[0] <= 'Z') || (exe[0] >= 'a' && exe[0] <= 'z')) && exe[1] == ':') {
        static const char *const drive_roots[] = {
            "%c:\\Golem\\roms\\ps2\\Eternal Ring.iso",
        };
        for (i = 0; i < sizeof(drive_roots) / sizeof(drive_roots[0]); i++) {
            snprintf(candidate, sizeof(candidate), drive_roots[i], exe[0]);
            if (path_exists(candidate)) {
                snprintf(found, sizeof(found), "%s", candidate);
                return found;
            }
        }
    }
    {
        static const char *const r_roots[] = {
            "R:\\Golem\\roms\\ps2\\Eternal Ring.iso",
        };
        for (i = 0; i < sizeof(r_roots) / sizeof(r_roots[0]); i++) {
            if (path_exists(r_roots[i])) {
                snprintf(found, sizeof(found), "%s", r_roots[i]);
                return found;
            }
        }
    }
#endif
    return NULL;
}

const char *port_settings_path(void) {
    static char path[1100];

    if (path[0] == 0) {
        snprintf(path, sizeof(path), "%s/settings.json", port_data_dir());
    }
    return path;
}

const char *port_root_mods_dir(void) {
    static char path[1100];

    if (path[0] != 0) {
        return path;
    }
    {
        const char *exe = port_exe_dir();
        char probe_cmake[1536];
        char probe_root[1536];
        char resolved[1024];

        snprintf(probe_cmake, sizeof(probe_cmake), "%s/../../CMakeLists.txt", exe);
        if (path_exists(probe_cmake)) {
            snprintf(probe_root, sizeof(probe_root), "%s/../..", exe);
#ifdef _WIN32
            if (_fullpath(resolved, probe_root, sizeof(resolved)) == NULL) {
                snprintf(resolved, sizeof(resolved), "%s", probe_root);
            }
#else
            if (realpath(probe_root, resolved) == NULL) {
                snprintf(resolved, sizeof(resolved), "%s", probe_root);
            }
#endif
            join_path2(path, sizeof(path), resolved, "mods");
        } else {
            join_path2(path, sizeof(path), exe, "mods");
        }
        make_folders(path);
    }
    return path;
}

const char *port_mods_dir(void) {
    return port_root_mods_dir();
}

int port_settings_mod_disabled(const char *folder) {
    const char *p = port_settings.disabled_mods;
    size_t flen;

    if (folder == NULL || folder[0] == 0 || p[0] == 0) {
        return 0;
    }
    flen = strlen(folder);
    while (*p) {
        const char *comma = strchr(p, ',');
        size_t len = comma ? (size_t)(comma - p) : strlen(p);
        if (len == flen && strncmp(p, folder, flen) == 0) {
            return 1;
        }
        if (!comma) {
            break;
        }
        p = comma + 1;
    }
    return 0;
}

void port_settings_set_mod_disabled(const char *folder, int disabled) {
    char next[2048];
    const char *p = port_settings.disabled_mods;
    size_t flen;
    size_t pos = 0;

    if (folder == NULL || folder[0] == 0) {
        return;
    }
    flen = strlen(folder);
    next[0] = 0;
    while (*p) {
        const char *comma = strchr(p, ',');
        size_t len = comma ? (size_t)(comma - p) : strlen(p);
        if (len > 0 && !(len == flen && strncmp(p, folder, flen) == 0)) {
            if (pos > 0 && pos + 1 < sizeof(next)) {
                next[pos++] = ',';
            }
            if (pos + len < sizeof(next)) {
                memcpy(next + pos, p, len);
                pos += len;
            }
        }
        if (!comma) {
            break;
        }
        p = comma + 1;
    }
    if (disabled) {
        if (pos > 0 && pos + 1 < sizeof(next)) {
            next[pos++] = ',';
        }
        if (pos + flen < sizeof(next)) {
            memcpy(next + pos, folder, flen);
            pos += flen;
        }
    }
    next[pos] = 0;
    snprintf(port_settings.disabled_mods, sizeof(port_settings.disabled_mods), "%s", next);
    port_settings_changed();
}

/* Makes the folder and the ones above it */
static void make_folders(const char *folder) {
    char path[1024];
    size_t i;

    snprintf(path, sizeof(path), "%s", folder);
    for (i = 1; path[i] != 0; i++) {
        if (path[i] == '/' || path[i] == '\\') {
            char c = path[i];

            if (path[i - 1] == ':') {
                continue; /* C:\ */
            }
            path[i] = 0;
#ifdef _WIN32
            _mkdir(path);
#else
            mkdir(path, 0755);
#endif
            path[i] = c;
        }
    }
#ifdef _WIN32
    _mkdir(path);
#else
    mkdir(path, 0755);
#endif
}

/* ---- Reading ---------------------------------------------------------------------------------- */
static int read_bool(const cJSON *object, const char *key, int fallback) {
    const cJSON *item = cJSON_GetObjectItemCaseSensitive(object, key);

    return cJSON_IsBool(item) ? cJSON_IsTrue(item) : fallback;
}

static double read_number(const cJSON *object, const char *key, double fallback, double low, double high) {
    const cJSON *item = cJSON_GetObjectItemCaseSensitive(object, key);
    double value = cJSON_IsNumber(item) ? item->valuedouble : fallback;

    return value < low ? low : value > high ? high : value;
}

static const char *read_string(const cJSON *object, const char *key) {
    const cJSON *item = cJSON_GetObjectItemCaseSensitive(object, key);

    return cJSON_IsString(item) ? item->valuestring : NULL;
}

static int action_from_id(const char *id) {
    int action;

    for (action = 0; id != NULL && action < ACTION_COUNT; action++) {
        if (strcmp(id, port_controls_action_id(action)) == 0) {
            return action;
        }
    }
    return -1;
}

static void read_controls(const cJSON *controls) {
    const cJSON *bindings = cJSON_GetObjectItemCaseSensitive(controls, "bindings");
    const cJSON *menu = cJSON_GetObjectItemCaseSensitive(controls, "menu_mouse");
    const char *layout = read_string(controls, "layout");
    const char *input_api = read_string(controls, "input_api");
    int i;

    if (layout != NULL && port_controls_layout_from_name(layout) >= 0) {
        snprintf(port_settings.layout, sizeof(port_settings.layout), "%s", layout);
    }
    if (input_api != NULL &&
        (strcmp(input_api, "auto") == 0 || strcmp(input_api, "xinput") == 0 || strcmp(input_api, "dinput") == 0)) {
        snprintf(port_settings.input_api, sizeof(port_settings.input_api), "%s", input_api);
    }
    port_settings.rumble = read_bool(controls, "rumble", port_settings.rumble);
    port_settings.deadzone = (float)read_number(controls, "deadzone", port_settings.deadzone, 0.0, 0.40);
    port_settings.classic_controls = read_bool(controls, "classic_controls", 0);
    port_controls_set_classic_mode(port_settings.classic_controls);
    port_settings.custom_controls = read_bool(controls, "custom_controls", 0);
    port_controls_set_custom_mode(port_settings.custom_controls);
    {
        int raw_mouse = read_bool(controls, "mouse_mode", 1);
        int raw_twin = read_bool(controls, "twin_stick", 1);
        int derived_cam = raw_mouse ? 2 : (raw_twin ? 1 : 0);
        int cam_mode = (int)read_number(controls, "camera_mode", derived_cam, 0, 2);

        port_settings.camera_mode = cam_mode;
        port_settings.mouse_mode = (cam_mode == 2) ? 1 : 0;
        port_twin_stick_set(cam_mode >= 1 ? 1 : 0);
        if (!port_options.mouse_mode_forced) {
            port_options.mouse_mode = port_settings.mouse_mode;
            port_controls_set_mouse_mode(port_settings.mouse_mode);
        } else {
            port_settings.mouse_mode = port_options.mouse_mode;
            port_controls_set_mouse_mode(port_options.mouse_mode);
            if (port_options.mouse_mode) {
                port_settings.camera_mode = 2;
                port_twin_stick_set(1);
            } else if (port_settings.camera_mode == 2) {
                port_settings.camera_mode = 1;
            }
        }
    }
    {
        int inv_x = read_bool(controls, "invert_x", read_bool(controls, "invert_look_x", 0));
        int inv_y = read_bool(controls, "invert_y", read_bool(controls, "invert_look_y", 0));
        port_controls_set_invert_x(inv_x);
        port_controls_set_mouse(read_number(controls, "mouse_sensitivity", 0.5, 0.05, 10.0), inv_y);
        port_twin_stick_set_invert(inv_x, inv_y);
        port_twin_stick_set_sensitivity((float)read_number(controls, "stick_sensitivity", PORT_STICK_SENS_DEFAULT,
                                                           PORT_STICK_SENS_MIN, PORT_STICK_SENS_MAX));
    }
    port_controls_set_mouse_lead(read_bool(controls, "instant_mouse_look", 1));
    port_controls_set_menu_side_keys(read_bool(controls, "menu_side_keys", 1));
    for (i = 0; i < 3 && cJSON_IsArray(menu); i++) {
        const cJSON *item = cJSON_GetArrayItem(menu, i);

        if (cJSON_IsString(item)) {
            port_controls_set_menu_mouse(i, strcmp(item->valuestring, "none") == 0 ? -1
                                                                                     : action_from_id(item->valuestring));
        }
    }
    for (i = 0; i < CONTROLS_LAYOUTS; i++) {
        const cJSON *table = cJSON_GetObjectItemCaseSensitive(bindings, port_controls_layout_name(i));
        const cJSON *entry;

        cJSON_ArrayForEach(entry, table) {
            int action = action_from_id(entry->string);
            int slot;

            if (action < 0 || !cJSON_IsArray(entry)) {
                fprintf(stderr, "[settings] controls: no action called \"%s\"\n", entry->string);
                continue;
            }
            for (slot = 0; slot < BINDING_SLOTS; slot++) {
                const cJSON *item = cJSON_GetArrayItem(entry, slot);
                int binding;

                if (cJSON_IsString(item) && port_controls_binding_parse(item->valuestring, &binding)) {
                    port_controls_bind(i, action, slot, binding);
                } else if (item != NULL) {
                    fprintf(stderr, "[settings] controls: %s: not a key or button\n", entry->string);
                }
            }
        }
    }
}

int port_settings_active(void) {
    return active;
}

void port_settings_load(void) {
    PortSettings *s = &port_settings;
    const cJSON *display;
    const cJSON *audio;
    const cJSON *overlay;
    const char *aspect;
    int version;
    int migrated = 0;
    char *text = NULL;
    long size = 0;
    FILE *file;

#ifdef KF4_HAVE_SDL
    /* KF4_READ_SETTINGS=1: a run with a pad script reads settings.json too, in its window on the screen (tests of
       speed and GPU memory as the owner plays; CLAUDE.md, "Testing graphics") */
    active = (!port_options.headless && port_options.input == NULL) || (getenv("ER_OVERLAY_SHOT") != NULL || getenv("KF4_OVERLAY_SHOT") != NULL) ||
             (!port_options.headless && (getenv("ER_READ_SETTINGS") != NULL || getenv("KF4_READ_SETTINGS") != NULL));
#endif
    if (!active) {
        return;
    }
    file = fopen(port_settings_path(), "rb");
    if (file != NULL) {
        fseek(file, 0, SEEK_END);
        size = ftell(file);
        fseek(file, 0, SEEK_SET);
        text = calloc(1, (size_t)(size > 0 ? size : 0) + 1);
        if (text != NULL && size > 0 && fread(text, 1, (size_t)size, file) != (size_t)size) {
            size = 0;
        }
        fclose(file);
    }
    document = text != NULL ? cJSON_Parse(text) : NULL;
    free(text);
    if (!cJSON_IsObject(document)) {
        if (file != NULL) {
            fprintf(stderr, "[settings] %s is not valid JSON: the defaults are used, and the file is left as it is\n",
                    port_settings_path());
            active = 2; /* not written over */
        }
        cJSON_Delete(document);
        document = cJSON_CreateObject();
    }

    version = (int)read_number(document, "version", file != NULL ? 1 : SETTINGS_VERSION, 1, 1000000);
    display = cJSON_GetObjectItemCaseSensitive(document, "display");
    /* the first settings files kept a multiple of 448; 0 matches the monitor's resolution */
    if (cJSON_IsObject(display) && cJSON_GetObjectItemCaseSensitive(display, "window_scale") != NULL) {
        s->window_height = (int)read_number(display, "window_scale", 2, 1, 4) * 448;
    }
    s->window_height = (int)read_number(display, "window_height", s->window_height, 0, 4320);
    if (s->window_height > 0 && s->window_height < 448) {
        s->window_height = 448;
    }
    s->window_width = (int)read_number(display, "window_width", s->window_width, 0, 7680);
    s->fullscreen = read_bool(display, "fullscreen", s->fullscreen);
    aspect = read_string(display, "aspect");
    if (aspect != NULL) {
        s->aspect = strcmp(aspect, "stretch") == 0 ? ASPECT_STRETCH : ASPECT_4_3;
    }
    s->vsync = read_bool(display, "vsync", s->vsync);
    s->smooth = read_bool(display, "smooth", s->smooth);
    {
        /* "scaling": "sharp", "smooth" or "best"; files from before it had "smooth" alone: true is now
           the best scaling (the presenter's own filter), false sharp pixels as before */
        const char *scaling = read_string(display, "scaling");

        if (scaling != NULL) {
            s->scaling = strcmp(scaling, "sharp") == 0    ? PORT_SCALING_SHARP
                         : strcmp(scaling, "smooth") == 0 ? PORT_SCALING_SMOOTH
                                                          : PORT_SCALING_BEST;
        } else {
            s->scaling = s->smooth ? PORT_SCALING_BEST : PORT_SCALING_SHARP;
        }
        s->smooth = s->scaling != PORT_SCALING_SHARP;
        s->sharpen = (float)read_number(display, "sharpen", s->sharpen, 0, 1);
    }
    s->deinterlace = read_bool(display, "deinterlace", s->deinterlace);
    s->progressive = read_bool(display, "progressive", s->progressive);
    s->anti_blur = read_bool(display, "anti_blur", s->anti_blur);
    s->adapt_width = read_bool(display, "adapt_width", s->adapt_width);
    s->whole_frame = read_bool(display, "whole_frame", s->whole_frame);
    s->seamless_scroll = read_bool(display, "seamless_scroll", s->seamless_scroll);
    s->flicker_filter = read_bool(display, "flicker_filter", s->flicker_filter);
    s->widescreen = read_bool(display, "widescreen", s->widescreen);
    {
        const char *hud = read_string(display, "widescreen_hud");

        if (hud != NULL) {
            s->widescreen_hud_centred = strcmp(hud, "centred") == 0;
        }
    }
    {
        /* 30 ("native", the PS2's), a number of pictures a second, "monitor" or "unlocked" (PORT_FRAME_RATE_) */
        const char *rate = read_string(display, "frame_rate");

        if (rate != NULL) {
            s->frame_rate = strcmp(rate, "monitor") == 0    ? PORT_FRAME_RATE_MONITOR
                            : strcmp(rate, "unlocked") == 0 ? PORT_FRAME_RATE_UNLOCKED
                            : strcmp(rate, "native") == 0   ? 30
                                                            : s->frame_rate;
        } else {
            s->frame_rate = (int)read_number(display, "frame_rate", s->frame_rate, 30, 500);
        }
        s->frame_rate_cap = (int)read_number(display, "frame_rate_cap", s->frame_rate_cap, 0, 1000);
        s->frame_rate_cap = s->frame_rate_cap > 0 && s->frame_rate_cap < 60 ? 60 : s->frame_rate_cap;
        s->tearing = read_bool(display, "tearing", s->tearing);
        s->adaptive_sync = read_bool(display, "adaptive_sync", s->adaptive_sync);
    }
    {
        const char *draw_distance = read_string(display, "draw_distance");
        const char *sky = read_string(display, "draw_distance_sky");

        if (draw_distance != NULL && port_draw_distance_parse(draw_distance) >= 0) {
            s->draw_distance = port_draw_distance_parse(draw_distance);
        }
        if (sky != NULL) {
            s->draw_distance_sky = strcmp(sky, "push") == 0;
        }
    }
    {
        const char *scale = read_string(display, "native_scale");

        if (scale != NULL) {
            s->native_scale = strcmp(scale, "auto") == 0 ? 0 : s->native_scale;
        } else {
            s->native_scale = (int)read_number(display, "native_scale", s->native_scale, 0, 4);
        }
    }
    s->native_widescreen = read_bool(display, "native_widescreen", s->native_widescreen);
    s->native_msaa = (int)read_number(display, "native_msaa", s->native_msaa, 1, 8);
    s->native_aniso = (int)read_number(display, "native_aniso", s->native_aniso, 1, 16);
    {
        const char *lod = read_string(display, "native_lod");

        if (lod != NULL) {
            s->native_lod = strcmp(lod, "ps2") == 0 ? 0 : strcmp(lod, "full") == 0 ? 2 : 1;
        }
    }
    {
        const char *cutout = read_string(display, "native_cutout_aa");

        if (cutout != NULL) {
            s->native_cutout_aa = strcmp(cutout, "off") == 0 ? 0 : 1;
        }
    }
    {
        const char *flat = read_string(display, "native_2d");

        if (flat != NULL) {
            s->native_2d = strcmp(flat, "ps2") == 0 ? 0 : 1;
        }
    }
    {
        const char *layer_z = read_string(display, "native_layer_z");

        if (layer_z != NULL) {
            s->native_layer_z = strcmp(layer_z, "ps2") == 0 ? 0 : 1;
        }
    }
    {
        /* "on": every kind native draw has accepted (PORT_ND_ACCEPTED), "off" the PS2 path */
        const char *native_draw = read_string(display, "native_draw");

        if (native_draw != NULL) {
            s->native_draw = strcmp(native_draw, "on") == 0;
        }
    }
    {
        const char *sky = read_string(display, "native_sky");

        if (sky != NULL) {
            s->native_sky = strcmp(sky, "ps2") == 0 ? PORT_SKY_PS2 : PORT_SKY_MODERN;
        }
    }
    s->reflection_clip = read_bool(display, "reflection_clip", s->reflection_clip);
    {
        const char *rt = read_string(display, "rt_shadows");

        if (rt != NULL) {
            if (strcmp(rt, "off") == 0) {
                s->rt_shadows = PORT_RT_OFF;
            } else if (strcmp(rt, "on") == 0) {
                s->rt_shadows = PORT_RT_SHADOWS;
            } else if (strcmp(rt, "high") == 0) {
                s->rt_shadows = PORT_RT_HIGH;
            }
        }
    }
    {
        const char *presenter = read_string(display, "presenter");

        if (presenter != NULL && version < 2 && strcmp(presenter, "sdl") == 0) {
            migrated = 1;
        } else if (presenter != NULL) {
            s->presenter = strcmp(presenter, "vulkan") == 0 ? PORT_PRESENTER_VULKAN : PORT_PRESENTER_SDL;
        }
    }
    audio = cJSON_GetObjectItemCaseSensitive(document, "audio");
    s->volume = (int)read_number(audio, "volume", s->volume, 0, 100);
    s->mute = read_bool(audio, "mute", s->mute);
    read_controls(cJSON_GetObjectItemCaseSensitive(document, "controls"));
    {
        const cJSON *mods_obj = cJSON_GetObjectItemCaseSensitive(document, "mods");
        const char *mod_name = read_string(mods_obj, "active_mod");
        const cJSON *disabled_arr = cJSON_GetObjectItemCaseSensitive(mods_obj, "disabled_folders");
        size_t pos = 0;

        if (mod_name != NULL) {
            snprintf(s->active_mod, sizeof(s->active_mod), "%s", mod_name);
        }
        s->disabled_mods[0] = 0;
        if (cJSON_IsArray(disabled_arr)) {
            const cJSON *item = NULL;
            cJSON_ArrayForEach(item, disabled_arr) {
                if (cJSON_IsString(item) && item->valuestring[0] != 0) {
                    size_t len = strlen(item->valuestring);
                    if (pos > 0 && pos + 1 < sizeof(s->disabled_mods)) {
                        s->disabled_mods[pos++] = ',';
                    }
                    if (pos + len < sizeof(s->disabled_mods)) {
                        memcpy(s->disabled_mods + pos, item->valuestring, len);
                        pos += len;
                    }
                }
            }
            s->disabled_mods[pos] = 0;
        }
    }
    s->myus_necklace = read_bool(cJSON_GetObjectItemCaseSensitive(document, "mods"), "myus_necklace", s->myus_necklace);
    s->separate_run = read_bool(cJSON_GetObjectItemCaseSensitive(document, "mods"), "separate_run", s->separate_run);
    s->no_hit_jolt = read_bool(cJSON_GetObjectItemCaseSensitive(document, "mods"), "no_hit_jolt", s->no_hit_jolt);
    s->run_speed = (float)read_number(cJSON_GetObjectItemCaseSensitive(document, "mods"), "run_speed", s->run_speed, 0.5, 4.0);
    s->fov = (float)read_number(cJSON_GetObjectItemCaseSensitive(document, "mods"), "fov", s->fov, 70.0, 120.0);
    s->responsive_movement = read_bool(cJSON_GetObjectItemCaseSensitive(document, "mods"), "responsive_movement", s->responsive_movement);
    s->half_lava_damage = read_bool(cJSON_GetObjectItemCaseSensitive(document, "mods"), "half_lava_damage", s->half_lava_damage);
    s->graceful_durability = read_bool(cJSON_GetObjectItemCaseSensitive(document, "mods"), "graceful_durability", s->graceful_durability);
    overlay = cJSON_GetObjectItemCaseSensitive(document, "overlay");
    s->pause_when_open = read_bool(overlay, "pause_when_open", s->pause_when_open);
    s->show_fps = read_bool(overlay, "show_fps", s->show_fps);
    s->debug_f8 = read_bool(overlay, "debug_f8", s->debug_f8);
    s->ui_scale = (float)read_number(overlay, "scale", s->ui_scale, 0.75, 2.0);
    s->save_slot = (int)read_number(overlay, "save_slot", s->save_slot, 0, 9);
    s->quick_slot = (int)read_number(overlay, "quick_slot", s->quick_slot, 0, 9);
    {
        cJSON *ff = cJSON_GetObjectItemCaseSensitive(document, "fast_forward");
        s->fast_forward_speed = (float)read_number(ff, "speed", s->fast_forward_speed, 1.5, 8.0);
        s->fast_forward_audio = read_bool(ff, "audio", s->fast_forward_audio);
    }

    if (file != NULL && version < 11) {
        /* Migrate pre-v11 KF4-inherited defaults to Golem Universal Borderless Native defaults */
        s->display_mode = 1;
        s->window_height = 0;
        s->window_width = 0;
        s->render_width = 0;
        s->render_height = 0;
        s->fullscreen = 0;
        s->vsync = 1;
        s->widescreen = 1;
        s->frame_rate = 30;
        s->scaling = PORT_SCALING_SMOOTH;
        s->smooth = 1;
        s->sharpen = 0.0f;
        s->native_scale = 1;
        s->native_msaa = 1;
        s->native_aniso = 1;
        s->native_draw = 0;
        s->rt_shadows = PORT_RT_OFF;
        s->fov = 80.0f;
        s->run_speed = 1.0f;
        s->responsive_movement = 0;
        s->half_lava_damage = 0;
        s->graceful_durability = 0;
        snprintf(s->layout, sizeof(s->layout), "eternal_ring");
        migrated = 1;
    }

    if (cJSON_IsObject(display)) {
        const char *display_mode = read_string(display, "display_mode");

        if (display_mode != NULL) {
            if (strcmp(display_mode, "fullscreen") == 0) {
                s->display_mode = 2;
            } else if (strcmp(display_mode, "borderless") == 0) {
                s->display_mode = 1;
            } else {
                s->display_mode = 0;
            }
        } else {
            s->display_mode = s->fullscreen ? 2 : (s->window_height <= 0 ? 1 : 0);
        }
        s->fullscreen = (s->display_mode == 2);
        if (s->display_mode == 1) {
            s->window_width = 0;
            s->window_height = 0;
        }
        if (cJSON_GetObjectItemCaseSensitive(display, "render_height") != NULL) {
            int rw = (int)read_number(display, "render_width", 0, 0, 7680);
            int rh = (int)read_number(display, "render_height", 0, 0, 4320);

            s->render_width = rw;
            s->render_height = rh;
            if (rh > 0) {
                int want_scale = (rh + 224) / 448;
                if (want_scale < 1) {
                    want_scale = 1;
                }
                if (want_scale > 4) {
                    want_scale = 4;
                }
                s->native_scale = want_scale;
                if (s->display_mode == 0) {
                    s->window_height = rh < 448 ? 448 : rh;
                    s->window_width = rw;
                }
            } else {
                if (cJSON_GetObjectItemCaseSensitive(display, "native_scale") == NULL) {
                    s->native_scale = 1;
                }
                if (s->display_mode == 0) {
                    s->window_height = 448;
                    s->window_width = 0;
                }
            }
        } else if (s->display_mode == 0 && s->window_height <= 0) {
            s->window_height = 448;
        }
    } else {
        s->display_mode = s->fullscreen ? 2 : (s->window_height <= 0 ? 1 : 0);
    }

    /* the command line wins for this run: a switch it turned off stays off */
    if (port_options.deinterlace) {
        port_options.deinterlace = s->deinterlace;
    }
    if (port_options.progressive) {
        port_options.progressive = s->progressive;
    }
    if (port_options.anti_blur) {
        port_options.anti_blur = s->anti_blur;
    }
    if (port_options.adapt_width) {
        port_options.adapt_width = s->adapt_width;
    }
    if (port_options.whole_frame) {
        port_options.whole_frame = s->whole_frame;
    }
    if (port_options.seamless_scroll) {
        port_options.seamless_scroll = s->seamless_scroll;
    }
    if (!port_options.flicker_filter_forced) {
        port_options.flicker_filter = s->flicker_filter;
    }
    if (!port_options.widescreen_forced) {
        port_options.widescreen = s->widescreen;
        port_options.widescreen_hud_centred = s->widescreen_hud_centred;
    }
    if (!port_options.myus_necklace_forced) {
        port_options.myus_necklace = s->myus_necklace;
    }
    if (!port_options.separate_run_forced) {
        port_options.separate_run = s->separate_run;
    }
    if (!port_options.no_hit_jolt_forced) {
        port_options.no_hit_jolt = s->no_hit_jolt;
    }
    if (!port_options.run_speed_forced) {
        port_options.run_speed = s->run_speed;
    }
    if (!port_options.fov_forced) {
        port_options.fov = s->fov;
    }
    if (!port_options.responsive_movement_forced) {
        port_options.responsive_movement = s->responsive_movement;
    }
    if (!port_options.half_lava_damage_forced) {
        port_options.half_lava_damage = s->half_lava_damage;
    }
    if (!port_options.graceful_durability_forced) {
        port_options.graceful_durability = s->graceful_durability;
    }
    if (!port_options.show_fps_forced) {
        port_options.show_fps = s->show_fps;
    }
    port_options.debug_f8 = s->debug_f8;
    if (!port_options.frame_rate_forced) {
        port_options.frame_rate = s->frame_rate;
    }
    if (!port_options.frame_rate_cap_forced) {
        port_options.frame_rate_cap = s->frame_rate_cap;
    }
    if (!port_options.tearing_forced) {
        port_options.tearing = s->tearing;
    }
    if (!port_options.adaptive_sync_forced) {
        port_options.adaptive_sync = s->adaptive_sync;
    }
    if (!port_options.draw_distance_forced) {
        port_options.draw_distance = s->draw_distance;
    }
    if (!port_options.draw_distance_sky_forced) {
        port_options.draw_distance_sky = s->draw_distance_sky;
    }
    if (!port_options.native_scale_forced) {
        port_options.native_scale = s->native_scale;
    }
    if (!port_options.native_widescreen_forced) {
        port_options.native_widescreen = s->native_widescreen;
    }
    if (!port_options.native_msaa_forced) {
        port_options.native_msaa = s->native_msaa;
    }
    if (!port_options.native_lod_forced) {
        port_options.native_lod = s->native_lod;
    }
    if (!port_options.native_aniso_forced) {
        port_options.native_aniso = s->native_aniso;
    }
    if (!port_options.native_cutout_aa_forced) {
        port_options.native_cutout_aa = s->native_cutout_aa;
    }
    if (!port_options.native_2d_forced) {
        port_options.native_2d = s->native_2d;
    }
    if (!port_options.native_layer_z_forced) {
        port_options.native_layer_z = s->native_layer_z;
    }
    if (!port_options.native_sky_forced) {
        port_options.native_sky = s->native_sky;
    }
    if (!port_options.reflection_clip_forced) {
        port_options.reflection_clip = s->reflection_clip;
    }
    if (!port_options.rt_shadows_forced) {
        port_options.rt_shadows = s->rt_shadows;
    }
    if (!port_options.presenter_forced) {
        port_options.presenter = s->presenter;
    }
    if (!port_options.native_draw_forced) {
        port_options.native_draw = s->native_draw ? PORT_ND_ACCEPTED : 0;
    }
    if (port_options.controls == NULL) {
        port_options.controls = s->layout;
    }
    port_settings_apply_audio();
    port_fast_forward_sync_settings(s->fast_forward_speed, s->fast_forward_audio);
    if (file == NULL) {
        dirty = 1; /* the first run writes the defaults, so the file is there to find */
    }
    if (migrated && active == 1) {
        dirty = 1;
        fprintf(stderr, "[settings] migrated to v%d (Golem native defaults)\n", SETTINGS_VERSION);
    }
    fprintf(stderr, "[settings] %s%s\n", port_settings_path(), file == NULL ? " (new)" : "");
    if (dirty) {
        port_settings_save();
    }
    atexit(port_settings_save);
}

void port_settings_apply_audio(void) {
    port_audio_set_volume(port_settings.mute ? 0.0f : (float)port_settings.volume / 100.0f);
}

/* ---- Writing ---------------------------------------------------------------------------------- */
static void put(cJSON *parent, const char *key, cJSON *value) {
    if (cJSON_GetObjectItemCaseSensitive(parent, key) != NULL) {
        cJSON_ReplaceItemInObjectCaseSensitive(parent, key, value);
    } else {
        cJSON_AddItemToObject(parent, key, value);
    }
}

static cJSON *section(const char *key) {
    cJSON *item = cJSON_GetObjectItemCaseSensitive(document, key);

    if (!cJSON_IsObject(item)) {
        item = cJSON_CreateObject();
        put(document, key, item);
    }
    return item;
}

static void write_controls(cJSON *controls) {
    cJSON *bindings = cJSON_CreateObject();
    cJSON *menu = cJSON_CreateArray();
    int layout;
    int i;

    put(controls, "layout", cJSON_CreateString(port_settings.layout));
    put(controls, "classic_controls", cJSON_CreateBool(port_settings.classic_controls != 0));
    put(controls, "custom_controls", cJSON_CreateBool(port_settings.custom_controls != 0));
    put(controls, "input_api", cJSON_CreateString(port_settings.input_api[0] ? port_settings.input_api : "auto"));
    put(controls, "rumble", cJSON_CreateBool(port_settings.rumble != 0));
    put(controls, "deadzone", cJSON_CreateNumber((double)(int)(port_settings.deadzone * 100.0f + 0.5f) / 100.0));
    put(controls, "camera_mode", cJSON_CreateNumber(port_settings.camera_mode));
    put(controls, "mouse_mode", cJSON_CreateBool(port_controls_mouse_mode()));
    put(controls, "mouse_sensitivity", cJSON_CreateNumber(port_controls_mouse_sensitivity()));
    put(controls, "stick_sensitivity", cJSON_CreateNumber(port_twin_stick_sensitivity()));
    put(controls, "invert_x", cJSON_CreateBool(port_controls_invert_x()));
    put(controls, "invert_y", cJSON_CreateBool(port_controls_mouse_invert()));
    put(controls, "instant_mouse_look", cJSON_CreateBool(port_controls_mouse_lead()));
    put(controls, "twin_stick", cJSON_CreateBool(port_twin_stick_setting()));
    for (i = 0; i < 3; i++) {
        int action = port_controls_menu_mouse(i);

        cJSON_AddItemToArray(menu, cJSON_CreateString(action < 0 ? "none" : port_controls_action_id(action)));
    }
    put(controls, "menu_mouse", menu);
    put(controls, "menu_side_keys", cJSON_CreateBool(port_controls_menu_side_keys()));
    for (layout = 0; layout < CONTROLS_LAYOUTS; layout++) {
        cJSON *table = cJSON_CreateObject();
        int action;

        for (action = 0; action < ACTION_COUNT; action++) {
            cJSON *slots;
            int slot;

            if (port_controls_is_default(layout, action)) {
                continue;
            }
            slots = cJSON_CreateArray();
            for (slot = 0; slot < BINDING_SLOTS; slot++) {
                char text[64];

                port_controls_binding_text(port_controls_binding(layout, action, slot), text, sizeof(text));
                cJSON_AddItemToArray(slots, cJSON_CreateString(text));
            }
            cJSON_AddItemToObject(table, port_controls_action_id(action), slots);
        }
        cJSON_AddItemToObject(bindings, port_controls_layout_name(layout), table);
    }
    put(controls, "bindings", bindings);
    {
        static const struct {
            const char *id;
            const char *name;
            const char *desc;
            const char *kbm;
            const char *pad;
        } action_defs[] = {
            {"move", "Move", "Move forward / back / strafe", "W / S / A / D", "Left Stick"},
            {"look", "Camera Look", "Turn & pitch camera", "Mouse", "Right Stick"},
            {"cast_ring", "Cast Ring Spell", "Fire active Magic Ring spell", "Left Mouse", "X / Square"},
            {"attack", "Melee Strike", "Swing equipped weapon / staff", "Right Mouse", "Y / Triangle"},
            {"interact", "Interact / Walk", "Examine, talk, confirm in menu", "E / Enter", "A / Cross"},
            {"cycle_ring", "Cycle Ring / Back", "Cycle equipped Magic Rings / menu back", "F / Tab", "B / Circle"},
            {"look_pitch", "Manual Pitch", "Manual look up / down", "Q / R", "LT / RT"},
            {"pause_menu", "Ring & Status Menu", "Open Ring / Item / Status menu", "Escape", "Start"},
            {"recenter", "Recenter Camera", "Snap view horizontal", "C / Middle Mouse", "R3"},
        };
        cJSON *ab = cJSON_CreateArray();
        for (size_t k = 0; k < sizeof(action_defs) / sizeof(action_defs[0]); k++) {
            cJSON *o = cJSON_CreateObject();
            cJSON_AddStringToObject(o, "id", action_defs[k].id);
            cJSON_AddStringToObject(o, "name", action_defs[k].name);
            cJSON_AddStringToObject(o, "description", action_defs[k].desc);
            cJSON_AddStringToObject(o, "kbm", action_defs[k].kbm);
            cJSON_AddStringToObject(o, "controller", action_defs[k].pad);
            cJSON_AddStringToObject(o, "default_kbm", action_defs[k].kbm);
            cJSON_AddStringToObject(o, "default_controller", action_defs[k].pad);
            cJSON_AddItemToArray(ab, o);
        }
        put(controls, "action_bindings", ab);
    }
}

void port_settings_save(void) {
    const PortSettings *s = &port_settings;
    cJSON *display;
    cJSON *audio;
    cJSON *overlay;
    char temporary[1200];
    char *text;
    FILE *file;

    if (!active || !dirty) {
        return;
    }
    dirty = 0;
    if (active == 2) {
        return; /* a broken file is left for the player to mend */
    }
    put(document, "version", cJSON_CreateNumber(SETTINGS_VERSION));
    display = section("display");
    put(display, "window_height", cJSON_CreateNumber(s->window_height));
    put(display, "window_width", cJSON_CreateNumber(s->window_width));
    cJSON_DeleteItemFromObjectCaseSensitive(display, "window_scale");
    put(display, "fullscreen", cJSON_CreateBool(s->display_mode == 2 || s->fullscreen));
    put(display, "display_mode",
        cJSON_CreateString(s->display_mode == 2 ? "fullscreen" : (s->display_mode == 1 ? "borderless" : "windowed")));
    put(display, "render_width", cJSON_CreateNumber(s->render_width));
    put(display, "render_height", cJSON_CreateNumber(s->render_height));
    put(display, "aspect", cJSON_CreateString(s->aspect == ASPECT_STRETCH ? "stretch" : "4:3"));
    put(display, "vsync", cJSON_CreateBool(s->vsync));
    put(display, "smooth", cJSON_CreateBool(s->smooth));
    put(display, "scaling", cJSON_CreateString(s->scaling == PORT_SCALING_SHARP    ? "sharp"
                                               : s->scaling == PORT_SCALING_SMOOTH ? "smooth"
                                                                                   : "best"));
    put(display, "sharpen", cJSON_CreateNumber(s->sharpen));
    put(display, "deinterlace", cJSON_CreateBool(s->deinterlace));
    put(display, "progressive", cJSON_CreateBool(s->progressive));
    put(display, "anti_blur", cJSON_CreateBool(s->anti_blur));
    put(display, "adapt_width", cJSON_CreateBool(s->adapt_width));
    put(display, "whole_frame", cJSON_CreateBool(s->whole_frame));
    put(display, "seamless_scroll", cJSON_CreateBool(s->seamless_scroll));
    put(display, "flicker_filter", cJSON_CreateBool(s->flicker_filter));
    put(display, "widescreen", cJSON_CreateBool(s->widescreen));
    put(display, "widescreen_hud", cJSON_CreateString(s->widescreen_hud_centred ? "centred" : "corner"));
    put(display, "frame_rate", s->frame_rate == PORT_FRAME_RATE_MONITOR    ? cJSON_CreateString("monitor")
                               : s->frame_rate == PORT_FRAME_RATE_UNLOCKED ? cJSON_CreateString("unlocked")
                                                                           : cJSON_CreateNumber(s->frame_rate));
    put(display, "frame_rate_cap", cJSON_CreateNumber(s->frame_rate_cap));
    put(display, "tearing", cJSON_CreateBool(s->tearing));
    put(display, "adaptive_sync", cJSON_CreateBool(s->adaptive_sync));
    put(display, "draw_distance", cJSON_CreateString(port_draw_distance_name(s->draw_distance)));
    put(display, "draw_distance_sky", cJSON_CreateString(s->draw_distance_sky ? "push" : "ps2"));
    put(display, "native_scale", s->native_scale >= 1 ? cJSON_CreateNumber(s->native_scale) : cJSON_CreateString("auto"));
    put(display, "native_widescreen", cJSON_CreateBool(s->native_widescreen));
    put(display, "native_msaa", cJSON_CreateNumber(s->native_msaa));
    put(display, "native_aniso", cJSON_CreateNumber(s->native_aniso));
    put(display, "native_lod", cJSON_CreateString(s->native_lod == 0 ? "ps2" : s->native_lod == 2 ? "full" : "scale"));
    put(display, "native_cutout_aa", cJSON_CreateString(s->native_cutout_aa == 0 ? "off" : "ssaa"));
    put(display, "native_2d", cJSON_CreateString(s->native_2d == 0 ? "ps2" : "smooth"));
    put(display, "native_layer_z", cJSON_CreateString(s->native_layer_z == 0 ? "ps2" : "tolerant"));
    put(display, "native_draw", cJSON_CreateString(s->native_draw ? "on" : "off"));
    put(display, "native_sky", cJSON_CreateString(s->native_sky == PORT_SKY_PS2 ? "ps2" : "modern"));
    put(display, "reflection_clip", cJSON_CreateBool(s->reflection_clip));
    put(display, "rt_shadows",
        cJSON_CreateString(s->rt_shadows == PORT_RT_OFF ? "off" : s->rt_shadows == PORT_RT_SHADOWS ? "on" : "high"));
    put(display, "presenter", cJSON_CreateString(s->presenter == PORT_PRESENTER_VULKAN ? "vulkan" : "sdl"));
    audio = section("audio");
    put(audio, "volume", cJSON_CreateNumber(s->volume));
    put(audio, "mute", cJSON_CreateBool(s->mute));
    write_controls(section("controls"));
    put(section("mods"), "active_mod", cJSON_CreateString(s->active_mod));
    {
        cJSON *disabled_arr = cJSON_CreateArray();
        const char *p = s->disabled_mods;
        while (*p) {
            const char *comma = strchr(p, ',');
            size_t len = comma ? (size_t)(comma - p) : strlen(p);
            if (len > 0 && len < 256) {
                char buf[256];
                memcpy(buf, p, len);
                buf[len] = 0;
                cJSON_AddItemToArray(disabled_arr, cJSON_CreateString(buf));
            }
            if (!comma) break;
            p = comma + 1;
        }
        put(section("mods"), "disabled_folders", disabled_arr);
    }
    put(section("mods"), "myus_necklace", cJSON_CreateBool(s->myus_necklace));
    put(section("mods"), "separate_run", cJSON_CreateBool(s->separate_run));
    put(section("mods"), "no_hit_jolt", cJSON_CreateBool(s->no_hit_jolt));
    put(section("mods"), "run_speed", cJSON_CreateNumber((double)(int)(s->run_speed * 100.0f + 0.5f) / 100.0));
    put(section("mods"), "fov", cJSON_CreateNumber((double)(int)(s->fov * 10.0f + 0.5f) / 10.0));
    put(section("mods"), "responsive_movement", cJSON_CreateBool(s->responsive_movement));
    put(section("mods"), "half_lava_damage", cJSON_CreateBool(s->half_lava_damage));
    put(section("mods"), "graceful_durability", cJSON_CreateBool(s->graceful_durability));
    overlay = section("overlay");
    put(overlay, "pause_when_open", cJSON_CreateBool(s->pause_when_open));
    put(overlay, "show_fps", cJSON_CreateBool(s->show_fps));
    put(overlay, "debug_f8", cJSON_CreateBool(s->debug_f8));
    put(overlay, "scale", cJSON_CreateNumber((double)(int)(s->ui_scale * 100.0f + 0.5f) / 100.0));
    put(overlay, "save_slot", cJSON_CreateNumber(s->save_slot));
    put(overlay, "quick_slot", cJSON_CreateNumber(s->quick_slot));
    {
        cJSON *ff = section("fast_forward");
        put(ff, "speed", cJSON_CreateNumber((double)(int)(s->fast_forward_speed * 100.0f + 0.5f) / 100.0));
        put(ff, "audio", cJSON_CreateBool(s->fast_forward_audio));
        put(ff, "key", cJSON_CreateString("F8"));
    }

    text = cJSON_Print(document);
    if (text == NULL) {
        return;
    }
    make_folders(port_data_dir());
    /* written whole, then put in place, so a crash never leaves half a file */
    snprintf(temporary, sizeof(temporary), "%s.new", port_settings_path());
    file = fopen(temporary, "wb");
    if (file == NULL) {
        fprintf(stderr, "[settings] cannot write %s: %s\n", temporary, strerror(errno));
        cJSON_free(text);
        return;
    }
    fputs(text, file);
    fputc('\n', file);
    fclose(file);
    cJSON_free(text);
#ifdef _WIN32
    if (!MoveFileExA(temporary, port_settings_path(), MOVEFILE_REPLACE_EXISTING)) {
        fprintf(stderr, "[settings] cannot replace %s\n", port_settings_path());
    }
#else
    if (rename(temporary, port_settings_path()) != 0) {
        fprintf(stderr, "[settings] cannot replace %s: %s\n", port_settings_path(), strerror(errno));
    }
#endif
}

void port_settings_changed(void) {
    dirty = 1;
    dirty_since = port_wall_seconds();
}

void port_settings_poll(void) {
    if (dirty && port_wall_seconds() - dirty_since > 1.0) {
        port_settings_save();
    }
}
