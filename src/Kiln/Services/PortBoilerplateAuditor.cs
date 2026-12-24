using System.Text;
using System.Text.Json;
using DecompObserver.Models;

namespace DecompObserver.Services;

public static class PortBoilerplateAuditor
{
    private static readonly string[] ExcludeExeSubstrs = ["test", "compiler", "tool", "glslang", "bench", "sampler", "replay", "a.exe"];

    public const int Ps2StandardCapabilityCount = 13;
    public const int N64StandardCapabilityCount = 14;
    public const int Ps1StandardCapabilityCount = 9;

    private static readonly string[] MenuMouseTokens =
    [
        "MenuMouse",
        "menu_mouse",
        "port_controls_menu_mouse",
        "menu_cursor_visible",
        "WindowToVirtualUI",
        "WindowToN64",
        "menu_accept_edge"
    ];

    private static readonly string[] CursorTokens =
    [
        "SDL_CreateColorCursor",
        "Cursor_Init",
        "Cursor_Update",
        "cursor_tex",
        "menu_cursor_visible"
    ];

    private static readonly string[] IntroSkipTokens =
    [
        "FeedIntroKey",
        "intro_skip",
        "IntroSkip",
        "skip_intro",
        "handle_opening_intro_advance",
        "handle_rare_intro",
        "is_skippable_intro_state",
        "intro_advance",
        "g_pending_title_intro_skip"
    ];

