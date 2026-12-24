#include "golem_overlay/golem_overlay_theme.h"

#if defined(__has_include)
#if __has_include("imgui_internal.h")
#include "imgui_internal.h"
#define GOLEM_THEME_HAS_IMGUI_INTERNAL 1
#endif
#endif

#include <SDL.h>
#include <algorithm>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <unordered_map>

namespace {

thread_local const GolemFonts* t_fonts = nullptr;
thread_local std::string* t_help_target = nullptr;
thread_local GolemPalette t_active_pal{};
thread_local bool t_has_pal = false;

ImVec4 rgba(float r, float g, float b, float a = 1.0f) {
    return ImVec4(r, g, b, a);
}

ImVec4 mix_col(const ImVec4& a, const ImVec4& b, float t) {
    return ImVec4(
        a.x + (b.x - a.x) * t,
        a.y + (b.y - a.y) * t,
        a.z + (b.z - a.z) * t,
        a.w + (b.w - a.w) * t);
}

ImVec4 with_alpha(const ImVec4& c, float a) {
    return ImVec4(c.x, c.y, c.z, a);
}

ImFont* try_load_font(ImGuiIO& io, const char* const* paths, int count, float size_px) {
    for (int i = 0; i < count; i++) {
        if (FILE* f = std::fopen(paths[i], "rb")) {
            std::fclose(f);
            ImFont* font = io.Fonts->AddFontFromFileTTF(paths[i], size_px);
            if (font) return font;
        }
    }
    return nullptr;
}

} // namespace

const char* GolemOverlay_ThemePresetName(GolemThemePreset preset) {
    switch (preset) {
        case GolemThemePreset::Obsidian: return "Obsidian (Cyan Slate)";
        case GolemThemePreset::Cobalt:   return "Cobalt (Deep Blue)";
        case GolemThemePreset::Emerald:  return "Emerald (Tactical)";
        case GolemThemePreset::Crimson:  return "Crimson (Agent 007)";
        case GolemThemePreset::Amber:    return "Amber (Retro CRT)";
        default:                         return "Obsidian";
    }
}

GolemPalette GolemOverlay_GetPalette(const GolemThemeConfig& cfg) {
    GolemPalette p{};
    const float a = std::clamp(cfg.panel_alpha, 0.70f, 1.0f);

    p.canvas_bg      = rgba(0.074f, 0.085f, 0.108f, a);
    p.sidebar_bg     = rgba(0.038f, 0.045f, 0.060f, a);
    p.header_bg      = rgba(0.058f, 0.067f, 0.085f, a);
    p.card_bg        = rgba(0.102f, 0.116f, 0.145f, std::min(1.0f, a * 0.96f));
    p.card_border    = rgba(0.215f, 0.245f, 0.305f, 0.65f);
    p.control_bg     = rgba(0.145f, 0.165f, 0.205f, 1.0f);
    p.control_hover  = rgba(0.195f, 0.222f, 0.275f, 1.0f);
    p.control_active = rgba(0.230f, 0.265f, 0.330f, 1.0f);
    p.text_primary   = rgba(0.935f, 0.950f, 0.975f, 1.0f);
    p.text_muted     = rgba(0.600f, 0.645f, 0.725f, 1.0f);
    p.success        = rgba(0.250f, 0.780f, 0.490f, 1.0f);
    p.warning        = rgba(0.950f, 0.720f, 0.240f, 1.0f);
    p.danger         = rgba(0.900f, 0.330f, 0.360f, 1.0f);

    switch (cfg.preset) {
        case GolemThemePreset::Cobalt:
            p.accent = rgba(0.32f, 0.56f, 0.98f);
            break;
        case GolemThemePreset::Emerald:
            p.accent = rgba(0.18f, 0.80f, 0.56f);
            break;
        case GolemThemePreset::Crimson:
            p.accent = rgba(0.92f, 0.32f, 0.38f);
            break;
        case GolemThemePreset::Amber:
            p.accent = rgba(0.95f, 0.67f, 0.22f);
            break;
        case GolemThemePreset::Obsidian:
        default:
            p.accent = rgba(0.22f, 0.78f, 0.90f);
            break;
    }

    if (cfg.use_custom_accent) {
        p.accent = rgba(
            std::clamp(cfg.custom_accent[0], 0.05f, 1.0f),
            std::clamp(cfg.custom_accent[1], 0.05f, 1.0f),
            std::clamp(cfg.custom_accent[2], 0.05f, 1.0f));
    }

    p.accent_hover = mix_col(p.accent, rgba(1.0f, 1.0f, 1.0f), 0.18f);
    p.accent_soft  = with_alpha(p.accent, 0.20f);
    return p;
}

float GolemOverlay_QueryDpiScale(void* sdl_window) {
    if (sdl_window) {
        int disp = SDL_GetWindowDisplayIndex(static_cast<SDL_Window*>(sdl_window));
        SDL_Rect usable{};
        if (disp >= 0 && SDL_GetDisplayUsableBounds(disp, &usable) == 0 && usable.w > 0 && usable.h > 0) {
            float max_w = std::max(320.0f, (usable.w - 16.0f) * 0.94f);
            float max_h = std::max(240.0f, (usable.h - 16.0f) * 0.93f);
            float target_w = std::min(max_w, max_h * (16.0f / 9.0f));
            float target_h = std::min(max_h, target_w * (10.0f / 16.0f));
            float eff_h = std::min(target_h, target_w * (9.0f / 16.0f));
            return std::clamp(eff_h / 580.0f, 0.85f, 4.5f);
        }
    }
    return 1.0f;
}

void GolemOverlay_LoadFonts(GolemFonts& out_fonts) {
    ImGuiIO& io = ImGui::GetIO();

    static const char* const kRegularPaths[] = {
        "C:/Windows/Fonts/segoeui.ttf",
        "C:/Windows/Fonts/arial.ttf",
        "/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf",
        "/usr/share/fonts/TTF/DejaVuSans.ttf",
        "/usr/share/fonts/dejavu/DejaVuSans.ttf",
    };
    static const char* const kBoldPaths[] = {
        "C:/Windows/Fonts/seguisb.ttf",
        "C:/Windows/Fonts/segoeuib.ttf",
        "C:/Windows/Fonts/arialbd.ttf",
        "/usr/share/fonts/truetype/dejavu/DejaVuSans-Bold.ttf",
        "/usr/share/fonts/TTF/DejaVuSans-Bold.ttf",
    };
    static const char* const kMonoPaths[] = {
        "C:/Windows/Fonts/consola.ttf",
        "C:/Windows/Fonts/lucon.ttf",
        "/usr/share/fonts/truetype/dejavu/DejaVuSansMono.ttf",
        "/usr/share/fonts/TTF/DejaVuSansMono.ttf",
    };

    out_fonts.regular = try_load_font(io, kRegularPaths, 5, 16.0f);
    if (!out_fonts.regular) {
        out_fonts.regular = io.Fonts->AddFontDefault();
    }
    out_fonts.bold = try_load_font(io, kBoldPaths, 5, 16.0f);
    if (!out_fonts.bold) out_fonts.bold = out_fonts.regular;

    out_fonts.title = try_load_font(io, kBoldPaths, 5, 19.0f);
    if (!out_fonts.title) out_fonts.title = out_fonts.bold;

    out_fonts.mono = try_load_font(io, kMonoPaths, 4, 14.5f);
    if (!out_fonts.mono) out_fonts.mono = out_fonts.regular;
}

