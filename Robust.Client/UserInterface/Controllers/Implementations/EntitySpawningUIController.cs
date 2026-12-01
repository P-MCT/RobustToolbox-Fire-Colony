using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Robust.Client.GameObjects;
using Robust.Client.Placement;
using Robust.Client.ResourceManagement;
using Robust.Client.UserInterface.Controls;
using Robust.Client.UserInterface.CustomControls;
using Robust.Shared;
using Robust.Shared.Configuration;
using Robust.Shared.Enums;
using Robust.Shared.Input;
using Robust.Shared.Localization;
using Robust.Shared.IoC;
using Robust.Shared.Prototypes;
using Robust.Shared.Serialization.Manager.Attributes;
using Robust.Shared.Utility;
using static Robust.Client.UserInterface.Controls.BaseButton;
using static Robust.Client.UserInterface.Controls.LineEdit;

namespace Robust.Client.UserInterface.Controllers.Implementations;

public sealed partial class EntitySpawningUIController : UIController
{
    [Dependency] private IConfigurationManager _cfg = default!;
    [Dependency] private IPlacementManager _placement = default!;
    [Dependency] private IPrototypeManager _prototypes = default!;

    private EntitySpawnWindow? _window;
    private readonly List<EntityPrototype> _shownEntities = new();
    private bool _init;

    // CMU14: category / origin filters, favourites, recents, sorting and ID display.
    private const string CategoryAll = "\u0001all";
    private const string CategoryFavourites = "\u0001favourites";
    private const string CategoryRecent = "\u0001recent";
    private const string TaggedPrefix = "\u0001tag:";
    private const int RecentLimit = 30;

    private static readonly string[] KindOrder =
    {
        "items", "clothing", "weapons", "mobs", "structures", "machines", "doors", "walls", "markers", "other",
    };

    private static readonly string[] Origins = { "CMU14", "RMC14", "SS14" };

    private readonly Dictionary<string, string> _kindCache = new();
    private readonly HashSet<string> _favourites = new();
    private readonly List<string> _recent = new();
    private string _category = CategoryAll;
    private string? _origin;
    private bool _showIds;
    private bool _sortById;
    private string? _search;

    public override void Initialize()
    {
        DebugTools.Assert(_init == false);
        _init = true;

        _placement.DirectionChanged += OnDirectionChanged;
        _placement.PlacementChanged += ClearSelection;
    }

    // The indices of the visible prototypes last time UpdateVisiblePrototypes was ran.
    // This is inclusive, so end is the index of the last prototype, not right after it.
    private (int start, int end) _lastEntityIndices;

    private void OnEntityReplaceToggled(ButtonToggledEventArgs args)
    {
        if (_window == null || _window.Disposed)
            return;

        if (args.Pressed)
            _placement.Replacement ^= true;

        args.Button.Pressed = args.Pressed;
    }

    private void OnEntityEraseToggled(ButtonToggledEventArgs args)
    {
        if (_window == null || _window.Disposed)
            return;

        _placement.Clear();
        // Only toggle the eraser back if the button is pressed.
        if (args.Pressed)
            _placement.ToggleEraser();
        // clearing will toggle the erase button off...
        args.Button.Pressed = args.Pressed;
        _window.OverrideMenu.Disabled = args.Pressed;
    }

    public void ToggleWindow()
    {
        EnsureWindow();

        if (_window!.IsOpen)
        {
            _window.Close();
        }
        else
        {
            _window.Open();
            UpdateEntityDirectionLabel();
            _window.SearchBar.GrabKeyboardFocus();
        }
    }

    private void EnsureWindow()
    {
        if (_window is { Disposed: false })
            return;

        _window = UIManager.CreateWindow<EntitySpawnWindow>();
        LayoutContainer.SetAnchorPreset(_window, LayoutContainer.LayoutPreset.CenterLeft);
        _window.OnClose += WindowClosed;
        _window.ReplaceButton.Pressed = _placement.Replacement;
        _window.ReplaceButton.OnToggled += OnEntityReplaceToggled;
        _window.EraseButton.Pressed = _placement.Eraser;
        _window.EraseButton.OnToggled += OnEntityEraseToggled;
        _window.OverrideMenu.OnItemSelected += OnEntityOverrideSelected;
        ApplySavedOverrideMode();
        _window.SearchBar.OnTextChanged += OnEntitySearchChanged;
        _window.ClearButton.OnPressed += OnEntityClearPressed;
        _window.PrototypeScrollContainer.OnScrolled += UpdateVisiblePrototypes;
        _window.OnResized += UpdateVisiblePrototypes;
        SetupFilters(); // CMU14
        BuildEntityList(_search);
    }

