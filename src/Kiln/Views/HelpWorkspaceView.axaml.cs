using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace DecompObserver.Views;

public partial class HelpWorkspaceView : UserControl
{
    private sealed record GuideChapter(
        string Id,
        string Number,
        string Title,
        string Hook,
        string Lead,
        string? CalloutTitle,
        string? CalloutBody,
        IReadOnlyList<GuideSection> Sections);

    private sealed record GuideSection(
        string? StepTag,
        string Title,
        string? Teaser,
        string AccentHex,
        IReadOnlyList<string> Paragraphs);

    private static readonly IReadOnlyList<GuideChapter> Chapters =
    [
        new(
            Id: "process",
            Number: "01",
            Title: "The Decompilation Process",
            Hook: "How retail binaries become clean, portable C99 without brittle byte-matching or lint shortcuts.",
            Lead: "Instead of forcing modern C to emit 1990s assembly quirk-for-quirk, Golem starts with an untouched Truth Oracle and lifts gameplay functions bottom-up into idiomatic, typed C99 verified against that baseline.",
            CalloutTitle: null,
            CalloutBody: null,
            Sections:
            [
                new("00", "Intake & Truth Oracle", "Lock down retail media and generate an executable baseline.", "#86EFAC",
                [
                    "Retail ROMs, disc images, or Win32 binaries stay untouched in read-only intake or roms/<console>/ folders so the original game is preserved as ground truth.",
                    "On console targets, a static recompiler (N64Recomp or PS2Recomp) lifts every original instruction into recomp/src/ so the whole game compiles and runs immediately before a single line of C is written. On PC targets, headless Ghidra produces the baseline lift."
                ]),
                new("01", "Symbols & SDK Quarantine", "Separate vendor runtime libraries from studio gameplay code.", "#93C5FD",
                [
                    "Before rewriting logic, standard vendor libraries — Nintendo libultra, Sony SCE / Psy-Q SDKs, or MSVC CRT routines — are tagged and quarantined into SDK folders.",
                    "Isolating SDK functions keeps progress percentages honest and lets reverse engineering focus strictly on gameplay and engine symbols tracked in config/symbol_addrs.txt."
                ]),
                new("02", "Types, Structs & Globals (Phase 1 Skeleton)", "Turn raw pointer offsets into shared typed headers before lifting.", "#67E8F9",
                [
                    "In Phase 1, clusters are scanned by overlay, shared globals, or call graph to build shared typed structs, enums, and bitflags in decomp/include/types/ and name globals in config/symbol_addrs.txt before bulk C lifting begins.",
                    "Uncertain struct fields stay as honest typed TODO slots ('Partial' in summary.json) rather than hiding raw offsets behind helper macros, and hardware MMIO registers live in headers as typed macros."
                ]),
                new("03", "Clean Studio C99 (Phase 2 Bottom-Up)", "Lift subsystem modules that pass strict Clang and anti-cheat gates.", "#6EE7B7",
                [
                    "In Phase 2, functions are lifted bottom-up (leaf functions first) in 5–10 function batches into pre-sorted subsystem modules under decomp/src/game/<subsystem>/<topic>.c — never by address-band or wave filenames.",
                    "Every batch must compile cleanly under Clang and pass semantic_verify.py --strict with zero cheating: no pointer-box wrappers, no disguised register/temp names, no goto-emulation loops, no raw memory/MMIO hex literals in .c, no phantom local extern aliases, and only evidence-backed constant names."
                ]),
                new("04", "Shadow & Clang Verification", "Prove behavioral equivalence alongside the Truth Oracle.", "#38BDF8",
                [
                    "Finished C99 functions are registered in config/semantic_overrides.json and wired into the recompiled binary via semantic_bridge_gen.py while recomp/ stays strictly read-only.",
                    "With differential shadow verification (VERIFY_SEMANTIC=1), the binary runs both your C99 implementation and the untouched Truth Oracle on live inputs, flagging any mismatch in return value or memory state."
                ]),
                new("05", "Decomp Ready (Polish & Export)", "Pass all 5 polish gates and export a clean-room repository.", "#A7F3D0",
                [
                    "Stage 5 requires semantic_verify.py --strict --require-polish at 100% (5/5 polish gates, 0 lint, 0 unresolved externs, 100% Clang): zero hex globals (D_XXXXXXXX), zero func_XXXXXXXX references or comments, zero raw pointer-cast helpers, and modular file sizes.",
                    "Use More Options → Copy Decomp Prompt in the game view's top bar for an autonomous Stages 0–5 workflow, then run Golem.exe --export-decomp \"<Game>\" and re-run --strict --require-polish on exports/<game>-decomp/."
                ])
            ]),

        new(
            Id: "glossary",
            Number: "02",
            Title: "Glossary",
            Hook: "Plain-English definitions for Golem's workflow terms, verification gates, and PC port standards.",
            Lead: "Click any term below for a quick explanation of what it means inside Golem.",
            CalloutTitle: null,
            CalloutBody: null,
            Sections:
            [
                new(null, "Semantic Decomp", null, "#6EE7B7",
                [
                    "Recovering clean, idiomatic, typed C99 proven by behavioral equivalence against the Truth Oracle — matching outputs, side effects, and ABI contracts — rather than mimicking vintage compiler instruction scheduling byte-for-byte."
                ]),
                new(null, "Reference (Read-Only Vanilla)", null, "#C084FC",
                [
                    "Untouched upstream decompilations and PC ports stored in reference_library/ (or linked via New Reference) and browsed in Golem's standalone Reference tab for SDK, struct, and renderer reference."
                ]),
                new(null, "Blueprints & Custom Prompts", null, "#22D3EE",
                [
                    "Reusable game-feel templates (like Modern Movement, Mouse Menus & Intro Skips, and Controller & Rumble Combo Pak) and custom LLM prompts stored in blueprints/*.md, browsed and edited in the Blueprints tab and taggable on Mods."
                ]),
                new(null, "GDDS (Gaming Dewey Decimal System)", null, "#38BDF8",
                [
                    "Call-numbered engineering knowledge base (000–300 under agent_docs/GDDS.md and agent_docs/extras/codex/) covering console hardware quirks, recompiler traps, and renderer standards — searchable in the GDDS tab right above Help."
                ]),
                new(null, "Port Runtime Log (userdata/port.log)", null, "#F59E0B",
                [
                    "Per-port persistent log captured automatically whenever a console PC port runs from Golem, recording session timestamps, stdout/stderr diagnostics, and abnormal/crash exit codes in the PC Port → Log tab."
                ]),
                new(null, "Truth Oracle (recomp/src/)", null, "#86EFAC",
                [
                    "Untouched C/C++ lifted statically from the retail ROM or ELF. It executes identically to original hardware instructions and acts as the fallback loop and verification oracle while gameplay units are rewritten."
                ]),
                new(null, "SDK Quarantine", null, "#FCD34D",
                [
                    "Separating standard vendor runtime code (libultra, Sony SCE/Psy-Q, CRT) from studio-written gameplay logic so reverse-engineering effort and progress counters stay focused on real game code."
                ]),
                new(null, "ABI Semantic Bridge", null, "#38BDF8",
                [
                    "Generated glue code (semantic_bridge.c) that routes calls between the recompiled runtime loop and verified C99 override functions while honoring CPU register and stack contracts."
                ]),
                new(null, "Differential Shadow Run", null, "#C4B5FD",
                [
                    "Running a newly lifted C99 function side-by-side with the untouched oracle function on identical live inputs and checking that outputs and memory mutations match with zero drift."
                ]),
                new(null, "Anti-Cheat & Polish Gates (semantic_verify.py)", null, "#FDA4AF",
                [
                    "Automated --strict and --require-polish verification enforcing Clang compilation, zero unresolved externs across translation units, zero pointer-box/register/goto workarounds, zero hex symbols in code or comments, and modular file sizes."
                ]),
                new(null, "First-30-Seconds Smoke Test", null, "#60A5FA",
                [
                    "Automated live runtime verification for PC ports: launching the compiled .exe for at least 30 real seconds across boot, logos, intro, and title/menu transitions, inspecting screenshots, audio output, and frame pacing for defects, and looping fixes before marking a port complete."
                ]),
                new(null, "Living Decomp Backport", null, "#67E8F9",
                [
                    "Writing confirmed constant names, struct fields, or globals back into semantic/<Game>/decomp/ whenever live debugging or PC porting proves what an unknown identifier controls in-game — instead of guessing names upfront."
                ]),
                new(null, "IOP / .irx Modules", null, "#CBD5E1",
                [
                    "PlayStation 2 I/O Processor relocatable drivers (audio, gamepad, disc, memory card) extracted from retail media so host shims replicate original peripheral behavior cleanly."
                ]),
                new(null, "Translation Unit (TU)", null, "#94A3B8",
                [
                    "A single C or C++ source file representing one logical engine or gameplay subsystem compiled by Clang and tracked individually inside Golem's Decomp view."
                ])
            ]),

        new(
            Id: "pcport",
            Number: "03",
            Title: "How PC Ports Work",
            Hook: "Native static recompilation, universal PC port hooks, and 30-second live smoke testing.",
            Lead: "Instead of emulating console instructions frame-by-frame, Golem ports compile gameplay and recompiled code natively for Windows, bridge hardware layers to modern GPU/audio/input backends, and smoke-test the running executable.",
            CalloutTitle: null,
            CalloutBody: null,
            Sections:
            [
                new(null, "Hybrid Execution", "Run lifted C99 code natively while untouched functions fall back seamlessly.", "#38BDF8",
                [
                    "At launch, the native Windows binary loads retail assets read-only and executes host-compiled C99 gameplay modules for every function you have already lifted.",
                    "Whenever control hits a routine that hasn't been rewritten yet, the Semantic Bridge drops seamlessly into the statically recompiled Truth Oracle — keeping the entire game playable while Clean C progresses."
                ]),
                new(null, "Native Hardware Renderers", "Forward console graphics commands straight to modern GPUs.", "#6EE7B7",
                [
                    "Graphics command lists route directly to modern native backends: paraLLEl-GS (Vulkan) + ico-audio on PS2, N64ModernRuntime + RT64 (Vulkan/SPIR-V) + RSPRecomp on N64, and PsyCross on PS1.",
                    "Because draw lists arrive at high-level renderer hooks, ports unlock borderless desktop-native output, live resolution scaling, MSAA, 16:9 widescreen projection fixes, and smooth frame pacing."
                ]),
                new(null, "Standard PC Capabilities (12 Universal Hooks)", "Audited per game in the PC Port tab alongside platform safeguards.", "#93C5FD",
                [
                    "Golem audits 12 standardized capabilities on PS2 and N64 (8 on PS1) across Display (Borderless Windowed desktop-native default, live render resolution, frame rate, VSync), Graphics (hardware PC renderer, MSAA, 16:9 widescreen), Controls (console-faithful + interactive Custom rebinding profile, IME-safe F1 overlay, 1-second idle cursor auto-hide), Saves (8 MB folder memory card / N64 Combo Pak, F5/F9 Quick Save/Load), and System (audio volume/mute, F8 3.0× Fast-Forward with audio, portable userdata/settings.json, native .exe).",
                    "Sharing one contract across platforms keeps controls, overlay menus, settings sync, and F12 bug reports consistent without per-game UI hacks."
                ]),
                new(null, "Settings & Folder Memory Cards (userdata/)", "Human-readable config and native Windows save directories.", "#FCD34D",
                [
                    "Per-game video, audio, control, and custom-binding preferences sync automatically between Golem's PC Port tabs and userdata/settings.json alongside the port executable.",
                    "Console save APIs (PS2 libmc, N64 Controller Pak + Rumble Pak) map onto userdata/memcard/ and userdata/quicksaves/ for straightforward backups and quick saves."
                ]),
                new(null, "Automated First-30-Seconds Smoke Test", "Verify the live executable before calling any port complete.", "#60A5FA",
                [
                    "Compiling and hitting 100% wired capabilities is never enough on its own. Use More Options → Copy PC Port Prompt in the PC Port view's top bar to run an automated launch-and-capture pass across the first 30 seconds of gameplay (boot, logos, intro, title, menu/gameplay).",
                    "Every captured screenshot, audio output check, and frame-pacing log is audited for visual seams, culling holes, audio stalls, or input issues — fixing root causes and re-running a clean 30-second pass before handing off completion."
                ]),
                new(null, "Persistent Port Log (userdata/port.log)", "Automatic session, stderr, and crash capture in PC Port → Log.", "#F59E0B",
                [
                    "Every PC port includes a Log tab displaying <portDir>/userdata/port.log along with its file size, line count, Open File, and Reset Log controls.",
                    "Launching a console PC port through Golem records session headers, runtime warnings/errors emitted to stderr/stdout, and any non-zero crash exit codes so issues stay readable even after the window closes."
                ]),
                new(null, "In-Game F12 Bug Reports & Living Backport", "Turn live test captures into fixes and cleaner decomp symbols.", "#C4B5FD",
                [
                    "Pressing F12 in-game packages a compact report bundle (userdata/reports/golem_br-<game>-xxxxx.zip with downscaled JPEG screenshot, 24 kHz IMA ADPCM audio tail, state, and word-wrapped notes) that Golem unpacks automatically in the Bug Reports tab.",
                    "Transient autonomous smoke bundles are auto-cleaned unless explicitly flagged as Needs Inspection with a written reason; copying a ticket's LLM prompt offers an immediate one-click delete option. Confirmed constants and structs found during porting are backported into semantic/<Game>/decomp/."
                ])
            ]),

        new(
            Id: "publish",
            Number: "04",
            Title: "How to Publish",
            Hook: "Pre/post-export verification, clean-room sanitization, and ROM-free PC port releases.",
            Lead: "Shipping a clean-room decomp or PC port means publishing only your authored C/C++ source, headers, symbol maps, and docs while keeping retail binaries, raw disassemblies, and local paths strictly out of Git.",
            CalloutTitle: "Verify, Sanitize & Export Without Touching semantic/",
            CalloutBody: "Run semantic_verify.py --strict --require-polish before AND after Golem.exe --export-decomp \"<Game>\". The exporter stages only whitelisted source files into exports/<game>-decomp/, redacts local paths, generates a strict .gitignore + BYO-media README, and audits every file.",
            Sections:
            [
                new(null, "1. Pre-Export Gate & Clean Staging", "Verify 5/5 polish gates and build a sanitized copy under exports/<game>-decomp.", "#86EFAC",
                [
                    "First confirm python \"toolchain/bundled/golem-semantic-scripts/semantic_verify.py\" --repo \"<decomp_dir>\" --strict --require-polish passes at 100% (0 lint, 0 unresolved externs, 5/5 polish gates).",
                    "Then run Golem.exe --export-decomp \"<Game>\" to copy only whitelisted C99 source units (src/game/), headers (include/), configs (config/), docs/, and optional bridge/ into exports/<game>-decomp/ while leaving semantic/ untouched. Retail media, raw asm/, lifting datasets, build outputs, and local drive paths are blocked or redacted automatically."
                ]),
                new(null, "2. Post-Export Audit, Push & PC Releases", "Re-verify the exported tree and ship ROM-free port bundles.", "#93C5FD",
                [
                    "After exporting, re-run semantic_verify.py --strict --require-polish on exports/<game>-decomp/ and confirm Golem's export audit reported zero binary/NUL bytes, blocked files, local paths, usernames, emails, or tokens before pushing to GitHub.",
                    "For PC games and ports, use Export Clean Release (.zip) in the PC Port tab (or pc port/<Game>/releases/) to package only your built port/mod binaries and docs with zero retail ROMs, ISOs, or copyrighted game assets."
                ])
            ]),

        new(
            Id: "pcgames",
            Number: "05",
            Title: "PC Games & Local Vault",
            Hook: "Link installed PC games cleanly, isolate C/C++ code in Golem, and deploy or restore vanilla in one click.",
            Lead: "PC games spread gigabytes of assets across Steam, GOG, or standalone folders. Golem snapshots only the small executables into semantic/<Game>/intake/ so your own code stays isolated inside Golem — and pushes or reverts the real game folder deterministically.",
            CalloutTitle: "Clean Separation Without Breaking Windows Paths",
            CalloutBody: "All C/C++ decomp, MinHook proxy DLLs, and rebuilt modules live strictly inside semantic/ and pc port/. Golem's Deploy button copies built files into the linked game folder where Windows expects them, backs up any overwritten vanilla files, and lets you revert to 100% vanilla anytime.",
            Sections:
            [
                new("1", "Connect a Game or PC Port (New Decomp / New PC Port)", "Point at Steam/GOG or a local folder; snapshot only .exe and engine .dll binaries.", "#22C55E",
                [
                    "In Decomps or PC Ports, click 'New Decomp' / 'New PC Port' (or 'New Community Port' on the PC Ports view for existing third-party ports/SDKs) and select the game folder.",
                    "For PC games, Golem snapshots ONLY the selected .exe and .dll files into semantic/<Game>/intake/ (leaving gigabytes of textures/audio untouched in place) so address layouts stay frozen even if Steam updates later."
                ]),
                new("2", "Isolated Clean Code Staging", "Keep your Git-ready code completely separate from retail assets.", "#38BDF8",
                [
                    "Reverse engineering happens against semantic/<Game>/intake/, while your clean C/C++ hook or port code lives strictly inside pc port/<Game>/src/ and builds into out/ (or deploy/).",
                    "Because your code is never mixed into the game's install folder, you can review, version-control, or publish pc port/<Game>/ without sorting through retail files."
                ]),
                new("3", "1-Click Deploy, Restore Vanilla & Clean Release", "Deterministic file management built directly into Golem.", "#FCD34D",
                [
                    "Open the game's PC Port view and click 'Deploy to Game' to push built files from out/ (or deploy/) directly into the linked game folder. Golem records every file in .golem_manifest.json and backs up any replaced vanilla file in _golem_vanilla_backup/.",
                    "Click 'Restore Vanilla' at any time to remove all deployed mod files and restore every vanilla backup bit-for-bit, or click 'Export Clean Release (.zip)' to bundle ONLY your mod binaries plus install instructions with zero retail assets."
                ]),
                new("4", "Local User Vault (vault/) vs. Reference (reference_library/)", "Keep private ROM-derived artifacts separate from vanilla upstream repos.", "#C4B5FD",
                [
                    "Files Golem generates from your own local discs or decomps (like PS2 Sony SDK signatures, PC game codex indexes, or archived silos) belong in Golem/vault/ — excluded in .gitignore so they stay strictly on your machine.",
                    "Untouched upstream repos you want to browse in Golem's Reference tab belong in read-only reference_library/ (or linked via 'New Reference')."
                ])
            ]),

        new(
            Id: "ecosystem",
            Number: "06",
            Title: "Blueprints, Mods & GDDS",
            Hook: "Reuse port blueprints, track Blueprint vs. Custom mod scope, and browse the GDDS codex.",
            Lead: "Golem ties together reusable game-feel blueprints, mod workbench scope tracking, live bug/log capture, and the call-numbered GDDS engineering library so improvements carry forward across games.",
            CalloutTitle: null,
            CalloutBody: null,
            Sections:
            [
                new(null, "Blueprints & Custom Prompts", "Standard game-feel baselines plus editable custom prompts.", "#22D3EE",
                [
                    "Built-in blueprints (Modern Movement, Mouse Menus & Intro Skips, N64 Controller & Rumble Combo Pak) define clean, consistent input, cursor, and pak behavior without touching gameplay logic.",
                    "Click 'New Blueprint' to save your own prompt with multi-console selection (including automatic 'All' rollup) and Type categories ('FPS', 'Universal', or custom types via 'Add New'). Use the 'Edit' button in the inspector whenever you intentionally want to update a blueprint."
                ]),
                new(null, "Mods Workbench & Blueprint Scope Tracking", "Separate shared blueprint behavior from per-mod custom work.", "#C084FC",
                [
                    "Use 'New Mod' on the Mods tab (or 'New Community Port' on PC Ports to spawn mods from existing ports) to manage standalone mods alongside optional decomp links.",
                    "In a Mod's 'Blueprints & Scope' tab, tag which Blueprints the mod inherits and list custom changes outside those blueprints; Golem surfaces those pills in the Mods table and embeds them into More Options → Copy Mod Prompt."
                ]),
                new(null, "GDDS Engineering Codex Navigator", "Search 000–300 call-numbered hardware, SDK, and porting books.", "#38BDF8",
                [
                    "Open the GDDS tab directly above Help in the sidebar to filter engineering notes by Console (All, N64, PS2, PS1, PC), Dewey Shelf (000 Catalog, 100 Hardware, 200 SDKs & VMs, 300 Engines & Porting), or symptom keywords.",
                    "Read formatted specifications, code snippets, and 000 symptom-to-call-number triage tables directly inside Golem — or click Copy Path / Open File to share a book with your coding agent."
                ]),
                new(null, "Consistent Workspace Actions & Live Logs", "Predictable controls across every section.", "#6EE7B7",
                [
                    "Every primary workspace uses the same clean action naming in the top-right bar: New Decomp, New PC Port, New Community Port, New Mod, New Blueprint, and New Reference.",
                    "Inspect persistent port output and crash exit codes anytime in PC Port → Log (with size tracking and Reset Log), and copy LLM triage prompts directly from Bug Reports."
                ])
            ])
    ];