    public static PortBoilerplateReport AuditPs2Port(string gameTitle, string? portDir)
    {
        if (string.IsNullOrWhiteSpace(portDir) || !Directory.Exists(portDir))
        {
            return new PortBoilerplateReport
            {
                GameTitle = gameTitle,
                PlatformLabel = "PS2 Native PC Port (Golem Standard)",
                PortName = "None",
                WiredCount = 0,
                TotalCount = Ps2StandardCapabilityCount
            };
        }

        HashSet<string> gameTokens = ScanCodeTreeForTokens(
            [Path.Combine(portDir, "patches"), Path.Combine(portDir, "game")],
            ["port_widescreen(", "applyViewScreenMatrix(", "scePadRead", "sceMcGetInfo", "port_quick_write(", "port_sdrdrv"],
            out _);
        HashSet<string> uxTokens = ScanCodeTreeForTokens(
            [Path.Combine(portDir, "patches"), Path.Combine(portDir, "game"), Path.Combine(portDir, "port")],
            [.. MenuMouseTokens, .. CursorTokens, .. IntroSkipTokens],
            out _);
        bool hasMenuMouse = ContainsAny(uxTokens, MenuMouseTokens) && ContainsAny(uxTokens, CursorTokens);
        bool hasIntroSkip = ContainsAny(uxTokens, IntroSkipTokens);
        string overlayTxt = SafeReadText(Path.Combine(portDir, "port", "overlay", "overlay.cpp"));
        string videoTxt = SafeReadText(Path.Combine(portDir, "port", "platform", "video.c"));
        string kernelTxt = SafeReadText(Path.Combine(portDir, "port", "platform", "kernel.c"));
        string settingsH = SafeReadText(Path.Combine(portDir, "port", "include", "port", "settings.h"));
        bool overlayHasTextInput = overlayTxt.Contains("InputText", StringComparison.Ordinal);
        bool overlayHasMultiline = overlayTxt.Contains("InputTextMultiline", StringComparison.Ordinal);
        bool sdlStopsTextInput = videoTxt.Contains("SDL_StopTextInput", StringComparison.Ordinal);
        bool overlayStartsTextInput = overlayTxt.Contains("SDL_StartTextInput", StringComparison.Ordinal);
        bool overlayTextInputSafe = !(overlayHasTextInput && sdlStopsTextInput) || overlayStartsTextInput;
        bool overlayMultilineWrapSafe = !overlayHasMultiline || overlayTxt.Contains("CallbackEdit", StringComparison.Ordinal);
        bool hasDecompDir = Directory.Exists(Path.Combine(portDir, "decomp"));
        bool hasLinkedGameCode = HasLinkedPs2GameCode(portDir);
        string? mainExe = FindMainExe(portDir);

        PortCapabilityItem Ps2Check(string cat, string name, bool rawOk, string okDetail, string needs)
            => hasLinkedGameCode
                ? Check(cat, name, rawOk, okDetail, needs)
                : Check(cat, name, false, okDetail, rawOk
                    ? "Link real game code (decomp/src/game/*.c or game/recomp_bridge/) — runtime boilerplate alone is a Step-0 scaffold"
                    : needs);

        var caps = new List<PortCapabilityItem>
        {
            Ps2Check("Display", "Display mode & Render resolution",
                File.Exists(Path.Combine(portDir, "port", "platform", "present_vk.cpp"))
                && (overlayTxt.Contains("Display mode", StringComparison.OrdinalIgnoreCase)
                    || overlayTxt.Contains("Resolution", StringComparison.OrdinalIgnoreCase)
                    || overlayTxt.Contains("Sharpen", StringComparison.Ordinal)),
                "present_vk.cpp + display mode & render resolution",
                "Add display mode, render resolution & Vulkan presenter"),

            Ps2Check("Display", "Frame rate & VSync",
                File.Exists(Path.Combine(portDir, "port", "platform", "video.c"))
                && (overlayTxt.Contains("Frame rate", StringComparison.OrdinalIgnoreCase)
                    || overlayTxt.Contains("Pictures a second", StringComparison.Ordinal)),
                "video.c + Native/30/60/120/240 FPS & VSync",
                "Wire video.c frame pacing & VSync"),

            Ps2Check("Graphics", "Hardware PC renderer (Res / MSAA)",
                File.Exists(Path.Combine(portDir, "port", "gs", "pc", "pcr.cpp"))
                && overlayTxt.Contains("Resolution", StringComparison.OrdinalIgnoreCase)
                && overlayTxt.Contains("MSAA", StringComparison.OrdinalIgnoreCase),
                "pcr.cpp + render resolution & MSAA",
                "Enable port/gs/pc/pcr.cpp + resolution & MSAA options"),

            Ps2Check("Graphics", "Widescreen (16:9)",
                (overlayTxt.Contains("Widescreen", StringComparison.OrdinalIgnoreCase)
                    || settingsH.Contains("widescreen", StringComparison.OrdinalIgnoreCase))
                && (gameTokens.Contains("port_widescreen(")
                    || gameTokens.Contains("applyViewScreenMatrix(")),
                "port_widescreen / aspect projection wired",
                "Hook port_widescreen() into game projection matrix"),

            Ps2Check("Controls", "Gamepad mapping (XInput / DirectInput)",
                File.Exists(Path.Combine(portDir, "port", "sdk", "controls.c"))
                && (gameTokens.Contains("scePadRead")
                    || (hasDecompDir && File.Exists(Path.Combine(portDir, "patches", "game", "input.patch")))),
                "controls.c + standard PS2↔Gamepad scePadRead",
                "Route scePadRead through port/sdk/controls.c (XInput / DirectInput)"),

            Ps2Check("Controls", "Mouse Menus & Intro Skips",
                hasMenuMouse && hasIntroSkip,
                "Point-and-click menus, auto-hide cursor & click/key intro skips",
                DescribeMenuMouseAndIntroNeeds(hasMenuMouse, hasIntroSkip)),

            Ps2Check("Controls", "In-game Settings Overlay (F1)",
                File.Exists(Path.Combine(portDir, "port", "overlay", "overlay.cpp"))
                && !string.IsNullOrWhiteSpace(overlayTxt)
                && overlayTextInputSafe
                && overlayMultilineWrapSafe,
                "port/overlay/overlay.cpp (F1 settings menu)",
                !overlayTextInputSafe
                    ? "Toggle SDL_StartTextInput() / SDL_StopTextInput() with ImGui::GetIO().WantTextInput in overlay.cpp (video.c disables SDL text input)"
                    : !overlayMultilineWrapSafe
                        ? "Add word-wrap ImGuiInputTextFlags_CallbackEdit callback to InputTextMultiline (e.g. F12 Bug Report note) in overlay.cpp"
                        : "Wire F1 settings overlay in port/overlay/overlay.cpp"),

            Ps2Check("Saves & MC", "8 MB Folder Memory Card (libmc)",
                File.Exists(Path.Combine(portDir, "port", "sdk", "libmc.c"))
                && (gameTokens.Contains("sceMcGetInfo")
                    || File.Exists(Path.Combine(portDir, "patches", "game", "core.patch"))),
                "8,000-cluster folder libmc + sceMcGetInfo wired",
                "Wire sceMc* calls to port/sdk/libmc.c"),

            Ps2Check("Saves & MC", "Quick Save / Quick Load (F5 / F9)",
                File.Exists(Path.Combine(portDir, "port", "platform", "savestate.c"))
                || File.Exists(Path.Combine(portDir, "game", "quicksave.c"))
                || gameTokens.Contains("port_quick_write("),
                "Single-slot F5 Quick Save / F9 Quick Load wired",
                "Wire single-slot Quick Save (F5) / Quick Load (F9)"),

            Ps2Check("System", "Audio driver + Volume / Mute",
                File.Exists(Path.Combine(portDir, "port", "audio", "output.c"))
                && overlayTxt.Contains("Audio", StringComparison.Ordinal)
                && (gameTokens.Contains("port_sdrdrv")
                    || File.Exists(Path.Combine(portDir, "patches", "game", "core.patch"))),
                "SPU2/SDR audio output + Master Volume / Mute",
                "Wire game IOP/SDR audio calls to port/audio/"),

            Ps2Check("System", "Portable settings.json & Auto-ISO",
                settingsH.Contains("port_default_disc_path", StringComparison.Ordinal)
                && File.Exists(Path.Combine(portDir, "port", "overlay", "settings.c")),
                "settings.c + port_default_disc_path()",
                "Wire port/overlay/settings.c & port_default_disc_path()"),

            Ps2Check("System", "Fast-Forward (F8)",
                kernelTxt.Contains("port_fast_forward", StringComparison.Ordinal)
                && overlayTxt.Contains("port_fast_forward", StringComparison.Ordinal),
                "F8 3x EE clock fast-forward + F1 speed/audio controls",
                "Wire F8 emulator-style fast-forward (kernel EE clock, video present throttle, audio lockstep, F1 speed/audio)"),

            Check("System", "Built PC executable",
                hasLinkedGameCode && mainExe is not null,
                mainExe is not null ? Path.GetFileName(mainExe) : "None",
                !hasLinkedGameCode && mainExe is not null
                    ? $"Link real game code into {Path.GetFileName(mainExe)} (currently a Step-0 bootstrap stub only)"
                    : "Build PC port executable under out/")
        };

        string settingsJson = Path.Combine(portDir, "userdata", "settings.json");
        string memcardDir = Path.Combine(portDir, "userdata", "memcard");
        string? vanillaExe = FindVanillaExe(portDir);
        ReadGameplayModsManifest(portDir, out string? modsManifest, out List<string> modNames);

        return new PortBoilerplateReport
        {
            GameTitle = gameTitle,
            PlatformLabel = "PS2 Native PC Port (Golem Standard)",
            PortName = Path.GetFileName(portDir),
            PortDir = portDir,
            SettingsJsonPath = settingsJson,
            MemcardDir = memcardDir,
            PortLogPath = PortLogService.ResolveLogPath(portDir),
            ExePath = hasLinkedGameCode ? mainExe : null,
            VanillaExePath = hasLinkedGameCode ? vanillaExe : null,
            ModsManifestPath = modsManifest,
            GameplayModCount = modNames.Count,
            GameplayModNames = modNames,
            WiredCount = caps.Count(c => c.IsWired),
            TotalCount = caps.Count,
            Capabilities = caps
        };
    }