    private void ApplySavedOverrideMode()
    {
        if (_window == null || _window.Disposed)
            return;

        var mode = _cfg.GetCVar(CVars.EntitySpawnOverrideMode);
        if (mode < 0 || mode >= _placement.AllModeNames.Length)
            mode = 0;

        _window.OverrideMenu.SelectId(mode);
    }

    public void CloseWindow()
    {
        if (_window == null || _window.Disposed)
            return;

        _window?.Close();
    }

    private void WindowClosed()
    {
        if (_window == null || _window.Disposed)
            return;

        if (_window.SelectedButton != null)
        {
            _window.SelectedButton.ActualButton.Pressed = false;
            _window.SelectedButton = null;
        }

        _placement.Clear();
    }

    private void ClearSelection(object? sender, EventArgs e)
    {
        if (_window == null || _window.Disposed)
            return;

        if (_window.SelectedButton != null)
        {
            _window.SelectedButton.ActualButton.Pressed = false;
            _window.SelectedButton = null;
        }

        _window.EraseButton.Pressed = false;
        _window.OverrideMenu.Disabled = false;
    }

    private void OnEntityOverrideSelected(OptionButton.ItemSelectedEventArgs args)
    {
        if (_window == null || _window.Disposed)
            return;

        _window.OverrideMenu.SelectId(args.Id);
        _cfg.SetCVar(CVars.EntitySpawnOverrideMode, args.Id);
        _cfg.SaveToFile();

        if (_placement.CurrentMode != null)
        {
            var newObjInfo = new PlacementInformation
            {
                PlacementOption = _placement.AllModeNames[args.Id],
                EntityType = _placement.CurrentPermission!.EntityType,
                Range = 2,
                IsTile = _placement.CurrentPermission.IsTile
            };

            _placement.Clear();
            _placement.BeginPlacing(newObjInfo);
        }
    }

    private void OnEntitySearchChanged(LineEditEventArgs args)
    {
        if (_window == null || _window.Disposed)
            return;

        _placement.Clear();
        _search = args.Text; // CMU14
        BuildEntityList(args.Text);
        _window.ClearButton.Disabled = string.IsNullOrEmpty(args.Text);
    }

    private void OnEntityClearPressed(ButtonEventArgs args)
    {
        if (_window == null || _window.Disposed)
            return;

        _placement.Clear();
        _window.SearchBar.Clear();
        _search = null; // CMU14
        BuildEntityList("");
    }

    private void BuildEntityList(string? searchStr = null)
    {
        if (_window == null || _window.Disposed)
            return;

        _shownEntities.Clear();
        _window.PrototypeList.RemoveAllChildren();
        // Reset last prototype indices so it automatically updates the entire list.
        _lastEntityIndices = (0, -1);
        _window.PrototypeList.RemoveAllChildren();
        _window.SelectedButton = null;
        searchStr = searchStr?.ToLowerInvariant();

        var categoryFilter = _cfg.GetCVar(CVars.EntitiesCategoryFilter);
        _prototypes.TryIndex<EntityCategoryPrototype>(categoryFilter, out var filter);

        foreach (var prototype in _prototypes.EnumeratePrototypes<EntityPrototype>())
        {
            if (prototype.Abstract)
            {
                continue;
            }

            if (prototype.HideSpawnMenu)
            {
                continue;
            }

            if (filter is not null && !prototype.Categories.Contains(filter))
            {
                continue;
            }

            if (searchStr != null && !DoesEntityMatchSearch(prototype, searchStr))
            {
                continue;
            }

            if (!MatchesFilters(prototype)) // CMU14
                continue;

            _shownEntities.Add(prototype);
        }

        if (_category == CategoryRecent)
        {
            // CMU14: most recent first.
            _shownEntities.Sort((a, b) => _recent.IndexOf(a.ID).CompareTo(_recent.IndexOf(b.ID)));
        }
        else if (_sortById)
        {
            _shownEntities.Sort((a, b) => string.Compare(a.ID, b.ID, StringComparison.Ordinal));
        }
        else
        {
            _shownEntities.Sort((a, b) =>
            {
                var namesComparation = string.Compare(a.Name, b.Name, StringComparison.Ordinal);
                if (namesComparation == 0)
                    return string.Compare(a.EditorSuffix, b.EditorSuffix, StringComparison.Ordinal);
                return namesComparation;
            });
        }

        _window.CountLabel.Text = Loc.GetString("entity-spawn-window-count", ("count", _shownEntities.Count));

        _window.PrototypeList.TotalItemCount = _shownEntities.Count;
        _window.PrototypeScrollContainer.SetScrollValue(new Vector2(0, 0));
        UpdateVisiblePrototypes();
    }

