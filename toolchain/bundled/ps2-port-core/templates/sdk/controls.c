/* PC controls (port/include/port/controls.h): the keyboard, the mouse and a game controller as the
   pad, through binding tables the settings overlay rebinds (F1, Controls) and settings.json keeps.
   Two layouts, each with its own table:

   PS2 (the default), as port/sdk/libpad.c always had it:
       arrows      the d-pad              W A S D    the left stick   I J K L   the right stick
       Z or space  cross    X  circle     C  square  V  triangle
       Q  L1    E  R1    1  L2    3  R2   Enter  start  Backspace  select

   Verdite (--controls verdite), the keyboard layout of Verdite, the KF2/KF3 ports:
       W / Up        d-pad up (forward)       S / Down     d-pad down (back)
       Left / Right  d-pad left / right       A / D        L1 / R1 (side steps)
       Space         square (attack)          F            cross
       Q             triangle                 Tab          circle
       Enter         start                    Right Shift  select
       Escape        capture / release the mouse
   Mouse, captured, while the player is in control: moving turns and looks; left square, right
   triangle, middle cross (the mouse bindings of the table). Otherwise (menus, pause, dialogue): left
   cross, right circle, middle cross (the menu mouse), the wheel up / down.
   Outside play, too, A / D (the keys bound to L1 / R1) press d-pad left / right and Left / Right (the
   keys bound to d-pad left / right) press L1 / R1 (port_controls_menu_side_keys, on by default): A / D
   then move left and right in the menus as W / S move up and down (the equipment screen's items, a
   list's pages, the options' values, the King's Map), and the arrows do what L1 / R1 do there (turn
   the weapon on the equipment screen, zoom the King's Map). A key held as play starts or stops does
   nothing until it is let go. Not while a pad script plays or one is recorded.

   In both, with the separate run mod on (--separate-run, the Mods page), Left Shift and the
   controller's left stick press run while held, and the action button (cross; F in Verdite) only
   uses things. Off, Run is not used and the action button runs, as on the PS2.

   In both, twin-stick controls (port/include/port/twin_stick.h, on by default) make the left stick
   (W A S D in the PS2 layout) walk and step sideways and the right stick (I J K L) turn and look.

   In both, a controller's buttons are as the PS2 pad's (A cross, B circle, X square, Y triangle, the
   shoulders and triggers L1 R1 L2 R2), F2 / F4 take and load a quick save (port/platform/quicksave.c),
   F5 / F7 save and load the quick slot's save state, and F3 shows or hides the frame-rate counter.

   Mouse look turns the player in Player_Move, where the game adds the pad's turning (port_mouse_look):
   each movement is applied once, so it neither coasts nor builds speed. Capture is manual (Escape),
   as in Verdite; losing the window's focus releases it. A small mouse in the corner shows the change.
   A pad script (--input) turns all of this off, so scripted runs stay the same. */
#include <math.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include "port/controls.h"
#include "port/debug.h"
#include "port/host.h"
#include "port/mouse_lead.h"
#include "port/overlay.h"
#include "port/platform.h"
#include "port/present_vk.h"
#include "port/savestate.h"
#include "port/settings.h"

_Static_assert(ACTION_COUNT <= 64, "PortAction must fit in uint64_t");

#ifdef KF4_HAVE_SDL
#include <SDL.h>
#ifdef _WIN32
#include <windows.h>
#include <SDL_system.h>
#include <SDL_syswm.h>
#endif
#endif

#define PI 3.14159265358979323846
#define RADIANS_PER_PIXEL (0.15 * PI / 180.0)
#define MAX_TURN (PI / 2.0)

static struct {
    int layout;
    int captured;
    int focused;
    int blocked;                 /* the overlay is open */
    int unblocked;               /* it has just closed: what is held is ignored until let go */
    int active_device;           /* PORT_INPUT_DEVICE_CONTROLLER or PORT_INPUT_DEVICE_MKB */
    uint32_t motion_window_start;
    int motion_accum;
    double yaw;                  /* mouse movement not yet applied, in radians */
    double pitch;
    uint64_t look_vblank;        /* the vblank of the game's last call, and what it said */
    int look_gameplay;
    int seen_look;
    int previous_gameplay;
    unsigned int previous_buttons;
    unsigned int swallowed;      /* mouse buttons held across a change of mode, ignored until released */
    int previous_side;           /* the side keys were swapped at the last read (port_controls_menu_side_keys) */
    uint64_t swallowed_side;     /* side keys held across that changing, ignored until released */
    uint64_t previous_actions;
    uint64_t swallowed_actions;  /* actions held when the overlay closed */
    int wheel;                   /* wheel movement since the last read: +1 up, -1 down */
    int wheel_x;                 /* horizontal wheel movement since the last read: +1 right, -1 left */
    int gameplay_wheel;          /* wheel movement accumulated during gameplay for camera zoom */
    int menu_wheel;              /* wheel movement accumulated outside gameplay for menu scrolling */
    int intro_skip_latch;        /* non-hotkey/non-modifier key pressed outside play (for intro/credits skip) */
    uint32_t tap_until[16];      /* a short press is held this long, so the game's frame sees it */
    uint32_t wheel_until[2];
    uint32_t wheel_x_until[2];
    uint32_t indicator_time;     /* when the capture last changed (0: never) */
    int indicator_captured;
    double capture_guard_until;  /* wall time until which cursor-warp spikes on capture are dropped */
    int manual_release;          /* Escape released the mouse in play; clicking in play captures it again */
    int run;                     /* Run is held */
    uint32_t dodge_until;        /* Dodge (Space) was pressed in play; held until Player_Move takes it */
    int guard_held;              /* Guard / Parry is held in play */
    uint32_t guard_pressed_until;/* Guard / Parry press edge; latched for parry window tracking */
    uint32_t camera_recenter_until; /* Camera recenter (C / Middle Click / R3) latched during play */
    int listen_action;           /* rebinding: the slot waiting for a press (-1: none) */
    int listen_slot;
    uint32_t listen_until;
    uint32_t listen_done_tick;   /* when a rebind just finished or cancelled, so menus ignore that press */
    PortMenuMouse menu_mouse_state;
    int menu_mouse_inited;
    int last_menu_mx;
    int last_menu_my;
    int last_menu_left;
    int last_menu_right;
    int menu_mouse_moved_latch;
    int menu_mouse_left_pressed_latch;
    int menu_mouse_right_pressed_latch;
    uint64_t menu_mouse_sample_id;
    uint64_t menu_mouse_seen_id;
    uint64_t menu_mouse_moved_id;
    uint64_t menu_mouse_left_id;
    uint64_t menu_mouse_right_id;
} pc;

/* ---- The actions ------------------------------------------------------------------------------ */
static const struct {
    const char *id;
    const char *label;
    unsigned int bit; /* libpad's button (0: a stick or the PC's own) */
} actions[ACTION_COUNT] = {
    [ACTION_UP] = {"up", "D-pad up", 0x0010},
    [ACTION_DOWN] = {"down", "D-pad down", 0x0040},
    [ACTION_LEFT] = {"left", "D-pad left", 0x0080},
    [ACTION_RIGHT] = {"right", "D-pad right", 0x0020},
    [ACTION_CROSS] = {"cross", "Cross (Interact / Confirm)", 0x4000},
    [ACTION_CIRCLE] = {"circle", "Circle (Evade / Cancel)", 0x2000},
    [ACTION_SQUARE] = {"square", "Square (Cast Ring)", 0x8000},
    [ACTION_TRIANGLE] = {"triangle", "Triangle (Strike)", 0x1000},
    [ACTION_L1] = {"l1", "L1", 0x0400},
    [ACTION_R1] = {"r1", "R1", 0x0800},
    [ACTION_L2] = {"l2", "L2", 0x0100},
    [ACTION_R2] = {"r2", "R2", 0x0200},
    [ACTION_L3] = {"l3", "L3 (left stick press)", 0x0002},
    [ACTION_R3] = {"r3", "R3 (right stick press)", 0x0004},
    [ACTION_START] = {"start", "Start", 0x0008},
    [ACTION_SELECT] = {"select", "Select", 0x0001},
    [ACTION_LEFT_STICK_UP] = {"left_stick_up", "Left stick up", 0},
    [ACTION_LEFT_STICK_DOWN] = {"left_stick_down", "Left stick down", 0},
    [ACTION_LEFT_STICK_LEFT] = {"left_stick_left", "Left stick left", 0},
    [ACTION_LEFT_STICK_RIGHT] = {"left_stick_right", "Left stick right", 0},
    [ACTION_RIGHT_STICK_UP] = {"right_stick_up", "Right stick up", 0},
    [ACTION_RIGHT_STICK_DOWN] = {"right_stick_down", "Right stick down", 0},
    [ACTION_RIGHT_STICK_LEFT] = {"right_stick_left", "Right stick left", 0},
    [ACTION_RIGHT_STICK_RIGHT] = {"right_stick_right", "Right stick right", 0},
    [ACTION_RUN] = {"run", "Run (hold)", 0},
    [ACTION_DODGE] = {"dodge", "Dodge", 0},
    [ACTION_GUARD] = {"guard", "Guard / Parry", 0},
    [ACTION_CAPTURE_MOUSE] = {"capture_mouse", "Capture / release the mouse", 0},
    [ACTION_QUICK_SAVE] = {"quick_save", "Save state (debugging, same build)", 0},
    [ACTION_QUICK_LOAD] = {"quick_load", "Load state (debugging, same build)", 0},
    [ACTION_GAME_SAVE] = {"game_quick_save", "Quick save", 0},
    [ACTION_GAME_LOAD] = {"game_quick_load", "Quick load", 0},
    [ACTION_GS_CAPTURE] = {"gs_capture", "GS frame capture (debug)", 0},
    [ACTION_STATE_DUMP] = {"state_dump", "Game state dump (debug)", 0},
    [ACTION_AUDIO_TAIL] = {"audio_tail", "Last 20 s of sound (debug)", 0},
    [ACTION_FLASH_RECORD] = {"flash_record", "Flash recorder: the last pictures (debug)", 0},
    [ACTION_BUG_REPORT] = {"bug_report", "Report a bug (bundle + note)", 0},
    [ACTION_SHOW_FPS] = {"show_fps", "Show / hide the frame rate", 0},
    [ACTION_STATS_PANEL] = {"stats_panel", "Show / hide the stats panel (mod)", 0},
    [ACTION_MAP] = {"map", "Map (the automap mod)", 0},
    [ACTION_WEAPON_SWAP] = {"weapon_swap", "Switch weapons", 0},
    [ACTION_SENS_DOWN] = {"sens_down", "Mouse sensitivity -", 0},
    [ACTION_SENS_UP] = {"sens_up", "Mouse sensitivity +", 0},
    [ACTION_QUICK_SLOT_1] = {"quick_slot_1", "Quick slot 1", 0},
    [ACTION_QUICK_SLOT_2] = {"quick_slot_2", "Quick slot 2", 0},
    [ACTION_QUICK_SLOT_3] = {"quick_slot_3", "Quick slot 3", 0},
    [ACTION_QUICK_SLOT_4] = {"quick_slot_4", "Quick slot 4", 0},
    [ACTION_CAMERA_RECENTER] = {"camera_recenter", "Camera recenter", 0},
};

const char *port_controls_action_label(int action) {
    return action >= 0 && action < ACTION_COUNT ? actions[action].label : "?";
}

const char *port_controls_action_id(int action) {
    return action >= 0 && action < ACTION_COUNT ? actions[action].id : "?";
}

int port_controls_action_used(int layout, int action) {
    if (action == ACTION_CAPTURE_MOUSE || action == ACTION_SENS_DOWN || action == ACTION_SENS_UP) {
        return layout == CONTROLS_VERDITE || layout == CONTROLS_ETERNAL_RING || layout == CONTROLS_CUSTOM || port_controls_mouse_mode();
    }
    if (action == ACTION_RUN || action == ACTION_DODGE || action == ACTION_GUARD ||
        action == ACTION_CAMERA_RECENTER) {
        return 1;
    }
    if (action == ACTION_STATS_PANEL || action == ACTION_MAP || action == ACTION_WEAPON_SWAP ||
        action == ACTION_GAME_SAVE || action == ACTION_GAME_LOAD ||
        (action >= ACTION_QUICK_SLOT_1 && action <= ACTION_QUICK_SLOT_4)) {
        return 0;
    }
    return action >= 0 && action < ACTION_COUNT;
}

int port_controls_action_for_pad_bit(unsigned int bit) {
    int action;

    for (action = 0; action <= ACTION_SELECT; action++) {
        if (actions[action].bit == bit && bit != 0) {
            return action;
        }
    }
    return -1;
}

unsigned int port_controls_action_pad_bit(int action) {
    return action >= 0 && action < ACTION_COUNT ? actions[action].bit : 0;
}