    private static readonly FontFamily MonoFont = new("Cascadia Mono, Consolas, monospace");
    private static readonly IBrush TextSelectionBrush = new SolidColorBrush(Color.Parse("#2563EB"));

    public event Action? BeforeTopicNavigate;

    public string ActiveTopic { get; private set; } = "index";

    public HelpWorkspaceView()
    {
        InitializeComponent();
        BuildGuideIndex();
        SelectTopic("index");
    }

    private void NavigateToTopic(string topic)
    {
        BeforeTopicNavigate?.Invoke();
        SelectTopic(topic);
    }

    public void SelectTopic(string? topic)
    {
        string norm = (topic ?? "index").Trim().ToLowerInvariant();
        GuideChapter? chapter = Chapters.FirstOrDefault(c =>
            string.Equals(c.Id, norm, StringComparison.OrdinalIgnoreCase));

        if (chapter is null)
        {
            ActiveTopic = "index";
            GuideIndexPanel.IsVisible = true;
            GuideArticlePanel.IsVisible = false;
        }
        else
        {
            ActiveTopic = chapter.Id;
            GuideIndexPanel.IsVisible = false;
            RenderChapter(chapter);
            GuideArticlePanel.IsVisible = true;
        }

        HelpScrollViewer.Offset = new Vector(0, 0);
    }