    public static PortBoilerplateReport AuditPs1Port(string gameTitle, string? portDir)
    {
        if (string.IsNullOrWhiteSpace(portDir) || !Directory.Exists(portDir))
        {
            return new PortBoilerplateReport
            {
                GameTitle = gameTitle,
                PlatformLabel = "PS1 Native PC Port",
                PortName = "None",
                WiredCount = 0,
                TotalCount = Ps1StandardCapabilityCount
            };
        }

        HashSet<string> srcTokens = ScanCodeTreeForTokens(
            [Path.Combine(portDir, "src"), Path.Combine(portDir, "include")],
            ["pc_wide", .. MenuMouseTokens, .. CursorTokens, .. IntroSkipTokens],
            out _);
        bool hasMenuMouse = ContainsAny(srcTokens, MenuMouseTokens) && ContainsAny(srcTokens, CursorTokens);
        bool hasIntroSkip = ContainsAny(srcTokens, IntroSkipTokens);
        string pcConfig = SafeReadText(Path.Combine(portDir, "src", "pc_config.c"));
        string psyxRender = SafeReadText(Path.Combine(portDir, "PsyCross", "src", "render", "PsyX_render.cpp"));
        string psyxPad = SafeReadText(Path.Combine(portDir, "PsyCross", "src", "pad", "PsyX_pad.cpp"));
        bool hasExe = Directory.EnumerateFiles(portDir, "*.exe", SearchOption.AllDirectories)
            .Any(e => !Path.GetFileName(e).Equals("7za.exe", StringComparison.OrdinalIgnoreCase));

        var caps = new List<PortCapabilityItem>
        {
            Check("Display", "Borderless / Fullscreen window", pcConfig.Contains("fullscreen", StringComparison.Ordinal), "pc_config.c fullscreen/window", "Add window & fullscreen config"),
            Check("Display", "VSync & Frame Rate cap", pcConfig.Contains("fpsCap", StringComparison.Ordinal) && pcConfig.Contains("vsync", StringComparison.Ordinal), "pc_config.c vsync + fpsCap", "Add vsync & FPS cap options"),
            Check("Graphics", "Hardware PC renderer (PsyCross)", !string.IsNullOrEmpty(psyxRender) && Directory.Exists(Path.Combine(portDir, "PsyCross")), "PsyCross OpenGL backend", "Connect PsyCross renderer"),
            Check("Graphics", "Widescreen (16:9)", pcConfig.Contains("widescreenMode", StringComparison.Ordinal) || srcTokens.Contains("pc_wide"), "Hor+ widescreen projection", "Add Hor+ widescreen hooks"),
            Check("Controls", "Gamepad / SDL controller", !string.IsNullOrEmpty(psyxPad) && pcConfig.Contains("controllerMovement", StringComparison.Ordinal), "PsyX_pad + analog/dpad controller", "Route controller input via PsyX_pad"),
            Check("Controls", "Mouse Menus & Intro Skips", hasMenuMouse && hasIntroSkip, "Point-and-click menus, auto-hide cursor & click/key intro skips", DescribeMenuMouseAndIntroNeeds(hasMenuMouse, hasIntroSkip)),
            Check("Saves & MC", "Quick Save / Quick Load", File.Exists(Path.Combine(portDir, "src", "pc_quicksave.c")), "src/pc_quicksave.c", "Wire pc_quicksave.c"),
            Check("System", "Audio / XA / FMV volume config", File.Exists(Path.Combine(portDir, "src", "pc_audio_config.c")) && pcConfig.Contains("xaVolume", StringComparison.Ordinal), "pc_audio_config.c + XA/FMV volume", "Wire pc_audio_config"),
            Check("System", "Settings / Launcher & Build", Directory.Exists(Path.Combine(portDir, "launcher")) && (hasExe || Directory.Exists(Path.Combine(portDir, "cmake"))), "launcher + CMakeLists", "Configure CMake/launcher build")
        };

        string? mainExe = FindMainExe(portDir);
        string? vanillaExe = FindVanillaExe(portDir);
        ReadGameplayModsManifest(portDir, out string? modsManifest, out List<string> modNames);

        return new PortBoilerplateReport
        {
            GameTitle = gameTitle,
            PlatformLabel = "PS1 Native PC Port (PsyCross Standard)",
            PortName = Path.GetFileName(portDir),
            PortDir = portDir,
            PortLogPath = PortLogService.ResolveLogPath(portDir),
            ExePath = mainExe,
            VanillaExePath = vanillaExe,
            ModsManifestPath = modsManifest,
            GameplayModCount = modNames.Count,
            GameplayModNames = modNames,
            WiredCount = caps.Count(c => c.IsWired),
            TotalCount = caps.Count,
            Capabilities = caps
        };
    }

