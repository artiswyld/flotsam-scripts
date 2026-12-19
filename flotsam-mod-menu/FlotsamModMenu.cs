using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using PajamaLlama.Flotsam.Morale;
using PajamaLlama.Fltsm;
using UnityEngine;

namespace FlotsamModMenu
{
    /// <summary>
    /// In-game mod menu for Flotsam, shown as a small overlay window.
    ///
    ///   F1  open / close the item menu - pick any item from a searchable list to add it to storage
    ///   F2  max build size - raise the town tug (weight) capacity and let buildings be placed at any weight
    ///   F3  finish all research - finish the current research and unlock every tech tree node
    ///   F4  perfect health and happiness - restore every drifter's vitals, cure diseases and lock
    ///       their morale at maximum (press again to turn the lock off)
    ///
    /// Everything goes through the game's own classes (Community / Storage / Inventory / SubInventory /
    /// TechTree / CommunityResearch / Vitals / Morale), so the storage UI, research panel, drifter
    /// panel and morale display all stay consistent.
    /// </summary>
    [BepInPlugin(PluginGuid, PluginName, PluginVersion)]
    public class FlotsamModMenuPlugin : BaseUnityPlugin
    {
        public const string PluginGuid = "wyld.flotsam.modmenu";
        public const string PluginName = "Flotsam Mod Menu";
        public const string PluginVersion = "2.0.0";

        private const int WindowId = 0x464C4D31;

        private ConfigEntry<KeyboardShortcut> _menuKey;
        private ConfigEntry<KeyboardShortcut> _maxBuildKey;
        private ConfigEntry<KeyboardShortcut> _researchKey;
        private ConfigEntry<KeyboardShortcut> _perfectKey;
        private ConfigEntry<int> _itemAmount;
        private ConfigEntry<bool> _includeQuestItems;
        private ConfigEntry<int> _maxBuildCapacity;

        private static ManualLogSource Log;
        private Harmony _harmony;

        // Item menu state.
        private bool _menuOpen;
        private string _search = "";
        private string _amountText = "";
        private string _status = "";
        private Vector2 _scroll;
        private ItemProperties[] _items;

        // Max build size: while true, Engine.CanTug always answers yes and every engine's tug
        // capacity is kept at MaxBuildCapacity (also after another save loads).
        public static bool MaxBuildActive;
        private int _buildCheckFrame;

        // Perfect health and happiness: while true, vitals are reset, diseases cured and mood is
        // forced to the top of the morale range every frame.
        public static bool PerfectActive;
        private float _perfectNextApply;
        private int _perfectAgents;

        private void Awake()
        {
            Log = Logger;

            _menuKey = Config.Bind(
                "Hotkeys", "OpenMenu", new KeyboardShortcut(KeyCode.F1),
                "Open or close the item mod menu.");

            _maxBuildKey = Config.Bind(
                "Hotkeys", "MaxBuildSize", new KeyboardShortcut(KeyCode.F2),
                "Max out the town build size (tug / weight capacity) and allow building at any weight.");

            _researchKey = Config.Bind(
                "Hotkeys", "FinishResearch", new KeyboardShortcut(KeyCode.F3),
                "Finish the current research and unlock every tech tree node.");

            _perfectKey = Config.Bind(
                "Hotkeys", "PerfectHealthHappiness", new KeyboardShortcut(KeyCode.F4),
                "Toggle perfect health and happiness for every drifter: vitals restored, diseases " +
                "cured and morale locked at maximum.");

            _itemAmount = Config.Bind(
                "Items", "Amount", 100,
                new ConfigDescription(
                    "How many of the picked item to add per click in the item menu (default 100).",
                    new AcceptableValueRange<int>(1, 9999)));

            _includeQuestItems = Config.Bind(
                "Items", "IncludeQuestItems", false,
                "Also show quest items in the menu. Leave this off: quest items drive story progress " +
                "and can break quests.");

            _maxBuildCapacity = Config.Bind(
                "Build", "MaxBuildCapacity", 1000000,
                new ConfigDescription(
                    "Tug (weight) capacity the town gets on F2 (default 1000000).",
                    new AcceptableValueRange<int>(1000, 1000000000)));

            _amountText = _itemAmount.Value.ToString();

            _harmony = new Harmony(PluginGuid);
            ApplyPatches();

            Log.LogInfo($"{PluginName} {PluginVersion} loaded - {_menuKey.Value} = item menu, " +
                        $"{_maxBuildKey.Value} = max build size, {_researchKey.Value} = finish research, " +
                        $"{_perfectKey.Value} = perfect health and happiness.");
        }