    private static bool DoesEntityMatchSearch(EntityPrototype prototype, string searchStr)
    {
        if (string.IsNullOrEmpty(searchStr))
            return true;

        if (prototype.ID.Contains(searchStr, StringComparison.InvariantCultureIgnoreCase))
            return true;

        if (prototype.EditorSuffix != null &&
            prototype.EditorSuffix.Contains(searchStr, StringComparison.InvariantCultureIgnoreCase))
            return true;

        if (string.IsNullOrEmpty(prototype.Name))
            return false;

        if (prototype.Name.Contains(searchStr, StringComparison.InvariantCultureIgnoreCase))
            return true;

        return false;
    }

    private void UpdateEntityDirectionLabel()
    {
        if (_window == null || _window.Disposed)
            return;

        _window.RotationLabel.Text = _placement.Direction.ToString();
    }

    private void OnDirectionChanged(object? sender, EventArgs e)
    {
        UpdateEntityDirectionLabel();
    }

    // Update visible buttons in the prototype list.
    private void UpdateVisiblePrototypes()
    {
        if (_window == null || _window.Disposed)
            return;

        // Calculate index of first prototype to render based on current scroll.
        var height = _window.MeasureButton.DesiredSize.Y + PrototypeListContainer.Separation;
        var offset = Math.Max(-_window.PrototypeList.Position.Y, 0);
        var startIndex = (int)Math.Floor(offset / height);
        _window.PrototypeList.ItemOffset = startIndex;

        var (prevStart, prevEnd) = _lastEntityIndices;

        // Calculate index of final one.
        var endIndex = startIndex - 1;
        var spaceUsed = -height; // -height instead of 0 because else it cuts off the last button.

        while (spaceUsed < _window.PrototypeList.Parent!.Height)
        {
            spaceUsed += height;
            endIndex += 1;
        }

        endIndex = Math.Min(endIndex, _shownEntities.Count - 1);

        if (endIndex == prevEnd && startIndex == prevStart)
        {
            // Nothing changed so bye.
            return;
        }

        _lastEntityIndices = (startIndex, endIndex);

        // Delete buttons at the start of the list that are no longer visible (scrolling down).
        for (var i = prevStart; i < startIndex && i <= prevEnd; i++)
        {
            var control = (EntitySpawnButton)_window.PrototypeList.GetChild(0);
            DebugTools.Assert(control.Index == i);
            _window.PrototypeList.RemoveChild(control);
        }

        // Delete buttons at the end of the list that are no longer visible (scrolling up).
        for (var i = prevEnd; i > endIndex && i >= prevStart; i--)
        {
            var control = (EntitySpawnButton)_window.PrototypeList.GetChild(_window.PrototypeList.ChildCount - 1);
            DebugTools.Assert(control.Index == i);
            _window.PrototypeList.RemoveChild(control);
        }

        // Create buttons at the start of the list that are now visible (scrolling up).
        for (var i = Math.Min(prevStart - 1, endIndex); i >= startIndex; i--)
        {
            InsertEntityButton(_shownEntities[i], true, i);
        }

        // Create buttons at the end of the list that are now visible (scrolling down).
        for (var i = Math.Max(prevEnd + 1, startIndex); i <= endIndex; i++)
        {
            InsertEntityButton(_shownEntities[i], false, i);
        }
    }

    private void InsertEntityButton(EntityPrototype prototype, bool insertFirst, int index)
    {
        if (_window == null || _window.Disposed)
            return;

        var button = _window.InsertEntityButton(prototype, insertFirst, index);

        button.ActualButton.OnToggled += OnEntityButtonToggled;

        // CMU14: favourite star, optional ID, right-click to (un)favourite.
        UpdateButtonLabel(button);
        button.ActualButton.OnKeyBindDown += args =>
        {
            if (args.Function != EngineKeyFunctions.UIRightClick)
                return;

            ToggleFavourite(button.PrototypeID);
            UpdateButtonLabel(button);
            args.Handle();
        };
    }