/* ---- The layouts' tables ---------------------------------------------------------------------- */
#ifdef KF4_HAVE_SDL
#define KEY(name) (BINDING_KEY | SDL_SCANCODE_##name)
#define MOUSE(n) (BINDING_MOUSE | (n))
#define PAD(name) (BINDING_PAD | SDL_CONTROLLER_BUTTON_##name)
#define TRIGGER(name) (BINDING_TRIGGER | SDL_CONTROLLER_AXIS_TRIGGER##name)
#else
#define KEY(name) 0
#define MOUSE(n) 0
#define PAD(name) 0
#define TRIGGER(name) 0
#endif

static const int default_bindings[CONTROLS_LAYOUTS][ACTION_COUNT][BINDING_SLOTS] = {
    [CONTROLS_PS2] = {
        [ACTION_UP] = {KEY(W), KEY(UP), PAD(DPAD_UP)},
        [ACTION_DOWN] = {KEY(S), KEY(DOWN), PAD(DPAD_DOWN)},
        [ACTION_LEFT] = {KEY(LEFT), KEY(J), PAD(DPAD_LEFT)},
        [ACTION_RIGHT] = {KEY(RIGHT), KEY(L), PAD(DPAD_RIGHT)},
        [ACTION_CROSS] = {KEY(F), 0, PAD(A)},
        [ACTION_CIRCLE] = {KEY(TAB), 0, PAD(B)},
        [ACTION_SQUARE] = {MOUSE(1), 0, PAD(X)},
        [ACTION_TRIANGLE] = {KEY(Q), 0, PAD(Y)},
        [ACTION_L1] = {KEY(A), 0, PAD(LEFTSHOULDER)},
        [ACTION_R1] = {KEY(D), 0, PAD(RIGHTSHOULDER)},
        [ACTION_L2] = {KEY(K), 0, TRIGGER(LEFT)},
        [ACTION_R2] = {KEY(I), 0, TRIGGER(RIGHT)},
        [ACTION_L3] = {0, 0, PAD(LEFTSTICK)},
        [ACTION_R3] = {0, 0, PAD(RIGHTSTICK)},
        [ACTION_START] = {KEY(ESCAPE), 0, PAD(START)},
        [ACTION_SELECT] = {KEY(BACKSPACE), 0, PAD(BACK)},
        [ACTION_RUN] = {KEY(LSHIFT), 0, 0},
        [ACTION_DODGE] = {KEY(SPACE), 0, PAD(LEFTSTICK)},
        [ACTION_GUARD] = {MOUSE(3), 0, TRIGGER(LEFT)},
        [ACTION_CAPTURE_MOUSE] = {KEY(GRAVE)},
        [ACTION_QUICK_SAVE] = {KEY(F5)},
        [ACTION_QUICK_LOAD] = {KEY(F9)},
        [ACTION_GAME_SAVE] = {0},
        [ACTION_GAME_LOAD] = {0},
        [ACTION_GS_CAPTURE] = {0},
        [ACTION_STATE_DUMP] = {0},
        [ACTION_AUDIO_TAIL] = {0},
        [ACTION_FLASH_RECORD] = {KEY(SCROLLLOCK)},
        [ACTION_BUG_REPORT] = {KEY(F12)},
        [ACTION_SHOW_FPS] = {0},
        [ACTION_STATS_PANEL] = {0},
        [ACTION_MAP] = {KEY(M)},
        [ACTION_WEAPON_SWAP] = {KEY(R), 0, PAD(RIGHTSTICK)},
        [ACTION_SENS_DOWN] = {KEY(LEFTBRACKET), KEY(MINUS)},
        [ACTION_SENS_UP] = {KEY(RIGHTBRACKET), KEY(EQUALS)},
        [ACTION_QUICK_SLOT_1] = {KEY(1), 0, 0},
        [ACTION_QUICK_SLOT_2] = {KEY(2), 0, 0},
        [ACTION_QUICK_SLOT_3] = {KEY(3), 0, 0},
        [ACTION_QUICK_SLOT_4] = {KEY(4), 0, 0},
        [ACTION_CAMERA_RECENTER] = {KEY(C), 0, PAD(RIGHTSTICK)},
    },
    [CONTROLS_VERDITE] = {
        [ACTION_UP] = {KEY(W), KEY(UP), PAD(DPAD_UP)},
        [ACTION_DOWN] = {KEY(S), KEY(DOWN), PAD(DPAD_DOWN)},
        [ACTION_LEFT] = {KEY(LEFT), 0, PAD(DPAD_LEFT)},
        [ACTION_RIGHT] = {KEY(RIGHT), 0, PAD(DPAD_RIGHT)},
        [ACTION_CROSS] = {KEY(F), MOUSE(2), PAD(A)},
        [ACTION_CIRCLE] = {KEY(TAB), 0, PAD(B)},
        [ACTION_SQUARE] = {KEY(C), MOUSE(1), PAD(X)},
        [ACTION_TRIANGLE] = {KEY(Q), MOUSE(2), PAD(Y)},
        [ACTION_L1] = {KEY(A), 0, PAD(LEFTSHOULDER)},
        [ACTION_R1] = {KEY(D), 0, PAD(RIGHTSHOULDER)},
        [ACTION_L2] = {0, 0, TRIGGER(LEFT)},
        [ACTION_R2] = {0, 0, TRIGGER(RIGHT)},
        [ACTION_L3] = {0, 0, PAD(LEFTSTICK)},
        [ACTION_R3] = {0, 0, PAD(RIGHTSTICK)},
        [ACTION_START] = {KEY(ESCAPE), 0, PAD(START)},
        [ACTION_SELECT] = {KEY(RSHIFT), 0, PAD(BACK)},
        [ACTION_RUN] = {KEY(LSHIFT), 0, 0},
        [ACTION_DODGE] = {KEY(SPACE), 0, PAD(LEFTSTICK)},
        [ACTION_GUARD] = {MOUSE(3), 0, PAD(RIGHTSTICK)},
        [ACTION_CAPTURE_MOUSE] = {KEY(GRAVE)},
        [ACTION_QUICK_SAVE] = {KEY(F5)},
        [ACTION_QUICK_LOAD] = {KEY(F9)},
        [ACTION_GAME_SAVE] = {0},
        [ACTION_GAME_LOAD] = {0},
        [ACTION_GS_CAPTURE] = {0},
        [ACTION_STATE_DUMP] = {0},
        [ACTION_AUDIO_TAIL] = {0},
        [ACTION_FLASH_RECORD] = {KEY(SCROLLLOCK)},
        [ACTION_BUG_REPORT] = {KEY(F12)},
        [ACTION_SHOW_FPS] = {0},
        [ACTION_STATS_PANEL] = {0},
        [ACTION_MAP] = {KEY(M)},
        [ACTION_WEAPON_SWAP] = {KEY(R), 0, PAD(RIGHTSTICK)},
        [ACTION_SENS_DOWN] = {KEY(LEFTBRACKET), KEY(MINUS)},
        [ACTION_SENS_UP] = {KEY(RIGHTBRACKET), KEY(EQUALS)},
        [ACTION_QUICK_SLOT_1] = {KEY(1), 0, 0},
        [ACTION_QUICK_SLOT_2] = {KEY(2), 0, 0},
        [ACTION_QUICK_SLOT_3] = {KEY(3), 0, 0},
        [ACTION_QUICK_SLOT_4] = {KEY(4), 0, 0},
        [ACTION_CAMERA_RECENTER] = {KEY(C), 0, PAD(RIGHTSTICK)},
    },
    [CONTROLS_ETERNAL_RING] = {
        [ACTION_UP] = {KEY(W), KEY(UP), PAD(DPAD_UP)},
        [ACTION_DOWN] = {KEY(S), KEY(DOWN), PAD(DPAD_DOWN)},
        [ACTION_LEFT] = {KEY(LEFT), 0, PAD(DPAD_LEFT)},
        [ACTION_RIGHT] = {KEY(RIGHT), 0, PAD(DPAD_RIGHT)},
        [ACTION_CROSS] = {KEY(E), KEY(RETURN), PAD(A)},
        [ACTION_CIRCLE] = {KEY(F), KEY(TAB), PAD(B)},
        [ACTION_SQUARE] = {MOUSE(1), KEY(K), PAD(X)},
        [ACTION_TRIANGLE] = {MOUSE(3), KEY(SPACE), PAD(Y)},
        [ACTION_L1] = {KEY(A), 0, PAD(LEFTSHOULDER)},
        [ACTION_R1] = {KEY(D), 0, PAD(RIGHTSHOULDER)},
        [ACTION_L2] = {KEY(R), 0, TRIGGER(LEFT)},
        [ACTION_R2] = {KEY(Q), 0, TRIGGER(RIGHT)},
        [ACTION_L3] = {0, 0, PAD(LEFTSTICK)},
        [ACTION_R3] = {0, 0, PAD(RIGHTSTICK)},
        [ACTION_START] = {KEY(ESCAPE), 0, PAD(START)},
        [ACTION_SELECT] = {KEY(M), KEY(BACKSPACE), PAD(BACK)},
        [ACTION_LEFT_STICK_UP] = {KEY(W), 0, 0},
        [ACTION_LEFT_STICK_DOWN] = {KEY(S), 0, 0},
        [ACTION_LEFT_STICK_LEFT] = {KEY(A), 0, 0},
        [ACTION_LEFT_STICK_RIGHT] = {KEY(D), 0, 0},
        [ACTION_RIGHT_STICK_UP] = {0, 0, 0},
        [ACTION_RIGHT_STICK_DOWN] = {0, 0, 0},
        [ACTION_RIGHT_STICK_LEFT] = {0, 0, 0},
        [ACTION_RIGHT_STICK_RIGHT] = {0, 0, 0},
        [ACTION_RUN] = {KEY(LSHIFT), 0, 0},
        [ACTION_DODGE] = {KEY(LCTRL), 0, PAD(LEFTSTICK)},
        [ACTION_GUARD] = {KEY(LALT), 0, 0},
        [ACTION_CAPTURE_MOUSE] = {KEY(GRAVE), KEY(F10), 0},
        [ACTION_QUICK_SAVE] = {KEY(F5)},
        [ACTION_QUICK_LOAD] = {KEY(F9)},
        [ACTION_GAME_SAVE] = {0},
        [ACTION_GAME_LOAD] = {0},
        [ACTION_GS_CAPTURE] = {0},
        [ACTION_STATE_DUMP] = {0},
        [ACTION_AUDIO_TAIL] = {0},
        [ACTION_FLASH_RECORD] = {KEY(SCROLLLOCK)},
        [ACTION_BUG_REPORT] = {KEY(F12)},
        [ACTION_SHOW_FPS] = {0},
        [ACTION_STATS_PANEL] = {0},
        [ACTION_MAP] = {KEY(M)},
        [ACTION_WEAPON_SWAP] = {KEY(R), 0, PAD(RIGHTSTICK)},
        [ACTION_SENS_DOWN] = {KEY(LEFTBRACKET), KEY(MINUS)},
        [ACTION_SENS_UP] = {KEY(RIGHTBRACKET), KEY(EQUALS)},
        [ACTION_QUICK_SLOT_1] = {KEY(1), 0, 0},
        [ACTION_QUICK_SLOT_2] = {KEY(2), 0, 0},
        [ACTION_QUICK_SLOT_3] = {KEY(3), 0, 0},
        [ACTION_QUICK_SLOT_4] = {KEY(4), 0, 0},
        [ACTION_CAMERA_RECENTER] = {KEY(C), MOUSE(2), PAD(RIGHTSTICK)},
    },
    [CONTROLS_CUSTOM] = {
        [ACTION_UP] = {KEY(W), KEY(UP), PAD(DPAD_UP)},
        [ACTION_DOWN] = {KEY(S), KEY(DOWN), PAD(DPAD_DOWN)},
        [ACTION_LEFT] = {KEY(LEFT), 0, PAD(DPAD_LEFT)},
        [ACTION_RIGHT] = {KEY(RIGHT), 0, PAD(DPAD_RIGHT)},
        [ACTION_CROSS] = {KEY(E), KEY(RETURN), PAD(A)},
        [ACTION_CIRCLE] = {KEY(F), KEY(TAB), PAD(B)},
        [ACTION_SQUARE] = {MOUSE(1), KEY(K), PAD(X)},
        [ACTION_TRIANGLE] = {MOUSE(3), KEY(SPACE), PAD(Y)},
        [ACTION_L1] = {KEY(A), 0, PAD(LEFTSHOULDER)},
        [ACTION_R1] = {KEY(D), 0, PAD(RIGHTSHOULDER)},
        [ACTION_L2] = {KEY(R), 0, TRIGGER(LEFT)},
        [ACTION_R2] = {KEY(Q), 0, TRIGGER(RIGHT)},
        [ACTION_L3] = {0, 0, PAD(LEFTSTICK)},
        [ACTION_R3] = {0, 0, PAD(RIGHTSTICK)},
        [ACTION_START] = {KEY(ESCAPE), 0, PAD(START)},
        [ACTION_SELECT] = {KEY(M), KEY(BACKSPACE), PAD(BACK)},
        [ACTION_LEFT_STICK_UP] = {KEY(W), 0, 0},
        [ACTION_LEFT_STICK_DOWN] = {KEY(S), 0, 0},
        [ACTION_LEFT_STICK_LEFT] = {KEY(A), 0, 0},
        [ACTION_LEFT_STICK_RIGHT] = {KEY(D), 0, 0},
        [ACTION_RIGHT_STICK_UP] = {0, 0, 0},
        [ACTION_RIGHT_STICK_DOWN] = {0, 0, 0},
        [ACTION_RIGHT_STICK_LEFT] = {0, 0, 0},
        [ACTION_RIGHT_STICK_RIGHT] = {0, 0, 0},
        [ACTION_RUN] = {KEY(LSHIFT), 0, 0},
        [ACTION_DODGE] = {KEY(LCTRL), 0, PAD(LEFTSTICK)},
        [ACTION_GUARD] = {KEY(LALT), 0, 0},
        [ACTION_CAPTURE_MOUSE] = {KEY(GRAVE), KEY(F10), 0},
        [ACTION_QUICK_SAVE] = {KEY(F5)},
        [ACTION_QUICK_LOAD] = {KEY(F9)},
        [ACTION_FLASH_RECORD] = {KEY(SCROLLLOCK)},
        [ACTION_BUG_REPORT] = {KEY(F12)},
        [ACTION_MAP] = {KEY(M)},
        [ACTION_WEAPON_SWAP] = {KEY(R), 0, PAD(RIGHTSTICK)},
        [ACTION_SENS_DOWN] = {KEY(LEFTBRACKET), KEY(MINUS)},
        [ACTION_SENS_UP] = {KEY(RIGHTBRACKET), KEY(EQUALS)},
        [ACTION_QUICK_SLOT_1] = {KEY(1), 0, 0},
        [ACTION_QUICK_SLOT_2] = {KEY(2), 0, 0},
        [ACTION_QUICK_SLOT_3] = {KEY(3), 0, 0},
        [ACTION_QUICK_SLOT_4] = {KEY(4), 0, 0},
        [ACTION_CAMERA_RECENTER] = {KEY(C), MOUSE(2), PAD(RIGHTSTICK)},
    },
};
/* Verdite's mouse outside play: left cross, right circle, middle cross */
static const int default_menu_mouse[3] = {ACTION_CROSS, ACTION_CIRCLE, ACTION_CROSS};