    public static PortBoilerplateReport AuditN64Port(string gameTitle, string? portDir)
    {
        if (string.IsNullOrWhiteSpace(portDir) || !Directory.Exists(portDir))
        {
            return new PortBoilerplateReport
            {
                GameTitle = gameTitle,
                PlatformLabel = "N64 Native PC Port (N64ModernRuntime + RT64)",
                PortName = "None",
                WiredCount = 0,
                TotalCount = N64StandardCapabilityCount
            };
        }

        string cmakeTxt = SafeReadText(Path.Combine(portDir, "CMakeLists.txt"));
        string portSubdir = Path.Combine(portDir, "port");
        string recompSubdir = Path.Combine(portDir, "recomp");
        string testsSubdir = Path.Combine(portDir, "tests");

        HashSet<string> portTokens = ScanCodeTreeForTokens(
            [portSubdir],
            [
                "recomp::start",
                "recomp::register_game",
                "recomp::overlays::register_overlays",
                "ultramodern::renderer::RendererContext",
                "RendererContext",
                "RT64::Application",
                "send_dl",
                "update_screen",
                "recomp::rsp::set_callbacks",
                "get_rsp_microcode",
                "RspUcodeFunc",
                "RspExitReason",
                "audio_callbacks_t",
                "SDL_OpenAudioDevice",
                "ultramodern::input::callbacks_t",
                "swap_z_and_l",
                "swap_left_stick_and_dpad",
                "\"Retro N64\"",
                "\"default\"",
                "TwineControls_MapXboxToN64",
                "\"Custom\"",
                "TWINE_PROFILE_CUSTOM",
                "set_rom_contents",
                "port_default_rom_path",
                "select_rom",
                ".v64",
                "InputText",
                "SDL_StartTextInput",
                "SDL_StopTextInput",
                "SDLK_F1",
                "SDL_SCANCODE_F1",
                "ImGui",
                "SDLK_F5",
                "SDL_SCANCODE_F5",
                "SDLK_F8",
                "SDL_SCANCODE_F8",
                "SDLK_F9",
                "SDL_SCANCODE_F9",
                "SDLK_F11",
                "SDL_SCANCODE_F11",
                "SDLK_F12",
                "SDL_SCANCODE_F12",
                "savestate_capture_rdram",
                "savestate_restore_rdram",
                "set_speed_multiplier",
                "userdata/memcard",
                "SaveType",
                "change_save_file",
                "ControllerAndRumblePak",
                "set_rumble",
                "SetRumble",
                "SDL_GameControllerRumble",
                "SDL_INIT_HAPTIC",
                "register_config_path",
                .. MenuMouseTokens,
                .. CursorTokens,
                .. IntroSkipTokens
            ],
            out _);

        bool hasOverlayFileOrOverlayCode = File.Exists(Path.Combine(portDir, "recomp", "generated", "recomp_overlays.inl"))
            || File.Exists(Path.Combine(portDir, "recomp", "recomp_overlays.inl"))
            || HasCodeFiles(recompSubdir);

        bool hasCmakeLinks = cmakeTxt.Contains("ultramodern", StringComparison.Ordinal)
            && cmakeTxt.Contains("librecomp", StringComparison.Ordinal)
            && cmakeTxt.Contains("rt64", StringComparison.Ordinal);

        bool hasRuntime = (portTokens.Contains("recomp::start")
                && portTokens.Contains("recomp::register_game")
                && portTokens.Contains("recomp::overlays::register_overlays"))
            && hasOverlayFileOrOverlayCode;

        bool hasRt64 = (portTokens.Contains("ultramodern::renderer::RendererContext")
                || portTokens.Contains("RendererContext"))
            && (portTokens.Contains("RT64::Application")
                || portTokens.Contains("send_dl"))
            && portTokens.Contains("update_screen");

        bool hasRspCallbacks = portTokens.Contains("recomp::rsp::set_callbacks")
            || portTokens.Contains("get_rsp_microcode");
        bool hasRspUcode = hasRspCallbacks
            && (portTokens.Contains("RspUcodeFunc")
                || portTokens.Contains("RspExitReason")
                || ScanCodeTreeForTokens([recompSubdir], ["RspExitReason"], out _).Contains("RspExitReason"));

        bool hasAudio = portTokens.Contains("audio_callbacks_t")
            && portTokens.Contains("SDL_OpenAudioDevice");

        bool hasControls = portTokens.Contains("ultramodern::input::callbacks_t")
            && portTokens.Contains("swap_z_and_l")
            && portTokens.Contains("swap_left_stick_and_dpad")
            && (portTokens.Contains("\"Retro N64\"")
                || portTokens.Contains("\"default\"")
                || portTokens.Contains("TwineControls_MapXboxToN64"))
            && (portTokens.Contains("\"Custom\"")
                || portTokens.Contains("TWINE_PROFILE_CUSTOM"));

        bool noRetailRomCopied = !Directory.EnumerateFiles(portDir, "*.*", SearchOption.AllDirectories)
            .Any(f =>
            {
                string ext = Path.GetExtension(f).ToLowerInvariant();
                return ext is ".z64" or ".v64" or ".n64";
            });
        bool hasRomLoader = noRetailRomCopied
            && portTokens.Contains("set_rom_contents")
            && (portTokens.Contains("port_default_rom_path")
                || portTokens.Contains("select_rom")
                || portTokens.Contains(".v64"));

        bool overlayHasTextInput = portTokens.Contains("InputText");
        bool overlayStartsTextInput = portTokens.Contains("SDL_StartTextInput");
        bool overlayStopsTextInput = portTokens.Contains("SDL_StopTextInput");
        bool overlayTextSafe = !overlayHasTextInput || (overlayStartsTextInput && overlayStopsTextInput);
        bool hasOverlay = (portTokens.Contains("SDLK_F1")
                || portTokens.Contains("SDL_SCANCODE_F1")
                || portTokens.Contains("ImGui"))
            && overlayTextSafe;

        bool hasHotkeys = (portTokens.Contains("SDLK_F5") || portTokens.Contains("SDL_SCANCODE_F5"))
            && (portTokens.Contains("SDLK_F8") || portTokens.Contains("SDL_SCANCODE_F8"))
            && (portTokens.Contains("SDLK_F9") || portTokens.Contains("SDL_SCANCODE_F9"))
            && (portTokens.Contains("SDLK_F11") || portTokens.Contains("SDL_SCANCODE_F11"))
            && (portTokens.Contains("SDLK_F12") || portTokens.Contains("SDL_SCANCODE_F12"))
            && portTokens.Contains("savestate_capture_rdram")
            && portTokens.Contains("savestate_restore_rdram")
            && portTokens.Contains("set_speed_multiplier");

        bool hasMenuMouse = ContainsAny(portTokens, MenuMouseTokens) && ContainsAny(portTokens, CursorTokens);
        bool hasIntroSkip = ContainsAny(portTokens, IntroSkipTokens);
        bool hasComboPak = portTokens.Contains("ControllerAndRumblePak")
            && (portTokens.Contains("set_rumble") || portTokens.Contains("SetRumble"))
            && (portTokens.Contains("SDL_GameControllerRumble") || portTokens.Contains("SDL_INIT_HAPTIC"))
            && (portTokens.Contains("register_config_path") || portTokens.Contains("userdata/memcard"));

        bool hasPersistence = File.Exists(Path.Combine(portDir, "userdata", "settings.json"))
            && (portTokens.Contains("userdata/memcard")
                || portTokens.Contains("SaveType")
                || portTokens.Contains("change_save_file"));

        HashSet<string> testTokens = ScanCodeTreeForTokens([testsSubdir], ["swap_z_and_l", "ASSERT"], out _);
        bool hasTests = testTokens.Contains("swap_z_and_l") || testTokens.Contains("ASSERT");

        string? mainExe = FindMainExe(portDir);
        bool hasSdlDll = File.Exists(Path.Combine(portDir, "out", "SDL2.dll"));

        var caps = new List<PortCapabilityItem>
        {
            Check("Runtime", "CMake Toolchain Build (N64ModernRuntime + RT64)",
                hasCmakeLinks,
                "CMakeLists links ultramodern, librecomp & rt64",
                "Link ultramodern, librecomp & rt64 from toolchain in CMakeLists.txt"),

            Check("Runtime", "Static Recomp & Overlay Registration",
                hasRuntime,
                "recomp::start + register_game + register_overlays",
                "Generate N64Recomp C + overlays and wire recomp::start/register_game"),

            Check("Graphics", "RT64 RDP/RSP Hardware Renderer",
                hasRt64,
                "ultramodern::renderer::RendererContext ↔ RT64::Application",
                "Subclass RendererContext with RT64::Application (send_dl/update_screen)"),

            Check("Audio & RSP", "RSPRecomp Audio Microcode Callback",
                hasRspUcode,
                "recomp::rsp::set_callbacks + recompiled RSP audio task",
                "Recompile RSP audio microcode via RSPRecomp.exe and wire get_rsp_microcode"),

            Check("Audio & RSP", "SDL2 Audio Output + Volume / Mute",
                hasAudio,
                "ultramodern::audio_callbacks_t + SDL_OpenAudioDevice",
                "Wire ultramodern::audio_callbacks_t to SDL2 audio queue + volume/mute"),

            Check("Controls", "Xbox 'default' Profile + Swap Z/L & Stick/D-Pad",
                hasControls,
                "ultramodern::input::callbacks_t ↔ N64 'default' mapper + toggles",
                "Wire ultramodern input callbacks to N64 'default' profile & both toggles"),

            Check("Controls", "Mouse Menus & Intro Skips",
                hasMenuMouse && hasIntroSkip,
                "Point-and-click menus, retro cursor & click/key intro skips",
                DescribeMenuMouseAndIntroNeeds(hasMenuMouse, hasIntroSkip)),

            Check("System", "Read-Only Retail ROM Loader (Zero Bundled ROMs)",
                hasRomLoader,
                "Read-only retail ROM loader + recomp::set_rom_contents (0 ROMs in port)",
                "Load retail ROM read-only via set_rom_contents and keep pc port/ ROM-free"),

            Check("Display", "In-Game F1 Overlay & IME-Safe Text Input",
                hasOverlay,
                "F1 overlay menu + dynamic SDL_StartTextInput/SDL_StopTextInput",
                !overlayTextSafe
                    ? "Drive SDL_StartTextInput() / SDL_StopTextInput() from ImGui::GetIO().WantTextInput"
                    : "Wire F1 settings overlay with dynamic SDL text-input handling"),

            Check("System", "Hotkeys (F5/F9 Save, F8 Fast-Forward, F11, F12 Bug Report)",
                hasHotkeys,
                "F5/F9 quicksave, F8 fast-forward, F11 fullscreen, F12 bug bundle",
                "Wire F5, F8, F9, F11, and F12 bug report bundle hotkeys"),

            Check("Saves & MC", "Settings (settings.json v8) & EEPROM/Memcard Saves",
                hasPersistence,
                "userdata/settings.json v8 + userdata/memcard/ save persistence",
                "Create userdata/settings.json v8 and wire userdata/memcard/ save path"),

            Check("Saves & MC", "Controller Pak & Rumble Combo Pak",
                hasComboPak,
                "ControllerAndRumblePak + userdata/memcard + SDL rumble wired",
                "Wire ControllerAndRumblePak, persistent userdata/memcard & SDL rumble (blueprints/n64-controller-rumble-pak.md)"),

            Check("System", "Automated Controller & Mapping Tests",
                hasTests,
                "Automated test harness verified under tests/ (outside out/)",
                "Add automated unit test suite under tests/ for profile & toggles"),

            Check("System", "Built Deliverable (out/*.exe + SDL2.dll)",
                mainExe is not null && hasSdlDll,
                mainExe is not null ? $"{Path.GetFileName(mainExe)} + SDL2.dll" : "None",
                "Build executable and runtime SDL2.dll under out/")
        };

        string settingsJson = Path.Combine(portDir, "userdata", "settings.json");
        string memcardDir = Path.Combine(portDir, "userdata", "memcard");
        string? vanillaExe = FindVanillaExe(portDir);
        ReadGameplayModsManifest(portDir, out string? modsManifest, out List<string> modNames);

        return new PortBoilerplateReport
        {
            GameTitle = gameTitle,
            PlatformLabel = "N64 Native PC Port (N64ModernRuntime + RT64)",
            PortName = Path.GetFileName(portDir),
            PortDir = portDir,
            SettingsJsonPath = settingsJson,
            MemcardDir = memcardDir,
            PortLogPath = PortLogService.ResolveLogPath(portDir),
            ExePath = mainExe,
            VanillaExePath = vanillaExe,
            ModsManifestPath = modsManifest,
            GameplayModCount = modNames.Count,
            GameplayModNames = modNames,
            WiredCount = caps.Count(c => c.IsWired),
            TotalCount = caps.Count,
            Capabilities = caps
        };
    }

