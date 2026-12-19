using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace FlotsamAllResources
{
    /// <summary>
    /// Press a hotkey in game to:
    ///   1. raise every town storage to the configured capacity (default 40000),
    ///   2. unlock every node of the tech tree (all research),
    ///   3. put a stack of every item in the game into that storage, and
    ///   4. level every drifter to max level with every attribute maxed.
    /// Everything goes through the game's own classes (Community / Storage / Inventory / SubInventory /
    /// TechTree / DrifterAttributes), so storage filters, resource totals, the item UI, the research
    /// panel and the drifter UI all stay consistent.
    /// </summary>
    [BepInPlugin(PluginGuid, PluginName, PluginVersion)]
    public class AllResourcesPlugin : BaseUnityPlugin
    {
        public const string PluginGuid = "wyld.flotsam.allresources";
        public const string PluginName = "Flotsam All Resources + Crew Levels";
        public const string PluginVersion = "1.8.0";

        private ConfigEntry<KeyboardShortcut> _grantKey;
        private ConfigEntry<KeyboardShortcut> _finishKey;
        private ConfigEntry<KeyboardShortcut> _extraItemKey;
        private ConfigEntry<string> _extraItemName;
        private ConfigEntry<int> _extraItemAmount;
        private ConfigEntry<int> _amount;
        private ConfigEntry<bool> _includeQuestItems;
        private ConfigEntry<bool> _grantResources;
        private ConfigEntry<bool> _levelUpCrew;
        private ConfigEntry<bool> _expandStorage;
        private ConfigEntry<bool> _expandOnLoad;
        private ConfigEntry<int> _storageCapacity;

        // Save-load storage fix: which community was already expanded, and how long to keep
        // re-applying the capacity while the save finishes spawning.
        private Community _expandedFor;
        private int _expandUntilFrame;
        private ConfigEntry<bool> _unlockResearch;
        private ConfigEntry<bool> _verbose;

        private ConfigEntry<bool> _unlockWeightCap;
        private ConfigEntry<bool> _spreadCrewOnLoad;
        private Harmony _harmony;

        // Crew spread: the save only stores each drifter's spot, and the game spawns them all on
        // one node when the town is not built yet, so they end up standing on each other. After a
        // save has loaded, give every drifter its own spot again.
        private Community _spreadCommunity;
        private int _spreadAtFrame = -1;
        private bool _spreadDone;

        private static ManualLogSource Log;

        private void Awake()
        {
            Log = Logger;

            _grantKey = Config.Bind(
                "Hotkeys", "GrantAll", new KeyboardShortcut(KeyCode.F7),
                "Raises storage, unlocks research, gives every resource and levels up every drifter. " +
                "Only works while a game is loaded.");

            _finishKey = Config.Bind(
                "Hotkeys", "FinishResearch", new KeyboardShortcut(KeyCode.F8),
                "Instantly finish the research that is currently in progress (spends the missing points).");

            // Ctrl is held so this can't collide with one of the game's own single-key shortcuts
            // (Flotsam binds an Input_Quicksave action and plenty of plain letters/F-keys).
            _extraItemKey = Config.Bind(
                "Hotkeys", "GrantExtraItem", new KeyboardShortcut(KeyCode.F9, KeyCode.LeftControl),
                "Give ExtraItem.Amount of ExtraItem.Name (default: 100 Pine Tree Seeds).");

            _extraItemName = Config.Bind(
                "ExtraItem", "Name", "Pine Tree Seeds",
                "Exact name of the item to give on the extra-item hotkey (e.g. 'Pine Tree Seeds', 'Wood').");

            _extraItemAmount = Config.Bind(
                "ExtraItem", "Amount", 100,
                new ConfigDescription(
                    "How many of ExtraItem.Name to give per key press (default 100).",
                    new AcceptableValueRange<int>(1, 9999)));

            _expandStorage = Config.Bind(
                "Storage", "ExpandStorage", true,
                "Raise every town storage to StorageCapacity on the hotkey.");

            _expandOnLoad = Config.Bind(
                "Storage", "ExpandOnLoad", true,
                "Raise every town storage to StorageCapacity as soon as a save finishes loading, " +
                "without giving items or touching anything else.");

            _storageCapacity = Config.Bind(
                "Storage", "StorageCapacity", 40000,
                new ConfigDescription(
                    "Capacity each storage building gets on the hotkey.",
                    new AcceptableValueRange<int>(1, 1000000)));

            _unlockResearch = Config.Bind(
                "Research", "UnlockAllResearch", true,
                "Unlock every tech tree node (all research) on the hotkey.");

            _grantResources = Config.Bind(
                "General", "GrantResources", true,
                "Add every item type to storage on the hotkey.");

            _levelUpCrew = Config.Bind(
                "General", "LevelUpCrew", true,
                "Max out the level and every attribute of every drifter on the hotkey.");

            _amount = Config.Bind(
                "General", "Amount", 100,
                new ConfigDescription(
                    "How many of each item type to add per key press (default 100).",
                    new AcceptableValueRange<int>(1, 999)));

            _includeQuestItems = Config.Bind(
                "General", "IncludeQuestItems", false,
                "Also grant quest items. Leave this off: quest items drive story progress and can break quests.");

            _verbose = Config.Bind(
                "General", "LogEveryItem", false,
                "Log each granted item type to the BepInEx console (very chatty).");

            _unlockWeightCap = Config.Bind(
                "Build", "UnlockWeightCap", true,
                "Let you place buildings even when the town weight is over its tug capacity, so the " +
                "town can keep growing. Restart the game after you change this.");

            _spreadCrewOnLoad = Config.Bind(
                "Crew", "SpreadOnLoad", true,
                "After a save loads, move each drifter to its own building spot so the crew does not " +
                "stand on top of each other.");

            if (_unlockWeightCap.Value)
            {
                ApplyWeightCapPatch();
            }

            Log.LogInfo($"{PluginName} {PluginVersion} loaded - {_grantKey.Value} = all resources, " +
                        $"{_finishKey.Value} = finish research, {_extraItemKey.Value} = " +
                        $"{_extraItemAmount.Value} x {_extraItemName.Value}.");
        }

        /// <summary>
        /// Flotsam refuses to place a building when its weight does not fit in the free tug capacity
        /// (PlaceableProperties.ReturnCanBePlaced asks Engine.CanTug). Turning that answer into
        /// "always yes" removes the weight cap on town size. Weight still counts for movement cost.
        /// </summary>
        private void ApplyWeightCapPatch()
        {
            try
            {
                _harmony = new Harmony(PluginGuid);
                _harmony.PatchAll(typeof(WeightCapPatch));

                MethodInfo target = AccessTools.Method(typeof(Engine), "CanTug");
                int prefixes = target == null
                    ? -1
                    : (Harmony.GetPatchInfo(target)?.Prefixes.Count ?? 0);
                Log.LogInfo(prefixes > 0
                    ? "Weight cap unlocked: buildings can be placed at any town weight."
                    : "Weight cap patch did not attach - Engine.CanTug was not found.");
            }
            catch (Exception e)
            {
                Log.LogWarning("Could not unlock the weight cap: " + e);
            }
        }

        private void Update()
        {
            if (_grantKey.Value.IsDown())
            {
                Apply();
            }
            if (_finishKey.Value.IsDown())
            {
                FinishResearchNow();
            }
            if (_extraItemKey.Value.IsDown())
            {
                GrantExtraItemNow();
            }
            ExpandStorageOnLoad();
            SpreadCrewOnLoad();
        }

        // ---------------------------------------------------------------- crew spread

        /// <summary>
        /// Waits until the town is back in the scene, then moves every drifter to a different finished
        /// construction. Without this, all drifters attach to the same node (the townheart) while the
        /// save loads and never walk apart again.
        /// </summary>
        private void SpreadCrewOnLoad()
        {
            if (!_spreadCrewOnLoad.Value)
            {
                return;
            }

            Community community = Community.PlayerCommunity;
            if (community == null)
            {
                _spreadCommunity = null;
                _spreadAtFrame = -1;
                _spreadDone = false;
                return;
            }

            if (_spreadDone)
            {
                return;
            }

            if (!ReferenceEquals(community, _spreadCommunity))
            {
                _spreadCommunity = community;
                _spreadAtFrame = -1;
                return;
            }

            if (community.Constructions == null || community.Constructions.Count == 0 ||
                community.Agents == null || community.Agents.Count == 0)
            {
                return;
            }

            if (_spreadAtFrame < 0)
            {
                _spreadAtFrame = Time.frameCount + 180;   // ~3 seconds after the town appears
                return;
            }
            if (Time.frameCount < _spreadAtFrame)
            {
                return;
            }

            _spreadDone = true;
            int moved = SpreadCrew(community);
            Log.LogInfo($"Crew spread: gave {moved} drifter(s) their own spot so they do not stand on each other.");
        }

        private int SpreadCrew(Community community)
        {
            List<Construction> spots = new List<Construction>();
            for (int i = 0; i < community.Constructions.Count; i++)
            {
                Construction c = community.Constructions[i];
                if (c == null || c.Buildable == null || c.Target == null)
                {
                    continue;
                }
                if (c.Buildable.BuildPhase == BuildPhase.Finished)
                {
                    spots.Add(c);
                }
            }
            if (spots.Count == 0)
            {
                return 0;
            }

            List<Agent> agents = community.Agents;
            int moved = 0;
            for (int i = 0; i < agents.Count; i++)
            {
                Agent agent = agents[i];
                if (agent == null || agent.IsCaptain)
                {
                    continue;
                }

                try
                {
                    Navigator navigator = agent.ReturnNavigator();
                    if (navigator == null || navigator.Terrain != Navigator.TerrainType.Construction)
                    {
                        continue;   // on a boat, on a landmark, or in the water: leave it alone
                    }

                    Construction spot = spots[(i * spots.Count) / Math.Max(1, agents.Count)];
                    navigator.StopIdling();
                    if (navigator.AttachToTarget(spot.Target, true))
                    {
                        moved++;
                    }
                }
                catch (Exception e)
                {
                    Log.LogWarning($"Could not move {(agent != null ? agent.Name : "a drifter")} to its own spot: {e.Message}");
                }
            }
            return moved;
        }

        /// <summary>
        /// A save can hold far more items than the storage buildings allow, because the game writes
        /// Capacity once when a building is placed. Keep re-applying the configured capacity for a
        /// short while after a save appears, so the storage bar shows the real numbers (and new
        /// items can still be stored) without needing a key press.
        /// </summary>
        private void ExpandStorageOnLoad()
        {
            if (!_expandOnLoad.Value || !_expandStorage.Value)
            {
                return;
            }

            Community community = Community.PlayerCommunity;
            if (community == null)
            {
                _expandedFor = null;
                return;
            }

            if (!ReferenceEquals(community, _expandedFor))
            {
                // New save (or first frame after loading): retry for ~10 seconds, in case the
                // game sets the capacities after the community shows up.
                _expandedFor = community;
                _expandUntilFrame = Time.frameCount + 600;
            }
            else if (Time.frameCount > _expandUntilFrame)
            {
                return;
            }

            if (Time.frameCount % 30 != 0)
            {
                return;
            }

            ExpandStorage(community);
        }

        private void GrantExtraItemNow()
        {
            Community community = Community.PlayerCommunity;
            if (community == null)
            {
                Log.LogWarning("No game is loaded yet - load a save first.");
                return;
            }

            GameSettings settings = GameManager.Settings;
            ItemSettings itemSettings = settings != null ? settings.ItemSettings : null;
            if (itemSettings == null || itemSettings.ItemProperties == null)
            {
                Log.LogWarning("Item settings are not available yet - try again once the game is running.");
                return;
            }

            string wanted = (_extraItemName.Value ?? string.Empty).Trim();
            ItemProperties props = FindItem(itemSettings.ItemProperties, wanted);
            if (props == null)
            {
                Log.LogWarning($"No item named '{wanted}' exists in this game build - check ExtraItem.Name.");
                return;
            }

            // Seed-tagged items are in no storage filter at all in vanilla Flotsam (the Townheart mask is
            // Resource|Food|...|Liquid with no Seed bit), so a seed can never be stored by the game itself.
            // Whitelist it on every storage filter first, otherwise every spawn attempt is refused.
            for (int i = 0; i < community.Storages.Count; i++)
            {
                Storage storage = community.Storages[i];
                if (storage != null)
                {
                    AllowItemInFilter(storage, props);
                }
            }

            int amount = _extraItemAmount.Value;
            int stored = 0, overflowed = 0, skipped = 0;

            // Storage item filters only accept items the community has already "found", and a seed that
            // was never picked up in the world isn't in any filter yet. AddFoundItem is the game's own
            // discovery path: it registers the item with every storage filter and unlocks the decoration
            // the item pays for (Pine Tree Seeds -> the pine tree decoration).
            try
            {
                community.AddFoundItem(props);
            }
            catch (Exception e)
            {
                Log.LogWarning($"Could not register '{props.name}' as discovered: {e.Message}");
            }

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

            string chosen = string.Equals(props.name, wanted, StringComparison.Ordinal) ? "" : $" (matched '{props.name}')";
            Log.LogInfo($"Gave {stored + overflowed} x '{wanted}'{chosen}: {stored} placed in free storage, " +
                        $"{overflowed} forced past capacity, {skipped} skipped (no accepting storage).");

            if (skipped > 0)
            {
                DumpStorageDiagnostics(community, props);
            }
        }

        /// <summary>
        /// Last resort, so a grant never silently drops an item type: put the item straight into a storage
        /// sub-inventory, ignoring both the storage's item filter and its capacity. Seed-tagged items have
        /// no filter anywhere in vanilla Flotsam, so without this they are refused by every normal path.
        /// Tries the natural sub-inventory first (Storage, or Liquid for liquids), then Resources/Modules.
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
        /// the shared accepted set and the filter's tag mask is widened with the item's own tag, which is
        /// what AcceptsItem/AcceptsTags test (the only piece without a public setter, hence reflection).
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

        /// <summary>Temporary diagnostic: why does no storage take this item?</summary>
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

        /// <summary>
        /// Exact name match first; if that misses, a single case-insensitive "contains" match is used so a
        /// slightly different label in the config still lands on the right item.
        /// </summary>
        private static ItemProperties FindItem(ItemProperties[] all, string wanted)
        {
            ItemProperties partial = null;
            int partialCount = 0;

            for (int p = 0; p < all.Length; p++)
            {
                ItemProperties props = all[p];
                if (props == null || props.name == null)
                {
                    continue;
                }
                if (string.Equals(props.name, wanted, StringComparison.Ordinal))
                {
                    return props;
                }
                if (wanted.Length > 0 && props.name.IndexOf(wanted, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    partial = props;
                    partialCount++;
                }
            }

            return partialCount == 1 ? partial : null;
        }

        private void FinishResearchNow()
        {
            Community community = Community.PlayerCommunity;
            if (community == null)
            {
                Log.LogWarning("No game is loaded yet - load a save first.");
                return;
            }
            FinishCurrentResearch(community);
        }

        // ---------------------------------------------------------------- extra item

        private void Apply()
        {
            Community community = Community.PlayerCommunity;
            if (community == null)
            {
                Log.LogWarning("No game is loaded yet - load a save first.");
                return;
            }

            if (_expandStorage.Value)
            {
                ExpandStorage(community);
            }
            if (_unlockResearch.Value)
            {
                UnlockAllResearch(community);
            }
            if (_grantResources.Value)
            {
                GrantAllResources(community);
            }
            if (_levelUpCrew.Value)
            {
                LevelUpCrew(community);
            }
        }

        // ---------------------------------------------------------------- storage capacity

        /// <summary>
        /// Storage capacities are set once when a building is created and the setters are private,
        /// so they are written through reflection. AvailableCapacity/HasCapacity are the fields the
        /// game actually tests when deciding whether an item fits, so all three are kept consistent.
        /// </summary>
        private int ExpandStorage(Community community)
        {
            int target = _storageCapacity.Value;
            SubInventoryType[] types =
            {
                SubInventoryType.Storage,
                SubInventoryType.Liquid,
                SubInventoryType.Resources,
                SubInventoryType.Import,
                SubInventoryType.Export,
            };

            int buildings = 0, subInventories = 0;

            for (int i = 0; i < community.Storages.Count; i++)
            {
                Storage storage = community.Storages[i];
                if (storage == null || storage.Buildable == null || storage.Buildable.Inventory == null)
                {
                    continue;
                }

                Inventory inventory = storage.Buildable.Inventory;
                inventory.StorageCapacity = target;
                inventory.LiquidCapacity = target;

                bool touched = false;
                for (int t = 0; t < types.Length; t++)
                {
                    if (!inventory.HasSubInventory(types[t]))
                    {
                        continue;
                    }
                    SubInventory sub = inventory.ReturnInventory(types[t]);
                    if (sub == null)
                    {
                        continue;
                    }
                    SetCapacity(sub, target);
                    subInventories++;
                    touched = true;
                }

                if (touched)
                {
                    inventory.OnInventoryUpdated();
                    buildings++;
                }
            }

            Log.LogInfo($"Storage capacity set to {target} on {buildings} storage building(s) " +
                        $"({subInventories} sub-inventories).");
            return buildings;
        }

        private static void SetCapacity(SubInventory sub, int capacity)
        {
            SetProperty(sub, "Capacity", capacity);
            SetProperty(sub, "AvailableCapacity", Math.Max(0, capacity - sub.Count));
            SetProperty(sub, "HasCapacity", sub.Count < capacity);
        }

        private static void SetProperty(object target, string name, object value)
        {
            PropertyInfo property = target.GetType().GetProperty(
                name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            MethodInfo setter = property != null ? property.GetSetMethod(true) : null;
            if (setter == null)
            {
                throw new MissingMethodException($"SubInventory has no settable '{name}'");
            }
            setter.Invoke(target, new[] { value });
        }

        // ---------------------------------------------------------------- research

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

            Log.LogInfo($"Research: unlocked {nodes} tech node(s), {buildables} buildable(s) registered " +
                        $"{alreadyUnlocked} node(s) were already unlocked. Fully unlocked: {tree.IsFullyUnlocked()}.");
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
                Log.LogInfo("No research is in progress - start one in the tech tree first (F7 unlocks the whole tree).");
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

        // ---------------------------------------------------------------- resources

        private void GrantAllResources(Community community)
        {
            GameSettings settings = GameManager.Settings;
            ItemSettings itemSettings = settings != null ? settings.ItemSettings : null;
            if (itemSettings == null || itemSettings.ItemProperties == null)
            {
                Log.LogWarning("Item settings are not available yet - try again once the game is running.");
                return;
            }

            int amount = _amount.Value;
            int stored = 0, overflowed = 0, forced = 0, skipped = 0, types = 0;
            ItemProperties[] all = itemSettings.ItemProperties;

            for (int p = 0; p < all.Length; p++)
            {
                ItemProperties props = all[p];
                if (props == null)
                {
                    continue;
                }
                if (props.name.StartsWith("DEPRECATED", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (props.IsQuestItem && !_includeQuestItems.Value)
                {
                    continue;
                }

                // Seed-tagged items sit outside every storage filter in vanilla, so they would be skipped
                // by the game's own capacity/storage checks. Whitelist this item on every storage first.
                for (int s = 0; s < community.Storages.Count; s++)
                {
                    Storage storage = community.Storages[s];
                    if (storage != null)
                    {
                        AllowItemInFilter(storage, props);
                    }
                }

                types++;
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
                        forced++;
                    }
                    else
                    {
                        skipped++;
                        break; // the town has no storage at all
                    }
                }

                if (_verbose.Value)
                {
                    Log.LogInfo($"  granted {props.name}");
                }
            }

            Log.LogInfo($"Gave {types} item types x{amount}: {stored} placed in free storage, " +
                        $"{overflowed} forced past capacity, {forced} forced past the storage filter, " +
                        $"{skipped} skipped (no storage at all).");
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

        // ---------------------------------------------------------------- crew levels

        private void LevelUpCrew(Community community)
        {
            if (community.Agents == null || community.Agents.Count == 0)
            {
                Log.LogWarning("No drifters in the player community - nothing to level up.");
                return;
            }

            DrifterAttributes.AttributeType[] attributeTypes = DrifterAttributes.ReturnAttributeTypes();
            int drifters = 0, skipped = 0;

            for (int i = 0; i < community.Agents.Count; i++)
            {
                Agent agent = community.Agents[i];
                if (agent == null)
                {
                    continue;
                }

                DrifterAttributes attributes = agent.Attributes;
                if (attributes == null)
                {
                    skipped++;
                    continue;
                }

                try
                {
                    // One AddLevel call for the whole jump: the game fires its level-up events once
                    // instead of once per level, and the research points land in the town total.
                    int missingLevels = attributes.MaximumDrifterLevel - attributes.Level;
                    if (missingLevels > 0)
                    {
                        attributes.AddLevel(missingLevels, true, true, false);
                    }

                    // Then max every skill. SetExpertise is what the game's own dev tools use.
                    int maxExpertise = attributes.MaximumAttributeLevel;
                    for (int t = 0; t < attributeTypes.Length; t++)
                    {
                        if (attributeTypes[t] != DrifterAttributes.AttributeType.None)
                        {
                            attributes.SetExpertise(attributeTypes[t], maxExpertise);
                        }
                    }

                    attributes.AttributesUpdatedEvent.Invoke();
                    attributes.AvailableSpendingPointsUpdatedEvent.Invoke();

                    drifters++;
                    Log.LogInfo($"  {agent.Name}: level {attributes.Level}, all attributes {maxExpertise}");
                }
                catch (Exception e)
                {
                    skipped++;
                    Log.LogWarning($"Could not level {(agent != null ? agent.Name : "a drifter")}: {e.Message}");
                }
            }

            Log.LogInfo($"Leveled {drifters} drifter(s) to max; {skipped} skipped.");
        }
    }

    /// <summary>
    /// Removes the weight cap on town size. The game asks Engine.CanTug whether a building fits in
    /// the free tug capacity; this patch always answers yes, so construction stays allowed however
    /// heavy the town gets. Movement energy cost still uses the real weight.
    /// </summary>
    [HarmonyPatch(typeof(Engine), "CanTug")]
    internal static class WeightCapPatch
    {
        [HarmonyPrefix]
        private static bool Prefix(ref bool __result)
        {
            __result = true;
            return false;
        }
    }
}