    private void BuildGuideIndex()
    {
        GuideIndexPanel.Children.Clear();

        GuideIndexPanel.Children.Add(new TextBlock
        {
            Text = "GOLEM GUIDE",
            FontSize = 11,
            FontWeight = FontWeight.Bold,
            Foreground = ParseBrush("#94A3B8", "#94A3B8"),
            LetterSpacing = 1.1
        });

        GuideIndexPanel.Children.Add(new TextBlock
        {
            Text = "Choose a topic to read — click any section inside to expand only what you need.",
            FontSize = 12.5,
            Foreground = ParseBrush("#64748B", "#64748B"),
            Margin = new Thickness(0, 4, 0, 16),
            TextWrapping = TextWrapping.Wrap
        });

        GuideIndexPanel.Children.Add(MakeDivider("#1E2230"));

        foreach (GuideChapter chapter in Chapters)
        {
            var rowGrid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto")
            };

            var numText = new TextBlock
            {
                Text = chapter.Number,
                FontFamily = MonoFont,
                FontSize = 12,
                Foreground = ParseBrush("#64748B", "#64748B"),
                Width = 34,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 3, 0, 0)
            };
            Grid.SetColumn(numText, 0);
            rowGrid.Children.Add(numText);

            var textStack = new StackPanel { Spacing = 3 };
            textStack.Children.Add(new TextBlock
            {
                Text = chapter.Title,
                FontSize = 15.5,
                FontWeight = FontWeight.SemiBold,
                Foreground = ParseBrush("#F8FAFC", "#F8FAFC"),
                TextWrapping = TextWrapping.Wrap
            });
            textStack.Children.Add(new TextBlock
            {
                Text = chapter.Hook,
                FontSize = 12.5,
                Foreground = ParseBrush("#94A3B8", "#94A3B8"),
                TextWrapping = TextWrapping.Wrap
            });
            Grid.SetColumn(textStack, 1);
            rowGrid.Children.Add(textStack);