    private void OnEntityButtonToggled(ButtonToggledEventArgs args)
    {
        if (_window == null || _window.Disposed)
            return;

        var item = (EntitySpawnButton)args.Button.Parent!;
        if (_window.SelectedButton == item)
        {
            _window.SelectedButton = null;
            _window.SelectedPrototype = null;
            _placement.Clear();
            return;
        }

        if (_window.SelectedButton != null)
        {
            _window.SelectedButton.ActualButton.Pressed = false;
        }

        _window.SelectedButton = null;
        _window.SelectedPrototype = null;


        var overrideMode = _placement.AllModeNames[_window.OverrideMenu.SelectedId];
        var newObjInfo = new PlacementInformation
        {
            PlacementOption = overrideMode != IPlacementManager.DefaultModeName ? overrideMode : item.Prototype.PlacementMode,
            EntityType = item.PrototypeID,
            Range = 2,
            IsTile = false
        };

        _placement.BeginPlacing(newObjInfo);
        AddRecent(item.PrototypeID); // CMU14

        _window.SelectedButton = item;
        _window.SelectedPrototype = item.Prototype;
    }

    #region CMU14 filters

    private void SetupFilters()
    {
        if (_window == null || _window.Disposed)
            return;

        _favourites.Clear();
        foreach (var id in _cfg.GetCVar(CVars.EntitySpawnFavourites).Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            _favourites.Add(id);
        }

        var category = _window.CategoryButton;
        category.Clear();
        AddOption(category, Loc.GetString("entity-spawn-window-category-all"), CategoryAll);
        AddOption(category, Loc.GetString("entity-spawn-window-category-favourites"), CategoryFavourites);
        AddOption(category, Loc.GetString("entity-spawn-window-category-recent"), CategoryRecent);
        foreach (var kind in KindOrder)
        {
            AddOption(category, Loc.GetString($"entity-spawn-window-category-{kind}"), kind);
        }

        var tagged = new SortedDictionary<string, string>(StringComparer.CurrentCultureIgnoreCase);
        foreach (var proto in _prototypes.EnumeratePrototypes<EntityCategoryPrototype>())
        {
            if (proto.HideSpawnMenu)
                continue;

            tagged[string.IsNullOrEmpty(proto.Name) ? proto.ID : Loc.GetString(proto.Name)] = proto.ID;
        }

        foreach (var (name, id) in tagged)
        {
            AddOption(category, Loc.GetString("entity-spawn-window-category-tagged", ("category", name)), TaggedPrefix + id);
        }

        SelectOption(category, _category);
        category.OnItemSelected += args =>
        {
            category.SelectId(args.Id);
            _category = category.GetItemMetadata(category.GetIdx(args.Id)) as string ?? CategoryAll;
            _placement.Clear();
            BuildEntityList(_search);
        };

        var origin = _window.OriginButton;
        origin.Clear();
        origin.AddItem(Loc.GetString("entity-spawn-window-origin-all"));
        foreach (var name in Origins)
        {
            AddOption(origin, name, name);
        }

        SelectOption(origin, _origin);
        origin.OnItemSelected += args =>
        {
            origin.SelectId(args.Id);
            _origin = origin.GetItemMetadata(origin.GetIdx(args.Id)) as string;
            _placement.Clear();
            BuildEntityList(_search);
        };

        var sort = _window.SortButton;
        sort.Clear();
        sort.AddItem(Loc.GetString("entity-spawn-window-sort-name"), 0);
        sort.AddItem(Loc.GetString("entity-spawn-window-sort-id"), 1);
        sort.SelectId(_sortById ? 1 : 0);
        sort.OnItemSelected += args =>
        {
            sort.SelectId(args.Id);
            _sortById = args.Id == 1;
            BuildEntityList(_search);
        };

        _window.ShowIdsCheckbox.Pressed = _showIds;
        _window.ShowIdsCheckbox.OnToggled += args =>
        {
            _showIds = args.Pressed;
            BuildEntityList(_search);
        };
    }

    private static void AddOption(OptionButton button, string text, string key)
    {
        button.AddItem(text);
        button.SetItemMetadata(button.ItemCount - 1, key);
    }