/* The tables in use: the defaults until settings.json (port/overlay/settings.c) or the overlay changes
   them, which may be before port_controls_init */
static int tables_ready;
static int bindings[CONTROLS_LAYOUTS][ACTION_COUNT][BINDING_SLOTS];
static int menu_mouse[3];
static int menu_side_keys;
static double sensitivity;
static int invert_x;
static int invert_y;
static int mouse_lead = 1; /* instant mouse look (port/include/port/mouse_lead.h) */
static int mouse_mode = 1; /* camera mouse look + classic M+KB controls */
static int classic_mode = 0; /* 0: Modern when on controller (default); 1: Classic 1:1 PS2 controller */
static int custom_mode = 0;  /* 1: Custom manual bindings bypassing Smart Filter */
static int detected_pad_style = PORT_PAD_STYLE_XBOX;
static int detected_pad_connected = 0;

static void reset_layout(int layout) {
    memcpy(bindings[layout], default_bindings[layout], sizeof(bindings[layout]));
    memcpy(menu_mouse, default_menu_mouse, sizeof(menu_mouse));
    menu_side_keys = 1;
    sensitivity = 0.5;
    invert_x = 0;
    invert_y = 0;
}

static void tables_init(void) {
    int layout;

    if (tables_ready) {
        return;
    }
    for (layout = 0; layout < CONTROLS_LAYOUTS; layout++) {
        reset_layout(layout);
    }
    tables_ready = 1;
}

void port_controls_reset(int layout) {
    tables_init();
    if (layout >= 0 && layout < CONTROLS_LAYOUTS) {
        reset_layout(layout);
    }
}

int port_controls_binding(int layout, int action, int slot) {
    if (layout < 0 || layout >= CONTROLS_LAYOUTS || action < 0 || action >= ACTION_COUNT || slot < 0 ||
        slot >= BINDING_SLOTS) {
        return BINDING_NONE;
    }
    tables_init();
    return bindings[layout][action][slot];
}

void port_controls_bind(int layout, int action, int slot, int binding) {
    if (layout < 0 || layout >= CONTROLS_LAYOUTS || action < 0 || action >= ACTION_COUNT || slot < 0 ||
        slot >= BINDING_SLOTS) {
        return;
    }
    tables_init();
    bindings[layout][action][slot] = binding;
}

void port_controls_bind_unique(int layout, int action, int slot, int binding) {
    int other_action;
    int other_slot;

    if (layout < 0 || layout >= CONTROLS_LAYOUTS || action < 0 || action >= ACTION_COUNT || slot < 0 ||
        slot >= BINDING_SLOTS) {
        return;
    }
    tables_init();
    if (binding != BINDING_NONE && action <= ACTION_RIGHT_STICK_RIGHT) {
        for (other_action = 0; other_action <= ACTION_RIGHT_STICK_RIGHT; other_action++) {
            for (other_slot = 0; other_slot < BINDING_SLOTS; other_slot++) {
                if ((other_action != action || other_slot != slot) &&
                    bindings[layout][other_action][other_slot] == binding) {
                    bindings[layout][other_action][other_slot] = BINDING_NONE;
                }
            }
        }
    }
    if (binding != BINDING_NONE && action >= ACTION_QUICK_SLOT_1 && action <= ACTION_QUICK_SLOT_4) {
        for (other_action = ACTION_QUICK_SLOT_1; other_action <= ACTION_QUICK_SLOT_4; other_action++) {
            for (other_slot = 0; other_slot < BINDING_SLOTS; other_slot++) {
                if ((other_action != action || other_slot != slot) &&
                    bindings[layout][other_action][other_slot] == binding) {
                    bindings[layout][other_action][other_slot] = BINDING_NONE;
                }
            }
        }
    }
    if (binding != BINDING_NONE && (action == ACTION_GAME_SAVE || action == ACTION_GAME_LOAD)) {
        int other = (action == ACTION_GAME_SAVE) ? ACTION_GAME_LOAD : ACTION_GAME_SAVE;
        for (other_slot = 0; other_slot < BINDING_SLOTS; other_slot++) {
            if (bindings[layout][other][other_slot] == binding) {
                bindings[layout][other][other_slot] = BINDING_NONE;
            }
        }
    }
    bindings[layout][action][slot] = binding;
}

int port_controls_is_default(int layout, int action) {
    tables_init();
    return memcmp(bindings[layout][action], default_bindings[layout][action], sizeof(bindings[layout][action])) == 0;
}

int port_controls_menu_mouse(int button) {
    tables_init();
    return button >= 0 && button < 3 ? menu_mouse[button] : -1;
}

void port_controls_set_menu_mouse(int button, int action) {
    tables_init();
    if (button >= 0 && button < 3) {
        menu_mouse[button] = action;
    }
}

int port_controls_menu_side_keys(void) {
    tables_init();
    return menu_side_keys;
}

void port_controls_set_menu_side_keys(int on) {
    tables_init();
    menu_side_keys = on != 0;
}

double port_controls_mouse_sensitivity(void) {
    tables_init();
    return sensitivity;
}

int port_controls_mouse_invert(void) {
    tables_init();
    return invert_y;
}

int port_controls_invert_x(void) {
    tables_init();
    return invert_x;
}

static char controls_msg[128];

const char *port_controls_message(void) {
    return controls_msg;
}

void port_controls_set_mouse(double new_sensitivity, int new_invert_y) {
    tables_init();
    sensitivity = new_sensitivity < 0.05 ? 0.05 : new_sensitivity > 10.0 ? 10.0 : new_sensitivity;
    invert_y = new_invert_y != 0;
}

void port_controls_set_invert_x(int new_invert_x) {
    tables_init();
    invert_x = new_invert_x != 0;
}

void port_controls_step_mouse_sensitivity(int dir) {
    double s = port_controls_mouse_sensitivity();
    double step;

    if (dir == 0) {
        s = 0.5;
    } else {
        if ((dir > 0 && s < 0.50) || (dir < 0 && s <= 0.50)) {
            step = 0.05;
        } else if ((dir > 0 && s < 2.00) || (dir < 0 && s <= 2.00)) {
            step = 0.10;
        } else {
            step = 0.25;
        }
        s = (int)((s + (dir > 0 ? step : -step)) * 20.0 + 0.5) / 20.0;
    }
    port_controls_set_mouse(s, port_controls_mouse_invert());
    port_settings_changed();
    snprintf(controls_msg, sizeof(controls_msg), "Mouse sensitivity: %.2fx   ([ / ] or - / = to adjust)",
             port_controls_mouse_sensitivity());
    port_overlay_notify_controls();
}

int port_controls_mouse_lead(void) {
    return mouse_lead;
}

void port_controls_set_mouse_lead(int on) {
    mouse_lead = on != 0;
}

/* The mouse motion not yet spent, as the next port_mouse_look will give it, to instant mouse look (nothing
   while it is off: then nothing is spent there either, and no picture is turned) */
static double held_turn(double turn) {
    return turn < -MAX_TURN ? -MAX_TURN : turn > MAX_TURN ? MAX_TURN : turn;
}

/* A reading's time in vblanks: now, as the pictures' tags reckon it (the vblank's number before its times are known) */
static double reading_time(void) {
    double at = port_video_vblanks_at(port_wall_seconds());
    double vb = (double)port_vblank_count();

    if (at < 0) {
        return vb;
    }
    if (at > vb + 0.999) {
        at = vb + 0.999;
    }
    return at;
}

static void lead_waiting(void) {
    MouseTurn waiting = {0, 0};

    if (mouse_lead) {
        waiting.yaw_rad = held_turn(pc.yaw);
        waiting.pitch_rad = held_turn(pc.pitch);
    }
    port_mouse_lead_waiting(waiting, reading_time());
}

/* KF4_DIAG_SPIN=RAD_S (developers): a steady turn of RAD_S radians a second added in play as the mouse's motion
   would be, with any layout and with a pad script (--input), to test a fast spin of the mouse without one (the
   pictures between's cuts, the world at the screen's edge: port/include/port/interp_camera.h, past_band.h). 0: off */
static double diag_spin_rad_s(void) {
    static int read;
    static double rad_s;

    if (!read) {
        const char *e = getenv("KF4_DIAG_SPIN");

        rad_s = e != NULL ? atof(e) : 0.0;
        read = 1;
    }
    return rad_s;
}

/* (KF4_DIAG_SPIN) the spin's turn since the last call added to what is waiting, by the time the readings go by
   (reading_time: as a mouse read then would have moved); 1 when it is on */
static int diag_spin_add(void) {
    static double last_v = -1;
    double rad_s = diag_spin_rad_s(), now_v;

    if (rad_s == 0.0) {
        return 0;
    }
    now_v = reading_time();
    if (last_v >= 0 && now_v > last_v && now_v - last_v < 8) {
        pc.yaw += rad_s * (now_v - last_v) * (1001.0 / 60000.0);
    }
    last_v = now_v;
    return 1;
}

/* ---- Layouts ---------------------------------------------------------------------------------- */
static const char *const layout_names[CONTROLS_LAYOUTS] = {"ps2", "verdite", "eternal_ring", "custom"};

const char *port_controls_layout_name(int layout) {
    return layout >= 0 && layout < CONTROLS_LAYOUTS ? layout_names[layout] : "?";
}

int port_controls_layout_from_name(const char *name) {
    int i;

    for (i = 0; name != NULL && i < CONTROLS_LAYOUTS; i++) {
        if (strcmp(name, layout_names[i]) == 0) {
            return i;
        }
    }
    return -1;
}

static void set_captured(int captured);

void port_controls_init(const char *layout) {
    memset(&pc, 0, sizeof(pc));
    pc.focused = 1;
    pc.listen_action = -1;
    pc.active_device = PORT_INPUT_DEVICE_MKB;
    tables_init();
    pc.layout = layout == NULL ? CONTROLS_ETERNAL_RING : port_controls_layout_from_name(layout);
    if (pc.layout < 0) {
        PORT_FATAL("--controls: \"%s\" is not a layout (ps2, verdite, eternal_ring, custom)", layout);
    }
}

int port_controls_layout(void) {
    return pc.layout;
}

void port_controls_set_layout(int layout) {
    if (layout < 0 || layout >= CONTROLS_LAYOUTS || layout == pc.layout) {
        return;
    }
    set_captured(0);
    pc.layout = layout;
}