        private void ApplyPatches()
        {
            try
            {
                _harmony.PatchAll(typeof(AlwaysCanTugPatch));
                _harmony.PatchAll(typeof(PerfectMoralePatch));

                MethodInfo canTug = AccessTools.Method(typeof(Engine), "CanTug");
                MethodInfo mood = AccessTools.Method(typeof(Morale), "ReturnMoodScore");
                Log.LogInfo("Engine.CanTug patch: " + (canTug != null && Harmony.GetPatchInfo(canTug)?.Postfixes.Count > 0 ? "ok" : "not attached"));
                Log.LogInfo("Morale.ReturnMoodScore patch: " + (mood != null && Harmony.GetPatchInfo(mood)?.Postfixes.Count > 0 ? "ok" : "not attached"));
            }
            catch (Exception e)
            {
                Log.LogWarning("Could not apply Harmony patches: " + e);
            }
        }

        private void Update()
        {
            if (_menuKey.Value.IsDown())
            {
                ToggleMenu();
            }
            if (_maxBuildKey.Value.IsDown())
            {
                ApplyMaxBuildSize();
            }
            if (_researchKey.Value.IsDown())
            {
                FinishAllResearch();
            }
            if (_perfectKey.Value.IsDown())
            {
                TogglePerfectHealthAndHappiness();
            }

            if (_menuOpen)
            {
                if (Input.GetKeyDown(KeyCode.Escape))
                {
                    _menuOpen = false;
                }
                UnityEngine.Cursor.visible = true;
                UnityEngine.Cursor.lockState = CursorLockMode.None;
            }

            if (MaxBuildActive && Time.frameCount >= _buildCheckFrame)
            {
                _buildCheckFrame = Time.frameCount + 120;
                KeepBuildCapacityMaxed();
            }

            if (PerfectActive && Time.unscaledTime >= _perfectNextApply)
            {
                _perfectNextApply = Time.unscaledTime + 0.5f;
                KeepPerfect();
            }
        }

        // ---------------------------------------------------------------- item menu

        private void ToggleMenu()
        {
            _menuOpen = !_menuOpen;
            if (_menuOpen)
            {
                _status = "";
                RefreshItems();
                UnityEngine.Cursor.visible = true;
                UnityEngine.Cursor.lockState = CursorLockMode.None;
            }
        }