    private static void SelectOption(OptionButton button, string? key)
    {
        for (var i = 0; i < button.ItemCount; i++)
        {
            if (button.GetItemMetadata(i) as string == key)
            {
                button.Select(i);
                return;
            }
        }

        button.Select(0);
    }

    private bool MatchesFilters(EntityPrototype prototype)
    {
        if (_origin != null && OriginOf(prototype.ID) != _origin)
            return false;

        switch (_category)
        {
            case CategoryAll:
                return true;
            case CategoryFavourites:
                return _favourites.Contains(prototype.ID);
            case CategoryRecent:
                return _recent.Contains(prototype.ID);
        }

        if (_category.StartsWith(TaggedPrefix, StringComparison.Ordinal))
        {
            var id = _category[TaggedPrefix.Length..];
            foreach (var category in prototype.Categories)
            {
                if (category.ID == id)
                    return true;
            }

            return false;
        }

        return KindOf(prototype) == _category;
    }

    private static string OriginOf(string id)
    {
        if (id.StartsWith("CMU", StringComparison.Ordinal) || id.StartsWith("AU14", StringComparison.Ordinal))
            return "CMU14";

        if (id.StartsWith("RMC", StringComparison.Ordinal) || id.StartsWith("CM", StringComparison.Ordinal))
            return "RMC14";

        return "SS14";
    }

    /// <summary>
    /// A rough kind from the component names (the engine has no content types to check) and the ID.
    /// </summary>
    private string KindOf(EntityPrototype prototype)
    {
        if (_kindCache.TryGetValue(prototype.ID, out var cached))
            return cached;

        var c = prototype.Components;
        var id = prototype.ID;
        string kind;
        if (c.ContainsKey("SpawnPoint") || c.ContainsKey("ConditionalSpawner") || c.ContainsKey("RandomSpawner") ||
            c.ContainsKey("EntityTableSpawner") || c.ContainsKey("TimedSpawner") ||
            id.Contains("Spawner", StringComparison.Ordinal) || id.Contains("Marker", StringComparison.Ordinal) ||
            id.Contains("SpawnPoint", StringComparison.Ordinal))
        {
            kind = "markers";
        }
        else if (c.ContainsKey("MobState"))
            kind = "mobs";
        else if (c.ContainsKey("Clothing"))
            kind = "clothing";
        else if (c.ContainsKey("Gun") || c.ContainsKey("MeleeWeapon") && c.ContainsKey("Item"))
            kind = "weapons";
        else if (c.ContainsKey("Item"))
            kind = "items";
        else if (c.ContainsKey("Door") || c.ContainsKey("Airlock") || id.Contains("Window", StringComparison.Ordinal))
            kind = "doors";
        else if (id.Contains("Wall", StringComparison.Ordinal))
            kind = "walls";
        else if (c.ContainsKey("ApcPowerReceiver") || c.ContainsKey("Computer") || c.ContainsKey("UserInterface"))
            kind = "machines";
        else if (c.ContainsKey("Sprite"))
            kind = "structures";
        else
            kind = "other";

        _kindCache[prototype.ID] = kind;
        return kind;
    }

    private void ToggleFavourite(string id)
    {
        if (!_favourites.Remove(id))
            _favourites.Add(id);

        _cfg.SetCVar(CVars.EntitySpawnFavourites, string.Join(';', _favourites.OrderBy(f => f, StringComparer.Ordinal)));
        _cfg.SaveToFile();

        if (_category == CategoryFavourites)
            BuildEntityList(_search);
    }

    private void AddRecent(string id)
    {
        _recent.Remove(id);
        _recent.Insert(0, id);
        if (_recent.Count > RecentLimit)
            _recent.RemoveRange(RecentLimit, _recent.Count - RecentLimit);
    }

    private void UpdateButtonLabel(EntitySpawnButton button)
    {
        var prototype = button.Prototype;
        var text = string.IsNullOrEmpty(prototype.Name) ? prototype.ID : prototype.Name;
        if (!string.IsNullOrWhiteSpace(prototype.EditorSuffix))
            text += $" [{prototype.EditorSuffix}]";

        if (_showIds)
            text = $"{prototype.ID} - {text}";

        if (_favourites.Contains(prototype.ID))
            text = "★ " + text;

        button.EntityLabel.Text = text;
    }

    #endregion
}