int port_controls_verdite(void) {
    return pc.layout == CONTROLS_VERDITE && port_options.input == NULL;
}

int port_controls_mouse_mode(void) {
    tables_init();
    return mouse_mode;
}

void port_controls_set_mouse_mode(int on) {
    tables_init();
    mouse_mode = on != 0;
    pc.manual_release = 0;
    if (!mouse_mode && pc.layout != CONTROLS_VERDITE) {
        set_captured(0);
    }
}

int port_controls_mouse_active(void) {
    tables_init();
    return (mouse_mode || pc.layout == CONTROLS_VERDITE) &&
           pc.active_device == PORT_INPUT_DEVICE_MKB &&
           port_options.input == NULL && port_options.record_input == NULL;
}

int port_controls_classic_mode(void) {
    return classic_mode;
}

void port_controls_set_classic_mode(int on) {
    classic_mode = on != 0;
}

int port_controls_custom_mode(void) {
    return custom_mode;
}

void port_controls_set_custom_mode(int on) {
    custom_mode = on != 0;
    if (custom_mode && pc.layout != CONTROLS_CUSTOM) {
        pc.layout = CONTROLS_CUSTOM;
    } else if (!custom_mode && pc.layout == CONTROLS_CUSTOM) {
        pc.layout = CONTROLS_ETERNAL_RING;
    }
}

int port_controls_active_device(void) {
    return pc.active_device;
}

void port_controls_set_initial_device(int has_controller) {
    pc.active_device = has_controller ? PORT_INPUT_DEVICE_CONTROLLER : PORT_INPUT_DEVICE_MKB;
    pc.motion_accum = 0;
    pc.motion_window_start = 0;
    if (pc.active_device == PORT_INPUT_DEVICE_CONTROLLER) {
        set_captured(0);
        pc.indicator_time = 0;
    }
}

int port_controls_active_mode(void) {
    if (custom_mode) {
        return PORT_CTRL_MODE_CUSTOM;
    }
    if (pc.active_device == PORT_INPUT_DEVICE_CONTROLLER) {
        return classic_mode ? PORT_CTRL_MODE_CLASSIC : PORT_CTRL_MODE_MODERN;
    }
    return PORT_CTRL_MODE_MKB;
}

const char *port_controls_active_mode_name(void) {
    switch (port_controls_active_mode()) {
    case PORT_CTRL_MODE_CUSTOM:
        return "Custom";
    case PORT_CTRL_MODE_CLASSIC:
        return "Classic";
    case PORT_CTRL_MODE_MODERN:
        return "Modern";
    default:
        return "MKB";
    }
}

int port_controls_is_classic(void) {
    return port_controls_active_mode() == PORT_CTRL_MODE_CLASSIC;
}

int port_controls_is_modern(void) {
    return port_controls_active_mode() == PORT_CTRL_MODE_MODERN;
}

/* The player was in control at the game's last frame (tolerates brief 3-8 vblank hitches without releasing mouse) */
static int in_gameplay(void) {
    return pc.seen_look && pc.look_gameplay && port_vblank_count() - pc.look_vblank <= 8;
}

int port_controls_mouse_captured(void) {
    return pc.captured;
}

int port_controls_in_gameplay(void) {
    return in_gameplay();
}

void port_controls_keep_gameplay(void) {
    if (pc.seen_look && pc.look_gameplay) {
        pc.look_vblank = port_vblank_count();
    }
}

int port_mouse_look(int gameplay, float *yaw, float *pitch) {
    double y;
    double p;

    *yaw = *pitch = 0.0f;
    if (port_options.input == NULL && port_options.record_input == NULL) {
        pc.seen_look = 1;
        pc.look_vblank = port_vblank_count();
        pc.look_gameplay = gameplay;
    }
    if ((!port_controls_mouse_active() && diag_spin_rad_s() == 0.0) || port_options.record_input != NULL) {
        MouseTurn none = {0, 0};

        port_mouse_lead_waiting(none, reading_time()); /* (no mouse look: nothing ahead) */
        return 0;
    }
    if (!gameplay || (!pc.captured && diag_spin_rad_s() == 0.0)) {
        pc.yaw = pc.pitch = 0.0;
        lead_waiting();
        return 0;
    }
    diag_spin_add();
    y = held_turn(pc.yaw);
    p = held_turn(pc.pitch);
    pc.yaw = pc.pitch = 0.0;
    if (y == 0.0 && p == 0.0) {
        return 0;
    }
    if (mouse_lead) {
        MouseTurn spent = {y, p};

        port_mouse_lead_spent(spent); /* (out of what waited: the hand is where it was) */
    } else {
        lead_waiting();
    }
    *yaw = (float)y;
    *pitch = (float)p;
    return 1;
}

/* Running is Run's with the mod on and Run bound, and no pad script playing or recorded */
unsigned int port_controls_run_held(unsigned int held, unsigned int action_bit) {
    int slot;

    if (port_options.input != NULL || port_options.record_input != NULL || port_controls_is_classic()) {
        return held;
    }
    if (!port_options.separate_run) {
        return pc.run ? (held | action_bit) : held;
    }
    for (slot = 0; slot < BINDING_SLOTS; slot++) {
        if (port_controls_binding(pc.layout, ACTION_RUN, slot) != BINDING_NONE) {
            return pc.run ? held | action_bit : held & ~action_bit;
        }
    }
    return held;
}

#ifndef KF4_HAVE_SDL
int port_controls_take_dodge(void) {
    return 0;
}

int port_controls_guard_held(void) {
    return 0;
}

int port_controls_guard_pressed(void) {
    return 0;
}

int port_controls_take_camera_recenter(void) {
    return 0;
}

int port_controls_take_gameplay_wheel(void) {
    return 0;
}

int port_controls_pad_style(void) {
    return PORT_PAD_STYLE_XBOX;
}

int port_controls_pad_connected(void) {
    return 0;
}

static void set_captured(int captured) {
    (void)captured;
}

void port_controls_binding_label(int binding, char *out, size_t size) {
    (void)binding;
    snprintf(out, size, "-");
}

void port_controls_binding_text(int binding, char *out, size_t size) {
    (void)binding;
    snprintf(out, size, "none");
}

int port_controls_binding_parse(const char *text, int *binding) {
    (void)text;
    *binding = BINDING_NONE;
    return 0;
}

void port_controls_listen(int action, int slot) {
    (void)action;
    (void)slot;
}

int port_controls_listening(int *action, int *slot) {
    (void)action;
    (void)slot;
    return 0;
}

void port_controls_listen_cancel(void) {
}

int port_controls_recently_listened(void) {
    return 0;
}

void port_controls_block(int blocked) {
    (void)blocked;
}

void port_controls_sample_mouse(void) {
}

void port_controls_consume_wheel(void) {
}

int port_controls_menu_mouse_state(PortMenuMouse *out) {
    if (out != NULL) {
        memset(out, 0, sizeof(*out));
    }
    return 0;
}

void port_controls_menu_mouse_end_frame(void) {
}

void port_controls_suppress_menu_cross(void) {
}

int port_controls_take_intro_skip_key(void) {
    return 0;
}

int port_controls_take_menu_wheel(void) {
    return 0;
}
#else
#define B_UP 0x0010u
#define B_DOWN 0x0040u
#define B_LEFT 0x0080u
#define B_RIGHT 0x0020u
#define B_SELECT 0x0001u
#define B_START 0x0008u
#define B_TRIANGLE 0x1000u
#define B_CIRCLE 0x2000u
#define B_CROSS 0x4000u
#define B_SQUARE 0x8000u
#define TAP_BUTTONS (B_SELECT | B_START | B_TRIANGLE | B_CIRCLE | B_CROSS | B_SQUARE)
#define TAP_MS 100u
#define LISTEN_MS 5000u
#define TRIGGER_DOWN 16384

/* ---- Names ------------------------------------------------------------------------------------ */
static const char *const mouse_ids[6] = {"", "left", "middle", "right", "x1", "x2"};
static const char *const mouse_labels[6] = {"", "Mouse left", "Mouse middle", "Mouse right", "Mouse 4", "Mouse 5"};

/* the PlayStation's name next to the controller's own, as SDL lays the buttons out (Xbox's) */
static const char *pad_label(int button) {
    switch (button) {
    case SDL_CONTROLLER_BUTTON_A: return "Pad A";
    case SDL_CONTROLLER_BUTTON_B: return "Pad B";
    case SDL_CONTROLLER_BUTTON_X: return "Pad X";
    case SDL_CONTROLLER_BUTTON_Y: return "Pad Y";
    case SDL_CONTROLLER_BUTTON_BACK: return "Pad Back";
    case SDL_CONTROLLER_BUTTON_GUIDE: return "Pad Guide";
    case SDL_CONTROLLER_BUTTON_START: return "Pad Start";
    case SDL_CONTROLLER_BUTTON_LEFTSTICK: return "Pad left stick";
    case SDL_CONTROLLER_BUTTON_RIGHTSTICK: return "Pad right stick";
    case SDL_CONTROLLER_BUTTON_LEFTSHOULDER: return "Pad LB";
    case SDL_CONTROLLER_BUTTON_RIGHTSHOULDER: return "Pad RB";
    case SDL_CONTROLLER_BUTTON_DPAD_UP: return "Pad up";
    case SDL_CONTROLLER_BUTTON_DPAD_DOWN: return "Pad down";
    case SDL_CONTROLLER_BUTTON_DPAD_LEFT: return "Pad left";
    case SDL_CONTROLLER_BUTTON_DPAD_RIGHT: return "Pad right";
    default: return NULL;
    }
}

void port_controls_binding_label(int binding, char *out, size_t size) {
    int code = BINDING_CODE(binding);
    const char *name;

    switch (BINDING_KIND(binding)) {
    case BINDING_KEY:
        name = SDL_GetScancodeName((SDL_Scancode)code);
        snprintf(out, size, "%s", name && *name ? name : "?");
        return;
    case BINDING_MOUSE:
        snprintf(out, size, "%s", code >= 1 && code <= 5 ? mouse_labels[code] : "Mouse ?");
        return;
    case BINDING_PAD:
        name = pad_label(code);
        if (name == NULL) {
            name = SDL_GameControllerGetStringForButton((SDL_GameControllerButton)code);
            snprintf(out, size, "Pad %s", name ? name : "?");
        } else {
            snprintf(out, size, "%s", name);
        }
        return;
    case BINDING_TRIGGER:
        snprintf(out, size, "%s", code == SDL_CONTROLLER_AXIS_TRIGGERLEFT ? "Pad LT" : "Pad RT");
        return;
    default:
        snprintf(out, size, "-");
        return;
    }
}

void port_controls_binding_text(int binding, char *out, size_t size) {
    int code = BINDING_CODE(binding);
    const char *name = NULL;

    switch (BINDING_KIND(binding)) {
    case BINDING_KEY:
        name = SDL_GetScancodeName((SDL_Scancode)code);
        snprintf(out, size, "key:%s", name ? name : "");
        return;
    case BINDING_MOUSE:
        snprintf(out, size, "mouse:%s", code >= 1 && code <= 5 ? mouse_ids[code] : "");
        return;
    case BINDING_PAD:
        name = SDL_GameControllerGetStringForButton((SDL_GameControllerButton)code);
        snprintf(out, size, "pad:%s", name ? name : "");
        return;
    case BINDING_TRIGGER:
        name = SDL_GameControllerGetStringForAxis((SDL_GameControllerAxis)code);
        snprintf(out, size, "trigger:%s", name ? name : "");
        return;
    default:
        snprintf(out, size, "none");
        return;
    }
}

int port_controls_binding_parse(const char *text, int *binding) {
    int i;

    *binding = BINDING_NONE;
    if (strcmp(text, "none") == 0) {
        return 1;
    }
    if (strncmp(text, "key:", 4) == 0) {
        SDL_Scancode key = SDL_GetScancodeFromName(text + 4);

        if (key == SDL_SCANCODE_UNKNOWN) {
            return 0;
        }
        *binding = BINDING_KEY | (int)key;
        return 1;
    }
    if (strncmp(text, "mouse:", 6) == 0) {
        for (i = 1; i <= 5; i++) {
            if (strcmp(text + 6, mouse_ids[i]) == 0) {
                *binding = BINDING_MOUSE | i;
                return 1;
            }
        }
        return 0;
    }
    if (strncmp(text, "pad:", 4) == 0) {
        SDL_GameControllerButton button = SDL_GameControllerGetButtonFromString(text + 4);

        if (button == SDL_CONTROLLER_BUTTON_INVALID) {
            return 0;
        }
        *binding = BINDING_PAD | (int)button;
        return 1;
    }
    if (strncmp(text, "trigger:", 8) == 0) {
        SDL_GameControllerAxis axis = SDL_GameControllerGetAxisFromString(text + 8);

        if (axis != SDL_CONTROLLER_AXIS_TRIGGERLEFT && axis != SDL_CONTROLLER_AXIS_TRIGGERRIGHT) {
            return 0;
        }
        *binding = BINDING_TRIGGER | (int)axis;
        return 1;
    }
    return 0;
}