            var arrowText = new TextBlock
            {
                Text = "→",
                FontSize = 16,
                Foreground = ParseBrush("#64748B", "#64748B"),
                Margin = new Thickness(16, 0, 2, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(arrowText, 2);
            rowGrid.Children.Add(arrowText);

            var rowBox = new Border
            {
                Classes = { "guideRow" },
                Padding = new Thickness(14, 16),
                Child = rowGrid
            };

            var btn = new Button
            {
                Classes = { "stepCardBtn" },
                Content = rowBox
            };
            string chapterId = chapter.Id;
            btn.Click += (_, _) => NavigateToTopic(chapterId);

            GuideIndexPanel.Children.Add(btn);
            GuideIndexPanel.Children.Add(MakeDivider("#1C202C"));
        }
    }

    private void RenderChapter(GuideChapter chapter)
    {
        GuideArticlePanel.Children.Clear();

        int idx = -1;
        for (int i = 0; i < Chapters.Count; i++)
        {
            if (Chapters[i].Id == chapter.Id)
            {
                idx = i;
                break;
            }
        }

        // Article header + lead paragraph (Chapter X of Y inline with Title)
        var headerStack = new StackPanel
        {
            Spacing = 10,
            Margin = new Thickness(0, 0, 0, 22)
        };
        var titleRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        var titleText = new SelectableTextBlock
        {
            Text = chapter.Title,
            FontSize = 24,
            FontWeight = FontWeight.Bold,
            Foreground = ParseBrush("#F8FAFC", "#F8FAFC"),
            SelectionBrush = TextSelectionBrush,
            TextWrapping = TextWrapping.Wrap
        };
        Grid.SetColumn(titleText, 0);
        titleRow.Children.Add(titleText);

        var counterText = new TextBlock
        {
            Text = $"Chapter {idx + 1} of {Chapters.Count}",
            FontSize = 12,
            Foreground = ParseBrush("#64748B", "#64748B"),
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(16, 0, 0, 4)
        };
        Grid.SetColumn(counterText, 1);
        titleRow.Children.Add(counterText);
        headerStack.Children.Add(titleRow);

        headerStack.Children.Add(new SelectableTextBlock
        {
            Text = chapter.Lead,
            FontSize = 13.5,
            LineHeight = 22,
            Foreground = ParseBrush("#CBD5E1", "#CBD5E1"),
            SelectionBrush = TextSelectionBrush,
            TextWrapping = TextWrapping.Wrap
        });

        if (!string.IsNullOrWhiteSpace(chapter.CalloutTitle) && !string.IsNullOrWhiteSpace(chapter.CalloutBody))
        {
            var calloutStack = new StackPanel { Spacing = 4 };
            calloutStack.Children.Add(new SelectableTextBlock
            {
                Text = chapter.CalloutTitle,
                FontSize = 12.5,
                FontWeight = FontWeight.SemiBold,
                Foreground = ParseBrush("#FCD34D", "#FCD34D"),
                SelectionBrush = TextSelectionBrush,
                TextWrapping = TextWrapping.Wrap
            });
            calloutStack.Children.Add(new SelectableTextBlock
            {
                Text = chapter.CalloutBody,
                FontSize = 12,
                LineHeight = 19,
                Foreground = ParseBrush("#FDE68A", "#FDE68A"),
                SelectionBrush = TextSelectionBrush,
                TextWrapping = TextWrapping.Wrap
            });

            headerStack.Children.Add(new Border
            {
                Background = ParseBrush("#1A1610", "#1A1610"),
                BorderBrush = ParseBrush("#D97706", "#D97706"),
                BorderThickness = new Thickness(3, 0, 0, 0),
                CornerRadius = new CornerRadius(0, 6, 6, 0),
                Padding = new Thickness(14, 10),
                Margin = new Thickness(0, 6, 0, 0),
                Child = calloutStack
            });
        }

        GuideArticlePanel.Children.Add(headerStack);
        GuideArticlePanel.Children.Add(MakeDivider("#1E2230"));

        GuideArticlePanel.Children.Add(new TextBlock
        {
            Text = "Click any section below to read it.",
            FontSize = 11.5,
            Foreground = ParseBrush("#64748B", "#64748B"),
            Margin = new Thickness(0, 14, 0, 10)
        });

        // Sparse collapsible linear sections (all collapsed initially)
        foreach (GuideSection section in chapter.Sections)
        {
            GuideArticlePanel.Children.Add(BuildCollapsibleSection(section));
            GuideArticlePanel.Children.Add(MakeDivider("#1C202C"));
        }

        // Bottom previous / next chapter navigation
        var bottomNav = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
            Margin = new Thickness(0, 28, 0, 0)
        };