void GolemOverlay_ApplyTheme(const GolemThemeConfig& cfg) {
    GolemPalette p = GolemOverlay_GetPalette(cfg);
    t_active_pal = p;
    t_has_pal = true;

    const float scale = std::clamp(cfg.ui_scale, 0.50f, 1.75f) * std::clamp(cfg.dpi_scale, 0.75f, 4.5f);
    const float dens  = std::clamp(cfg.density, 0.80f, 1.25f);
    const float rnd   = std::clamp(cfg.rounding, 0.0f, 12.0f);

    ImGuiIO& io = ImGui::GetIO();
    io.KeyRepeatDelay = 0.28f;
    io.KeyRepeatRate  = 0.08f;

    ImGuiStyle& st = ImGui::GetStyle();
    st = ImGuiStyle();
    ImGui::StyleColorsDark(&st);

    st.WindowRounding      = rnd + 2.0f;
    st.ChildRounding       = rnd;
    st.FrameRounding       = std::max(3.0f, rnd * 0.75f);
    st.PopupRounding       = rnd;
    st.ScrollbarRounding   = 8.0f;
    st.GrabRounding        = std::max(3.0f, rnd * 0.75f);
    st.TabRounding         = std::max(3.0f, rnd * 0.75f);

    st.WindowBorderSize    = 1.0f;
    st.ChildBorderSize     = 1.0f;
    st.PopupBorderSize     = 1.0f;
    st.FrameBorderSize     = 0.0f;

    st.WindowPadding       = ImVec2(14.0f * dens, 12.0f * dens);
    st.FramePadding        = ImVec2(10.0f * dens, 6.0f * dens);
    st.ItemSpacing         = ImVec2(10.0f * dens, 8.0f * dens);
    st.ItemInnerSpacing    = ImVec2(7.0f * dens, 5.0f * dens);
    st.ScrollbarSize       = 12.0f;
    st.GrabMinSize         = 12.0f;
    st.SeparatorTextBorderSize = 1.0f;

    ImVec4* c = st.Colors;
    c[ImGuiCol_Text]                 = p.text_primary;
    c[ImGuiCol_TextDisabled]         = p.text_muted;
    c[ImGuiCol_WindowBg]             = p.canvas_bg;
    c[ImGuiCol_ChildBg]              = p.card_bg;
    c[ImGuiCol_PopupBg]              = rgba(0.088f, 0.100f, 0.125f, 0.98f);
    c[ImGuiCol_Border]               = p.card_border;
    c[ImGuiCol_BorderShadow]         = rgba(0, 0, 0, 0);
    c[ImGuiCol_FrameBg]              = p.control_bg;
    c[ImGuiCol_FrameBgHovered]       = p.control_hover;
    c[ImGuiCol_FrameBgActive]        = p.control_active;
    c[ImGuiCol_TitleBg]              = p.header_bg;
    c[ImGuiCol_TitleBgActive]        = p.header_bg;
    c[ImGuiCol_TitleBgCollapsed]     = p.header_bg;
    c[ImGuiCol_MenuBarBg]            = p.header_bg;
    c[ImGuiCol_ScrollbarBg]          = with_alpha(p.sidebar_bg, 0.55f);
    c[ImGuiCol_ScrollbarGrab]        = rgba(0.28f, 0.32f, 0.39f, 0.85f);
    c[ImGuiCol_ScrollbarGrabHovered] = rgba(0.36f, 0.41f, 0.50f, 0.95f);
    c[ImGuiCol_ScrollbarGrabActive]  = p.accent;
    c[ImGuiCol_CheckMark]            = p.accent;
    c[ImGuiCol_SliderGrab]           = p.accent;
    c[ImGuiCol_SliderGrabActive]     = p.accent_hover;
    c[ImGuiCol_Button]               = p.control_bg;
    c[ImGuiCol_ButtonHovered]        = p.control_hover;
    c[ImGuiCol_ButtonActive]         = p.control_active;
    c[ImGuiCol_Header]               = with_alpha(p.accent, 0.22f);
    c[ImGuiCol_HeaderHovered]        = with_alpha(p.accent, 0.34f);
    c[ImGuiCol_HeaderActive]         = with_alpha(p.accent, 0.46f);
    c[ImGuiCol_Separator]            = with_alpha(p.card_border, 0.55f);
    c[ImGuiCol_SeparatorHovered]     = p.accent;
    c[ImGuiCol_SeparatorActive]      = p.accent_hover;
    c[ImGuiCol_Tab]                  = p.control_bg;
    c[ImGuiCol_TabHovered]           = with_alpha(p.accent, 0.35f);
    c[ImGuiCol_TabSelected]          = with_alpha(p.accent, 0.28f);
    c[ImGuiCol_TableHeaderBg]        = rgba(0.13f, 0.15f, 0.19f, 1.0f);
    c[ImGuiCol_TableBorderStrong]    = with_alpha(p.card_border, 0.65f);
    c[ImGuiCol_TableBorderLight]     = with_alpha(p.card_border, 0.30f);
    c[ImGuiCol_TableRowBg]           = rgba(0, 0, 0, 0);
    c[ImGuiCol_TableRowBgAlt]        = rgba(1.0f, 1.0f, 1.0f, 0.025f);
    c[ImGuiCol_TextSelectedBg]       = with_alpha(p.accent, 0.35f);
    c[ImGuiCol_NavCursor]            = rgba(0.22f, 0.74f, 0.97f, 0.95f);
    c[ImGuiCol_NavWindowingHighlight] = rgba(0.0f, 0.0f, 0.0f, 0.0f);
    c[ImGuiCol_NavWindowingDimBg]     = rgba(0.0f, 0.0f, 0.0f, 0.0f);

    st.ScaleAllSizes(scale);
    st.FontScaleMain = scale;
}

static int s_last_custom_focus_frame = -1;
static int s_last_left_consumer_frame = -1;
static bool s_first_content_focus_pending = false;

void GolemOverlay_MarkCustomFocusDrawn() {
    s_last_custom_focus_frame = ImGui::GetFrameCount();
}

bool GolemOverlay_WasCustomFocusDrawnThisFrame() {
    return s_last_custom_focus_frame == ImGui::GetFrameCount();
}

void GolemOverlay_NotifyFocusedItemConsumesLeft() {
    s_last_left_consumer_frame = ImGui::GetFrameCount();
}

bool GolemOverlay_FocusedItemConsumedLeftThisFrame() {
    return s_last_left_consumer_frame == ImGui::GetFrameCount();
}

void GolemOverlay_RequestFirstContentFocus() {
    s_first_content_focus_pending = true;
}

bool GolemOverlay_ConsumeFirstContentFocus() {
    bool v = s_first_content_focus_pending;
    s_first_content_focus_pending = false;
    return v;
}