/* ---- Rebinding -------------------------------------------------------------------------------- */
void port_controls_listen(int action, int slot) {
    if (action < 0 || action >= ACTION_COUNT || slot < 0 || slot >= BINDING_SLOTS) {
        return;
    }
    pc.listen_action = action;
    pc.listen_slot = slot;
    pc.listen_until = SDL_GetTicks() + LISTEN_MS;
}

int port_controls_listening(int *action, int *slot) {
    if (pc.listen_action >= 0 && (int32_t)(pc.listen_until - SDL_GetTicks()) <= 0) {
        pc.listen_action = -1;
    }
    if (pc.listen_action < 0) {
        return 0;
    }
    if (action) {
        *action = pc.listen_action;
    }
    if (slot) {
        *slot = pc.listen_slot;
    }
    return 1;
}

void port_controls_listen_cancel(void) {
    pc.listen_action = -1;
}

int port_controls_recently_listened(void) {
    return pc.listen_done_tick != 0 && (int32_t)(SDL_GetTicks() - pc.listen_done_tick) < 180;
}

static void listened(int binding) {
    port_controls_bind_unique(pc.layout, pc.listen_action, pc.listen_slot, binding);
    pc.listen_action = -1;
    pc.listen_done_tick = SDL_GetTicks() | 1u;
    port_settings_changed();
}

/* While a slot waits: the keyboard, the mouse and the controller go to it, not to the overlay. The
   releases still reach the overlay, which saw the presses before. */
static int listen_event(const SDL_Event *event) {
    int pad_slot = pc.listen_slot == BINDING_PAD_SLOT;

    if (!port_controls_listening(NULL, NULL)) {
        return 0;
    }
    switch (event->type) {
    case SDL_KEYDOWN:
        if (event->key.repeat) {
            return 1;
        }
        if (event->key.keysym.scancode == SDL_SCANCODE_F1 ||
            (event->key.keysym.scancode == SDL_SCANCODE_ESCAPE &&
             pc.listen_action != ACTION_START &&
             pc.listen_action != ACTION_CAPTURE_MOUSE)) {
            pc.listen_action = -1;
            pc.listen_done_tick = SDL_GetTicks() | 1u;
        } else if (event->key.keysym.scancode == SDL_SCANCODE_DELETE ||
                   event->key.keysym.scancode == SDL_SCANCODE_BACKSPACE) {
            listened(BINDING_NONE);
        } else if (!pad_slot) {
            listened(BINDING_KEY | event->key.keysym.scancode);
        }
        return 1;
    case SDL_MOUSEBUTTONDOWN:
        if (!pad_slot && event->button.button >= 1 && event->button.button <= 5) {
            listened(BINDING_MOUSE | event->button.button);
        }
        return 1;
    case SDL_CONTROLLERBUTTONDOWN:
        if (pad_slot) {
            listened(BINDING_PAD | event->cbutton.button);
        }
        return 1;
    case SDL_CONTROLLERAXISMOTION:
        if (pad_slot && event->caxis.value > TRIGGER_DOWN &&
            (event->caxis.axis == SDL_CONTROLLER_AXIS_TRIGGERLEFT ||
             event->caxis.axis == SDL_CONTROLLER_AXIS_TRIGGERRIGHT)) {
            listened(BINDING_TRIGGER | event->caxis.axis);
        }
        return 1;
    case SDL_TEXTINPUT:
    case SDL_MOUSEWHEEL:
        return 1;
    default:
        return 0;
    }
}

/* ---- Reading ---------------------------------------------------------------------------------- */
static SDL_Window *capture_window(void) {
    SDL_Window *win = (SDL_Window *)port_video_window();

    if (win != NULL) {
        return win;
    }
    win = SDL_GetKeyboardFocus();
    if (win != NULL) {
        return win;
    }
    return SDL_GetMouseFocus();
}

#ifdef _WIN32
static struct {
    int hook_installed;
    int active;
    int armed;
    int have_pos;
    double x, y;
    double last_move_x_s, last_move_y_s;
    int retreating_x, retreating_y;
    double edge_last_s;
    double hold_x_s, hold_y_s;
} win_abs;

static double clamp_double(double v, double lo, double hi) {
    return v < lo ? lo : v > hi ? hi : v;
}

static void win32_monitor_rect(RECT *out) {
    SDL_Window *win = capture_window();
    SDL_SysWMinfo wm;

    if (win != NULL) {
        SDL_VERSION(&wm.version);
        if (SDL_GetWindowWMInfo(win, &wm) && wm.subsystem == SDL_SYSWM_WINDOWS && wm.info.win.window != NULL) {
            HMONITOR mon = MonitorFromWindow(wm.info.win.window, MONITOR_DEFAULTTONEAREST);
            MONITORINFO mi;

            memset(&mi, 0, sizeof(mi));
            mi.cbSize = sizeof(mi);
            if (mon != NULL && GetMonitorInfoW(mon, &mi) &&
                mi.rcMonitor.right > mi.rcMonitor.left && mi.rcMonitor.bottom > mi.rcMonitor.top) {
                *out = mi.rcMonitor;
                return;
            }
        }
    }
    {
        int w = GetSystemMetrics(SM_CXSCREEN);
        int h = GetSystemMetrics(SM_CYSCREEN);

        out->left = 0;
        out->top = 0;
        out->right = w > 1 ? w : 1;
        out->bottom = h > 1 ? h : 1;
    }
}

static void SDLCALL win32_message_hook(void *userdata, void *hWnd, unsigned int message, Uint64 wParam, Sint64 lParam) {
    RAWINPUT raw;
    UINT size = sizeof(raw);
    const RAWMOUSE *rm;

    (void)userdata;
    (void)hWnd;
    (void)wParam;
    if (message != WM_INPUT) {
        return;
    }
    if (GetRawInputData((HRAWINPUT)(intptr_t)lParam, RID_INPUT, &raw, &size, sizeof(RAWINPUTHEADER)) == (UINT)-1 ||
        raw.header.dwType != RIM_TYPEMOUSE) {
        return;
    }
    rm = &raw.data.mouse;
    if ((rm->usFlags & MOUSE_MOVE_ABSOLUTE) != 0) {
        int vdesk = (rm->usFlags & MOUSE_VIRTUAL_DESKTOP) != 0;
        int vx = vdesk ? GetSystemMetrics(SM_XVIRTUALSCREEN) : 0;
        int vy = vdesk ? GetSystemMetrics(SM_YVIRTUALSCREEN) : 0;
        int vw = GetSystemMetrics(vdesk ? SM_CXVIRTUALSCREEN : SM_CXSCREEN);
        int vh = GetSystemMetrics(vdesk ? SM_CYVIRTUALSCREEN : SM_CYSCREEN);
        double sx;
        double sy;
        RECT rc;
        double mid_x;
        double mid_y;
        double now = port_wall_seconds();

        if (vw < 2) {
            vw = 2;
        }
        if (vh < 2) {
            vh = 2;
        }
        sx = (double)vx + ((double)rm->lLastX * (double)(vw - 1)) / 65535.0;
        sy = (double)vy + ((double)rm->lLastY * (double)(vh - 1)) / 65535.0;
        win_abs.active = 1;
        if (pc.captured) {
            win_abs.armed = 1;
        }
        win32_monitor_rect(&rc);
        mid_x = 0.5 * ((double)rc.left + (double)(rc.right - 1));
        mid_y = 0.5 * ((double)rc.top + (double)(rc.bottom - 1));
        if (win_abs.have_pos) {
            double ddx = sx - win_abs.x;
            double ddy = sy - win_abs.y;

            if (ddx != 0.0) {
                win_abs.last_move_x_s = now;
                win_abs.retreating_x = (sx >= mid_x) ? (ddx < 0.0) : (ddx > 0.0);
                if (win_abs.retreating_x) {
                    win_abs.hold_x_s = 0.0;
                }
            }
            if (ddy != 0.0) {
                win_abs.last_move_y_s = now;
                win_abs.retreating_y = (sy >= mid_y) ? (ddy < 0.0) : (ddy > 0.0);
                if (win_abs.retreating_y) {
                    win_abs.hold_y_s = 0.0;
                }
            }
        } else {
            win_abs.last_move_x_s = now;
            win_abs.last_move_y_s = now;
        }
        win_abs.x = sx;
        win_abs.y = sy;
        win_abs.have_pos = 1;
    } else if (rm->lLastX != 0 || rm->lLastY != 0) {
        win_abs.active = 0;
        win_abs.armed = 0;
        win_abs.hold_x_s = 0.0;
        win_abs.hold_y_s = 0.0;
    }
}

static int abs_edge_turn_enabled(void) {
    static int enabled = -1;

    if (enabled < 0) {
        const char *e = getenv("KF4_ABS_EDGE_TURN");
        enabled = e != NULL && strcmp(e, "1") == 0;
    }
    return enabled;
}

static void ensure_win32_hook(void) {
    if (!abs_edge_turn_enabled()) {
        return;
    }
    if (!win_abs.hook_installed) {
        SDL_SetWindowsMessageHook(win32_message_hook, NULL);
        win_abs.hook_installed = 1;
    }
}

static void win_abs_reset_capture(void) {
    win_abs.armed = 0;
    win_abs.have_pos = 0;
    win_abs.retreating_x = 0;
    win_abs.retreating_y = 0;
    win_abs.edge_last_s = 0.0;
    win_abs.hold_x_s = 0.0;
    win_abs.hold_y_s = 0.0;
}

static void win_abs_clear_edge_clock(void) {
    win_abs.edge_last_s = 0.0;
    win_abs.hold_x_s = 0.0;
    win_abs.hold_y_s = 0.0;
}

static int apply_absolute_edge_turn(double now) {
    RECT rc;
    int mon_w;
    int mon_h;
    double edge_x;
    double edge_y;
    double sens_scale;
    double dt;
    double dist_left;
    double dist_right;
    double dist_top;
    double dist_bottom;
    int dir_x = 0;
    int dir_y = 0;
    double dist_x = 0.0;
    double dist_y = 0.0;
    int moved = 0;

    if (!abs_edge_turn_enabled()) {
        return 0;
    }
    if (!win_abs.active || !win_abs.armed || !win_abs.have_pos) {
        win_abs.edge_last_s = now;
        win_abs.hold_x_s = 0.0;
        win_abs.hold_y_s = 0.0;
        return 0;
    }
    if (win_abs.edge_last_s == 0.0) {
        win_abs.edge_last_s = now;
        return 0;
    }
    dt = now - win_abs.edge_last_s;
    win_abs.edge_last_s = now;
    if (dt <= 0.0) {
        return 0;
    }
    if (dt > 0.05) {
        dt = 0.05;
    }
    win32_monitor_rect(&rc);
    mon_w = (int)(rc.right - rc.left);
    mon_h = (int)(rc.bottom - rc.top);
    if (mon_w < 64 || mon_h < 64) {
        return 0;
    }
    edge_x = clamp_double((double)mon_w * 0.015, 14.0, 36.0);
    edge_y = clamp_double((double)mon_h * 0.012, 10.0, 24.0);
    sens_scale = clamp_double(sensitivity / 0.5, 0.35, 3.0);

    dist_left = win_abs.x - (double)rc.left;
    dist_right = (double)(rc.right - 1) - win_abs.x;
    if (dist_left <= edge_x) {
        dir_x = -1;
        dist_x = dist_left < 0.0 ? 0.0 : dist_left;
    } else if (dist_right <= edge_x) {
        dir_x = 1;
        dist_x = dist_right < 0.0 ? 0.0 : dist_right;
    }
    if (dir_x != 0 && !win_abs.retreating_x &&
        (dist_x <= 4.0 || (now - win_abs.last_move_x_s) >= 0.035)) {
        double ramp;
        double depth;

        win_abs.hold_x_s += dt;
        ramp = clamp_double(win_abs.hold_x_s / 0.06, 0.25, 1.0);
        depth = clamp_double((edge_x - dist_x) / edge_x, 0.35, 1.0);
        pc.yaw += (double)(invert_x ? -dir_x : dir_x) * 2.4 * sens_scale * ramp * depth * dt;
        moved = 1;
    } else {
        win_abs.hold_x_s = 0.0;
    }

    dist_top = win_abs.y - (double)rc.top;
    dist_bottom = (double)(rc.bottom - 1) - win_abs.y;
    if (dist_top <= edge_y) {
        dir_y = -1;
        dist_y = dist_top < 0.0 ? 0.0 : dist_top;
    } else if (dist_bottom <= edge_y) {
        dir_y = 1;
        dist_y = dist_bottom < 0.0 ? 0.0 : dist_bottom;
    }
    if (dir_y != 0 && !win_abs.retreating_y &&
        (dist_y <= 4.0 || (now - win_abs.last_move_y_s) >= 0.035)) {
        double ramp;
        double depth;

        win_abs.hold_y_s += dt;
        ramp = clamp_double(win_abs.hold_y_s / 0.06, 0.25, 1.0);
        depth = clamp_double((edge_y - dist_y) / edge_y, 0.35, 1.0);
        pc.pitch += (double)(invert_y ? dir_y : -dir_y) * 1.4 * sens_scale * ramp * depth * dt;
        moved = 1;
    } else {
        win_abs.hold_y_s = 0.0;
    }
    return moved;
}
#else
static void ensure_win32_hook(void) {
}