    private static bool HasLinkedPs2GameCode(string portDir)
    {
        return HasSourceFiles(Path.Combine(portDir, "game", "recomp_bridge"), ".c", ".cpp")
            || HasSourceFiles(Path.Combine(portDir, "game", "recomp_src"), ".c", ".cpp")
            || HasSourceFiles(Path.Combine(portDir, "recomp", "src"), ".c", ".cpp")
            || HasSourceFiles(Path.Combine(portDir, "decomp", "src", "game"), ".c")
            || HasSourceFiles(Path.Combine(portDir, "game", "decomp"), ".c")
            || HasSourceFiles(Path.Combine(portDir, "patches", "game"), ".patch");
    }

    private static bool HasSourceFiles(string dir, params string[] exts)
    {
        if (!Directory.Exists(dir)) return false;
        return Directory.EnumerateFiles(dir, "*.*", SearchOption.AllDirectories)
            .Any(f => exts.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase));
    }

    private static bool ContainsAny(HashSet<string> found, string[] candidates)
    {
        foreach (string c in candidates)
        {
            if (found.Contains(c)) return true;
        }
        return false;
    }

    private static string DescribeMenuMouseAndIntroNeeds(bool hasMenuMouse, bool hasIntroSkip)
        => (hasMenuMouse, hasIntroSkip) switch
        {
            (false, false) => "Wire Mouse Menus & click/key Intro Skips (blueprints/universal-menu-mouse-ux.md)",
            (false, true) => "Wire Mouse Menus & auto-hiding cursor across profiles (blueprints/universal-menu-mouse-ux.md)",
            (true, false) => "Wire click/key Intro & Logo Skips with F-key filter + cooldown (blueprints/universal-menu-mouse-ux.md)",
            _ => ""
        };

    private static PortCapabilityItem Check(string cat, string name, bool ok, string okDetail, string needs) => new()
    {
        Category = cat,
        Name = name,
        IsWired = ok,
        Detail = ok ? okDetail : $"Needs: {needs}",
        NeedsWhat = needs
    };

    private static bool IsCodeExtension(string path)
    {
        string ext = Path.GetExtension(path);
        return ext.Equals(".c", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".cpp", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".h", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".hpp", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".patch", StringComparison.OrdinalIgnoreCase);
    }

    private static bool ShouldSkipCodeScanDir(string name)
        => name.Equals(".git", StringComparison.OrdinalIgnoreCase)
            || name.Equals("build", StringComparison.OrdinalIgnoreCase)
            || name.Equals("out", StringComparison.OrdinalIgnoreCase)
            || name.Equals("CMakeFiles", StringComparison.OrdinalIgnoreCase);

    private static int GetDirScanPriority(string dirName)
    {
        if (dirName.Equals("patches", StringComparison.OrdinalIgnoreCase)
            || dirName.Equals("port", StringComparison.OrdinalIgnoreCase)
            || dirName.Equals("src", StringComparison.OrdinalIgnoreCase)
            || dirName.Equals("include", StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }
        if (dirName.Equals("decomp", StringComparison.OrdinalIgnoreCase)
            || dirName.Equals("recomp_bridge", StringComparison.OrdinalIgnoreCase))
        {
            return 1;
        }
        if (dirName.Equals("recomp_src", StringComparison.OrdinalIgnoreCase)
            || dirName.Equals("generated", StringComparison.OrdinalIgnoreCase))
        {
            return 3;
        }
        return 2;
    }

    private static bool HasCodeFiles(params string[] dirs)
    {
        var stack = new Stack<string>();
        foreach (string dir in dirs)
        {
            if (Directory.Exists(dir)) stack.Push(dir);
        }

        while (stack.Count > 0)
        {
            string cur = stack.Pop();
            try
            {
                foreach (string f in Directory.EnumerateFiles(cur))
                {
                    if (IsCodeExtension(f)) return true;
                }
                foreach (string sub in Directory.EnumerateDirectories(cur))
                {
                    if (!ShouldSkipCodeScanDir(Path.GetFileName(sub)))
                    {
                        stack.Push(sub);
                    }
                }
            }
            catch { }
        }
        return false;
    }

    private static HashSet<string> ScanCodeTreeForTokens(string[] dirs, string[] tokens, out bool hasAnyCodeFile)
    {
        hasAnyCodeFile = false;
        var found = new HashSet<string>(StringComparer.Ordinal);
        if (tokens.Length == 0)
        {
            hasAnyCodeFile = HasCodeFiles(dirs);
            return found;
        }

        var remaining = new List<string>(tokens.Length);
        var seenTok = new HashSet<string>(StringComparer.Ordinal);
        foreach (string t in tokens)
        {
            if (!string.IsNullOrEmpty(t) && seenTok.Add(t))
            {
                remaining.Add(t);
            }
        }

        var pending = new Stack<string>();
        for (int i = dirs.Length - 1; i >= 0; i--)
        {
            if (Directory.Exists(dirs[i]))
            {
                pending.Push(dirs[i]);
            }
        }

        var lineSb = new StringBuilder(256);
        while (pending.Count > 0 && remaining.Count > 0)
        {
            string cur = pending.Pop();
            try
            {
                List<string> subdirs = [];
                foreach (string sub in Directory.EnumerateDirectories(cur))
                {
                    if (!ShouldSkipCodeScanDir(Path.GetFileName(sub)))
                    {
                        subdirs.Add(sub);
                    }
                }
                if (subdirs.Count > 1)
                {
                    subdirs.Sort((a, b) => GetDirScanPriority(Path.GetFileName(a)).CompareTo(GetDirScanPriority(Path.GetFileName(b))));
                }
                for (int i = subdirs.Count - 1; i >= 0; i--)
                {
                    pending.Push(subdirs[i]);
                }

                foreach (string f in Directory.EnumerateFiles(cur))
                {
                    if (!IsCodeExtension(f)) continue;
                    hasAnyCodeFile = true;
                    if (remaining.Count == 0) break;

                    try
                    {
                        ScanFileLinesForTokens(f, remaining, found, lineSb);
                    }
                    catch { }
                }
            }
            catch { }
        }

        return found;
    }

    private static void ScanFileLinesForTokens(string path, List<string> remaining, HashSet<string> found, StringBuilder lineSb)
    {
        using var sr = new StreamReader(path);
        bool inBlockComment = false;
        string? rawLine;
        while (remaining.Count > 0 && (rawLine = sr.ReadLine()) is not null)
        {
            lineSb.Clear();
            int len = rawLine.Length;
            int i = 0;
            while (i < len)
            {
                if (inBlockComment)
                {
                    int endIdx = rawLine.IndexOf("*/", i, StringComparison.Ordinal);
                    if (endIdx < 0)
                    {
                        i = len;
                    }
                    else
                    {
                        inBlockComment = false;
                        i = endIdx + 2;
                    }
                }
                else
                {
                    char ch = rawLine[i];
                    if (ch == '/' && i + 1 < len)
                    {
                        char next = rawLine[i + 1];
                        if (next == '/')
                        {
                            break;
                        }
                        if (next == '*')
                        {
                            inBlockComment = true;
                            i += 2;
                            continue;
                        }
                    }
                    lineSb.Append(ch);
                    i++;
                }
            }

            if (lineSb.Length == 0) continue;
            string cleanLine = lineSb.ToString();
            for (int t = remaining.Count - 1; t >= 0; t--)
            {
                string tok = remaining[t];
                if (cleanLine.Contains(tok, StringComparison.Ordinal))
                {
                    found.Add(tok);
                    remaining.RemoveAt(t);
                }
            }
        }
    }

    private static string SafeReadText(string path)
    {
        try { return File.Exists(path) ? File.ReadAllText(path) : ""; }
        catch { return ""; }
    }

    private static List<string> EnumerateOutExes(string portDir)
    {
        string outDir = Path.Combine(portDir, "out");
        if (!Directory.Exists(outDir)) return [];
        try
        {
            return Directory.EnumerateFiles(outDir, "*.exe", SearchOption.AllDirectories)
                .Where(f =>
                {
                    string low = Path.GetFileName(f).ToLowerInvariant();
                    return !ExcludeExeSubstrs.Any(bad => low.Contains(bad, StringComparison.Ordinal));
                })
                .ToList();
        }
        catch
        {
            return [];
        }
    }

    public static PortBoilerplateReport? AuditGenericConsolePort(string gameTitle, string platformDisplayName, string? portDir)
    {
        if (string.IsNullOrWhiteSpace(portDir) || !Directory.Exists(portDir))
        {
            return null;
        }

        string? mainExe = FindLaunchableExecutable(portDir);
        bool hasCmake = File.Exists(Path.Combine(portDir, "CMakeLists.txt"));
        if (!hasCmake && mainExe is null)
        {
            return null;
        }

        string settingsJson = Path.Combine(portDir, "userdata", "settings.json");
        string memcardDir = Path.Combine(portDir, "userdata", "memcard");
        return new PortBoilerplateReport
        {
            GameTitle = gameTitle,
            PlatformLabel = $"{platformDisplayName} PC Port",
            PortName = Path.GetFileName(portDir),
            PortDir = portDir,
            SettingsJsonPath = File.Exists(settingsJson) ? settingsJson : null,
            MemcardDir = Directory.Exists(memcardDir) ? memcardDir : null,
            PortLogPath = PortLogService.ResolveLogPath(portDir),
            ExePath = mainExe,
            WiredCount = mainExe is not null ? 1 : 0,
            TotalCount = 1,
            Capabilities =
            [
                Check(
                    "Build",
                    "Launchable PC port binary",
                    mainExe is not null,
                    mainExe is not null ? Path.GetFileName(mainExe) : "",
                    "Build executable under out/ (e.g. out/linux-x64/ or out/*.exe)")
            ]
        };
    }

    public static string? FindLaunchableExecutable(string? portDir)
    {
        if (string.IsNullOrWhiteSpace(portDir) || !Directory.Exists(portDir))
        {
            return null;
        }

        if (OperatingSystem.IsLinux())
        {
            string outDir = Path.Combine(portDir, "out");
            if (Directory.Exists(outDir))
            {
                string[] linuxSearchDirs =
                [
                    Path.Combine(outDir, "linux-x64"),
                    Path.Combine(outDir, "linux-clang"),
                    Path.Combine(outDir, "linux"),
                    outDir
                ];

                // 1) Prefer explicit launch_*.sh wrapper scripts
                foreach (string dir in linuxSearchDirs)
                {
                    if (!Directory.Exists(dir)) continue;
                    try
                    {
                        string? launchScript = Directory.EnumerateFiles(dir, "launch_*.sh", SearchOption.TopDirectoryOnly)
                            .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
                            .FirstOrDefault();
                        if (!string.IsNullOrWhiteSpace(launchScript))
                        {
                            return launchScript;
                        }
                    }
                    catch { }
                }

                // 2) Next prefer runnable ELF binaries (deprioritize/skip *setup* when another binary exists)
                var elfCandidates = new List<string>();
                foreach (string dir in linuxSearchDirs)
                {
                    if (!Directory.Exists(dir)) continue;
                    SearchOption opt = string.Equals(dir, outDir, StringComparison.Ordinal)
                        ? SearchOption.AllDirectories
                        : SearchOption.TopDirectoryOnly;
                    try
                    {
                        foreach (string f in Directory.EnumerateFiles(dir, "*", opt))
                        {
                            if (IsRunnableLinuxElf(f) && !elfCandidates.Contains(f, StringComparer.Ordinal))
                            {
                                elfCandidates.Add(f);
                            }
                        }
                    }
                    catch { }
                }

                if (elfCandidates.Count > 0)
                {
                    return elfCandidates
                        .OrderBy(f =>
                        {
                            string name = Path.GetFileName(f).ToLowerInvariant();
                            return name.Contains("setup", StringComparison.Ordinal) ? 2
                                : name.Contains("_vanilla", StringComparison.Ordinal) ? 1
                                : 0;
                        })
                        .ThenBy(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase)
                        .First();
                }
            }
        }

        List<string> exes = EnumerateOutExes(portDir);
        if (exes.Count == 0) return null;
        return exes
            .OrderBy(f =>
            {
                string name = Path.GetFileNameWithoutExtension(f).ToLowerInvariant();
                return name.Contains("setup", StringComparison.Ordinal) ? 2
                    : name.Contains("_vanilla", StringComparison.Ordinal) ? 1
                    : 0;
            })
            .ThenBy(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase)
            .First();
    }

    private static bool IsRunnableLinuxElf(string path)
    {
        try
        {
            string fileName = Path.GetFileName(path);
            string low = fileName.ToLowerInvariant();
            if (low.EndsWith(".so", StringComparison.Ordinal)
                || low.Contains(".so.", StringComparison.Ordinal)
                || ExcludeExeSubstrs.Any(bad => low.Contains(bad, StringComparison.Ordinal)))
            {
                return false;
            }

            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            Span<byte> magic = stackalloc byte[4];
            if (fs.Read(magic) < 4) return false;
            return magic[0] == 0x7F && magic[1] == (byte)'E' && magic[2] == (byte)'L' && magic[3] == (byte)'F';
        }
        catch
        {
            return false;
        }
    }

    private static string? FindMainExe(string portDir)
        => FindLaunchableExecutable(portDir);

    private static string? FindVanillaExe(string portDir)
    {
        List<string> exes = EnumerateOutExes(portDir);
        return exes.FirstOrDefault(f => Path.GetFileNameWithoutExtension(f).Contains("_vanilla", StringComparison.OrdinalIgnoreCase));
    }

    private static void ReadGameplayModsManifest(string portDir, out string? manifestPath, out List<string> modNames)
    {
        modNames = [];
        List<SiloedModEntry> siloed = ModWorkspaceService.DiscoverSiloedMods(portDir);
        if (siloed.Count > 0)
        {
            manifestPath = Path.Combine(portDir, "mods");
            foreach (SiloedModEntry sm in siloed)
            {
                modNames.Add($"[#{sm.LoadOrder}] {sm.Name} (mods/{sm.FolderName}/)");
            }
            return;
        }

        string cand = Path.Combine(portDir, "port", "mods", "mods_manifest.json");
        if (!File.Exists(cand))
        {
            manifestPath = null;
            return;
        }
        manifestPath = cand;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(cand));
            if (doc.RootElement.TryGetProperty("mods", out JsonElement modsArr) && modsArr.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in modsArr.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    string? name = item.TryGetProperty("name", out JsonElement nameEl) && nameEl.ValueKind == JsonValueKind.String
                        ? nameEl.GetString()
                        : null;
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        modNames.Add(name.Trim());
                    }
                }
            }
        }
        catch
        {
        }
    }
}
