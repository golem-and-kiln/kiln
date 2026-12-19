#pragma once

#include "golem_overlay/golem_overlay.h"

struct GolemResPreset {
    const char* label_4x3;
    const char* label_16x9;
    int w_4x3, h_4x3, w_16x9, h_16x9;
    int internal_scale;
};

extern const GolemResPreset kGolemResPresets[];
extern const int kGolemResPresetCount;

unsigned GolemOverlay_DrawQuickMenuPage(GolemOverlayState& st, const GolemPalette& pal, bool focus_first_button = false);
unsigned GolemOverlay_DrawDisplayPage(GolemOverlayState& st, const GolemPalette& pal);
unsigned GolemOverlay_DrawAudioPage(GolemOverlayState& st, const GolemPalette& pal);
unsigned GolemOverlay_DrawControlsPage(GolemOverlayState& st, const GolemPalette& pal);
unsigned GolemOverlay_DrawHotkeysPage(GolemOverlayState& st, const GolemPalette& pal);
unsigned GolemOverlay_DrawSavesPage(GolemOverlayState& st, const GolemPalette& pal, uint32_t now_ms);
unsigned GolemOverlay_DrawModsPage(GolemOverlayState& st, const GolemPalette& pal);
unsigned GolemOverlay_DrawSystemPage(GolemOverlayState& st, const GolemPalette& pal);
unsigned GolemOverlay_DrawDebugPage(GolemOverlayState& st, const GolemPalette& pal);
unsigned GolemOverlay_DrawSearchResults(GolemOverlayState& st, const GolemPalette& pal);

void GolemOverlay_MarkCustomFocusDrawn();
bool GolemOverlay_WasCustomFocusDrawnThisFrame();
void GolemOverlay_NotifyFocusedItemConsumesLeft();
bool GolemOverlay_FocusedItemConsumedLeftThisFrame();
void GolemOverlay_RequestFirstContentFocus();
bool GolemOverlay_ConsumeFirstContentFocus();