static void win_abs_reset_capture(void) {
}

static void win_abs_clear_edge_clock(void) {
}

static int apply_absolute_edge_turn(double now) {
    (void)now;
    return 0;
}
#endif

static void flush_relative_mouse(void) {
    SDL_PumpEvents();
    SDL_GetRelativeMouseState(NULL, NULL);
    pc.capture_guard_until = port_wall_seconds() + 0.03;
}

static int is_capture_warp_spike(double now, int dx, int dy) {
    return now < pc.capture_guard_until && (abs(dx) > 250 || abs(dy) > 250);
}

static void apply_capture_state(int captured) {
    SDL_Window *win = capture_window();

    if (captured) {
        ensure_win32_hook();
        if (win != NULL) {
#if SDL_VERSION_ATLEAST(2, 0, 16)
            SDL_SetWindowMouseGrab(win, SDL_TRUE);
#else
            SDL_SetWindowGrab(win, SDL_TRUE);
#endif
        }
        if (SDL_SetRelativeMouseMode(SDL_TRUE) != 0) {
            SDL_SetHint(SDL_HINT_MOUSE_RELATIVE_MODE_WARP, "1");
            SDL_SetRelativeMouseMode(SDL_TRUE);
        }
        SDL_ShowCursor(SDL_DISABLE);
    } else {
        SDL_SetRelativeMouseMode(SDL_FALSE);
        if (win != NULL) {
#if SDL_VERSION_ATLEAST(2, 0, 16)
            SDL_SetWindowMouseGrab(win, SDL_FALSE);
#else
            SDL_SetWindowGrab(win, SDL_FALSE);
#endif
        }
        SDL_ShowCursor(SDL_ENABLE);
        SDL_SetCursor(SDL_GetDefaultCursor());
    }
}

static void set_captured(int captured) {
    if (captured == pc.captured) {
        return;
    }
    pc.captured = captured;
    pc.yaw = pc.pitch = 0.0;
    lead_waiting();
    win_abs_reset_capture();
    apply_capture_state(captured);
    if (captured) {
        flush_relative_mouse();
    } else {
        SDL_GetRelativeMouseState(NULL, NULL); /* motion before the change is dropped */
    }
    pc.indicator_time = SDL_GetTicks() | 1u;
    pc.indicator_captured = captured;
}

void port_controls_block(int blocked) {
    if (blocked && !pc.blocked) {
        set_captured(0);
    }
    if (!blocked && pc.blocked) {
        pc.unblocked = 1;
    }
    pc.blocked = blocked;
}

static int is_hotkey_scancode(SDL_Scancode sc) {
    int code = (int)sc;
    if ((code >= SDL_SCANCODE_F1 && code <= SDL_SCANCODE_F12) ||
        (code >= SDL_SCANCODE_PRINTSCREEN && code <= SDL_SCANCODE_PAUSE) ||
        (code >= SDL_SCANCODE_F13 && code <= SDL_SCANCODE_F24) ||
        code == SDL_SCANCODE_LALT || code == SDL_SCANCODE_LGUI ||
        code == SDL_SCANCODE_RALT || code == SDL_SCANCODE_RGUI) {
        return 1;
    }
    return 0;
}

static int is_pc_hotkey_action(int action) {
    return (action >= ACTION_QUICK_SAVE && action <= ACTION_STATS_PANEL) ||
           action == ACTION_SENS_DOWN || action == ACTION_SENS_UP;
}

static void switch_active_device(int device) {
    if (device == pc.active_device) {
        return;
    }
    pc.active_device = device;
    pc.motion_accum = 0;
    pc.motion_window_start = 0;
    if (device == PORT_INPUT_DEVICE_CONTROLLER) {
        set_captured(0);
        pc.indicator_time = 0;
        pc.yaw = pc.pitch = 0.0;
        pc.dodge_until = 0;
        pc.guard_held = 0;
        pc.guard_pressed_until = 0;
        pc.camera_recenter_until = 0;
        pc.gameplay_wheel = 0;
        lead_waiting();
    }
}

static int controller_wants_switch(SDL_GameController *controller) {
    int b;
    float lx, ly, rx, ry, lt, rt;
    float stick_thresh = fmaxf(port_settings.deadzone + 0.12f, 0.30f);

    if (controller == NULL) {
        return 0;
    }
    for (b = 0; b < SDL_CONTROLLER_BUTTON_MAX; b++) {
        if (SDL_GameControllerGetButton(controller, (SDL_GameControllerButton)b)) {
            return 1;
        }
    }
    lt = (float)SDL_GameControllerGetAxis(controller, SDL_CONTROLLER_AXIS_TRIGGERLEFT) / 32767.0f;
    rt = (float)SDL_GameControllerGetAxis(controller, SDL_CONTROLLER_AXIS_TRIGGERRIGHT) / 32767.0f;
    if (lt >= 0.30f || rt >= 0.30f) {
        return 1;
    }
    lx = (float)SDL_GameControllerGetAxis(controller, SDL_CONTROLLER_AXIS_LEFTX) / 32767.0f;
    ly = (float)SDL_GameControllerGetAxis(controller, SDL_CONTROLLER_AXIS_LEFTY) / 32767.0f;
    rx = (float)SDL_GameControllerGetAxis(controller, SDL_CONTROLLER_AXIS_RIGHTX) / 32767.0f;
    ry = (float)SDL_GameControllerGetAxis(controller, SDL_CONTROLLER_AXIS_RIGHTY) / 32767.0f;
    return hypotf(lx, ly) >= stick_thresh || hypotf(rx, ry) >= stick_thresh;
}

int port_controls_event(const void *sdl_event) {
    const SDL_Event *event = sdl_event;

    if (listen_event(event)) {
        return 1;
    }
    if (event->type == SDL_WINDOWEVENT) {
        SDL_Window *main_win = (SDL_Window *)port_video_window();
        if (main_win == NULL || event->window.windowID == SDL_GetWindowID(main_win)) {
            if (event->window.event == SDL_WINDOWEVENT_FOCUS_LOST) {
                pc.focused = 0;
                set_captured(0);
            } else if (event->window.event == SDL_WINDOWEVENT_FOCUS_GAINED) {
                pc.focused = 1;
                if (pc.captured && !pc.blocked) {
                    apply_capture_state(1);
                    flush_relative_mouse();
                }
            } else if (event->window.event == SDL_WINDOWEVENT_RESTORED ||
                       event->window.event == SDL_WINDOWEVENT_RESIZED ||
                       event->window.event == SDL_WINDOWEVENT_SIZE_CHANGED) {
                if (pc.captured && pc.focused && !pc.blocked) {
                    apply_capture_state(1);
                    flush_relative_mouse();
                }
            }
        }
    }
    if (port_options.input == NULL && port_options.record_input == NULL && !pc.blocked) {
        if (event->type == SDL_CONTROLLERBUTTONDOWN) {
            switch_active_device(PORT_INPUT_DEVICE_CONTROLLER);
        } else if (event->type == SDL_CONTROLLERAXISMOTION) {
            float norm = (float)event->caxis.value / 32767.0f;
            int ax = event->caxis.axis;
            if (ax == SDL_CONTROLLER_AXIS_TRIGGERLEFT || ax == SDL_CONTROLLER_AXIS_TRIGGERRIGHT) {
                if (norm >= 0.30f) {
                    switch_active_device(PORT_INPUT_DEVICE_CONTROLLER);
                }
            } else if (fabsf(norm) >= fmaxf(port_settings.deadzone + 0.12f, 0.30f)) {
                switch_active_device(PORT_INPUT_DEVICE_CONTROLLER);
            }
        } else if (pc.focused) {
            if (event->type == SDL_KEYDOWN && !event->key.repeat) {
                const int sc = (int)event->key.keysym.scancode;
                const int is_mod = (sc >= SDL_SCANCODE_LCTRL && sc <= SDL_SCANCODE_RGUI);
                if (!is_hotkey_scancode(event->key.keysym.scancode)) {
                    switch_active_device(PORT_INPUT_DEVICE_MKB);
                }
                if (!is_mod && !is_hotkey_scancode(event->key.keysym.scancode) && !in_gameplay()) {
                    pc.intro_skip_latch = 1;
                }
            } else if (event->type == SDL_MOUSEBUTTONDOWN) {
                switch_active_device(PORT_INPUT_DEVICE_MKB);
            } else if (event->type == SDL_MOUSEWHEEL) {
                int wy = event->wheel.y > 0 ? 1 : event->wheel.y < 0 ? -1 : 0;
                switch_active_device(PORT_INPUT_DEVICE_MKB);
                pc.wheel += wy;
                pc.wheel_x += event->wheel.x > 0 ? 1 : event->wheel.x < 0 ? -1 : 0;
                if (!in_gameplay()) {
                    pc.menu_wheel += wy;
                }
            } else if (event->type == SDL_MOUSEMOTION) {
                int mag = abs(event->motion.xrel) + abs(event->motion.yrel);
                if (mag >= 4) {
                    switch_active_device(PORT_INPUT_DEVICE_MKB);
                } else if (mag > 0) {
                    uint32_t now_ms = SDL_GetTicks();
                    if (pc.motion_window_start == 0 || (now_ms - pc.motion_window_start) > 250u) {
                        pc.motion_window_start = now_ms;
                        pc.motion_accum = mag;
                    } else {
                        pc.motion_accum += mag;
                    }
                    if (pc.motion_accum >= 8) {
                        switch_active_device(PORT_INPUT_DEVICE_MKB);
                    }
                }
            }
        }
    }
    return 0;
}

void port_controls_consume_wheel(void) {
    pc.wheel = 0;
    pc.wheel_x = 0;
    pc.gameplay_wheel = 0;
    pc.menu_wheel = 0;
    pc.wheel_until[0] = 0;
    pc.wheel_until[1] = 0;
    pc.wheel_x_until[0] = 0;
    pc.wheel_x_until[1] = 0;
}

static int binding_down(int binding, const Uint8 *keys, unsigned int mouse, SDL_GameController *controller) {
    int code = BINDING_CODE(binding);

    switch (BINDING_KIND(binding)) {
    case BINDING_KEY:
        return pc.focused && code < SDL_NUM_SCANCODES && keys[code];
    case BINDING_MOUSE:
        return (mouse >> code & 1u) != 0;
    case BINDING_PAD:
        return controller != NULL && SDL_GameControllerGetButton(controller, (SDL_GameControllerButton)code);
    case BINDING_TRIGGER:
        return controller != NULL && SDL_GameControllerGetAxis(controller, (SDL_GameControllerAxis)code) > TRIGGER_DOWN;
    default:
        return 0;
    }
}

/* a stick from two actions: 0x00 or 0xFF along each axis held, 0x80 otherwise */
static int action_axis(uint64_t held, int low, int high) {
    int l = (held >> low & 1u) != 0;
    int h = (held >> high & 1u) != 0;

    return l && !h ? 0x00 : h && !l ? 0xFF : 0x80;
}

#define SIDE_ACTIONS \
    ((uint64_t)1 << ACTION_LEFT | (uint64_t)1 << ACTION_RIGHT | (uint64_t)1 << ACTION_L1 | (uint64_t)1 << ACTION_R1)

/* Verdite outside play (port_controls_menu_side_keys): the keys' L1 / R1 become d-pad left / right and
   their d-pad left / right L1 / R1. A side key held when that changes does nothing until it is let go,
   so a side step held as the menu opens does not move its cursor. */
static void side_keys(uint64_t *held_keys, int outside_play) {
    int side = outside_play && menu_side_keys && port_options.input == NULL && port_options.record_input == NULL;
    uint64_t held = *held_keys;

    if (side != pc.previous_side) {
        pc.swallowed_side = held & SIDE_ACTIONS;
        pc.previous_side = side;
    }
    pc.swallowed_side &= held;
    held &= ~pc.swallowed_side;
    if (side) {
        uint64_t moved = held & ~SIDE_ACTIONS;

        moved |= (held >> ACTION_L1 & 1u) << ACTION_LEFT | (held >> ACTION_R1 & 1u) << ACTION_RIGHT;
        moved |= (held >> ACTION_LEFT & 1u) << ACTION_L1 | (held >> ACTION_RIGHT & 1u) << ACTION_R1;
        held = moved;
    }
    *held_keys = held;
}