        if (idx > 0)
        {
            GuideChapter prev = Chapters[idx - 1];
            var prevBtn = new Button
            {
                Classes = { "secondaryPillBtn" },
                Content = $"← Previous: {prev.Title}",
                MinHeight = 30,
                Padding = new Thickness(12, 5),
                FontSize = 11.5
            };
            prevBtn.Click += (_, _) => NavigateToTopic(prev.Id);
            Grid.SetColumn(prevBtn, 0);
            bottomNav.Children.Add(prevBtn);
        }

        if (idx >= 0 && idx < Chapters.Count - 1)
        {
            GuideChapter next = Chapters[idx + 1];
            var nextBtn = new Button
            {
                Classes = { "secondaryPillBtn" },
                Content = $"Next: {next.Title} →",
                MinHeight = 30,
                Padding = new Thickness(12, 5),
                FontSize = 11.5
            };
            nextBtn.Click += (_, _) => NavigateToTopic(next.Id);
            Grid.SetColumn(nextBtn, 2);
            bottomNav.Children.Add(nextBtn);
        }

        GuideArticlePanel.Children.Add(bottomNav);
    }

    private static Control BuildCollapsibleSection(GuideSection section)
    {
        var bodyStack = new StackPanel { Spacing = 10 };
        foreach (string para in section.Paragraphs)
        {
            bodyStack.Children.Add(new SelectableTextBlock
            {
                Text = para,
                FontSize = 13,
                LineHeight = 22,
                Foreground = ParseBrush("#CBD5E1", "#CBD5E1"),
                SelectionBrush = TextSelectionBrush,
                TextWrapping = TextWrapping.Wrap
            });
        }

        var bodyContainer = new Border
        {
            IsVisible = false,
            BorderThickness = new Thickness(2, 0, 0, 0),
            BorderBrush = ParseBrush(section.AccentHex, "#3B82F6"),
            Margin = new Thickness(14, 2, 12, 18),
            Padding = new Thickness(16, 4, 0, 4),
            Child = bodyStack
        };

        var headerGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto")
        };

        if (!string.IsNullOrWhiteSpace(section.StepTag))
        {
            var stepText = new TextBlock
            {
                Text = section.StepTag,
                FontFamily = MonoFont,
                FontSize = 12,
                FontWeight = FontWeight.SemiBold,
                Foreground = ParseBrush(section.AccentHex, "#94A3B8"),
                Width = 30,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 3, 4, 0)
            };
            Grid.SetColumn(stepText, 0);
            headerGrid.Children.Add(stepText);
        }

        var titleStack = new StackPanel { Spacing = 3 };
        titleStack.Children.Add(new TextBlock
        {
            Text = section.Title,
            FontSize = 14.5,
            FontWeight = FontWeight.SemiBold,
            Foreground = ParseBrush("#F1F5F9", "#F1F5F9"),
            TextWrapping = TextWrapping.Wrap
        });
        if (!string.IsNullOrWhiteSpace(section.Teaser))
        {
            titleStack.Children.Add(new TextBlock
            {
                Text = section.Teaser,
                FontSize = 12,
                Foreground = ParseBrush("#94A3B8", "#94A3B8"),
                TextWrapping = TextWrapping.Wrap
            });
        }
        Grid.SetColumn(titleStack, 1);
        headerGrid.Children.Add(titleStack);

        var toggleMark = new TextBlock
        {
            Text = "+",
            FontSize = 17,
            Foreground = ParseBrush("#64748B", "#64748B"),
            Margin = new Thickness(16, 0, 4, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(toggleMark, 2);
        headerGrid.Children.Add(toggleMark);

        var headerRow = new Border
        {
            Classes = { "guideRow" },
            Padding = new Thickness(10, 14),
            Child = headerGrid
        };

        var toggleBtn = new Button
        {
            Classes = { "stepCardBtn" },
            Content = headerRow
        };
        toggleBtn.Click += (_, _) =>
        {
            bool nextOpen = !bodyContainer.IsVisible;
            bodyContainer.IsVisible = nextOpen;
            toggleMark.Text = nextOpen ? "−" : "+";
        };

        var container = new StackPanel { Spacing = 0 };
        container.Children.Add(toggleBtn);
        container.Children.Add(bodyContainer);
        return container;
    }

    private static Border MakeDivider(string hex) => new()
    {
        Height = 1,
        Background = ParseBrush(hex, "#1C202C"),
        HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch
    };

    private static IBrush ParseBrush(string hex, string fallback)
    {
        try { return new SolidColorBrush(Color.Parse(hex)); }
        catch { return new SolidColorBrush(Color.Parse(fallback)); }
    }
}