namespace GolemUI {

void SetContextFonts(const GolemFonts* fonts) {
    t_fonts = fonts;
}

const GolemFonts* GetContextFonts() {
    return t_fonts;
}

static ImFont* context_font_at(int idx) {
    ImFontAtlas* atlas = ImGui::GetIO().Fonts;
    if (atlas && idx >= 0 && idx < atlas->Fonts.Size && atlas->Fonts[idx] != nullptr) {
        return atlas->Fonts[idx];
    }
    if (atlas && atlas->Fonts.Size > 0) {
        return atlas->Fonts[0];
    }
    return nullptr;
}

ImFont* GetRegularFont() { return context_font_at(0); }
ImFont* GetBoldFont()    { return context_font_at(1); }
ImFont* GetTitleFont()   { return context_font_at(2); }
ImFont* GetMonoFont()    { return context_font_at(3); }

void BeginHelpTracking(std::string* out_help) {
    t_help_target = out_help;
    if (t_help_target) t_help_target->clear();
}

void EndHelpTracking() {
    t_help_target = nullptr;
}

void RegisterHelp(const char* help_text) {
    if (!help_text || !help_text[0]) return;
    if (ImGui::IsItemHovered(ImGuiHoveredFlags_AllowWhenDisabled) || ImGui::IsItemFocused()) {
        if (t_help_target) {
            *t_help_target = help_text;
        }
    }
}

void DrawIcon(ImDrawList* dl, GolemIcon icon, ImVec2 c, float size, ImU32 color) {
    if (!dl) return;
    const float r = size * 0.44f;
    const float t = std::max(1.3f, size * 0.10f);

    switch (icon) {
        case GolemIcon::Display: {
            dl->AddRect(ImVec2(c.x - r, c.y - r * 0.78f), ImVec2(c.x + r, c.y + r * 0.52f), color, 2.0f, 0, t);
            dl->AddLine(ImVec2(c.x - r * 0.42f, c.y + r * 0.85f), ImVec2(c.x + r * 0.42f, c.y + r * 0.85f), color, t);
            dl->AddLine(ImVec2(c.x, c.y + r * 0.52f), ImVec2(c.x, c.y + r * 0.85f), color, t);
            break;
        }
        case GolemIcon::Audio: {
            ImVec2 poly[4] = {
                ImVec2(c.x - r * 0.85f, c.y - r * 0.30f),
                ImVec2(c.x - r * 0.40f, c.y - r * 0.30f),
                ImVec2(c.x + r * 0.10f, c.y - r * 0.75f),
                ImVec2(c.x + r * 0.10f, c.y + r * 0.75f),
            };
            dl->AddLine(poly[0], poly[1], color, t);
            dl->AddLine(poly[1], poly[2], color, t);
            dl->AddLine(poly[2], poly[3], color, t);
            dl->AddLine(poly[3], ImVec2(c.x - r * 0.40f, c.y + r * 0.30f), color, t);
            dl->AddLine(ImVec2(c.x - r * 0.40f, c.y + r * 0.30f), ImVec2(c.x - r * 0.85f, c.y + r * 0.30f), color, t);
            dl->AddLine(ImVec2(c.x - r * 0.85f, c.y + r * 0.30f), poly[0], color, t);
            dl->PathArcTo(ImVec2(c.x + r * 0.25f, c.y), r * 0.45f, -0.8f, 0.8f, 8);
            dl->PathStroke(color, 0, t);
            dl->PathArcTo(ImVec2(c.x + r * 0.25f, c.y), r * 0.80f, -0.8f, 0.8f, 10);
            dl->PathStroke(color, 0, t);
            break;
        }
        case GolemIcon::Controls: {
            dl->AddRect(ImVec2(c.x - r, c.y - r * 0.55f), ImVec2(c.x + r, c.y + r * 0.55f), color, r * 0.45f, 0, t);
            dl->AddLine(ImVec2(c.x - r * 0.52f, c.y - r * 0.18f), ImVec2(c.x - r * 0.52f, c.y + r * 0.18f), color, t);
            dl->AddLine(ImVec2(c.x - r * 0.70f, c.y), ImVec2(c.x - r * 0.34f, c.y), color, t);
            dl->AddCircleFilled(ImVec2(c.x + r * 0.45f, c.y - r * 0.14f), t * 0.85f, color);
            dl->AddCircleFilled(ImVec2(c.x + r * 0.65f, c.y + r * 0.12f), t * 0.85f, color);
            break;
        }
        case GolemIcon::Hotkeys: {
            dl->AddRect(ImVec2(c.x - r, c.y - r * 0.65f), ImVec2(c.x + r, c.y + r * 0.65f), color, 2.0f, 0, t);
            dl->AddLine(ImVec2(c.x - r * 0.6f, c.y - r * 0.2f), ImVec2(c.x - r * 0.2f, c.y - r * 0.2f), color, t);
            dl->AddLine(ImVec2(c.x + r * 0.1f, c.y - r * 0.2f), ImVec2(c.x + r * 0.6f, c.y - r * 0.2f), color, t);
            dl->AddLine(ImVec2(c.x - r * 0.45f, c.y + r * 0.25f), ImVec2(c.x + r * 0.45f, c.y + r * 0.25f), color, t);
            break;
        }
        case GolemIcon::Saves: {
            dl->AddRect(ImVec2(c.x - r * 0.82f, c.y - r * 0.82f), ImVec2(c.x + r * 0.82f, c.y + r * 0.82f), color, 2.0f, 0, t);
            dl->AddRect(ImVec2(c.x - r * 0.45f, c.y - r * 0.82f), ImVec2(c.x + r * 0.35f, c.y - r * 0.25f), color, 1.0f, 0, t);
            dl->AddRect(ImVec2(c.x - r * 0.50f, c.y + r * 0.12f), ImVec2(c.x + r * 0.50f, c.y + r * 0.82f), color, 1.0f, 0, t);
            break;
        }
        case GolemIcon::Mods: {
            dl->AddQuad(ImVec2(c.x, c.y - r), ImVec2(c.x + r, c.y - r * 0.25f),
                        ImVec2(c.x, c.y + r * 0.45f), ImVec2(c.x - r, c.y - r * 0.25f), color, t);
            dl->AddLine(ImVec2(c.x - r * 0.85f, c.y + r * 0.25f), ImVec2(c.x, c.y + r * 0.90f), color, t);
            dl->AddLine(ImVec2(c.x, c.y + r * 0.90f), ImVec2(c.x + r * 0.85f, c.y + r * 0.25f), color, t);
            break;
        }
        case GolemIcon::System: {
            dl->AddRect(ImVec2(c.x - r * 0.62f, c.y - r * 0.62f), ImVec2(c.x + r * 0.62f, c.y + r * 0.62f), color, 2.0f, 0, t);
            dl->AddRectFilled(ImVec2(c.x - r * 0.25f, c.y - r * 0.25f), ImVec2(c.x + r * 0.25f, c.y + r * 0.25f), color);
            for (int k = -1; k <= 1; k += 2) {
                float off = k * r * 0.30f;
                dl->AddLine(ImVec2(c.x + off, c.y - r * 0.92f), ImVec2(c.x + off, c.y - r * 0.62f), color, t);
                dl->AddLine(ImVec2(c.x + off, c.y + r * 0.62f), ImVec2(c.x + off, c.y + r * 0.92f), color, t);
                dl->AddLine(ImVec2(c.x - r * 0.92f, c.y + off), ImVec2(c.x - r * 0.62f, c.y + off), color, t);
                dl->AddLine(ImVec2(c.x + r * 0.62f, c.y + off), ImVec2(c.x + r * 0.92f, c.y + off), color, t);
            }
            break;
        }
        case GolemIcon::Debug: {
            dl->AddPolyline((ImVec2[3]){
                ImVec2(c.x - r * 0.6f, c.y - r * 0.45f),
                ImVec2(c.x - r * 0.1f, c.y),
                ImVec2(c.x - r * 0.6f, c.y + r * 0.45f)
            }, 3, color, 0, t);
            dl->AddLine(ImVec2(c.x + r * 0.05f, c.y + r * 0.45f), ImVec2(c.x + r * 0.72f, c.y + r * 0.45f), color, t);
            break;
        }
        case GolemIcon::Bug: {
            dl->AddCircle(ImVec2(c.x, c.y + r * 0.12f), r * 0.55f, color, 12, t);
            dl->AddCircle(ImVec2(c.x, c.y - r * 0.52f), r * 0.26f, color, 10, t);
            dl->AddLine(ImVec2(c.x - r * 0.85f, c.y - r * 0.1f), ImVec2(c.x - r * 0.52f, c.y + r * 0.05f), color, t);
            dl->AddLine(ImVec2(c.x + r * 0.52f, c.y + r * 0.05f), ImVec2(c.x + r * 0.85f, c.y - r * 0.1f), color, t);
            dl->AddLine(ImVec2(c.x - r * 0.85f, c.y + r * 0.45f), ImVec2(c.x - r * 0.50f, c.y + r * 0.25f), color, t);
            dl->AddLine(ImVec2(c.x + r * 0.50f, c.y + r * 0.25f), ImVec2(c.x + r * 0.85f, c.y + r * 0.45f), color, t);
            break;
        }
        case GolemIcon::Search: {
            ImVec2 oc(c.x - r * 0.18f, c.y - r * 0.18f);
            dl->AddCircle(oc, r * 0.55f, color, 14, t);
            dl->AddLine(ImVec2(oc.x + r * 0.38f, oc.y + r * 0.38f), ImVec2(c.x + r * 0.82f, c.y + r * 0.82f), color, t * 1.2f);
            break;
        }
        case GolemIcon::Reset: {
            dl->PathArcTo(c, r * 0.72f, 0.6f, 5.4f, 14);
            dl->PathStroke(color, 0, t);
            dl->AddTriangleFilled(
                ImVec2(c.x + r * 0.48f, c.y - r * 0.72f),
                ImVec2(c.x + r * 0.85f, c.y - r * 0.28f),
                ImVec2(c.x + r * 0.24f, c.y - r * 0.25f),
                color);
            break;
        }
        case GolemIcon::FastForward: {
            dl->AddTriangleFilled(
                ImVec2(c.x - r * 0.80f, c.y - r * 0.62f),
                ImVec2(c.x - r * 0.80f, c.y + r * 0.62f),
                ImVec2(c.x, c.y), color);
            dl->AddTriangleFilled(
                ImVec2(c.x + r * 0.05f, c.y - r * 0.62f),
                ImVec2(c.x + r * 0.05f, c.y + r * 0.62f),
                ImVec2(c.x + r * 0.85f, c.y), color);
            break;
        }
        case GolemIcon::Play: {
            dl->AddTriangleFilled(
                ImVec2(c.x - r * 0.45f, c.y - r * 0.65f),
                ImVec2(c.x - r * 0.45f, c.y + r * 0.65f),
                ImVec2(c.x + r * 0.65f, c.y), color);
            break;
        }
        case GolemIcon::Pause: {
            dl->AddRectFilled(ImVec2(c.x - r * 0.55f, c.y - r * 0.62f), ImVec2(c.x - r * 0.16f, c.y + r * 0.62f), color, 1.0f);
            dl->AddRectFilled(ImVec2(c.x + r * 0.16f, c.y - r * 0.62f), ImVec2(c.x + r * 0.55f, c.y + r * 0.62f), color, 1.0f);
            break;
        }
        case GolemIcon::Folder: {
            dl->AddRect(ImVec2(c.x - r * 0.9f, c.y - r * 0.45f), ImVec2(c.x + r * 0.9f, c.y + r * 0.65f), color, 2.0f, 0, t);
            dl->AddLine(ImVec2(c.x - r * 0.9f, c.y - r * 0.45f), ImVec2(c.x - r * 0.7f, c.y - r * 0.72f), color, t);
            dl->AddLine(ImVec2(c.x - r * 0.7f, c.y - r * 0.72f), ImVec2(c.x - r * 0.1f, c.y - r * 0.72f), color, t);
            dl->AddLine(ImVec2(c.x - r * 0.1f, c.y - r * 0.72f), ImVec2(c.x + r * 0.1f, c.y - r * 0.45f), color, t);
            break;
        }
        case GolemIcon::Check: {
            dl->AddLine(ImVec2(c.x - r * 0.72f, c.y + r * 0.05f), ImVec2(c.x - r * 0.18f, c.y + r * 0.58f), color, t * 1.25f);
            dl->AddLine(ImVec2(c.x - r * 0.18f, c.y + r * 0.58f), ImVec2(c.x + r * 0.78f, c.y - r * 0.52f), color, t * 1.25f);
            break;
        }
        case GolemIcon::Warning: {
            dl->AddTriangle(ImVec2(c.x, c.y - r * 0.82f), ImVec2(c.x - r * 0.85f, c.y + r * 0.72f), ImVec2(c.x + r * 0.85f, c.y + r * 0.72f), color, t);
            dl->AddLine(ImVec2(c.x, c.y - r * 0.25f), ImVec2(c.x, c.y + r * 0.24f), color, t);
            dl->AddCircleFilled(ImVec2(c.x, c.y + r * 0.48f), t * 0.75f, color);
            break;
        }
        case GolemIcon::Palette: {
            dl->AddCircle(c, r * 0.78f, color, 16, t);
            dl->AddCircleFilled(ImVec2(c.x - r * 0.30f, c.y - r * 0.22f), t * 0.85f, color);
            dl->AddCircleFilled(ImVec2(c.x + r * 0.22f, c.y - r * 0.32f), t * 0.85f, color);
            dl->AddCircleFilled(ImVec2(c.x + r * 0.32f, c.y + r * 0.20f), t * 0.85f, color);
            break;
        }
    }
}

void Badge(const char* text, ImVec4 bg, ImVec4 fg) {
    if (!text || !text[0]) return;
    const float s = ImGui::GetFontSize() / 16.0f;
    ImVec2 ts = ImGui::CalcTextSize(text);
    ImVec2 pad(8.0f * s, 3.0f * s);
    ImVec2 sz(ts.x + pad.x * 2.0f, ts.y + pad.y * 2.0f);
    ImVec2 p = ImGui::GetCursorScreenPos();
    ImGui::Dummy(sz);
    ImDrawList* dl = ImGui::GetWindowDrawList();
    dl->AddRectFilled(p, ImVec2(p.x + sz.x, p.y + sz.y), ImGui::ColorConvertFloat4ToU32(bg), sz.y * 0.45f);
    dl->AddText(ImVec2(p.x + pad.x, p.y + pad.y), ImGui::ColorConvertFloat4ToU32(fg), text);
}

void KeyPill(const char* key_label, const char* action_label) {
    const float s = ImGui::GetFontSize() / 16.0f;
    ImVec4 bg = t_has_pal ? t_active_pal.control_bg : rgba(0.16f, 0.18f, 0.22f, 1.0f);
    ImVec4 bd = t_has_pal ? t_active_pal.card_border : rgba(0.30f, 0.34f, 0.42f, 0.8f);
    ImVec4 fg = t_has_pal ? t_active_pal.text_primary : rgba(0.92f, 0.94f, 0.98f, 1.0f);
    ImVec4 mt = t_has_pal ? t_active_pal.text_muted : rgba(0.62f, 0.67f, 0.74f, 1.0f);

    ImVec2 ks = ImGui::CalcTextSize(key_label);
    ImVec2 as = ImGui::CalcTextSize(action_label);
    float pad_x = 6.0f * s;
    float pad_y = 2.0f * s;
    float box_w = ks.x + pad_x * 2.0f;
    float box_h = ks.y + pad_y * 2.0f;
    float total_w = box_w + 5.0f * s + as.x;
    ImVec2 p = ImGui::GetCursorScreenPos();
    ImGui::Dummy(ImVec2(total_w, box_h));
    ImDrawList* dl = ImGui::GetWindowDrawList();
    dl->AddRectFilled(p, ImVec2(p.x + box_w, p.y + box_h), ImGui::ColorConvertFloat4ToU32(bg), 4.0f * s);
    dl->AddRect(p, ImVec2(p.x + box_w, p.y + box_h), ImGui::ColorConvertFloat4ToU32(bd), 4.0f * s);
    dl->AddText(ImVec2(p.x + pad_x, p.y + pad_y), ImGui::ColorConvertFloat4ToU32(fg), key_label);
    dl->AddText(ImVec2(p.x + box_w + 5.0f * s, p.y + pad_y), ImGui::ColorConvertFloat4ToU32(mt), action_label);
}

void DrawFocusHighlightRect(ImDrawList* dl, ImVec2 p0, ImVec2 p1, float rounding, float scale) {
    if (!dl) return;
    GolemOverlay_MarkCustomFocusDrawn();
    const float s = std::max(0.5f, scale);
    const float border_t = std::max(2.0f, 2.6f * s);
    const float half_t = border_t * 0.5f;
    ImVec2 b0(p0.x + half_t, p0.y + half_t);
    ImVec2 b1(p1.x - half_t, p1.y - half_t);
    float b_rnd = std::max(0.0f, rounding - half_t);
    dl->AddRectFilled(p0, p1, IM_COL32(56, 189, 248, 28), rounding);
    dl->AddRect(ImVec2(p0.x - 0.5f * s, p0.y - 0.5f * s),
                ImVec2(p1.x + 0.5f * s, p1.y + 0.5f * s),
                IM_COL32(56, 189, 248, 68), rounding + 0.5f * s, 0, std::max(1.5f, 2.2f * s));
    dl->AddRect(b0, b1, IM_COL32(56, 189, 248, 255), b_rnd, 0, border_t);
}

bool BeginCard(const char* id, const char* title, const char* subtitle, GolemIcon icon) {
    ImGui::PushStyleVar(ImGuiStyleVar_ChildRounding, ImGui::GetStyle().ChildRounding);
    ImGuiChildFlags cflags = ImGuiChildFlags_Borders | ImGuiChildFlags_AutoResizeY | ImGuiChildFlags_AlwaysUseWindowPadding;
#if IMGUI_VERSION_NUM >= 19090
    cflags |= ImGuiChildFlags_NavFlattened;
#endif
    bool open = ImGui::BeginChild(id, ImVec2(-1.0f, 0.0f), cflags);
    ImGui::PopStyleVar();
    if (!open) return false;

    if (title && title[0]) {
        const float s = ImGui::GetFontSize() / 16.0f;
        ImVec2 pos = ImGui::GetCursorScreenPos();
        float icon_sz = 16.0f * s;
        ImU32 acc_col = t_has_pal ? ImGui::ColorConvertFloat4ToU32(t_active_pal.accent) : IM_COL32(70, 200, 230, 255);
        DrawIcon(ImGui::GetWindowDrawList(), icon, ImVec2(pos.x + icon_sz * 0.5f, pos.y + icon_sz * 0.58f), icon_sz, acc_col);
        ImGui::SetCursorPosX(ImGui::GetCursorPosX() + icon_sz + 8.0f * s);

        if (ImFont* bold_f = GetBoldFont()) ImGui::PushFont(bold_f, 0.0f);
        ImGui::TextUnformatted(title);
        if (GetBoldFont()) ImGui::PopFont();

        if (subtitle && subtitle[0]) {
            ImGui::SameLine();
            ImGui::TextDisabled("  %s", subtitle);
        }
        ImGui::Spacing();
        ImGui::Separator();
        ImGui::Spacing();
    }
    return true;
}

void EndCard() {
    ImGui::EndChild();
    ImGui::Spacing();
}

void SettingRowLabel(const char* label, bool modified) {
    const float s = ImGui::GetFontSize() / 16.0f;
    if (modified) {
        ImVec2 p = ImGui::GetCursorScreenPos();
        ImU32 acc = t_has_pal ? ImGui::ColorConvertFloat4ToU32(t_active_pal.accent) : IM_COL32(70, 200, 230, 255);
        ImGui::GetWindowDrawList()->AddCircleFilled(ImVec2(p.x + 3.0f * s, p.y + ImGui::GetTextLineHeight() * 0.5f), 3.0f * s, acc);
        ImGui::SetCursorPosX(ImGui::GetCursorPosX() + 10.0f * s);
    }
    ImGui::TextUnformatted(label);
}

bool ToggleSwitch(const char* id, const char* label, bool* value, bool modified, const char* help) {
    static std::unordered_map<ImGuiID, float> s_anim;
    static std::unordered_map<ImGuiID, uint32_t> s_last_toggle_ms;
    const float s = ImGui::GetFontSize() / 16.0f;
    const float h = ImGui::GetFrameHeight() * 0.88f;
    const float w = h * 1.82f;

    ImGui::PushID(id);
    ImGui::AlignTextToFramePadding();
    SettingRowLabel(label, modified);

    ImGui::SameLine(std::max(ImGui::GetCursorPosX() + 12.0f * s, ImGui::GetWindowContentRegionMax().x - w));
    if (GolemOverlay_ConsumeFirstContentFocus()) {
        ImGui::SetKeyboardFocusHere();
    }
    ImGuiButtonFlags btn_flags = ImGuiButtonFlags_None;
#if IMGUI_VERSION_NUM >= 19100
    btn_flags |= ImGuiButtonFlags_EnableNav;
#endif
    ImGui::PushStyleColor(ImGuiCol_NavCursor, ImVec4(0, 0, 0, 0));
    bool pressed = ImGui::InvisibleButton("##sw", ImVec2(w, h), btn_flags);
    ImGui::PopStyleColor();
    ImVec2 p = ImGui::GetItemRectMin();
    ImVec2 p_max = ImGui::GetItemRectMax();
    ImGuiID gid = ImGui::GetID("##sw");
    if (pressed) {
        const uint32_t now_ms = SDL_GetTicks();
        auto it = s_last_toggle_ms.find(gid);
        if (it != s_last_toggle_ms.end() && (now_ms - it->second) < 180u) {
            pressed = false;
        } else {
            s_last_toggle_ms[gid] = now_ms;
            if (value) *value = !(*value);
        }
    }
    RegisterHelp(help);

    const bool hovered = ImGui::IsItemHovered();
    const bool focused = ImGui::IsItemFocused();
    float target = (value && *value) ? 1.0f : 0.0f;
    float& cur = s_anim.try_emplace(gid, target).first->second;
    float dt = ImGui::GetIO().DeltaTime;
    cur += (target - cur) * std::clamp(dt * 16.0f, 0.05f, 1.0f);

    ImVec4 track_off = t_has_pal ? t_active_pal.control_bg : rgba(0.20f, 0.22f, 0.27f, 1.0f);
    ImVec4 track_on  = t_has_pal ? t_active_pal.accent : rgba(0.22f, 0.78f, 0.90f, 1.0f);
    ImVec4 track_col = mix_col(track_off, track_on, cur);
    if (hovered || focused) track_col = mix_col(track_col, rgba(1, 1, 1, 1), 0.14f);

    ImDrawList* dl = ImGui::GetWindowDrawList();
    float rad = h * 0.5f;
    dl->AddRectFilled(p, p_max, ImGui::ColorConvertFloat4ToU32(track_col), rad);
    if (focused) {
        DrawFocusHighlightRect(dl, p, p_max, rad, s);
    } else if (hovered) {
        ImVec4 bd = t_has_pal ? t_active_pal.accent_hover : rgba(1, 1, 1, 0.85f);
        dl->AddRect(p, p_max, ImGui::ColorConvertFloat4ToU32(bd), rad, 0, 1.5f * s);
    }
    float knob_r = rad - 3.0f * s;
    float kx = p.x + rad + cur * (w - h);
    float ky = p.y + rad;
    dl->AddCircleFilled(ImVec2(kx, ky), knob_r, IM_COL32(248, 250, 255, 255));
    ImGui::PopID();
    return pressed;
}

bool SegmentedControl(const char* id,
                      const char* label,
                      int* current_idx,
                      const char* const* items,
                      int item_count,
                      bool modified,
                      const char* help) {
    if (!current_idx || !items || item_count <= 0) return false;
    bool changed = false;
    const float s = ImGui::GetFontSize() / 16.0f;
    const float pad_x = ImGui::GetStyle().FramePadding.x;
    const float spacing = 4.0f * s;

    float min_btn_w[16] = {};
    float total_min_w = spacing * (float)(item_count - 1);
    for (int i = 0; i < item_count && i < 16; i++) {
        float w_i = ImGui::CalcTextSize(items[i]).x + pad_x * 2.0f + 4.0f * s;
        min_btn_w[i] = std::max(44.0f * s, w_i);
        total_min_w += min_btn_w[i];
    }

    ImGui::PushID(id);
    if (label && label[0]) {
        ImGui::AlignTextToFramePadding();
        SettingRowLabel(label, modified);
        float same_line_x = std::max(ImGui::GetCursorPosX() + 10.0f * s, ImGui::GetWindowWidth() * 0.40f);
        float rem_on_line = ImGui::GetWindowContentRegionMax().x - same_line_x;
        if (rem_on_line >= total_min_w) {
            ImGui::SameLine(same_line_x);
        }
    }

    float avail = std::max(80.0f * s, ImGui::GetContentRegionAvail().x);
    float btn_widths[16] = {};
    if (avail >= total_min_w) {
        float extra = (avail - total_min_w) / (float)item_count;
        for (int i = 0; i < item_count && i < 16; i++) {
            btn_widths[i] = min_btn_w[i] + extra;
        }
    } else {
        float eq_w = std::max(40.0f * s, (avail - spacing * (float)(item_count - 1)) / (float)item_count);
        for (int i = 0; i < item_count && i < 16; i++) {
            btn_widths[i] = eq_w;
        }
    }

    ImVec4 acc = t_has_pal ? t_active_pal.accent : rgba(0.22f, 0.78f, 0.90f, 1.0f);
    ImVec4 acc_h = t_has_pal ? t_active_pal.accent_hover : rgba(0.35f, 0.85f, 0.95f, 1.0f);

    for (int i = 0; i < item_count; i++) {
        if (i > 0) ImGui::SameLine(0.0f, spacing);
        if (i == 0 && GolemOverlay_ConsumeFirstContentFocus()) {
            ImGui::SetKeyboardFocusHere();
        }
        bool sel = (*current_idx == i);
        if (sel) {
            ImGui::PushStyleColor(ImGuiCol_Button, with_alpha(acc, 0.28f));
            ImGui::PushStyleColor(ImGuiCol_ButtonHovered, with_alpha(acc_h, 0.36f));
            ImGui::PushStyleColor(ImGuiCol_Text, rgba(0.98f, 0.99f, 1.0f, 1.0f));
        }
        float bw = (i < 16) ? btn_widths[i] : (54.0f * s);
        ImGui::PushStyleColor(ImGuiCol_NavCursor, ImVec4(0, 0, 0, 0));
        if (ImGui::Button(items[i], ImVec2(bw, 0.0f))) {
            if (*current_idx != i) {
                *current_idx = i;
                changed = true;
            }
        }
        ImGui::PopStyleColor();
        if (ImGui::IsItemFocused()) {
            if (i > 0) {
                GolemOverlay_NotifyFocusedItemConsumesLeft();
            }
            DrawFocusHighlightRect(ImGui::GetWindowDrawList(),
                                   ImGui::GetItemRectMin(),
                                   ImGui::GetItemRectMax(),
                                   ImGui::GetStyle().FrameRounding,
                                   s);
        }
        if (sel) ImGui::PopStyleColor(3);
        RegisterHelp(help);
    }
    ImGui::PopID();
    return changed;
}

static void lock_horizontal_nav_for_focused_item() {
    GolemOverlay_NotifyFocusedItemConsumesLeft();
#if defined(GOLEM_THEME_HAS_IMGUI_INTERNAL) && IMGUI_VERSION_NUM >= 19000
    ImGuiID item_id = ImGui::GetItemID();
    if (item_id != 0) {
        ImGui::SetKeyOwner(ImGuiKey_GamepadDpadLeft, item_id);
        ImGui::SetKeyOwner(ImGuiKey_GamepadDpadRight, item_id);
        ImGui::SetKeyOwner(ImGuiKey_GamepadLStickLeft, item_id);
        ImGui::SetKeyOwner(ImGuiKey_GamepadLStickRight, item_id);
        ImGui::SetKeyOwner(ImGuiKey_LeftArrow, item_id);
        ImGui::SetKeyOwner(ImGuiKey_RightArrow, item_id);
    }
#endif
}

static int read_horizontal_step_dir() {
    bool dec = ImGui::IsKeyPressed(ImGuiKey_GamepadDpadLeft, true) ||
               ImGui::IsKeyPressed(ImGuiKey_GamepadLStickLeft, true) ||
               ImGui::IsKeyPressed(ImGuiKey_LeftArrow, true);
    bool inc = ImGui::IsKeyPressed(ImGuiKey_GamepadDpadRight, true) ||
               ImGui::IsKeyPressed(ImGuiKey_GamepadLStickRight, true) ||
               ImGui::IsKeyPressed(ImGuiKey_RightArrow, true);
    if (dec && !inc) return -1;
    if (inc && !dec) return 1;
    return 0;
}

bool SliderFloat(const char* id,
                 const char* label,
                 float* value,
                 float min_v,
                 float max_v,
                 float step,
                 const char* fmt,
                 bool modified,
                 const char* help,
                 ImGuiSliderFlags flags) {
    if (!value) return false;
    const float s = ImGui::GetFontSize() / 16.0f;
    ImGui::PushID(id);
    ImGui::AlignTextToFramePadding();
    SettingRowLabel(label, modified);
    float ctrl_x = std::max(ImGui::GetCursorPosX() + 12.0f * s, ImGui::GetWindowWidth() * 0.42f);
    ImGui::SameLine(ctrl_x);
    ImGui::SetNextItemWidth(-1.0f);
    if (GolemOverlay_ConsumeFirstContentFocus()) {
        ImGui::SetKeyboardFocusHere();
    }
    ImGui::PushStyleColor(ImGuiCol_NavCursor, ImVec4(0, 0, 0, 0));
    bool changed = ImGui::SliderFloat("##sl", value, min_v, max_v, fmt ? fmt : "%.2f", flags);
    ImGui::PopStyleColor();
    RegisterHelp(help);

    if (ImGui::IsItemFocused()) {
        DrawFocusHighlightRect(ImGui::GetWindowDrawList(),
                               ImGui::GetItemRectMin(),
                               ImGui::GetItemRectMax(),
                               ImGui::GetStyle().FrameRounding,
                               s);
        if (!ImGui::IsItemActive()) {
            lock_horizontal_nav_for_focused_item();
            int dir = read_horizontal_step_dir();
            if (dir != 0 && step > 0.0f) {
                float next = std::clamp(*value + (float)dir * step, min_v, max_v);
                if (step >= 0.01f) {
                    next = std::clamp(std::round(next / step) * step, min_v, max_v);
                }
                if (std::fabs(next - *value) > 1e-5f) {
                    *value = next;
                    changed = true;
                }
            }
        }
    }
    ImGui::PopID();
    return changed;
}

bool SliderInt(const char* id,
               const char* label,
               int* value,
               int min_v,
               int max_v,
               int step,
               const char* fmt,
               bool modified,
               const char* help) {
    if (!value) return false;
    const float s = ImGui::GetFontSize() / 16.0f;
    ImGui::PushID(id);
    ImGui::AlignTextToFramePadding();
    SettingRowLabel(label, modified);
    float ctrl_x = std::max(ImGui::GetCursorPosX() + 12.0f * s, ImGui::GetWindowWidth() * 0.42f);
    ImGui::SameLine(ctrl_x);
    ImGui::SetNextItemWidth(-1.0f);
    if (GolemOverlay_ConsumeFirstContentFocus()) {
        ImGui::SetKeyboardFocusHere();
    }
    ImGui::PushStyleColor(ImGuiCol_NavCursor, ImVec4(0, 0, 0, 0));
    bool changed = ImGui::SliderInt("##sli", value, min_v, max_v, fmt ? fmt : "%d", ImGuiSliderFlags_AlwaysClamp);
    ImGui::PopStyleColor();
    RegisterHelp(help);

    if (ImGui::IsItemFocused()) {
        DrawFocusHighlightRect(ImGui::GetWindowDrawList(),
                               ImGui::GetItemRectMin(),
                               ImGui::GetItemRectMax(),
                               ImGui::GetStyle().FrameRounding,
                               s);
        if (!ImGui::IsItemActive()) {
            lock_horizontal_nav_for_focused_item();
            int dir = read_horizontal_step_dir();
            if (dir != 0 && step > 0) {
                int next = std::clamp(*value + dir * step, min_v, max_v);
                if (next != *value) {
                    *value = next;
                    changed = true;
                }
            }
        }
    }
    ImGui::PopID();
    return changed;
}

bool ComboRow(const char* id,
              const char* label,
              int* current_idx,
              const char* const* items,
              int item_count,
              bool modified,
              const char* help) {
    if (!current_idx || !items || item_count <= 0) return false;
    bool changed = false;
    const float s = ImGui::GetFontSize() / 16.0f;
    int clamped = std::clamp(*current_idx, 0, item_count - 1);

    ImGui::PushID(id);
    ImGui::AlignTextToFramePadding();
    SettingRowLabel(label, modified);
    float ctrl_x = std::max(ImGui::GetCursorPosX() + 12.0f * s, ImGui::GetWindowWidth() * 0.42f);
    ImGui::SameLine(ctrl_x);
    ImGui::SetNextItemWidth(-1.0f);
    if (GolemOverlay_ConsumeFirstContentFocus()) {
        ImGui::SetKeyboardFocusHere();
    }
    ImGui::PushStyleColor(ImGuiCol_NavCursor, ImVec4(0, 0, 0, 0));
    bool open = ImGui::BeginCombo("##cmb", items[clamped]);
    RegisterHelp(help);

    if (open) {
        ImGui::PushStyleColor(ImGuiCol_NavCursor, rgba(0.22f, 0.74f, 0.97f, 0.95f));
        for (int i = 0; i < item_count; i++) {
            bool sel = (i == clamped);
            if (ImGui::Selectable(items[i], sel)) {
                if (*current_idx != i) {
                    *current_idx = i;
                    changed = true;
                }
            }
            if (sel) ImGui::SetItemDefaultFocus();
        }
        ImGui::PopStyleColor();
        ImGui::EndCombo();
    }
    ImGui::PopStyleColor();

    if (!open && ImGui::IsItemFocused()) {
        DrawFocusHighlightRect(ImGui::GetWindowDrawList(),
                               ImGui::GetItemRectMin(),
                               ImGui::GetItemRectMax(),
                               ImGui::GetStyle().FrameRounding,
                               s);
        if (!ImGui::IsPopupOpen(nullptr, ImGuiPopupFlags_AnyPopupId)) {
            lock_horizontal_nav_for_focused_item();
            int dir = read_horizontal_step_dir();
            if (dir != 0) {
                int next = std::clamp(clamped + dir, 0, item_count - 1);
                if (next != *current_idx) {
                    *current_idx = next;
                    changed = true;
                }
            }
        }
    }
    ImGui::PopID();
    return changed;
}

static bool t_drawer_open_stack[16] = {};
static int t_drawer_depth = 0;

static void push_drawer_state(bool opened_child) {
    if (t_drawer_depth < 16) {
        t_drawer_open_stack[t_drawer_depth] = opened_child;
    }
    t_drawer_depth++;
}

bool BeginDrawer(const char* id, const char* label, bool default_open, const char* help) {
    const float s = ImGui::GetFontSize() / 16.0f;
    ImGui::PushID(id);
    ImGuiStorage* storage = ImGui::GetStateStorage();
    ImGuiID state_id = ImGui::GetID("##drawer_open");
    ImGuiID def_id = ImGui::GetID("##drawer_def");
    int prev_def = storage->GetInt(def_id, -1);
    int open_int = storage->GetInt(state_id, -1);
    if (open_int < 0 || (default_open && prev_def == 0)) {
        open_int = default_open ? 1 : 0;
        storage->SetInt(state_id, open_int);
    }
    storage->SetInt(def_id, default_open ? 1 : 0);
    bool is_open = (open_int != 0);

    const float hdr_h = ImGui::GetFrameHeight() + 4.0f * s;
    const float w = std::max(120.0f * s, ImGui::GetContentRegionAvail().x);
    if (GolemOverlay_ConsumeFirstContentFocus()) {
        ImGui::SetKeyboardFocusHere();
    }
    ImGuiButtonFlags btn_flags = ImGuiButtonFlags_None;
#if IMGUI_VERSION_NUM >= 19100
    btn_flags |= ImGuiButtonFlags_EnableNav;
#endif
    ImGui::PushStyleColor(ImGuiCol_NavCursor, ImVec4(0, 0, 0, 0));
    bool toggled = ImGui::InvisibleButton("##drawer_hdr", ImVec2(w, hdr_h), btn_flags);
    ImGui::PopStyleColor();
    if (toggled) {
        is_open = !is_open;
        storage->SetInt(state_id, is_open ? 1 : 0);
    }
    RegisterHelp(help);

    const ImVec2 p0 = ImGui::GetItemRectMin();
    const ImVec2 p1 = ImGui::GetItemRectMax();
    const bool hovered = ImGui::IsItemHovered();
    const bool focused = ImGui::IsItemFocused();
    ImDrawList* dl = ImGui::GetWindowDrawList();
    float rnd = ImGui::GetStyle().ChildRounding;
    ImVec4 bg = t_has_pal ? (hovered || focused ? t_active_pal.control_hover : t_active_pal.card_bg)
                          : rgba(0.11f, 0.13f, 0.16f, 0.96f);
    ImVec4 bd = t_has_pal ? t_active_pal.card_border : rgba(0.24f, 0.27f, 0.34f, 0.7f);
    ImVec4 acc = t_has_pal ? t_active_pal.accent : rgba(0.22f, 0.78f, 0.90f, 1.0f);
    ImVec4 fg = t_has_pal ? t_active_pal.text_primary : rgba(0.94f, 0.95f, 0.98f, 1.0f);

    dl->AddRectFilled(p0, p1, ImGui::ColorConvertFloat4ToU32(bg), rnd);
    dl->AddRect(p0, p1, ImGui::ColorConvertFloat4ToU32(bd), rnd);
    if (focused) {
        DrawFocusHighlightRect(dl, p0, p1, rnd, s);
    }

    float cx = p0.x + 14.0f * s;
    float cy = (p0.y + p1.y) * 0.5f;
    float tr = 4.5f * s;
    ImU32 chev_col = ImGui::ColorConvertFloat4ToU32(acc);
    if (is_open) {
        dl->AddTriangleFilled(ImVec2(cx - tr, cy - tr * 0.5f), ImVec2(cx + tr, cy - tr * 0.5f), ImVec2(cx, cy + tr * 0.75f), chev_col);
    } else {
        dl->AddTriangleFilled(ImVec2(cx - tr * 0.5f, cy - tr), ImVec2(cx + tr * 0.75f, cy), ImVec2(cx - tr * 0.5f, cy + tr), chev_col);
    }

    if (ImFont* bold_f = GetBoldFont()) ImGui::PushFont(bold_f, 0.0f);
    dl->AddText(ImVec2(p0.x + 28.0f * s, cy - ImGui::GetTextLineHeight() * 0.5f), ImGui::ColorConvertFloat4ToU32(fg), label);
    if (GetBoldFont()) ImGui::PopFont();

    if (!is_open) {
        ImGui::PopID();
        ImGui::Spacing();
        push_drawer_state(false);
        return false;
    }

    ImGui::PushStyleVar(ImGuiStyleVar_ChildRounding, rnd);
    ImGuiChildFlags cflags = ImGuiChildFlags_Borders | ImGuiChildFlags_AutoResizeY | ImGuiChildFlags_AlwaysUseWindowPadding;
#if IMGUI_VERSION_NUM >= 19090
    cflags |= ImGuiChildFlags_NavFlattened;
#endif
    if (!ImGui::BeginChild("##drawer_body", ImVec2(-1.0f, 0.0f), cflags)) {
        ImGui::PopStyleVar();
        ImGui::EndChild();
        ImGui::PopID();
        push_drawer_state(false);
        return false;
    }
    ImGui::PopStyleVar();
    push_drawer_state(true);
    return true;
}

void EndDrawer() {
    bool was_open = false;
    if (t_drawer_depth > 0) {
        t_drawer_depth--;
        was_open = (t_drawer_depth < 16) ? t_drawer_open_stack[t_drawer_depth] : false;
    }
    if (was_open) {
        ImGui::EndChild();
        ImGui::PopID();
        ImGui::Spacing();
    }
}

void DrawControllerVisualizer(const GolemPadLiveState& pad, float deadzone, GolemPlatform platform, const GolemPalette& pal) {
    const float s = ImGui::GetFontSize() / 16.0f;
    const float w = std::max(340.0f * s, ImGui::GetContentRegionAvail().x);
    const float h = 144.0f * s;
    ImVec2 p = ImGui::GetCursorScreenPos();
    ImGui::Dummy(ImVec2(w, h));
    ImDrawList* dl = ImGui::GetWindowDrawList();

    ImU32 col_bg    = ImGui::ColorConvertFloat4ToU32(rgba(0.075f, 0.086f, 0.110f, 0.95f));
    ImU32 col_bd    = ImGui::ColorConvertFloat4ToU32(pal.card_border);
    ImU32 col_muted = ImGui::ColorConvertFloat4ToU32(pal.text_muted);
    ImU32 col_text  = ImGui::ColorConvertFloat4ToU32(pal.text_primary);
    ImU32 col_acc   = ImGui::ColorConvertFloat4ToU32(pal.accent);
    ImU32 col_off   = ImGui::ColorConvertFloat4ToU32(pal.control_bg);

    dl->AddRectFilled(p, ImVec2(p.x + w, p.y + h), col_bg, 8.0f * s);
    dl->AddRect(p, ImVec2(p.x + w, p.y + h), col_bd, 8.0f * s);

    auto draw_stick = [&](ImVec2 center, float radius, float sx, float sy, const char* cap) {
        dl->AddCircleFilled(center, radius, col_off, 28);
        dl->AddCircle(center, radius, col_bd, 28, std::max(1.2f, 1.2f * s));
        float dz_r = radius * std::clamp(deadzone, 0.0f, 0.8f);
        if (dz_r > 2.0f) {
            dl->AddCircle(center, dz_r, ImGui::ColorConvertFloat4ToU32(with_alpha(pal.warning, 0.55f)), 24, std::max(1.0f, 1.0f * s));
        }
        dl->AddLine(ImVec2(center.x - radius, center.y), ImVec2(center.x + radius, center.y), IM_COL32(255, 255, 255, 22), 1.0f);
        dl->AddLine(ImVec2(center.x, center.y - radius), ImVec2(center.x, center.y + radius), IM_COL32(255, 255, 255, 22), 1.0f);

        float mag = std::sqrt(sx * sx + sy * sy);
        float cx = sx, cy = sy;
        if (mag > 1.0f) { cx /= mag; cy /= mag; }
        ImVec2 dot(center.x + cx * (radius - 4.0f * s), center.y - cy * (radius - 4.0f * s));
        bool outside_dz = mag >= deadzone;
        dl->AddCircleFilled(dot, 5.5f * s, outside_dz ? col_acc : col_muted);
        dl->AddText(ImVec2(center.x - ImGui::CalcTextSize(cap).x * 0.5f, center.y + radius + 4.0f * s), col_muted, cap);
    };

    float stick_r = 34.0f * s;
    float stick_y = p.y + 66.0f * s;
    draw_stick(ImVec2(p.x + w * 0.13f, stick_y), stick_r, pad.lx, pad.ly, "Left Stick");
    if (pad.has_right_stick) {
        draw_stick(ImVec2(p.x + w * 0.34f, stick_y), stick_r, pad.rx, pad.ry,
                   platform == GolemPlatform::N64 ? "Right / C" : "Right Stick");
    }

    auto draw_btn = [&](ImVec2 center, float r, bool active, const char* lbl) {
        dl->AddCircleFilled(center, r, active ? col_acc : col_off, 18);
        dl->AddCircle(center, r, active ? col_acc : col_bd, 18, std::max(1.0f, 1.0f * s));
        ImVec2 ts = ImGui::CalcTextSize(lbl);
        dl->AddText(ImVec2(center.x - ts.x * 0.5f, center.y - ts.y * 0.5f),
                    active ? IM_COL32(12, 16, 22, 255) : col_text, lbl);
    };

    /* D-Pad */
    ImVec2 dc(p.x + w * 0.55f, p.y + 72.0f * s);
    float dr = 11.0f * s;
    float doff = 19.0f * s;
    draw_btn(ImVec2(dc.x, dc.y - doff), dr, (pad.buttons_mask & (1u << 10)) != 0, "U");
    draw_btn(ImVec2(dc.x, dc.y + doff), dr, (pad.buttons_mask & (1u << 11)) != 0, "D");
    draw_btn(ImVec2(dc.x - doff, dc.y), dr, (pad.buttons_mask & (1u << 12)) != 0, "L");
    draw_btn(ImVec2(dc.x + doff, dc.y), dr, (pad.buttons_mask & (1u << 13)) != 0, "R");

    /* Face Buttons */
    ImVec2 fc(p.x + w * 0.86f, p.y + 72.0f * s);
    const char* f_down  = (platform == GolemPlatform::N64) ? "A" : "X";
    const char* f_right = (platform == GolemPlatform::N64) ? "C>" : "O";
    const char* f_left  = (platform == GolemPlatform::N64) ? "B" : "Sq";
    const char* f_up    = (platform == GolemPlatform::N64) ? "C<" : "Tri";
    draw_btn(ImVec2(fc.x, fc.y + doff), dr, (pad.buttons_mask & (1u << 0)) != 0, f_down);
    draw_btn(ImVec2(fc.x + doff, fc.y), dr, (pad.buttons_mask & (1u << 1)) != 0, f_right);
    draw_btn(ImVec2(fc.x - doff, fc.y), dr, (pad.buttons_mask & (1u << 2)) != 0, f_left);
    draw_btn(ImVec2(fc.x, fc.y - doff), dr, (pad.buttons_mask & (1u << 3)) != 0, f_up);

    /* Center Start / Select & Shoulder / Triggers */
    float mid_x = (dc.x + fc.x) * 0.5f;
    if (mid_x - dc.x > 46.0f * s) {
        draw_btn(ImVec2(mid_x - 16.0f * s, p.y + 72.0f * s), 10.0f * s, (pad.buttons_mask & (1u << 6)) != 0, "Sel");
        draw_btn(ImVec2(mid_x + 16.0f * s, p.y + 72.0f * s), 10.0f * s, (pad.buttons_mask & (1u << 7)) != 0, "St");
    }

    auto draw_trigger = [&](float x, float y, float bar_w, float val, bool shoulder_btn, const char* lbl) {
        dl->AddText(ImVec2(x, y), shoulder_btn ? col_acc : col_muted, lbl);
        float bx = x + ImGui::CalcTextSize(lbl).x + 8.0f * s;
        dl->AddRectFilled(ImVec2(bx, y + 4.0f * s), ImVec2(bx + bar_w, y + 12.0f * s), col_off, 3.0f * s);
        float fill = std::clamp(val, 0.0f, 1.0f);
        if (fill > 0.01f) {
            dl->AddRectFilled(ImVec2(bx, y + 4.0f * s), ImVec2(bx + bar_w * fill, y + 12.0f * s), col_acc, 3.0f * s);
        }
    };
    draw_trigger(p.x + w * 0.48f, p.y + 12.0f * s, 64.0f * s, pad.lt, (pad.buttons_mask & (1u << 4)) != 0,
                 platform == GolemPlatform::N64 ? "L/Z" : "LT");
    draw_trigger(p.x + w * 0.74f, p.y + 12.0f * s, 64.0f * s, pad.rt, (pad.buttons_mask & (1u << 5)) != 0,
                 platform == GolemPlatform::N64 ? "R/Z" : "RT");
}

} // namespace GolemUI