#define SAMPLE_EVERY_S 0.0005 /* the mouse read between vblanks no more often than this */

void port_controls_sample_mouse(void) {
    static double next_s;
    double now;
    int dx = 0, dy = 0;
    int edge_moved = 0;

    if (diag_spin_rad_s() != 0.0) {
        if (mouse_lead && in_gameplay() && diag_spin_add()) {
            lead_waiting();
        }
        return;
    }
    if (!port_controls_mouse_active() || port_options.headless || !mouse_lead ||
        pc.blocked || !pc.captured || !in_gameplay()) {
        return;
    }
    now = port_wall_seconds();
    if (now < next_s) {
        return;
    }
    next_s = now + SAMPLE_EVERY_S;
    SDL_PumpEvents(); /* (the other events wait in SDL's queue for libpad's poll at the vblank) */
    SDL_GetRelativeMouseState(&dx, &dy);
    if (is_capture_warp_spike(now, dx, dy)) {
        dx = 0;
        dy = 0;
    }
    edge_moved = apply_absolute_edge_turn(now);
    if (dx == 0 && dy == 0 && !edge_moved) {
        return;
    }
    pc.yaw += (invert_x ? -dx : dx) * RADIANS_PER_PIXEL * sensitivity;
    pc.pitch += (invert_y ? dy : -dy) * RADIANS_PER_PIXEL * sensitivity;
    lead_waiting();
}

static int contains_ci(const char *hay, const char *needle) {
    size_t i, nlen;

    if (hay == NULL || needle == NULL || *needle == '\0') {
        return 0;
    }
    nlen = strlen(needle);
    for (; *hay != '\0'; hay++) {
        for (i = 0; i < nlen && hay[i] != '\0'; i++) {
            char a = hay[i];
            char b = needle[i];
            if (a >= 'A' && a <= 'Z') {
                a = (char)(a + ('a' - 'A'));
            }
            if (b >= 'A' && b <= 'Z') {
                b = (char)(b + ('a' - 'A'));
            }
            if (a != b) {
                break;
            }
        }
        if (i == nlen) {
            return 1;
        }
    }
    return 0;
}

static void update_detected_pad(SDL_GameController *controller) {
    static SDL_GameController *last_ctrl = NULL;
    SDL_GameControllerType ctype;
    Uint16 vendor;
    const char *name;

    if (controller == NULL) {
        last_ctrl = NULL;
        detected_pad_connected = 0;
        detected_pad_style = PORT_PAD_STYLE_XBOX;
        return;
    }
    detected_pad_connected = 1;
    if (controller == last_ctrl) {
        return;
    }
    last_ctrl = controller;
    ctype = SDL_GameControllerGetType(controller);
    if (ctype == SDL_CONTROLLER_TYPE_PS3 || ctype == SDL_CONTROLLER_TYPE_PS4 ||
        ctype == SDL_CONTROLLER_TYPE_PS5) {
        detected_pad_style = PORT_PAD_STYLE_PLAYSTATION;
        return;
    }
    vendor = SDL_GameControllerGetVendor(controller);
    if (vendor == 0x054Cu) {
        detected_pad_style = PORT_PAD_STYLE_PLAYSTATION;
        return;
    }
    name = SDL_GameControllerName(controller);
    if (contains_ci(name, "playstation") || contains_ci(name, "dualshock") ||
        contains_ci(name, "dualsense") || contains_ci(name, "ps3") ||
        contains_ci(name, "ps4") || contains_ci(name, "ps5") ||
        contains_ci(name, "wireless controller")) {
        detected_pad_style = PORT_PAD_STYLE_PLAYSTATION;
        return;
    }
    detected_pad_style = PORT_PAD_STYLE_XBOX;
}

static void update_menu_mouse(int active, unsigned int swallowed_mask) {
    int win_w = 0, win_h = 0;
    int fx = 0, fy = 0, fw = 0, fh = 0;
    int mx = 0, my = 0;
    Uint32 mb;
    float u, v, gs_x, ps2_x, ps2_y;
    int moved, left_down, right_down, left_pressed, right_pressed;

    if (!active) {
        memset(&pc.menu_mouse_state, 0, sizeof(pc.menu_mouse_state));
        pc.menu_mouse_inited = 0;
        pc.last_menu_left = 0;
        pc.last_menu_right = 0;
        pc.menu_mouse_moved_latch = 0;
        pc.menu_mouse_left_pressed_latch = 0;
        pc.menu_mouse_right_pressed_latch = 0;
        pc.menu_mouse_moved_id = 0;
        pc.menu_mouse_left_id = 0;
        pc.menu_mouse_right_id = 0;
        return;
    }
    if (!port_video_window_size(&win_w, &win_h)) {
        pc.menu_mouse_state.valid = 0;
        return;
    }
    port_video_fit(win_w, win_h, &fx, &fy, &fw, &fh);
    if (fw <= 0 || fh <= 0) {
        pc.menu_mouse_state.valid = 0;
        return;
    }
    mb = SDL_GetMouseState(&mx, &my);
    u = (float)(mx - fx) / (float)fw;
    v = (float)(my - fy) / (float)fh;
    gs_x = u * 640.0f;
    ps2_x = port_widescreen() ? (320.0f + (gs_x - 320.0f) * (4.0f / 3.0f)) : gs_x;
    ps2_y = v * 448.0f;

    moved = pc.menu_mouse_inited ? (mx != pc.last_menu_mx || my != pc.last_menu_my) : 0;
    left_down = ((mb & SDL_BUTTON(SDL_BUTTON_LEFT)) != 0) && !(swallowed_mask & (1u << SDL_BUTTON_LEFT));
    right_down = ((mb & SDL_BUTTON(SDL_BUTTON_RIGHT)) != 0) && !(swallowed_mask & (1u << SDL_BUTTON_RIGHT));
    left_pressed = left_down && !pc.last_menu_left;
    right_pressed = right_down && !pc.last_menu_right;

    pc.menu_mouse_inited = 1;
    pc.last_menu_mx = mx;
    pc.last_menu_my = my;
    pc.last_menu_left = left_down;
    pc.last_menu_right = right_down;

    ++pc.menu_mouse_sample_id;
    if (moved) {
        pc.menu_mouse_moved_latch = 1;
        pc.menu_mouse_moved_id = pc.menu_mouse_sample_id;
    }
    if (left_pressed) {
        pc.menu_mouse_left_pressed_latch = 1;
        pc.menu_mouse_left_id = pc.menu_mouse_sample_id;
    }
    if (right_pressed) {
        pc.menu_mouse_right_pressed_latch = 1;
        pc.menu_mouse_right_id = pc.menu_mouse_sample_id;
    }

    pc.menu_mouse_state.x = ps2_x;
    pc.menu_mouse_state.y = ps2_y;
    pc.menu_mouse_state.valid = (u >= -0.02f && u <= 1.02f && v >= -0.02f && v <= 1.02f) ? 1 : 0;
    pc.menu_mouse_state.left_down = left_down;
}