        private void RefreshItems()
        {
            _items = null;
            GameSettings settings = GameManager.Settings;
            ItemSettings itemSettings = settings != null ? settings.ItemSettings : null;
            if (itemSettings == null || itemSettings.ItemProperties == null)
            {
                return;
            }

            List<ItemProperties> list = new List<ItemProperties>();
            ItemProperties[] all = itemSettings.ItemProperties;
            for (int i = 0; i < all.Length; i++)
            {
                ItemProperties props = all[i];
                if (props == null)
                {
                    continue;
                }
                if (props.name != null && props.name.StartsWith("DEPRECATED", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (props.IsQuestItem && !_includeQuestItems.Value)
                {
                    continue;
                }
                list.Add(props);
            }
            list.Sort((a, b) => string.Compare(DisplayName(a), DisplayName(b), StringComparison.OrdinalIgnoreCase));
            _items = list.ToArray();
        }

        private static string DisplayName(ItemProperties props)
        {
            if (props == null)
            {
                return "";
            }
            string name = null;
            try
            {
                name = props.LocalizedName;
            }
            catch
            {
                // fall back to the asset name
            }
            if (string.IsNullOrEmpty(name))
            {
                name = props.name;
            }
            return name ?? "";
        }

        private int ParsedAmount()
        {
            int value;
            if (!int.TryParse((_amountText ?? string.Empty).Trim(), out value) || value < 1)
            {
                return _itemAmount.Value;
            }
            return Mathf.Min(value, 9999);
        }

        private void AddItemFromMenu(ItemProperties props)
        {
            Community community = Community.PlayerCommunity;
            if (community == null)
            {
                _status = "Load a save first.";
                Log.LogWarning("Item menu: no game is loaded yet - load a save first.");
                return;
            }

            int amount = ParsedAmount();
            _amountText = amount.ToString();
            try
            {
                int added = GrantItem(community, props, amount);
                _status = $"Added {added} x {DisplayName(props)}.";
            }
            catch (Exception e)
            {
                _status = "Could not add " + DisplayName(props) + ": " + e.Message;
                Log.LogWarning($"Item menu: could not add '{props.name}': {e}");
            }
        }

        private void OnGUI()
        {
            if (!_menuOpen)
            {
                return;
            }

            float scale = Mathf.Max(1f, Screen.height / 1080f);
            Matrix4x4 previous = GUI.matrix;
            GUI.matrix = Matrix4x4.Scale(new Vector3(scale, scale, 1f));

            float virtualWidth = Screen.width / scale;
            float virtualHeight = Screen.height / scale;
            float width = Mathf.Min(900f, virtualWidth - 32f);
            float height = Mathf.Min(680f, virtualHeight - 32f);
            Rect rect = new Rect(
                Mathf.Max(0f, (virtualWidth - width) * 0.5f),
                Mathf.Max(0f, (virtualHeight - height) * 0.5f),
                width, height);

            GUI.Window(WindowId, rect, DrawWindow, "Flotsam Mod Menu");
            GUI.matrix = previous;
        }

        private void DrawWindow(int id)
        {
            GUILayout.BeginVertical();

            GUILayout.Label($"F1 menu   F2 max build size   F3 finish research   F4 perfect health & happiness   (Esc closes)");
            GUILayout.Space(4);

            GUILayout.BeginHorizontal();
            if (GUILayout.Button($"F2  Max build size [{(MaxBuildActive ? "MAXED" : "off")}]", GUILayout.Height(28)))
            {
                ApplyMaxBuildSize();
            }
            if (GUILayout.Button("F3  Finish all research", GUILayout.Height(28)))
            {
                FinishAllResearch();
            }
            if (GUILayout.Button($"F4  Perfect health & happiness [{(PerfectActive ? "ON" : "OFF")}]", GUILayout.Height(28)))
            {
                TogglePerfectHealthAndHappiness();
            }
            GUILayout.EndHorizontal();

            GUILayout.Space(8);
            GUILayout.Label("Pick an item to add it to your town storage:");

            GUILayout.BeginHorizontal();
            GUILayout.Label("Search", GUILayout.Width(56));
            _search = GUILayout.TextField(_search ?? string.Empty, GUILayout.MinWidth(240));
            GUILayout.Space(12);
            GUILayout.Label("Amount", GUILayout.Width(56));
            _amountText = GUILayout.TextField(_amountText ?? string.Empty, GUILayout.Width(80));
            GUILayout.FlexibleSpace();
            if (GUILayout.Button("Refresh list", GUILayout.Width(110)))
            {
                RefreshItems();
            }
            GUILayout.EndHorizontal();

            int amount = ParsedAmount();
            GUILayout.Space(4);

            if (_items == null)
            {
                GUILayout.Label(Community.PlayerCommunity == null
                    ? "Load a save first. Then press Refresh list."
                    : "No item list available yet. Press Refresh list.");
                GUILayout.FlexibleSpace();
            }
            else
            {
                string filter = (_search ?? string.Empty).Trim();
                List<ItemProperties> shown = new List<ItemProperties>();
                for (int i = 0; i < _items.Length; i++)
                {
                    ItemProperties props = _items[i];
                    if (filter.Length == 0 ||
                        DisplayName(props).IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0 ||
                        (props.name != null && props.name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0))
                    {
                        shown.Add(props);
                    }
                }

                GUILayout.Label($"{shown.Count} of {_items.Length} items. Click an item to add {amount}.");

                _scroll = GUILayout.BeginScrollView(_scroll, GUILayout.ExpandHeight(true));
                for (int i = 0; i < shown.Count; i++)
                {
                    ItemProperties props = shown[i];
                    string label = DisplayName(props);
                    if (GUILayout.Button(label, GUILayout.Height(24)))
                    {
                        AddItemFromMenu(props);
                    }
                }
                GUILayout.EndScrollView();
            }

            GUILayout.Space(4);
            if (!string.IsNullOrEmpty(_status))
            {
                GUILayout.Label(_status);
            }

            GUILayout.BeginHorizontal();
            GUILayout.Label(MaxBuildActive ? $"Build size: maxed ({_maxBuildCapacity.Value:N0})" : "Build size: normal");
            GUILayout.FlexibleSpace();
            GUILayout.Label(PerfectActive ? $"Perfect health & happiness: ON ({_perfectAgents} drifter(s))" : "Perfect health & happiness: OFF");
            GUILayout.FlexibleSpace();
            if (GUILayout.Button("Close (F1)", GUILayout.Width(110)))
            {
                _menuOpen = false;
            }
            GUILayout.EndHorizontal();

            GUILayout.EndVertical();
        }

        // ---------------------------------------------------------------- giving items

        private int GrantItem(Community community, ItemProperties props, int amount)
        {
            // Seed-tagged items are in no storage filter at all in vanilla Flotsam, so a seed can never
            // be stored by the game itself. Whitelist it on every storage filter first.
            for (int i = 0; i < community.Storages.Count; i++)
            {
                Storage storage = community.Storages[i];
                if (storage != null)
                {
                    AllowItemInFilter(storage, props);
                }
            }

            // AddFoundItem is the game's own discovery path: it registers the item with the storage
            // filters and unlocks the decoration the item pays for (Pine Tree Seeds -> pine tree).
            try
            {
                community.AddFoundItem(props);
            }
            catch (Exception e)
            {
                Log.LogWarning($"Could not register '{props.name}' as discovered: {e.Message}");
            }

            int stored = 0, overflowed = 0, skipped = 0;
            for (int i = 0; i < amount; i++)
            {
                Item item = new Item(props);
                if (SpawnToFreeStorage(community, item))
                {
                    stored++;
                }
                else if (AddIgnoringCapacity(community, item, props))
                {
                    overflowed++;
                }
                else if (ForceIntoAnyStorage(community, item, props))
                {
                    overflowed++;
                }
                else
                {
                    skipped = amount - i;
                    break; // the town has no storage at all
                }
            }

            Log.LogInfo($"Item menu: gave {stored + overflowed} x '{props.name}': {stored} placed in free " +
                        $"storage, {overflowed} forced past capacity, {skipped} skipped (no accepting storage).");

            if (skipped > 0)
            {
                DumpStorageDiagnostics(community, props);
            }

            return stored + overflowed;
        }

        /// <summary>
        /// Last resort, so a grant never silently drops an item type: put the item straight into a storage
        /// sub-inventory, ignoring both the storage's item filter and its capacity.
        /// </summary>
        private static bool ForceIntoAnyStorage(Community community, Item item, ItemProperties props)
        {
            SubInventoryType[] order =
            {
                (props.Tags & Item.Tags.Liquid) != 0 ? SubInventoryType.Liquid : SubInventoryType.Storage,
                SubInventoryType.Resources,
                SubInventoryType.Modules,
            };

            for (int i = 0; i < community.Storages.Count; i++)
            {
                Storage storage = community.Storages[i];
                if (storage == null || storage.Buildable == null || storage.Buildable.Inventory == null)
                {
                    continue;
                }

                Inventory inventory = storage.Buildable.Inventory;
                for (int t = 0; t < order.Length; t++)
                {
                    try
                    {
                        SubInventory sub = inventory.HasSubInventory(order[t])
                            ? inventory.ReturnInventory(order[t])
                            : inventory.GetOrAddSubInventory(order[t]);
                        if (sub == null)
                        {
                            continue;
                        }

                        item.SetInventory(inventory, order[t]);
                        if (sub.AddItem(item, true))
                        {
                            inventory.OnInventoryUpdated();
                            Log.LogInfo($"  forced '{props.name}' into '{storage.Buildable.name}' {order[t]}");
                            return true;
                        }
                    }
                    catch (Exception e)
                    {
                        Log.LogWarning($"  could not force '{props.name}' into '{storage.Buildable.name}': {e.Message}");
                    }
                }
            }

            return false;
        }

        /// <summary>
        /// Makes one storage's item filter accept an item the game never offered it: the item is added to
        /// the shared accepted set and the filter's tag mask is widened with the item's own tag (the only
        /// piece without a public setter, hence reflection).
        /// </summary>
        private static void AllowItemInFilter(Storage storage, ItemProperties props)
        {
            ItemFilter filter = storage.Filter;
            if (filter == null)
            {
                return;
            }

            if ((filter.AcceptedTags & props.Tags) != props.Tags)
            {
                SetProperty(filter, "AcceptedTags", filter.AcceptedTags | props.Tags);
            }
            if (filter.AllItems != null)
            {
                filter.AllItems.Add(props);
            }
            if (filter.AcceptedItems != null)
            {
                filter.AcceptedItems.Add(props);
            }
            filter.OnUpdated.Invoke();
        }

        private void DumpStorageDiagnostics(Community community, ItemProperties props)
        {
            Log.LogWarning($"  item tags = {props.Tags} (Seed bit: {(props.Tags & Item.Tags.Seed) != 0}, " +
                           $"ExcludeFromItemFilter: {props.ExcludeFromItemFilter}), " +
                           $"registered as found: {community.FoundItems != null && community.FoundItems.Contains(props)}");

            int shown = 0;
            for (int i = 0; i < community.Storages.Count && shown < 6; i++)
            {
                Storage storage = community.Storages[i];
                if (storage == null || storage.Buildable == null || storage.Buildable.Inventory == null)
                {
                    continue;
                }
                Item probe = new Item(props);
                Log.LogWarning($"  storage[{i}] '{storage.Buildable.name}' phase={storage.Buildable.BuildPhase} " +
                               $"filterMask={storage.Filter.AcceptedTags} acceptsTags={storage.AcceptsTags(props.Tags)} " +
                               $"inAcceptedList={(storage.Filter.AcceptedItems != null && storage.Filter.AcceptedItems.Contains(props))} " +
                               $"acceptsItem={storage.AcceptsItem(props)} fitsItem={storage.FitsItem(probe)}");
                shown++;
            }
        }

        /// <summary>Normal path: the game itself decides the storage slot and checks capacity.</summary>
        private static bool SpawnToFreeStorage(Community community, Item item)
        {
            List<Storage> storages = community.ReturnAvailableStorages(item);
            if (storages == null || storages.Count == 0)
            {
                return false;
            }
            Storage storage = storages[0];
            if (storage == null || storage.Buildable == null || storage.Buildable.Inventory == null)
            {
                return false;
            }
            GameManager.ResourceManager.SpawnItemToInventory(storage.Buildable.Inventory, item);
            return true;
        }

        /// <summary>
        /// Fallback when every accepting storage is full: add straight into the sub-inventory with
        /// ignoreCapacity, which is the same call the game uses for its own export/overflow handling.
        /// </summary>
        private static bool AddIgnoringCapacity(Community community, Item item, ItemProperties props)
        {
            SubInventoryType type = (props.Tags & Item.Tags.Liquid) != 0
                ? SubInventoryType.Liquid
                : SubInventoryType.Storage;

            Storage target = null;
            for (int i = 0; i < community.Storages.Count; i++)
            {
                Storage candidate = community.Storages[i];
                if (candidate == null || candidate.Buildable == null || candidate.Buildable.Inventory == null)
                {
                    continue;
                }
                if (candidate.AcceptsItem(props))
                {
                    target = candidate;
                    break;
                }
            }
            if (target == null)
            {
                return false;
            }

            Inventory inventory = target.Buildable.Inventory;
            SubInventory sub = inventory.HasSubInventory(type)
                ? inventory.ReturnInventory(type)
                : inventory.GetOrAddSubInventory(type);
            if (sub == null)
            {
                return false;
            }

            item.SetInventory(inventory, type);
            if (!sub.AddItem(item, true))
            {
                return false;
            }
            inventory.OnInventoryUpdated();
            return true;
        }

        // ---------------------------------------------------------------- max build size (F2)

        private void ApplyMaxBuildSize()
        {
            Community community = Community.PlayerCommunity;
            if (community == null)
            {
                _status = "Load a save first.";
                Log.LogWarning("Max build size: no game is loaded yet - load a save first.");
                return;
            }

            MaxBuildActive = true;
            int capacity = _maxBuildCapacity.Value;
            int engines = SetEngineCapacity(capacity);
            Log.LogInfo($"Max build size: build limit set to {capacity:N0} on {engines} engine(s). " +
                        $"Town weight {Engine.TownWeight:F0}. Buildings can now be placed at any weight. " +
                        $"Press {_maxBuildKey.Value} again to re-apply.");
            _status = $"Max build size on: town build limit {capacity:N0}.";
        }

        private static int SetEngineCapacity(int capacity)
        {
            int count = 0;
            Engine[] engines = UnityEngine.Object.FindObjectsByType<Engine>(FindObjectsSortMode.None);
            for (int i = 0; i < engines.Length; i++)
            {
                Engine engine = engines[i];
                if (engine == null)
                {
                    continue;
                }
                if (SetPrivateField(engine, "_tugCapacity", (float)capacity))
                {
                    count++;
                }
            }
            return count;
        }

        /// <summary>Keeps the build limit maxed if another save is loaded or a new engine appears.</summary>
        private void KeepBuildCapacityMaxed()
        {
            if (Community.PlayerCommunity == null)
            {
                return;
            }
            int capacity = _maxBuildCapacity.Value;
            Engine[] engines = UnityEngine.Object.FindObjectsByType<Engine>(FindObjectsSortMode.None);
            int changed = 0;
            for (int i = 0; i < engines.Length; i++)
            {
                Engine engine = engines[i];
                if (engine == null)
                {
                    continue;
                }
                object current = GetPrivateField(engine, "_tugCapacity");
                if (current is float value && Mathf.Approximately(value, (float)capacity))
                {
                    continue;
                }
                if (SetPrivateField(engine, "_tugCapacity", (float)capacity))
                {
                    changed++;
                }
            }
            if (changed > 0)
            {
                Log.LogInfo($"Max build size: re-applied {capacity:N0} to {changed} engine(s).");
            }
        }

        // ---------------------------------------------------------------- finish research (F3)

        private void FinishAllResearch()
        {
            Community community = Community.PlayerCommunity;
            if (community == null)
            {
                _status = "Load a save first.";
                Log.LogWarning("Finish research: no game is loaded yet - load a save first.");
                return;
            }

            try
            {
                FinishCurrentResearch(community);
            }
            catch (Exception e)
            {
                Log.LogWarning("Could not finish the current research: " + e);
            }

            try
            {
                UnlockAllResearch(community);
                _status = "Research finished: tech tree fully unlocked.";
            }
            catch (Exception e)
            {
                _status = "Research failed: " + e.Message;
                Log.LogWarning("Could not unlock the tech tree: " + e);
            }
        }

        /// <summary>
        /// Instantly completes whatever research is currently in progress: tops the point pool up one
        /// point at a time and lets the game's own CommunityResearch.ResearchPoint() spend it, which
        /// calls FinishResearch(), unlocks the node and fires the research-finished notification.
        /// </summary>
        private void FinishCurrentResearch(Community community)
        {
            CommunityResearch research = community.Research;
            if (research == null)
            {
                Log.LogWarning("This community has no research component.");
                return;
            }
            if (research.CurrentResearch == null)
            {
                Log.LogInfo("No research is in progress - unlocking the whole tech tree.");
                return;
            }

            string name = research.CurrentResearch.Name;
            int spent = 0;
            for (int guard = 0; guard < 100000 && research.CurrentResearch != null; guard++)
            {
                research.AddResearchPoints(1);
                spent++;
                if (research.ResearchPoint())
                {
                    break;
                }
            }

            Log.LogInfo($"Finished research '{name}' instantly ({spent} point(s) spent). " +
                        $"Still researching: {research.IsResearching()}.");
        }

        /// <summary>
        /// Walks the game's tech tree and unlocks every node whose unlockables aren't unlocked yet.
        /// Buildable unlockables are also registered in the community's researched set, exactly like
        /// CommunityResearch.UnlockBuildable does when a research finishes normally.
        /// </summary>
        private void UnlockAllResearch(Community community)
        {
            GameSettings settings = GameManager.Settings;
            TechTree tree = settings != null ? settings.TechTree : null;
            if (tree == null || tree.Nodes == null)
            {
                Log.LogWarning("Tech tree is not available yet - try again once the game is running.");
                return;
            }

            int nodes = 0, buildables = 0, alreadyUnlocked = 0;

            for (int i = 0; i < tree.Nodes.Count; i++)
            {
                TechTreeNode node = tree.Nodes[i];
                if (node == null)
                {
                    continue;
                }

                if (!node.IsUnlocked())
                {
                    node.Unlock();
                    nodes++;
                }
                else
                {
                    alreadyUnlocked++;
                }

                IReadOnlyList<ResearchUnlockable> unlockables = node.Unlockables;
                if (unlockables == null || community.Research == null)
                {
                    continue;
                }

                for (int u = 0; u < unlockables.Count; u++)
                {
                    if (unlockables[u] is BuildableProperties buildable)
                    {
                        community.Research.UnlockBuildable(buildable);
                        buildables++;
                    }
                }
            }

            Log.LogInfo($"Research: unlocked {nodes} tech node(s), {buildables} buildable(s) registered; " +
                        $"{alreadyUnlocked} node(s) were already unlocked. Fully unlocked: {tree.IsFullyUnlocked()}.");
        }

        // ---------------------------------------------------------------- perfect health and happiness (F4)

        private void TogglePerfectHealthAndHappiness()
        {
            Community community = Community.PlayerCommunity;
            if (community == null)
            {
                _status = "Load a save first.";
                Log.LogWarning("Perfect health and happiness: no game is loaded yet - load a save first.");
                return;
            }

            PerfectActive = !PerfectActive;
            if (PerfectActive)
            {
                _perfectNextApply = Time.unscaledTime + 0.5f;
                _perfectAgents = MakePerfect(community);
                _status = $"Perfect health and happiness ON ({_perfectAgents} drifter(s)).";
                Log.LogInfo($"Perfect health and happiness ON: restored {_perfectAgents} drifter(s), " +
                            $"morale locked at maximum. Press {_perfectKey.Value} again to turn it off.");
            }
            else
            {
                _status = "Perfect health and happiness OFF.";
                Log.LogInfo("Perfect health and happiness OFF: morale and vitals are back to normal game rules.");
            }
        }

        private int MakePerfect(Community community)
        {
            int count = 0;
            if (community == null || community.Agents == null)
            {
                return 0;
            }

            for (int i = 0; i < community.Agents.Count; i++)
            {
                Agent agent = community.Agents[i];
                if (agent == null || !agent.IsAlive)
                {
                    continue;
                }

                try
                {
                    Vitals vitals = agent.Vitals;
                    if (vitals != null)
                    {
                        Pollution pollution = vitals.Pollution;
                        if (pollution != null && pollution.CurrentDisease != null)
                        {
                            pollution.CurrentDisease.FinishDisease(agent);
                            Log.LogInfo($"  {agent.Name}: cured '{pollution.CurrentDisease.Name}'.");
                        }

                        // The game's own "restore drifter" path: hunger and thirst back to 0, pollution to 0.
                        vitals.ResetAllVitals();
                        if (pollution != null)
                        {
                            pollution.Set(0f);
                        }
                    }

                    ForceMaxMorale(agent.Morale);
                    count++;
                }
                catch (Exception e)
                {
                    Log.LogWarning($"Could not make {(agent != null ? agent.Name : "a drifter")} perfect: {e.Message}");
                }
            }
            return count;
        }

        /// <summary>Every half second while F4 is on: restore vitals, cure diseases, lock morale at max.</summary>
        private void KeepPerfect()
        {
            Community community = Community.PlayerCommunity;
            if (community == null)
            {
                return;
            }
            _perfectAgents = MakePerfect(community);
        }

        private static void ForceMaxMorale(Morale morale)
        {
            if (morale == null || morale.Properties == null)
            {
                return;
            }

            try
            {
                int max = morale.Properties.MoraleRange.Maximum;

                PropertyInfo mood = typeof(Morale).GetProperty("CurrentMood", BindingFlags.Instance | BindingFlags.Public);
                PropertyInfo current = typeof(Morale).GetProperty("CurrentMorale", BindingFlags.Instance | BindingFlags.Public);
                PropertyInfo currentFloat = typeof(Morale).GetProperty("CurrentMoraleFloat", BindingFlags.Instance | BindingFlags.Public);

                if (mood != null && mood.CanWrite)
                {
                    mood.SetValue(morale, max, null);
                }
                if (currentFloat != null && currentFloat.CanWrite)
                {
                    currentFloat.SetValue(morale, (float)max, null);
                }
                if (current != null && current.CanWrite)
                {
                    current.SetValue(morale, max, null);
                }

                MethodInfo updateCategory = typeof(Morale).GetMethod("UpdateCategory", BindingFlags.Instance | BindingFlags.NonPublic);
                if (updateCategory != null)
                {
                    updateCategory.Invoke(morale, null);
                }

                if (morale.UpdatedEvent != null)
                {
                    morale.UpdatedEvent.Invoke();
                }
                GameEventDispatcher.Dispatch(GameEventType.AgentMoraleUpdate);
            }
            catch (Exception e)
            {
                Log.LogWarning("Could not raise a drifter's morale: " + e.Message);
            }
        }

        // ---------------------------------------------------------------- reflection helpers

        private static void SetProperty(object target, string name, object value)
        {
            PropertyInfo property = target.GetType().GetProperty(
                name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            MethodInfo setter = property != null ? property.GetSetMethod(true) : null;
            if (setter == null)
            {
                throw new MissingMethodException($"{target.GetType().Name} has no settable '{name}'");
            }
            setter.Invoke(target, new[] { value });
        }

        private static bool SetPrivateField(object target, string name, object value)
        {
            FieldInfo field = target.GetType().GetField(
                name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (field == null)
            {
                return false;
            }
            field.SetValue(target, value);
            return true;
        }

        private static object GetPrivateField(object target, string name)
        {
            FieldInfo field = target.GetType().GetField(
                name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            return field != null ? field.GetValue(target) : null;
        }
    }

    /// <summary>
    /// While F2 (max build size) is active, Engine.CanTug always answers yes, so a building can be
    /// placed at any town weight. Movement energy cost still uses the real weight.
    /// </summary>
    [HarmonyPatch(typeof(Engine), "CanTug")]
    internal static class AlwaysCanTugPatch
    {
        [HarmonyPostfix]
        private static void Postfix(ref bool __result)
        {
            if (FlotsamModMenuPlugin.MaxBuildActive)
            {
                __result = true;
            }
        }
    }

    /// <summary>
    /// While F4 (perfect health and happiness) is active, every drifter's mood score is raised to the
    /// top of the morale range, so the game's own Morale.Update drives morale and its category to max.
    /// </summary>
    [HarmonyPatch(typeof(Morale), "ReturnMoodScore")]
    internal static class PerfectMoralePatch
    {
        [HarmonyPostfix]
        private static void Postfix(Morale __instance, ref int __result)
        {
            if (!FlotsamModMenuPlugin.PerfectActive || __instance == null || __instance.Properties == null)
            {
                return;
            }
            int max = __instance.Properties.MoraleRange.Maximum;
            if (__result < max)
            {
                __result = max;
            }
        }
    }
}
