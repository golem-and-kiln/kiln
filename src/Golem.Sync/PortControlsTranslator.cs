using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Golem.Sync;

public static class PortControlsTranslator
{
    private static readonly HashSet<string> LegacyRawConsoleActionIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "a_button", "b_button", "c_up", "c_down", "c_left", "c_right",
        "dpad_up", "dpad_down", "dpad_left", "dpad_right",
        "analog_up", "analog_down", "analog_left", "analog_right",
        "l_shoulder", "r_shoulder", "z_trigger", "start",
        "cross", "circle", "square", "triangle",
        "l1", "l2", "l3", "r1", "r2", "r3", "select", "up", "down", "left", "right"
    };

    public static readonly IReadOnlyList<string> KbmOptions =
    [
        "Unbound",
        "Mouse Move", "Mouse Left", "Mouse Right", "Mouse Middle", "Mouse 4", "Mouse 5",
        "Scroll Up", "Scroll Down",
        "W", "A", "S", "D",
        "Q", "E", "R", "T", "F", "G", "Z", "X", "C", "V", "B", "H",
        "I", "J", "K", "L", "M", "N", "O", "P", "U", "Y",
        "Space", "Left Shift", "Right Shift", "Left Ctrl", "Right Ctrl", "Left Alt",
        "Tab", "Enter", "Escape", "Backspace",
        "Up", "Down", "Left", "Right",
        "1", "2", "3", "4", "5", "6", "7", "8", "9", "0",
        "F1", "F2", "F3", "F4", "F5", "F6", "F7", "F8", "F9", "F10", "F11", "F12"
    ];

    public static readonly IReadOnlyList<string> ControllerOptions =
    [
        "Unbound",
        "A", "B", "X", "Y",
        "LB", "RB", "LT", "RT",
        "LS Click", "RS Click",
        "Start", "Back / View",
        "Left Stick", "Right Stick",
        "Left Stick Up", "Left Stick Down", "Left Stick Left", "Left Stick Right",
        "Right Stick Up", "Right Stick Down", "Right Stick Left", "Right Stick Right",
        "D-Pad", "D-Pad Up", "D-Pad Down", "D-Pad Left", "D-Pad Right"
    ];

    public static GameControlsConfig BuildDefaultConfig(
        string gameIdOrTitle,
        string platform,
        IReadOnlyList<ControlBindingEntry>? explicitDefaults = null)
    {
        string plat = (platform ?? "").Trim().ToLowerInvariant();
        List<ControlBindingEntry> raw = explicitDefaults is { Count: > 0 }
            ? explicitDefaults.Select(CloneEntry).ToList()
            : BuildGameExclusiveDefaults(gameIdOrTitle);

        return new GameControlsConfig
        {
            GameId = gameIdOrTitle,
            Platform = plat,
            Customized = false,
            Bindings = raw,
            UpdatedUtc = DateTime.UtcNow.ToString("O")
        };
    }

    public static GameControlsConfig NormalizeSorted(
        GameControlsConfig config,
        IReadOnlyList<ControlBindingEntry>? explicitDefaults = null)
    {
        GameControlsConfig defaults = BuildDefaultConfig(config.GameId, config.Platform, explicitDefaults);

        if (!config.Customized && (config.Bindings.Count == 0 || IsLegacyRawConsoleButtonSet(config.Bindings)))
        {
            config.Bindings = defaults.Bindings;
            return config;
        }

        var defaultById = defaults.Bindings.ToDictionary(b => b.ActionId, StringComparer.OrdinalIgnoreCase);
        var normalized = new List<ControlBindingEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (ControlBindingEntry existing in config.Bindings)
        {
            if (string.IsNullOrWhiteSpace(existing.ActionId) && string.IsNullOrWhiteSpace(existing.DisplayName))
                continue;

            string actionId = string.IsNullOrWhiteSpace(existing.ActionId)
                ? SlugifyActionId(existing.DisplayName)
                : existing.ActionId.Trim();

            if (!seen.Add(actionId)) continue;

            defaultById.TryGetValue(actionId, out ControlBindingEntry? def);
            string dispName = !string.IsNullOrWhiteSpace(existing.DisplayName)
                ? existing.DisplayName.Trim()
                : (def?.DisplayName ?? actionId);
            string? desc = !string.IsNullOrWhiteSpace(existing.Description)
                ? existing.Description.Trim()
                : def?.Description;
            string defKbm = !string.IsNullOrWhiteSpace(existing.DefaultKbm)
                ? existing.DefaultKbm
                : (def?.DefaultKbm ?? "Unbound");
            string defCtrl = !string.IsNullOrWhiteSpace(existing.DefaultController)
                ? existing.DefaultController
                : (def?.DefaultController ?? "Unbound");

            normalized.Add(new ControlBindingEntry
            {
                ActionId = actionId,
                DisplayName = dispName,
                Description = desc,
                KbmBinding = string.IsNullOrWhiteSpace(existing.KbmBinding) ? defKbm : existing.KbmBinding,
                ControllerBinding = string.IsNullOrWhiteSpace(existing.ControllerBinding) ? defCtrl : existing.ControllerBinding,
                DefaultKbm = defKbm,
                DefaultController = defCtrl
            });
        }

        if (normalized.Count == 0)
        {
            normalized = defaults.Bindings;
        }

        config.Bindings = normalized;
        return config;
    }

    public static GameControlsConfig LoadFromSettingsJson(string? settingsJsonPath, string gameIdOrTitle, string platform)
    {
        if (!string.IsNullOrWhiteSpace(settingsJsonPath) && File.Exists(settingsJsonPath))
        {
            try
            {
                if (JsonNode.Parse(File.ReadAllText(settingsJsonPath)) is JsonObject root
                    && root["controls"] is JsonObject controlsObj)
                {
                    return LoadFromControlsNode(controlsObj, gameIdOrTitle, platform);
                }
            }
            catch
            {
            }
        }
        return BuildDefaultConfig(gameIdOrTitle, platform);
    }

    public static GameControlsConfig LoadFromControlsNode(JsonObject? controlsObj, string gameIdOrTitle, string platform)
    {
        string plat = (platform ?? "").Trim().ToLowerInvariant();
        if (controlsObj is null)
        {
            return BuildDefaultConfig(gameIdOrTitle, plat);
        }

        if (controlsObj["action_bindings"] is JsonArray actionArr && actionArr.Count > 0)
        {
            var entries = new List<ControlBindingEntry>();
            foreach (JsonNode? node in actionArr)
            {
                if (node is not JsonObject obj) continue;
                string name = obj["name"]?.GetValue<string>() ?? "";
                string id = obj["id"]?.GetValue<string>() ?? "";
                if (string.IsNullOrWhiteSpace(id)) id = SlugifyActionId(name);
                if (string.IsNullOrWhiteSpace(name)) name = id;
                if (string.IsNullOrWhiteSpace(id)) continue;

                string? desc = obj["description"]?.GetValue<string>();
                string kbm = obj["kbm"]?.GetValue<string>() ?? "Unbound";
                string ctrl = obj["controller"]?.GetValue<string>() ?? "Unbound";
                string defKbm = obj["default_kbm"]?.GetValue<string>() ?? kbm;
                string defCtrl = obj["default_controller"]?.GetValue<string>() ?? ctrl;

                entries.Add(new ControlBindingEntry
                {
                    ActionId = id,
                    DisplayName = name,
                    Description = string.IsNullOrWhiteSpace(desc) ? null : desc,
                    KbmBinding = kbm,
                    ControllerBinding = ctrl,
                    DefaultKbm = defKbm,
                    DefaultController = defCtrl
                });
            }

            if (entries.Count > 0)
            {
                return NormalizeSorted(new GameControlsConfig
                {
                    GameId = gameIdOrTitle,
                    Platform = plat,
                    Customized = true,
                    Bindings = entries,
                    UpdatedUtc = DateTime.UtcNow.ToString("O")
                });
            }
        }

        if (controlsObj["golem_play_bindings"] is JsonObject gpMap && gpMap.Count > 0)
        {
            var entries = new List<ControlBindingEntry>();
            foreach (KeyValuePair<string, JsonNode?> kv in gpMap)
            {
                if (kv.Value is not JsonObject obj) continue;
                string name = obj["name"]?.GetValue<string>() ?? kv.Key;
                string? desc = obj["description"]?.GetValue<string>();
                string kbm = obj["kbm"]?.GetValue<string>() ?? "Unbound";
                string ctrl = obj["controller"]?.GetValue<string>() ?? "Unbound";
                entries.Add(new ControlBindingEntry
                {
                    ActionId = kv.Key,
                    DisplayName = name,
                    Description = string.IsNullOrWhiteSpace(desc) ? null : desc,
                    KbmBinding = kbm,
                    ControllerBinding = ctrl,
                    DefaultKbm = kbm,
                    DefaultController = ctrl
                });
            }

            if (entries.Count > 0 && !IsLegacyRawConsoleButtonSet(entries))
            {
                return NormalizeSorted(new GameControlsConfig
                {
                    GameId = gameIdOrTitle,
                    Platform = plat,
                    Customized = true,
                    Bindings = entries,
                    UpdatedUtc = DateTime.UtcNow.ToString("O")
                });
            }
        }

        return BuildDefaultConfig(gameIdOrTitle, plat);
    }

    public static void WriteControlsToJsonObject(
        JsonObject controlsObj,
        GameControlsConfig config,
        bool writeLegacyPlatformBindings = false)
    {
        var actionArr = new JsonArray();
        var gpMap = new JsonObject();
        foreach (ControlBindingEntry b in config.Bindings)
        {
            var itemObj = new JsonObject
            {
                ["id"] = b.ActionId,
                ["name"] = b.DisplayName
            };
            if (!string.IsNullOrWhiteSpace(b.Description))
            {
                itemObj["description"] = b.Description;
            }
            itemObj["kbm"] = b.KbmBinding;
            itemObj["controller"] = b.ControllerBinding;
            itemObj["default_kbm"] = b.DefaultKbm;
            itemObj["default_controller"] = b.DefaultController;
            actionArr.Add(itemObj);

            var gpEntry = new JsonObject
            {
                ["name"] = b.DisplayName,
                ["kbm"] = b.KbmBinding,
                ["controller"] = b.ControllerBinding
            };
            if (!string.IsNullOrWhiteSpace(b.Description))
            {
                gpEntry["description"] = b.Description;
            }
            gpMap[b.ActionId] = gpEntry;
        }

        controlsObj["action_bindings"] = actionArr;
        controlsObj["golem_play_bindings"] = gpMap;

        if (!writeLegacyPlatformBindings) return;

        string plat = (config.Platform ?? "").Trim().ToLowerInvariant();
        if (plat == "ps2")
        {
            controlsObj["layout"] = "ps2";
            if (controlsObj["bindings"] is not JsonObject bindingsObj)
            {
                bindingsObj = new JsonObject();
                controlsObj["bindings"] = bindingsObj;
            }
            var ps2Obj = new JsonObject();
            foreach (ControlBindingEntry b in config.Bindings)
            {
                var arr = new JsonArray();
                string? kbmTok = ToPs2Token(b.KbmBinding);
                string? padTok = ToPs2Token(b.ControllerBinding);
                if (!string.IsNullOrEmpty(kbmTok)) arr.Add(kbmTok);
                if (!string.IsNullOrEmpty(padTok)) arr.Add(padTok);
                ps2Obj[b.ActionId] = arr;
            }
            bindingsObj["ps2"] = ps2Obj;
        }
        else if (plat == "n64")
        {
            if (config.Customized)
            {
                controlsObj["profile"] = "Custom";
            }
            var customArr = new JsonArray();
            foreach (ControlBindingEntry b in config.Bindings)
            {
                JsonObject? entry = ToN64CustomEntry(b.DisplayName, b.ControllerBinding, b.KbmBinding);
                if (entry is not null)
                {
                    customArr.Add(entry);
                }
            }
            controlsObj["custom_bindings"] = customArr;
        }
    }

    public static void ApplyControlsToSettingsJson(string settingsJsonPath, GameControlsConfig config)
    {
        string? dir = Path.GetDirectoryName(settingsJsonPath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        JsonObject root;
        if (File.Exists(settingsJsonPath))
        {
            try
            {
                root = JsonNode.Parse(File.ReadAllText(settingsJsonPath)) as JsonObject ?? new JsonObject();
            }
            catch
            {
                root = new JsonObject();
            }
        }
        else
        {
            root = new JsonObject();
        }

        if (root["controls"] is not JsonObject controlsObj)
        {
            controlsObj = new JsonObject();
            root["controls"] = controlsObj;
        }

        WriteControlsToJsonObject(controlsObj, config, writeLegacyPlatformBindings: false);

        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
        {
            root.WriteTo(writer);
        }
        File.WriteAllBytes(settingsJsonPath, ms.ToArray());
    }

    public static string SlugifyActionId(string displayName)
    {
        if (string.IsNullOrWhiteSpace(displayName)) return "action";
        var sb = new StringBuilder(displayName.Length);
        bool prevUnderscore = false;
        foreach (char ch in displayName.Trim().ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(ch))
            {
                sb.Append(ch);
                prevUnderscore = false;
            }
            else if (!prevUnderscore && sb.Length > 0)
            {
                sb.Append('_');
                prevUnderscore = true;
            }
        }
        string slug = sb.ToString().Trim('_');
        return string.IsNullOrEmpty(slug) ? "action" : slug;
    }

    private static bool IsLegacyRawConsoleButtonSet(IReadOnlyList<ControlBindingEntry> bindings)
    {
        if (bindings.Count == 0) return false;
        return bindings.All(b => LegacyRawConsoleActionIds.Contains(b.ActionId));
    }

    private static ControlBindingEntry CloneEntry(ControlBindingEntry src) => new()
    {
        ActionId = src.ActionId,
        DisplayName = src.DisplayName,
        Description = src.Description,
        KbmBinding = src.KbmBinding,
        ControllerBinding = src.ControllerBinding,
        DefaultKbm = src.DefaultKbm,
        DefaultController = src.DefaultController
    };

    private static List<ControlBindingEntry> BuildGameExclusiveDefaults(string gameIdOrTitle)
    {
        string key = (gameIdOrTitle ?? "").Trim().ToLowerInvariant();

        if (key.Contains("castlevania", StringComparison.Ordinal) || key.Contains("legacy of darkness", StringComparison.Ordinal))
        {
            return
            [
                Entry("move_forward", "Move Forward", "Camera-relative movement", "W", "Left Stick Up"),
                Entry("move_backward", "Move Backward", "Camera-relative movement", "S", "Left Stick Down"),
                Entry("move_left", "Move Left", "Camera-relative movement", "A", "Left Stick Left"),
                Entry("move_right", "Move Right", "Camera-relative movement", "D", "Left Stick Right"),
                Entry("camera_look", "Camera Look", "3rd-person orbit / switch target", "Mouse Move", "Right Stick"),
                Entry("jump", "Jump / Ledge Jump", null, "Space", "A"),
                Entry("primary_attack", "Primary Attack", "Whip / main weapon", "Mouse Left", "RT"),
                Entry("close_attack", "Close Attack", null, "F", "RB"),
                Entry("sub_weapon", "Sub-Weapon", null, "Mouse Right", "LT"),
                Entry("slide_sprint", "Slide / Sprint", "Tap: Slide · Hold: Sprint", "Left Shift", "B"),
                Entry("use_pickup", "Use / Pickup", null, "E", "X"),
                Entry("walk_block", "Walk & Block / Guard", null, "Left Ctrl", "LB"),
                Entry("lock_on", "Lock-On / Recenter Camera", null, "Mouse Middle", "RS Click"),
                Entry("transform", "Transform / Revert", "Cornell Man-Beast", "Q", "LS Click"),
                Entry("camera_mode", "Camera Mode / 1st-Person", null, "Tab", "Back / View"),
                Entry("pause", "Pause / Menu", null, "Escape", "Start")
            ];
        }

        if (key.Contains("007", StringComparison.Ordinal) || key.Contains("world is not enough", StringComparison.Ordinal))
        {
            return
            [
                Entry("move_forward", "Move Forward", null, "W", "Left Stick Up"),
                Entry("move_backward", "Move Backward", null, "S", "Left Stick Down"),
                Entry("strafe_left", "Strafe Left", null, "A", "Left Stick Left"),
                Entry("strafe_right", "Strafe Right", null, "D", "Left Stick Right"),
                Entry("aim_look", "Aim / Camera Look", "FPS look", "Mouse Move", "Right Stick"),
                Entry("shoot", "Shoot / Fire", null, "Mouse Left", "RT"),
                Entry("aim_zoom", "Aim / Zoom (ADS)", null, "Mouse Right", "LT"),
                Entry("jump", "Jump", null, "Space", "A"),
                Entry("crouch", "Crouch", null, "C", "B"),
                Entry("use", "Use / Interact", null, "F", "X"),
                Entry("reload", "Reload", null, "R", "RB"),
                Entry("next_weapon", "Next Weapon", null, "Scroll Up", "D-Pad Up"),
                Entry("prev_weapon", "Previous Weapon", null, "Scroll Down", "D-Pad Down"),
                Entry("next_gadget", "Next Equipment / Gadget", null, "X", "D-Pad Right"),
                Entry("prev_gadget", "Previous Equipment / Gadget", null, "Z", "D-Pad Left"),
                Entry("swap_weapon_gadget", "Swap Weapon / Equipment", null, "Q", "Y"),
                Entry("punch", "Punch / Quick Melee", null, "V", "RS Click"),
                Entry("objectives", "Objectives", null, "Tab", "Back / View"),
                Entry("pause", "Pause / Menu", null, "Escape", "Start")
            ];
        }

        if (key.Contains("armorines", StringComparison.Ordinal))
        {
            return
            [
                Entry("move_forward", "Move Forward", null, "W", "Left Stick Up"),
                Entry("move_backward", "Move Backward", null, "S", "Left Stick Down"),
                Entry("strafe_left", "Strafe Left", null, "A", "Left Stick Left"),
                Entry("strafe_right", "Strafe Right", null, "D", "Left Stick Right"),
                Entry("look_aim", "Look / Aim Camera", null, "Mouse Move", "Right Stick"),
                Entry("shoot", "Shoot / Fire", null, "Mouse Left", "RT"),
                Entry("manual_aim", "Manual Aim / Zoom", null, "Mouse Right", "LT"),
                Entry("jump", "Jump", null, "Space", "A"),
                Entry("crouch", "Crouch", null, "Left Ctrl", "B"),
                Entry("interact", "Action / Interact", null, "E", "X"),
                Entry("reload", "Reload", null, "R", "Y"),
                Entry("gadget_jetpack", "Gadget / Jetpack", null, "Q", "LB"),
                Entry("switch_weapon", "Switch Weapon", null, "Scroll Up", "RB"),
                Entry("map", "Map", null, "Tab", "Back / View"),
                Entry("pause", "Pause / Menu", null, "Escape", "Start")
            ];
        }

        if (key.Contains("body harvest", StringComparison.Ordinal))
        {
            return
            [
                Entry("move_forward", "Move / Drive Forward", null, "W", "Left Stick Up"),
                Entry("move_backward", "Move / Drive Backward", null, "S", "Left Stick Down"),
                Entry("move_left", "Move / Steer Left", null, "A", "Left Stick Left"),
                Entry("move_right", "Move / Steer Right", null, "D", "Left Stick Right"),
                Entry("camera_look", "Camera Look", null, "Mouse Move", "Right Stick"),
                Entry("shoot", "Shoot / Fire", null, "Mouse Left", "RT"),
                Entry("manual_aim", "Manual Aim", null, "Mouse Right", "LT"),
                Entry("jump_enter", "Jump / Enter Vehicle", null, "Space", "A"),
                Entry("secondary_action", "Secondary Action / Horn", null, "F", "B"),
                Entry("interact", "Interact / Use", null, "E", "X"),
                Entry("switch_weapon", "Switch Weapon", null, "Scroll Up", "LB"),
                Entry("inventory_map", "Inventory / Map", null, "Tab", "Back / View"),
                Entry("pause", "Pause / Menu", null, "Escape", "Start")
            ];
        }

        if (key.Contains("jet force gemini", StringComparison.Ordinal))
        {
            return
            [
                Entry("move_forward", "Move Forward", null, "W", "Left Stick Up"),
                Entry("move_backward", "Move Backward", null, "S", "Left Stick Down"),
                Entry("strafe_left", "Strafe Left", null, "A", "Left Stick Left"),
                Entry("strafe_right", "Strafe Right", null, "D", "Left Stick Right"),
                Entry("camera_aim", "Camera / Aim Look", null, "Mouse Move", "Right Stick"),
                Entry("shoot", "Shoot / Fire", null, "Mouse Left", "RT"),
                Entry("manual_aim", "Manual Aim / Strafe Aim", null, "Mouse Right", "LT"),
                Entry("jump_jetpack", "Jump / Jetpack", null, "Space", "A"),
                Entry("crouch_dive", "Crouch / Dive", null, "Left Ctrl", "B"),
                Entry("interact", "Action / Interact", null, "E", "X"),
                Entry("reload_secondary", "Reload / Secondary", null, "R", "Y"),
                Entry("swap_weapon", "Jetpack / Swap Weapon", null, "Q", "LB"),
                Entry("next_weapon", "Next Weapon", null, "Scroll Up", "RB"),
                Entry("pause", "Pause / Menu", null, "Escape", "Start")
            ];
        }

        if (key.Contains("shadow tower", StringComparison.Ordinal) || key.Contains("eternal ring", StringComparison.Ordinal))
        {
            return
            [
                Entry("move_forward", "Move Forward", null, "W", "Left Stick Up"),
                Entry("move_backward", "Move Backward", null, "S", "Left Stick Down"),
                Entry("strafe_left", "Strafe Left", null, "A", "Left Stick Left"),
                Entry("strafe_right", "Strafe Right", null, "D", "Left Stick Right"),
                Entry("camera_look", "Camera Look", null, "Mouse Move", "Right Stick"),
                Entry("attack", "Attack / Right Hand", null, "Mouse Left", "RT"),
                Entry("magic", "Magic / Left Hand", null, "Mouse Right", "LT"),
                Entry("guard", "Guard / Parry", null, "Q", "LB"),
                Entry("dodge", "Dodge / Step", null, "Space", "B"),
                Entry("interact", "Interact / Examine", null, "E", "A"),
                Entry("sprint", "Run / Sprint", null, "Left Shift", "LS Click"),
                Entry("cycle_weapon", "Cycle Weapon / Spell", null, "Scroll Up", "RB"),
                Entry("inventory", "Equipment / Inventory", null, "Tab", "Y"),
                Entry("map", "Map", null, "M", "Back / View"),
                Entry("pause", "Pause / Menu", null, "Escape", "Start")
            ];
        }

        if (key.Contains("evergrace", StringComparison.Ordinal))
        {
            return
            [
                Entry("move_forward", "Move Forward", null, "W", "Left Stick Up"),
                Entry("move_backward", "Move Backward", null, "S", "Left Stick Down"),
                Entry("move_left", "Move Left", null, "A", "Left Stick Left"),
                Entry("move_right", "Move Right", null, "D", "Left Stick Right"),
                Entry("camera_orbit", "Camera Orbit", null, "Mouse Move", "Right Stick"),
                Entry("attack", "Attack", null, "Mouse Left", "RT"),
                Entry("palmira_magic", "Palmira Action / Magic", null, "Mouse Right", "LT"),
                Entry("guard", "Guard / Parry", null, "Q", "LB"),
                Entry("jump_dodge", "Jump / Dodge", null, "Space", "A"),
                Entry("interact", "Interact / Confirm", null, "E", "X"),
                Entry("sprint", "Sprint", null, "Left Shift", "LS Click"),
                Entry("recenter_camera", "Recenter Camera", null, "Mouse Middle", "RS Click"),
                Entry("character_menu", "Switch Character / Menu", null, "Tab", "Y"),
                Entry("pause", "Pause / Menu", null, "Escape", "Start")
            ];
        }

        if (key.Contains("michigan", StringComparison.Ordinal) || key.Contains("report from hell", StringComparison.Ordinal))
        {
            return
            [
                Entry("move_forward", "Move Forward", null, "W", "Left Stick Up"),
                Entry("move_backward", "Move Backward", null, "S", "Left Stick Down"),
                Entry("strafe_left", "Strafe Left", null, "A", "Left Stick Left"),
                Entry("strafe_right", "Strafe Right", null, "D", "Left Stick Right"),
                Entry("camera_aim", "Camera Aim / Look", null, "Mouse Move", "Right Stick"),
                Entry("tag_focus", "Tag / Focus Subject", null, "Mouse Left", "RT"),
                Entry("zoom_viewfinder", "Zoom / Viewfinder", null, "Mouse Right", "LT"),
                Entry("interact", "Interact / Action", null, "E", "A"),
                Entry("push_shove", "Push / Shove", null, "F", "X"),
                Entry("sprint", "Run / Sprint", null, "Left Shift", "B"),
                Entry("turn_180", "Turn 180°", null, "Q", "RB"),
                Entry("pause", "Pause / Menu", null, "Escape", "Start")
            ];
        }

        return
        [
            Entry("move_forward", "Move Forward", null, "W", "Left Stick Up"),
            Entry("move_backward", "Move Backward", null, "S", "Left Stick Down"),
            Entry("move_left", "Move Left", null, "A", "Left Stick Left"),
            Entry("move_right", "Move Right", null, "D", "Left Stick Right"),
            Entry("camera_look", "Camera / Aim Look", null, "Mouse Move", "Right Stick"),
            Entry("primary_action", "Primary Action / Attack", null, "Mouse Left", "RT"),
            Entry("secondary_aim", "Secondary / Aim", null, "Mouse Right", "LT"),
            Entry("jump", "Jump / Evade", null, "Space", "A"),
            Entry("interact", "Interact / Use", null, "E", "X"),
            Entry("crouch_guard", "Crouch / Guard", null, "Left Ctrl", "B"),
            Entry("reload_special", "Reload / Special", null, "R", "Y"),
            Entry("sprint", "Sprint", null, "Left Shift", "LS Click"),
            Entry("next_item", "Next Item / Weapon", null, "Scroll Up", "RB"),
            Entry("prev_item", "Previous Item / Weapon", null, "Scroll Down", "LB"),
            Entry("inventory_map", "Map / Inventory", null, "Tab", "Back / View"),
            Entry("pause", "Pause / Menu", null, "Escape", "Start")
        ];
    }

    private static ControlBindingEntry Entry(string id, string name, string? description, string defKbm, string defCtrl) => new()
    {
        ActionId = id,
        DisplayName = name,
        Description = description,
        KbmBinding = defKbm,
        ControllerBinding = defCtrl,
        DefaultKbm = defKbm,
        DefaultController = defCtrl
    };

    private static string? ToPs2Token(string binding)
    {
        if (string.IsNullOrWhiteSpace(binding) || binding.Equals("Unbound", StringComparison.OrdinalIgnoreCase))
            return null;

        return binding switch
        {
            "Mouse Left" => "mouse:left",
            "Mouse Right" => "mouse:right",
            "Mouse Middle" => "mouse:middle",
            "A" => "pad:a",
            "B" => "pad:b",
            "X" => "pad:x",
            "Y" => "pad:y",
            "LB" => "pad:leftshoulder",
            "RB" => "pad:rightshoulder",
            "LT" => "trigger:left",
            "RT" => "trigger:right",
            "LS Click" => "pad:leftstick",
            "RS Click" => "pad:rightstick",
            "Start" => "pad:start",
            "Back / View" => "pad:back",
            "D-Pad Up" => "pad:dpup",
            "D-Pad Down" => "pad:dpdown",
            "D-Pad Left" => "pad:dpleft",
            "D-Pad Right" => "pad:dpright",
            "Left Shift" => "key:Left Shift",
            "Left Ctrl" => "key:Left Ctrl",
            _ => $"key:{binding}"
        };
    }

    private static JsonObject? ToN64CustomEntry(string actionName, string controllerBinding, string kbmBinding)
    {
        if (!string.IsNullOrWhiteSpace(controllerBinding) && !controllerBinding.Equals("Unbound", StringComparison.OrdinalIgnoreCase))
        {
            (string type, int index, int dir)? mapped = controllerBinding switch
            {
                "A" => ("gc_button", 0, 0),
                "B" => ("gc_button", 1, 0),
                "X" => ("gc_button", 2, 0),
                "Y" => ("gc_button", 3, 0),
                "Back / View" => ("gc_button", 4, 0),
                "Start" => ("gc_button", 6, 0),
                "LS Click" => ("gc_button", 7, 0),
                "RS Click" => ("gc_button", 8, 0),
                "LB" => ("gc_button", 9, 0),
                "RB" => ("gc_button", 10, 0),
                "D-Pad Up" => ("gc_button", 11, 0),
                "D-Pad Down" => ("gc_button", 12, 0),
                "D-Pad Left" => ("gc_button", 13, 0),
                "D-Pad Right" => ("gc_button", 14, 0),
                "Left Stick Left" => ("gc_axis", 0, -1),
                "Left Stick Right" => ("gc_axis", 0, 1),
                "Left Stick Up" => ("gc_axis", 1, -1),
                "Left Stick Down" => ("gc_axis", 1, 1),
                "Right Stick Left" => ("gc_axis", 2, -1),
                "Right Stick Right" => ("gc_axis", 2, 1),
                "Right Stick Up" => ("gc_axis", 3, -1),
                "Right Stick Down" => ("gc_axis", 3, 1),
                "LT" => ("gc_axis", 4, 1),
                "RT" => ("gc_axis", 5, 1),
                _ => null
            };
            if (mapped is not null)
            {
                return new JsonObject
                {
                    ["action"] = actionName,
                    ["type"] = mapped.Value.type,
                    ["index"] = mapped.Value.index,
                    ["dir"] = mapped.Value.dir
                };
            }
        }

        if (!string.IsNullOrWhiteSpace(kbmBinding) && !kbmBinding.Equals("Unbound", StringComparison.OrdinalIgnoreCase))
        {
            int scancode = ToSdlScancode(kbmBinding);
            if (scancode > 0)
            {
                return new JsonObject
                {
                    ["action"] = actionName,
                    ["type"] = "key",
                    ["index"] = scancode,
                    ["dir"] = 0
                };
            }
            int mouseBtn = kbmBinding switch
            {
                "Mouse Left" => 1,
                "Mouse Middle" => 2,
                "Mouse Right" => 3,
                _ => 0
            };
            if (mouseBtn > 0)
            {
                return new JsonObject
                {
                    ["action"] = actionName,
                    ["type"] = "mouse",
                    ["index"] = mouseBtn,
                    ["dir"] = 0
                };
            }
        }

        return null;
    }

    private static int ToSdlScancode(string key) => key switch
    {
        "A" => 4, "B" => 5, "C" => 6, "D" => 7, "E" => 8, "F" => 9, "G" => 10,
        "H" => 11, "I" => 12, "J" => 13, "K" => 14, "L" => 15, "M" => 16,
        "N" => 17, "O" => 18, "P" => 19, "Q" => 20, "R" => 21, "S" => 22,
        "T" => 23, "U" => 24, "V" => 25, "W" => 26, "X" => 27, "Y" => 28, "Z" => 29,
        "1" => 30, "2" => 31, "3" => 32, "4" => 33, "5" => 34, "6" => 35, "7" => 36, "8" => 37, "9" => 38, "0" => 39,
        "Enter" => 40, "Escape" => 41, "Backspace" => 42, "Tab" => 43, "Space" => 44,
        "F1" => 58, "F2" => 59, "F3" => 60, "F4" => 61, "F5" => 62, "F6" => 63,
        "F7" => 64, "F8" => 65, "F9" => 66, "F10" => 67, "F11" => 68, "F12" => 69,
        "Right" => 79, "Left" => 80, "Down" => 81, "Up" => 82,
        "Left Ctrl" => 224, "Left Shift" => 225, "Left Alt" => 226,
        "Right Ctrl" => 228, "Right Shift" => 229,
        _ => 0
    };

    /// <summary>
    /// Loads canonical developer-approved default controls from <c>userdata/default_controls.json</c>.
    /// Promotes each saved binding into its entry's <c>DefaultKbm</c> and <c>DefaultController</c> values.
    /// </summary>
    public static GameControlsConfig? LoadDefaultControlsFile(
        string? defaultControlsPath,
        string gameIdOrTitle,
        string platform)
    {
        if (string.IsNullOrWhiteSpace(defaultControlsPath) || !File.Exists(defaultControlsPath))
        {
            return null;
        }

        try
        {
            string raw = File.ReadAllText(defaultControlsPath);
            GameControlsConfig? parsed = JsonSerializer.Deserialize<GameControlsConfig>(raw, GolemSyncDefaults.JsonOptions);
            if (parsed is null || parsed.Bindings.Count == 0)
            {
                return null;
            }

            if (string.IsNullOrWhiteSpace(parsed.GameId)) parsed.GameId = gameIdOrTitle;
            if (string.IsNullOrWhiteSpace(parsed.Platform)) parsed.Platform = (platform ?? "").Trim().ToLowerInvariant();
            parsed.Customized = true;

            foreach (ControlBindingEntry entry in parsed.Bindings)
            {
                entry.KbmBinding = string.IsNullOrWhiteSpace(entry.KbmBinding) ? "Unbound" : entry.KbmBinding.Trim();
                entry.ControllerBinding = string.IsNullOrWhiteSpace(entry.ControllerBinding) ? "Unbound" : entry.ControllerBinding.Trim();
                entry.DefaultKbm = entry.KbmBinding;
                entry.DefaultController = entry.ControllerBinding;
            }

            NormalizeSorted(parsed);
            parsed.Customized = false;
            return parsed;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Writes canonical developer-approved default controls to <c>userdata/default_controls.json</c>.
    /// Every binding is promoted to the new holy-grail default (<c>DefaultKbm</c>/<c>DefaultController</c>).
    /// </summary>
    public static void SaveDefaultControlsFile(string defaultControlsPath, GameControlsConfig config)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(defaultControlsPath);
        ArgumentNullException.ThrowIfNull(config);

        string? parentDir = Path.GetDirectoryName(defaultControlsPath);
        if (!string.IsNullOrWhiteSpace(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

        var canonical = new GameControlsConfig
        {
            GameId = config.GameId,
            Platform = (config.Platform ?? "").Trim().ToLowerInvariant(),
            Customized = false,
            UpdatedUtc = DateTime.UtcNow.ToString("O"),
            Bindings = config.Bindings.Select(b =>
            {
                string kbm = string.IsNullOrWhiteSpace(b.KbmBinding) ? "Unbound" : b.KbmBinding.Trim();
                string ctrl = string.IsNullOrWhiteSpace(b.ControllerBinding) ? "Unbound" : b.ControllerBinding.Trim();
                return new ControlBindingEntry
                {
                    ActionId = b.ActionId,
                    DisplayName = b.DisplayName,
                    Description = b.Description,
                    KbmBinding = kbm,
                    ControllerBinding = ctrl,
                    DefaultKbm = kbm,
                    DefaultController = ctrl
                };
            }).ToList()
        };

        string json = JsonSerializer.Serialize(canonical, GolemSyncDefaults.JsonOptions) + "\n";
        File.WriteAllText(defaultControlsPath, json, Encoding.UTF8);
    }
}