/* Once a vblank: the keyboard, mouse and controller into libpad's buttons and the sticks' keys */
void port_controls_read(unsigned int *buttons, int axis[4], void *sdl_controller) {
    SDL_GameController *controller = sdl_controller;
    const Uint8 *keys = SDL_GetKeyboardState(NULL);
    int mouse_active = port_controls_mouse_active();
    int menu_mouse_active = port_options.input == NULL && port_options.record_input == NULL;
    uint32_t now = SDL_GetTicks();
    unsigned int pressed = 0;     /* from the keyboard and mouse */
    unsigned int pad = 0;         /* from the controller */
    unsigned int mouse = 0;       /* bit n: SDL's mouse button n */
    unsigned int menu = 0;        /* mouse outside play */
    uint64_t held_keys = 0;       /* actions, from the keyboard and mouse */
    uint64_t held_pad = 0;        /* actions, from the controller */
    uint64_t held;
    uint64_t edges;
    Uint32 state;
    int dx = 0;
    int dy = 0;
    int was_captured;
    int gameplay = in_gameplay();
    int action;
    int slot;
    int bit;

    update_detected_pad(controller);
    if (controller != NULL && port_options.input == NULL && port_options.record_input == NULL && !pc.blocked &&
        controller_wants_switch(controller)) {
        switch_active_device(PORT_INPUT_DEVICE_CONTROLLER);
    }
    mouse_active = port_controls_mouse_active();
    menu_mouse_active = port_options.input == NULL && port_options.record_input == NULL;

    was_captured = pc.captured && SDL_GetRelativeMouseMode();
    state = SDL_GetRelativeMouseState(&dx, &dy);
    if (!was_captured) {
        dx = 0;
        dy = 0;
    }
    if (pc.blocked) {
        update_menu_mouse(0, 0);
        win_abs_clear_edge_clock();
        pc.wheel = 0;
        pc.wheel_x = 0;
        pc.gameplay_wheel = 0;
        pc.previous_buttons = 0;
        pc.run = 0;
        pc.guard_held = 0;
        return;
    }
    if (pc.focused) {
        for (bit = 1; bit <= 5; bit++) {
            if (state & SDL_BUTTON(bit)) {
                mouse |= 1u << bit;
            }
        }
    }
    /* what was held when the overlay closed does nothing until it is let go */
    if (pc.unblocked) {
        pc.swallowed |= mouse;
    }
    if (menu_mouse_active) {
        /* Auto-capture when entering gameplay; release when leaving gameplay for menus/events
           (without triggering the manual-toggle corner indicator, which disables kf4-between for 1.66s) */
        if (mouse_active && gameplay && !pc.previous_gameplay && pc.focused && !pc.manual_release) {
            set_captured(1);
            pc.indicator_time = 0;
            dx = 0;
            dy = 0;
        } else if ((!gameplay || !mouse_active) && pc.captured) {
            set_captured(0);
            pc.indicator_time = 0;
        }
        /* a button held when the mode changes does nothing until it is let go: a menu's confirmation
           does not become an attack */
        if (gameplay != pc.previous_gameplay) {
            pc.swallowed = mouse;
        }
    }
    pc.swallowed &= mouse;
    update_menu_mouse(menu_mouse_active && !gameplay && pc.focused && !pc.captured, pc.swallowed);
    mouse &= ~pc.swallowed;
    if (menu_mouse_active && !gameplay) {
        static const int menu_buttons[3] = {SDL_BUTTON_LEFT, SDL_BUTTON_RIGHT, SDL_BUTTON_MIDDLE};

        for (bit = 0; bit < 3; bit++) {
            if ((mouse >> menu_buttons[bit] & 1u) && menu_mouse[bit] >= 0) {
                menu |= actions[menu_mouse[bit]].bit;
            }
        }
        if (mouse & (1u << SDL_BUTTON_X1)) {
            menu |= B_LEFT;
        }
        if (mouse & (1u << SDL_BUTTON_X2)) {
            menu |= B_RIGHT;
        }
        /* the table's mouse buttons press in play, with the mouse captured */
        mouse = 0;
    } else if (mouse_active && gameplay && !pc.captured) {
        /* Clicking in the window during gameplay re-captures the mouse */
        if (pc.focused && (mouse & (1u << SDL_BUTTON_LEFT))) {
            pc.manual_release = 0;
            set_captured(1);
            pc.swallowed |= mouse;
            dx = 0;
            dy = 0;
        }
        mouse = 0;
    }

    for (action = 0; action < ACTION_COUNT; action++) {
        int allow_kb = custom_mode || (pc.active_device == PORT_INPUT_DEVICE_MKB) || is_pc_hotkey_action(action);
        int allow_pad = custom_mode || (pc.active_device == PORT_INPUT_DEVICE_CONTROLLER);

        for (slot = 0; slot < BINDING_SLOTS; slot++) {
            int binding = bindings[pc.layout][action][slot];
            int is_pad_binding = BINDING_KIND(binding) >= BINDING_PAD;

            if (is_pad_binding && !allow_pad) {
                continue;
            }
            if (!is_pad_binding && !allow_kb) {
                continue;
            }
            if (binding_down(binding, keys, mouse, controller)) {
                if (is_pad_binding) {
                    held_pad |= (uint64_t)1 << action;
                } else {
                    held_keys |= (uint64_t)1 << action;
                }
            }
        }
    }
    held = held_keys | held_pad;
    if (pc.unblocked) {
        pc.swallowed_actions = held;
        pc.unblocked = 0;
    }
    pc.swallowed_actions &= held;
    held_keys &= ~pc.swallowed_actions;
    held_pad &= ~pc.swallowed_actions;
    side_keys(&held_keys, mouse_active && !gameplay &&
                                  (pc.layout == CONTROLS_VERDITE || pc.layout == CONTROLS_ETERNAL_RING ||
                                   pc.layout == CONTROLS_CUSTOM));
    held = held_keys | held_pad;
    for (action = 0; action < ACTION_COUNT; action++) {
        if (held_keys >> action & 1u) {
            pressed |= actions[action].bit;
        }
        if (held_pad >> action & 1u) {
            pad |= actions[action].bit;
        }
    }
    edges = held & ~pc.previous_actions;
    pc.previous_actions = held;
    pc.run = (held >> ACTION_RUN & 1u) != 0;

    /* the PC's own keys */
    if (edges >> ACTION_QUICK_SAVE & 1u) {
        port_state_request_save(0);
        port_overlay_notify_state();
    }
    if (edges >> ACTION_QUICK_LOAD & 1u) {
        port_state_request_load(0);
        port_overlay_notify_state();
    }
    if (edges >> ACTION_GS_CAPTURE & 1u) {
        port_debug_request_gs_capture();
    }
    if (edges >> ACTION_STATE_DUMP & 1u) {
        port_debug_write_state_dump();
    }
    if (edges >> ACTION_AUDIO_TAIL & 1u) {
        port_debug_write_audio_tail();
    }
    if (edges >> ACTION_FLASH_RECORD & 1u) {
        port_debug_flash_record();
    }
    if (edges >> ACTION_BUG_REPORT & 1u) {
        port_overlay_open_bug_report();
    }
    if (edges >> ACTION_SHOW_FPS & 1u) {
        port_options.show_fps = !port_options.show_fps;
        port_settings.show_fps = port_options.show_fps;
        port_settings_changed();
    }
    if (edges >> ACTION_SENS_DOWN & 1u) {
        port_controls_step_mouse_sensitivity(-1);
    }
    if (edges >> ACTION_SENS_UP & 1u) {
        port_controls_step_mouse_sensitivity(1);
    }
    if (!port_controls_is_classic()) {
        if (edges >> ACTION_DODGE & 1u) {
            pc.dodge_until = now + TAP_MS;
        }
        if (edges >> ACTION_GUARD & 1u) {
            pc.guard_pressed_until = now + TAP_MS;
        }
        if (gameplay && (edges >> ACTION_CAMERA_RECENTER & 1u)) {
            pc.camera_recenter_until = now + TAP_MS;
        }
        pc.guard_held = gameplay && pc.focused && !pc.blocked && ((held >> ACTION_GUARD & 1u) != 0);
    } else {
        pc.dodge_until = 0;
        pc.guard_pressed_until = 0;
        pc.camera_recenter_until = 0;
        pc.guard_held = 0;
    }
    if (mouse_active && gameplay && (edges >> ACTION_CAPTURE_MOUSE & 1u)) {
        pc.manual_release = pc.captured;
        set_captured(!pc.captured);
        if (pc.captured) {
            dx = 0;
            dy = 0;
        }
    }

    axis[0] = action_axis(held, ACTION_RIGHT_STICK_LEFT, ACTION_RIGHT_STICK_RIGHT);
    axis[1] = action_axis(held, ACTION_RIGHT_STICK_UP, ACTION_RIGHT_STICK_DOWN);
    axis[2] = action_axis(held, ACTION_LEFT_STICK_LEFT, ACTION_LEFT_STICK_RIGHT);
    axis[3] = action_axis(held, ACTION_LEFT_STICK_UP, ACTION_LEFT_STICK_DOWN);

    if (!mouse_active && !menu_mouse_active) {
        *buttons |= pressed | pad;
        return;
    }

    if (mouse_active && gameplay && pc.captured) {
        double wall_now = port_wall_seconds();

        if (pc.focused && !pc.blocked && !SDL_GetRelativeMouseMode()) {
            apply_capture_state(1);
            flush_relative_mouse();
            dx = 0;
            dy = 0;
        } else if (is_capture_warp_spike(wall_now, dx, dy)) {
            dx = 0;
            dy = 0;
        }
        pc.yaw += (invert_x ? -dx : dx) * RADIANS_PER_PIXEL * sensitivity;
        pc.pitch += (invert_y ? dy : -dy) * RADIANS_PER_PIXEL * sensitivity;
        apply_absolute_edge_turn(wall_now);
    } else {
        win_abs_clear_edge_clock();
        if (!gameplay || diag_spin_rad_s() == 0.0) {
            pc.yaw = pc.pitch = 0.0;
        }
    }
    lead_waiting();
    if (!gameplay && menu_mouse_active) {
        pressed |= menu;
        if (pc.focused && !port_controls_listening(NULL, NULL) && keys[SDL_SCANCODE_SPACE]) {
            pressed |= B_CROSS;
        }
        if (pc.wheel > 0) {
            pc.wheel_until[0] = now + TAP_MS;
        } else if (pc.wheel < 0) {
            pc.wheel_until[1] = now + TAP_MS;
        }
        if (pc.wheel_x < 0) {
            pc.wheel_x_until[0] = now + TAP_MS;
        } else if (pc.wheel_x > 0) {
            pc.wheel_x_until[1] = now + TAP_MS;
        }
    }
    if (gameplay && pc.wheel != 0) {
        pc.gameplay_wheel += pc.wheel;
    }
    pc.wheel = 0;
    pc.wheel_x = 0;
    if ((int32_t)(pc.wheel_until[0] - now) > 0) {
        pressed |= B_UP;
    }
    if ((int32_t)(pc.wheel_until[1] - now) > 0) {
        pressed |= B_DOWN;
    }
    if ((int32_t)(pc.wheel_x_until[0] - now) > 0) {
        pressed |= B_LEFT;
    }
    if ((int32_t)(pc.wheel_x_until[1] - now) > 0) {
        pressed |= B_RIGHT;
    }

    /* a tap is held 100 ms, so a frame of the game's (two vblanks or more) sees it; the movement
       keys are not, so letting go of them stops at once */
    for (bit = 0; bit < 16; bit++) {
        unsigned int mask = 1u << bit;

        if ((TAP_BUTTONS & mask) && (pressed & mask) && !(pc.previous_buttons & mask)) {
            pc.tap_until[bit] = now + TAP_MS;
        }
        if (pc.focused && (int32_t)(pc.tap_until[bit] - now) > 0) {
            *buttons |= mask;
        }
    }
    pc.previous_buttons = pressed;
    pc.previous_gameplay = gameplay;
    *buttons |= pressed | pad;
}

int port_controls_take_dodge(void) {
    if (port_options.input != NULL || port_options.record_input != NULL || pc.blocked || !pc.focused ||
        port_controls_is_classic()) {
        return 0;
    }
    if (pc.dodge_until != 0 && (int32_t)(pc.dodge_until - SDL_GetTicks()) > 0) {
        pc.dodge_until = 0;
        return 1;
    }
    return 0;
}

int port_controls_guard_held(void) {
    if (port_options.input != NULL || port_options.record_input != NULL || pc.blocked || !pc.focused ||
        port_controls_is_classic()) {
        return 0;
    }
    return pc.guard_held;
}

int port_controls_guard_pressed(void) {
    if (port_options.input != NULL || port_options.record_input != NULL || pc.blocked || !pc.focused ||
        port_controls_is_classic()) {
        return 0;
    }
    if (pc.guard_pressed_until != 0 && (int32_t)(pc.guard_pressed_until - SDL_GetTicks()) > 0) {
        pc.guard_pressed_until = 0;
        return 1;
    }
    return 0;
}

int port_controls_take_camera_recenter(void) {
    if (port_options.input != NULL || port_options.record_input != NULL || pc.blocked || !pc.focused ||
        port_controls_is_classic()) {
        return 0;
    }
    if (pc.camera_recenter_until != 0 && (int32_t)(pc.camera_recenter_until - SDL_GetTicks()) > 0) {
        pc.camera_recenter_until = 0;
        return 1;
    }
    return 0;
}

int port_controls_take_gameplay_wheel(void) {
    int delta;

    if (port_options.input != NULL || port_options.record_input != NULL || pc.blocked || !pc.focused ||
        port_controls_is_classic()) {
        pc.gameplay_wheel = 0;
        return 0;
    }
    delta = pc.gameplay_wheel;
    pc.gameplay_wheel = 0;
    return delta;
}

int port_controls_menu_mouse_state(PortMenuMouse *out) {
    if (out == NULL) {
        return pc.menu_mouse_state.valid;
    }
    if (pc.menu_mouse_state.valid) {
        pc.menu_mouse_seen_id = pc.menu_mouse_sample_id;
    }
    *out = pc.menu_mouse_state;
    out->moved = pc.menu_mouse_moved_latch;
    out->left_pressed = pc.menu_mouse_left_pressed_latch;
    out->right_pressed = pc.menu_mouse_right_pressed_latch;
    return out->valid;
}

void port_controls_menu_mouse_end_frame(void) {
    if (pc.menu_mouse_moved_latch &&
        (pc.menu_mouse_moved_id <= pc.menu_mouse_seen_id || pc.menu_mouse_sample_id - pc.menu_mouse_moved_id >= 4)) {
        pc.menu_mouse_moved_latch = 0;
    }
    if (pc.menu_mouse_left_pressed_latch &&
        (pc.menu_mouse_left_id <= pc.menu_mouse_seen_id || pc.menu_mouse_sample_id - pc.menu_mouse_left_id >= 4)) {
        pc.menu_mouse_left_pressed_latch = 0;
    }
    if (pc.menu_mouse_right_pressed_latch &&
        (pc.menu_mouse_right_id <= pc.menu_mouse_seen_id || pc.menu_mouse_sample_id - pc.menu_mouse_right_id >= 4)) {
        pc.menu_mouse_right_pressed_latch = 0;
    }
}

void port_controls_suppress_menu_cross(void) {
    pc.tap_until[14] = 0;
}

int port_controls_take_intro_skip_key(void) {
    int had;

    if (port_options.input != NULL || port_options.record_input != NULL || pc.blocked || !pc.focused ||
        port_controls_listening(NULL, NULL)) {
        pc.intro_skip_latch = 0;
        return 0;
    }
    had = pc.intro_skip_latch;
    pc.intro_skip_latch = 0;
    return had;
}

int port_controls_take_menu_wheel(void) {
    int delta;

    if (port_options.input != NULL || port_options.record_input != NULL || pc.blocked || !pc.focused) {
        pc.menu_wheel = 0;
        return 0;
    }
    delta = pc.menu_wheel;
    pc.menu_wheel = 0;
    return delta;
}

int port_controls_pad_style(void) {
    return detected_pad_style;
}

int port_controls_pad_connected(void) {
    return detected_pad_connected;
}

/* The mouse in the window's top right corner when the capture changes: fades in over 140 ms, stays
   1100 ms, fades out over 420 ms. A cut across it means released. The glyph and timing are Verdite2's
   (patches/MouseIndicator.cs, MIT, Voicedrew11). */
int port_controls_indicator_shown(void) {
    return port_controls_mouse_active() && pc.indicator_time != 0 && SDL_GetTicks() - pc.indicator_time < 1660;
}

void port_controls_draw(PortFillRect fill, void *context, int x, int y, int width, int height) {
    static const char *const glyph[13] = {
        "....#....", "....#....", "...###...", "..#####..", ".##.#.##.", ".##.#.##.", ".#######.",
        ".#######.", ".#######.", ".#######.", ".#######.", "..#####..", "...###...",
    };
    uint32_t age;
    double alpha;
    int cell;
    int margin;
    int origin_x;
    int origin_y;
    int pass;

    if (!port_controls_indicator_shown() || width < 64 || height < 64) {
        return;
    }
    age = SDL_GetTicks() - pc.indicator_time;
    alpha = age < 140 ? age / 140.0 : age < 1240 ? 1.0 : (1660 - age) / 420.0;
    cell = height / 180 > 2 ? height / 180 : 2;
    margin = height * 3 / 100 > cell * 2 ? height * 3 / 100 : cell * 2;
    origin_x = x + width - margin - cell * 9;
    /* below the frame-rate counter when it is shown (port/platform/video.c) */
    origin_y = y + margin + port_video_counter_height(height);
    if (origin_y != y + margin) {
        origin_y += cell * 2;
    }
    for (pass = 0; pass < 2; pass++) {
        int offset = pass == 0 ? 1 : 0;
        /* a shadow, then the glyph */
        unsigned int rgba = pass == 0 ? (unsigned int)(255.0 * 0.55 * alpha) << 24
                                      : ((unsigned int)(255.0 * alpha) << 24) | 0xFFFFFFu;
        int row;

        for (row = 0; row < 13; row++) {
            int column;

            for (column = 0; column < 9; column++) {
                if (glyph[row][column] != '#') {
                    continue;
                }
                if (!pc.indicator_captured && (row - column == 4 || row - column == 5)) {
                    continue;
                }
                fill(context, origin_x + (column + offset) * cell, origin_y + (row + offset) * cell, cell, cell, rgba);
            }
        }
    }
}
#endif
